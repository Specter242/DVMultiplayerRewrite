using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    /// <summary>
    /// The game's turntables by index into their unique IDs in ordinal order. While another
    /// player turns one, its lever is disabled here and it shows their angle without snapping.
    /// Pushing a handle still turns it locally; that asks for the lease, which is refused and the
    /// table is put back.
    /// </summary>
    public sealed class GameTurntables : ITurntableWorld
    {
        private readonly TurntableController[] controllers;
        private readonly Dictionary<TurntableRailTrack, int> index = new Dictionary<TurntableRailTrack, int>();
        private readonly Dictionary<int, float> lastReported = new Dictionary<int, float>();
        private bool applying;

        public GameTurntables()
        {
            controllers = UnityEngine.Object.FindObjectsOfType<TurntableController>()
                .Where(c => c.turntable != null)
                .OrderBy(c => c.turntable.uniqueID, StringComparer.Ordinal)
                .ToArray();
            for (int i = 0; i < controllers.Length; i++)
            {
                index[controllers[i].turntable] = i;
            }
            Current = this;
        }

        internal static GameTurntables Current { get; private set; }

        public static void Stop() => Current = null;

        /// <summary>The unique IDs in index order, for the handshake's table hash.</summary>
        public static string IdTable() => string.Join("\n", UnityEngine.Object.FindObjectsOfType<TurntableController>()
            .Where(c => c.turntable != null).Select(c => c.turntable.uniqueID).OrderBy(id => id, StringComparer.Ordinal));

        public int Count => controllers.Length;

        public float Angle(int i) => controllers[i].turntable.currentYRotation;

        public void Show(int i, float angle)
        {
            Set(i, angle);
            controllers[i].PlayerControlAllowed = false;
        }

        public void Release(int i, float angle)
        {
            Set(i, angle);
            controllers[i].PlayerControlAllowed = true;
        }

        private void Set(int i, float angle)
        {
            applying = true;
            try
            {
                controllers[i].SetAngle(angle, forceNoSnapping: true);
                lastReported[i] = controllers[i].turntable.currentYRotation;
            }
            finally
            {
                applying = false;
            }
        }

        public event Action<int, float> LocalTurned;

        internal void OnRotated(TurntableRailTrack table)
        {
            if (applying || !index.TryGetValue(table, out var i))
            {
                return;
            }
            float angle = table.currentYRotation;
            if (lastReported.TryGetValue(i, out var before) && Mathf.Approximately(before, angle))
            {
                return;
            }
            lastReported[i] = angle;
            LocalTurned?.Invoke(i, angle);
        }
    }

    /// <summary>The lever, pushing and snapping all turn a table through <c>RotateToTargetRotation</c>.</summary>
    [HarmonyPatch(typeof(TurntableRailTrack), nameof(TurntableRailTrack.RotateToTargetRotation))]
    internal static class TurntableRotatePatch
    {
        private static void Postfix(TurntableRailTrack __instance)
        {
            try
            {
                GameTurntables.Current?.OnRotated(__instance);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"turntable: {e}");
            }
        }
    }
}
