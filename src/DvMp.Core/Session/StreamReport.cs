using System;
using System.Collections.Generic;
using System.Linq;

namespace DvMp.Core.Session
{
    public sealed class StreamReport
    {
        public const double Period = 60;

        /// <summary>Stamps further than this from host time (s) are worth a line.</summary>
        public const double SkewWorthNoting = 0.5;

        /// <summary>Car names listed per reason, at most.</summary>
        public const int NamesPerReason = 4;

        private readonly Dictionary<string, (int count, List<string> names)> dropped = new Dictionary<string, (int, List<string>)>();
        private double start = double.NaN;
        private int states;
        private int positions;
        private int positionsDropped;
        private double minSkew = double.PositiveInfinity;
        private double maxSkew = double.NegativeInfinity;

        /// <summary>A car state arrived.</summary>
        public void State() => states++;

        /// <summary>A position arrived.</summary>
        public void Position() => positions++;

        /// <summary>A stamp arrived, <paramref name="skew"/> seconds from host time (positive: ahead).</summary>
        public void Stamp(double skew)
        {
            if (double.IsNaN(skew))
            {
                return;
            }
            minSkew = Math.Min(minSkew, skew);
            maxSkew = Math.Max(maxSkew, skew);
        }

        /// <summary>A car state was thrown away, for <paramref name="reason"/>.</summary>
        public void DroppedState(string reason, string car)
        {
            dropped.TryGetValue(reason, out var d);
            var names = d.names ?? new List<string>();
            if (names.Count < NamesPerReason && !names.Contains(car))
            {
                names.Add(car);
            }
            dropped[reason] = (d.count + 1, names);
        }

        /// <summary>A position was thrown away (older than one already shown).</summary>
        public void DroppedPosition() => positionsDropped++;

        /// <summary>
        /// At most once a period: the line, if anything went wrong in it (drops, stamps far from
        /// host time, no positions, or no car states while <paramref name="ownsCars"/>); else null.
        /// The period's counts then start again.
        /// </summary>
        public string Due(double now, bool ownsCars)
        {
            if (double.IsNaN(start))
            {
                start = now;
                return null;
            }
            if (now - start < Period)
            {
                return null;
            }
            string line = Line(ownsCars);
            start = now;
            dropped.Clear();
            states = 0;
            positions = 0;
            positionsDropped = 0;
            minSkew = double.PositiveInfinity;
            maxSkew = double.NegativeInfinity;
            return line;
        }

        private string Line(bool ownsCars)
        {
            int statesDropped = dropped.Values.Sum(d => d.count);
            bool skewed = !double.IsInfinity(minSkew) && (maxSkew > SkewWorthNoting || minSkew < -SkewWorthNoting);
            bool silent = positions == 0 || (ownsCars && states == 0);
            if (statesDropped == 0 && positionsDropped == 0 && !skewed && !silent)
            {
                return null;
            }
            var parts = new List<string>();
            string carStates = $"{states} car state(s)";
            if (statesDropped > 0)
            {
                carStates += $", {statesDropped} dropped (" + string.Join("; ", dropped.OrderByDescending(kv => kv.Value.count).Select(kv =>
                    $"{kv.Key} {kv.Value.count}: {string.Join(", ", kv.Value.names)}{(kv.Value.count > kv.Value.names.Count ? " …" : "")}")) + ")";
            }
            else if (ownsCars && states == 0)
            {
                carStates += " while it simulates cars";
            }
            parts.Add(carStates);
            parts.Add($"{positions} position(s)" + (positionsDropped > 0 ? $", {positionsDropped} dropped (older)" : ""));
            parts.Add(double.IsInfinity(minSkew)
                ? "no stamps"
                : $"stamps {Signed(minSkew)} to {Signed(maxSkew)} s from host time");
            return $"in the last {Period:0} s: " + string.Join("; ", parts);
        }

        private static string Signed(double s) => s.ToString("+0.00;-0.00;0.00", System.Globalization.CultureInfo.InvariantCulture);
    }
}
