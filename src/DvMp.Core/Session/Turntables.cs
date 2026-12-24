using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>The game's turntables by index into their unique IDs in ordinal order (the same everywhere).</summary>
    public interface ITurntableWorld
    {
        int Count { get; }

        float Angle(int index);

        /// <summary>Shows another player's turning: sets the angle without snapping and locks this player's controls.</summary>
        void Show(int index, float angle);

        /// <summary>The turning is over: the final angle, and this player's controls back.</summary>
        void Release(int index, float angle);

        /// <summary>This machine's player (or its snapping after the lever) turned it to an angle.</summary>
        event Action<int, float> LocalTurned;
    }

    /// <summary>
    /// A turntable's angle from the player who holds its lease; final when it was released.
    /// <see cref="Lease"/> numbers the host's grants for that table, so a movement that arrives
    /// after its lease's final (another channel) is recognized as stale. 0: no lease (late join).
    /// </summary>
    public sealed class TurntableAngle
    {
        public int Index;
        public float Angle;
        public byte By;
        public bool Final;
        public uint Lease;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.TurntableAngle);
            w.UShort((ushort)Index);
            w.Float(Angle);
            w.Byte(By);
            w.Bool(Final);
            w.UInt(Lease);
        }

        public static TurntableAngle Read(NetReader r)
        {
            var m = new TurntableAngle { Index = r.UShort(), Angle = r.Float(), By = r.Byte(), Final = r.Bool(), Lease = r.UInt() };
            if (float.IsNaN(m.Angle) || float.IsInfinity(m.Angle))
            {
                throw new MalformedMessageException($"turntable {m.Index} angle {m.Angle}");
            }
            return m;
        }
    }

    public sealed class TurntableReplica
    {
        public const double StreamInterval = 1.0 / 20;

        /// <summary>A held table not turned for this long is released with its final angle.</summary>
        public const double IdleRelease = 1.0;

        private readonly RequestClient requests;
        private readonly Action<Channel, byte[]> uplink;
        private readonly Func<byte> self;
        private readonly Action<string> notice;
        private readonly HashSet<int> held = new HashSet<int>();
        private readonly HashSet<int> asking = new HashSet<int>();
        private readonly Dictionary<int, float> last = new Dictionary<int, float>();
        private readonly Dictionary<int, double> nextSend = new Dictionary<int, double>();
        private readonly Dictionary<int, double> lastTurned = new Dictionary<int, double>();

        /// <summary>The lease this player holds on a table, from the host's grant.</summary>
        private readonly Dictionary<int, uint> leaseOf = new Dictionary<int, uint>();

        /// <summary>Per table, the newest lease known to be over: its movements are stale.</summary>
        private readonly Dictionary<int, uint> closed = new Dictionary<int, uint>();

        /// <summary>
        /// Per table, the newest lease seen at all: a final of an older lease, overtaken by the next
        /// lease's movements on the other channel, must not release the table mid-turn.
        /// </summary>
        private readonly Dictionary<int, uint> newest = new Dictionary<int, uint>();
        private ITurntableWorld world;
        private double now;

        internal TurntableReplica(RequestClient requests, Action<Channel, byte[]> uplink, Func<byte> self, Action<string> notice)
        {
            this.requests = requests;
            this.uplink = uplink;
            this.self = self;
            this.notice = notice;
        }

        public ITurntableWorld World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalTurned -= OnLocalTurned;
                }
                world = value;
                if (world != null)
                {
                    world.LocalTurned += OnLocalTurned;
                }
            }
        }

        public bool Holds(int index) => held.Contains(index);

        private void OnLocalTurned(int index, float angle)
        {
            last[index] = angle;
            lastTurned[index] = now;
            if (held.Contains(index))
            {
                Stream(index, angle, final: false, force: false);
                return;
            }
            if (asking.Add(index))
            {
                var w = new NetWriter(4);
                w.UShort((ushort)index);
                requests.Send(RequestKind.TurntableLease, w.ToArray(), r =>
                {
                    asking.Remove(index);
                    if (r.Ok)
                    {
                        var granted = new NetReader(r.Result);
                        leaseOf[index] = granted.Remaining >= 4 ? granted.UInt() : 0;
                        held.Add(index);
                        Stream(index, last[index], final: false, force: true);
                    }
                    else
                    {
                        notice?.Invoke("Turntable: " + r.Reason);
                        var nr = new NetReader(r.Result);
                        world?.Show(index, nr.Remaining >= 4 ? nr.Float() : last[index]);
                    }
                });
            }
        }

        private void Stream(int index, float angle, bool final, bool force)
        {
            nextSend.TryGetValue(index, out var due);
            if (!final && !force && now < due)
            {
                return;
            }
            nextSend[index] = now + StreamInterval;
            leaseOf.TryGetValue(index, out var lease);
            var w = new NetWriter(16);
            new TurntableAngle { Index = index, Angle = angle, By = self(), Final = final, Lease = lease }.Write(w);
            uplink(final ? Channel.Reliable : Channel.Unreliable, w.ToArray());
        }

        /// <summary>Host time went back (the guest's clock re-seeded): idle and send timers count from <paramref name="hostTime"/> at most.</summary>
        internal void Rebase(double hostTime)
        {
            now = Math.Min(now, hostTime);
            foreach (var index in new List<int>(lastTurned.Keys))
            {
                lastTurned[index] = Math.Min(lastTurned[index], hostTime);
            }
            foreach (var index in new List<int>(nextSend.Keys))
            {
                nextSend[index] = Math.Min(nextSend[index], hostTime);
            }
        }

        internal void Tick(double hostNow)
        {
            now = hostNow;
            foreach (var index in new List<int>(held))
            {
                if (lastTurned.TryGetValue(index, out var t) && now - t >= IdleRelease)
                {
                    held.Remove(index);
                    Stream(index, last[index], final: true, force: true);
                }
            }
            // Send the latest angle when a stream was rate-limited in its last frame.
            foreach (var index in held)
            {
                if (last.TryGetValue(index, out var a) && nextSend.TryGetValue(index, out var due) && now >= due)
                {
                    Stream(index, a, final: false, force: true);
                }
            }
        }

        internal void OnAngle(TurntableAngle m)
        {
            if (world == null || m.Index >= world.Count)
            {
                return;
            }
            closed.TryGetValue(m.Index, out var over);
            newest.TryGetValue(m.Index, out var latest);
            if (m.Lease < latest)
            {
                // From a lease older than one already seen here: the table has moved on.
                return;
            }
            newest[m.Index] = m.Lease;
            if (m.Final)
            {
                closed[m.Index] = Math.Max(over, m.Lease);
                held.Remove(m.Index);
                world.Release(m.Index, m.Angle);
            }
            else if (m.Lease <= over)
            {
                // A movement of a lease whose final already came: it would lock the table again.
            }
            else if (m.By != self())
            {
                held.Remove(m.Index);
                world.Show(m.Index, m.Angle);
            }
        }
    }

    /// <summary>The host's turntable leases: who turns each table, and when they last did.</summary>
    internal sealed class TurntableLeases
    {
        public const double Lapse = 2.0;

        private readonly Dictionary<int, (byte player, double lastHeard, float angle, uint lease)> leases = new Dictionary<int, (byte, double, float, uint)>();
        private uint issued;

        /// <summary>
        /// Grants the table to a player unless someone else turns it, numbering the grant. A new
        /// lease starts at the table's angle now, which is final if the holder never sends one.
        /// </summary>
        public bool TryTake(int index, byte player, double now, float angle, out byte holder, out uint lease)
        {
            if (leases.TryGetValue(index, out var l) && l.player != player && now - l.lastHeard < Lapse)
            {
                holder = l.player;
                lease = 0;
                return false;
            }
            holder = player;
            lease = ++issued;
            leases[index] = (player, now, angle, lease);
            return true;
        }

        public void Remove(int index) => leases.Remove(index);

        /// <summary>A movement from the player and lease that hold the table; anything else is stale.</summary>
        public bool Heard(int index, byte player, uint lease, float angle, double now)
        {
            if (!leases.TryGetValue(index, out var l) || l.player != player || l.lease != lease)
            {
                return false;
            }
            leases[index] = (player, now, angle, lease);
            return true;
        }

        public List<(int index, float angle, uint lease)> Lapsed(double now)
        {
            var done = new List<(int, float, uint)>();
            foreach (var kv in leases)
            {
                if (now - kv.Value.lastHeard >= Lapse)
                {
                    done.Add((kv.Key, kv.Value.angle, kv.Value.lease));
                }
            }
            foreach (var d in done)
            {
                leases.Remove(d.Item1);
            }
            return done;
        }

        public void PlayerLeft(byte player, double now)
        {
            foreach (var key in new List<int>(leases.Keys))
            {
                var l = leases[key];
                if (l.player == player)
                {
                    leases[key] = (player, now - Lapse, l.angle, l.lease);
                }
            }
        }
    }
}
