using System;

namespace DvMp.Core.Replication
{
    public static class SteamCrank
    {
        /// <summary>Turns the crank (0 to 1) for <paramref name="dt"/> s; the beat it passed last, or -1 for none.</summary>
        public static int Turn(ref float rotation, float rpm, float dt, int beatsPerTurn)
        {
            if (float.IsNaN(rpm) || float.IsInfinity(rpm) || beatsPerTurn <= 0)
            {
                return -1;
            }
            float before = rotation, by = rpm / 60f * dt;
            float after = before + by;
            after -= (float)Math.Floor(after);
            rotation = after >= 1f ? 0f : after;
            float beat = 1f / beatsPerTurn;
            float was = before % beat, now = rotation % beat;
            int passed = (int)Math.Floor(Math.Abs(by) * beatsPerTurn);
            if (by < 0 ? now > was : now < was)
            {
                passed++;
            }
            return passed > 0 ? (int)Math.Floor(rotation * beatsPerTurn) % beatsPerTurn : -1;
        }

        /// <summary>Which cylinders take steam, one bit each, at this crank angle and reverser.</summary>
        public static int OpenInlets(float rotation, int cylinders, float reverser, float minCutoff, float maxCutoff)
        {
            bool forward = reverser >= 0f;
            float cutoff = minCutoff + (maxCutoff - minCutoff) * Math.Min(1f, Math.Abs(reverser));
            float lead = cylinders == 3 ? 1f / 3f : 0.25f;
            int open = 0;
            for (int i = 0; i < cylinders; i++)
            {
                float angle = (rotation + lead * i) % 1f;
                bool above = angle < 0.5f;
                float stroke = 0.5f + (float)Math.Cos(angle * 2f * (float)Math.PI) * 0.5f;
                if ((above ^ forward ? stroke : 1f - stroke) < cutoff)
                {
                    open |= 1 << i;
                }
            }
            return open;
        }
    }
}
