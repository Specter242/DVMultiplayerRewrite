using System;

namespace DvMp.Core.Replication
{
    public sealed class RenderClock
    {
        /// <summary>Off by more than this (s), the clock jumps to the target.</summary>
        public const double SnapAfter = 0.25;

        /// <summary>The share of the error taken up each tick: about a second's time constant at 50 Hz.</summary>
        public const double Slew = 0.02;

        /// <summary>Ahead of the target by more than this many steps, the clock waits for it.</summary>
        public const double AheadLimit = 3;

        private double now = double.NaN;

        /// <summary>Times the clock jumped (the first tick, pauses, hitches).</summary>
        public int Jumps { get; private set; }

        /// <summary>Starts again at the next target (host time went back: the clock re-seeded).</summary>
        public void Reset() => now = double.NaN;

        /// <summary>The render time for a tick <paramref name="step"/> seconds after the last; 0 renders at the target.</summary>
        public double Next(double target, double step)
        {
            if (step <= 0)
            {
                now = target;
                return now;
            }
            if (double.IsNaN(now) || target - (now + step) > SnapAfter)
            {
                // Behind (the first tick, a pause, a hitch): jump forward.
                now = target;
                Jumps++;
                return now;
            }
            if (now + step - target > AheadLimit * step)
            {
                // Ahead (the catch-up steps after a hitch run at one wall time): wait for the
                // clock, never going back, and never far past the newest samples.
                return now;
            }
            now += step;
            now += (target - now) * Slew;
            return now;
        }
    }
}
