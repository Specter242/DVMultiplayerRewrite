using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using DvMp.Core.Session;
using UnityModManagerNet;

namespace DvMp
{
    internal static class GameModSettings
    {
        private static readonly HashSet<string> AlwaysPersonal = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DvMp", "0DvMpPreload", "FrameProbe" };

        private static string Folder => Main.Mod.Path;

        private static string BackupFolder => Path.Combine(Folder, "SettingsBackup");

        /// <summary>Files the preloader copies into their mods' folders at the next start.</summary>
        internal static string PendingFolder => Path.Combine(Folder, "SettingsPending");

        private static string PersonalFile => Path.Combine(Folder, "PersonalMods.txt");

        private static string personalText;

        /// <summary>The player's own personal mods, by ID, comma separated (kept in PersonalMods.txt).</summary>
        internal static string PersonalText
        {
            get
            {
                if (personalText == null)
                {
                    try
                    {
                        personalText = File.Exists(PersonalFile) ? string.Join(", ", File.ReadAllLines(PersonalFile).Select(l => l.Trim()).Where(l => l.Length > 0)) : "";
                    }
                    catch (Exception e)
                    {
                        Main.Log.Warn($"personal mods not read: {e.Message}");
                        personalText = "";
                    }
                }
                return personalText;
            }
            set
            {
                if (value == PersonalText)
                {
                    return;
                }
                personalText = value ?? "";
                try
                {
                    File.WriteAllLines(PersonalFile, Split(personalText));
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"personal mods not saved: {e.Message}");
                }
            }
        }

        private static IEnumerable<string> Split(string text) => (text ?? "").Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0);

        internal static HashSet<string> Personal()
        {
            var personal = new HashSet<string>(AlwaysPersonal, StringComparer.OrdinalIgnoreCase);
            personal.UnionWith(Split(PersonalText));
            foreach (var mod in GameIdentity.Mods())
            {
                if (mod.Compatibility == ModCompatibility.ClientOnly)
                {
                    personal.Add(mod.Id);
                }
            }
            return personal;
        }

        // ---- Each mod's settings object ----

        private static readonly Dictionary<string, FieldInfo> objectFields = new Dictionary<string, FieldInfo>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The mod's settings object: the one Unity Mod Manager settings instance its assembly keeps
        /// in a static field. Null when there is none, or more than one (which to load is unclear).
        /// </summary>
        private static UnityModManager.ModSettings ObjectOf(UnityModManager.ModEntry entry)
        {
            if (entry.Assembly == null)
            {
                return null;
            }
            if (!objectFields.TryGetValue(entry.Info.Id, out var field))
            {
                var found = new List<FieldInfo>();
                foreach (var type in HarmonyLib.AccessTools.GetTypesFromAssembly(entry.Assembly))
                {
                    if (type.ContainsGenericParameters)
                    {
                        continue;
                    }
                    foreach (var f in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (typeof(UnityModManager.ModSettings).IsAssignableFrom(f.FieldType) && !f.FieldType.ContainsGenericParameters)
                        {
                            found.Add(f);
                        }
                    }
                }
                var holding = found.Where(f => SafeValue(f) != null).ToList();
                field = holding.Select(SafeValue).Distinct().Count() == 1 ? holding[0] : null;
                objectFields[entry.Info.Id] = field;
                if (field == null && found.Count > 0)
                {
                    Main.Log.Info($"settings of {entry.Info.Id}: {found.Count} settings fields, {holding.Count} set; not loaded live");
                }
            }
            return field != null ? SafeValue(field) : null;
        }

        private static UnityModManager.ModSettings SafeValue(FieldInfo f)
        {
            try
            {
                return f.GetValue(null) as UnityModManager.ModSettings;
            }
            catch
            {
                return null;
            }
        }

        private static string FilePath(UnityModManager.ModEntry entry) => Path.Combine(entry.Path, "Settings.xml");

        private static string Serialize(UnityModManager.ModSettings settings)
        {
            using (var writer = new StringWriter())
            {
                new XmlSerializer(settings.GetType()).Serialize(writer, settings);
                return writer.ToString();
            }
        }

        /// <summary>The mod's settings as this game has them: its object's, else its file's; null for neither.</summary>
        private static (string xml, bool live)? Current(UnityModManager.ModEntry entry)
        {
            var settings = ObjectOf(entry);
            if (settings != null)
            {
                return (Serialize(settings), true);
            }
            var path = FilePath(entry);
            return File.Exists(path) ? (File.ReadAllText(path), false) : ((string, bool)?)null;
        }

        // ---- What a game shares ----

        /// <summary>This game's shared settings, by mod ID: each active mod that is not personal and has settings.</summary>
        internal static IReadOnlyDictionary<string, SharedSetting> Shared()
        {
            var shared = new Dictionary<string, SharedSetting>(StringComparer.Ordinal);
            var personal = Personal();
            foreach (var entry in UnityModManager.modEntries)
            {
                if (!entry.Active || personal.Contains(entry.Info.Id))
                {
                    continue;
                }
                try
                {
                    var current = Current(entry);
                    if (current.HasValue && current.Value.xml.Length <= ModSettingsMessage.MaxXml)
                    {
                        shared[entry.Info.Id] = new SharedSetting { Xml = current.Value.xml, Live = current.Value.live, Digest = Digest(current.Value.xml) };
                    }
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"settings of {entry.Info.Id} not read: {e.GetBaseException().Message}");
                }
            }
            return shared;
        }

        internal static Dictionary<string, string> Digests() => Shared().ToDictionary(kv => kv.Key, kv => kv.Value.Digest);

        /// <summary>A hash of the settings without key bindings or XML formatting.</summary>
        internal static string Digest(string xml)
        {
            string canonical;
            try
            {
                var doc = XDocument.Parse(xml);
                foreach (var key in KeyBindings(doc).ToList())
                {
                    key.Remove();
                }
                var root = doc.Root;
                root?.Attributes().Where(a => a.IsNamespaceDeclaration).Remove();
                canonical = root?.ToString(SaveOptions.DisableFormatting) ?? "";
            }
            catch (XmlException)
            {
                canonical = xml;
            }
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
                return BitConverter.ToString(hash, 0, 16).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>Unity Mod Manager's key bindings in settings XML: an element holding a keyCode.</summary>
        private static IEnumerable<XElement> KeyBindings(XDocument doc) =>
            doc.Descendants().Where(e => e.Element("keyCode") != null);

        /// <summary>An element's path from the root, by name and index among same-named siblings.</summary>
        private static string PathOf(XElement e)
        {
            var parts = new List<string>();
            for (var x = e; x != null; x = x.Parent)
            {
                int index = x.Parent == null ? 0 : x.ElementsBeforeSelf(x.Name).Count();
                parts.Add(x.Name.LocalName + "[" + index + "]");
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        /// <summary>The host's settings with this player's own key bindings in them.</summary>
        private static string KeepOwnKeys(string hostXml, string ownXml)
        {
            if (ownXml == null)
            {
                return hostXml;
            }
            try
            {
                var host = XDocument.Parse(hostXml);
                var own = XDocument.Parse(ownXml);
                var ownKeys = KeyBindings(own).ToDictionary(PathOf, e => e);
                bool changed = false;
                foreach (var key in KeyBindings(host).ToList())
                {
                    if (ownKeys.TryGetValue(PathOf(key), out var mine))
                    {
                        key.ReplaceWith(new XElement(mine));
                        changed = true;
                    }
                }
                return changed ? host.Declaration + host.ToString() : hostXml;
            }
            catch (XmlException)
            {
                return hostXml;
            }
        }

        // ---- Taking the host's, and restoring one's own ----

        internal static bool HasBackups => Directory.Exists(BackupFolder) && Directory.GetFiles(BackupFolder, "*.xml").Length > 0;

        private static int backupCount;
        private static DateTime backupCountAt;

        /// <summary>Mods with a backup of this player's own settings (read at most once a second: the panel asks every frame).</summary>
        internal static int BackupCount
        {
            get
            {
                if ((DateTime.UtcNow - backupCountAt).TotalSeconds >= 1)
                {
                    backupCountAt = DateTime.UtcNow;
                    backupCount = Directory.Exists(BackupFolder) ? Directory.GetFiles(BackupFolder, "*.xml").Length : 0;
                }
                return backupCount;
            }
        }

        private static string BackupPath(string modId) => Path.Combine(BackupFolder, modId + ".xml");

        private static bool SafeId(string modId) => !string.IsNullOrEmpty(modId) && modId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && modId != "." && modId != "..";

        /// <summary>
        /// Takes the host's settings for one mod. Returns true if loaded now, false if they wait
        /// for the next start, null if not taken (a personal or unknown mod, or unreadable).
        /// </summary>
        internal static bool? Take(ModSettingsMessage m, ISet<string> personal)
        {
            var entry = UnityModManager.FindMod(m.ModId);
            if (entry == null || !entry.Active || !SafeId(m.ModId) || personal.Contains(m.ModId))
            {
                Main.Log.Info($"host's settings for {m.ModId}: not taken (not an active shared mod here)");
                return null;
            }
            try
            {
                var current = Current(entry);
                var merged = KeepOwnKeys(m.Xml, current?.xml);
                var settings = ObjectOf(entry);
                Directory.CreateDirectory(BackupFolder);
                // The player's own, from before the first host's: a later host's never replaces it.
                if (!File.Exists(BackupPath(m.ModId)) && current.HasValue)
                {
                    File.WriteAllText(BackupPath(m.ModId), current.Value.xml);
                }
                if (settings != null)
                {
                    Load(settings, merged);
                    Main.Log.Info($"host's settings for {m.ModId}: loaded");
                    return true;
                }
                Directory.CreateDirectory(PendingFolder);
                File.WriteAllText(Path.Combine(PendingFolder, m.ModId + ".xml"), merged);
                Main.Log.Info($"host's settings for {m.ModId}: no settings object found; its file is replaced at the next start");
                return false;
            }
            catch (Exception e)
            {
                Main.Log.Warn($"host's settings for {m.ModId} not taken: {e.GetBaseException().Message}");
                return null;
            }
        }

        /// <summary>
        /// Loads settings XML into the mod's own settings object, field by field as deserializing
        /// would set them (public fields and properties), so every reference to it sees them.
        /// </summary>
        private static void Load(UnityModManager.ModSettings settings, string xml)
        {
            var type = settings.GetType();
            object fresh;
            using (var reader = new StringReader(xml))
            {
                fresh = new XmlSerializer(type).Deserialize(reader);
            }
            foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                if (!f.IsInitOnly && !f.IsDefined(typeof(XmlIgnoreAttribute), true))
                {
                    f.SetValue(settings, f.GetValue(fresh));
                }
            }
            foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && p.GetSetMethod() != null && !p.IsDefined(typeof(XmlIgnoreAttribute), true))
                {
                    p.SetValue(settings, p.GetValue(fresh));
                }
            }
            if (settings is IDrawable drawable)
            {
                try
                {
                    drawable.OnChange();
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"{type.FullName}.OnChange: {e.GetBaseException().Message}");
                }
            }
        }

        /// <summary>
        /// Puts back this player's own settings for every mod with a backup: loaded now where the
        /// mod's object is found (and written to its file), else at the next start. Returns the
        /// mods restored now and those at the next start.
        /// </summary>
        internal static (List<string> now, List<string> nextStart) Restore()
        {
            var now = new List<string>();
            var later = new List<string>();
            if (!Directory.Exists(BackupFolder))
            {
                return (now, later);
            }
            foreach (var backup in Directory.GetFiles(BackupFolder, "*.xml"))
            {
                string modId = Path.GetFileNameWithoutExtension(backup);
                try
                {
                    string xml = File.ReadAllText(backup);
                    var entry = UnityModManager.FindMod(modId);
                    var settings = entry != null && entry.Active ? ObjectOf(entry) : null;
                    if (settings != null)
                    {
                        Load(settings, xml);
                        File.WriteAllText(FilePath(entry), xml);
                        now.Add(modId);
                    }
                    else
                    {
                        Directory.CreateDirectory(PendingFolder);
                        File.WriteAllText(Path.Combine(PendingFolder, modId + ".xml"), xml);
                        later.Add(modId);
                    }
                    File.Delete(backup);
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"own settings for {modId} not restored: {e.GetBaseException().Message}");
                }
            }
            Main.Log.Info($"own settings restored: now {string.Join(", ", now)}; at the next start {string.Join(", ", later)}");
            return (now, later);
        }
    }
}
