using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DvMp.Api;
using DvMp.Core.Mpapi;
using DvMp.Core.Session;
using MPAPI.Interfaces.Packets;
using MPAPI.Types;
using UnityEngine;

namespace DvMp.Mpapi
{
    internal sealed class PacketBus
    {
        /// <summary>Packets waiting for this machine's own server or client.</summary>
        private const int MaxLoopback = 4096;

        /// <summary>A guest's packets to the server sent before its join completes, sent once it does.</summary>
        private const int MaxPending = 256;

        private readonly Session session;
        private readonly PacketSerializer serializer = new PacketSerializer();
        private readonly Dictionary<string, Action<byte, byte[]>> server = new Dictionary<string, Action<byte, byte[]>>(StringComparer.Ordinal);
        private readonly Dictionary<string, Action<byte, byte[]>> client = new Dictionary<string, Action<byte, byte[]>>(StringComparer.Ordinal);
        private readonly HashSet<string> hostChannels = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> playerChannels = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<(bool toServer, string channel, byte from, byte[] payload)> loopback = new Queue<(bool, string, byte, byte[])>();
        private readonly List<(string channel, byte[] payload)> pending = new List<(string, byte[])>();

        public PacketBus(Session session)
        {
            this.session = session;
            // Multiplayer's nested types (Vector2, Vector3, Color), and Quaternion, which MPAPI's sample lists.
            serializer.RegisterNested<Vector2>((w, v) => { w.Float(v.x); w.Float(v.y); }, r => new Vector2(r.Float(), r.Float()), 8);
            serializer.RegisterNested<Vector3>((w, v) => { w.Float(v.x); w.Float(v.y); w.Float(v.z); }, r => new Vector3(r.Float(), r.Float(), r.Float()), 12);
            serializer.RegisterNested<Quaternion>((w, q) => { w.Float(q.x); w.Float(q.y); w.Float(q.z); w.Float(q.w); },
                r => new Quaternion(r.Float(), r.Float(), r.Float(), r.Float()), 16);
            serializer.RegisterNested<Color>((w, c) => w.UInt(PackColor(c)), r => UnpackColor(r.UInt()), 4);
        }

        /// <summary>A colour as Multiplayer packs it: ARGB, 8 bits each (channels clamped to 0..1 here).</summary>
        private static uint PackColor(Color c)
        {
            uint Channel(float f) => (uint)(Mathf.Clamp01(f) * 255);
            return Channel(c.a) << 24 | Channel(c.r) << 16 | Channel(c.g) << 8 | Channel(c.b);
        }

        private static Color UnpackColor(uint packed) =>
            new Color((packed >> 16 & 0xFF) / 255f, (packed >> 8 & 0xFF) / 255f, (packed & 0xFF) / 255f, (packed >> 24 & 0xFF) / 255f);

        public void ResetServer()
        {
            server.Clear();
            Purge(toServer: true);
        }

        public void ResetClient()
        {
            client.Clear();
            pending.Clear();
            Purge(toServer: false);
        }

        /// <summary>Drops what waits for a stopped server or client (a new one starts empty, as Multiplayer's).</summary>
        private void Purge(bool toServer)
        {
            for (int n = loopback.Count; n > 0; n--)
            {
                var m = loopback.Dequeue();
                if (m.toServer != toServer)
                {
                    loopback.Enqueue(m);
                }
            }
        }

        // ---- Codecs ----

        public static string ChannelOf<T>() => PacketChannels.For(typeof(T));

        /// <summary>Checks an <see cref="IPacket"/> type now, as Multiplayer's processor does when a mod registers it.</summary>
        public Func<byte[], T> AutoDecoder<T>() where T : class, new()
        {
            serializer.Register(typeof(T));
            return payload => (T)serializer.Deserialize(typeof(T), payload);
        }

        public static Func<byte[], T> SerializableDecoder<T>() where T : class, ISerializablePacket, new() => payload =>
        {
            var packet = new T();
            using (var reader = new BinaryReader(new MemoryStream(SerializedEnvelope.Unwrap(payload))))
            {
                packet.Deserialize(reader);
            }
            return packet;
        };

        public byte[] EncodeAuto<T>(T packet) where T : class => serializer.Serialize(typeof(T), packet);

        public static byte[] EncodeSerializable<T>(T packet) where T : class, ISerializablePacket
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream))
                {
                    packet.Serialize(writer);
                }
                return SerializedEnvelope.Wrap(stream.ToArray());
            }
        }

        /// <summary>Encodes for sending; null (logged) when the packet cannot be written or is too large for DvMp.</summary>
        public byte[] Encode<T>(T packet, Func<T, byte[]> encode, string channel) where T : class
        {
            if (packet == null)
            {
                session.Notes.Throttled("null " + channel, $"a null {typeof(T).Name} packet was not sent");
                return null;
            }
            byte[] payload;
            try
            {
                payload = encode(packet);
            }
            catch (Exception e)
            {
                session.Notes.Throttled("encode " + channel, $"{typeof(T).FullName} not sent: {e.Message}");
                return null;
            }
            if (payload.Length > ModMessage.MaxPayload)
            {
                session.Notes.Throttled("size " + channel, $"{typeof(T).FullName} not sent: {payload.Length} bytes, DvMp carries at most {ModMessage.MaxPayload}");
                return null;
            }
            return payload;
        }

        // ---- Handlers ----

        public void AddServer<T>(Func<byte[], T> decode, ServerPacketHandler<T> handler) where T : class
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            string channel = ChannelOf<T>();
            server[channel] = (from, payload) => handler(decode(payload), session.Players.Get(from));
            if (hostChannels.Add(channel))
            {
                DvMpApi.RegisterHostHandler(channel, (from, payload) => Dispatch(server, "server", channel, from, payload));
            }
        }

        public void AddClient<T>(Func<byte[], T> decode, ClientPacketHandler<T> handler) where T : class
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            string channel = ChannelOf<T>();
            client[channel] = (from, payload) => handler(decode(payload));
            if (playerChannels.Add(channel))
            {
                DvMpApi.RegisterHandler(channel, (from, payload) => Dispatch(client, "client", channel, from, payload));
            }
        }

        private void Dispatch(Dictionary<string, Action<byte, byte[]>> table, string side, string channel, byte from, byte[] payload)
        {
            if (!table.TryGetValue(channel, out var handle))
            {
                session.Notes.Once($"unhandled {side} {channel}", $"a packet on {channel} arrived, which this machine's {side} has not registered");
                return;
            }
            try
            {
                handle(from, payload);
            }
            catch (Exception e)
            {
                session.Notes.Throttled($"{side} {channel}", $"{side} handler of {channel} (from player {from}) failed: {e}");
            }
        }

        // ---- Sending ----

        /// <summary>The server to every player: this machine's client too unless <paramref name="excludeSelf"/>, except <paramref name="except"/>.</summary>
        public void ServerToAll(string channel, byte[] payload, bool reliable, bool excludeSelf, byte? except)
        {
            if (!excludeSelf && except != DvMpApi.HostPlayerId)
            {
                Loop(toServer: false, channel, DvMpApi.HostPlayerId, payload);
            }
            if (!DvMpApi.IsHost)
            {
                return;
            }
            if (!except.HasValue || except == DvMpApi.HostPlayerId)
            {
                DvMpApi.SendToOthers(channel, payload, reliable);
                return;
            }
            foreach (var p in DvMpApi.Players.Where(p => !p.IsLocal && p.Id != except.Value))
            {
                DvMpApi.SendToPlayer(p.Id, channel, payload, reliable);
            }
        }

        public void ServerToPlayer(string channel, byte[] payload, bool reliable, byte player)
        {
            if (player == DvMpApi.HostPlayerId)
            {
                Loop(toServer: false, channel, DvMpApi.HostPlayerId, payload);
            }
            else if (DvMpApi.IsHost)
            {
                DvMpApi.SendToPlayer(player, channel, payload, reliable);
            }
        }

        /// <summary>
        /// The client to its server: this machine's own (single player, hosting), or the host's.
        /// A guest's reliable packets sent while it joins wait for the join to complete.
        /// </summary>
        public void ClientToServer(string channel, byte[] payload, bool reliable)
        {
            switch (session.Life.Mode)
            {
                case MpapiMode.Single:
                case MpapiMode.Hosting:
                    Loop(toServer: true, channel, DvMpApi.HostPlayerId, payload);
                    break;
                case MpapiMode.Joined:
                    DvMpApi.SendToHost(channel, payload, reliable);
                    break;
                case MpapiMode.Joining:
                    if (!reliable)
                    {
                        session.Notes.Once("unreliable joining", "an unreliable packet to the server before the join completed was dropped");
                    }
                    else if (pending.Count < MaxPending)
                    {
                        pending.Add((channel, payload));
                    }
                    else
                    {
                        session.Notes.Throttled("pending full", $"a packet on {channel} to the server was dropped: {MaxPending} already wait for the join");
                    }
                    break;
            }
        }

        public void FlushPending()
        {
            var sends = pending.ToList();
            pending.Clear();
            foreach (var (channel, payload) in sends)
            {
                DvMpApi.SendToHost(channel, payload, true);
            }
        }

        private void Loop(bool toServer, string channel, byte from, byte[] payload)
        {
            if (loopback.Count >= MaxLoopback)
            {
                session.Notes.Throttled("loopback full", $"a packet on {channel} to this machine's own {(toServer ? "server" : "client")} was dropped: {MaxLoopback} wait");
                return;
            }
            loopback.Enqueue((toServer, channel, from, payload));
        }

        /// <summary>Delivers what this machine sent itself last frame (not what those handlers send now).</summary>
        public void Drain()
        {
            for (int n = loopback.Count; n > 0; n--)
            {
                var m = loopback.Dequeue();
                if (m.toServer && session.Server != null)
                {
                    Dispatch(server, "server", m.channel, m.from, m.payload);
                }
                else if (!m.toServer && session.Client != null)
                {
                    Dispatch(client, "client", m.channel, m.from, m.payload);
                }
            }
        }
    }
}
