using System;

namespace DvMp.Core.Geometry
{
    public static class RerailGeometry
    {
        // A radio point is on the rail, but a car pivot can sit above it and span a curve.
        // Keep the lateral tolerance tighter than the vertical one. Both orientations work.
        private const float Horizontal = 0.75f;
        private const float Vertical = 2f;
        private const float MinAlignment = 0.965926f; // cos(15 degrees)

        public static bool Matches(Vec3 point, Vec3 forward, int count, Func<int, Vec3> sample)
        {
            float length = forward.Length;
            if (count < 2 || !(length >= 0.99f && length <= 1.01f))
            {
                return false;
            }
            var start = sample(0);
            for (int i = 1; i < count; i++)
            {
                var end = sample(i);
                var segment = end - start;
                float span = segment.X * segment.X + segment.Z * segment.Z;
                if (span > 0)
                {
                    // Project in plan view so a raised pivot doesn't shift along a grade.
                    var offset = point - start;
                    float t = (offset.X * segment.X + offset.Z * segment.Z) / span;
                    var delta = offset - segment * Math.Max(0f, Math.Min(1f, t));
                    if (delta.X * delta.X + delta.Z * delta.Z <= Horizontal * Horizontal
                        && Math.Abs(delta.Y) <= Vertical
                        && Math.Abs(Vec3.Dot(forward, segment)) >= length * segment.Length * MinAlignment)
                    {
                        return true;
                    }
                }
                start = end;
            }
            return false;
        }
    }
}
