using System;
using System.Text;

namespace DvMp.Core.Session
{
    /// <summary>Optional radio labels. Player numbers remain the authoritative identity.</summary>
    public static class CallSigns
    {
        private const string Key = "DvMp.callsign.v1";
        private const int Width = 10;

        private static bool Valid(string name)
        {
            if (name == null || name.Length > Width) return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9') continue;
                if (c != '-' || i == 0 || i == name.Length - 1 || name[i - 1] == '-') return false;
            }
            return true;
        }

        public static bool Set(LocalReplica local, string name)
        {
            if (!Valid(name)) return false;
            local.SendModToServer(Key, Encoding.ASCII.GetBytes(name));
            return true;
        }

        public static string Read(LocalReplica local, byte player)
        {
            if (player >= HostSession.MaxPlayers || !local.Mods.TryGetWorld(Key, out var data) ||
                data.Length != Width * HostSession.MaxPlayers) return "";
            int start = player * Width;
            int length = 0;
            while (length < Width && data[start + length] != 0) length++;
            string name = Encoding.ASCII.GetString(data, start, length);
            return Valid(name) ? name : "";
        }

        internal static void Listen(LocalReplica local, Action<string> notice)
        {
            local.ModClient.Register(Key, (sender, data) =>
            {
                if (sender != HostSession.HostId || data.Length != 1) return;
                notice(data[0] == 1 ? "Call sign already in use." : "Wait a second between call sign changes.");
            });
        }

        internal static void Install(HostSession host)
        {
            var signs = new string[HostSession.MaxPlayers];
            var next = new double[signs.Length];
            var warned = new double[signs.Length];
            void Publish()
            {
                var state = new byte[Width * signs.Length];
                for (int i = 0; i < signs.Length; i++)
                    if (signs[i] != null) Encoding.ASCII.GetBytes(signs[i], 0, signs[i].Length, state, i * Width);
                host.SetWorldModState(Key, state);
            }
            host.ModServer.Register(Key, (sender, data) =>
            {
                if (!host.Players.ContainsKey(sender) || data.Length > Width) return;
                string name = Encoding.ASCII.GetString(data);
                if (!Valid(name)) return;
                if (host.HostTime < next[sender])
                {
                    if (host.HostTime >= warned[sender])
                    {
                        warned[sender] = next[sender];
                        host.SendModToPlayer(sender, Key, new byte[] { 2 });
                    }
                    return;
                }
                next[sender] = host.HostTime + 1;
                name = name.Length == 0 ? null : name.ToUpperInvariant();
                if (signs[sender] == name) return;
                if (name != null && Array.IndexOf(signs, name) >= 0)
                {
                    host.SendModToPlayer(sender, Key, new byte[] { 1 });
                    return;
                }
                signs[sender] = name;
                Publish();
            });
            host.PlayerLeaving += player =>
            {
                next[player.Id] = warned[player.Id] = 0;
                if (signs[player.Id] == null) return;
                signs[player.Id] = null;
                Publish();
            };
        }
    }
}
