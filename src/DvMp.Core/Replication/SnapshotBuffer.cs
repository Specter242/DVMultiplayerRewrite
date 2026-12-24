using System;
using System.Collections.Generic;
using DvMp.Core.Geometry;

namespace DvMp.Core.Replication
{
    /// <summary>
    /// A follower's recent states of one car by host time, sampled at a render time behind the newest
    /// sample. Gaps extrapolate up to <see cref="MaxExtrapolation"/> seconds, then hold.
    /// </summary>
    public sealed class SnapshotBuffer
    {
        public const int Capacity = 32;
        public const float MaxExtrapolation = 0.5f;

        private readonly List<(double time, CarState state)> samples = new List<(double, CarState)>(Capacity);

        public int Count => samples.Count;

        public double NewestTime => samples.Count == 0 ? double.NegativeInfinity : samples[samples.Count - 1].time;

        public void Clear() => samples.Clear();

        /// <summary>Adds a sample; an out-of-order or duplicate time is dropped.</summary>
        public bool Add(double hostTime, CarState state)
        {
            if (samples.Count > 0 && hostTime <= samples[samples.Count - 1].time)
            {
                return false;
            }
            samples.Add((hostTime, state));
            if (samples.Count > Capacity)
            {
                samples.RemoveAt(0);
            }
            return true;
        }

        /// <summary>Below this speed (m/s) a sample counts as at rest.</summary>
        public const float RestSpeed = 0.01f;

        /// <summary>
        /// The render time is past the newest sample and that sample is at rest: sampling again
        /// returns the same pose until a newer sample arrives.
        /// </summary>
        public bool IsResting(double renderTime) =>
            samples.Count > 0 && renderTime >= samples[samples.Count - 1].time && Math.Abs(samples[samples.Count - 1].state.Speed) < RestSpeed
            && samples[samples.Count - 1].state.Velocity.Length < RestSpeed;

        /// <summary>A parked car's brake pressure (bar) may creep this far before its follower is set again.</summary>
        public const float RestPressure = 0.01f;

        /// <summary>A parked car's brakes may cool this far (°C) before its follower's temperature is set again.</summary>
        public const float RestTemperature = 5;

        /// <summary>
        /// <paramref name="newest"/>, a resting car's keep-alive, says nothing new beside
        /// <paramref name="applied"/>, the state its follower last applied: both at rest at the same
        /// pose (within a millimeter), with the same damage, handbrake and (within
        /// <see cref="RestPressure"/> and <see cref="RestTemperature"/>) brake pressures and temperature. Compared with the applied state, not the
        /// previous keep-alive, so a slow change (a reservoir charging) is applied once it adds up
        /// (drive-18: a parked loco's damage came only in keep-alives, which were skipped as settled).
        /// </summary>
        public static bool RestsAs(CarState applied, CarState newest) =>
            applied != null && newest != null && Rest(applied) && Rest(newest)
            && Vec3.Distance(applied.Position, newest.Position) < 0.001f && Math.Abs(Quat.Dot(applied.Rotation, newest.Rotation)) > 0.99999f
            && applied.Rear.Track == newest.Rear.Track && applied.Front.Track == newest.Front.Track
            && SameDamage(applied, newest) && applied.Handbrake == newest.Handbrake
            && Math.Abs(applied.BrakePipe - newest.BrakePipe) < RestPressure && Math.Abs(applied.BrakeCylinder - newest.BrakeCylinder) < RestPressure
            && Math.Abs(applied.MainReservoir - newest.MainReservoir) < RestPressure
            && Math.Abs(applied.BrakeTemperature - newest.BrakeTemperature) < RestTemperature;

        private static bool SameDamage(CarState a, CarState b) =>
            a.BodyHealth == b.BodyHealth && a.WheelsHealth == b.WheelsHealth && a.MechanicalHealth == b.MechanicalHealth && a.ElectricalHealth == b.ElectricalHealth;

        private static bool Rest(CarState s) => Math.Abs(s.Speed) < RestSpeed && s.Velocity.Length < RestSpeed;

        public CarState Sample(double renderTime) => Sample(renderTime, out _);

        /// <summary>The state at <paramref name="renderTime"/>; <paramref name="ahead"/> is how far (s) past the newest sample it was extrapolated, 0 when interpolated.</summary>
        public CarState Sample(double renderTime, out float ahead)
        {
            ahead = 0;
            if (samples.Count == 0)
            {
                return null;
            }
            if (renderTime <= samples[0].time)
            {
                return samples[0].state;
            }
            for (int i = samples.Count - 1; i > 0; i--)
            {
                var (t0, s0) = samples[i - 1];
                var (t1, s1) = samples[i];
                if (renderTime >= t0 && renderTime <= t1)
                {
                    float f = t1 > t0 ? (float)((renderTime - t0) / (t1 - t0)) : 1f;
                    return CarState.Interpolate(s0, s1, f);
                }
            }
            var (tn, sn) = samples[samples.Count - 1];
            ahead = (float)Math.Min(renderTime - tn, MaxExtrapolation);
            return CarState.Extrapolate(sn, ahead);
        }
    }
}
