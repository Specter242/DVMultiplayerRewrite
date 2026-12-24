using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Steamworks;

namespace DvMp.Menu
{
    /// <summary>
    /// A game in the Multiplayer list: a Steam friend's (hosting, or a guest in someone's game)
    /// or one this player joined before.
    /// </summary>
    internal sealed class HostEntry
    {
        public string Name;

        /// <summary>What <see cref="Endpoint.Parse"/> takes: a host's Steam ID or an address.</summary>
        public string Address;

        public string Detail;

        public bool Friend;

        public DateTime? LastJoined;
    }

    /// <summary>
    /// Steam rich presence (friends only see it): a host and its guests name the host's Steam ID,
    /// so friends find the game in their Multiplayer list, and Steam's own "Join Game" starts the
    /// game with <c>+dvmp_connect ID</c> (or, when it is running, raises a join request).
    /// </summary>
    internal static class SteamPresence
    {
        public const string ConnectArg = "+dvmp_connect";

        private const string HostKey = "dvmp_host";

        public static void Hosting(ulong ownId, int players) => Set(ownId, players);

        public static void Joined(ulong hostId) => Set(hostId, 0);

        private static void Set(ulong hostId, int players)
        {
            if (!SteamTransport.Available)
            {
                return;
            }
            try
            {
                string id = hostId.ToString(CultureInfo.InvariantCulture);
                SteamFriends.SetRichPresence(HostKey, id);
                SteamFriends.SetRichPresence("connect", ConnectArg + " " + id);
                SteamFriends.SetRichPresence("status", players > 0 ? $"Hosting multiplayer ({players} players)" : "In a multiplayer game");
                SteamFriends.SetRichPresence("steam_player_group", id);
                if (players > 0)
                {
                    SteamFriends.SetRichPresence("steam_player_group_size", players.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"Steam presence not set: {e.Message}");
            }
        }

        public static void Clear()
        {
            if (!SteamTransport.Available)
            {
                return;
            }
            try
            {
                SteamFriends.ClearRichPresence();
            }
            catch (Exception e)
            {
                Main.Log.Warn($"Steam presence not cleared: {e.Message}");
            }
        }

        /// <summary>Friends in a multiplayer game now: hosts first, then guests (who name their host).</summary>
        public static List<HostEntry> FriendsPlaying()
        {
            var found = new List<HostEntry>();
            if (!SteamTransport.Available)
            {
                return found;
            }
            try
            {
                foreach (var f in SteamFriends.GetFriends())
                {
                    if (!f.IsPlayingThisGame || !ulong.TryParse(f.GetRichPresence(HostKey), NumberStyles.None, CultureInfo.InvariantCulture, out var host))
                    {
                        continue;
                    }
                    bool hosting = host == f.Id.Value;
                    string size = f.GetRichPresence("steam_player_group_size");
                    found.Add(new HostEntry
                    {
                        Name = hosting ? f.Name : $"{new Friend(host).Name} (with {f.Name})",
                        Address = host.ToString(CultureInfo.InvariantCulture),
                        Detail = hosting
                            ? $"{f.Name} is hosting{(string.IsNullOrEmpty(size) ? "" : $", {size} players")}."
                            : $"{f.Name} is playing in {new Friend(host).Name}'s game.",
                        Friend = true,
                    });
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"Steam friends not listed: {e.Message}");
            }
            // One row per game: a friend hosting wins over friends who are its guests.
            return found.GroupBy(e => e.Address).Select(g => g.OrderBy(e => e.Name.Contains("(with ") ? 1 : 0).First())
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>The host's Steam ID in a connect string, or null.</summary>
        public static ulong? ParseConnect(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int i = Array.IndexOf(parts, ConnectArg);
            return i >= 0 && i + 1 < parts.Length && ulong.TryParse(parts[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (ulong?)null;
        }

        /// <summary>A join Steam started the game with (a friend's "Join Game" while it was closed).</summary>
        public static ulong? FromCommandLine() => ParseConnect(string.Join(" ", Environment.GetCommandLineArgs()));

        private static bool listening;

        /// <summary>"Join Game" on a friend while the game runs: Steam raises it here.</summary>
        public static void Listen(Action<ulong, string> requested)
        {
            if (listening || !SteamTransport.Available)
            {
                return;
            }
            listening = true;
            SteamFriends.OnGameRichPresenceJoinRequested += (friend, connect) =>
            {
                var host = ParseConnect(connect);
                Main.Log.Info($"Steam join request from {friend.Name}: {connect}");
                if (host.HasValue)
                {
                    requested(host.Value, host.Value == friend.Id.Value ? friend.Name : new Friend(host.Value).Name);
                }
            };
        }
    }

    /// <summary>Games this player joined, newest first (RecentHosts.txt in the mod's folder).</summary>
    internal static class RecentHosts
    {
        private const int Max = 8;

        private static string FilePath => System.IO.Path.Combine(Main.Mod.Path, "RecentHosts.txt");

        public static List<HostEntry> Load()
        {
            var list = new List<HostEntry>();
            try
            {
                if (!System.IO.File.Exists(FilePath))
                {
                    return list;
                }
                foreach (var line in System.IO.File.ReadAllLines(FilePath))
                {
                    var f = line.Split('\t');
                    if (f.Length < 3 || Endpoint.Parse(f[0]) == null)
                    {
                        continue;
                    }
                    long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix);
                    var when = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
                    list.Add(new HostEntry
                    {
                        Address = f[0],
                        Name = f[1],
                        LastJoined = when,
                        Detail = $"Joined {when:d MMM, HH:mm}.",
                    });
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"recent hosts not read: {e.Message}");
            }
            return list;
        }

        public static void Add(string address, string name)
        {
            try
            {
                var list = Load().Where(e => e.Address != address).ToList();
                var lines = new List<string> { $"{address}\t{Clean(name)}\t{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}" };
                lines.AddRange(list.Take(Max - 1).Select(e =>
                    $"{e.Address}\t{Clean(e.Name)}\t{new DateTimeOffset(e.LastJoined ?? DateTime.Now).ToUnixTimeSeconds()}"));
                System.IO.File.WriteAllLines(FilePath, lines);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"recent host not kept: {e.Message}");
            }
        }

        private static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }
}
