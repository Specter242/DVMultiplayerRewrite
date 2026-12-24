using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DvMp.Core.Net;
using Steamworks;
using Steamworks.Data;

namespace DvMp
{
    /// <summary>
    /// Steam's relayed connections (no ports to open; the host is reached by its Steam ID), through
    /// the game's own Facepunch.Steamworks. Reliable maps to Steam's reliable (ordered) messages;
    /// unreliable gets <see cref="SequencedFraming"/>. The game starts Steam with asynchronous
    /// callbacks, so connection changes arrive outside <see cref="Poll"/>, possibly on another
    /// thread: everything is queued under a lock and raised from Poll. A host-side connection gets
    /// its peer the first time it is seen, so PeerConnected always comes before its messages.
    /// </summary>
    public sealed class SteamTransport : ITransport
    {
        private readonly SequencedFraming framing = new SequencedFraming();
        private readonly Queue<Action> events = new Queue<Action>();
        private readonly Dictionary<int, Connection> peers = new Dictionary<int, Connection>();
        private readonly Dictionary<uint, int> byConnection = new Dictionary<uint, int>();
        private readonly Dictionary<int, string> identities = new Dictionary<int, string>();

        /// <summary>
        /// Host-side connections already dropped, and when: anything still arriving from one (a
        /// callback racing the close) is ignored, never a new peer. Forgotten after
        /// <see cref="EndedMemorySeconds"/>, when the handle is long closed.
        /// </summary>
        private readonly Dictionary<uint, double> ended = new Dictionary<uint, double>();

        private const double EndedMemorySeconds = 60;
        private Server server;
        private Client client;
        private int nextPeer = 1;
        private bool hostGone;

        /// <summary>
        /// Reliable messages Steam would not take yet (its send buffer was full, as when a whole
        /// save is sent at once), per connection, sent in order from <see cref="Poll"/>. Touched
        /// only on the caller's thread.
        /// </summary>
        private readonly Dictionary<uint, Queue<byte[]>> backlog = new Dictionary<uint, Queue<byte[]>>();

        /// <summary>
        /// Connections this side closed while their backlog was not yet sent (a refusal is the last
        /// thing in it): closed from <see cref="Flush"/> once the backlog is out, or at the deadline.
        /// Touched only on the caller's thread.
        /// </summary>
        private readonly Dictionary<uint, PendingClose> pendingClose = new Dictionary<uint, PendingClose>();

        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>How long a closing connection may take to send its backlog.</summary>
        private const double CloseDrainSeconds = 10;

        /// <summary>Steam keeps at most 128 bytes of a close's debug text.</summary>
        private const int MaxCloseText = 127;

        private struct PendingClose
        {
            public Connection Connection;
            public double Deadline;
            public string Reason;
        }

        private SteamTransport()
        {
        }

        public event Action<int> PeerConnected;

        public event Action<int, string> PeerDisconnected;

        public event Action<int, Channel, byte[]> Received;

        /// <summary>Whether this game is running under Steam with a logged-on user.</summary>
        public static bool Available => SteamClient.IsValid && SteamClient.IsLoggedOn;

        /// <summary>Why Steam cannot be used, or null when it can.</summary>
        public static string Unavailable =>
            !SteamClient.IsValid ? "Steam is not running for this game" :
            !SteamClient.IsLoggedOn ? "Steam is offline (not logged on)" : null;

        public static ulong OwnId => SteamClient.SteamId.Value;

        public static SteamTransport Listen()
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            var t = new SteamTransport();
            t.server = SteamNetworkingSockets.CreateRelaySocket<Server>();
            t.server.Owner = t;
            return t;
        }

        public static SteamTransport ConnectTo(ulong hostSteamId)
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            var t = new SteamTransport();
            t.client = SteamNetworkingSockets.ConnectRelay<Client>(new SteamId { Value = hostSteamId });
            t.client.Owner = t;
            return t;
        }

        public void Send(int peer, Channel channel, byte[] data)
        {
            if (client != null)
            {
                if (client.Connected && double.IsNaN(sendBrokenAt))
                {
                    Put(client.Connection, channel, framing.Frame(TransportConstants.ServerPeer, channel, data));
                }
            }
            else
            {
                Connection c;
                lock (events)
                {
                    if (!peers.TryGetValue(peer, out c))
                    {
                        return;
                    }
                }
                Put(c, channel, framing.Frame(peer, channel, data));
            }
        }

        private void Put(Connection c, Channel channel, byte[] framed)
        {
            if (channel == Channel.Unreliable)
            {
                // Newest wins anyway: a full buffer just drops this one.
                c.SendMessage(framed, SendType.Unreliable | SendType.NoNagle);
                return;
            }
            if (backlog.TryGetValue(c.Id, out var waiting) && waiting.Count > 0)
            {
                waiting.Enqueue(framed);
                return;
            }
            var result = c.SendMessage(framed, SendType.Reliable | SendType.NoNagle);
            if (result == Result.LimitExceeded)
            {
                if (waiting == null)
                {
                    backlog[c.Id] = waiting = new Queue<byte[]>();
                }
                waiting.Enqueue(framed);
            }
            else if (result != Result.OK)
            {
                SendFailed(c, result);
            }
        }

        /// <summary>
        /// A reliable message Steam refused for good (the connection is closed or invalid): the
        /// ordered stream is broken, so the connection ends rather than skipping a message.
        /// </summary>
        private void SendFailed(Connection c, Result result)
        {
            backlog.Remove(c.Id);
            pendingClose.Remove(c.Id);
            string reason = $"send failed: {result}";
            if (client != null && hostGone)
            {
                // This side already left (its close was draining): nothing more to read.
                c.Close(false, 0, reason);
                return;
            }
            if (client != null)
            {
                // The host has most likely closed: its last messages (a refusal) and its close
                // reason are still to be read, so the guest waits for Steam's own disconnect, and
                // gives up on it only after a while.
                if (double.IsNaN(sendBrokenAt))
                {
                    Main.Log.Warn($"Steam: {reason}; waiting for the host's disconnect");
                    sendBrokenAt = Clock.Elapsed.TotalSeconds;
                }
                return;
            }
            Main.Log.Warn($"Steam: {reason}; closing the connection");
            c.Close(false, 0, reason);
            Drop(c, reason);
        }

        /// <summary>When a guest's send first failed; NaN while sending works.</summary>
        private double sendBrokenAt = double.NaN;

        /// <summary>Sends what the buffer refused before, in order, until it is full again.</summary>
        private void Flush()
        {
            List<(Connection, Result)> failed = null;
            foreach (var kv in backlog)
            {
                var waiting = kv.Value;
                var c = new Connection { Id = kv.Key };
                while (waiting.Count > 0)
                {
                    var result = c.SendMessage(waiting.Peek(), SendType.Reliable | SendType.NoNagle);
                    if (result == Result.OK)
                    {
                        waiting.Dequeue();
                        continue;
                    }
                    if (result != Result.LimitExceeded)
                    {
                        (failed ?? (failed = new List<(Connection, Result)>())).Add((c, result));
                    }
                    break;
                }
            }
            if (failed != null)
            {
                foreach (var (c, result) in failed)
                {
                    SendFailed(c, result);
                }
            }
            if (pendingClose.Count == 0)
            {
                return;
            }
            var done = new List<uint>();
            double now = Clock.Elapsed.TotalSeconds;
            foreach (var kv in pendingClose)
            {
                bool drained = !backlog.TryGetValue(kv.Key, out var waiting) || waiting.Count == 0;
                if (drained || now >= kv.Value.Deadline)
                {
                    // Linger: Steam still delivers what it has accepted before the close.
                    kv.Value.Connection.Close(true, 0, CloseText(kv.Value.Reason));
                    done.Add(kv.Key);
                }
            }
            foreach (var id in done)
            {
                pendingClose.Remove(id);
                backlog.Remove(id);
            }
        }

        private void Reopened(Connection c)
        {
            lock (events)
            {
                ended.Remove(c.Id);
            }
        }

        private void ForgetEnded()
        {
            lock (events)
            {
                if (ended.Count == 0)
                {
                    return;
                }
                double now = Clock.Elapsed.TotalSeconds;
                List<uint> old = null;
                foreach (var kv in ended)
                {
                    if (now >= kv.Value)
                    {
                        (old ?? (old = new List<uint>())).Add(kv.Key);
                    }
                }
                if (old != null)
                {
                    foreach (var id in old)
                    {
                        ended.Remove(id);
                    }
                }
            }
        }

        private static string CloseText(string reason) => Refusal.Fit(reason ?? "disconnect", MaxCloseText);

        /// <summary>Closes now, or once the connection's backlog is sent (a refusal must arrive first).</summary>
        private void Close(Connection c, string reason)
        {
            if (backlog.TryGetValue(c.Id, out var waiting) && waiting.Count > 0)
            {
                pendingClose[c.Id] = new PendingClose { Connection = c, Deadline = Clock.Elapsed.TotalSeconds + CloseDrainSeconds, Reason = reason };
                return;
            }
            c.Close(true, 0, CloseText(reason));
        }

        /// <summary>Reliable messages waiting for Steam's send buffer, for the status line.</summary>
        public int Backlog
        {
            get
            {
                int n = 0;
                foreach (var q in backlog.Values)
                {
                    n += q.Count;
                }
                return n;
            }
        }

        public void Disconnect(int peer, string reason)
        {
            if (client != null)
            {
                Close(client.Connection, reason);
                HostGone(reason);
            }
            else
            {
                Connection c;
                lock (events)
                {
                    if (!peers.TryGetValue(peer, out c))
                    {
                        return;
                    }
                }
                Close(c, reason);
                Drop(c, reason);
            }
        }

        public void Poll()
        {
            server?.Receive();
            client?.Receive();
            // Events first: a connection that ended since the last poll lets go of its backlog
            // before the flush would send it into a closed handle.
            while (true)
            {
                Action next;
                lock (events)
                {
                    if (events.Count == 0)
                    {
                        break;
                    }
                    next = events.Dequeue();
                }
                next();
            }
            Flush();
            ForgetEnded();
            if (client != null && !hostGone && !double.IsNaN(sendBrokenAt) && Clock.Elapsed.TotalSeconds - sendBrokenAt > CloseDrainSeconds)
            {
                client.Close(false, 0, "send failed");
                HostGone("the connection to the host failed");
            }
        }

        /// <summary>The SteamID64 Steam authenticated for a guest's connection; the host's for a guest.</summary>
        public string PeerIdentity(int peer)
        {
            if (client != null)
            {
                return null;
            }
            // A host-side connection with no Steam identity yet proves nothing: "" (refused), not null.
            lock (events)
            {
                return identities.TryGetValue(peer, out var id) ? id : "";
            }
        }

        public int RoundTripMs(int peer)
        {
            if (client != null)
            {
                return client.Connected ? client.Connection.QuickStatus().Ping : -1;
            }
            lock (events)
            {
                return peers.TryGetValue(peer, out var c) ? c.QuickStatus().Ping : -1;
            }
        }

        public void Dispose()
        {
            // Connections already dropped but still sending their backlog (a refusal last) close
            // now, with their own reason: the host is going away.
            foreach (var pending in pendingClose.Values)
            {
                pending.Connection.Close(true, 0, CloseText(pending.Reason));
            }
            pendingClose.Clear();
            lock (events)
            {
                foreach (var c in peers.Values)
                {
                    c.Close(false, 0, "host stopped");
                }
                peers.Clear();
                byConnection.Clear();
                identities.Clear();
                ended.Clear();
                events.Clear();
                backlog.Clear();
            }
            if (server != null)
            {
                server.Owner = null;
                server.Close();
                Unregister("SocketInterfaces", server);
            }
            if (client != null)
            {
                client.Owner = null;
                client.Close(true, 0, "left");
                Unregister("ConnectionInterfaces", client);
            }
            server = null;
            client = null;
            PeerConnected = null;
            PeerDisconnected = null;
            Received = null;
        }

        /// <summary>
        /// Facepunch keeps every socket and connection manager in a static map and never removes
        /// them, which would keep this transport, its session and any downloaded save alive.
        /// </summary>
        private static void Unregister(string map, object manager)
        {
            try
            {
                var field = HarmonyLib.AccessTools.Field(typeof(SteamNetworkingSockets), map);
                if (field?.GetValue(null) is System.Collections.IDictionary entries)
                {
                    var mine = new List<object>();
                    foreach (System.Collections.DictionaryEntry e in entries)
                    {
                        if (ReferenceEquals(e.Value, manager))
                        {
                            mine.Add(e.Key);
                        }
                    }
                    foreach (var key in mine)
                    {
                        entries.Remove(key);
                    }
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"Steam: could not forget a closed {map} entry: {e.Message}");
            }
        }

        private void Enqueue(Action a)
        {
            lock (events)
            {
                events.Enqueue(a);
            }
        }

        /// <summary>A guest's one connection ended, by either side; announced once.</summary>
        private void HostGone(string reason)
        {
            lock (events)
            {
                if (hostGone)
                {
                    return;
                }
                hostGone = true;
                events.Enqueue(() =>
                {
                    // The one connection is over: nothing more of it is sent (a close in progress
                    // keeps its backlog until it drains).
                    foreach (var id in new List<uint>(backlog.Keys))
                    {
                        if (!pendingClose.ContainsKey(id))
                        {
                            backlog.Remove(id);
                        }
                    }
                    PeerDisconnected?.Invoke(TransportConstants.ServerPeer, reason);
                });
            }
        }

        /// <summary>
        /// The peer for a host-side connection, assigned (and announced) the first time it is seen.
        /// Steam authenticates the remote identity of a relayed connection; it is recorded from
        /// whichever callback carries it first (a message can arrive before OnConnected).
        /// </summary>
        private int PeerFor(Connection c, NetIdentity identity)
        {
            lock (events)
            {
                if (ended.ContainsKey(c.Id))
                {
                    return -1;
                }
                if (!byConnection.TryGetValue(c.Id, out var peer))
                {
                    peer = nextPeer++;
                    byConnection[c.Id] = peer;
                    peers[peer] = c;
                    events.Enqueue(() => PeerConnected?.Invoke(peer));
                }
                if (!identities.ContainsKey(peer) && identity.IsSteamId && identity.SteamId.IsValid)
                {
                    identities[peer] = identity.SteamId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                return peer;
            }
        }

        private void Drop(Connection c, string reason)
        {
            lock (events)
            {
                ended[c.Id] = Clock.Elapsed.TotalSeconds + Math.Max(EndedMemorySeconds, CloseDrainSeconds * 2);
                if (byConnection.TryGetValue(c.Id, out var peer))
                {
                    byConnection.Remove(c.Id);
                    peers.Remove(peer);
                    identities.Remove(peer);
                    uint id = c.Id;
                    events.Enqueue(() =>
                    {
                        if (!pendingClose.ContainsKey(id))
                        {
                            backlog.Remove(id);
                        }
                        framing.Forget(peer);
                        PeerDisconnected?.Invoke(peer, reason);
                    });
                }
            }
        }

        private void Deliver(int peer, IntPtr data, int size)
        {
            var packet = new byte[size];
            Marshal.Copy(data, packet, 0, size);
            Enqueue(() =>
            {
                if (framing.Unframe(peer, packet, out var channel, out var payload))
                {
                    Received?.Invoke(peer, channel, payload);
                }
            });
        }

        private static readonly System.Reflection.FieldInfo EndDebug = HarmonyLib.AccessTools.Field(typeof(ConnectionInfo), "endDebug");

        /// <summary>The other side's close text (a refusal's reason travels in it), else Steam's end reason.</summary>
        private static string Ended(ConnectionInfo info)
        {
            string text = null;
            try
            {
                text = EndDebug?.GetValue(info) as string;
            }
            catch (Exception)
            {
            }
            return string.IsNullOrEmpty(text) ? info.EndReason.ToString() : text;
        }

        private sealed class Server : SocketManager
        {
            public SteamTransport Owner;

            public override void OnConnecting(Connection connection, ConnectionInfo info)
            {
                // A handle Steam reuses is a new connection, not an ended one.
                Owner?.Reopened(connection);
                connection.Accept();
            }

            public override void OnConnected(Connection connection, ConnectionInfo info)
            {
                base.OnConnected(connection, info);
                Owner?.PeerFor(connection, info.Identity);
            }

            public override void OnDisconnected(Connection connection, ConnectionInfo info)
            {
                base.OnDisconnected(connection, info);
                Owner?.Drop(connection, Ended(info));
            }

            public override void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
            {
                var owner = Owner;
                int peer = owner?.PeerFor(connection, identity) ?? -1;
                if (peer >= 0)
                {
                    owner.Deliver(peer, data, size);
                }
            }
        }

        private sealed class Client : ConnectionManager
        {
            public SteamTransport Owner;

            public override void OnConnected(ConnectionInfo info)
            {
                base.OnConnected(info);
                var owner = Owner;
                owner?.Enqueue(() => owner.PeerConnected?.Invoke(TransportConstants.ServerPeer));
            }

            public override void OnDisconnected(ConnectionInfo info)
            {
                base.OnDisconnected(info);
                Owner?.HostGone(Ended(info));
            }

            public override void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
            {
                Owner?.Deliver(TransportConstants.ServerPeer, data, size);
            }
        }
    }
}
