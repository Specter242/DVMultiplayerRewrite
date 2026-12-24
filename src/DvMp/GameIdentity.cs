using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DV.Utils;
using DvMp.Core.Session;
using Newtonsoft.Json.Linq;
using UnityModManagerNet;

namespace DvMp
{
    public static class GameIdentity
    {
        /// <summary>
        /// Every active mod, including DvMp. A mod declares itself in its Info.json, ours first, then MPAPI's
        /// key, so the owner's MPAPI mods keep working: <c>"DvMpCompatibility"</c> (Everyone,
        /// HostOnly, ClientOnly, Incompatible) with an optional <c>"DvMpMinPeerVersion"</c>, or
        /// <c>"MultiplayerCompatibility"</c> (All, Host, Client, Incompatible), which a registration
        /// through MPAPI's <c>SetModCompatibility</c> overrides. Undeclared mods need the exact
        /// version everywhere.
        /// </summary>
        public static List<ModInfo> Mods()
        {
            var mods = new List<ModInfo>();
            foreach (var entry in UnityModManager.modEntries)
            {
                // DvMp itself too: its version is checked first, its build here.
                if (!entry.Active)
                {
                    continue;
                }
                var json = ReadInfo(entry.Path);
                registered.TryGetValue(entry.Info.Id, out var mpapi);
                var (compatibility, minPeer) = ModInfo.Declared((string)json?["DvMpCompatibility"], (string)json?["DvMpMinPeerVersion"], mpapi,
                    (string)json?["MultiplayerCompatibility"]);
                var info = new ModInfo { Id = entry.Info.Id, Version = entry.Info.Version, Compatibility = compatibility, MinPeerVersion = minPeer, Build = Build(entry.Path) };
                mods.Add(info);
            }
            // The game itself, as a mod everyone needs at the same build: a save from another
            // build would load without the game's upgrade step.
            mods.Add(new ModInfo { Id = "Derail Valley", Version = UnityEngine.Application.version, Compatibility = ModCompatibility.Everyone });
            return mods;
        }

        // Snapshot Unity objects on the main thread. Read large bundles sequentially on
        // a worker during game startup. Never put a path or exception in a peer message.
        private static readonly Dictionary<string, string> builds = new Dictionary<string, string>(StringComparer.Ordinal);
        internal static bool Preparing { get; private set; }

        internal static bool CheckNewMods(Runner runner)
        {
            if (!Preparing && UnityModManager.modEntries.Any(m => m.Active && !string.IsNullOrEmpty(m.Path) && !builds.ContainsKey(m.Path)))
                runner.StartCoroutine(PrepareBuilds());
            return !Preparing;
        }

        internal static System.Collections.IEnumerator PrepareBuilds()
        {
            Preparing = true;
            yield return null;
            var folders = UnityModManager.modEntries.Where(m => m.Active).Select(m => m.Path).Where(p => !string.IsNullOrEmpty(p) && !builds.ContainsKey(p)).Distinct().ToArray();
            var errors = new List<string>();
            var scan = System.Threading.Tasks.Task.Run(() =>
            {
                var results = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var folder in folders)
                {
                    if (string.IsNullOrEmpty(folder))
                        continue;
                    try
                    {
                        results[folder] = ModFingerprint.Compute(folder);
                    }
                    catch (Exception e)
                    {
                        results[folder] = ModFingerprint.Unreadable;
                        errors.Add($"{folder}: could not verify mod files: {e.Message}");
                    }
                }
                return results;
            });
            while (!scan.IsCompleted)
                yield return null;
            if (scan.IsFaulted)
                Main.Log.Warn($"Mod verification failed: {scan.Exception}");
            else
                foreach (var pair in scan.Result)
                    builds[pair.Key] = pair.Value;
            Preparing = false;
            foreach (var error in errors)
                Main.Log.Warn(error);
        }

        private static string Build(string folder) =>
            folder != null && builds.TryGetValue(folder, out var known) ? known : ModFingerprint.Unreadable;

        private static readonly Dictionary<string, string> registered = new Dictionary<string, string>(StringComparer.Ordinal);

        public static void RegisterMpapiCompatibility(string modId, string mpapiCompatibility)
        {
            if (!string.IsNullOrEmpty(modId))
            {
                registered[modId] = mpapiCompatibility;
            }
        }

        private static JObject ReadInfo(string folder)
        {
            try
            {
                var path = Directory.GetFiles(folder, "*.json").FirstOrDefault(f => Path.GetFileName(f).Equals("Info.json", StringComparison.OrdinalIgnoreCase));
                return path == null ? null : JObject.Parse(File.ReadAllText(path));
            }
            catch (Exception e)
            {
                Main.Log.Warn($"{folder}: Info.json not read: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// A hash of each table a NetId or index refers to. Bogie places travel as indexes into
        /// <c>OrderedRailtracks</c>, so its order and each track's name and length must match;
        /// junctions as indexes into <c>OrderedJunctions</c>.
        /// </summary>
        public static Dictionary<string, string> Tables()
        {
            var tracks = new StringBuilder();
            foreach (var t in SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks)
            {
                var set = t.GetKinkedPointSet();
                tracks.Append(t.name).Append('|').Append(set != null ? set.span.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "-").Append('\n');
            }
            var registry = SingletonBehaviour<RailTrackRegistryBase>.Instance;
            return new Dictionary<string, string>
            {
                ["tracks"] = Hash(tracks.ToString()),
                // The game's own hash of its ordered junctions; junctions travel as indexes into that order.
                ["junctions"] = registry.JunctionsHash,
                ["turntables"] = Hash(GameTurntables.IdTable()),
                // Cars travel by livery ID: a car pack (CCL) on one side only would leave the other unable to show them.
                ["car types"] = Hash(string.Join("\n", DV.Globals.G.Types.Liveries.Select(l => l.id).OrderBy(id => id, System.StringComparer.Ordinal))),
            };
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                return BitConverter.ToString(bytes, 0, 8).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
