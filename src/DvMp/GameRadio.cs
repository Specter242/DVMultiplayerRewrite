using System;
using System.Collections.Generic;
using System.Linq;
using DV;
using DV.InventorySystem;
using DV.Simulation.Controllers;
using DV.ThingTypes;
using DV.Utils;
using DvMp.Core.Geometry;
using DvMp.Core.Net;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    public static class GameRadio
    {
        public static void Register(HostSession host, GameWorld world)
        {
            host.RegisterRequest(RequestKind.SpawnCar, (player, r) => Spawn(r));
            host.RegisterRequest(RequestKind.DeleteCar, (player, r) => Delete(world, host, r, player.Id));
            host.RegisterRequest(RequestKind.RerailCar, (player, r) => Rerail(world, host, r, player.Id));
            host.RegisterRequest(RequestKind.SummonCrewVehicle, (player, r) => Summon(world, host, r, player.Id));
            host.RegisterRequest(RequestKind.LoadCargo, (player, r) => LoadCargo(world, r));
            paidRerails.Clear();
            placements.Clear();
            host.ModServer.Register(OwnerChannel, (player, payload) => OnRerailBack(world, player, payload));
        }


        /// <summary>DvMp's own channel for radio actions on a car's owner.</summary>
        public const string OwnerChannel = "DvMp.radio";

        private enum OwnerAction : byte
        {
            Startup = 1,
            Damage = 2,
            Derail = 3,

            /// <summary>A pit stop's refill or repair (resource type, amount).</summary>
            PitStop = 4,

            /// <summary>A rerail the host has paid for (the place follows the common fields).</summary>
            Rerail = 5,
        }

        /// <summary>Where a paid rerail puts the car.</summary>
        private sealed class PaidRerail
        {
            public RailTrack Track;
            public Vector3 Absolute, Forward;
            public CarFootprint Destination;
        }

        /// <summary>
        /// The host's paid rerails on their way to a car's owner. Only the host orders a rerail: a
        /// guest's would skip the host's check and price. One that finds the car changed hands
        /// comes back to the host, which sends this order (its own place, not the message's) to
        /// whoever has the car now. Each ends once (<see cref="PaidOrders{T}"/>): the owner's
        /// snapshots show the car rerailed; the host rerails it itself if the car comes to it (its
        /// owner left first); or the price goes back if the car is gone or still derailed after
        /// <see cref="RerailWait"/>. A second rerail of the car is refused meanwhile.
        /// </summary>
        private static readonly PaidOrders<PaidRerail> paidRerails = new PaidOrders<PaidRerail>();

        private static readonly RerailReservations placements = new RerailReservations();

        private const float RerailWait = 15f;

        /// <summary>
        /// The car's owner rerailed it (its snapshot says so): a paid order for it is done, even
        /// if the car derails again before anyone asks (drive-15: the guest's own derail, 3 s on).
        /// </summary>
        internal static void OwnerRerailed(uint id)
        {
            if (paidRerails.End(id, out var o))
            {
                // The owner's snapshot started the host copy's teleport. Keep the same
                // destination reserved even though the payment is now settled.
                placements.Begin(id, o.What.Destination, Time.fixedTime);
                Main.Log.Info($"paid rerail of car {id} done by its owner ({o.Price:0} paid)");
            }
        }

        private static PaidRerail RerailPending(uint id, TrainCar car) =>
            car != null && car.derailed && paidRerails.TryGet(id, out var o) ? o.What : null;

        /// <summary>The host, each frame: paid rerails whose car came here, was deleted, or waited too long.</summary>
        internal static void Tick(GameWorld world)
        {
            if (placements.Any)
                UpdatePlacements(world);
            if (paidRerails.Count == 0)
            {
                return;
            }
            foreach (var (order, outcome) in paidRerails.Tick(Time.realtimeSinceStartup, id => Status(world, id)))
            {
                switch (outcome)
                {
                    case PaidOutcome.CarryOut when world.TryGetCar(order.Car, out var car):
                        var paid = order.What;
                        if (!ValidRerail(paid.Track, paid.Absolute, paid.Forward) ||
                            !ClearForCar(world, car, paid.Absolute, paid.Forward, out var recovered) ||
                            placements.Contains(order.Car) || placements.Conflicts(recovered))
                        {
                            goto case PaidOutcome.Refund;
                        }
                        placements.Begin(order.Car, recovered, Time.fixedTime);
                        car.Rerail(paid.Track, paid.Absolute + WorldMover.currentMove, paid.Forward);
                        Main.Log.Info($"paid rerail of {car.ID}: its owner left it derailed, rerailed here ({order.Price:0} paid)");
                        break;
                    case PaidOutcome.Refund:
                        SingletonBehaviour<Inventory>.Instance.AddMoney(order.Price);
                        Main.Log.Info($"paid rerail of car {order.Car} not carried out: {order.Price:0} refunded");
                        Runner.Instance?.Notify($"A rerail was not carried out: {order.Price:0} refunded");
                        break;
                    case PaidOutcome.Done:
                        placements.Begin(order.Car, order.What.Destination, Time.fixedTime);
                        Main.Log.Info($"paid rerail of car {order.Car} done by its owner ({order.Price:0} paid)");
                        break;
                }
            }
        }

        private static void UpdatePlacements(GameWorld world) =>
            placements.Tick(Time.fixedTime, id => world.TryGetCar(id, out var moving) && moving != null && moving.IsTeleporting);

        private static PaidCar Status(GameWorld world, uint id)
        {
            if (!world.TryGetCar(id, out var car) || car == null)
            {
                return PaidCar.Gone;
            }
            if (!world.IsSimulated(id))
            {
                return car.derailed ? PaidCar.Waiting : PaidCar.Done;
            }
            return car.IsTeleporting ? PaidCar.Busy : car.derailed ? PaidCar.Here : PaidCar.Done;
        }

        private static void SendRerail(uint id, PaidRerail paid) =>
            Runner.Instance?.Local?.SendModToOwner(id, OwnerChannel, OwnerMessage(OwnerAction.Rerail, id, false, 0, 0,
                w => WritePlace(w, paid.Track, paid.Absolute, paid.Forward)));

        /// <summary>
        /// The host: a paid rerail that found the car in other hands (sent back by the game that
        /// had it). Done here if the host simulates the car now, else sent on to its owner.
        /// </summary>
        private static void OnRerailBack(GameWorld world, byte player, byte[] payload)
        {
            var r = new NetReader(payload);
            var action = (OwnerAction)r.Byte();
            uint id = r.UInt();
            if (action != OwnerAction.Rerail || !world.TryGetCar(id, out var car))
            {
                return;
            }
            var paid = RerailPending(id, car);
            if (paid == null)
            {
                Main.Log.Warn($"radio Rerail on {car.ID} sent back by player {player}: no rerail of it is paid for, dropped");
                return;
            }
            if (world.IsSimulated(id))
            {
                // It came here on the way: the host's tick carries the order out.
                return;
            }
            SendRerail(id, paid);
        }

        /// <summary>Handles radio actions sent to this game as a car's owner.</summary>
        public static void Attach(LocalReplica local) =>
            local.ModClient.Register(OwnerChannel, (player, payload) => OnOwnerAction(local, player, payload));

        private static byte[] OwnerMessage(OwnerAction action, uint car, bool resent, float amount, int kind, Action<NetWriter> more = null)
        {
            var w = new NetWriter(16);
            w.Byte((byte)action);
            w.UInt(car);
            w.Bool(resent);
            w.Float(amount);
            w.Int(kind);
            more?.Invoke(w);
            return w.ToArray();
        }

        /// <summary>
        /// Sends <paramref name="action"/> to <paramref name="car"/>'s owner if another game
        /// simulates it; false when this game should apply it itself (no session, or simulated here).
        /// </summary>
        private static bool SentToOwner(OwnerAction action, TrainCar car, float amount = 0, int kind = 0)
        {
            var runner = Runner.Instance;
            var local = runner?.Local;
            if (local == null || car == null || !runner.World.TryGetId(car, out var id) || local.IsSimulatedHere(id))
            {
                return false;
            }
            local.SendModToOwner(id, OwnerChannel, OwnerMessage(action, id, false, amount, kind));
            if (action != OwnerAction.PitStop)
            {
                Main.Log.Info($"radio {action} on {car.ID} sent to its owner");
            }
            return true;
        }

        public static bool DamageOnOwner(TrainCar car, float amount) => SentToOwner(OwnerAction.Damage, car, amount);

        public static bool StartupOnOwner(TrainCar car) => SentToOwner(OwnerAction.Startup, car);

        public static bool DerailOnOwner(TrainCar car) => SentToOwner(OwnerAction.Derail, car);

        public static RequestResult HostRerail(TrainCar car, RailTrack track, Vector3 absolute, Vector3 forward)
        {
            var runner = Runner.Instance;
            if (runner?.Host == null || car == null || !runner.World.TryGetId(car, out var id))
            {
                return RequestResult.Refuse("not hosting, or not a networked car");
            }
            return RerailCar(runner.World, runner.Host, id, track, absolute, forward, HostSession.HostId);
        }

        private static void OnOwnerAction(LocalReplica local, byte player, byte[] payload)
        {
            var r = new NetReader(payload);
            var action = (OwnerAction)r.Byte();
            uint id = r.UInt();
            bool resent = r.Bool();
            float amount = r.Float();
            int kind = r.Int();
            RailTrack track = null;
            Vector3 absolute = default, forward = default;
            if (action == OwnerAction.Rerail && !ReadPlace(r, out track, out absolute, out forward))
            {
                return;
            }
            if (Runner.Instance == null || !Runner.Instance.World.TryGetCar(id, out var car))
            {
                return;
            }
            bool hostHere = local.PlayerId == HostSession.HostId;
            if (action == OwnerAction.Rerail && player != HostSession.HostId)
            {
                // Only the host orders a rerail (it checks and pays).
                Main.Log.Warn($"radio Rerail on {car.ID} from player {player} refused: only the host orders a rerail");
                return;
            }
            if (!local.IsSimulatedHere(id))
            {
                if (action == OwnerAction.Rerail)
                {
                    // It changed hands on the way: back to the host, which sends its order on.
                    if (hostHere)
                    {
                        var paid = RerailPending(id, car);
                        if (paid != null)
                        {
                            SendRerail(id, paid);
                        }
                    }
                    else
                    {
                        local.SendModToServer(OwnerChannel, OwnerMessage(action, id, true, amount, kind, w => WritePlace(w, track, absolute, forward)));
                    }
                    return;
                }
                // It changed hands on the way: once more, to whoever has it now.
                if (!resent)
                {
                    local.SendModToOwner(id, OwnerChannel, OwnerMessage(action, id, true, amount, kind));
                }
                return;
            }
            try
            {
                switch (action)
                {
                    case OwnerAction.Startup:
                        StartupHelper.Startup(car);
                        break;
                    case OwnerAction.Damage:
                        if (float.IsNaN(amount) || car.CarDamage == null || Math.Abs(amount) > car.CarDamage.maxHealth)
                        {
                            return;
                        }
                        car.GetComponent<TrainCarCollisions>()?.CarDamaged?.Invoke(amount, Vector3.zero);
                        break;
                    case OwnerAction.Derail:
                        if (!car.derailed)
                        {
                            car.Derail();
                        }
                        break;
                    case OwnerAction.PitStop:
                        var pit = car.GetComponent<DV.PitStops.SimulatedCarPitStopParameters>();
                        if (pit == null || float.IsNaN(amount) || float.IsInfinity(amount) || !Enum.IsDefined(typeof(ResourceType), kind))
                        {
                            return;
                        }
                        pit.UpdateCarPitStopParameter((ResourceType)kind, amount);
                        return; // many a second while it flows: not logged
                    case OwnerAction.Rerail:
                        if (!ValidRerail(track, absolute, forward) ||
                            !ClearForCar(Runner.Instance.World, car, absolute, forward, out var target) ||
                            (hostHere && (placements.Contains(id) || placements.Conflicts(target))))
                        {
                            Main.Log.Warn($"rerail of {car.ID} refused: destination is occupied or no longer matches the track");
                            return;
                        }
                        if (hostHere)
                        {
                            paidRerails.End(id, out _);
                        }
                        if (!car.derailed || car.IsTeleporting)
                        {
                            // Already back on the rails (two rerails crossed): nothing to do.
                            return;
                        }
                        if (hostHere)
                            placements.Begin(id, target, Time.fixedTime);
                        car.Rerail(track, absolute + WorldMover.currentMove, forward);
                        break;
                    default:
                        return;
                }
                Main.Log.Info($"radio {action} on {car.ID} from player {player}");
            }
            catch (Exception e)
            {
                Main.Log.Warn($"radio {action} on {car.ID} from player {player} failed: {e}");
            }
        }

        private static bool ClearForCar(GameWorld world, TrainCar car, Vector3 at, Vector3 forward, out CarFootprint destination)
        {
            Vec3 V(Vector3 v) => new Vec3(v.x, v.y, v.z);
            var pivot = car.transform;
            // The pivot need not be midway between the two ends.
            Vector3 End(Coupler end, float fallback) => at + forward * (end == null ? fallback :
                Vector3.Dot(end.transform.position - pivot.position, pivot.forward));
            destination = new CarFootprint(V(End(car.rearCoupler, -2)), V(End(car.frontCoupler, 2)));
            foreach (var pair in world.Cars)
            {
                var other = pair.Value;
                if (other == null || other == car)
                    continue;
                var t = other.transform;
                var rear = other.rearCoupler == null ? t.position - 2 * t.forward : other.rearCoupler.transform.position;
                var front = other.frontCoupler == null ? t.position + 2 * t.forward : other.frontCoupler.transform.position;
                if (destination.Overlaps(new CarFootprint(V(GameWorld.Absolute(rear)), V(GameWorld.Absolute(front)))))
                    return false;
            }
            return true;
        }

        private static bool ValidRerail(RailTrack track, Vector3 absolute, Vector3 forward)
        {
            if (track == null)
            {
                return false;
            }
            // Kinked points and the radio destination are both absolute, before WorldMover.
            var points = track.GetKinkedPointSet()?.points;
            Vec3 Convert(Vector3 v) => new Vec3(v.x, v.y, v.z);
            return points != null && RerailGeometry.Matches(Convert(absolute), Convert(forward),
                points.Length, i => Convert((Vector3)points[i].position));
        }

        private static void WritePlace(NetWriter w, RailTrack track, Vector3 absolute, Vector3 forward)
        {
            w.Int(Array.IndexOf(Tracks, track));
            new Vec3(absolute.x, absolute.y, absolute.z).Write(w);
            new Vec3(forward.x, forward.y, forward.z).Write(w);
        }

        private static RailTrack[] Tracks => SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks;

        private static bool ReadPlace(NetReader r, out RailTrack track, out Vector3 absolute, out Vector3 forward)
        {
            int index = r.Int();
            var p = Vec3.Read(r);
            var f = Vec3.Read(r);
            absolute = new Vector3(p.X, p.Y, p.Z);
            forward = new Vector3(f.X, f.Y, f.Z);
            track = index >= 0 && index < Tracks.Length ? Tracks[index] : null;
            // NaN and infinity both fail IsFinite's test (an infinite sum is not finite either).
            float sum = absolute.x + absolute.y + absolute.z + forward.x + forward.y + forward.z;
            return track != null && !float.IsNaN(sum) && !float.IsInfinity(sum) && forward.sqrMagnitude > 0.01f && forward.sqrMagnitude < 1e6f;
        }

        private static void Ask(RequestKind kind, Action<NetWriter> args, string what) => Send(kind, args, response =>
        {
            if (!response.Ok)
            {
                Runner.Instance?.Notify($"{what} refused by the host: {response.Reason}");
            }
        });

        private static bool Send(RequestKind kind, Action<NetWriter> args, Action<Response> done)
        {
            var local = Runner.Instance?.Local;
            if (local == null)
            {
                return false;
            }
            var w = new NetWriter();
            args(w);
            local.Requests.Send(kind, w.ToArray(), done);
            return true;
        }

        public static bool RequestSpawn(string livery, RailTrack track, Vector3 absolute, Vector3 forward, Action<Response> done) =>
            Send(RequestKind.SpawnCar, w =>
            {
                w.String(livery);
                WritePlace(w, track, absolute, forward);
            }, done);

        public static bool RequestSummon(string livery, RailTrack track, Vector3 absolute, Vector3 forward, Action<Response> done) =>
            Send(RequestKind.SummonCrewVehicle, w =>
            {
                w.String(livery);
                WritePlace(w, track, absolute, forward);
            }, done);

        public static bool RequestCargo(uint car, CargoType cargo, Action<Response> done) =>
            Send(RequestKind.LoadCargo, w =>
            {
                w.UInt(car);
                w.Int((int)cargo);
            }, done);

        public static bool RequestDelete(uint car, Action<Response> done) => Send(RequestKind.DeleteCar, w => w.UInt(car), done);

        public static bool RequestRerail(uint car, RailTrack track, Vector3 absolute, Vector3 forward, Action<Response> done) =>
            Send(RequestKind.RerailCar, w =>
            {
                w.UInt(car);
                WritePlace(w, track, absolute, forward);
            }, done);

        // The host's side.

        private static RequestResult Spawn(NetReader r)
        {
            string livery = r.String();
            if (!ReadPlace(r, out var track, out var absolute, out var forward))
            {
                return RequestResult.Refuse("no such place");
            }
            var type = DV.Globals.G.Types.Liveries.Find(l => l.id == livery);
            if (type == null || type.prefab == null)
            {
                return RequestResult.Refuse($"the host has no car type {livery}");
            }
            var car = SingletonBehaviour<CarSpawner>.Instance.SpawnCarFromRemote(type.prefab, track, absolute, forward);
            return car != null ? RequestResult.Accept() : RequestResult.Refuse("the car did not fit there");
        }

        /// <summary>
        /// The radio's cargo loader, as the game checks it: a player-spawned car, a cargo it can
        /// carry (or 0 to unload). The host's car loads, and its cargo goes to everyone.
        /// </summary>
        private static RequestResult LoadCargo(GameWorld world, NetReader r)
        {
            uint id = r.UInt();
            var type = (CargoType)r.Int();
            if (!world.TryGetCar(id, out var car) || car.logicCar == null)
            {
                return RequestResult.Refuse("that car is gone");
            }
            if (!car.playerSpawnedCar)
            {
                return RequestResult.Refuse("only cars spawned with the radio load that way");
            }
            var logic = car.logicCar;
            if (type == CargoType.None)
            {
                if (logic.CurrentCargoTypeInCar != CargoType.None)
                {
                    logic.UnloadCargo(logic.LoadedCargoAmount, logic.CurrentCargoTypeInCar);
                }
                return RequestResult.Accept();
            }
            var cargo = DV.Globals.G.Types.cargos.Find(c => c.v1 == type);
            if (cargo == null || !cargo.IsLoadableOnCarType(car.carLivery.parentType))
            {
                return RequestResult.Refuse("that car can't carry that cargo");
            }
            if (logic.CurrentCargoTypeInCar != CargoType.None)
            {
                logic.UnloadCargo(logic.LoadedCargoAmount, logic.CurrentCargoTypeInCar);
            }
            logic.LoadCargo(car.cargoCapacity, type);
            return RequestResult.Accept();
        }

        private static RequestResult Delete(GameWorld world, HostSession host, NetReader r, byte requester)
        {
            uint id = r.UInt();
            if (!world.TryGetCar(id, out var car))
            {
                return RequestResult.Refuse("that car is gone");
            }
            if (host.Authority.OwnerOf(id) != HostSession.HostId)
            {
                return RequestResult.Refuse("someone is driving that train");
            }
            var gameParams = DV.Globals.G.GameParams;
            if (car.derailed && !gameParams.ClearDerailedAllowed)
            {
                return RequestResult.Refuse("clearing derailed cars is off in this game");
            }
            if (car.preventDelete || car == PlayerManager.Car || car.IsTeleporting || placements.Contains(id) || paidRerails.TryGet(id, out _))
            {
                return RequestResult.Refuse("that car cannot be cleared now");
            }
            float price = car.playerSpawnedCar ? 0f : Mathf.RoundToInt(gameParams.DeleteCarMaxPrice);
            if (!host.Policy.AllowsRadioPrice(requester, price))
                return RequestResult.Refuse("this action exceeds the host's guest radio spending limit");
            if (!SingletonBehaviour<Inventory>.Instance.RemoveMoney(price))
            {
                return RequestResult.Refuse("not enough money");
            }
            var job = SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance.GetJobOfCar(car.logicCar);
            if (job != null)
            {
                if (job.State == JobState.Available)
                {
                    job.ExpireJob();
                }
                else if (job.State == JobState.InProgress)
                {
                    SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance.AbandonJob(job);
                }
            }
            var home = car.GetComponent<DV.Garages.HomeGarageReference>();
            if (home != null && home.garageCarSpawner != null)
            {
                home.garageCarSpawner.ReturnCarHome(car);
            }
            else
            {
                SingletonBehaviour<CarSpawner>.Instance.DeleteCar(car);
                SingletonBehaviour<UnusedTrainCarDeleter>.Instance.ClearInvalidCarReferencesAfterManualDelete();
            }
            Main.Log.Info($"cleared car {id} ({car?.ID}) for a guest, {price:0} paid");
            return RequestResult.Accept();
        }

        private static RequestResult Rerail(GameWorld world, HostSession host, NetReader r, byte requester)
        {
            uint id = r.UInt();
            if (!ReadPlace(r, out var track, out var absolute, out var forward))
            {
                return RequestResult.Refuse("no such place");
            }
            return RerailCar(world, host, id, track, absolute, forward, requester);
        }

        /// <summary>
        /// The host pays for a rerail and has the car's owner do it: the host itself, or the game
        /// that simulates the car (its rerail travels to everyone like any other).
        /// </summary>
        private static RequestResult RerailCar(GameWorld world, HostSession host, uint id, RailTrack track, Vector3 absolute, Vector3 forward, byte requester)
        {
            string forWhom = requester != HostSession.HostId ? "a guest" : "the host";
            if (!world.TryGetCar(id, out var car))
            {
                return RequestResult.Refuse("that car is gone");
            }
            bool here = host.Authority.OwnerOf(id) == HostSession.HostId && world.IsSimulated(id);
            // A followed car's derail comes from its owner, and its body follows kinematically, so the
            // game's own check (derailed, under 1 m/s) needs the speed from the owner's snapshots.
            bool allowed = here ? car.IsRerailAllowed : car.derailed && !car.preventRerail && world.SpeedOf(id) < 1f;
            if (!allowed)
            {
                return RequestResult.Refuse("that car is not derailed, or still moving");
            }
            if (car.IsTeleporting || placements.Contains(id) || RerailPending(id, car) != null)
            {
                return RequestResult.Refuse("that car is being rerailed already");
            }
            if (!ValidRerail(track, absolute, forward))
            {
                return RequestResult.Refuse("the rerail position or direction does not match the track");
            }
            if (!ClearForCar(world, car, absolute, forward, out var destination) ||
                placements.Conflicts(destination) || paidRerails.Conflicts(id, paid => destination.Overlaps(paid.Destination)))
            {
                return RequestResult.Refuse("another car occupies or has reserved that rerail destination");
            }
            float distance = Vector3.Distance(car.transform.position - WorldMover.currentMove, absolute);
            float price = Mathf.Round(Mathf.Clamp(500f + distance * 150f, 0f, DV.Globals.G.GameParams.RerailMaxPrice));
            if (car.carType == TrainCarType.HandCar)
            {
                price = 0;
            }
            if (!host.Policy.AllowsRadioPrice(requester, price))
                return RequestResult.Refuse("this action exceeds the host's guest radio spending limit");
            if (!SingletonBehaviour<Inventory>.Instance.RemoveMoney(price))
            {
                return RequestResult.Refuse("not enough money");
            }
            if (here)
            {
                placements.Begin(id, destination, Time.fixedTime);
                car.Rerail(track, absolute + WorldMover.currentMove, forward);
                Main.Log.Info($"rerailed car {id} ({car.ID}) for {forWhom}, {price:0} paid");
            }
            else
            {
                var paid = new PaidRerail { Track = track, Absolute = absolute, Forward = forward, Destination = destination };
                paidRerails.Add(id, price, Time.realtimeSinceStartup + RerailWait, paid);
                SendRerail(id, paid);
                Main.Log.Info($"rerail of car {id} ({car.ID}) for {forWhom} sent to its owner, {price:0} paid");
            }
            return RequestResult.Accept();
        }

        /// <summary>
        /// The radio's crew vehicle mode for a guest: the host's garages and licenses decide what
        /// may be summoned, and the host pays (step 3 settles whose money and licenses count).
        /// </summary>
        private static RequestResult Summon(GameWorld world, HostSession host, NetReader r, byte requester)
        {
            string id = r.String();
            if (!ReadPlace(r, out var track, out var absolute, out var forward))
            {
                return RequestResult.Refuse("no such place");
            }
            var spawner = SingletonBehaviour<CarSpawner>.Instance;
            var livery = DV.Globals.G.Types.Liveries.Find(l => l.id == id);
            if (livery == null)
            {
                return RequestResult.Refuse($"the host has no car type {id}");
            }
            GarageCarSpawner garage = null;
            bool allowed = Array.IndexOf(spawner.vehiclesWithoutGarage, livery) >= 0;
            if (!allowed && GarageCarSpawner.Spawners.TryGetValue(livery, out garage))
            {
                allowed = Array.Exists(spawner.crewVehicleGarages, g => g != null && g == garage.garageType
                    && Array.IndexOf(g.garageCarLiveries, livery) >= 0
                    && SingletonBehaviour<LicenseManager>.Instance.IsGarageUnlocked(g));
            }
            if (!allowed)
            {
                return RequestResult.Refuse($"the host's garages do not have {id}");
            }
            var existing = garage != null ? garage.GetCar(livery) : spawner.AllCars.FirstOrDefault(c => c.carLivery == livery);
            if (existing != null)
            {
                if (world.TryGetId(existing, out var existingId) && host.Authority.OwnerOf(existingId) != HostSession.HostId)
                {
                    return RequestResult.Refuse("someone is driving it");
                }
                if (existing.LoadedCargo != CargoType.None)
                {
                    return RequestResult.Refuse("it is loaded");
                }
            }
            float price = garage != null ? Mathf.Min(garage.garageType.summonPrice, DV.Globals.G.GameParams.WorkTrainSummonMaxPrice) : 0f;
            if (!host.Policy.AllowsRadioPrice(requester, price))
                return RequestResult.Refuse("this action exceeds the host's guest radio spending limit");
            if (!SingletonBehaviour<Inventory>.Instance.RemoveMoney(price))
            {
                return RequestResult.Refuse("not enough money");
            }
            var car = spawner.SpawnCrewVehicle(livery, track, absolute, forward, garage);
            if (car == null)
            {
                return RequestResult.Refuse("it did not fit there");
            }
            Main.Log.Info($"summoned {id} ({car.ID}) for a guest, {price:0} paid");
            return RequestResult.Accept();
        }

        // The guest's side: the radio's confirming click.

        [HarmonyPatch(typeof(CommsRadioCarSpawner), nameof(CommsRadioCarSpawner.OnUse))]
        private static class SpawnClick
        {
            private static bool Prefix(CommsRadioCarSpawner __instance)
            {
                if (!GuestCars.Active)
                {
                    return true;
                }
                var t = Traverse.Create(__instance);
                if (t.Field("state").GetValue()?.ToString() != "PickDestination")
                {
                    return true;
                }
                if (t.Field<bool>("spawnCooldownActive").Value || !t.Field<bool>("canSpawnAtPoint").Value)
                {
                    return true;
                }
                var prefab = t.Field<GameObject>("carPrefabToSpawn").Value;
                var livery = prefab != null ? prefab.GetComponent<TrainCar>()?.carLivery : null;
                var track = t.Field<RailTrack>("destinationTrack").Value;
                var point = t.Field<DV.PointSet.EquiPointSet.Point?>("closestPointOnDestinationTrack").Value;
                if (livery == null || track == null || point == null)
                {
                    return true;
                }
                var position = (Vector3)point.Value.position;
                var forward = point.Value.forward;
                if (!t.Field<bool>("spawnWithTrackDirection").Value)
                {
                    forward = -forward;
                }
                Ask(RequestKind.SpawnCar, w =>
                {
                    w.String(livery.id);
                    WritePlace(w, track, position, forward);
                }, "Spawning the car");
                // As the game does after a spawn: the confirm sound and the cooldown, so a double
                // click does not ask twice.
                CommsRadioController.PlayAudioFromRadio(__instance.confirmSound, __instance.transform);
                t.Field("canSpawnAtPoint").SetValue(false);
                if (AccessTools.Method(typeof(CommsRadioCarSpawner), "SpawnCooldownCoro")?.Invoke(__instance, null) is System.Collections.IEnumerator cooldown)
                {
                    __instance.StartCoroutine(cooldown);
                }
                Main.Log.Info($"asked the host to spawn {livery.id} on {track.name}");
                return false;
            }
        }

        [HarmonyPatch(typeof(CommsRadioCarDeleter), nameof(CommsRadioCarDeleter.OnUse))]
        private static class DeleteClick
        {
            private static bool Prefix(CommsRadioCarDeleter __instance)
            {
                if (!GuestCars.Active)
                {
                    return true;
                }
                var t = Traverse.Create(__instance);
                if (t.Property("CurrentState").GetValue()?.ToString() != "ConfirmDelete")
                {
                    return true;
                }
                var car = t.Field<TrainCar>("carToDelete").Value;
                if (car != null && car != PlayerManager.Car && Runner.Instance != null && Runner.Instance.World.TryGetId(car, out var id))
                {
                    Ask(RequestKind.DeleteCar, w => w.UInt(id), "Clearing the car");
                    CommsRadioController.PlayAudioFromRadio(__instance.confirmSound, __instance.transform);
                }
                else
                {
                    CommsRadioController.PlayAudioFromRadio(__instance.cancelSound, __instance.transform);
                }
                // The game's own confirm would delete here; only the host deletes.
                AccessTools.Method(typeof(CommsRadioCarDeleter), "ClearFlags")?.Invoke(__instance, null);
                return false;
            }
        }

        [HarmonyPatch(typeof(RerailController), nameof(RerailController.OnUse))]
        private static class RerailClick
        {
            private static bool Prefix(RerailController __instance)
            {
                var runner = Runner.Instance;
                var t = Traverse.Create(__instance);
                if (runner == null || t.Property("CurrentState").GetValue()?.ToString() != "ConfirmRerail")
                {
                    return true;
                }
                var car = t.Field<TrainCar>("carToRerail").Value;
                var track = t.Field<RailTrack>("rerailTrack").Value;
                uint id = 0;
                bool known = car != null && runner.World.TryGetId(car, out id);
                if (!GuestCars.Active)
                {
                    // The host's own radio: a car it simulates rerails as usual, unless a rerail of
                    // it is under way (the game's own check misses one in its first physics step,
                    // and one paid for a guest); one another game simulates goes to that game,
                    // paid like a guest's.
                    if (known && runner.Host != null && (car.IsTeleporting || placements.Contains(id) || RerailPending(id, car) != null))
                    {
                        runner.Notify("Rerailing the car refused: that car is being rerailed already");
                        CommsRadioController.PlayAudioFromRadio(__instance.cancelSound, __instance.transform);
                        AccessTools.Method(typeof(RerailController), "ClearFlags")?.Invoke(__instance, null);
                        return false;
                    }
                    if (runner.Host == null || !known || runner.Local == null)
                    {
                        return true;
                    }
                    if (runner.Local.IsSimulatedHere(id))
                    {
                        // Keep vanilla payment and placement, but honor remote reservations.
                        var at = t.Field<Vector3>("rerailPointWorldAbsPosition").Value;
                        var heading = t.Field<Vector3>("rerailPointWorldForward").Value;
                        if (ValidRerail(track, at, heading) &&
                            ClearForCar(runner.World, car, at, heading, out var destination) &&
                            !placements.Conflicts(destination) &&
                            !paidRerails.Conflicts(id, paid => destination.Overlaps(paid.Destination)))
                        {
                            placements.Begin(id, destination, Time.fixedTime);
                            return true;
                        }
                        runner.Notify("Rerailing refused. Choose a clear, unreserved section of track.");
                        CommsRadioController.PlayAudioFromRadio(__instance.cancelSound, __instance.transform);
                        AccessTools.Method(typeof(RerailController), "ClearFlags")?.Invoke(__instance, null);
                        return false;
                    }
                }
                if (known && track != null)
                {
                    var position = t.Field<Vector3>("rerailPointWorldAbsPosition").Value;
                    var forward = t.Field<Vector3>("rerailPointWorldForward").Value;
                    if (runner.Host != null)
                    {
                        var result = RerailCar(runner.World, runner.Host, id, track, position, forward, HostSession.HostId);
                        if (!result.Ok)
                        {
                            runner.Notify($"Rerailing the car refused: {result.Reason}");
                        }
                    }
                    else
                    {
                        Ask(RequestKind.RerailCar, w =>
                        {
                            w.UInt(id);
                            WritePlace(w, track, position, forward);
                        }, "Rerailing the car");
                    }
                    CommsRadioController.PlayAudioFromRadio(__instance.confirmSound, __instance.transform);
                }
                else
                {
                    CommsRadioController.PlayAudioFromRadio(__instance.cancelSound, __instance.transform);
                }
                // The game's own confirm would rerail a followed car here; its owner does.
                AccessTools.Method(typeof(RerailController), "ClearFlags")?.Invoke(__instance, null);
                return false;
            }
        }

        [HarmonyPatch(typeof(CommsRadioCrewVehicle), nameof(CommsRadioCrewVehicle.OnUse))]
        private static class SummonClick
        {
            private static bool Prefix(CommsRadioCrewVehicle __instance)
            {
                if (!GuestCars.Active || __instance.CurrentState != CommsRadioCrewVehicle.State.ConfirmSummon)
                {
                    return true;
                }
                var t = Traverse.Create(__instance);
                var livery = t.Field("selectedCar").Field<TrainCarLivery>("livery").Value;
                var track = t.Field<RailTrack>("destinationTrack").Value;
                var point = t.Field<DV.PointSet.EquiPointSet.Point?>("closestPointOnDestinationTrack").Value;
                if (livery != null && track != null && point != null)
                {
                    var position = (Vector3)point.Value.position;
                    var forward = point.Value.forward;
                    if (!t.Field<bool>("spawnWithTrackDirection").Value)
                    {
                        forward = -forward;
                    }
                    Ask(RequestKind.SummonCrewVehicle, w =>
                    {
                        w.String(livery.id);
                        WritePlace(w, track, position, forward);
                    }, "Summoning the crew vehicle");
                    CommsRadioController.PlayAudioFromRadio(__instance.confirmSound, __instance.transform);
                    Main.Log.Info($"asked the host to summon {livery.id} to {track.name}");
                }
                AccessTools.Method(typeof(CommsRadioCrewVehicle), "ClearFlags")?.Invoke(__instance, null);
                return false;
            }
        }

        [HarmonyPatch(typeof(CommsRadioCargoLoader), nameof(CommsRadioCargoLoader.OnUse))]
        private static class CargoClick
        {
            private static bool Prefix(CommsRadioCargoLoader __instance)
            {
                if (!GuestCars.Active)
                {
                    return true;
                }
                var t = Traverse.Create(__instance);
                if (t.Field("state").GetValue()?.ToString() != "PickCargoAndLoad" || !t.Field<bool>("isActionPossible").Value)
                {
                    // Entering the mode, or cancelling: the game's own, which changes no car.
                    return true;
                }
                var car = t.Field<TrainCar>("pointedCar").Value;
                var cargo = t.Field<CargoType_v2>("selectedCargoType").Value;
                if (car != null && Runner.Instance != null && Runner.Instance.World.TryGetId(car, out var id))
                {
                    // The host loads its car; the cargo comes back to this game like any other.
                    string what = cargo != null ? "Loading the car" : "Unloading the car";
                    RequestCargo(id, cargo != null ? cargo.v1 : CargoType.None, response =>
                    {
                        if (!response.Ok)
                        {
                            Runner.Instance?.Notify($"{what} refused by the host: {response.Reason}");
                        }
                    });
                    CommsRadioController.PlayAudioFromRadio(__instance.confirmSound, __instance.transform);
                    Main.Log.Info($"asked the host to {(cargo != null ? "load " + cargo.id + " into" : "unload")} {car.ID}");
                }
                else
                {
                    CommsRadioController.PlayAudioFromRadio(__instance.cancelSound, __instance.transform);
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(CommsRadioStartup), nameof(CommsRadioStartup.OnUse))]
        private static class StartupClick
        {
            private static bool Prefix(CommsRadioStartup __instance)
            {
                var car = Traverse.Create(__instance).Field<TrainCar>("pointedCar").Value;
                if (!SentToOwner(OwnerAction.Startup, car))
                {
                    return true;
                }
                CommsRadioController.PlayAudioFromRadio(__instance.startupSound, __instance.transform);
                return false;
            }
        }

        [HarmonyPatch(typeof(CommsRadioDamage), nameof(CommsRadioDamage.OnUse))]
        private static class DamageClick
        {
            private static bool Prefix(CommsRadioDamage __instance)
            {
                var t = Traverse.Create(__instance);
                var car = t.Field<TrainCar>("pointedCar").Value;
                string mode = t.Field("opMode").GetValue()?.ToString();
                if (car == null || car.CarDamage == null)
                {
                    return true;
                }
                bool sent = mode == "Derail" ? SentToOwner(OwnerAction.Derail, car)
                    : mode == "Damage" && SentToOwner(OwnerAction.Damage, car, car.CarDamage.maxHealth * t.Field<int>("damageLevel").Value / 10f);
                if (!sent)
                {
                    return true;
                }
                CommsRadioController.PlayAudioFromRadio(__instance.confirmSound, __instance.transform);
                return false;
            }
        }

        /// <summary>
        /// A pit stop refilling or repairing a car another game simulates: its resources and
        /// damage are that game's, so the change goes there (the player here pays as usual).
        /// </summary>
        [HarmonyPatch(typeof(DV.PitStops.SimulatedCarPitStopParameters), nameof(DV.PitStops.SimulatedCarPitStopParameters.UpdateCarPitStopParameter))]
        private static class PitStopUpdate
        {
            private static bool Prefix(DV.PitStops.SimulatedCarPitStopParameters __instance, ResourceType parameter, float changeAmount) =>
                !SentToOwner(OwnerAction.PitStop, __instance.GetComponent<TrainCar>(), changeAmount, (int)parameter);
        }
    }
}
