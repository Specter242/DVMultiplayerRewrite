using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace DvMp.Core.Session
{
    /// <summary>Host-local rules, read once before the session accepts requests.</summary>
    public sealed class HostPolicy
    {
        public int Capacity { get; private set; } = HostSession.MaxPlayers;
        public bool AdvertiseOnSteam { get; private set; } = true;
        internal const string PresenceKey = "DvMp.steam.presence.v1";

        // The join baseline must explicitly permit publishing another player's Steam ID.
        public static bool GuestMayAdvertise(LocalReplica local) =>
            local.JoinComplete && local.Mods.TryGetWorld(PresenceKey, out var value) &&
            value.Length == 1 && value[0] == 1;

        public int SteamReconnectSeconds { get; private set; }
        public bool RequireTimeVote { get; private set; }
        public bool ReadyEngineerHandover { get; private set; }
        public bool GuestSpawn { get; private set; } = true;
        public bool GuestDelete { get; private set; } = true;
        public int RadioSpendLimit { get; private set; } = int.MaxValue;
        private readonly HashSet<string> accounts = new HashSet<string>(StringComparer.Ordinal);
        public bool SteamOnly => accounts.Count != 0;
        internal bool Admits(string proven) => !SteamOnly || accounts.Contains(proven);

        internal string Denial(RequestKind kind)
        {
            if (!GuestSpawn && (kind == RequestKind.SpawnCar || kind == RequestKind.SummonCrewVehicle))
                return "the host disabled guest vehicle spawning and summoning";
            if (!GuestDelete && kind == RequestKind.DeleteCar)
                return "the host disabled guest vehicle deletion";
            return null;
        }

        public bool AllowsRadioPrice(byte requester, double price) =>
            price >= 0 && !double.IsInfinity(price) && (requester == HostSession.HostId || price <= RadioSpendLimit);

        public static HostPolicy Load(string path)
        {
            try { return Parse(File.ReadAllLines(path)); }
            catch (FileNotFoundException) { return new HostPolicy(); }
        }

        public static HostPolicy Parse(IEnumerable<string> lines)
        {
            var policy = new HostPolicy();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int number = 0;
            foreach (string raw in lines)
            {
                number++;
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var error = new InvalidDataException($"Invalid or repeated host rule on line {number}.");
                int split = line.IndexOf('=');
                if (split <= 0) throw error;
                string key = line.Substring(0, split).Trim();
                string value = line.Substring(split + 1).Trim();
                if (!seen.Add(key)) throw error;
                switch (key.ToLowerInvariant())
                {
                    case "capacity":
                        if (!int.TryParse(value, out int count) || count < 1 || count > HostSession.MaxPlayers) throw error;
                        policy.Capacity = count;
                        break;
                    case "readyengineerhandover":
                        if (!bool.TryParse(value, out bool engineer)) throw error;
                        policy.ReadyEngineerHandover = engineer;
                        break;
                    case "advertiseonsteam":
                        if (!bool.TryParse(value, out bool advertise)) throw error;
                        policy.AdvertiseOnSteam = advertise;
                        break;
                    case "steamreconnectseconds":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds > 600) throw error;
                        policy.SteamReconnectSeconds = seconds;
                        break;
                    case "requiretimevote":
                        if (!bool.TryParse(value, out bool vote)) throw error;
                        policy.RequireTimeVote = vote;
                        break;
                    case "guestspawn":
                        if (!bool.TryParse(value, out bool spawn)) throw error;
                        policy.GuestSpawn = spawn;
                        break;
                    case "guestdelete":
                        if (!bool.TryParse(value, out bool delete)) throw error;
                        policy.GuestDelete = delete;
                        break;
                    case "radiospendlimit":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int limit)) throw error;
                        policy.RadioSpendLimit = limit;
                        break;
                    case "steamguests":
                        foreach (string entry in value.Split(','))
                        {
                            string id = entry.Trim();
                            if (id.Length != 17 || !ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _)) throw error;
                            policy.accounts.Add(id);
                        }
                        break;
                    default: throw error;
                }
            }
            return policy;
        }
    }
}
