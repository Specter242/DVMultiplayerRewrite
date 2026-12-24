using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public enum CrewRole : byte
    {
        Unassigned, Engineer, Fireman, Conductor, Brakeman, Dispatcher, Trainee
    }

    /// <summary>Roles never grant control. A host may require a ready engineer for voluntary handovers.</summary>
    public static class Crew
    {
        internal const string Key = "DvMp.crew.v1";
        private const byte Cycle = 1, Ready = 2, Waiting = 3, ReadyBit = 128;

        // Commands have no target. Only the authenticated connection's own slot can change.
        // Cycle on the host so successive role presses compose even before a round trip.
        // Readiness uses an explicit value so repeating the same press is harmless.
        internal static void Install(HostSession host)
        {
            var slots = new byte[HostSession.MaxPlayers];
            var assigned = new uint[slots.Length];
            // Read the current host slots even when a local replica is still processing messages.
            host.ReadyEngineer = (id, car) => car != 0 && slots[id] == (ReadyBit | (byte)CrewRole.Engineer) && assigned[id] == car;
            // Keep the v1 role bytes first so older clients can still read them.
            void Publish()
            {
                var state = new NetWriter(5 * slots.Length);
                foreach (var slot in slots) state.Byte(slot);
                foreach (var car in assigned) state.UInt(car);
                host.SetWorldModState(Key, state.ToArray());
            }
            host.CrewCarRemoved += car =>
            {
                bool changed = false;
                for (int i = 0; i < assigned.Length; i++)
                {
                    if (assigned[i] != car) continue;
                    assigned[i] = 0;
                    slots[i] &= 0x7f;
                    changed = true;
                }
                if (changed) Publish();
            };
            var counts = new int[slots.Length];
            var resetAt = new double[slots.Length];
            host.ModServer.Register(Key, (id, data) =>
            {
                if (data.Length != 1 || !host.Players.ContainsKey(id))
                    return;
                // Bound reliable fan-out from the independent mod-message channel.
                if (host.HostTime >= resetAt[id])
                {
                    counts[id] = 0;
                    resetAt[id] = host.HostTime + 1;
                }
                if (++counts[id] > 12)
                    return;
                switch (data[0])
                {
                    case Cycle:
                        // A new assignment requires a fresh ready check.
                        slots[id] = (byte)(((slots[id] & ~ReadyBit) + 1) % ((int)CrewRole.Trainee + 1));
                        break;
                    case Ready:
                    case Waiting:
                        if ((data[0] == Ready) == ((slots[id] & ReadyBit) != 0))
                            return;
                        slots[id] ^= ReadyBit;
                        break;
                    default:
                        return;
                }
                assigned[id] = 0;
                if (data[0] == Ready && (slots[id] & ~ReadyBit) != 0)
                {
                    var player = host.Players[id];
                    uint car = player.LastState?.Car ?? 0;
                    if (car != 0 && host.HostTime - player.LastPoseAt < 3 && host.IsNetworked(car) &&
                        (host.HasDrivingControls == null || host.HasDrivingControls(car)))
                        assigned[id] = car;
                }
                Publish();
            });
            host.PlayerLeaving += player =>
            {
                counts[player.Id] = 0;
                if (slots[player.Id] == 0)
                    return;
                slots[player.Id] = 0;
                assigned[player.Id] = 0;
                Publish();
            };
        }

        public static void NextRole(LocalReplica local) => local.SendModToServer(Key, new[] { Cycle });
        public static void SetReady(LocalReplica local, bool ready) => local.SendModToServer(Key, new[] { ready ? Ready : Waiting });

        public static uint Assignment(LocalReplica local, byte id)
        {
            const int count = HostSession.MaxPlayers;
            if (local == null || id >= count || !local.Mods.TryGetWorld(Key, out var data) || data.Length != count * 5)
                return 0;
            return new NetReader(data, count + id * 4, 4).UInt();
        }

        public static (CrewRole role, bool ready) Read(LocalReplica local, byte id)
        {
            if (local == null || !local.Mods.TryGetWorld(Key, out var slots) || id >= HostSession.MaxPlayers || id >= slots.Length)
                return default;
            int role = slots[id] & ~ReadyBit;
            return role <= (int)CrewRole.Trainee ? ((CrewRole)role, (slots[id] & ReadyBit) != 0) : default;
        }
    }
}
