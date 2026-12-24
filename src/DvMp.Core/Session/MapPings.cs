using System;
using DvMp.Core.Geometry;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>A snapshot of the sender's location. No history is sent to new arrivals.</summary>
    public static class MapPings
    {
        internal const string Key = "DvMp.ping.v1";
        private const int RelaySize = 1 + 3 * sizeof(float) + sizeof(double);
        public const double Lifetime = 30;

        public static void Send(LocalReplica local) => local.SendModToServer(Key, Array.Empty<byte>());

        public static void Install(HostSession host)
        {
            var next = new double[HostSession.MaxPlayers];
            var warnAt = new double[next.Length];
            host.PlayerLeaving += player => next[player.Id] = warnAt[player.Id] = 0;
            host.ModServer.Register(Key, (sender, data) =>
            {
                // Clients cannot supply another player or a destination in a ping.
                if (data.Length != 0 || !host.Players.TryGetValue(sender, out var player)) return;
                bool cooling = host.HostTime < next[sender];
                if (cooling || player.LastState == null || host.HostTime - player.LastPoseAt >= 3 ||
                    !player.Position.HasValue || !Finite(player.Position.Value) ||
                    (player.LastState.Car != 0 && !host.IsNetworked(player.LastState.Car)))
                {
                    if (host.HostTime >= warnAt[sender])
                    {
                        warnAt[sender] = host.HostTime + 1;
                        host.SendModToPlayer(sender, Key, new[] { (byte)(cooling ? 1 : 2) });
                    }
                    return;
                }
                // The raw pose is car-local for riders. Position is always absolute.
                var position = player.Position.Value;
                next[sender] = host.HostTime + 3;
                var w = new NetWriter(RelaySize);
                w.Byte(sender);
                position.Write(w);
                w.Double(host.HostTime + Lifetime);
                host.SendModToAll(Key, w.ToArray());
            });
        }

        public static void Listen(LocalReplica local, Action<byte, Vec3, double> receive, Action<string> refused = null)
        {
            local.ModClient.Register(Key, (source, data) =>
            {
                if (source != HostSession.HostId) return;
                if (data.Length == 1 && (data[0] == 1 || data[0] == 2))
                {
                    refused?.Invoke(data[0] == 1 ? "Wait three seconds between map marks." : "Location unavailable. Try again in a moment.");
                    return;
                }
                if (data.Length != RelaySize) return;
                var r = new NetReader(data);
                byte sender = r.Byte();
                var position = Vec3.Read(r);
                double deadline = r.Double();
                if (sender < HostSession.MaxPlayers && Finite(position) &&
                    deadline > local.HostTime && deadline <= local.HostTime + Lifetime + 1)
                    receive(sender, position, deadline);
            });
        }

        private static bool Finite(Vec3 point) => Finite(point.X) && Finite(point.Y) && Finite(point.Z);
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
