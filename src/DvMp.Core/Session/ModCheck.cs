using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public enum ModCompatibility : byte
    {
        /// <summary>Not declared: treated as <see cref="Everyone"/> with the exact version.</summary>
        Unknown = 0,

        /// <summary>Every player needs it, at a version the others accept.</summary>
        Everyone = 1,

        /// <summary>Only the host runs it; a guest may have it or not.</summary>
        HostOnly = 2,

        /// <summary>Each player may have it or not (cosmetic, local tools).</summary>
        ClientOnly = 3,

        /// <summary>No session may run with it on any side.</summary>
        Incompatible = 4,
    }

    /// <summary>One enabled mod as a player reports it in <see cref="Hello"/>.</summary>
    public sealed class ModInfo
    {
        public string Id;
        public string Version;
        public ModCompatibility Compatibility;

        /// <summary>
        /// The oldest version of this mod another player may run with this one, for
        /// <see cref="ModCompatibility.Everyone"/>; empty means this exact version.
        /// </summary>
        public string MinPeerVersion = "";

        /// <summary>
        /// A fingerprint of the mod's installed assemblies and gameplay content; empty if not
        /// known. Two players with one version but different builds (a missing or older adapter
        /// assembly beside the same Info.json) cannot play together: every player needs the same build.
        /// </summary>
        public string Build = "";

        public void Write(NetWriter w)
        {
            w.String(Id);
            w.String(Version);
            w.Byte((byte)Compatibility);
            w.String(MinPeerVersion ?? "");
            w.String(Build ?? "");
        }

        public static ModInfo Read(NetReader r)
        {
            var m = new ModInfo { Id = r.String(), Version = r.String() };
            if (string.IsNullOrEmpty(m.Id))
            {
                throw new MalformedMessageException("mod without an ID");
            }
            byte c = r.Byte();
            if (c > (byte)ModCompatibility.Incompatible)
            {
                throw new MalformedMessageException($"mod {m.Id}: compatibility {c}");
            }
            m.Compatibility = (ModCompatibility)c;
            m.MinPeerVersion = r.String();
            m.Build = r.String();
            return m;
        }

        /// <summary>MPAPI's <c>MultiplayerCompatibility</c> (Info.json key or API registration) in our terms.</summary>
        public static ModCompatibility FromMpApi(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "all": return ModCompatibility.Everyone;
                case "host": return ModCompatibility.HostOnly;
                case "client": return ModCompatibility.ClientOnly;
                case "incompatible": return ModCompatibility.Incompatible;
                default: return ModCompatibility.Unknown;
            }
        }

        /// <summary>
        /// A mod's declaration, most specific first: its Info.json <c>DvMpCompatibility</c>
        /// (Everyone, HostOnly, ClientOnly, Incompatible) with <c>DvMpMinPeerVersion</c>; then what
        /// it registered at run time through MPAPI's <c>SetModCompatibility</c> (as Multiplayer, a
        /// registration overrides Info.json's MPAPI key); then Info.json's
        /// <c>MultiplayerCompatibility</c>. MPAPI's <c>Undefined</c> counts as no declaration.
        /// </summary>
        public static (ModCompatibility compatibility, string minPeerVersion) Declared(string dvmp, string dvmpMinPeer, string registeredMpapi, string mpapiJson)
        {
            if (!string.IsNullOrEmpty(dvmp) && Enum.TryParse<ModCompatibility>(dvmp, true, out var c) && Enum.IsDefined(typeof(ModCompatibility), c))
            {
                return (c, dvmpMinPeer ?? "");
            }
            var registered = FromMpApi(registeredMpapi);
            if (registered != ModCompatibility.Unknown)
            {
                return (registered, "");
            }
            return (FromMpApi(mpapiJson), "");
        }

        public override string ToString() => $"{Id} {Version}";
    }

    /// <summary>
    /// The host's comparison of a joining player's mods and world tables with its own. Pure, so
    /// every rule is unit tested; the result lists every difference, not just the first.
    /// </summary>
    public sealed class ModCheckResult
    {
        public readonly List<string> Missing = new List<string>();
        public readonly List<string> Extra = new List<string>();
        public readonly List<string> WrongVersion = new List<string>();
        public readonly List<string> Incompatible = new List<string>();
        public readonly List<string> Tables = new List<string>();
        public readonly List<string> Settings = new List<string>();

        public bool Ok => Missing.Count + Extra.Count + WrongVersion.Count + Incompatible.Count + Tables.Count + Settings.Count == 0;

        /// <summary>A reason a player can act on, one line per kind of difference.</summary>
        public string Reason()
        {
            var lines = new List<string>();
            if (Missing.Count > 0)
            {
                lines.Add("Install (the host has them): " + string.Join(", ", Missing));
            }
            if (Extra.Count > 0)
            {
                lines.Add("Disable (the host doesn't have them): " + string.Join(", ", Extra));
            }
            if (WrongVersion.Count > 0)
            {
                lines.Add("Wrong version: " + string.Join("; ", WrongVersion));
            }
            if (Incompatible.Count > 0)
            {
                lines.Add("Not usable in multiplayer: " + string.Join(", ", Incompatible));
            }
            if (Tables.Count > 0)
            {
                lines.Add("Different world (a map, track or car mod on one side?): " + string.Join(", ", Tables));
            }
            if (Settings.Count > 0)
            {
                lines.Add("Mod settings differ (match the host's): " + string.Join("; ", Settings));
            }
            return string.Join("\n", lines);
        }
    }

    public static class ModCheck
    {
        public static ModCheckResult Compare(IEnumerable<ModInfo> host, IEnumerable<ModInfo> guest,
            IReadOnlyDictionary<string, string> hostTables, IReadOnlyDictionary<string, string> guestTables,
            IReadOnlyDictionary<string, string> hostSettings = null, IReadOnlyDictionary<string, string> guestSettings = null)
        {
            var result = new ModCheckResult();
            var h = ById(host);
            var g = ById(guest);
            foreach (var m in h.Values.Concat(g.Values).Where(m => m.Compatibility == ModCompatibility.Incompatible))
            {
                var where = h.ContainsKey(m.Id) && g.ContainsKey(m.Id) ? "both" : h.ContainsKey(m.Id) ? "host" : "you";
                var entry = $"{m.Id} ({where})";
                if (!result.Incompatible.Contains(entry))
                {
                    result.Incompatible.Add(entry);
                }
            }
            foreach (var id in h.Keys.Union(g.Keys).OrderBy(i => i, StringComparer.Ordinal))
            {
                h.TryGetValue(id, out var hm);
                g.TryGetValue(id, out var gm);
                if (Kind(hm, gm) != ModCompatibility.Everyone)
                {
                    continue;
                }
                if (gm == null)
                {
                    result.Missing.Add(hm.ToString());
                }
                else if (hm == null)
                {
                    result.Extra.Add(gm.ToString());
                }
                else if (hm.Build == ModFingerprint.Unreadable || gm.Build == ModFingerprint.Unreadable
                    || string.IsNullOrEmpty(hm.Build) != string.IsNullOrEmpty(gm.Build))
                {
                    bool hostMissing = hm.Build == ModFingerprint.Unreadable || string.IsNullOrEmpty(hm.Build);
                    bool guestMissing = gm.Build == ModFingerprint.Unreadable || string.IsNullOrEmpty(gm.Build);
                    var side = hostMissing ? (guestMissing ? "both players" : "the host") : "you";
                    result.WrongVersion.Add($"{id}: {side} could not verify the mod files. Check the log and restart.");
                }
                else if (!Accepts(hm, gm) || !Accepts(gm, hm))
                {
                    result.WrongVersion.Add($"{id}: you have {gm.Version}, the host has {hm.Version}");
                }
                else if (VersionCompare(hm.Version, gm.Version) == 0 && !string.IsNullOrEmpty(hm.Build) && !string.IsNullOrEmpty(gm.Build) && hm.Build != gm.Build)
                {
                    result.WrongVersion.Add($"{id}: {gm.Version} on both, but not the same build (install the host's copy of it)");
                }
            }
            foreach (var name in (hostTables ?? Empty).Keys.Union((guestTables ?? Empty).Keys).OrderBy(n => n, StringComparer.Ordinal))
            {
                string a = null, b = null;
                hostTables?.TryGetValue(name, out a);
                guestTables?.TryGetValue(name, out b);
                if (a != b)
                {
                    result.Tables.Add(name);
                }
            }
            foreach (var key in (hostSettings ?? Empty).Keys.Union((guestSettings ?? Empty).Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                string a = null, b = null;
                hostSettings?.TryGetValue(key, out a);
                guestSettings?.TryGetValue(key, out b);
                if (a != b)
                {
                    result.Settings.Add($"{key}: you have {Show(b)}, the host has {Show(a)}");
                }
            }
            return result;
        }

        private static string Show(string value) =>
            value == null ? "none" : value.Length <= 60 ? $"\"{value}\"" : $"\"{value.Substring(0, 57)}...\"";

        private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

        private static Dictionary<string, ModInfo> ById(IEnumerable<ModInfo> mods)
        {
            var d = new Dictionary<string, ModInfo>(StringComparer.Ordinal);
            foreach (var m in mods ?? Enumerable.Empty<ModInfo>())
            {
                d[m.Id] = m;
            }
            return d;
        }

        /// <summary>
        /// The rule for a mod present on either side: the stricter declaration wins, so a
        /// guest cannot opt out of a mod the host's copy says everyone needs.
        /// </summary>
        private static ModCompatibility Kind(ModInfo host, ModInfo guest)
        {
            var kinds = new[] { host, guest }.Where(m => m != null).Select(m => m.Compatibility).ToList();
            if (kinds.Contains(ModCompatibility.Incompatible))
            {
                return ModCompatibility.Incompatible;
            }
            if (kinds.Contains(ModCompatibility.Everyone) || kinds.Contains(ModCompatibility.Unknown))
            {
                return ModCompatibility.Everyone;
            }
            // HostOnly or ClientOnly on every side that has it: no requirement on the other.
            return kinds[0];
        }

        /// <summary>Whether <paramref name="self"/> accepts running with <paramref name="other"/>'s version.</summary>
        private static bool Accepts(ModInfo self, ModInfo other)
        {
            if (string.IsNullOrEmpty(self.MinPeerVersion) || self.Compatibility == ModCompatibility.Unknown)
            {
                return VersionCompare(self.Version, other.Version) == 0;
            }
            return VersionCompare(other.Version, self.MinPeerVersion) >= 0;
        }

        /// <summary>Compares dotted versions numerically part by part ("1.10" > "1.9"); other text compares ordinally.</summary>
        public static int VersionCompare(string a, string b)
        {
            var pa = (a ?? "").Split('.');
            var pb = (b ?? "").Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                string x = i < pa.Length ? pa[i] : "0";
                string y = i < pb.Length ? pb[i] : "0";
                int c = int.TryParse(x, out var nx) && int.TryParse(y, out var ny) ? nx.CompareTo(ny) : string.CompareOrdinal(x, y);
                if (c != 0)
                {
                    return Math.Sign(c);
                }
            }
            return 0;
        }
    }
}
