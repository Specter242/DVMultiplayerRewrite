using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public sealed class SharedSetting
    {
        /// <summary>A hash of the settings without what stays each player's own (key bindings).</summary>
        public string Digest;

        /// <summary>The settings (Unity Mod Manager's Settings.xml form).</summary>
        public string Xml;

        /// <summary>Whether the game reads them from the mod's settings object (loaded live), not only its file.</summary>
        public bool Live;
    }

    public sealed class ModSettingsMessage
    {
        public const int MaxModId = 128, MaxXml = 60000, MaxDigest = 64;

        public string ModId;
        public string Xml;
        public bool Live;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ModSettings);
            w.String(ModId);
            w.Bool(Live);
            w.String(Xml);
        }

        public static ModSettingsMessage Read(NetReader r)
        {
            var m = new ModSettingsMessage { ModId = r.String(), Live = r.Bool(), Xml = r.String() };
            if (string.IsNullOrEmpty(m.ModId) || m.ModId.Length > MaxModId || m.Xml == null || m.Xml.Length > MaxXml)
            {
                throw new MalformedMessageException("mod settings without a mod or too long");
            }
            return m;
        }

        /// <summary>
        /// The host's settings to send a guest: each mod both share whose digest differs, in the
        /// host's order. Mods either game keeps personal are in neither list.
        /// </summary>
        public static List<ModSettingsMessage> Differing(IReadOnlyDictionary<string, SharedSetting> host, IReadOnlyDictionary<string, string> guestDigests)
        {
            var result = new List<ModSettingsMessage>();
            if (host == null || guestDigests == null)
            {
                return result;
            }
            foreach (var kv in host)
            {
                if (kv.Value?.Xml == null || kv.Value.Xml.Length > MaxXml || kv.Key.Length > MaxModId)
                {
                    continue;
                }
                if (guestDigests.TryGetValue(kv.Key, out var theirs) && theirs != kv.Value.Digest)
                {
                    result.Add(new ModSettingsMessage { ModId = kv.Key, Xml = kv.Value.Xml, Live = kv.Value.Live });
                }
            }
            return result;
        }
    }
}
