using System.Reflection;
using HarmonyLib;
using UnityModManagerNet;

namespace DvMp
{
    internal static class MultiplayerStandIn
    {
        private static Harmony harmony;
        private static int depth;

        /// <summary>
        /// While <paramref name="method"/> runs, <c>FindMod("Multiplayer")</c> answers DvMp's entry.
        /// False, logged, when the layer is not running or the method is missing.
        /// </summary>
        public static bool Cover(MethodBase method, string who)
        {
            if (!MpapiLoader.LayerStarted)
            {
                Main.Log.Info($"{who}: DvMp's MPAPI layer is not running, so its multiplayer part stays off");
                return false;
            }
            if (method == null)
            {
                Main.Log.Warn($"{who}: the method that starts its multiplayer part was not found; it stays off");
                return false;
            }
            if (harmony == null)
            {
                harmony = new Harmony(Main.Mod.Info.Id + ".multiplayer-stand-in");
                harmony.Patch(AccessTools.Method(typeof(UnityModManager), nameof(UnityModManager.FindMod)),
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(MultiplayerStandIn), nameof(Answer))));
            }
            harmony.Patch(method,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(MultiplayerStandIn), nameof(Enter))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(MultiplayerStandIn), nameof(Leave))));
            return true;
        }

        private static void Enter() => depth++;

        // A finalizer runs however the method ends, so the count always comes back down.
        private static void Leave() => depth--;

        private static bool Answer(string id, ref UnityModManager.ModEntry __result)
        {
            if (depth <= 0 || id != "Multiplayer")
            {
                return true;
            }
            __result = Main.Mod;
            return false;
        }
    }
}
