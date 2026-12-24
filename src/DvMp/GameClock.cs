using System;
using DV;
using DV.Utils;
using DV.WeatherSystem;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    public sealed class GameClock : IGameClock
    {
        /// <summary>True while the session applies a skip, so the patch lets the game's skip through.</summary>
        internal static bool Applying;

        private static WeatherPresetManager Manager
        {
            get
            {
                var driver = SingletonBehaviour<WeatherDriver>.Instance;
                return driver != null ? driver.manager : null;
            }
        }

        public static bool Available => Manager != null && Manager.todSky != null && Manager.todTime != null;

        public long Now => Available ? Manager.DateTime.Ticks : 0;

        public double Rate
        {
            get
            {
                var m = Manager;
                if (m == null || m.todTime == null || !m.todTime.ProgressTime || m.todSky.Cycle.Hour.IsOverridden)
                {
                    return 0;
                }
                float minutes = m.todTime.DayLengthInMinutes;
                return minutes > 0 ? 1440.0 / minutes * Time.timeScale : 0;
            }
        }

        public void Advance(double gameSeconds)
        {
            Applying = true;
            try
            {
                TimeAdvance.AdvanceTime((float)gameSeconds);
            }
            finally
            {
                Applying = false;
            }
        }

        public void Show(long ticks, bool jump)
        {
            var m = Manager;
            if (m == null)
            {
                return;
            }
            // The game's own progression keeps running between ticks, so its minute and hour events
            // still fire; this only pins the time to the host's each tick.
            m.todSky.Cycle.DateTime = new DateTime(ticks, DateTimeKind.Utc);
            if (jump)
            {
                m.RefreshTimeOfDay();
            }
        }

        /// <summary>
        /// After this player's own skip, the game's sleep cooldown counts from the new time, as it
        /// does in single player; the skip arrives a round trip after the bed set it.
        /// </summary>
        private static readonly TimeSpan BedWindow = TimeSpan.FromMinutes(10);

        internal static void OnTimeAdvanced(LocalReplica local, long from, long to, byte by)
        {
            var bed = by == local.PlayerId ? SingletonBehaviour<BedSleepingController>.Instance : null;
            if (bed != null)
            {
                // The vote can outlast the bed window at high time scales. Match the
                // original request, before the wait, and leave travel out of it.
                var vote = TimeVote.Read(local);
                if (vote?.Requester == by && vote.Kind == TimeSkipKind.FastTravel) return;
                long requestedAt = vote?.Requester == by ? vote.RequestedAt : from;
                if (Math.Abs(bed.lastWakeTime.Ticks - requestedAt) < BedWindow.Ticks)
                {
                    bed.lastWakeTime = new DateTime(to, DateTimeKind.Utc);
                }
            }
        }
    }

    /// <summary>
    /// Every skip in the game (bed, fast travel, the console) goes through
    /// <see cref="TimeAdvance.AdvanceTime"/>. On the host it runs, then the session tells everyone;
    /// on a joined guest it becomes a request the host checks against the time-skip setting.
    /// </summary>
    [HarmonyPatch(typeof(TimeAdvance), nameof(TimeAdvance.AdvanceTime))]
    internal static class TimeAdvancePatch
    {
        private static bool Prefix(float amountOfTimeToSkipInSeconds, out long __state)
        {
            __state = -1;
            var runner = Runner.Instance;
            if (GameClock.Applying || runner == null)
            {
                return true;
            }
            try
            {
                // Fast travel calls this after the teleport, still inside its coroutine.
                var kind = FastTravelController.IsFastTravelling ? TimeSkipKind.FastTravel : TimeSkipKind.Other;
                if (runner.Host != null && runner.Host.GameClock != null)
                {
                    if (kind == TimeSkipKind.FastTravel && !runner.Host.FastTravelSkipsTime)
                    {
                        Main.Log.Info($"fast travel: {amountOfTimeToSkipInSeconds:F0} s not skipped (host setting)");
                        return false;
                    }
                    __state = runner.Host.GameClock.Now;
                    return true;
                }
                if (runner.Client != null && runner.Client.State == ClientState.Joined)
                {
                    runner.Client.Local.Time.RequestSkip(amountOfTimeToSkipInSeconds, kind, r =>
                    {
                        if (!r.Ok)
                        {
                            runner.Notify("Time skip refused: " + r.Reason);
                        }
                    });
                    return false;
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"time skip: {e}");
            }
            return true;
        }

        private static void Postfix(long __state)
        {
            if (__state >= 0)
            {
                Runner.Instance?.Host?.OnHostSkipped(__state);
            }
        }
    }
}
