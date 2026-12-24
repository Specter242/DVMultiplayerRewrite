using System;
using System.Collections.Generic;
using System.Linq;

namespace DvMp.Core.Session
{
    public sealed class HostClock
    {
        private const int Window = 16;
        private const double SlewPerSecond = 0.05;
        private const double StepThreshold = 0.5;

        /// <summary>Held ahead of the estimate by more than this (s), the clock re-seeds rather than waits.</summary>
        public const double ReseedAfter = 2;

        private readonly Queue<(double rtt, double offset)> samples = new Queue<(double, double)>();
        private double offset;
        private bool known;
        private double lastLocal;
        private double lastHost = double.NegativeInfinity;

        public bool Known => known;

        /// <summary>The smallest round trip among the last 16 pings (s); it can outlast the pings.</summary>
        public double RoundTrip { get; private set; }

        /// <summary>The newest ping's round trip (s); NaN before the first.</summary>
        public double LastRoundTrip { get; private set; } = double.NaN;

        /// <summary>This machine's clock when the newest pong came (s); NaN before the first.</summary>
        public double LastPongLocal { get; private set; } = double.NaN;

        /// <summary>Host time minus this machine's clock (s).</summary>
        public double Offset => offset;

        /// <summary>How far the last reading was held ahead of the estimate so it would not go backwards (s).</summary>
        public double Held { get; private set; }

        /// <summary>Times a pong moved the estimate at once (more than half a second off).</summary>
        public int Steps { get; private set; }

        /// <summary>Times a hold was let go and the clock went back to the estimate.</summary>
        public int Reseeds { get; private set; }

        /// <summary>How far the last re-seed moved the clock back (s).</summary>
        public double LastReseed { get; private set; }

        public void Seed(double localNow, double hostTime)
        {
            offset = hostTime - localNow;
            known = true;
            target = null;
            samples.Clear();
            // A new time base: what was read before it (this machine's own clock, before the host's
            // time was known) is no floor for it.
            lastLocal = 0;
            lastHost = double.NegativeInfinity;
            Held = 0;
        }

        public void OnPong(double sentLocal, double hostTime, double receivedLocal)
        {
            double rtt = Math.Max(0, receivedLocal - sentLocal);
            if (double.IsNaN(rtt) || double.IsInfinity(rtt) || double.IsNaN(hostTime) || double.IsInfinity(hostTime))
            {
                return;
            }
            LastRoundTrip = rtt;
            LastPongLocal = receivedLocal;
            samples.Enqueue((rtt, hostTime + rtt / 2 - receivedLocal));
            while (samples.Count > Window)
            {
                samples.Dequeue();
            }
            var best = samples.OrderBy(s => s.rtt).First();
            RoundTrip = best.rtt;
            if (!known || Math.Abs(best.offset - offset) > StepThreshold)
            {
                if (known)
                {
                    Steps++;
                }
                offset = best.offset;
                target = null;
                known = true;
            }
            else
            {
                target = best.offset;
            }
        }

        private double? target;

        /// <summary>
        /// Host time now. Before the host's time is known, this machine's own clock, which sets no
        /// floor for later readings.
        /// </summary>
        public double HostNow(double localNow)
        {
            if (!known)
            {
                return localNow;
            }
            if (target.HasValue && lastLocal > 0)
            {
                double dt = Math.Max(0, localNow - lastLocal);
                double step = SlewPerSecond * dt;
                double diff = target.Value - offset;
                offset += Math.Max(-step, Math.Min(step, diff));
            }
            double host = localNow + offset;
            Held = 0;
            if (host < lastHost)
            {
                double ahead = lastHost - host;
                if (ahead > ReseedAfter)
                {
                    Reseeds++;
                    LastReseed = ahead;
                }
                else
                {
                    Held = ahead;
                    host = lastHost;
                }
            }
            lastLocal = localNow;
            lastHost = host;
            return host;
        }
    }
}
