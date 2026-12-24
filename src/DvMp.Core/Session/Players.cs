using System;
using System.Collections.Generic;
using DvMp.Core.Geometry;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>
    /// Where a player is and looks. On foot the position is absolute (the world without the
    /// floating origin); riding a networked car it is in that car's frame, so an avatar rides with
    /// the car's own interpolation instead of trailing it.
    /// </summary>
    public sealed class PlayerState
    {
        public byte Player;

        /// <summary>The car whose frame <see cref="Position"/> and <see cref="Yaw"/> are in; 0 on foot.</summary>
        public uint Car;

        public Vec3 Position;

        /// <summary>Body heading, degrees, in the frame above.</summary>
        public float Yaw;

        /// <summary>Head pitch, degrees (down is positive, as Unity's camera).</summary>
        public float Pitch;

        public PlayerState Clone() => (PlayerState)MemberwiseClone();

        public void Write(NetWriter w)
        {
            w.Byte(Player);
            w.UInt(Car);
            Position.Write(w);
            w.Float(Yaw);
            w.Float(Pitch);
        }

        /// <summary>Farther than this from the origin (or in a car's frame) is not a place in the game.</summary>
        public const double MaxCoordinate = 1e6;

        public static PlayerState Read(NetReader r)
        {
            var s = new PlayerState { Player = r.Byte(), Car = r.UInt(), Position = Vec3.Read(r), Yaw = r.Float(), Pitch = r.Float() };
            if (!Sane(s.Position.X) || !Sane(s.Position.Y) || !Sane(s.Position.Z) || !Sane(s.Yaw) || !Sane(s.Pitch))
            {
                throw new MalformedMessageException($"player {s.Player} state out of range");
            }
            return s;
        }

        private static bool Sane(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && Math.Abs(v) < MaxCoordinate;

        /// <summary>Between two samples; a change of frame (boarding, leaving) does not blend.</summary>
        public static PlayerState Interpolate(PlayerState a, PlayerState b, float t)
        {
            if (a.Car != b.Car)
            {
                return (t < 1 ? a : b).Clone();
            }
            return new PlayerState
            {
                Player = b.Player,
                Car = b.Car,
                Position = Vec3.Lerp(a.Position, b.Position, t),
                Yaw = a.Yaw + DeltaAngle(a.Yaw, b.Yaw) * t,
                Pitch = a.Pitch + (b.Pitch - a.Pitch) * t,
            };
        }

        public static float DeltaAngle(float from, float to)
        {
            float d = (to - from) % 360;
            if (d > 180)
            {
                d -= 360;
            }
            else if (d < -180)
            {
                d += 360;
            }
            return d;
        }
    }

    /// <summary>Player states with the host time each was taken at.</summary>
    public sealed class PlayerStates
    {
        public const int MaxPlayers = 64;

        public double HostTime;
        public readonly List<PlayerState> States = new List<PlayerState>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.PlayerStates);
            w.Double(HostTime);
            w.UShort((ushort)States.Count);
            foreach (var s in States)
            {
                s.Write(w);
            }
        }

        public static PlayerStates Read(NetReader r)
        {
            var m = new PlayerStates { HostTime = r.Double() };
            if (double.IsNaN(m.HostTime) || double.IsInfinity(m.HostTime))
            {
                throw new MalformedMessageException("player states at no time");
            }
            int n = r.Count(MaxPlayers);
            for (int i = 0; i < n; i++)
            {
                m.States.Add(PlayerState.Read(r));
            }
            return m;
        }
    }

    /// <summary>The game's side of players: this machine's player and the avatars of the others.</summary>
    public interface IPlayerWorld
    {
        /// <summary>This machine's player now; null while there is none (loading).</summary>
        PlayerState CaptureLocal();

        void ShowRemote(byte player, string name, PlayerState state);

        void RemoveRemote(byte player);

        /// <summary>Moves this machine's player to where the host placed it on joining (a car's frame if <c>Car</c> is set).</summary>
        void PlaceLocal(PlayerState state);
    }

    /// <summary>The host's place for a joining player: where they were when they last left, or beside the host.</summary>
    public sealed class PlayerPlace
    {
        public PlayerState State;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.PlayerPlace);
            State.Write(w);
        }

        public static PlayerPlace Read(NetReader r) => new PlayerPlace { State = PlayerState.Read(r) };
    }

    public sealed class RemotePlayer
    {
        public byte Id;
        public string Name;
        public double LastHeard = double.NegativeInfinity;
        internal readonly List<(double time, PlayerState state)> Samples = new List<(double, PlayerState)>();
    }

    /// <summary>
    /// One machine's players: sends its own state a few times a second and shows everyone else's
    /// at the same render delay as the cars, so an avatar and the car it rides move together.
    /// </summary>
    public sealed class PlayerReplica
    {
        public const double SendInterval = 1.0 / 15;
        public const int Capacity = 32;

        private readonly Action<Channel, byte[]> uplink;
        private readonly Func<byte> self;
        private readonly Dictionary<byte, RemotePlayer> players = new Dictionary<byte, RemotePlayer>();
        private readonly NetWriter writer = new NetWriter(64);
        private double nextSend;

        internal PlayerReplica(Action<Channel, byte[]> uplink, Func<byte> self)
        {
            this.uplink = uplink;
            this.self = self;
        }

        /// <summary>The game's players; null in tests that leave players out.</summary>
        public IPlayerWorld World { get; set; }

        /// <summary>The networked car this player rode at the last capture; 0 on foot.</summary>
        public uint RidingCar { get; private set; }

        public IReadOnlyDictionary<byte, RemotePlayer> Remote => players;

        /// <summary>Another player is in the session (each once; a guest hears of those already there as it joins).</summary>
        public event Action<byte, string> Joined;

        /// <summary>Another player left the session.</summary>
        public event Action<byte, string> Left;

        internal void OnJoined(byte id, string name)
        {
            if (id == self())
            {
                return;
            }
            bool known = players.TryGetValue(id, out var p);
            if (!known)
            {
                players[id] = p = new RemotePlayer { Id = id };
            }
            p.Name = name;
            if (!known)
            {
                Joined?.Invoke(id, name);
            }
        }

        internal void OnLeft(byte id)
        {
            if (players.TryGetValue(id, out var p))
            {
                players.Remove(id);
                World?.RemoveRemote(id);
                Left?.Invoke(id, p.Name);
            }
        }

        /// <summary>A player's position was thrown away as older than one already kept (the host's stream report).</summary>
        internal Action<byte> PositionDropped;

        internal void OnStates(PlayerStates m)
        {
            foreach (var s in m.States)
            {
                if (s.Player == self() || !players.TryGetValue(s.Player, out var p))
                {
                    continue;
                }
                if (p.Samples.Count > 0 && m.HostTime <= p.Samples[p.Samples.Count - 1].time)
                {
                    PositionDropped?.Invoke(s.Player);
                    continue;
                }
                p.Samples.Add((m.HostTime, s));
                p.LastHeard = m.HostTime;
                if (p.Samples.Count > Capacity)
                {
                    p.Samples.RemoveAt(0);
                }
            }
        }

        /// <summary>This player's states sent since the session began (for the clock report).</summary>
        public int StatesSent { get; private set; }

        /// <summary>Host time went back: the next state goes out at once.</summary>
        internal void Rebase() => nextSend = 0;

        internal void Tick(double hostNow, double renderTime)
        {
            if (World == null)
            {
                return;
            }
            if (hostNow >= nextSend)
            {
                nextSend = hostNow + SendInterval;
                var mine = World.CaptureLocal();
                RidingCar = mine?.Car ?? 0;
                if (mine != null)
                {
                    mine.Player = self();
                    var m = new PlayerStates { HostTime = hostNow };
                    m.States.Add(mine);
                    writer.Reset();
                    m.Write(writer);
                    uplink(Channel.Unreliable, writer.ToArray());
                    StatesSent++;
                }
            }
            foreach (var p in players.Values)
            {
                var s = Sample(p, renderTime);
                if (s != null)
                {
                    World.ShowRemote(p.Id, p.Name, s);
                }
            }
        }

        /// <summary>The car another player was last heard riding (0: none, or no such player).</summary>
        public uint CarOf(byte id) =>
            players.TryGetValue(id, out var p) && p.Samples.Count > 0 ? p.Samples[p.Samples.Count - 1].state.Car : 0;

        public const double MaxExtrapolation = 0.25;

        /// <summary>Faster than this (m/s) between two samples is a teleport, not carried on.</summary>
        public const double MaxCarrySpeed = 60;

        /// <summary>
        /// The state at <paramref name="time"/>: interpolated; past the newest sample, carried on
        /// along its last motion (in the same frame, on foot or in one car) for up to
        /// <see cref="MaxExtrapolation"/> seconds, then held.
        /// </summary>
        public static PlayerState Sample(RemotePlayer p, double time)
        {
            var samples = p.Samples;
            if (samples.Count == 0)
            {
                return null;
            }
            if (time <= samples[0].time)
            {
                return samples[0].state;
            }
            var (tn, newest) = samples[samples.Count - 1];
            if (time >= tn)
            {
                return Extrapolate(samples, time);
            }
            for (int i = samples.Count - 1; i > 0; i--)
            {
                if (samples[i - 1].time <= time)
                {
                    var (ta, a) = samples[i - 1];
                    var (tb, b) = samples[i];
                    return PlayerState.Interpolate(a, b, (float)((time - ta) / (tb - ta)));
                }
            }
            return newest;
        }

        private static PlayerState Extrapolate(List<(double time, PlayerState state)> samples, double time)
        {
            var (tn, newest) = samples[samples.Count - 1];
            if (samples.Count < 2 || time <= tn)
            {
                return newest;
            }
            var (tp, previous) = samples[samples.Count - 2];
            // Not across a change of car, nor a teleport (faster than any train).
            if (previous.Car != newest.Car || tn <= tp || Vec3.Distance(previous.Position, newest.Position) > MaxCarrySpeed * (tn - tp))
            {
                return newest;
            }
            double ahead = Math.Min(time - tn, MaxExtrapolation);
            float k = (float)(ahead / (tn - tp));
            var s = newest.Clone();
            s.Position = new Vec3(
                newest.Position.X + (newest.Position.X - previous.Position.X) * k,
                newest.Position.Y + (newest.Position.Y - previous.Position.Y) * k,
                newest.Position.Z + (newest.Position.Z - previous.Position.Z) * k);
            return s;
        }
    }
}
