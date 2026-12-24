using System;
using System.Collections.Generic;
using System.Linq;
using DV.Simulation.Cars;
using DV.ThingTypes;
using DV.Utils;
using DvMp.Core.Geometry;
using DvMp.Core.Ownership;
using DvMp.Core.Replication;
using DvMp.Core.Session;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DvMp
{
    public sealed class GameWorld : ITrainWorld
    {
        private readonly Dictionary<uint, TrainCar> byId = new Dictionary<uint, TrainCar>();
        private readonly Dictionary<TrainCar, uint> ids = new Dictionary<TrainCar, uint>();
        private readonly Dictionary<uint, bool> simulated = new Dictionary<uint, bool>();
        private readonly Dictionary<uint, Vector3> followerVelocity = new Dictionary<uint, Vector3>();
        private readonly Dictionary<uint, float> drive = new Dictionary<uint, float>();
        private readonly Dictionary<uint, (float until, float maxSpeed)> handoffWatch = new Dictionary<uint, (float, float)>();
        private readonly Dictionary<uint, TrainCar.Derailed> derailHandlers = new Dictionary<uint, TrainCar.Derailed>();
        private readonly Dictionary<uint, (DV.Logic.Job.Car logic, Action<CargoType> loaded, Action unloaded)> cargoHandlers = new Dictionary<uint, (DV.Logic.Job.Car, Action<CargoType>, Action)>();

        public event Action<uint, int, float> LocalCargo;

        /// <summary>
        /// Sets a car's cargo as the host's world has it, through the logic car's own unload and
        /// load, so the cargo models and plates follow their events (jobs-1: the guest's loader
        /// refused transport jobs whose cars it had empty).
        /// </summary>
        public void ApplyCargo(uint id, int cargo, float amount)
        {
            if (!TryGetCar(id, out var car) || car.logicCar == null)
            {
                return;
            }
            var logic = car.logicCar;
            var type = (CargoType)cargo;
            if (logic.CurrentCargoTypeInCar == type && Math.Abs(logic.LoadedCargoAmount - amount) < 1e-4f)
            {
                return;
            }
            try
            {
                if (logic.CurrentCargoTypeInCar != CargoType.None)
                {
                    logic.UnloadCargo(logic.LoadedCargoAmount, logic.CurrentCargoTypeInCar);
                }
                if (type != CargoType.None && amount > 0)
                {
                    logic.LoadCargo(Math.Min(amount, logic.capacity), type);
                }
            }
            catch (Exception e)
            {
                log.Warn($"car {id} ({car.ID}): cargo {type} x{amount} not applied: {e.GetBaseException().Message}");
            }
        }
        private readonly Dictionary<uint, Action> rerailHandlers = new Dictionary<uint, Action>();
        private Dictionary<RailTrack, int> trackIndex;
        private RailTrack[] indexedTracks;
        private readonly Core.Session.ILog log;
        private bool quitting;

        public GameWorld(Core.Session.ILog log)
        {
            this.log = log;
            Application.quitting += () => quitting = true;
        }

        /// <summary>Cars this machine created for the host (not its own copies from the host's save).</summary>
        public HashSet<uint> SpawnedNew { get; } = new HashSet<uint>();

        public List<string> Derailments { get; } = new List<string>();

        /// <summary>The session ended: its car IDs mean nothing in the next world.</summary>
        public void Forget()
        {
            byId.Clear();
            ids.Clear();
            simulated.Clear();
            followerVelocity.Clear();
            drive.Clear();
            handoffWatch.Clear();
            derailHandlers.Clear();
            rerailHandlers.Clear();
            SpawnedNew.Clear();
            Derailments.Clear();
            refusedDerails.Clear();
        }

        /// <summary>A track's index in the game's ordered list (the save's own numbering), or -1.</summary>
        private int TrackIndex(RailTrack track)
        {
            var tracks = Tracks;
            if (trackIndex == null || !ReferenceEquals(indexedTracks, tracks))
            {
                trackIndex = new Dictionary<RailTrack, int>(tracks.Length);
                for (int i = 0; i < tracks.Length; i++)
                {
                    trackIndex[tracks[i]] = i;
                }
                indexedTracks = tracks;
            }
            return track != null && trackIndex.TryGetValue(track, out var index) ? index : -1;
        }

        /// <summary>Stops reporting coupler events (cars torn down at exit uncouple; that is not play).</summary>
        public void Quiet() => quitting = true;

        public event Action<TopologyAction, CouplerRef, CouplerRef> LocalTopology;

        /// <summary>A car got its NetId here (spawned by the host's word, or networked by the host).</summary>
        public event Action<uint, TrainCar> CarRegistered;

        private static RailTrack[] Tracks => SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks;

        public static Vector3 Absolute(Vector3 world) => world - WorldMover.currentMove;

        public static Vector3 ToWorld(Vec3 abs) => new Vector3(abs.X, abs.Y, abs.Z) + WorldMover.currentMove;

        private static Vec3 V(Vector3 v) => new Vec3(v.x, v.y, v.z);

        public IEnumerable<KeyValuePair<uint, TrainCar>> Cars => byId;

        public bool TryGetCar(uint id, out TrainCar car) => byId.TryGetValue(id, out car) && car != null;

        public bool TryGetId(TrainCar car, out uint id) => ids.TryGetValue(car, out id);

        public bool IsSimulated(uint id) => simulated.TryGetValue(id, out var s) && s;

        /// <summary>A followed car is being derailed here because its owner's snapshot says so.</summary>
        private static bool applyingOwnerDerail;

        private readonly HashSet<uint> refusedDerails = new HashSet<uint>();

        /// <summary>
        /// A car another machine simulates derails only on its owner's word: a derail made here by
        /// this machine's physics or another mod (DVSeasons' snowdrifts) would split it from its
        /// owner's car, so it is skipped (logged once per car).
        /// </summary>
        public static bool RefuseLocalDerail(TrainCar car)
        {
            var world = Runner.Instance?.World;
            if (world == null || applyingOwnerDerail || car == null || !world.TryGetId(car, out var id) || world.IsSimulated(id))
            {
                return false;
            }
            if (world.refusedDerails.Add(id))
            {
                world.log.Warn($"car {id} ({car.ID}) would derail here, but another game simulates it: skipped (its owner decides)\n{Environment.StackTrace}");
            }
            return true;
        }

        public void Register(uint id, TrainCar car)
        {
            byId[id] = car;
            ids[car] = id;
            simulated[id] = true;
            foreach (var c in new[] { car.frontCoupler, car.rearCoupler })
            {
                c.Coupled += OnCoupled;
                c.Uncoupled += OnUncoupled;
            }
            TrainCar.Derailed onDerailed = derailed =>
            {
                Derailments.Add($"{id} {derailed.ID}");
                log.Warn($"car {id} ({derailed.ID}) derailed; simulated here {IsSimulated(id)}, speed {(derailed.rb != null ? derailed.rb.velocity.magnitude : 0):0.0} m/s");
            };
            car.OnDerailed += onDerailed;
            derailHandlers[id] = onDerailed;
            var logic = car.logicCar;
            if (logic != null)
            {
                Action<CargoType> loaded = type => LocalCargo?.Invoke(id, (int)type, logic.LoadedCargoAmount);
                Action unloaded = () => LocalCargo?.Invoke(id, (int)logic.CurrentCargoTypeInCar, logic.LoadedCargoAmount);
                logic.CargoLoaded += loaded;
                logic.CargoUnloaded += unloaded;
                cargoHandlers[id] = (logic, loaded, unloaded);
            }
            // Rerailing makes new bogie bodies and frees the car body: a follower's go back to kinematic.
            Action onRerailed = () =>
            {
                if (!IsSimulated(id))
                {
                    SetKinematic(car, true);
                }
            };
            car.OnRerailed += onRerailed;
            rerailHandlers[id] = onRerailed;
            CarRegistered?.Invoke(id, car);
        }

        /// <summary>
        /// Lets go of a car leaving the world. The game pools deleted wagons and hands the same
        /// object out again with a new identity, so nothing of this one may stay attached to it.
        /// </summary>
        public void Unregister(uint id)
        {
            if (!byId.TryGetValue(id, out var car))
            {
                return;
            }
            byId.Remove(id);
            simulated.Remove(id);
            followerVelocity.Remove(id);
            drive.Remove(id);
            handoffWatch.Remove(id);
            if (car == null)
            {
                foreach (var stale in ids.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
                {
                    ids.Remove(stale);
                }
                derailHandlers.Remove(id);
                rerailHandlers.Remove(id);
                return;
            }
            ids.Remove(car);
            foreach (var c in new[] { car.frontCoupler, car.rearCoupler })
            {
                if (c != null)
                {
                    c.Coupled -= OnCoupled;
                    c.Uncoupled -= OnUncoupled;
                }
            }
            if (derailHandlers.TryGetValue(id, out var handler))
            {
                car.OnDerailed -= handler;
                derailHandlers.Remove(id);
            }
            if (cargoHandlers.TryGetValue(id, out var cargo))
            {
                cargo.logic.CargoLoaded -= cargo.loaded;
                cargo.logic.CargoUnloaded -= cargo.unloaded;
                cargoHandlers.Remove(id);
            }
            if (rerailHandlers.TryGetValue(id, out var rerailed))
            {
                car.OnRerailed -= rerailed;
                rerailHandlers.Remove(id);
            }
        }

        /// <summary>The game's cars that are in play (spawned, not pooled, with a logic car).</summary>
        public static IEnumerable<TrainCar> GameCars()
        {
            var spawner = SingletonBehaviour<CarSpawner>.Instance;
            return spawner == null ? Enumerable.Empty<TrainCar>()
                : spawner.AllCars.Where(c => c != null && c.logicCar != null && c.gameObject.activeInHierarchy).ToList();
        }

        private CouplerRef? Ref(Coupler c) =>
            c != null && c.train != null && ids.TryGetValue(c.train, out var id) ? new CouplerRef(id, c.isFrontCoupler) : (CouplerRef?)null;

        private static bool First(CouplerRef a, CouplerRef b) => a.Car < b.Car || (a.Car == b.Car && a.Front && !b.Front);

        private void OnCoupled(object sender, CoupleEventArgs e)
        {
            // CoupleTo raises Coupled on both couplers with the initiator as sender: report once.
            if (quitting || GuestCars.WorldEnding || !ReferenceEquals(sender, e.thisCoupler) || FollowerTeleporting(e.thisCoupler, e.otherCoupler))
            {
                return;
            }
            var a = Ref(e.thisCoupler);
            var b = Ref(e.otherCoupler);
            if (a.HasValue && b.HasValue)
            {
                LocalTopology?.Invoke(e.viaChainInteraction ? TopologyAction.ChainCouple : TopologyAction.Couple, a.Value, b.Value);
            }
        }

        /// <summary>
        /// A follower being rerailed here (the owner rerailed it) uncouples itself as the game's
        /// rerail does; the owner reports that uncouple, so this machine's must not.
        /// </summary>
        private bool FollowerTeleporting(Coupler a, Coupler b)
        {
            foreach (var c in new[] { a, b })
            {
                var car = c != null ? c.train : null;
                if (car != null && car.IsTeleporting && ids.TryGetValue(car, out var id) && !IsSimulated(id))
                {
                    return true;
                }
            }
            return false;
        }

        private void OnUncoupled(object sender, UncoupleEventArgs e)
        {
            if (quitting || GuestCars.WorldEnding || FollowerTeleporting(e.thisCoupler, e.otherCoupler))
            {
                return;
            }
            var a = Ref(e.thisCoupler);
            var b = Ref(e.otherCoupler);
            if (a.HasValue && b.HasValue && First(a.Value, b.Value))
            {
                var action = e.viaChainInteraction ? TopologyAction.ChainUncouple : e.dueToBrokenCouple ? TopologyAction.Break : TopologyAction.Uncouple;
                LocalTopology?.Invoke(action, a.Value, b.Value);
            }
        }

        private sealed class CachedView
        {
            public readonly TrainsetView View = new TrainsetView { Cars = Array.Empty<uint>() };
            public int Stamp;
        }

        // The host clusters every trainset every fixed step: views and the list are reused.
        private readonly Dictionary<Trainset, CachedView> trainsetViews = new Dictionary<Trainset, CachedView>();
        private readonly List<TrainsetView> trainsetList = new List<TrainsetView>();
        private readonly List<Trainset> goneSets = new List<Trainset>();
        private int trainsetStamp;

        /// <summary>The trainsets of networked cars. The list and its views are reused by the next call.</summary>
        public IReadOnlyList<TrainsetView> GetTrainsets()
        {
            trainsetList.Clear();
            int stamp = ++trainsetStamp;
            foreach (var set in Trainset.allSets)
            {
                if (set == null || set.cars.Count == 0)
                {
                    continue;
                }
                if (!trainsetViews.TryGetValue(set, out var cached))
                {
                    trainsetViews[set] = cached = new CachedView();
                }
                cached.Stamp = stamp;
                var view = cached.View;
                if (!FillCars(set, view))
                {
                    continue;
                }
                view.EndA = V(Absolute(set.GetEndmost(true).transform.position));
                view.EndB = V(Absolute(set.GetEndmost(false).transform.position));
                view.Velocity = V(Velocity(set.firstCar));
                trainsetList.Add(view);
            }
            if (trainsetViews.Count > trainsetList.Count + 64)
            {
                goneSets.Clear();
                foreach (var kv in trainsetViews)
                {
                    if (kv.Value.Stamp != stamp)
                    {
                        goneSets.Add(kv.Key);
                    }
                }
                foreach (var set in goneSets)
                {
                    trainsetViews.Remove(set);
                }
            }
            return trainsetList;
        }

        /// <summary>The set's car ids into the view, reusing its array; false if a car is not networked.</summary>
        private bool FillCars(Trainset set, TrainsetView view)
        {
            var cars = set.cars;
            bool same = view.Cars.Length == cars.Count;
            for (int i = 0; i < cars.Count; i++)
            {
                var car = cars[i];
                if (car == null || !ids.TryGetValue(car, out var id))
                {
                    return false;
                }
                if (same && view.Cars[i] != id)
                {
                    same = false;
                }
            }
            if (!same)
            {
                var array = new uint[cars.Count];
                for (int i = 0; i < cars.Count; i++)
                {
                    array[i] = ids[cars[i]];
                }
                view.Cars = array;
            }
            return true;
        }

        /// <summary>A car's speed (m/s): its own body's here, or its owner's latest for a followed car.</summary>
        public float SpeedOf(uint id) => TryGetCar(id, out var car) ? Velocity(car).magnitude : 0f;

        private Vector3 Velocity(TrainCar car)
        {
            var id = ids[car];
            if (!IsSimulated(id) && followerVelocity.TryGetValue(id, out var v))
            {
                return v;
            }
            return car.rb != null ? car.rb.velocity : Vector3.zero;
        }

        /// <summary>
        /// A followed car's velocity as its owner's game measured it, interpolated with its samples;
        /// false for a car this game simulates or has no sample of.
        /// </summary>
        internal bool TryGetFollowerVelocity(TrainCar car, out Vector3 velocity)
        {
            velocity = default;
            return car != null && ids.TryGetValue(car, out var id) && !IsSimulated(id) && followerVelocity.TryGetValue(id, out velocity);
        }

        public bool HasCar(uint car) => TryGetCar(car, out _);

        public IReadOnlyList<(CouplerRef a, CouplerRef b)> GetCouplings()
        {
            var result = new List<(CouplerRef, CouplerRef)>();
            foreach (var car in byId.Values.Where(c => c != null))
            {
                foreach (var c in new[] { car.frontCoupler, car.rearCoupler })
                {
                    var a = Ref(c);
                    var b = c.IsCoupled() ? Ref(c.coupledTo) : null;
                    if (a.HasValue && b.HasValue && First(a.Value, b.Value))
                    {
                        result.Add((a.Value, b.Value));
                    }
                }
            }
            return result;
        }

        private BogieState Bogie(Bogie b)
        {
            if (b.HasDerailed || b.track == null || b.traveller == null)
            {
                return new BogieState { Track = -1 };
            }
            return new BogieState { Track = TrackIndex(b.track), Span = b.traveller.Span, Direction = (sbyte)Math.Sign(b.TrackDirectionSign) };
        }

        /// <summary>A car has its bogies on their tracks (they take them in Start), or is derailed.</summary>
        public static bool Settled(TrainCar car) =>
            car.derailed || car.Bogies != null && car.Bogies.Length > 0 && car.Bogies.All(b => b.HasDerailed || b.track != null && b.traveller != null);

        public CarState Capture(uint id, bool handoff)
        {
            var car = byId[id];
            var s = new CarState
            {
                NetId = id,
                Complete = handoff,
                Rear = Bogie(car.RearBogie),
                Front = Bogie(car.FrontBogie),
                Position = V(Absolute(car.transform.position)),
                Rotation = new Quat(car.transform.rotation.x, car.transform.rotation.y, car.transform.rotation.z, car.transform.rotation.w),
                Velocity = V(Velocity(car)),
                Speed = IsSimulated(id) ? car.GetForwardSpeed() : Vector3.Dot(Velocity(car), car.transform.forward),
                BrakePipe = car.brakeSystem != null ? car.brakeSystem.brakePipePressure : 0,
                BrakeCylinder = car.brakeSystem != null ? car.brakeSystem.brakeCylinderPressure : 0,
                Handbrake = car.brakeSystem != null ? car.brakeSystem.handbrakePosition : 0,
                MainReservoir = car.brakeSystem != null ? car.brakeSystem.mainReservoirPressure : 0,
                BrakeTemperature = car.brakeSystem != null ? car.brakeSystem.heatController.temperature : 0,
                BodyHealth = car.CarDamage != null ? car.CarDamage.currentHealth : 0,
            };
            var damage = car.GetComponent<DV.Damage.DamageController>();
            if (damage != null)
            {
                s.WheelsHealth = damage.wheels?.HealthPercentage ?? -1;
                s.MechanicalHealth = damage.mechanicalPT?.HealthPercentage ?? -1;
                s.ElectricalHealth = damage.electricalPT?.HealthPercentage ?? -1;
            }
            if (handoff)
            {
                if (car.brakeSystem != null)
                {
                    s.AuxReservoir = car.brakeSystem.auxReservoirPressure;
                    s.ControlReservoir = car.brakeSystem.controlReservoirPressure;
                }
                var sim = car.GetComponent<SimCarStateSave>()?.GetStateSaveData();
                s.SimState = sim?.ToString(Newtonsoft.Json.Formatting.None);
                if (IsSimulated(id))
                {
                    s.EngineState = GameEngineState.Capture(car);
                }
            }
            return s;
        }

        public void SetSimulated(uint id, bool sim)
        {
            if (!TryGetCar(id, out var car))
            {
                return;
            }
            simulated[id] = sim;
            SetKinematic(car, !sim);
            if (car.SimController != null)
            {
                car.SimController.enabled = sim;
            }
            if (!sim)
            {
                drive.Remove(id);
            }
        }

        private static void SetKinematic(TrainCar car, bool kinematic)
        {
            if (car.rb != null)
            {
                car.rb.isKinematic = kinematic;
            }
            foreach (var b in car.Bogies)
            {
                if (b.rb != null)
                {
                    b.rb.isKinematic = kinematic;
                }
            }
        }

        private void Place(TrainCar car, CarState s)
        {
            SetTravellers(car, s, fresh: false);
            var pos = ToWorld(s.Position);
            var rot = new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W);
            if (car.rb != null && car.rb.isKinematic)
            {
                // Drawn between fixed steps from its first move; the game turns interpolation on
                // only once its position monitor sees the car moving.
                if (car.rb.interpolation != RigidbodyInterpolation.Interpolate)
                {
                    car.rb.interpolation = RigidbodyInterpolation.Interpolate;
                }
                car.rb.MovePosition(pos);
                car.rb.MoveRotation(rot);
            }
            else
            {
                car.transform.SetPositionAndRotation(pos, rot);
            }
            foreach (var b in car.Bogies)
            {
                if (!b.HasDerailed)
                {
                    b.ResetBogiesToStartPosition();
                }
            }
        }

        /// <summary>Puts each bogie's traveller on the owner's track and span; true if both are on track.</summary>
        private bool SetTravellers(TrainCar car, CarState s, bool fresh)
        {
            bool onTrack = true;
            foreach (var (b, bs) in new[] { (car.RearBogie, s.Rear), (car.FrontBogie, s.Front) })
            {
                if (bs.Derailed || b.HasDerailed || bs.Track >= Tracks.Length)
                {
                    onTrack = false;
                    continue;
                }
                var track = Tracks[bs.Track];
                bool newTrack = fresh || b.track != track || b.traveller == null || Math.Sign(b.TrackDirectionSign) != bs.Direction;
                double length = track.GetKinkedPointSet().span;
                double? span = BogieState.FollowerSpan(bs.Span, length, newTrack);
                double overshoot = BogieState.Overshoot(bs.Span, length);
                if (overshoot > 0)
                {
                    pastTrackEnd.Count(overshoot);
                }
                else
                {
                    pastTrackEnd.Pass();
                }
                if (span == null)
                {
                    // Extrapolated past the end of its track: stays put until a snapshot names the next one.
                    continue;
                }
                if (newTrack)
                {
                    b.SetTrack(track, span.Value, bs.Direction);
                }
                else
                {
                    b.traveller.MoveToSpan(span.Value);
                    // As the game's own traveller update does: the bogie's FixedUpdate measures its
                    // motion against these, and stale ones moved a follower's span a point
                    // spacing (0.5 m) off its owner's (items-8).
                    var points = b.traveller.pointSet.points;
                    b.point1 = b.traveller.curPoint;
                    b.point2 = points[Math.Min(b.traveller.curPoint.index + 1, points.Length - 1)];
                }
            }
            if (pastTrackEnd.Due(Time.realtimeSinceStartup, out int past, out int placed, out double furthest))
            {
                log.Info($"followers: {past} of {placed} bogie spans ran past a track end in the last {PastTrackEndReport:0} s (up to {furthest:0.00} m); "
                    + "each kept its place until the next snapshot");
            }
            return onTrack;
        }

        /// <summary>Seconds between log lines on follower spans past a track end.</summary>
        private const double PastTrackEndReport = 60;

        private readonly Tally pastTrackEnd = new Tally(PastTrackEndReport);

        public bool ApplyFollower(CarState s)
        {
            if (!TryGetCar(s.NetId, out var car) || IsSimulated(s.NetId))
            {
                return false;
            }
            followerVelocity[s.NetId] = new Vector3(s.Velocity.X, s.Velocity.Y, s.Velocity.Z);
            // Damage first: a sample that rerails the car (or comes during its rerail) still carries
            // the owner's health, and the car may settle on it.
            FollowDamage(car, s);
            if (car.IsTeleporting)
            {
                // Rerailing here (the game's coroutine): it places the car itself, near enough; the
                // owner's place is set after.
                return false;
            }
            bool derailed = s.Rear.Derailed && s.Front.Derailed;
            if (derailed && !car.derailed)
            {
                log.Info($"car {s.NetId} derailed on its owner; derailing it here");
                applyingOwnerDerail = true;
                try
                {
                    car.Derail();
                }
                finally
                {
                    applyingOwnerDerail = false;
                }
                SetKinematic(car, true);
            }
            else if (!derailed && car.derailed && RerailAsOwner(car, s))
            {
                return false;
            }
            Place(car, s);
            FollowBrakes(car, s);
            return true;
        }

        /// <summary>Starts the game's rerail, done a physics step later, where the owner's car stands.</summary>
        private bool RerailAsOwner(TrainCar car, CarState s)
        {
            var onTrack = !s.Front.Derailed ? s.Front : s.Rear;
            if (onTrack.Track >= Tracks.Length)
            {
                return false;
            }
            log.Info($"car {s.NetId} rerailed on its owner; rerailing it here");
            var rot = new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W);
            car.Rerail(Tracks[onTrack.Track], ToWorld(s.Position), rot * Vector3.forward);
            GameRadio.OwnerRerailed(s.NetId);
            return true;
        }

        public void HoldFollower(CarState s)
        {
            if (TryGetCar(s.NetId, out var car) && !IsSimulated(s.NetId) && !car.IsTeleporting)
            {
                FollowDamage(car, s);
                FollowBrakes(car, s);
            }
        }

        private static void FollowBrakes(TrainCar car, CarState s)
        {
            var brakes = car.brakeSystem;
            if (brakes != null)
            {
                // The brake simulation runs on every machine from the replicated controls; the
                // owner's pressures keep a follower's gauges from drifting.
                if (brakes.brakeset != null)
                {
                    brakes.brakeset.pipePressure = s.BrakePipe;
                }
                brakes.ForceCylinderPressure(s.BrakeCylinder);
                brakes.SetMainReservoirPressure(s.MainReservoir);
                SetBrakeHeat(brakes, s, s.Rear.Derailed && s.Front.Derailed);
            }
        }

        /// <summary>
        /// The owner's brake temperature, and the speed this machine's brake simulation heats them by
        /// between snapshots. The game measures that speed only on a dynamic bogie, so a car released
        /// on the move kept its last one here: its brakes went on heating at every application, even
        /// parked, and the next owner went on from that (#291).
        /// </summary>
        private static void SetBrakeHeat(DV.Simulation.Brake.BrakeSystem brakes, CarState s, bool derailed)
        {
            float speed = Mathf.Abs(s.Speed);
            brakes.heatController.currentAbsSpeed = derailed || speed < SnapshotBuffer.RestSpeed ? 0 : speed;
            // 0: a checkpoint or spawn from before the temperature was known. The next brake step
            // works out the fade and the glow from it.
            if (s.BrakeTemperature > 0)
            {
                brakes.heatController.temperature = s.BrakeTemperature;
            }
        }

        /// <summary>Largest distance from a bogie to its track point, in meters (NaN if off track).</summary>
        private static float BogieOffset(TrainCar car)
        {
            float worst = 0;
            foreach (var b in car.Bogies)
            {
                if (b.HasDerailed || b.traveller == null)
                {
                    return float.NaN;
                }
                worst = Mathf.Max(worst, Vector3.Distance(b.transform.position, (Vector3)b.traveller.worldPosition + WorldMover.currentMove));
            }
            return worst;
        }

        /// <summary>
        /// Takes over a car: the body to the handed-off pose, bogies at rest under it and on their
        /// tracks, then the body settled so the bogies sit on their track points (as the game's
        /// <c>TrainCar.SetTrack</c>); woken, stress reset, dynamic, at the handed-off speed.
        /// </summary>
        /// <summary>
        /// The owner's damage on this game's copy: the body, and the rest (wheels, engine, traction
        /// motors), which the car's DamageController writes into its health ports every frame, so
        /// its gauges, lamps and the repair price follow the owner's game.
        /// </summary>
        private static void FollowDamage(TrainCar car, CarState s)
        {
            if (car.CarDamage != null && (Mathf.Abs(car.CarDamage.currentHealth - s.BodyHealth) > 0.01f
                || s.BodyHealth != car.CarDamage.currentHealth && (s.BodyHealth >= car.CarDamage.maxHealth || s.BodyHealth <= 0)))
            {
                car.CarDamage.SetHealth(s.BodyHealth);
            }
            var damage = car.GetComponent<DV.Damage.DamageController>();
            if (damage != null)
            {
                FollowHealth(damage.wheels, s.WheelsHealth);
                FollowHealth(damage.mechanicalPT, s.MechanicalHealth);
                FollowHealth(damage.electricalPT, s.ElectricalHealth);
            }
        }

        /// <summary>
        /// A part to the owner's health: past a small deadband, and always to full health or none
        /// (a repair from 0.9997 must show as done).
        /// </summary>
        private static void FollowHealth(DV.Damage.TrainDamage part, float health)
        {
            if (part == null || health < 0)
            {
                return;
            }
            health = Mathf.Min(health, 1f);
            float now = part.HealthPercentage;
            if (Mathf.Abs(now - health) > 0.0005f || now != health && (health >= 1f || health <= 0f))
            {
                part.SetCurrentHealthPercentage(health);
            }
        }

        /// <summary>A car taken over is getting its state: what that moves (levers, cocks) is no player's input.</summary>
        public bool Restoring { get; private set; }

        public void ApplyHandoff(CarState s)
        {
            Restoring = true;
            try
            {
                Resume(s);
            }
            finally
            {
                Restoring = false;
            }
        }

        private void Resume(CarState s)
        {
            if (!TryGetCar(s.NetId, out var car))
            {
                return;
            }
            bool derailed = s.Rear.Derailed && s.Front.Derailed;
            if (derailed && !car.derailed)
            {
                // It came off after the last state its owner's followers were shown.
                applyingOwnerDerail = true;
                try
                {
                    car.Derail();
                }
                finally
                {
                    applyingOwnerDerail = false;
                }
            }
            else if (!derailed && car.derailed && !car.IsTeleporting)
            {
                // Rerailed after the last state its owner's followers were shown. Before this game
                // simulates it: the uncoupling in it is the owner's.
                RerailAsOwner(car, s);
            }
            float before = BogieOffset(car);
            var rot = new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W);
            car.transform.SetPositionAndRotation(ToWorld(s.Position), rot);
            foreach (var b in car.Bogies)
            {
                if (!b.HasDerailed)
                {
                    b.ResetBogiesToStartPosition();
                }
            }
            if (!derailed && SetTravellers(car, s, fresh: true))
            {
                var rear = car.RearBogie;
                var front = car.FrontBogie;
                var mid = Vector3.Lerp(rear.transform.position, front.transform.position, 0.5f);
                var r = (Vector3)rear.traveller.worldPosition + WorldMover.currentMove;
                var f = (Vector3)front.traveller.worldPosition + WorldMover.currentMove;
                car.transform.position += Vector3.Lerp(r, f, 0.5f) - mid;
                var forward = f - r;
                if (Vector3.Dot(forward, car.transform.forward) < 0)
                {
                    forward = -forward;
                }
                car.transform.rotation = Quaternion.LookRotation(forward, car.transform.up);
            }
            Physics.SyncTransforms();
            if (car.rb != null)
            {
                car.rb.position = car.transform.position;
                car.rb.rotation = car.transform.rotation;
            }
            foreach (var b in car.Bogies)
            {
                if (b.rb != null)
                {
                    b.rb.position = b.transform.position;
                    b.rb.rotation = b.transform.rotation;
                }
            }
            float after = BogieOffset(car);
            car.ForceOptimizationState(sleep: false);
            if (car.stress != null)
            {
                car.stress.ResetTrainStress();
                car.stress.DisableStressCheckForTwoSeconds();
            }
            SetKinematic(car, false);
            simulated[s.NetId] = true;
            if (car.rb != null)
            {
                // A derailed car slides whichever way it was going, not along its frame.
                car.rb.velocity = derailed ? new Vector3(s.Velocity.X, s.Velocity.Y, s.Velocity.Z) : car.transform.forward * s.Speed;
                car.rb.angularVelocity = Vector3.zero;
            }
            foreach (var b in car.Bogies)
            {
                if (b.rb != null)
                {
                    b.rb.velocity = derailed ? new Vector3(s.Velocity.X, s.Velocity.Y, s.Velocity.Z) : b.transform.forward * s.Speed;
                    b.rb.angularVelocity = Vector3.zero;
                }
            }
            if (!string.IsNullOrEmpty(s.SimState))
            {
                try
                {
                    car.GetComponent<SimCarStateSave>()?.SetStateSaveData(JObject.Parse(s.SimState));
                }
                catch (Exception e)
                {
                    log.Warn($"car {s.NetId}: simulation state not applied: {e.Message}");
                }
            }
            if (s.EngineState != null && !GameEngineState.Restore(car, s.EngineState))
            {
                log.Warn($"car {s.NetId}: the running engine's state is of another build of it; it goes on from the game's saved state");
            }
            // After the simulation's own damage: a grant without its owner's release has an older
            // simulation (the checkpoint) under the newest snapshot's damage, which stands.
            FollowDamage(car, s);
            if (car.brakeSystem != null)
            {
                // A follower's reservoirs were never stepped from the owner's: the owner's own (as the
                // game's save keeps them), so a brake applied or charging continues as it was. A state
                // that is not whole (this game resuming after a stall) leaves them, and a handbrake
                // turned since, as they are.
                if (s.Complete)
                {
                    car.brakeSystem.SetHandbrakePosition(s.Handbrake);
                    car.brakeSystem.SetAuxReservoirPressure(s.AuxReservoir);
                    car.brakeSystem.SetControlReservoirPressure(s.ControlReservoir);
                }
                car.brakeSystem.SetMainReservoirPressure(s.MainReservoir);
                car.brakeSystem.ForceCylinderPressure(s.BrakeCylinder);
                if (car.brakeSystem.brakeset != null)
                {
                    car.brakeSystem.brakeset.pipePressure = s.BrakePipe;
                }
                SetBrakeHeat(car.brakeSystem, s, car.derailed);
            }
            handoffWatch[s.NetId] = (Time.realtimeSinceStartup + 3, 0);
            log.Info($"handoff car {s.NetId}: bogie-to-track offset {before:0.000} m before, {after:0.000} m after; speed {s.Speed:0.00} m/s; brake pipe {s.BrakePipe:0.000} bar (frame {Time.frameCount})");
        }

        public SpawnedCar Describe(uint id)
        {
            var car = byId[id];
            var logic = car.logicCar;
            return new SpawnedCar
            {
                Livery = car.carLivery.id, GameId = car.ID, Guid = car.CarGUID, State = Capture(id, false),
                Cargo = logic != null ? (int)logic.CurrentCargoTypeInCar : 0, CargoAmount = logic != null ? logic.LoadedCargoAmount : 0,
            };
        }

        public void Spawn(SpawnedCar c)
        {
            var own = string.IsNullOrEmpty(c.Guid) ? null : SingletonBehaviour<TrainCarRegistry>.Instance?.GetTrainCarByCarGuid(c.Guid);
            if (own != null && !ids.ContainsKey(own))
            {
                // This machine loaded the host's save: its copy of the car takes the host's NetId.
                Register(c.State.NetId, own);
                ApplyCargo(c.State.NetId, c.Cargo, c.CargoAmount);
                return;
            }
            if (own != null)
            {
                log.Warn($"car {c.State.NetId}: GUID {c.Guid} is already car {ids[own]} here");
                return;
            }
            var livery = DV.Globals.G.Types.Liveries.FirstOrDefault(l => l.id == c.Livery);
            if (livery == null)
            {
                log.Warn($"car {c.State.NetId}: unknown livery {c.Livery}");
                return;
            }
            var s = c.State;
            var tracks = Tracks;
            RailTrack TrackOf(BogieState b) => b.Derailed || b.Track >= tracks.Length ? null : tracks[b.Track];
            TrainCar car;
            spawning = true;
            try
            {
                car = SingletonBehaviour<CarSpawner>.Instance.SpawnLoadedCar(livery.prefab, c.GameId, c.Guid, false, false, ToWorld(s.Position),
                    new Quaternion(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W),
                    s.Rear.Derailed, TrackOf(s.Rear), s.Rear.Span, s.Front.Derailed, TrackOf(s.Front), s.Front.Span);
            }
            finally
            {
                spawning = false;
            }
            if (car == null)
            {
                log.Warn($"car {s.NetId}: spawn failed");
                return;
            }
            car.preventAutoCouple = true;
            Register(s.NetId, car);
            ApplyCargo(s.NetId, c.Cargo, c.CargoAmount);
            SpawnedNew.Add(s.NetId);
            log.Info($"spawned car {s.NetId} ({c.Livery}, {c.GameId})");
        }

        public void Delete(uint id)
        {
            if (!TryGetCar(id, out var car))
            {
                Unregister(id);
                return;
            }
            Unregister(id);
            deleting = true;
            try
            {
                SingletonBehaviour<CarSpawner>.Instance.DeleteCar(car);
            }
            finally
            {
                deleting = false;
            }
            log.Info($"deleted car {id} ({car.ID}) as the host did");
        }

        /// <summary>The session itself is spawning a car the host listed.</summary>
        public static bool spawning;

        /// <summary>The session itself is deleting cars (the host's word, or the join's cleanup); the game's delete hooks stand aside.</summary>
        public static bool deleting;

        public int DeleteUnregistered()
        {
            var extra = GameCars().Where(c => !ids.ContainsKey(c)).ToList();
            if (extra.Count > 0)
            {
                deleting = true;
                try
                {
                    SingletonBehaviour<CarSpawner>.Instance.DeleteTrainCars(extra, forceInstantDestroy: true);
                }
                finally
                {
                    deleting = false;
                }
                log.Info($"removed this machine's own cars the host does not have: {string.Join(", ", extra.Select(c => c.ID))}");
            }
            return extra.Count;
        }

        public bool ChangedAtRest(uint id, CarState sent)
        {
            if (!TryGetCar(id, out var car))
            {
                return false;
            }
            var brakes = car.brakeSystem;
            if (brakes != null
                && (Mathf.Abs(brakes.brakePipePressure - sent.BrakePipe) >= RestPressureChange
                    || Mathf.Abs(brakes.brakeCylinderPressure - sent.BrakeCylinder) >= RestPressureChange
                    || Mathf.Abs(brakes.mainReservoirPressure - sent.MainReservoir) >= RestPressureChange
                    || Mathf.Abs(brakes.handbrakePosition - sent.Handbrake) >= 0.005f
                    || Mathf.Abs(brakes.heatController.temperature - sent.BrakeTemperature) >= SnapshotBuffer.RestTemperature))
            {
                return true;
            }
            return car.CarDamage != null && car.CarDamage.currentHealth != sent.BodyHealth;
        }

        /// <summary>A parked car's brake pressure that moved this far (bar) is sent at once: a needle's width.</summary>
        private const float RestPressureChange = 0.02f;

        public bool IsMoving(uint id)
        {
            if (!TryGetCar(id, out var car) || car.rb == null)
            {
                return false;
            }
            return car.rb.velocity.sqrMagnitude > 1e-4f || car.rb.angularVelocity.sqrMagnitude > 1e-4f;
        }

        public bool TryCouple(CouplerRef a, bool viaChain, out CouplerRef b)
        {
            b = default;
            if (!TryGetCar(a.Car, out var car) || !IsSimulated(a.Car))
            {
                return false;
            }
            var c = a.Front ? car.frontCoupler : car.rearCoupler;
            var other = c.GetFirstCouplerInRange();
            var otherRef = Ref(other);
            if (other == null || !otherRef.HasValue)
            {
                return false;
            }
            if (!IsSimulated(otherRef.Value.Car))
            {
                log.Warn($"couple {a}-{otherRef.Value} refused: {otherRef.Value.Car} is simulated on another machine");
                return false;
            }
            b = otherRef.Value;
            bool ok = c.CoupleTo(other, playAudio: true, viaChainInteraction: viaChain) != null;
            if (ok && viaChain)
            {
                ShowChain(c);
                ShowChain(other);
            }
            return ok;
        }

        public bool TryUncouple(CouplerRef a, bool viaChain, out CouplerRef b)
        {
            b = default;
            if (!TryGetCar(a.Car, out var car) || !IsSimulated(a.Car))
            {
                return false;
            }
            var c = a.Front ? car.frontCoupler : car.rearCoupler;
            var other = Ref(c.coupledTo);
            if (!other.HasValue)
            {
                return false;
            }
            b = other.Value;
            var partner = c.coupledTo;
            c.Uncouple(playAudio: true, calledOnOtherCoupler: false, dueToBrokenCouple: false, viaChainInteraction: viaChain);
            if (viaChain)
            {
                ShowChain(c);
                ShowChain(partner);
            }
            return true;
        }

        /// <summary>
        /// A topology from another machine is being applied here: what the game (or a coupler mod)
        /// does to a followed car's hoses and cocks as a consequence is not a player's input; its
        /// owner did the same.
        /// </summary>
        public bool ApplyingTopology { get; private set; }

        public void ApplyTopology(TopologyAction action, CouplerRef a, CouplerRef b)
        {
            ApplyingTopology = true;
            try
            {
                ApplyTopologyHere(action, a, b);
            }
            finally
            {
                ApplyingTopology = false;
            }
        }

        private void ApplyTopologyHere(TopologyAction action, CouplerRef a, CouplerRef b)
        {
            if (!TryGetCar(a.Car, out var ca) || !TryGetCar(b.Car, out var cb))
            {
                log.Warn($"{action} {a}-{b}: car missing here");
                return;
            }
            var x = a.Front ? ca.frontCoupler : ca.rearCoupler;
            var y = b.Front ? cb.frontCoupler : cb.rearCoupler;
            if (action.IsCouple())
            {
                if (x.coupledTo == y)
                {
                    return;
                }
                if (x.CoupleTo(y, playAudio: true, viaChainInteraction: action.ViaChain()) == null)
                {
                    log.Warn($"couple {a}-{b} did not apply here");
                }
                else if (action.ViaChain())
                {
                    ShowChain(x);
                    ShowChain(y);
                }
            }
            else if (x.coupledTo == y)
            {
                x.Uncouple(playAudio: true, calledOnOtherCoupler: false, dueToBrokenCouple: action == TopologyAction.Break, viaChainInteraction: action.ViaChain());
                if (action.ViaChain())
                {
                    ShowChain(x);
                    ShowChain(y);
                }
            }
        }

        /// <summary>
        /// A chain couple made elsewhere does not move this machine's chain (the chain only hears
        /// couples it did not make itself): turning its object off and on makes it take its place
        /// from the coupler's state, as the game's own visibility optimizer does.
        /// </summary>
        private static void ShowChain(Coupler c)
        {
            var chain = c.ChainScript != null ? c.ChainScript.gameObject : null;
            if (chain != null && chain.activeSelf)
            {
                chain.SetActive(false);
                chain.SetActive(true);
            }
        }

        /// <summary>Test driving: holds a simulated car at a speed along its forward axis (m/s).</summary>
        public void SetDrive(uint id, float? speed)
        {
            if (speed.HasValue)
            {
                drive[id] = speed.Value;
            }
            else
            {
                drive.Remove(id);
            }
        }

        public void FixedStep(float dt)
        {
            if (handoffWatch.Count > 0)
            {
                foreach (var id in handoffWatch.Keys.ToList())
                {
                    var (until, max) = handoffWatch[id];
                    if (TryGetCar(id, out var watched) && watched.rb != null)
                    {
                        max = Mathf.Max(max, watched.rb.velocity.magnitude);
                    }
                    if (Time.realtimeSinceStartup > until)
                    {
                        handoffWatch.Remove(id);
                        log.Info($"handoff car {id}: top speed {max:0.00} m/s in the 3 s after");
                    }
                    else
                    {
                        handoffWatch[id] = (until, max);
                    }
                }
            }
            foreach (var kv in drive)
            {
                if (!TryGetCar(kv.Key, out var car) || !IsSimulated(kv.Key) || car.derailed || car.rb == null)
                {
                    continue;
                }
                float now = car.GetForwardSpeed();
                float next = now + Mathf.Clamp(kv.Value - now, -0.5f * dt, 0.5f * dt);
                var v = car.transform.forward * next;
                car.rb.velocity = v;
                foreach (var b in car.Bogies)
                {
                    if (b.rb != null && !b.HasDerailed)
                    {
                        b.rb.velocity = v;
                    }
                }
            }
        }
    }
}

namespace DvMp
{
    [HarmonyLib.HarmonyPatch(typeof(TrainCar), nameof(TrainCar.Derail))]
    internal static class FollowerCarDerail
    {
        // A bogie that loads derailed derails its car from its own Start (FollowerBogieDerail).
        private static bool Prefix(TrainCar __instance) =>
            (__instance != null && __instance.Bogies != null && __instance.Bogies.Any(b => b != null && !b.fullyInitialized))
            || !GameWorld.RefuseLocalDerail(__instance);
    }

    // A new guest car can be registered as a follower before Bogie.Start creates
    // its rigidbodies. Apply ownership at creation too, even for parked followers
    // that receive no more position samples. Rerailing uses the same setup path.
    [HarmonyLib.HarmonyPatch(typeof(Bogie), "SetupPhysics")]
    internal static class FollowerBogiePhysics
    {
        private static void Postfix(Bogie __instance)
        {
            var world = Runner.Instance?.World;
            if (world != null && __instance.rb != null && __instance.Car != null &&
                world.TryGetId(__instance.Car, out var id) && !world.IsSimulated(id))
            {
                __instance.rb.isKinematic = true;
            }
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(Bogie), nameof(Bogie.Derail))]
    internal static class FollowerBogieDerail
    {
        // A bogie that loads derailed derails in its own Start, before it is fully initialized:
        // that is the car's state as spawned (the owner's), not this machine's physics.
        private static bool Prefix(Bogie __instance) => !__instance.fullyInitialized || !GameWorld.RefuseLocalDerail(__instance.Car);
    }

    [HarmonyLib.HarmonyPatch(typeof(TrainCar), nameof(TrainCar.GetForwardSpeed))]
    internal static class FollowerForwardSpeed
    {
        private static bool Prefix(TrainCar __instance, ref float __result)
        {
            var world = SessionMenu.Live ? Runner.Instance?.World : null;
            if (world == null || !world.TryGetFollowerVelocity(__instance, out var velocity))
            {
                return true;
            }
            __result = __instance.transform.InverseTransformDirection(velocity).z;
            return false;
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(TrainCar), nameof(TrainCar.GetVelocity))]
    internal static class FollowerVelocity
    {
        private static bool Prefix(TrainCar __instance, ref Vector3 __result)
        {
            var world = SessionMenu.Live ? Runner.Instance?.World : null;
            if (world == null || !world.TryGetFollowerVelocity(__instance, out var velocity))
            {
                return true;
            }
            __result = velocity;
            return false;
        }
    }
}
