using DvMp.Core.Geometry;
using DvMp.Core.Net;

namespace DvMp.Core.Replication
{
    /// <summary>A bogie's place: on a track by index and span (floating-origin free), or derailed.</summary>
    public struct BogieState
    {
        /// <summary>Index into the game's ordered track list; -1 when derailed.</summary>
        public int Track;
        public double Span;
        public sbyte Direction;

        public bool Derailed => Track < 0;

        public void Write(NetWriter w)
        {
            w.Int(Track);
            w.Double(Span);
            w.SByte(Direction);
        }

        public static BogieState Read(NetReader r) => new BogieState { Track = r.Int(), Span = r.Double(), Direction = r.SByte() };

        public static double? FollowerSpan(double span, double length, bool newTrack)
        {
            if (span >= 0 && span <= length)
            {
                return span;
            }
            if (!newTrack)
            {
                return null;
            }
            return span < 0 ? 0 : length;
        }

        /// <summary>How far (m) a span lies past either end of a track <paramref name="length"/> long; 0 on it.</summary>
        public static double Overshoot(double span, double length) => span < 0 ? -span : span > length ? span - length : 0;
    }

    /// <summary>
    /// One car's replicated state. Snapshots carry the fast fields; a handoff also carries the full
    /// simulation state (<see cref="SimState"/>) so the new owner resumes where the old one stopped.
    /// Positions are absolute (the game's floating-origin offset removed).
    /// </summary>
    public sealed class CarState
    {
        public uint NetId;
        public uint Epoch;
        public BogieState Rear;
        public BogieState Front;
        public Vec3 Position;
        public Quat Rotation = Quat.Identity;
        public Vec3 Velocity;

        /// <summary>Signed speed along the car's forward axis, m/s.</summary>
        public float Speed;

        public float BrakePipe;
        public float BrakeCylinder;
        public float Handbrake;

        /// <summary>Main reservoir pressure (bar), for followers' gauges.</summary>
        public float MainReservoir;

        /// <summary>
        /// The brakes' temperature (°C); 0 when unknown. The game heats them from the bogies' speed,
        /// which it measures only on the machine that simulates the car.
        /// </summary>
        public float BrakeTemperature;

        /// <summary>The car body's health (the game's damage model), so every machine shows the owner's damage.</summary>
        public float BodyHealth;

        /// <summary>
        /// The other parts of the damage model (DamageController): wheels, mechanical and
        /// electrical power train, each as a fraction of full health; -1 for a car without one.
        /// In every snapshot, like the body's, so damage on the owner's game shows on every game.
        /// </summary>
        public float WheelsHealth = -1, MechanicalHealth = -1, ElectricalHealth = -1;

        /// <summary>Auxiliary and control reservoir pressures (bar), which the game keeps outside its sim state; handoff only.</summary>
        public float AuxReservoir, ControlReservoir;

        /// <summary>The game's per-car save data (simulation, brakes, damage) as JSON; handoff only.</summary>
        public string SimState;

        public float[] Controls;

        /// <summary>The old owner's <see cref="DvMp.Core.Session.IControlWorld.Layout"/> of the car; handoff only.</summary>
        public uint ControlLayout;

        /// <summary>The newest input the old owner applied from each player; handoff only.</summary>
        public System.Collections.Generic.List<(byte player, uint seq)> ControlAcks;

        public CarState Clone() => (CarState)MemberwiseClone();

        public void Write(NetWriter w, bool full)
        {
            w.UInt(NetId);
            w.UInt(Epoch);
            Rear.Write(w);
            Front.Write(w);
            Position.Write(w);
            Rotation.Write(w);
            Velocity.Write(w);
            w.Float(Speed);
            w.Float(BrakePipe);
            w.Float(BrakeCylinder);
            w.Float(Handbrake);
            w.Float(MainReservoir);
            w.Float(BrakeTemperature);
            w.Float(BodyHealth);
            w.Float(WheelsHealth);
            w.Float(MechanicalHealth);
            w.Float(ElectricalHealth);
            w.Bool(full);
            if (full)
            {
                w.Float(AuxReservoir);
                w.Float(ControlReservoir);
                w.String(SimState);
                w.UInt(ControlLayout);
                var controls = Controls ?? System.Array.Empty<float>();
                w.UShort((ushort)controls.Length);
                foreach (var v in controls)
                {
                    w.Float(v);
                }
                var acks = ControlAcks ?? new System.Collections.Generic.List<(byte, uint)>();
                w.Byte((byte)acks.Count);
                foreach (var (player, seq) in acks)
                {
                    w.Byte(player);
                    w.UInt(seq);
                }
            }
        }

        public static CarState Read(NetReader r)
        {
            var s = new CarState
            {
                NetId = r.UInt(),
                Epoch = r.UInt(),
                Rear = BogieState.Read(r),
                Front = BogieState.Read(r),
                Position = Vec3.Read(r),
                Rotation = Quat.Read(r),
                Velocity = Vec3.Read(r),
                Speed = r.Float(),
                BrakePipe = r.Float(),
                BrakeCylinder = r.Float(),
                Handbrake = r.Float(),
                MainReservoir = r.Float(),
                BrakeTemperature = r.Float(),
                BodyHealth = r.Float(),
                WheelsHealth = r.Float(),
                MechanicalHealth = r.Float(),
                ElectricalHealth = r.Float(),
            };
            if (r.Bool())
            {
                s.AuxReservoir = r.Float();
                s.ControlReservoir = r.Float();
                s.SimState = r.String();
                s.ControlLayout = r.UInt();
                int n = r.Count(4096);
                s.Controls = new float[n];
                for (int i = 0; i < n; i++)
                {
                    s.Controls[i] = r.Float();
                }
                int acks = r.Byte();
                s.ControlAcks = new System.Collections.Generic.List<(byte, uint)>(acks);
                for (int i = 0; i < acks; i++)
                {
                    s.ControlAcks.Add((r.Byte(), r.UInt()));
                }
            }
            return s;
        }

        /// <summary>
        /// State between two samples. Bogie spans interpolate only on the same track and direction;
        /// across a track change the nearer sample's bogie is used.
        /// </summary>
        public static CarState Interpolate(CarState a, CarState b, float t)
        {
            var s = b.Clone();
            s.SimState = null;
            s.Controls = null;
            s.ControlAcks = null;
            s.MainReservoir = a.MainReservoir + (b.MainReservoir - a.MainReservoir) * t;
            s.Rear = Bogie(a.Rear, b.Rear, t);
            s.Front = Bogie(a.Front, b.Front, t);
            s.Position = Vec3.Lerp(a.Position, b.Position, t);
            s.Rotation = Quat.Slerp(a.Rotation, b.Rotation, t);
            s.Velocity = Vec3.Lerp(a.Velocity, b.Velocity, t);
            s.Speed = a.Speed + (b.Speed - a.Speed) * t;
            s.BrakePipe = a.BrakePipe + (b.BrakePipe - a.BrakePipe) * t;
            s.BrakeCylinder = a.BrakeCylinder + (b.BrakeCylinder - a.BrakeCylinder) * t;
            s.Handbrake = t < 0.5f ? a.Handbrake : b.Handbrake;
            return s;
        }

        /// <summary>Moves a state forward by its own velocity, for a gap in snapshots.</summary>
        public static CarState Extrapolate(CarState a, float seconds)
        {
            var s = a.Clone();
            s.SimState = null;
            s.Controls = null;
            s.ControlAcks = null;
            s.Position = a.Position + a.Velocity * seconds;
            // Along track, the span moves by speed in the bogie's travel direction; the game adapter
            // clamps or crosses track ends when it applies the span.
            s.Rear.Span = a.Rear.Derailed ? a.Rear.Span : a.Rear.Span + a.Speed * seconds * a.Rear.Direction;
            s.Front.Span = a.Front.Derailed ? a.Front.Span : a.Front.Span + a.Speed * seconds * a.Front.Direction;
            return s;
        }

        private static BogieState Bogie(BogieState a, BogieState b, float t)
        {
            if (a.Track != b.Track || a.Direction != b.Direction || a.Derailed)
            {
                return t < 0.5f ? a : b;
            }
            return new BogieState { Track = b.Track, Direction = b.Direction, Span = a.Span + (b.Span - a.Span) * t };
        }
    }
}
