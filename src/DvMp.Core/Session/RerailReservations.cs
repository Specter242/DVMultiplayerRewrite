using System;
using System.Collections.Generic;
using DvMp.Core.Geometry;

namespace DvMp.Core.Session
{
    /// <summary>Host placements outlive their payment. Couplers can still be at the old location
    /// until the next physics step, even before the game marks the car as teleporting.</summary>
    public sealed class RerailReservations
    {
        private readonly List<(uint car, CarFootprint destination, float step)> active =
            new List<(uint, CarFootprint, float)>();

        public bool Any => active.Count != 0;

        public void Clear() => active.Clear();

        public bool Contains(uint car)
        {
            foreach (var entry in active)
                if (entry.car == car)
                    return true;
            return false;
        }

        public bool Conflicts(CarFootprint destination)
        {
            foreach (var entry in active)
                if (entry.destination.Overlaps(destination))
                    return true;
            return false;
        }

        public void Begin(uint car, CarFootprint destination, float step) =>
            active.Add((car, destination, step));

        public void Tick(float step, Func<uint, bool> teleporting)
        {
            for (int i = active.Count - 1; i >= 0; --i)
            {
                var entry = active[i];
                if (entry.step != step && !teleporting(entry.car))
                    active.RemoveAt(i);
            }
        }
    }
}
