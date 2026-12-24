using System;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public enum TimeSkipPolicy : byte
    {
        /// <summary>Only the host's skips apply; a guest's are refused.</summary>
        HostOnly = 0,

        /// <summary>Any player's skip applies, for everyone.</summary>
        Anyone = 1,
    }

    /// <summary>What a skip comes from; a request's second argument (protocol 26).</summary>
    public enum TimeSkipKind : byte
    {
        /// <summary>Sleep, the console, anything but fast travel.</summary>
        Other = 0,

        FastTravel = 1,
    }

    public enum TimeReason : byte
    {
        /// <summary>The once-a-second broadcast (unreliable).</summary>
        Tick = 0,

        /// <summary>The first sample a joining player gets.</summary>
        Join = 1,

        /// <summary>Someone skipped time; every peer raises TimeAdvanced.</summary>
        Skip = 2,
    }

    /// <summary>
    /// The game clock as the host sees it at <see cref="HostTime"/>: an absolute DateTime (ticks)
    /// and how fast it runs. Guests show this time, extrapolated, and never advance their own.
    /// </summary>
    public sealed class TimeSet
    {
        public long Ticks;

        /// <summary>Game seconds per real second (1440 / day length in minutes).</summary>
        public double Rate;

        public double HostTime;
        public TimeReason Reason;

        /// <summary>For a skip: the game time before it, and the player who asked.</summary>
        public long FromTicks;

        public byte By;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.TimeSet);
            w.ULong(unchecked((ulong)Ticks));
            w.Double(Rate);
            w.Double(HostTime);
            w.Byte((byte)Reason);
            w.ULong(unchecked((ulong)FromTicks));
            w.Byte(By);
        }

        public static TimeSet Read(NetReader r)
        {
            var m = new TimeSet { Ticks = unchecked((long)r.ULong()), Rate = r.Double(), HostTime = r.Double() };
            byte reason = r.Byte();
            if (reason > (byte)TimeReason.Skip)
            {
                throw new MalformedMessageException($"time reason {reason}");
            }
            m.Reason = (TimeReason)reason;
            m.FromTicks = unchecked((long)r.ULong());
            m.By = r.Byte();
            if (m.Ticks < 0 || m.Ticks > DateTime.MaxValue.Ticks || m.FromTicks < 0 || m.FromTicks > DateTime.MaxValue.Ticks
                || double.IsNaN(m.Rate) || double.IsInfinity(m.Rate) || m.Rate < 0 || double.IsNaN(m.HostTime) || double.IsInfinity(m.HostTime))
            {
                throw new MalformedMessageException($"time {m.Ticks} at rate {m.Rate}");
            }
            return m;
        }
    }

    /// <summary>The game's clock, as the game adapter exposes it.</summary>
    public interface IGameClock
    {
        /// <summary>Game time now, as DateTime ticks.</summary>
        long Now { get; }

        /// <summary>Game seconds per real second.</summary>
        double Rate { get; }

        /// <summary>Host: skips time once through the game's own path (job timers included).</summary>
        void Advance(double gameSeconds);

        /// <summary>
        /// Guest: shows this time. <paramref name="jump"/> marks a step (join or skip) that the
        /// game should treat as a time jump rather than a frame's progress.
        /// </summary>
        void Show(long ticks, bool jump);
    }

    /// <summary>
    /// A guest's view of the host's game clock: the latest sample extrapolated at the host's rate.
    /// A small difference from what is shown (a late or early sample) is smoothed away over a few
    /// seconds and never runs the clock backwards; a skip, a join or a difference over
    /// <see cref="StepSeconds"/> steps at once.
    /// </summary>
    public sealed class GameClockFollower
    {
        /// <summary>Game seconds; a larger difference steps instead of smoothing.</summary>
        public const double StepSeconds = 60;

        /// <summary>Real seconds over which a small difference decays (time constant).</summary>
        public const double SmoothingSeconds = 2;

        private long baseTicks;
        private double rate;
        private double baseHost;
        private double offset;
        private double decayedAt;
        private long lastShown;
        private bool jumpPending;

        public bool Known { get; private set; }

        public double Rate => rate;

        /// <summary>Host time went back (the guest's clock re-seeded): the smoothing decays from <paramref name="hostTime"/>.</summary>
        public void Rebase(double hostTime)
        {
            decayedAt = Math.Min(decayedAt, hostTime);
            baseHost = Math.Min(baseHost, hostTime);
        }

        /// <summary>Takes a sample; returns false when it was stale (an older tick arriving late).</summary>
        public bool OnTimeSet(TimeSet m, double hostNow)
        {
            if (Known && m.Reason == TimeReason.Tick && m.HostTime <= baseHost)
            {
                return false;
            }
            long target = Extrapolate(m.Ticks, m.Rate, m.HostTime, hostNow);
            bool step = !Known || m.Reason != TimeReason.Tick;
            if (!step)
            {
                long shown = Compute(hostNow);
                double diff = (shown - target) / (double)TimeSpan.TicksPerSecond;
                if (Math.Abs(diff) > StepSeconds)
                {
                    step = true;
                }
                else
                {
                    offset = diff;
                }
            }
            if (step)
            {
                offset = 0;
                jumpPending = true;
            }
            baseTicks = m.Ticks;
            rate = m.Rate;
            baseHost = m.HostTime;
            decayedAt = hostNow;
            Known = true;
            return true;
        }

        /// <summary>The time to show at <paramref name="hostNow"/>; <paramref name="jump"/> is true once after a step.</summary>
        public long Now(double hostNow, out bool jump)
        {
            long t = Compute(hostNow);
            jump = jumpPending;
            if (!jump && t < lastShown)
            {
                t = lastShown;
            }
            jumpPending = false;
            lastShown = t;
            return t;
        }

        private long Compute(double hostNow)
        {
            if (hostNow > decayedAt)
            {
                offset *= Math.Exp(-(hostNow - decayedAt) / SmoothingSeconds);
                decayedAt = hostNow;
            }
            double shifted = Extrapolate(baseTicks, rate, baseHost, hostNow) + offset * TimeSpan.TicksPerSecond;
            return Clamp((long)Math.Max(0, Math.Min(DateTime.MaxValue.Ticks, shifted)));
        }

        private static long Extrapolate(long ticks, double rate, double sampleHost, double hostNow)
        {
            double ahead = Math.Max(0, hostNow - sampleHost) * rate * TimeSpan.TicksPerSecond;
            return Clamp((long)Math.Min(DateTime.MaxValue.Ticks, ticks + ahead));
        }

        private static long Clamp(long ticks) => Math.Max(0, Math.Min(DateTime.MaxValue.Ticks, ticks));
    }

    /// <summary>
    /// One player's game time: on a guest it follows the host's broadcasts and drives the game
    /// clock; on every machine it turns local skips into requests and raises
    /// <see cref="TimeAdvanced"/> once per applied skip.
    /// </summary>
    public sealed class GameTimeReplica
    {
        private readonly RequestClient requests;
        private readonly ILog log;
        private readonly Func<bool> followsHost;

        internal GameTimeReplica(RequestClient requests, ILog log, Func<bool> followsHost)
        {
            this.requests = requests;
            this.log = log ?? new NullLog();
            this.followsHost = followsHost;
        }

        /// <summary>The game clock; null in tests that leave time alone.</summary>
        public IGameClock Clock { get; set; }

        public GameClockFollower Follower { get; } = new GameClockFollower();

        /// <summary>A skip was applied: game time went from the first ticks to the second, at a player's request.</summary>
        public event Action<long, long, byte> TimeAdvanced;

        /// <summary>Asks the host to skip <paramref name="gameSeconds"/>; <paramref name="done"/> gets its answer.</summary>
        public void RequestSkip(double gameSeconds, Action<Response> done = null) => RequestSkip(gameSeconds, TimeSkipKind.Other, done);

        /// <summary>Asks the host to skip time for <paramref name="kind"/>; the host may accept a fast travel's without skipping.</summary>
        public void RequestSkip(double gameSeconds, TimeSkipKind kind, Action<Response> done = null)
        {
            var w = new NetWriter(9);
            w.Double(gameSeconds);
            w.Byte((byte)kind);
            requests.Send(RequestKind.TimeSkip, w.ToArray(), r =>
            {
                log.Info(r.Ok && r.Result.Length > 0 ? "time vote started" : r.Ok ? $"time skip of {gameSeconds:F0} s accepted" : $"time skip of {gameSeconds:F0} s refused: {r.Reason}");
                done?.Invoke(r);
            });
        }

        internal void OnTimeSet(TimeSet m, double hostNow)
        {
            if (followsHost() && !Follower.OnTimeSet(m, hostNow))
            {
                return;
            }
            if (m.Reason == TimeReason.Skip)
            {
                log.Info($"time skipped by player {m.By}: {new DateTime(m.FromTicks):u} to {new DateTime(m.Ticks):u}");
                TimeAdvanced?.Invoke(m.FromTicks, m.Ticks, m.By);
            }
        }

        internal void Tick(double hostNow)
        {
            if (Clock != null && followsHost() && Follower.Known)
            {
                long t = Follower.Now(hostNow, out bool jump);
                Clock.Show(t, jump);
            }
        }
    }
}
