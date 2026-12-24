using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Net;
using DvMp.Core.Replication;

namespace DvMp.Core.Session
{
    public interface IControlWorld
    {
        /// <summary>How many controls a networked car has; 0 for none or an unknown car.</summary>
        int ControlCount(uint car);

        float Control(uint car, int index);

        /// <summary>Sets a control for the session; must not raise <see cref="LocalControl"/>.</summary>
        void ApplyControl(uint car, int index, float value);

        /// <summary>A control whose use claims the train (throttle, reverser, train, independent and dynamic brake).</summary>
        bool IsDriveControl(uint car, int index);

        /// <summary>The car's readouts now, or null if it has none.</summary>
        float[] ReadReadouts(uint car);

        /// <summary>Shows readouts on a car this machine follows.</summary>
        void ApplyReadouts(uint car, float[] values);

        /// <summary>
        /// A hash of the car's control and readout names, in index order: alike on every machine
        /// for the same car, so values sent by index land on the same ports. 0 when not known yet.
        /// </summary>
        uint Layout(uint car);

        /// <summary>The car's control and readout names, for the log when two machines' layouts differ.</summary>
        string LayoutText(uint car);

        /// <summary>Lists the car's controls and readouts afresh (a mod may add ports after they were first listed).</summary>
        void Relist(uint car);

        /// <summary>This machine's player (or a gadget, the keyboard, a remote) moved a control: car, index, value.</summary>
        event Action<uint, int, float> LocalControl;
    }

    /// <summary>Control values of one car, as index and value pairs.</summary>
    public struct ControlValue
    {
        public ushort Index;
        public float Value;

        public ControlValue(int index, float value)
        {
            Index = (ushort)index;
            Value = value;
        }
    }

    public sealed class ControlInput
    {
        public const int MaxValues = 4096;

        public uint Car;
        public uint Seq;
        public byte Sender;

        /// <summary>The sender's <see cref="IControlWorld.Layout"/> of the car.</summary>
        public uint Layout;
        public readonly List<ControlValue> Values = new List<ControlValue>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ControlInput);
            w.UInt(Car);
            w.UInt(Seq);
            w.Byte(Sender);
            w.UInt(Layout);
            ControlState.WriteValues(w, Values);
        }

        public static ControlInput Read(NetReader r)
        {
            var m = new ControlInput { Car = r.UInt(), Seq = r.UInt(), Sender = r.Byte(), Layout = r.UInt() };
            ControlState.ReadValues(r, m.Values);
            return m;
        }
    }

    /// <summary>
    /// The owner's control values of one car (changed ones, or all at a join), with the newest
    /// input sequence it applied from each player, so a crew member's lever waits for its own.
    /// </summary>
    public sealed class ControlState
    {
        public uint Car;
        public uint Epoch;
        public byte Sender;

        /// <summary>The sender's <see cref="IControlWorld.Layout"/> of the car.</summary>
        public uint Layout;
        public readonly List<ControlValue> Values = new List<ControlValue>();
        public readonly List<(byte player, uint seq)> Acks = new List<(byte, uint)>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ControlState);
            w.UInt(Car);
            w.UInt(Epoch);
            w.Byte(Sender);
            w.UInt(Layout);
            WriteValues(w, Values);
            w.Byte((byte)Acks.Count);
            foreach (var (player, seq) in Acks)
            {
                w.Byte(player);
                w.UInt(seq);
            }
        }

        public static ControlState Read(NetReader r)
        {
            var m = new ControlState { Car = r.UInt(), Epoch = r.UInt(), Sender = r.Byte(), Layout = r.UInt() };
            ReadValues(r, m.Values);
            int n = r.Byte();
            for (int i = 0; i < n; i++)
            {
                m.Acks.Add((r.Byte(), r.UInt()));
            }
            return m;
        }

        internal static void WriteValues(NetWriter w, List<ControlValue> values)
        {
            w.UShort((ushort)values.Count);
            foreach (var v in values)
            {
                w.UShort(v.Index);
                w.Float(v.Value);
            }
        }

        internal static void ReadValues(NetReader r, List<ControlValue> values)
        {
            int n = r.Count(ControlInput.MaxValues);
            for (int i = 0; i < n; i++)
            {
                var v = new ControlValue { Index = r.UShort(), Value = r.Float() };
                // Infinity is a real port value (drive-1: two DE2 external-input ports hold it); NaN never is.
                if (float.IsNaN(v.Value))
                {
                    throw new MalformedMessageException($"control {v.Index} value {v.Value}");
                }
                values.Add(v);
            }
        }
    }

    public sealed class Readouts
    {
        public const int MaxValues = 4096;

        public uint Car;
        public uint Epoch;
        public byte Sender;

        /// <summary>The sender's <see cref="IControlWorld.Layout"/> of the car.</summary>
        public uint Layout;
        public float[] Values = Array.Empty<float>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Readouts);
            w.UInt(Car);
            w.UInt(Epoch);
            w.Byte(Sender);
            w.UInt(Layout);
            w.UShort((ushort)Values.Length);
            foreach (var v in Values)
            {
                w.Float(v);
            }
        }

        public static Readouts Read(NetReader r)
        {
            var m = new Readouts { Car = r.UInt(), Epoch = r.UInt(), Sender = r.Byte(), Layout = r.UInt() };
            int n = r.Count(MaxValues);
            m.Values = new float[n];
            for (int i = 0; i < n; i++)
            {
                m.Values[i] = r.Float();
            }
            return m;
        }
    }

    public sealed class ControlReplica
    {
        /// <summary>Readouts of a car the owner simulates go out this often (s) while they change...</summary>
        public const double ReadoutInterval = 0.2;

        /// <summary>
        /// The most often a car's control state goes out. Some external-input ports are written by
        /// the simulation every tick (world-16: one on the S282), which would otherwise send a
        /// reliable message per tick to everyone; changes in between are gathered.
        /// </summary>
        public const double StateInterval = 0.1;

        public const double CrewedReadoutInterval = 1.0 / 15;

        /// <summary>...and this often when they do not.</summary>
        public const double ReadoutRefresh = 2.0;

        /// <summary>A local value with no acknowledgment in this long (s) gives way to the owner's (its input was lost in a handoff).</summary>
        public const double PendingTimeout = 2.0;

        public const double ReleaseAfter = 10.0;

        private readonly Action<Channel, byte[]> uplink;
        private readonly Func<byte> self;
        private readonly Func<uint, CarRecord> record;
        private readonly Action<uint> claim;
        private readonly Action release;
        private readonly NetWriter writer = new NetWriter(256);
        private readonly Dictionary<uint, HashSet<int>> dirty = new Dictionary<uint, HashSet<int>>();
        private readonly Dictionary<uint, double> lastState = new Dictionary<uint, double>();
        private readonly Dictionary<(uint car, int index), (uint seq, double since)> pending = new Dictionary<(uint, int), (uint, double)>();
        private readonly Dictionary<uint, Dictionary<byte, uint>> acks = new Dictionary<uint, Dictionary<byte, uint>>();
        private readonly Dictionary<uint, List<ControlInput>> early = new Dictionary<uint, List<ControlInput>>();
        private readonly Dictionary<uint, (double next, double refresh, float[] last)> readouts = new Dictionary<uint, (double, double, float[])>();
        private readonly HashSet<uint> fullStateDue = new HashSet<uint>();

        private readonly HashSet<uint> ackDue = new HashSet<uint>();
        private readonly HashSet<(uint car, uint theirs)> layoutLogged = new HashSet<(uint, uint)>();
        private readonly ILog log;
        private readonly Action<string> notice;
        private readonly HashSet<uint> relisted = new HashSet<uint>();
        private IControlWorld world;
        private bool applying;
        private uint seq;
        private double now;
        private uint claimed;
        private double offClaimedSince = double.NaN;

        internal void SeedSequence(uint lastInput) => seq = lastInput;

        internal void PlayerLeft(byte player)
        {
            foreach (var byPlayer in acks.Values)
            {
                byPlayer.Remove(player);
            }
            foreach (var buffered in early.Values)
            {
                buffered.RemoveAll(input => input.Sender == player);
            }
        }

        internal ControlReplica(Action<Channel, byte[]> uplink, Func<byte> self, Func<uint, CarRecord> record, Action<uint> claim, Action release, ILog log = null, Action<string> notice = null)
        {
            this.log = log ?? new NullLog();
            this.notice = notice;
            this.uplink = uplink;
            this.self = self;
            this.record = record;
            this.claim = claim;
            this.release = release;
        }

        public IControlWorld World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalControl -= OnLocalControl;
                }
                world = value;
                if (world != null)
                {
                    world.LocalControl += OnLocalControl;
                }
            }
        }

        /// <summary>The car this player claimed by driving it; 0 for none.</summary>
        public uint Claimed => claimed;

        /// <summary>
        /// The player let go of the train (<see cref="LocalReplica.ReleaseDrive"/>): its next driving
        /// control claims it again. Kept, a released claim made that player crew of the same train for
        /// good (perf-main-2: the guest's second throttle never claimed the loco it had let go).
        /// </summary>
        internal void ForgetClaim()
        {
            claimed = 0;
            offClaimedSince = double.NaN;
        }

        internal void Handover(uint car, bool driving)
        {
            if (claimed != 0 && claimed != car) return;
            claimed = driving ? car : 0;
            offClaimedSince = double.NaN;
        }

        /// <summary>Controls of followed cars that show a local value the owner has not acknowledged yet.</summary>
        public int PendingCount => pending.Count;

        private bool SimulatedHere(uint car)
        {
            var r = record(car);
            return r != null && r.Simulated;
        }

        private void OnLocalControl(uint car, int index, float value)
        {
            if (applying || world == null)
            {
                return;
            }
            var r = record(car);
            if (r == null)
            {
                return;
            }
            if (world.IsDriveControl(car, index) && claimed != car)
            {
                claimed = car;
                offClaimedSince = double.NaN;
                claim(car);
            }
            if (r.Simulated)
            {
                MarkDirty(car, index);
                return;
            }
            var m = new ControlInput { Car = car, Seq = ++seq, Sender = self(), Layout = world.Layout(car) };
            m.Values.Add(new ControlValue(index, value));
            pending[(car, index)] = (m.Seq, now);
            Send(Channel.Reliable, m.Write);
        }

        private void MarkDirty(uint car, int index)
        {
            if (!dirty.TryGetValue(car, out var set))
            {
                dirty[car] = set = new HashSet<int>();
            }
            set.Add(index);
        }

        private void Send(Channel channel, Action<NetWriter> write)
        {
            writer.Reset();
            write(writer);
            uplink(channel, writer.ToArray());
        }

        /// <summary>The owner gets a crew member's input (through the host).</summary>
        internal void OnInput(ControlInput m)
        {
            var r = record(m.Car);
            if (world == null || r == null)
            {
                return;
            }
            if (!r.Simulated)
            {
                if (r.Owner == self() && (r.Pending || r.Suspended != null))
                {
                    // Granted to this machine but not handed over yet: apply once it is.
                    if (!early.TryGetValue(m.Car, out var list))
                    {
                        early[m.Car] = list = new List<ControlInput>();
                    }
                    list.Add(m);
                }
                return;
            }
            Apply(m);
        }

        private void Apply(ControlInput m)
        {
            if (!SameLayout(m.Car, m.Layout, m.Sender, "input"))
            {
                return;
            }
            int count = world.ControlCount(m.Car);
            applying = true;
            try
            {
                foreach (var v in m.Values)
                {
                    if (v.Index < count)
                    {
                        world.ApplyControl(m.Car, v.Index, v.Value);
                        MarkDirty(m.Car, v.Index);
                    }
                }
            }
            finally
            {
                applying = false;
            }
            if (!acks.TryGetValue(m.Car, out var byPlayer))
            {
                acks[m.Car] = byPlayer = new Dictionary<byte, uint>();
            }
            if (!byPlayer.TryGetValue(m.Sender, out var last) || m.Seq > last)
            {
                byPlayer[m.Sender] = m.Seq;
            }
            if (m.Sender != self())
            {
                ackDue.Add(m.Car);
            }
        }

        /// <summary>The old owner hands the car over: its control values and acknowledgments go with it.</summary>
        internal void FillHandoff(CarState s)
        {
            dirty.Remove(s.NetId);
            ackDue.Remove(s.NetId);
            FillControls(s);
        }

        /// <summary>The car's control values and acks into <paramref name="s"/>, changing nothing here.</summary>
        internal void FillControls(CarState s)
        {
            if (world == null)
            {
                return;
            }
            int count = world.ControlCount(s.NetId);
            s.ControlLayout = world.Layout(s.NetId);
            s.Controls = new float[count];
            for (int i = 0; i < count; i++)
            {
                s.Controls[i] = world.Control(s.NetId, i);
            }
            s.ControlAcks = acks.TryGetValue(s.NetId, out var byPlayer) ? byPlayer.Select(kv => (kv.Key, kv.Value)).ToList() : new List<(byte, uint)>();
        }

        /// <summary>The new owner takes the handed-over control values, except its own player's unacknowledged ones.</summary>
        internal void TakeHandoff(CarState s)
        {
            if (world == null || s.Controls == null)
            {
                return;
            }
            uint mine = 0;
            var byPlayer = new Dictionary<byte, uint>();
            foreach (var (player, n) in s.ControlAcks ?? new List<(byte, uint)>())
            {
                byPlayer[player] = n;
                if (player == self())
                {
                    mine = n;
                }
            }
            acks[s.NetId] = byPlayer;
            // Refused values leave the game's own (from the handed-over simulation state). An owner
            // that had not listed the car's controls hands over none.
            int count = s.Controls.Length > 0 && SameLayout(s.NetId, s.ControlLayout, null, "handoff") ? Math.Min(world.ControlCount(s.NetId), s.Controls.Length) : 0;
            applying = true;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (pending.TryGetValue((s.NetId, i), out var p) && p.seq > mine)
                    {
                        // This player's own move has not reached the old owner: it stands.
                        continue;
                    }
                    world.ApplyControl(s.NetId, i, s.Controls[i]);
                }
            }
            finally
            {
                applying = false;
            }
            foreach (var key in pending.Keys.Where(k => k.car == s.NetId).ToList())
            {
                pending.Remove(key);
            }
        }

        /// <summary>This machine now simulates the car: inputs that came early apply, and its controls go to everyone.</summary>
        internal void OnGranted(uint car)
        {
            if (early.TryGetValue(car, out var list))
            {
                early.Remove(car);
                foreach (var m in list)
                {
                    Apply(m);
                }
            }
            fullStateDue.Add(car);
        }

        /// <summary>A follower gets the owner's control values.</summary>
        internal void OnState(ControlState m)
        {
            var r = record(m.Car);
            if (world == null || r == null || r.Simulated || m.Sender == self() || m.Epoch < r.Epoch)
            {
                return;
            }
            if (!SameLayout(m.Car, m.Layout, m.Sender, "state"))
            {
                return;
            }
            uint acked = 0;
            foreach (var (player, s) in m.Acks)
            {
                if (player == self())
                {
                    acked = s;
                }
            }
            int count = world.ControlCount(m.Car);
            applying = true;
            try
            {
                foreach (var v in m.Values)
                {
                    if (v.Index >= count)
                    {
                        continue;
                    }
                    if (pending.TryGetValue((m.Car, v.Index), out var p))
                    {
                        if (acked < p.seq)
                        {
                            continue;
                        }
                        pending.Remove((m.Car, v.Index));
                    }
                    world.ApplyControl(m.Car, v.Index, v.Value);
                }
            }
            finally
            {
                applying = false;
            }
            // An acknowledged input whose control did not change on the owner (refused, or the same value).
            foreach (var key in pending.Keys.Where(k => k.car == m.Car && pending[k].seq <= acked).ToList())
            {
                pending.Remove(key);
            }
        }

        internal void OnReadouts(Readouts m)
        {
            var r = record(m.Car);
            if (world == null || r == null || r.Simulated || m.Sender == self() || m.Epoch != r.Epoch)
            {
                return;
            }
            if (!SameLayout(m.Car, m.Layout, m.Sender, "readouts"))
            {
                return;
            }
            world.ApplyReadouts(m.Car, m.Values);
        }

        private bool SameLayout(uint car, uint theirs, byte? sender, string what)
        {
            uint mine = world.Layout(car);
            if (mine != 0 && mine == theirs)
            {
                return true;
            }
            if (mine == 0 || theirs == 0)
            {
                // Not listed yet on one side: nothing to apply by index.
                return false;
            }
            if (relisted.Add(car))
            {
                // Listed before a mod added its ports? Once, list it afresh.
                world.Relist(car);
                mine = world.Layout(car);
                if (mine == theirs)
                {
                    log.Info($"car {car}: its controls listed afresh match {(sender.HasValue ? $"player {sender}" : "the old owner")}'s");
                    return true;
                }
            }
            if (layoutLogged.Add((car, theirs)))
            {
                log.Warn($"car {car}: {what} from {(sender.HasValue ? $"player {sender}" : "the old owner")} refused: its control layout {theirs:x8} differs from this machine's {mine:x8} ({world.LayoutText(car)})");
                if (layoutLogged.Count(k => k.car == car) == 1)
                {
                    notice?.Invoke($"A car's controls are laid out differently here than on another player's game (car {car}): its levers and gauges are not shared. A mod or mod setting likely differs; see the log.");
                }
            }
            return false;
        }

        /// <summary>A player joined: everything this machine simulates goes out in full once.</summary>
        /// <summary>
        /// Every control of these cars goes out with the next state (a player joined, or the host
        /// spawned them and set some, such as a handbrake, before anyone was told about them).
        /// </summary>
        internal void SendFullState(IEnumerable<uint> simulatedCars)
        {
            foreach (var car in simulatedCars)
            {
                fullStateDue.Add(car);
                readouts.Remove(car);
            }
        }

        internal void Forget(uint car)
        {
            dirty.Remove(car);
            lastState.Remove(car);
            acks.Remove(car);
            early.Remove(car);
            readouts.Remove(car);
            fullStateDue.Remove(car);
            ackDue.Remove(car);
            layoutLogged.RemoveWhere(k => k.car == car);
            relisted.Remove(car);
            foreach (var key in pending.Keys.Where(k => k.car == car).ToList())
            {
                pending.Remove(key);
            }
            if (claimed == car)
            {
                claimed = 0;
                release();
            }
        }

        /// <summary>
        /// Sends what changed on cars this machine simulates; drops stale local values; ends a
        /// claim the player walked away from. <paramref name="onClaimedTrain"/> says whether the
        /// player is on the claimed car's train now.
        /// </summary>
        /// <summary>Host time went back (the guest's clock re-seeded): ages count from <paramref name="hostTime"/> at most.</summary>
        internal void Rebase(double hostTime)
        {
            now = Math.Min(now, hostTime);
            if (!double.IsNaN(offClaimedSince))
            {
                offClaimedSince = Math.Min(offClaimedSince, hostTime);
            }
            foreach (var key in pending.Keys.ToList())
            {
                var p = pending[key];
                pending[key] = (p.seq, Math.Min(p.since, hostTime));
            }
        }

        internal void Tick(double hostNow, IEnumerable<CarRecord> cars, Func<uint, bool> onClaimedTrain, Func<uint, bool> crewed = null)
        {
            now = hostNow;
            if (world == null)
            {
                return;
            }
            foreach (var car in fullStateDue.ToList())
            {
                var r = record(car);
                if (r == null || !r.Simulated)
                {
                    fullStateDue.Remove(car);
                    continue;
                }
                int count = world.ControlCount(car);
                if (!dirty.TryGetValue(car, out var set))
                {
                    dirty[car] = set = new HashSet<int>();
                }
                for (int i = 0; i < count; i++)
                {
                    set.Add(i);
                }
                fullStateDue.Remove(car);
            }
            var sent = new List<uint>();
            foreach (var kv in dirty)
            {
                var r = record(kv.Key);
                if (r == null || !r.Simulated || kv.Value.Count == 0)
                {
                    sent.Add(kv.Key);
                    continue;
                }
                if (!ackDue.Contains(kv.Key) && lastState.TryGetValue(kv.Key, out var last) && hostNow - last < StateInterval && hostNow >= last)
                {
                    continue;
                }
                lastState[kv.Key] = hostNow;
                sent.Add(kv.Key);
                var m = new ControlState { Car = kv.Key, Epoch = r.Epoch, Sender = self(), Layout = world.Layout(kv.Key) };
                foreach (var index in kv.Value.OrderBy(i => i))
                {
                    m.Values.Add(new ControlValue(index, world.Control(kv.Key, index)));
                }
                if (acks.TryGetValue(kv.Key, out var byPlayer))
                {
                    foreach (var a in byPlayer)
                    {
                        m.Acks.Add((a.Key, a.Value));
                    }
                }
                Send(Channel.Reliable, m.Write);
            }
            foreach (var car in sent)
            {
                dirty.Remove(car);
                ackDue.Remove(car);
            }

            foreach (var key in pending.Where(p => hostNow - p.Value.since > PendingTimeout).Select(p => p.Key).ToList())
            {
                pending.Remove(key);
            }

            foreach (var r in cars)
            {
                if (!r.Simulated || r.Pending)
                {
                    continue;
                }
                readouts.TryGetValue(r.NetId, out var state);
                if (hostNow < state.next)
                {
                    continue;
                }
                var values = world.ReadReadouts(r.NetId);
                if (values == null || values.Length == 0)
                {
                    // A car without readouts (a wagon) is not asked again for a while.
                    readouts[r.NetId] = (hostNow + ReadoutRefresh, hostNow + ReadoutRefresh, null);
                    continue;
                }
                double interval = crewed != null && crewed(r.NetId) ? CrewedReadoutInterval : ReadoutInterval;
                bool changed = state.last == null || state.last.Length != values.Length || Changed(state.last, values);
                if (changed || hostNow >= state.refresh)
                {
                    Send(Channel.Unreliable, new Readouts { Car = r.NetId, Epoch = r.Epoch, Sender = self(), Layout = world.Layout(r.NetId), Values = values }.Write);
                    readouts[r.NetId] = (hostNow + interval, hostNow + ReadoutRefresh, values);
                }
                else
                {
                    readouts[r.NetId] = (hostNow + interval, state.refresh, state.last);
                }
            }

            if (claimed != 0)
            {
                if (onClaimedTrain(claimed))
                {
                    offClaimedSince = double.NaN;
                }
                else if (double.IsNaN(offClaimedSince))
                {
                    offClaimedSince = hostNow;
                }
                else if (hostNow - offClaimedSince > ReleaseAfter)
                {
                    claimed = 0;
                    offClaimedSince = double.NaN;
                    release();
                }
            }
        }

        private static bool Changed(float[] a, float[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                float d = Math.Abs(a[i] - b[i]);
                if (d > 1e-4f && d > Math.Abs(a[i]) * 0.002f)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
