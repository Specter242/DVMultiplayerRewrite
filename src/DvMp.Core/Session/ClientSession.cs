using System;
using System.Linq;
using System.Collections.Generic;
using DvMp.Core.Net;
using DvMp.Core.Ownership;

namespace DvMp.Core.Session
{
    public enum ClientState
    {
        Connecting,
        Synchronizing,
        Joined,
        Refused,
        Disconnected,
    }

    /// <summary>A guest: says hello, keeps host time, and hands everything else to its replica.</summary>
    public sealed class ClientSession : IDisposable
    {
        private readonly ITransport transport;
        private readonly ILog log;
        private readonly Func<double> clock;
        private readonly Hello hello;
        private readonly Dictionary<string, int> failures = new Dictionary<string, int>();
        private double nextPing;
        private double nextRenewal;
        private double leaseUntil = double.NegativeInfinity;
        private double synchronizingSince;
        private double pausedSince = double.NaN;
        private double connectingSince = double.NaN;
        private double nextClockReport = double.NaN;
        private int reseedsSeen;
        private int snapshotsReported;
        private int positionsReported;

        /// <summary>How often the guest logs its host clock (s, this machine's clock: a stuck host clock still reports).</summary>
        public const double ClockReportInterval = 60;

        /// <summary>Without the host's welcome (or refusal) for this long, the join fails.</summary>
        public const double WelcomeTimeout = 30;

        /// <summary>Maximum wait for the reliable world baseline after Welcome.</summary>
        public const double SynchronizationTimeout = 60;

        private const double MaxSimulationPause = 5;

        public ClientSession(ITransport transport, ITrainWorld world, ILog log, Func<double> clock, string modVersion, string playerKey, string name,
            IEnumerable<ModInfo> mods = null, IDictionary<string, string> tables = null, IEnumerable<KeyValuePair<string, string>> settings = null)
        {
            this.transport = transport;
            this.log = log ?? new NullLog();
            this.clock = clock;
            hello = new Hello { ModVersion = modVersion, PlayerKey = playerKey, Name = name };
            hello.Mods.AddRange(mods ?? Enumerable.Empty<ModInfo>());
            foreach (var kv in tables ?? new Dictionary<string, string>())
            {
                hello.Tables[kv.Key] = kv.Value;
            }
            foreach (var kv in settings ?? Enumerable.Empty<KeyValuePair<string, string>>())
            {
                hello.Settings[kv.Key] = kv.Value;
            }
            Local = new LocalReplica(world, log, (ch, data) => transport.Send(TransportConstants.ServerPeer, ch, data));
            transport.PeerConnected += OnConnected;
            transport.PeerDisconnected += (peer, reason) =>
            {
                // Only a live session takes the transport's reason: one that already ended keeps its own.
                if (State != ClientState.Disconnected && State != ClientState.Refused)
                {
                    if (Refusal.TryRead(reason, out var refused))
                    {
                        State = ClientState.Refused;
                        Reason = refused;
                    }
                    else
                    {
                        State = ClientState.Disconnected;
                        Reason = reason;
                    }
                }
                this.log.Info($"disconnected: {reason}");
            };
            transport.Received += (peer, ch, data) => Isolated(data, () => OnReceived(data));
        }

        public ClientState State { get; private set; } = ClientState.Connecting;

        public string Reason { get; private set; }

        // Keep the original identity even when Steam becomes unavailable during a drop.
        public string PlayerKey => hello.PlayerKey;

        public LocalReplica Local { get; }

        public HostClock HostClock { get; } = new HostClock();

        public IReadOnlyDictionary<string, int> Failures => failures;

        public double HostNow => HostClock.HostNow(clock());

        /// <summary>Seconds since the newest pong; NaN before the first.</summary>
        public double PongAge => double.IsNaN(HostClock.LastPongLocal) ? double.NaN : clock() - HostClock.LastPongLocal;

        private void OnConnected(int peer)
        {
            var w = new NetWriter();
            hello.Write(w);
            transport.Send(TransportConstants.ServerPeer, Channel.Reliable, w.ToArray());
            Renew(clock());
        }

        private void Renew(double local)
        {
            nextRenewal = local + OwnershipSettings.LeaseSeconds / 4;
            transport.Send(TransportConstants.ServerPeer, Channel.Reliable, SimpleMessages.SimulationLease(local));
        }

        public void Tick()
        {
            if (State == ClientState.Joined || State == ClientState.Synchronizing)
            {
                // A train released or taken over while messages are read is as of now, not of the last tick.
                Local.SeedHostTime(HostClock.HostNow(clock()));
            }
            transport.Poll();
            double local = clock();
            if (State == ClientState.Connecting)
            {
                if (double.IsNaN(connectingSince))
                {
                    connectingSince = local;
                }
                else if (local - connectingSince > WelcomeTimeout)
                {
                    State = ClientState.Disconnected;
                    Reason = $"no answer from the host in {WelcomeTimeout:0} s";
                    log.Info(Reason);
                    transport.Disconnect(TransportConstants.ServerPeer, "no welcome");
                }
            }
            if (State == ClientState.Synchronizing && local - synchronizingSince >= SynchronizationTimeout)
            {
                EndSession("Timed out synchronizing the host's world.");
            }
            if (State != ClientState.Joined)
            {
                if (State == ClientState.Refused || State == ClientState.Disconnected)
                {
                    Local.PendingVote = null;
                    Local.SetSimulationPermission(false);
                }
                return;
            }
            if (local >= nextRenewal)
            {
                Renew(local);
            }
            bool allowed = local < leaseUntil;
            if (!Local.SetSimulationPermission(allowed))
            {
                EndSession("Could not pause or resume train simulation. The host will take the trains back.");
                return;
            }
            if (allowed || !Local.HasSuspendedCars)
            {
                pausedSince = double.NaN;
            }
            else if (double.IsNaN(pausedSince))
            {
                pausedSince = local;
            }
            else if (local - pausedSince >= MaxSimulationPause)
            {
                EndSession("Connection too slow to keep simulating trains. The host will take them back.");
                return;
            }
            if (local >= nextPing)
            {
                nextPing = local + HostSession.PingInterval;
                transport.Send(TransportConstants.ServerPeer, Channel.Unreliable, SimpleMessages.Ping(local));
            }
            double hostNow = HostClock.HostNow(local);
            if (HostClock.Reseeds != reseedsSeen)
            {
                reseedsSeen = HostClock.Reseeds;
                // Everything timed by host time waited for the held clock: it starts again from now.
                log.Warn($"clock: host time was held {HostClock.LastReseed:0.00} s ahead of the ping estimate; re-seeded at {hostNow:0.00} s (re-seed {HostClock.Reseeds})");
                Local.Rebase(hostNow);
            }
            Local.Tick(hostNow);
            ReportClock(local, hostNow);
        }

        /// <summary>Once a minute, on this machine's clock: the host clock's state and what went out timed by it.</summary>
        private void ReportClock(double local, double hostNow)
        {
            if (double.IsNaN(nextClockReport))
            {
                nextClockReport = local + ClockReportInterval;
                snapshotsReported = Local.SnapshotsSent;
                positionsReported = Local.Players.StatesSent;
                return;
            }
            if (local < nextClockReport)
            {
                return;
            }
            nextClockReport = local + ClockReportInterval;
            int snapshots = Local.SnapshotsSent - snapshotsReported;
            int positions = Local.Players.StatesSent - positionsReported;
            snapshotsReported = Local.SnapshotsSent;
            positionsReported = Local.Players.StatesSent;
            log.Info(ClockLine(hostNow, PongAge, snapshots, positions));
        }

        /// <summary>The clock report: host time, offset, hold, pong age, round trips, steps and re-seeds, and what went out.</summary>
        public string ClockLine(double hostNow, double pongAge, int snapshots, int positions)
        {
            var c = HostClock;
            string pong = double.IsNaN(pongAge) ? "no pong yet" : $"last pong {pongAge:0.0} s ago";
            string last = double.IsNaN(c.LastRoundTrip) ? "-" : $"{c.LastRoundTrip * 1000:0}";
            return $"clock: host time {hostNow:0.00} s, offset {c.Offset:+0.000;-0.000} s from this game's clock, held {c.Held:0.000} s; {pong}; "
                + $"round trip {c.RoundTrip * 1000:0} ms (best of 16; newest {last} ms); {c.Steps} step(s), {c.Reseeds} re-seed(s); "
                + $"sent in the last {ClockReportInterval:0} s: {snapshots} snapshot(s), {positions} position(s)";
        }

        private void Isolated(byte[] data, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                if (State == ClientState.Synchronizing)
                {
                    EndSession($"Could not apply the host's world ({e.GetType().Name}).");
                }
                string type = data != null && data.Length > 0 ? ((MsgType)data[0]).ToString() : "empty";
                var key = type + " " + e.GetType().Name;
                failures.TryGetValue(key, out var n);
                failures[key] = n + 1;
                if (n < 5 || n % 100 == 0)
                {
                    log.Warn($"message from host ({type}): {(n < 3 ? e.ToString() : e.GetType().Name + ": " + e.Message)} (failure {n + 1})");
                }
            }
        }

        private void EndSession(string reason)
        {
            State = ClientState.Disconnected;
            Reason = reason;
            log.Warn(reason);
            transport.Disconnect(TransportConstants.ServerPeer, reason);
        }

        private void OnReceived(byte[] data)
        {
            if (State == ClientState.Disconnected || State == ClientState.Refused)
            {
                return;
            }
            var r = new NetReader(data);
            var type = (MsgType)r.Byte();
            if (State == ClientState.Connecting && type != MsgType.Welcome && type != MsgType.Refuse)
            {
                return;
            }
            switch (type)
            {
                case MsgType.Welcome:
                    if (State != ClientState.Connecting)
                    {
                        throw new MalformedMessageException("unexpected welcome");
                    }
                    var w = Welcome.Read(r);
                    Local.PlayerId = w.PlayerId;
                    HostClock.Seed(clock(), w.HostTime);
                    synchronizingSince = clock();
                    Local.SeedHostTime(HostClock.HostNow(synchronizingSince));
                    Local.Controls.SeedSequence(w.LastInput);
                    State = ClientState.Synchronizing;
                    log.Info($"synchronizing as player {w.PlayerId}");
                    break;
                case MsgType.JoinComplete:
                    if (State != ClientState.Synchronizing || !Local.ReceivedCarList)
                    {
                        throw new MalformedMessageException("join ended without the complete car list");
                    }
                    Local.JoinComplete = true;
                    State = ClientState.Joined;
                    log.Info($"joined as player {Local.PlayerId}");
                    break;
                case MsgType.Refuse:
                    State = ClientState.Refused;
                    Reason = r.String();
                    log.Warn($"refused: {Reason}");
                    break;
                case MsgType.SimulationLease:
                    // Measure from the original request, never from delivery or the slewed host clock.
                    double requested = r.Double();
                    if (requested <= clock())
                    {
                        leaseUntil = Math.Max(leaseUntil, requested + OwnershipSettings.LeaseSeconds);
                    }
                    break;
                case MsgType.Pong:
                    var sent = r.Double();
                    HostClock.OnPong(sent, r.Double(), clock());
                    break;
                default:
                    Local.Handle(data);
                    break;
            }
        }

        /// <summary>This player's name, as it joined.</summary>
        public string Name => hello.Name;

        public void Leave(string reason = "left")
        {
            Local.PendingVote = null;
            Local.SetSimulationPermission(false);
            State = ClientState.Disconnected;
            Reason = reason;
            transport.Disconnect(TransportConstants.ServerPeer, reason);
        }

        public void Dispose()
        {
            Local.Detach();
            transport.Dispose();
        }
    }
}
