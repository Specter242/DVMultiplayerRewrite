using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;

namespace DvMp
{
    internal static class RearrangedCompat
    {
        /// <summary>Each mod's ID and the type that loads its multiplayer part.</summary>
        private static readonly (string modId, string sync)[] Mods =
        {
            ("RearrangedS282", "RearrangedS282.MultiplayerSync"),
            ("RearrangedS060", "RearrangedS060.S060MultiplayerSync"),
        };

        /// <summary>Waits until the mods have loaded (as <see cref="PassengerJobsCompat"/>), then covers each active one.</summary>
        public static IEnumerator AttachAfterModsLoad()
        {
            for (int frame = 0; frame < 300; frame++)
            {
                yield return null;
                if (Mods.All(m => UnityModManager.FindMod(m.modId) is var e && (e == null || !e.Enabled || e.Active)))
                {
                    break;
                }
            }
            var watched = new System.Collections.Generic.List<(string modId, FieldInfo loaded)>();
            foreach (var (modId, sync) in Mods)
            {
                try
                {
                    if (Attach(modId, sync) is FieldInfo loaded)
                    {
                        watched.Add((modId, loaded));
                    }
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"{modId}: not attached ({e.GetBaseException().Message}); its arrangements are not synchronized");
                }
            }
            // The mod retries every frame for a while: say once whether its part started.
            float until = Time.realtimeSinceStartup + 120;
            while (watched.Count > 0)
            {
                foreach (var w in watched.ToList())
                {
                    if ((bool)w.loaded.GetValue(null))
                    {
                        Main.Log.Info($"{w.modId}: its multiplayer part runs over DvMp's MPAPI layer");
                        watched.Remove(w);
                    }
                    else if (Time.realtimeSinceStartup > until)
                    {
                        Main.Log.Warn($"{w.modId}: its multiplayer part did not start in 2 minutes (its own log says why)");
                        watched.Remove(w);
                    }
                }
                yield return null;
            }
        }

        /// <summary>Covers the mod's TryLoadBridge; its <c>bridgeLoaded</c> field when covered, else null.</summary>
        private static FieldInfo Attach(string modId, string sync)
        {
            var mod = UnityModManager.FindMod(modId);
            if (mod == null || !mod.Active)
            {
                if (mod != null && mod.Enabled)
                {
                    Main.Log.Warn($"{modId} is enabled but did not load; DvMp's adapter is not attached");
                }
                return null;
            }
            var type = AccessTools.TypeByName(sync);
            var tryLoad = type == null ? null : AccessTools.Method(type, "TryLoadBridge");
            var loaded = type == null ? null : AccessTools.Field(type, "bridgeLoaded");
            if (tryLoad == null || loaded == null || loaded.FieldType != typeof(bool) || !loaded.IsStatic)
            {
                Main.Log.Warn($"{modId} {mod.Info.Version}: {sync}.TryLoadBridge or bridgeLoaded not found; its arrangements are not synchronized");
                return null;
            }
            if ((bool)loaded.GetValue(null))
            {
                Main.Log.Info($"{modId} {mod.Info.Version}: its multiplayer part is already running");
                return null;
            }
            if (!MultiplayerStandIn.Cover(tryLoad, modId))
            {
                return null;
            }
            Main.Log.Info($"{modId} {mod.Info.Version}: its multiplayer part may start over DvMp's MPAPI layer");
            return loaded;
        }
    }
}
