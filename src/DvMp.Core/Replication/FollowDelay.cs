using System;
using System.Collections.Generic;

namespace DvMp.Core.Replication
{
    public sealed class FollowDelay
    {
        /// <summary>The longest delay (s).</summary>
        public const double Max = 0.25;

        /// <summary>A player not heard from in this long (s) no longer counts.</summary>
        private const double Forget = 5;

        /// <summary>The most it grows, as a share of a tick; the clock stops for growth past <see cref="RenderClock.AheadLimit"/> times its slew.</summary>
        private const double Growth = 0.75 * RenderClock.AheadLimit * RenderClock.Slew;

        private readonly Dictionary<byte, (double late, double jitter, double heard)> senders = new Dictionary<byte, (double, double, double)>();
        private readonly List<byte> silent = new List<byte>();
        private double lastTick = double.NaN;

        /// <summary>
        /// How much less than a step host time gained per tick lately (s). Averaged: the game's
        /// physics steps run in bursts against the wall clock.
        /// </summary>
        private double slowed;

        /// <summary>The delay now (s).</summary>
        public double Now { get; private set; }

        public void Clear()
        {
            senders.Clear();
            Now = slowed = 0;
            lastTick = double.NaN;
        }

        /// <summary>Snapshots from <paramref name="sender"/> came <paramref name="late"/> seconds after they were taken.</summary>
        public void Heard(byte sender, double late, double now)
        {
            if (double.IsNaN(late) || double.IsInfinity(late))
            {
                return;
            }
            late = Math.Max(0, Math.Min(late, Max));
            senders[sender] = senders.TryGetValue(sender, out var s)
                ? (s.late + (late - s.late) * 0.1, s.jitter + (Math.Abs(late - s.late) - s.jitter) * 0.1, now)
                : (late, 0, now);
        }

        /// <summary>
        /// The delay for a tick at <paramref name="now"/>, <paramref name="step"/> seconds after the
        /// last: at least <paramref name="least"/>, with <paramref name="spacing"/> seconds between a
        /// moving car's snapshots.
        /// </summary>
        public double Next(double now, double step, double least, double spacing)
        {
            double want = least;
            silent.Clear();
            foreach (var kv in senders)
            {
                if (now - kv.Value.heard > Forget)
                {
                    silent.Add(kv.Key);
                    continue;
                }
                want = Math.Max(want, kv.Value.late + 2 * kv.Value.jitter + spacing);
            }
            foreach (var sender in silent)
            {
                senders.Remove(sender);
            }
            want = Math.Min(want, Math.Max(least, Max));
            // The host clock's own slowing takes up part of what the render clock can bear.
            if (!double.IsNaN(lastTick))
            {
                // A hitch, or the clock set forward, is no gain to set against later slowing.
                slowed += (Math.Max(-step, Math.Min(step, step - (now - lastTick))) - slowed) * 0.03;
            }
            lastTick = now;
            Now = Math.Max(Now, least);
            Now += want > Now
                ? Math.Min((want - Now) * 0.25, Math.Max(0, step * Growth - Math.Max(0, slowed)))
                : (want - Now) * 0.005;
            return Now;
        }
    }
}
