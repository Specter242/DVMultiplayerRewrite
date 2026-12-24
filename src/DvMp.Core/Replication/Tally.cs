using System;

namespace DvMp.Core.Replication
{
    /// <summary>
    /// Counts events, out of how many chances, and the largest event, over a period: one log line a
    /// period instead of one per event (a follower runs 50 times a second for each car).
    /// </summary>
    public sealed class Tally
    {
        private readonly double period;
        private double start = double.NaN;
        private int events;
        private int chances;
        private double largest;

        public Tally(double period)
        {
            if (period <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(period));
            }
            this.period = period;
        }

        /// <summary>Forgets the period's counts; the next <see cref="Due"/> starts a new period.</summary>
        public void Reset()
        {
            start = double.NaN;
            events = 0;
            chances = 0;
            largest = 0;
        }

        /// <summary>A chance for the event that did not happen.</summary>
        public void Pass() => chances++;

        /// <summary>The event happened, this large.</summary>
        public void Count(double size)
        {
            chances++;
            events++;
            largest = Math.Max(largest, size);
        }

        /// <summary>
        /// At most once a period (from the first call), and only if an event happened in it: the
        /// period's counts, which then start again.
        /// </summary>
        public bool Due(double now, out int happened, out int outOf, out double max)
        {
            happened = events;
            outOf = chances;
            max = largest;
            if (double.IsNaN(start))
            {
                start = now;
            }
            if (now - start < period)
            {
                return false;
            }
            start = now;
            events = 0;
            chances = 0;
            largest = 0;
            return happened > 0;
        }
    }
}
