using System;
using System.IO;

namespace DvMp.Core.Session
{
    /// <summary>One local session. Only numbers and fixed event names cross the export boundary.
    /// No raw logs, save data, exception messages, player keys or addresses. All calls on the game thread.</summary>
    public sealed class IncidentRecorder : IDisposable
    {
        public const int WindowSeconds = 90;
        internal const int Capacity = 4096;

        private enum Kind { Owner, Simulated, Released, Control, Join, Leave, Wallet, MoneyDelta, JobChanged, JobRemoved, TickException }
        private struct Entry
        {
            public double Time;
            public Kind Kind;
            public uint Id;
            public int Index;
            public double Value;
        }

        private struct Sample
        {
            public double Time, HostTime, Rtt, PongAge, Held;
            public int Reseeds, Players, Cars, Snapshots, Jumps, Inputs, Requests, Failures, JobsWaiting, Checkpoints;
            public byte Player;
            public uint Claim, Riding;
            public ClientState? State;
            public bool Follower;
            public int Track;
            public double Span;
            public float Speed, Pipe, Cylinder, Temperature;
        }

        private readonly Entry[] events = new Entry[Capacity];
        // Keep summaries independently so a burst of controls cannot evict the clock history.
        private readonly Sample[] samples = new Sample[WindowSeconds + 2];
        private readonly Func<double> clock;
        private readonly bool hosting;
        private LocalReplica local;
        private HostSession host;
        private ClientSession client;
        private IControlWorld controls;
        private IEconomy economy;
        private IJobWorld jobs;
        private int next, count, nextSample, sampleCount;
        private double lastTime, due, overwritten = double.NegativeInfinity;

        public IncidentRecorder(Func<double> clock, HostSession host, ClientSession client,
            IControlWorld controls = null, IEconomy economy = null, IJobWorld jobs = null)
        {
            this.clock = clock;
            this.host = host;
            this.client = client;
            this.controls = controls;
            this.economy = economy;
            this.jobs = jobs;
            hosting = host != null;
            local = host?.Local ?? client.Local;
            local.CarOwnerChanged += Owner;
            local.CarReleasing += Release;
            local.SimulationChanged += Simulation;
            local.Players.Joined += Join;
            local.Players.Left += Leave;
            if (controls != null)
                controls.LocalControl += Control;
            if (economy != null)
            {
                economy.MoneyChanged += Wallet;
                economy.LocalMoney += MoneyDelta;
            }
            if (jobs != null)
            {
                jobs.ChainChanged += JobChanged;
                jobs.ChainRemoved += JobRemoved;
            }
            Tick();
        }

        private void Owner(uint car, byte player) => Add(Kind.Owner, car, player);
        private void Release(uint car) => Add(Kind.Released, car);
        private void Simulation(uint car, bool on) => Add(Kind.Simulated, car, on ? 1 : 0);
        private void Join(byte player, string name) => Add(Kind.Join, player);
        private void Leave(byte player, string name) => Add(Kind.Leave, player);
        private void Control(uint car, int index, float value) => Add(Kind.Control, car, index, value);
        private void Wallet(double value) => Add(Kind.Wallet, value: value);
        private void MoneyDelta(double value) => Add(Kind.MoneyDelta, value: value);
        private void JobChanged(uint id, string json) => Add(Kind.JobChanged, id);
        private void JobRemoved(uint id) => Add(Kind.JobRemoved, id);
        public void TickException() => Add(Kind.TickException);

        private void Add(Kind kind, uint id = 0, int index = 0, double value = 0)
        {
            if (local == null)
                return;
            if (count == Capacity)
                overwritten = events[next].Time;
            else
                count++;
            lastTime = clock();
            events[next] = new Entry { Time = lastTime, Kind = kind, Id = id, Index = index, Value = value };
            next = (next + 1) % Capacity;
        }

        public void Tick()
        {
            if (local == null)
                return;
            double now = clock();
            if (now < due)
                return;
            due = now + 1;
            lastTime = now;
            // HostClock.HostNow advances the live clock. Never call it from diagnostics.
            var sync = client?.HostClock;
            var s = new Sample
            {
                Time = now, HostTime = hosting ? host.HostTime : sync.Known ? now + sync.Offset : double.NaN,
                Rtt = sync?.LastRoundTrip ?? double.NaN, PongAge = client?.PongAge ?? double.NaN,
                Held = sync?.Held ?? 0, Reseeds = sync?.Reseeds ?? 0, State = client?.State,
                Player = local.PlayerId, Players = local.Players.Remote.Count, Cars = local.Cars.Count,
                Snapshots = local.SnapshotsSent, Jumps = local.RenderClockJumps,
                Inputs = local.Controls.PendingCount, Requests = local.Requests.Pending,
                JobsWaiting = local.Jobs.Waiting, Checkpoints = host?.CheckpointsUsed ?? 0,
                Claim = local.Controls.Claimed, Riding = local.Players.RidingCar
            };
            foreach (var pair in host?.Failures ?? client.Failures)
                s.Failures += pair.Value;
            if (local.Cars.TryGetValue(s.Riding, out var car) && !car.Simulated && car.Applied != null)
            {
                var state = car.Applied;
                s.Follower = true;
                s.Track = state.Front.Track;
                s.Span = state.Front.Span;
                s.Speed = state.Speed;
                s.Pipe = state.BrakePipe;
                s.Cylinder = state.BrakeCylinder;
                s.Temperature = state.BrakeTemperature;
            }
            samples[nextSample] = s;
            nextSample = (nextSample + 1) % samples.Length;
            sampleCount = Math.Min(samples.Length, sampleCount + 1);
        }

        public void Write(TextWriter writer)
        {
            double since = lastTime - WindowSeconds;
            writer.WriteLine($"DvMp protocol={Hello.Protocol} role={(hosting ? "host" : "guest")} eventsTruncated={overwritten >= since}");
            writer.WriteLine("local_s hostEstimate_s state slot remotes cars snapshotsSent clockJumps pendingInputs pendingRequests handlerFailures jobsWaiting checkpointsUsed claimed riding rtt_s pongAge_s held_s reseeds [followerFrontTrack span speed pipe cylinder temperature]");
            for (int i = 0; i < sampleCount; i++)
            {
                var s = samples[(nextSample + samples.Length - sampleCount + i) % samples.Length];
                if (s.Time < since)
                    continue;
                writer.Write(FormattableString.Invariant($"{s.Time:F3} {s.HostTime:F3} {s.State?.ToString() ?? "Hosting"} {s.Player} {s.Players} {s.Cars} {s.Snapshots} {s.Jumps} {s.Inputs} {s.Requests} {s.Failures} {s.JobsWaiting} {s.Checkpoints} {s.Claim} {s.Riding} {s.Rtt:F3} {s.PongAge:F3} {s.Held:F3} {s.Reseeds}"));
                if (s.Follower)
                    writer.Write(FormattableString.Invariant($" {s.Track} {s.Span:F2} {s.Speed:F2} {s.Pipe:F2} {s.Cylinder:F2} {s.Temperature:F2}"));
                writer.WriteLine();
            }
            writer.WriteLine("local_s event carOrSlotOrJob indexOrOwnerOrFlag value");
            for (int i = 0; i < count; i++)
            {
                var e = events[(next + Capacity - count + i) % Capacity];
                if (e.Time >= since)
                    writer.WriteLine(FormattableString.Invariant($"{e.Time:F3} {e.Kind} {e.Id} {e.Index} {e.Value:R}"));
            }
        }

        /// <summary>Freeze the window on disconnect. Keep only the data needed by Write.</summary>
        public void Dispose()
        {
            if (local == null)
                return;
            due = 0;
            Tick();
            local.CarOwnerChanged -= Owner;
            local.CarReleasing -= Release;
            local.SimulationChanged -= Simulation;
            local.Players.Joined -= Join;
            local.Players.Left -= Leave;
            if (controls != null)
                controls.LocalControl -= Control;
            if (economy != null)
            {
                economy.MoneyChanged -= Wallet;
                economy.LocalMoney -= MoneyDelta;
            }
            if (jobs != null)
            {
                jobs.ChainChanged -= JobChanged;
                jobs.ChainRemoved -= JobRemoved;
            }
            local = null;
            client = null;
            host = null;
            controls = null;
            economy = null;
            jobs = null;
        }
    }
}
