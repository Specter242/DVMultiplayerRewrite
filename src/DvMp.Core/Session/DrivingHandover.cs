using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>Voluntary, cab-local transfers of an existing driving claim.</summary>
    public sealed class DrivingHandover
    {
        public const string Key = "DvMp.driver.v1";
        private const string PolicyKey = "DvMp.driver.ready.v1";
        private bool publishedRule;
        private const byte Nobody = 255;
        private readonly HostSession host;
        private readonly Seat[] seats = new Seat[HostSession.MaxPlayers];
        private readonly double[] next = new double[HostSession.MaxPlayers];
        private uint sequence;
        private double publishAt;
        private bool dirty;

        private struct Seat
        {
            public uint Car, Epoch, Token;
            public byte Requester;
            public double Expires;
            public bool Accepted;
        }

        internal DrivingHandover(HostSession host)
        {
            this.host = host;
            host.ModServer.Register(Key, Receive);
            host.Authority.Handover = SelectDriver;
            host.PlayerLeaving += p =>
            {
                next[p.Id] = 0;
                for (int i = 0; i < seats.Length; i++)
                    if (i == p.Id || (seats[i].Token != 0 && seats[i].Requester == p.Id))
                        Clear(i);
            };
        }

        private void Clear(int i)
        {
            if (seats[i].Car != 0) dirty = true;
            seats[i] = default;
        }

        private bool Aboard(byte id, uint car) => host.Players.TryGetValue(id, out var p) &&
            p.LastState?.Car == car && host.HostTime - p.LastPoseAt < 3;

        private bool Driver(byte id, uint car, uint epoch) =>
            host.Authority.Claims.TryGetValue(id, out var claim) && claim.car == car &&
            host.Authority.TryGet(car, out var owner) && !owner.Pending && owner.Owner == id &&
            owner.Epoch == epoch && Aboard(id, car);

        private bool Eligible(byte id, uint car) => Aboard(id, car) &&
            (!host.Authority.Claims.TryGetValue(id, out var claim) || claim.car == car) &&
            !host.Authority.Lacks(id, car) &&
            (!host.Policy.ReadyEngineerHandover || host.ReadyEngineer(id, car));

        public static bool NeedsEngineer(LocalReplica local, uint car)
        {
            if (local == null || !local.Mods.TryGetWorld(PolicyKey, out var rule) || rule.Length != 1 || rule[0] != 1)
                return false;
            var crew = Crew.Read(local, local.PlayerId);
            return crew.role != CrewRole.Engineer || !crew.ready || car == 0 || Crew.Assignment(local, local.PlayerId) != car;
        }

        internal void Tick()
        {
            if (publishedRule != host.Policy.ReadyEngineerHandover)
            {
                publishedRule = host.Policy.ReadyEngineerHandover;
                host.SetWorldModState(PolicyKey, new[] { (byte)(publishedRule ? 1 : 0) });
            }
            for (byte id = 0; id < seats.Length; id++)
            {
                ref var seat = ref seats[id];
                // An acceptance skipped by this ownership pass must never fire later.
                if (seat.Car != 0 && (seat.Accepted || !Driver(id, seat.Car, seat.Epoch) ||
                    (seat.Token != 0 && (host.HostTime >= seat.Expires || !Eligible(seat.Requester, seat.Car)))))
                    Clear(id);
            }
            for (byte id = 0; id < seats.Length; id++)
            {
                if (!host.Authority.Claims.TryGetValue(id, out var claim)) continue;
                uint car = claim.car;
                if (seats[id].Car == 0 && host.Authority.TryGet(car, out var owner) && Driver(id, car, owner.Epoch) &&
                    (host.HasDrivingControls == null || host.HasDrivingControls(car)))
                {
                    seats[id] = new Seat { Car = car, Epoch = owner.Epoch };
                    dirty = true;
                }
            }
            if (!dirty || host.HostTime < publishAt) return;
            publishAt = host.HostTime + 0.1;
            dirty = false;
            var writer = new NetWriter();
            for (byte id = 0; id < seats.Length; id++)
            {
                var seat = seats[id];
                if (seat.Car == 0) continue;
                writer.UInt(seat.Car);
                writer.Byte(id);
                writer.Byte(seat.Token == 0 ? Nobody : seat.Requester);
                writer.UInt(seat.Token);
            }
            host.SetWorldModState(Key, writer.ToArray());
        }

        private void Receive(byte sender, byte[] data)
        {
            if (data.Length != 10 || !host.Players.ContainsKey(sender)) return;
            var reader = new NetReader(data);
            byte action = reader.Byte();
            uint car = reader.UInt(), token = reader.UInt();
            if (car == 0 || !host.Authority.TryGet(car, out var owner)) return;
            byte driver = owner.Owner;
            if (reader.Byte() != driver || driver >= seats.Length) return;
            ref var seat = ref seats[driver];
            if (seat.Car != car || !Driver(driver, car, seat.Epoch)) return;
            if (action == 0)
            {
                if (token != 0 || sender == driver || seat.Token != 0 || host.HostTime < next[sender] ||
                    !Eligible(sender, car)) return;
                next[sender] = host.HostTime + 3;
                seat.Requester = sender;
                seat.Expires = host.HostTime + 30;
                if (++sequence == 0) sequence++;
                seat.Token = sequence;
                dirty = true;
                return;
            }
            if (sender != driver || token == 0 || token != seat.Token || action > 2) return;
            if (action == 1) seat.Accepted = true;
            else Clear(driver);
        }

        private byte? SelectDriver(byte driver, uint car, List<uint> cluster)
        {
            var seat = seats[driver];
            if (seat.Car != car || seat.Token == 0) return null;
            byte requester = seat.Requester;
            if (!host.Authority.Can(requester, cluster) || !Driver(driver, car, seat.Epoch) ||
                !Eligible(requester, car) || host.HostTime >= seat.Expires)
            {
                Clear(driver);
                return null;
            }
            if (!seat.Accepted) return null;
            Clear(driver);
            Sync(driver, car, false);
            Sync(requester, car, true);
            return requester;
        }

        private void Sync(byte player, uint car, bool driving)
        {
            var writer = new NetWriter();
            writer.UInt(car);
            writer.Bool(driving);
            host.SendModToPlayer(player, Key, writer.ToArray());
        }

        internal static void Listen(LocalReplica local)
        {
            local.ModClient.Register(Key, (source, data) =>
            {
                if (source != HostSession.HostId || data.Length != 5 || data[4] > 1) return;
                var r = new NetReader(data);
                local.Controls.Handover(r.UInt(), r.Bool());
            });
        }

        public static (byte? driver, byte? requester, uint token) Read(LocalReplica local, uint car)
        {
            if (local == null || car == 0 || !local.Mods.TryGetWorld(Key, out var data) || data.Length % 10 != 0)
                return default;
            var reader = new NetReader(data);
            while (reader.Remaining > 0)
            {
                uint id = reader.UInt();
                byte driver = reader.Byte(), requester = reader.Byte();
                uint token = reader.UInt();
                if (id == car) return (driver, requester == Nobody ? (byte?)null : requester, token);
            }
            return default;
        }

        public static void Request(LocalReplica local, uint car) => Send(local, 0, car, 0);
        public static void Respond(LocalReplica local, uint car, uint token, bool accept) =>
            Send(local, (byte)(accept ? 1 : 2), car, token);

        private static void Send(LocalReplica local, byte action, uint car, uint token)
        {
            var writer = new NetWriter();
            writer.Byte(action);
            writer.UInt(car);
            writer.UInt(token);
            writer.Byte(Read(local, car).driver ?? Nobody);
            local.SendModToServer(Key, writer.ToArray());
        }
    }
}
