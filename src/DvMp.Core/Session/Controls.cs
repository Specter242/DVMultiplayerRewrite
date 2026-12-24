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

        /// <summary>
        /// Sets a control of a car just taken over to what its old owner had: like
        /// <see cref="ApplyControl"/>, but nothing is done anew (a brake pulled off before is not
        /// pulled off again).
        /// </summary>
        void RestoreControl(uint car, int index, float value);

        /// <summary>A control whose use claims the train (throttle, reverser, train, independent and dynamic brake).</summary>
        bool IsDriveControl(uint car, int index);

        /// <summary>
        /// A control that takes an amount and goes back to 0 (coal onto the fire, a refill): each
        /// one counts, it has no value to share, and nothing of it is ever merged or repeated.
        /// </summary>
        bool IsImpulse(uint car, int index);

        /// <summary>A control that is on only while someone holds it (a horn, a starter).</summary>
        bool IsMomentary(uint car, int index);

        /// <summary>
        /// Where a momentary control stands once let go: 0, but 0.5 for a horn lever that sounds pushed
        /// either way (the DE2's), which sounds in full at 0.
        /// </summary>
        float Rest(uint car, int index);

        /// <summary>
        /// Changes each time the car's simulation has run (or its cab was drawn), so a control's
        /// next value can wait until the one before was seen.
        /// </summary>
        long SimulationStep(uint car);

        /// <summary>The car's readouts now, or null if it has none.</summary>
        float[] ReadReadouts(uint car);

        /// <summary>Shows readouts on a car this machine follows; the array is reused after the call.</summary>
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

        /// <summary>
        /// A car's readouts changed in a way that must not fall between two samples: a horn or a
        /// whistle began or ended.
        /// </summary>
        event Action<uint> ReadoutEdge;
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

        /// <summary>The input these values went out in before; 0 for new ones. Whoever has that one has these.</summary>
        public uint Again;
        public byte Sender;

        /// <summary>The sender's <see cref="IControlWorld.Layout"/> of the car.</summary>
        public uint Layout;
        public readonly List<ControlValue> Values = new List<ControlValue>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ControlInput);
            w.UInt(Car);
            w.UInt(Seq);
            w.UInt(Again);
            w.Byte(Sender);
            w.UInt(Layout);
            ControlState.WriteValues(w, Values);
        }

        public static ControlInput Read(NetReader r)
        {
            var m = new ControlInput { Car = r.UInt(), Seq = r.UInt(), Again = r.UInt(), Sender = r.Byte(), Layout = r.UInt() };
            ControlState.ReadValues(r, m.Values);
            return m;
        }
    }

    /// <summary>
    /// The owner's control values of one car (changed ones, or all at a join), in the order they
    /// came (a control pressed and let go is there twice), with the newest input sequence it
    /// applied from each player, so a crew member's lever waits for its own.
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

        /// <summary>When the owner read them (host time): followers draw them between samples.</summary>
        public double HostTime;

        /// <summary>A hash of the owner's control values now and then, else 0: a follower that differs asks for them.</summary>
        public uint Digest;

        /// <summary>A sound began or ended (<see cref="IControlWorld.ReadoutEdge"/>): however far the receiver is, it goes.</summary>
        public bool Edge;
        public float[] Values = Array.Empty<float>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Readouts);
            w.UInt(Car);
            w.UInt(Epoch);
            w.Byte(Sender);
            w.UInt(Layout);
            w.Double(HostTime);
            w.UInt(Digest);
            w.Bool(Edge);
            w.UShort((ushort)Values.Length);
            foreach (var v in Values)
            {
                w.Float(v);
            }
        }

        public static Readouts Read(NetReader r)
        {
            var m = new Readouts { Car = r.UInt(), Epoch = r.UInt(), Sender = r.Byte(), Layout = r.UInt(), HostTime = r.Double(), Digest = r.UInt(), Edge = r.Bool() };
            if (double.IsNaN(m.HostTime) || double.IsInfinity(m.HostTime))
            {
                throw new MalformedMessageException($"readouts at {m.HostTime}");
            }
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
        public const double ReadoutInterval = 0.1;

        /// <summary>
        /// The most often a car's control state goes out, unless it acknowledges a crew member's
        /// input. A control a mod's simulation writes every tick would otherwise send a reliable
        /// message per tick to everyone; changes in between are gathered (<see cref="ControlTrail"/>).
        /// </summary>
        public const double StateInterval = 0.05;

        public const double CrewedReadoutInterval = 1.0 / 15;

        /// <summary>...and this often when they do not.</summary>
        public const double ReadoutRefresh = 2.0;

        /// <summary>An input not acknowledged in this long (s) is sent again (it was lost in a handoff)...</summary>
        public const double ResendAfter = 1.0;

        /// <summary>...this many times; then the control gives way to the owner's.</summary>
        public const int MaxResends = 3;

        /// <summary>The owner's readouts carry a digest of its controls this often (s).</summary>
        public const double DigestInterval = 1.0;

        /// <summary>Controls that differ from the owner's digest this long (s) are asked for again.</summary>
        public const double DivergedFor = 0.75;

        public const double ReleaseAfter = 10.0;

        /// <summary>What this machine keeps for one car.</summary>
        private sealed class CarSync
        {
            /// <summary>Values from other machines, waiting for the simulation (or the cab) to see the one before.</summary>
            public readonly ControlTrail In = new ControlTrail();

            /// <summary>The owner's changes for everyone, or a follower's inputs for the owner.</summary>
            public readonly ControlTrail Out = new ControlTrail();

            /// <summary>The simulation step each control last took a value from elsewhere in.</summary>
            public readonly Dictionary<int, long> TookAt = new Dictionary<int, long>();

            /// <summary>The newest input heard from each player.</summary>
            public Dictionary<byte, uint> Heard = new Dictionary<byte, uint>();

            /// <summary>What of each player's inputs the old owner had applied in the state this machine took over.</summary>
            public Dictionary<byte, uint> Handed = new Dictionary<byte, uint>();

            /// <summary>The newest inputs that came here since then.</summary>
            public readonly List<(byte player, uint seq)> Got = new List<(byte, uint)>();

            /// <summary>Who holds down each control that springs back (a horn), so it is let go if they leave.</summary>
            public readonly Dictionary<int, byte> HeldBy = new Dictionary<int, byte>();
            public readonly ReadoutTrack Shown = new ReadoutTrack();
            public double LastState = double.NegativeInfinity;
            public double LastInput = double.NegativeInfinity;

            public bool AckDue;
            public bool FullDue;

            /// <summary>A sound began or ended: readouts go out at the next tick.</summary>
            public bool Edge;
            public double NextReadouts, NextRefresh, NextDigest;
            public float[] LastReadouts;

            /// <summary>The control layout the values kept here are numbered by.</summary>
            public uint Layout;
            public uint Theirs, Asked;
            public double TheirsSince;
        }

        private sealed class PendingValue
        {
            public float Value;

            /// <summary>The input that carries it; <see cref="Unsent"/> until it goes out.</summary>
            public uint Seq = Unsent;

            /// <summary>The input that carried it before that one; 0 if none did.</summary>
            public uint Before;
            public double Since;
            public int Resends;

            /// <summary>Counts this player's moves: the order they were made in, whenever they are sent.</summary>
            public long Made;
        }

        private long moves, arrivals;

        /// <summary>Cars that may have something in <see cref="CarSync.In"/>, and followed ones that may in <see cref="CarSync.Out"/>.</summary>
        private readonly HashSet<uint> arriving = new HashSet<uint>(), outgoing = new HashSet<uint>();

        /// <summary>What waits in those, over all cars in order.</summary>
        private readonly List<(long order, uint car)> queue = new List<(long, uint)>();

        private const uint Unsent = uint.MaxValue;

        /// <summary>Inputs kept for a train on its way here or paused; past it they are dropped, and sent again.</summary>
        private const int MaxEarly = 1200;

        /// <summary>Inputs remembered per car to know one sent again.</summary>
        private const int MaxGot = 256;

        /// <summary>Set while <see cref="TakeWaiting"/> applies a value: what it sets off on joined locos took this step too.</summary>
        private bool taking;

        private readonly Action<Channel, byte[]> uplink;
        private readonly Func<byte> self;
        private readonly Func<uint, CarRecord> record;
        private readonly Action<uint> claim;
        private readonly Action release;
        private readonly Func<uint, uint, bool> sameTrain;
        private readonly NetWriter writer = new NetWriter(256);
        private readonly Dictionary<uint, CarSync> sync = new Dictionary<uint, CarSync>();
        private readonly Dictionary<(uint car, int index), PendingValue> pending = new Dictionary<(uint, int), PendingValue>();

        /// <summary>Inputs for cars this machine owns but does not simulate yet, in the order they came: a lever drives every joined loco, so order counts across cars.</summary>
        private readonly List<ControlInput> early = new List<ControlInput>();
        private readonly HashSet<(uint car, uint theirs)> layoutLogged = new HashSet<(uint, uint)>();
        private readonly ILog log;
        private readonly Action<string> notice;
        private readonly List<uint> ticking = new List<uint>();
        private readonly HashSet<uint> relisted = new HashSet<uint>();
        private IControlWorld world;
        private bool applying;
        private uint seq;
        private double now;
        private uint claimed;
        private double offClaimedSince = double.NaN;

        internal void SeedSequence(uint lastInput) => seq = lastInput;

        internal ControlReplica(Action<Channel, byte[]> uplink, Func<byte> self, Func<uint, CarRecord> record, Action<uint> claim, Action release, ILog log = null, Action<string> notice = null, Func<uint, uint, bool> sameTrain = null)
        {
            this.log = log ?? new NullLog();
            this.notice = notice;
            this.uplink = uplink;
            this.self = self;
            this.record = record;
            this.claim = claim;
            this.release = release;
            this.sameTrain = sameTrain ?? ((a, b) => false);
        }

        public IControlWorld World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalControl -= OnLocalControl;
                    world.ReadoutEdge -= OnReadoutEdge;
                }
                world = value;
                if (world != null)
                {
                    world.LocalControl += OnLocalControl;
                    world.ReadoutEdge += OnReadoutEdge;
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

        /// <summary>Inputs sent again because nobody acknowledged them (for the log and tests).</summary>
        public int Resent { get; private set; }

        /// <summary>Times a car's controls were asked for again because they differed from the owner's.</summary>
        public int Repairs { get; private set; }

        private CarSync Sync(uint car)
        {
            if (!sync.TryGetValue(car, out var c))
            {
                sync[car] = c = new CarSync();
            }
            CheckLayout(car, c);
            return c;
        }

        /// <summary>The car was listed afresh with other numbers: what waits by the old ones would move other levers.</summary>
        private void CheckLayout(uint car, CarSync c)
        {
            uint layout = world?.Layout(car) ?? 0;
            if (layout == 0 || layout == c.Layout)
            {
                return;
            }
            if (c.Layout != 0)
            {
                c.In.Clear();
                c.Out.Clear();
                c.TookAt.Clear();
                c.HeldBy.Clear();
                c.Shown.Clear();
                c.FullDue = true;
                ForgetPending(car);
            }
            c.Layout = layout;
        }

        /// <summary>
        /// Loads a car's own state here. The game's loading writes levers and brakes, and says so as
        /// if someone moved them: that is no input.
        /// </summary>
        internal void Load(ITrainWorld trains, CarState state) => Quietly(() => trains.ApplyHandoff(state));

        /// <summary>Starts a car's simulation here; what that writes is no input either.</summary>
        internal void Start(ITrainWorld trains, uint car) => Quietly(() => trains.SetSimulated(car, true));

        private void Quietly(Action act)
        {
            bool outer = applying;
            applying = true;
            try
            {
                act();
            }
            finally
            {
                applying = outer;
            }
        }

        private void OnReadoutEdge(uint car)
        {
            if (record(car)?.Simulated == true)
            {
                Sync(car).Edge = true;
            }
        }

        internal void PlayerLeft(byte player)
        {
            early.RemoveAll(input => input.Sender == player);
            foreach (var kv in sync)
            {
                var c = kv.Value;
                c.Heard.Remove(player);
                c.In.Disown(player);
                foreach (var index in c.HeldBy.Where(h => h.Value == player).Select(h => h.Key).ToList())
                {
                    // A horn held by a player whose game dropped out would sound for good.
                    c.HeldBy.Remove(index);
                    if (world != null && record(kv.Key)?.Simulated == true)
                    {
                        c.In.Add(index, world.Rest(kv.Key, index), order: ++arrivals);
                        arriving.Add(kv.Key);
                    }
                }
            }
        }

        private void OnLocalControl(uint car, int index, float value)
        {
            if (world == null)
            {
                return;
            }
            var r = record(car);
            if (r == null)
            {
                return;
            }
            bool impulse = world.IsImpulse(car, index);
            if (applying)
            {
                // What another machine's value set off here (a multiple-unit cable, a breaker): the
                // owner tells everyone; a follower's own game did as the owner's.
                if (!impulse && (taking || r.Simulated))
                {
                    var set = Sync(car);
                    if (taking)
                    {
                        set.TookAt[index] = world.SimulationStep(car);
                    }
                    if (r.Simulated)
                    {
                        set.Out.Add(index, value, order: ++moves);
                    }
                }
                return;
            }
            if (claimed != car && world.IsDriveControl(car, index) && !(claimed != 0 && sameTrain(claimed, car)))
            {
                claimed = car;
                offClaimedSince = double.NaN;
                claim(car);
            }
            var c = Sync(car);
            if (impulse)
            {
                // The simulation takes the amount and sets the port back to 0, which nobody did.
                if (!r.Simulated && value != 0)
                {
                    c.Out.Add(index, value, impulse: true, order: ++moves);
                    outgoing.Add(car);
                    SendInputs();
                }
                return;
            }
            // Older values from elsewhere, not shown yet, give way to this hand.
            c.In.Drop(index);
            foreach (var m in early)
            {
                if (m.Car == car && m.Layout == c.Layout)
                {
                    m.Values.RemoveAll(v => v.Index == index);
                }
            }
            c.Out.Add(index, value, order: ++moves);
            if (r.Simulated)
            {
                Holds(c, car, index, value, self());
                return;
            }
            if (!pending.TryGetValue((car, index), out var p))
            {
                pending[(car, index)] = p = new PendingValue();
            }
            p.Value = value;
            p.Made = moves;
            p.Seq = Unsent;
            p.Before = 0;
            p.Since = now;
            p.Resends = 0;
            outgoing.Add(car);
            if (now > c.LastInput && outgoing.Count == 1)
            {
                // At once; what else moves before the next tick goes together then, and nothing
                // overtakes what already waits on another car.
                SendInputs();
            }
        }

        /// <summary>A lever this near its rest is let go: its spring settles a hair off it.</summary>
        private const float AtRest = 0.01f;

        /// <summary>Notes who holds down a control that springs back, on the game that simulates the car.</summary>
        private void Holds(CarSync c, uint car, int index, float value, byte player)
        {
            if (!world.IsMomentary(car, index))
            {
                return;
            }
            if (Math.Abs(value - world.Rest(car, index)) > AtRest)
            {
                c.HeldBy[index] = player;
            }
            else
            {
                c.HeldBy.Remove(index);
            }
        }

        /// <summary>
        /// A car went to another player's game. <paramref name="lost"/>: this one simulated it and
        /// handed nothing over, so what waited to be told or applied is void. Otherwise this
        /// player's own moves nobody acknowledged go to the new owner at once: the old one may
        /// never have had them, and an answer to a later one would pass for an answer to these.
        /// </summary>
        internal void OwnerChanged(uint car, byte owner, bool lost)
        {
            if (owner != self())
            {
                // Inputs kept for a grant that never came.
                early.RemoveAll(m => m.Car == car);
            }
            if (!sync.TryGetValue(car, out var c))
            {
                return;
            }
            c.Shown.ChangeHands();
            if (owner == self())
            {
                return;
            }
            if (lost)
            {
                c.In.Clear();
                c.Out.Clear();
                c.HeldBy.Clear();
                c.AckDue = c.FullDue = false;
            }
            foreach (var kv in pending)
            {
                // One not sent yet still waits in Out, unless that was just emptied.
                if (kv.Key.car == car && (lost || kv.Value.Seq != Unsent))
                {
                    SendAgain(c, kv.Key.index, kv.Value);
                    outgoing.Add(car);
                }
            }
        }

        /// <summary>
        /// Queues a move nobody acknowledged once more. It names the input it went out in, so an owner
        /// that has it, whose lever may have moved since, does not take it for a new one.
        /// </summary>
        private void SendAgain(CarSync c, int index, PendingValue p)
        {
            if (p.Seq != Unsent)
            {
                p.Before = p.Seq;
            }
            p.Seq = Unsent;
            p.Since = now;
            c.Out.Add(index, p.Value, seq: p.Before, order: p.Made);
        }

        /// <summary>
        /// This player's moves on followed cars go out in the order they were made, those that go on
        /// one car after another together.
        /// </summary>
        private void SendInputs()
        {
            Collect(outgoing, car => record(car)?.Simulated == false, c => c.Out);
            var messages = new List<ControlInput>();
            ControlInput m = null;
            foreach (var (order, car) in queue)
            {
                var c = sync[car];
                int i = c.Out.IndexOf(order);
                var step = c.Out[i];
                c.Out.RemoveAt(i);
                if (m == null || m.Car != car || m.Again != step.Seq)
                {
                    m = new ControlInput { Car = car, Seq = ++seq, Again = step.Seq, Sender = self(), Layout = world.Layout(car) };
                    messages.Add(m);
                    c.LastInput = now;
                }
                m.Values.Add(new ControlValue(step.Index, step.Value));
                if (!step.Impulse && pending.TryGetValue((car, step.Index), out var p))
                {
                    p.Seq = m.Seq;
                    p.Since = now;
                }
            }
            outgoing.Clear();
            foreach (var message in messages)
            {
                Send(Channel.Reliable, message.Write);
            }
        }

        /// <summary>Fills <see cref="queue"/> with what waits on those of <paramref name="cars"/> that <paramref name="of"/> takes.</summary>
        private void Collect(HashSet<uint> cars, Func<uint, bool> of, Func<CarSync, ControlTrail> trail)
        {
            queue.Clear();
            cars.RemoveWhere(car => !sync.TryGetValue(car, out var c) || trail(c).Count == 0);
            foreach (var car in cars)
            {
                if (!of(car))
                {
                    continue;
                }
                CheckLayout(car, sync[car]);
                var t = trail(sync[car]);
                for (int i = 0; i < t.Count; i++)
                {
                    queue.Add((t[i].Order, car));
                }
            }
            if (queue.Count > 1)
            {
                queue.Sort();
            }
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
                    if (early.Count < MaxEarly)
                    {
                        early.Add(m);
                    }
                }
                return;
            }
            Arrive(m);
            TakeWaitingOn(m.Car);
        }

        private void Arrive(ControlInput m)
        {
            if (!SameLayout(m.Car, m.Layout, m.Sender, "input"))
            {
                return;
            }
            var c = Sync(m.Car);
            if (c.Heard.TryGetValue(m.Sender, out var last) && m.Seq <= last)
            {
                return;
            }
            c.Heard[m.Sender] = m.Seq;
            bool own = m.Sender == self();
            // Applied here or by the old owner already: what the lever has done since is newer.
            bool had = m.Again != 0 && (c.Handed.TryGetValue(m.Sender, out var handed) && m.Again <= handed || c.Got.Contains((m.Sender, m.Again)));
            c.Got.Add((m.Sender, m.Seq));
            if (c.Got.Count > MaxGot)
            {
                c.Got.RemoveAt(0);
            }
            int count = world.ControlCount(m.Car);
            foreach (var v in m.Values)
            {
                if (v.Index >= count)
                {
                    continue;
                }
                bool impulse = world.IsImpulse(m.Car, v.Index);
                // This player's own input, sent just before the train came here: the control has
                // stood at it, or at something newer, all along. Coal thrown in is still to come.
                if (own && !impulse)
                {
                    continue;
                }
                if (had && !impulse)
                {
                    // Its sender shows its own value until this answer.
                    c.Out.Add(v.Index, world.Control(m.Car, v.Index), order: ++moves);
                    continue;
                }
                if (!impulse)
                {
                    c.In.Standing(v.Index, world.Control(m.Car, v.Index));
                    Holds(c, m.Car, v.Index, v.Value, m.Sender);
                }
                c.In.Add(v.Index, v.Value, impulse, m.Sender, m.Seq, ++arrivals);
                arriving.Add(m.Car);
            }
            c.AckDue |= !own;
        }

        /// <summary>
        /// Applies what other machines sent, each control's next value only once the simulation has
        /// run with the one before: a starter pressed and let go within one slow frame, or in two
        /// messages the network brought together, was otherwise never pressed at all. All of a train's
        /// values keep the order they came in: one loco's lever also moves the ones joined to it, and
        /// a cable unplugged ends that. Impulses alone neither wait for the levers nor hold them up.
        /// </summary>
        /// <param name="all">Everything now, however often a control changes.</param>
        /// <param name="owner">These cars are this machine's, though it may have paused them.</param>
        private void TakeWaiting(Func<uint, bool> of, bool all = false, bool owner = false)
        {
            if (arriving.Count == 0)
            {
                return;
            }
            Collect(arriving, of, c => c.In);
            if (queue.Count == 0)
            {
                return;
            }
            var held = new HashSet<(uint, int)>();
            var behind = new List<uint>();
            var blocked = new Dictionary<uint, bool>();
            bool Behind(uint car)
            {
                if (behind.Count == 0)
                {
                    return false;
                }
                if (!blocked.TryGetValue(car, out bool it))
                {
                    blocked[car] = it = behind.Any(other => other == car || sameTrain(other, car));
                }
                return it;
            }
            applying = true;
            try
            {
                foreach (var (order, car) in queue)
                {
                    var c = sync[car];
                    int i = c.In.IndexOf(order);
                    if (i < 0)
                    {
                        continue;
                    }
                    var s = c.In[i];
                    long step = world.SimulationStep(car);
                    // The same value again changes nothing: a joined loco's own copy of what its leader set.
                    if (!all && (held.Contains((car, s.Index))
                        || c.TookAt.TryGetValue(s.Index, out var at) && at == step && (s.Impulse || world.Control(car, s.Index) != s.Value)
                        || !s.Impulse && Behind(car)))
                    {
                        held.Add((car, s.Index));
                        if (!s.Impulse && !behind.Contains(car))
                        {
                            behind.Add(car);
                            blocked.Clear();
                        }
                        continue;
                    }
                    c.In.RemoveAt(i);
                    blocked.Clear();
                    if (s.Index >= world.ControlCount(car))
                    {
                        continue;
                    }
                    bool mine = owner || record(car)?.Simulated == true;
                    c.TookAt[s.Index] = step;
                    c.AckDue |= mine && s.Seq != 0;
                    taking = true;
                    world.ApplyControl(car, s.Index, s.Value);
                    taking = false;
                    if (mine && !s.Impulse)
                    {
                        c.Out.Add(s.Index, s.Value, order: ++moves);
                    }
                    else if (!s.Impulse)
                    {
                        // A press here from now on starts from this.
                        c.Out.Standing(s.Index, s.Value);
                    }
                }
            }
            finally
            {
                applying = taking = false;
            }
        }

        /// <summary>On this car, and what came for its train before.</summary>
        private void TakeWaitingOn(uint car) => TakeWaiting(other => other == car || sameTrain(other, car));

        /// <summary>The newest input of each player this machine has applied whole.</summary>
        private static List<(byte player, uint seq)> Acks(CarSync c) =>
            c.Heard.Select(h => (h.Key, c.In.OldestSeq(h.Key) is uint waiting && waiting != 0 ? waiting - 1 : h.Value)).ToList();

        /// <summary>
        /// Everything other machines sent for these cars applies now (they are about to be captured),
        /// also what came while this game was paused: nobody else ever hears of that.
        /// </summary>
        internal void ApplyWaiting(ICollection<uint> cars)
        {
            if (world == null)
            {
                return;
            }
            var here = cars.Where(car => record(car) is CarRecord r && (r.Simulated || r.Suspended != null)).ToList();
            ArriveEarly(here);
            TakeWaiting(here.Contains, all: true, owner: true);
        }

        private void ArriveEarly(ICollection<uint> cars)
        {
            var ready = early.Where(m => cars.Contains(m.Car)).ToList();
            early.RemoveAll(m => cars.Contains(m.Car));
            foreach (var m in ready)
            {
                Arrive(m);
            }
        }

        /// <summary>
        /// A state taken over without its owner (its game dropped out): what that player held down,
        /// a horn or a starter, is let go. Another crew member still holding it presses it again.
        /// </summary>
        internal void LetGo(CarState s)
        {
            if (world == null || s.Controls == null || s.ControlLayout == 0 || s.ControlLayout != world.Layout(s.NetId))
            {
                return;
            }
            s.Controls = (float[])s.Controls.Clone();
            s.ControlHolders = null;
            for (int i = 0; i < s.Controls.Length; i++)
            {
                if (world.IsMomentary(s.NetId, i))
                {
                    s.Controls[i] = world.Rest(s.NetId, i);
                }
            }
        }

        /// <summary>
        /// A departed player's input for a train still changing hands, without what it held down:
        /// nobody would let that go. Null if nothing is left of it.
        /// </summary>
        internal ControlInput WithoutHolds(ControlInput m)
        {
            if (world == null || m.Layout == 0 || m.Layout != world.Layout(m.Car))
            {
                return null;
            }
            m.Values.RemoveAll(v => world.IsMomentary(m.Car, v.Index));
            return m.Values.Count > 0 ? m : null;
        }

        /// <summary>Lets go of one control in values on their way to another game.</summary>
        internal void LetGo(CarState s, int index)
        {
            bool known = world != null && s.ControlLayout != 0 && s.ControlLayout == world.Layout(s.NetId);
            s.Controls[index] = known ? world.Rest(s.NetId, index) : 0;
        }

        /// <summary>The old owner hands the car over: its control values and acknowledgments go with it.</summary>
        internal void FillHandoff(CarState s)
        {
            if (world != null && sync.TryGetValue(s.NetId, out var c))
            {
                FillControls(s);
                c.Out.Clear();
                c.AckDue = false;
                c.FullDue = false;
                c.HeldBy.Clear();
                c.Shown.Clear();
                // This player's own moves (made while the game was paused) are among those values.
                ForgetPending(s.NetId);
                return;
            }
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
            s.ControlAcks = sync.TryGetValue(s.NetId, out var c) ? Acks(c) : new List<(byte, uint)>();
            s.ControlHolders = c != null ? c.HeldBy.Select(h => ((ushort)h.Key, h.Value)).ToList() : new List<(ushort, byte)>();
        }

        /// <summary>
        /// The new owner takes the handed-over control values. Once every car of the train has its own,
        /// <see cref="TakeOwnMoves"/> puts its player's unacknowledged ones on top.
        /// </summary>
        internal void TakeHandoff(CarState s)
        {
            if (world == null || s.Controls == null)
            {
                return;
            }
            // Refused values leave the game's own (from the handed-over simulation state). An owner
            // that had not listed the car's controls hands over none. Asked first: the car may be
            // listed afresh to match.
            bool same = s.Controls.Length > 0 && SameLayout(s.NetId, s.ControlLayout, null, "handoff");
            var c = Sync(s.NetId);
            c.Heard = new Dictionary<byte, uint>();
            foreach (var (player, n) in s.ControlAcks ?? new List<(byte, uint)>())
            {
                c.Heard[player] = n;
            }
            c.Handed = new Dictionary<byte, uint>(c.Heard);
            c.Got.Clear();
            c.Heard.TryGetValue(self(), out uint mine);
            c.In.Clear();
            c.TookAt.Clear();
            c.Shown.Clear();
            c.HeldBy.Clear();
            int given = same ? Math.Min(world.ControlCount(s.NetId), s.Controls.Length) : 0;
            applying = true;
            try
            {
                for (int i = 0; i < given; i++)
                {
                    if (world.IsImpulse(s.NetId, i))
                    {
                        continue;
                    }
                    if (pending.TryGetValue((s.NetId, i), out var p) && Missed(p, mine))
                    {
                        // This player's own move has not reached the old owner: it stands. Set again,
                        // since the game's own state, just loaded, may have put an older value there.
                        world.RestoreControl(s.NetId, i, p.Value);
                        continue;
                    }
                    world.RestoreControl(s.NetId, i, s.Controls[i]);
                    foreach (var (index, player) in s.ControlHolders ?? new List<(ushort, byte)>())
                    {
                        if (index == i)
                        {
                            Holds(c, s.NetId, i, s.Controls[i], player);
                        }
                    }
                }
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>
        /// This player's moves that had not reached the old owner of these cars stand, in the order they
        /// were made. Again once the whole train has its owner's values: the lever of a loco restored
        /// later undid them on the ones joined to it.
        /// </summary>
        internal void TakeOwnMoves(ICollection<uint> cars)
        {
            if (world == null)
            {
                return;
            }
            applying = true;
            try
            {
                foreach (var kv in pending.Where(p => cars.Contains(p.Key.car)).OrderBy(p => p.Value.Made).ToList())
                {
                    var (car, index) = kv.Key;
                    var c = Sync(car);
                    c.Heard.TryGetValue(self(), out uint mine);
                    if (Missed(kv.Value, mine) && index < world.ControlCount(car) && pending.ContainsKey(kv.Key))
                    {
                        if (world.Control(car, index) != kv.Value.Value)
                        {
                            world.RestoreControl(car, index, kv.Value.Value);
                        }
                        Holds(c, car, index, kv.Value.Value, self());
                    }
                }
                foreach (var car in cars)
                {
                    var c = Sync(car);
                    int count = world.ControlCount(car);
                    for (int i = 0; i < c.Out.Count; i++)
                    {
                        // Thrown in here and not sent yet: now this machine's own to carry out.
                        if (c.Out[i].Impulse && c.Out[i].Index < count)
                        {
                            world.ApplyControl(car, c.Out[i].Index, c.Out[i].Value);
                        }
                    }
                    c.Out.Clear();
                    ForgetPending(car);
                }
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>Whether an owner that heard this player's inputs up to <paramref name="heard"/> never had this move.</summary>
        private static bool Missed(PendingValue p, uint heard) => p.Seq > heard && (p.Before == 0 || p.Before > heard);

        private void ForgetPending(uint car)
        {
            foreach (var key in pending.Keys.Where(k => k.car == car).ToList())
            {
                pending.Remove(key);
            }
        }

        /// <summary>
        /// This machine now simulates these cars, all of them restored: inputs that came early apply,
        /// and their controls go to everyone.
        /// </summary>
        internal void OnGranted(ICollection<uint> cars)
        {
            if (world != null)
            {
                ArriveEarly(cars);
                TakeWaiting(car => cars.Any(granted => granted == car || sameTrain(granted, car)));
                foreach (var car in cars)
                {
                    // This player's own moves (made while the game was paused) stand: it owns the car.
                    ForgetPending(car);
                }
            }
            SendFullState(cars);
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
            var c = Sync(m.Car);
            int count = world.ControlCount(m.Car);
            foreach (var v in m.Values)
            {
                if (v.Index >= count || world.IsImpulse(m.Car, v.Index)
                    || pending.TryGetValue((m.Car, v.Index), out var p) && p.Seq > acked)
                {
                    continue;
                }
                c.In.Standing(v.Index, world.Control(m.Car, v.Index));
                c.In.Add(v.Index, v.Value, order: ++arrivals);
                arriving.Add(m.Car);
            }
            foreach (var key in pending.Keys.Where(k => k.car == m.Car && pending[k].Seq <= acked).ToList())
            {
                pending.Remove(key);
            }
            TakeWaitingOn(m.Car);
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
            var c = Sync(m.Car);
            if (c.Shown.Add(m.HostTime, m.Values, now) && m.Digest != 0)
            {
                CompareDigest(m.Car, c, m.Digest);
            }
        }

        /// <summary>
        /// Whether this machine shows the controls the owner has. A difference that lasts, with
        /// nothing on its way, is one no message will mend: the owner is asked for all of them.
        /// Once per digest, so a control this game cannot set (a hose with nothing in reach) does
        /// not ask for ever.
        /// </summary>
        private void CompareDigest(uint car, CarSync c, uint theirs)
        {
            if (c.In.Count > 0 || c.Out.Count > 0 || pending.Keys.Any(k => k.car == car))
            {
                c.Theirs = 0;
                return;
            }
            if (theirs == Digest(car))
            {
                c.Theirs = c.Asked = 0;
                return;
            }
            if (c.Theirs != theirs)
            {
                c.Theirs = theirs;
                c.TheirsSince = now;
                return;
            }
            if (now - c.TheirsSince >= DivergedFor && c.Asked != theirs)
            {
                AskAll(car, c, theirs, "differ from its owner's");
            }
        }

        private void AskAll(uint car, CarSync c, uint digest, string why)
        {
            c.Asked = digest;
            Repairs++;
            log.Info($"car {car}: controls here {why}; asked for all of them");
            Send(Channel.Reliable, w =>
            {
                w.Byte((byte)MsgType.RefreshControls);
                w.UInt(car);
            });
        }

        /// <summary>A hash of the car's control values, to a fiftieth; never 0.</summary>
        private uint Digest(uint car)
        {
            uint h = 2166136261;
            int count = world.ControlCount(car);
            for (int i = 0; i < count; i++)
            {
                if (world.IsImpulse(car, i))
                {
                    continue;
                }
                double v = world.Control(car, i);
                int q = double.IsNaN(v) ? 1 : v > 1e6 ? int.MaxValue : v < -1e6 ? int.MinValue : (int)Math.Round(v * 50);
                h = unchecked((h ^ (uint)q) * 16777619);
            }
            return h == 0 ? 1 : h;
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

        /// <summary>
        /// Every control of these cars goes out with the next state (a player joined, or the host
        /// spawned them and set some, such as a handbrake, before anyone was told about them).
        /// </summary>
        internal void SendFullState(IEnumerable<uint> simulatedCars)
        {
            foreach (var car in simulatedCars)
            {
                var c = Sync(car);
                c.FullDue = true;
                c.NextReadouts = 0;
                c.LastReadouts = null;
            }
        }

        internal void Forget(uint car)
        {
            sync.Remove(car);
            early.RemoveAll(m => m.Car == car);
            layoutLogged.RemoveWhere(k => k.car == car);
            relisted.Remove(car);
            ForgetPending(car);
            if (claimed == car)
            {
                claimed = 0;
                release();
            }
        }

        /// <summary>Host time went back (the guest's clock re-seeded): ages count from <paramref name="hostTime"/> at most.</summary>
        internal void Rebase(double hostTime)
        {
            now = Math.Min(now, hostTime);
            if (!double.IsNaN(offClaimedSince))
            {
                offClaimedSince = Math.Min(offClaimedSince, hostTime);
            }
            foreach (var p in pending.Values)
            {
                p.Since = Math.Min(p.Since, hostTime);
            }
            foreach (var c in sync.Values)
            {
                c.LastState = c.LastInput = double.NegativeInfinity;
                c.NextReadouts = c.NextRefresh = c.NextDigest = 0;
                c.TheirsSince = Math.Min(c.TheirsSince, hostTime);
                c.Shown.Clear();
            }
        }

        /// <summary>
        /// Sends what changed on cars this machine simulates, and this player's inputs for the
        /// rest; shows what arrived; ends a claim the player walked away from.
        /// <paramref name="onClaimedTrain"/> says whether the player is on the claimed car's train now.
        /// </summary>
        internal void Tick(double hostNow, IEnumerable<CarRecord> cars, Func<uint, bool> onClaimedTrain, Func<uint, bool> crewed = null)
        {
            now = hostNow;
            if (world == null)
            {
                return;
            }
            ResendLost();
            ticking.Clear();
            ticking.AddRange(sync.Keys);
            TakeWaiting(car => record(car) != null);
            foreach (uint car in ticking)
            {
                var r = record(car);
                if (r == null || !sync.TryGetValue(car, out var c))
                {
                    continue;
                }
                CheckLayout(car, c);
                if (r.Simulated)
                {
                    SendState(r, c);
                    continue;
                }
                c.FullDue = c.AckDue = false;
                var shown = c.Shown.Sample(hostNow);
                if (shown != null && world.Layout(car) != 0)
                {
                    // Layout 0: this game lost the car since they came.
                    world.ApplyReadouts(car, shown);
                }
            }
            if (outgoing.Count > 0)
            {
                SendInputs();
            }
            foreach (var r in cars)
            {
                if (r.Simulated && !r.Pending)
                {
                    SendReadouts(r, crewed);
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

        private void ResendLost()
        {
            if (pending.Count == 0)
            {
                return;
            }
            foreach (var kv in pending.Where(p => p.Value.Seq != Unsent && now - p.Value.Since > ResendAfter).ToList())
            {
                var (car, index) = kv.Key;
                var p = kv.Value;
                var c = Sync(car);
                if (p.Resends >= MaxResends)
                {
                    pending.Remove(kv.Key);
                    if (!pending.Keys.Any(k => k.car == car))
                    {
                        AskAll(car, c, 0, "got no answer from its owner");
                    }
                    continue;
                }
                p.Resends++;
                Resent++;
                SendAgain(c, index, p);
                outgoing.Add(car);
            }
        }

        private void SendState(CarRecord r, CarSync c)
        {
            if (c.FullDue)
            {
                c.FullDue = false;
                int count = world.ControlCount(r.NetId);
                for (int i = 0; i < count; i++)
                {
                    if (!world.IsImpulse(r.NetId, i))
                    {
                        c.Out.Add(i, world.Control(r.NetId, i), order: ++moves);
                    }
                }
            }
            if (!c.AckDue && (c.Out.Count == 0 || now - c.LastState < StateInterval && now >= c.LastState))
            {
                return;
            }
            c.LastState = now;
            c.AckDue = false;
            var m = new ControlState { Car = r.NetId, Epoch = r.Epoch, Sender = self(), Layout = world.Layout(r.NetId) };
            var last = new Dictionary<int, float>();
            while (c.Out.Count > 0)
            {
                var step = c.Out[0];
                m.Values.Add(new ControlValue(step.Index, step.Value));
                last[step.Index] = step.Value;
                c.Out.RemoveAt(0);
            }
            foreach (var kv in last)
            {
                // A control that did not take the value (blocked), or moved on without saying so.
                float stands = world.Control(r.NetId, kv.Key);
                if (stands != kv.Value)
                {
                    m.Values.Add(new ControlValue(kv.Key, stands));
                }
            }
            m.Acks.AddRange(Acks(c));
            Send(Channel.Reliable, m.Write);
        }

        private void SendReadouts(CarRecord r, Func<uint, bool> crewed)
        {
            var c = Sync(r.NetId);
            if (now < c.NextReadouts && !c.Edge)
            {
                return;
            }
            var values = world.ReadReadouts(r.NetId);
            if (values == null || values.Length == 0)
            {
                // A car without readouts (a wagon) is not asked again for a while.
                c.NextReadouts = now + ReadoutRefresh;
                return;
            }
            double interval = crewed != null && crewed(r.NetId) ? CrewedReadoutInterval : ReadoutInterval;
            c.NextReadouts = now + interval;
            bool edge = c.Edge;
            c.Edge = false;
            bool changed = edge || c.LastReadouts == null || c.LastReadouts.Length != values.Length || Changed(c.LastReadouts, values);
            if (!changed && now < c.NextRefresh)
            {
                return;
            }
            // The last of a change goes twice: lost, an engine shut down would run on for a while.
            c.NextRefresh = now + (changed ? interval : ReadoutRefresh);
            c.LastReadouts = values;
            uint digest = 0;
            if (now >= c.NextDigest && c.In.Count == 0 && c.Out.Count == 0 && !c.FullDue)
            {
                c.NextDigest = now + DigestInterval;
                digest = Digest(r.NetId);
            }
            Send(Channel.Unreliable, new Readouts { Car = r.NetId, Epoch = r.Epoch, Sender = self(), Layout = world.Layout(r.NetId), HostTime = now, Digest = digest, Edge = edge, Values = values }.Write);
        }

        private static bool Changed(float[] a, float[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].Equals(b[i]))
                {
                    continue;
                }
                if (float.IsNaN(a[i]) || float.IsInfinity(a[i]))
                {
                    return true;
                }
                float d = Math.Abs(a[i] - b[i]);
                if (float.IsNaN(d) || d > 1e-4f && d > Math.Abs(a[i]) * 0.002f)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
