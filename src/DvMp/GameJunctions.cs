using System;
using System.Collections.Generic;
using DV.Utils;
using DvMp.Core.Session;
using HarmonyLib;

namespace DvMp
{
    public sealed class GameJunctions : IJunctionWorld
    {
        private readonly Junction[] junctions;
        private readonly Dictionary<Junction, int> index = new Dictionary<Junction, int>();
        private bool applying;

        public GameJunctions()
        {
            junctions = SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedJunctions;
            for (int i = 0; i < junctions.Length; i++)
            {
                index[junctions[i]] = i;
            }
            Current = this;
        }

        /// <summary>The live instance the patch reports to; replaced when a session starts.</summary>
        internal static GameJunctions Current { get; private set; }

        /// <summary>Stops reporting throws (the session ended).</summary>
        public static void Stop() => Current = null;

        public int Count => junctions.Length;

        public byte Selected(int i) => junctions[i].selectedBranch;

        public int Branches(int i) => junctions[i].outBranches.Count;

        public void Apply(int i, byte branch, SwitchMode mode)
        {
            applying = true;
            try
            {
                junctions[i].Switch((Junction.SwitchMode)mode, branch);
            }
            finally
            {
                applying = false;
            }
        }

        public event Action<int, byte, SwitchMode> LocalSwitched;

        internal void OnSwitched(Junction junction, Junction.SwitchMode mode)
        {
            if (applying || !index.TryGetValue(junction, out var i))
            {
                return;
            }
            LocalSwitched?.Invoke(i, junction.selectedBranch, (SwitchMode)mode);
        }
    }

    /// <summary>
    /// Every throw (lever, radio, remote, gadget, a train running through, the save loading) ends
    /// in <c>Junction.Switch(mode, branch)</c>; the session hears of each one not its own.
    /// </summary>
    [HarmonyPatch(typeof(Junction), nameof(Junction.Switch), typeof(Junction.SwitchMode), typeof(byte))]
    internal static class JunctionSwitchPatch
    {
        private static void Postfix(Junction __instance, Junction.SwitchMode mode)
        {
            try
            {
                GameJunctions.Current?.OnSwitched(__instance, mode);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"junction switch: {e}");
            }
        }
    }
}
