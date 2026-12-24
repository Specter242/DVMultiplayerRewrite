using System;
using System.Collections.Generic;

namespace DvMp.Core.Replication
{
    public sealed class ReadoutTrack
    {
        /// <summary>Readouts are shown at least this far behind host time (s)...</summary>
        public const double MinDelay = 0.1;

        /// <summary>...and at most this far, when they come seldom (a far car).</summary>
        public const double MaxDelay = 1.0;

        /// <summary>A sample older than the last by more than this (s) is a clock that was set back, not a late packet.</summary>
        public const double SetBack = 2.0;

        /// <summary>A silence longer than this (s) means nothing changed until just before the next sample.</summary>
        public const double Quiet = 0.7;

        /// <summary>How long (s) the change after a silence takes.</summary>
        private const double Ramp = 0.1;

        private const int MaxSamples = 32;

        private readonly List<(double t, float[] v)> samples = new List<(double, float[])>();
        private double spacing = 1.0 / 15;
        private double shown = double.NegativeInfinity;
        private bool settled;
        private bool changedHands;
        private float[] mixed = Array.Empty<float>();

        /// <summary>How old samples are when they arrive (s): rises at once, falls slowly.</summary>
        private double late;

        /// <summary>The age of the samples plus a little over the time between them, so the next one is there in time.</summary>
        public double Delay => Math.Min(MaxDelay, Math.Max(MinDelay, late + spacing * 1.25));

        public void Clear()
        {
            samples.Clear();
            shown = double.NegativeInfinity;
            settled = false;
            spacing = 1.0 / 15;
            late = 0;
        }

        /// <summary>
        /// Another player's game sends from here on: its clock may be a little behind the last
        /// one's, and its samples come another way. What is shown goes on from where it is.
        /// </summary>
        public void ChangeHands() => changedHands = true;

        /// <summary>
        /// Adds the owner's readouts as of <paramref name="time"/>; false when they are no newer
        /// than the last (a late packet must not turn the needles back).
        /// </summary>
        public bool Add(double time, float[] values, double now)
        {
            if (samples.Count > 0 && time < samples[samples.Count - 1].t - (changedHands ? 0 : SetBack))
            {
                Clear();
            }
            if (changedHands)
            {
                changedHands = false;
                late = 0;
            }
            if (samples.Count > 0)
            {
                var last = samples[samples.Count - 1];
                if (time <= last.t)
                {
                    return false;
                }
                if (last.v.Length != values.Length)
                {
                    Clear();
                }
                else if (time - last.t > Quiet)
                {
                    samples.Add((time - Ramp, last.v));
                }
                else
                {
                    spacing += (time - last.t - spacing) * 0.2;
                }
            }
            // No more than counts: one sample held up for seconds would keep the delay up for minutes.
            double age = Math.Min(MaxDelay, Math.Max(0, now - time));
            late = age > late ? age : late + (age - late) * 0.02;
            samples.Add((time, values));
            settled = false;
            if (samples.Count > MaxSamples)
            {
                samples.RemoveAt(0);
            }
            return true;
        }

        /// <summary>The readouts to show at host time <paramref name="now"/>; null when nothing changes. Valid until the next call.</summary>
        public float[] Sample(double now)
        {
            if (samples.Count == 0 || settled)
            {
                return null;
            }
            // The delay adapts; what is shown never goes back.
            double at = shown = Math.Max(shown, now - Delay);
            while (samples.Count > 1 && samples[1].t <= at)
            {
                samples.RemoveAt(0);
            }
            var a = samples[0];
            if (a.t > at)
            {
                return null;
            }
            if (samples.Count == 1)
            {
                settled = true;
                return a.v;
            }
            var b = samples[1];
            float f = (float)((at - a.t) / (b.t - a.t));
            if (mixed.Length != a.v.Length)
            {
                mixed = new float[a.v.Length];
            }
            for (int i = 0; i < mixed.Length; i++)
            {
                mixed[i] = Between(a.v[i], b.v[i], f);
            }
            return mixed;
        }

        public static float Between(float a, float b, float f)
        {
            if (a == b || Steps(a) && Steps(b))
            {
                return a;
            }
            float v = a + (b - a) * f;
            return float.IsNaN(v) || float.IsInfinity(v) ? a : v;
        }

        /// <summary>A whole number: a state or a count.</summary>
        private static bool Steps(float v) => float.IsInfinity(v) || v == (float)Math.Floor(v);
    }
}
