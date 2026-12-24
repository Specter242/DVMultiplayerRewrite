using System;

namespace DvMp.Core.Geometry
{
    /// <summary>Approximate horizontal car envelope from the two coupler positions, in absolute meters.</summary>
    public readonly struct CarFootprint
    {
        private readonly Vec3 center, along, across;
        private readonly float halfLength;
        private const float HalfWidth = 1.5f;

        /// <summary>
        /// Coupled cars' couplers press into each other by up to this much a car (m): the game holds
        /// a tight chain to 0.2 m either way and lets the buffers give 0.1 m. A car must be able to go
        /// back to where it stood coupled.
        /// </summary>
        private const float BufferPlay = 0.15f;

        public CarFootprint(Vec3 rear, Vec3 front)
        {
            center = (rear + front) * 0.5f;
            var delta = new Vec3(front.X - rear.X, 0, front.Z - rear.Z);
            float length = delta.Length;
            halfLength = Math.Max(0, length * 0.5f - BufferPlay);
            along = length > 0 ? delta * (1 / length) : new Vec3(1, 0, 0);
            across = new Vec3(-along.Z, 0, along.X);
        }

        private float Radius(Vec3 axis) => halfLength * Math.Abs(Vec3.Dot(along, axis))
            + HalfWidth * Math.Abs(Vec3.Dot(across, axis));

        private bool Separated(CarFootprint other, Vec3 axis) =>
            Math.Abs(Vec3.Dot(other.center - center, axis)) >= Radius(axis) + other.Radius(axis);

        // Check both cars' axes so nearby parallel tracks and end-to-end cars stay usable.
        public bool Overlaps(CarFootprint other) =>
            Math.Abs(center.Y - other.center.Y) < 4.5f &&
            !Separated(other, along) && !Separated(other, across) &&
            !Separated(other, other.along) && !Separated(other, other.across);
    }
}
