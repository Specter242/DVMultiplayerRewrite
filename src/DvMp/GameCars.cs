using System.Collections.Generic;
using System.Linq;
using DV;
using DV.ThingTypes;
using DV.Utils;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    public sealed class GameCars
    {
        /// <summary>A spawned car whose bogies never settle is announced anyway after this long (s).</summary>
        private const float SettleTimeout = 5f;

        private readonly GameWorld world;
        private readonly HostSession host;
        private readonly List<(TrainCar car, float since)> waiting = new List<(TrainCar, float)>();
        private CarSpawner spawner;

        private const float ShortLived = 5f;

        /// <summary>Each car spawned in the last <see cref="ShortLived"/> s: when, and the call stack that spawned it.</summary>
        private readonly Dictionary<TrainCar, (float at, string stack)> born = new Dictionary<TrainCar, (float, string)>();

        public GameCars(GameWorld world, HostSession host)
        {
            this.world = world;
            this.host = host;
        }

        public void Start()
        {
            spawner = SingletonBehaviour<CarSpawner>.Instance;
            spawner.CarSpawned += OnSpawned;
            spawner.CarAboutToBeDeleted += OnDeleting;
            var ids = new List<uint>();
            foreach (var car in GameWorld.GameCars())
            {
                if (world.TryGetId(car, out _))
                {
                    continue;
                }
                if (!GameWorld.Settled(car))
                {
                    waiting.Add((car, Time.realtimeSinceStartup));
                    continue;
                }
                var id = host.AllocateNetId();
                world.Register(id, car);
                ids.Add(id);
            }
            host.AnnounceSpawn(ids);
            Main.Log.Info($"cars: {ids.Count} networked, {waiting.Count} waiting for their tracks");
        }

        public void Stop()
        {
            if (spawner != null)
            {
                spawner.CarSpawned -= OnSpawned;
                spawner.CarAboutToBeDeleted -= OnDeleting;
                spawner = null;
            }
            waiting.Clear();
            born.Clear();
        }

        private void OnSpawned(TrainCar car)
        {
            waiting.Add((car, Time.realtimeSinceStartup));
            if (car != null)
            {
                // Skips this handler and the event's invoke; what is left starts at the spawner.
                born[car] = (Time.realtimeSinceStartup, new System.Diagnostics.StackTrace(2, false).ToString());
            }
        }

        private void OnDeleting(TrainCar car)
        {
            waiting.RemoveAll(w => w.car == car);
            if (car != null && born.TryGetValue(car, out var b))
            {
                born.Remove(car);
                var lived = Time.realtimeSinceStartup - b.at;
                if (lived < ShortLived)
                {
                    var frames = b.stack.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(40);
                    Main.Log.Warn($"car {car.ID} ({car.carLivery?.id}) deleted {lived:0.0} s after its spawn; spawned from:\n  {string.Join("\n  ", frames)}");
                }
            }
            if (world.TryGetId(car, out var id))
            {
                world.Unregister(id);
                host.AnnounceDelete(new[] { id });
            }
        }

        /// <summary>Announces spawned cars that have settled onto their tracks.</summary>
        public void Tick()
        {
            if (born.Count > 0)
            {
                var now = Time.realtimeSinceStartup;
                foreach (var old in born.Where(e => e.Key == null || now - e.Value.at >= ShortLived).Select(e => e.Key).ToList())
                {
                    born.Remove(old);
                }
            }
            if (waiting.Count == 0)
            {
                return;
            }
            var ready = new List<uint>();
            for (int i = waiting.Count - 1; i >= 0; i--)
            {
                var (car, since) = waiting[i];
                if (car == null || car.logicCar == null || world.TryGetId(car, out _))
                {
                    waiting.RemoveAt(i);
                    continue;
                }
                bool late = Time.realtimeSinceStartup - since > SettleTimeout;
                if (!GameWorld.Settled(car) && !late)
                {
                    continue;
                }
                if (late && !GameWorld.Settled(car))
                {
                    Main.Log.Warn($"car {car.ID}: bogies not on track after {SettleTimeout:0} s; announced as it is");
                }
                waiting.RemoveAt(i);
                var id = host.AllocateNetId();
                world.Register(id, car);
                ready.Add(id);
            }
            if (ready.Count > 0)
            {
                host.AnnounceSpawn(ready);
                Main.Log.Info($"cars spawned: [{string.Join(",", ready)}]");
            }
        }
    }

    public static class GuestCars
    {
        /// <summary>This world is a guest's: the host's save in guest mode, or a joined session.</summary>
        public static bool Active => GuestMode.Active || Runner.Instance?.Client != null;

        /// <summary>The world is going away (leaving to the menu, quitting): its cars go with it.</summary>
        public static bool WorldEnding => UnloadWatcher.isUnloading || quitting;

        private static bool quitting;

        static GuestCars()
        {
            Application.quitting += () => quitting = true;
        }

        public static void Refuse(string what)
        {
            Runner.Instance?.Notify($"{what} is up to the host in multiplayer.");
        }
    }

    /// <summary>
    /// A joined guest's safety net: a car the game spawns on its own (a path the patches below do
    /// not cover) is removed at once, since the host never heard of it.
    /// </summary>
    public sealed class GuestStrays
    {
        private readonly List<TrainCar> strays = new List<TrainCar>();
        private CarSpawner spawner;

        public void Start()
        {
            spawner = SingletonBehaviour<CarSpawner>.Instance;
            if (spawner != null)
            {
                spawner.CarSpawned += OnSpawned;
            }
        }

        public void Stop()
        {
            if (spawner != null)
            {
                spawner.CarSpawned -= OnSpawned;
                spawner = null;
            }
            strays.Clear();
        }

        private void OnSpawned(TrainCar car)
        {
            if (!GameWorld.spawning)
            {
                strays.Add(car);
            }
        }

        public void Tick(GameWorld world)
        {
            if (strays.Count == 0)
            {
                return;
            }
            var gone = strays.Where(c => c != null && c.logicCar != null && !world.TryGetId(c, out _)).ToList();
            strays.Clear();
            if (gone.Count == 0)
            {
                return;
            }
            Main.Log.Warn($"guest: the game spawned cars the host did not: {string.Join(", ", gone.Select(c => c.ID))}; removed");
            GameWorld.deleting = true;
            try
            {
                SingletonBehaviour<CarSpawner>.Instance.DeleteTrainCars(gone, forceInstantDestroy: true);
            }
            finally
            {
                GameWorld.deleting = false;
            }
        }
    }

    /// <summary>
    /// The game turns a derailed car's body kinematic only while its world cell is unloaded, and
    /// dynamic again when it loads: a follower's body stays kinematic, moved by its owner's state.
    /// </summary>
    [HarmonyPatch(typeof(DerailedTrainCarIsKinematicHandler), "UpdateIsKinematicDependingOnLoadedCells")]
    internal static class FollowerStaysKinematicWhenDerailed
    {
        private static bool Prefix(TrainCar ___train)
        {
            var world = Runner.Instance?.World;
            if (world == null || ___train == null || !world.TryGetId(___train, out var id) || world.IsSimulated(id))
            {
                return true;
            }
            if (___train.rb != null)
            {
                ___train.rb.isKinematic = true;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(StationProceduralJobsController), nameof(StationProceduralJobsController.TryToGenerateJobs))]
    internal static class GuestNoJobGeneration
    {
        // Job cars come from the host (jobs are step 3); a guest's generator would spawn its own.
        private static bool Prefix() => !GuestCars.Active;
    }

    /// <summary>
    /// Station and garage spawners: a guest's are off (the host's cars come to it), and the host's
    /// see the player nearest them, guests included. The game checks only its own player
    /// (<c>PlayerManager.PlayerTransform</c>); the transpiler gives each spawner's Update
    /// <see cref="SpawnerRange.Nearest"/> instead.
    /// </summary>
    [HarmonyPatch(typeof(StationLocoSpawner), "Update")]
    internal static class GuestNoStationLocos
    {
        private static bool Prefix() => !GuestCars.Active;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => SpawnerRange.SeeNearest(code);
    }

    [HarmonyPatch(typeof(GarageCarSpawner), "Update")]
    internal static class GuestNoGarageSpawns
    {
        private static bool Prefix() => !GuestCars.Active;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => SpawnerRange.SeeNearest(code);
    }

    /// <summary>The player a host's spawner sees: the host's own, or the nearest guest's avatar.</summary>
    internal static class SpawnerRange
    {
        private static readonly System.Reflection.MethodInfo PlayerTransform = AccessTools.PropertyGetter(typeof(PlayerManager), nameof(PlayerManager.PlayerTransform)) ?? throw new System.MissingMethodException("PlayerManager.PlayerTransform");
        private static readonly System.Reflection.MethodInfo NearestMethod = AccessTools.Method(typeof(SpawnerRange), nameof(Nearest));
        private static readonly AccessTools.FieldRef<StationLocoSpawner, GameObject> StationAnchor =
            AccessTools.FieldRefAccess<StationLocoSpawner, GameObject>("spawnTrackMiddleAnchor");

        /// <summary>Stands in for a guest's position; the spawner reads it at once.</summary>
        private static Transform probe;

        internal static IEnumerable<CodeInstruction> SeeNearest(IEnumerable<CodeInstruction> code)
        {
            int replaced = 0;
            foreach (var c in code)
            {
                if (c.Calls(PlayerTransform))
                {
                    replaced++;
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0).MoveLabelsFrom(c);
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, NearestMethod);
                    continue;
                }
                yield return c;
            }
            if (replaced != 1)
            {
                Main.Log.Warn($"spawner range: {replaced} player reads replaced, expected 1");
            }
        }

        /// <summary>The host's own player transform, or a probe at the guest nearer the spawner.</summary>
        public static Transform Nearest(MonoBehaviour spawner)
        {
            var own = PlayerManager.PlayerTransform;
            var runner = Runner.Instance;
            if (own == null || runner?.Host == null)
            {
                return own;
            }
            GameObject anchor = spawner is StationLocoSpawner station ? StationAnchor(station)
                : spawner is GarageCarSpawner garage ? garage.locoSpawnPoint : null;
            if (anchor == null)
            {
                return own;
            }
            var at = anchor.transform.position;
            float best = (own.position - at).sqrMagnitude;
            Vector3? nearer = null;
            foreach (var eye in runner.Players.AvatarEyes())
            {
                float d = (eye - at).sqrMagnitude;
                if (d < best)
                {
                    best = d;
                    nearer = eye;
                }
            }
            if (nearer == null)
            {
                return own;
            }
            if (probe == null)
            {
                var go = new GameObject("DvMp.SpawnerProbe");
                Object.DontDestroyOnLoad(go);
                probe = go.transform;
            }
            probe.position = nearer.Value;
            return probe;
        }
    }

    [HarmonyPatch(typeof(UnusedTrainCarDeleter), nameof(UnusedTrainCarDeleter.MarkForDelete), typeof(DV.Logic.Job.Car))]
    internal static class GuestNoUnusedMark
    {
        private static bool Prefix() => !GuestCars.Active;
    }

    [HarmonyPatch(typeof(UnusedTrainCarDeleter), nameof(UnusedTrainCarDeleter.MarkForDelete), typeof(List<DV.Logic.Job.Car>))]
    internal static class GuestNoUnusedMarks
    {
        private static bool Prefix() => !GuestCars.Active;
    }

    [HarmonyPatch(typeof(UnusedTrainCarDeleter), nameof(UnusedTrainCarDeleter.InstantConditionalDeleteOfUnusedCars))]
    internal static class GuestNoInstantUnusedDelete
    {
        private static bool Prefix() => !GuestCars.Active;
    }

    [HarmonyPatch(typeof(UnusedTrainCarDeleter), nameof(UnusedTrainCarDeleter.ForceDeleteAllUnusedTrainCars))]
    internal static class GuestNoForcedUnusedDelete
    {
        private static bool Prefix() => !GuestCars.Active;
    }

    /// <summary>The host keeps a car near any player, not only near the host's own (the game checks one player).</summary>
    [HarmonyPatch(typeof(UnusedTrainCarDeleter), "AreDeleteConditionsFulfilled")]
    internal static class HostKeepsCarsNearGuests
    {
        private static void Postfix(TrainCar trainCar, ref bool __result)
        {
            var runner = Runner.Instance;
            if (!__result)
            {
                return;
            }
            // A guest's deleter still checks the cars it marked before the session began (drive-1:
            // the guest's teleport took it out of range of L-032); only the host deletes.
            if (GuestCars.Active)
            {
                __result = false;
                return;
            }
            if (runner?.Host == null)
            {
                return;
            }
            if (runner.World.TryGetId(trainCar, out var id) && runner.Host.Authority.OwnerOf(id) != HostSession.HostId)
            {
                __result = false;
                return;
            }
            float limit = CarTypes.IsAnyLocomotiveOrTender(trainCar.carLivery) ? 4000f : trainCar.playerSpawnedCar ? 3000f : 600f;
            foreach (var eye in runner.Players.AvatarEyes())
            {
                if ((trainCar.transform.position - eye).sqrMagnitude <= limit * limit)
                {
                    __result = false;
                    return;
                }
            }
        }
    }

    internal static class GuestDeletes
    {
        internal static bool HostDecides => GuestCars.Active && SessionMenu.Live && !GameWorld.deleting && !GuestCars.WorldEnding;
    }

    [HarmonyPatch(typeof(CarSpawner), nameof(CarSpawner.DeleteCar))]
    internal static class GuestDeleteOnlyByHost
    {
        private static bool Prefix(TrainCar trainCar)
        {
            if (!GuestDeletes.HostDecides || !Runner.Instance.World.TryGetId(trainCar, out var id))
            {
                return true;
            }
            Main.Log.Warn($"guest: the game tried to delete networked car {id} ({trainCar.ID}); kept");
            return false;
        }
    }

    [HarmonyPatch(typeof(CarSpawner), nameof(CarSpawner.DeleteTrainCars))]
    internal static class GuestDeleteListOnlyByHost
    {
        private static void Prefix(ref List<TrainCar> trainCarsToDelete)
        {
            if (!GuestDeletes.HostDecides || trainCarsToDelete == null)
            {
                return;
            }
            var world = Runner.Instance.World;
            var kept = trainCarsToDelete.Where(c => c != null && world.TryGetId(c, out _)).ToList();
            if (kept.Count > 0)
            {
                Main.Log.Warn($"guest: the game tried to delete networked cars {string.Join(", ", kept.Select(c => c.ID))}; kept");
                trainCarsToDelete = trainCarsToDelete.Except(kept).ToList();
            }
        }
    }
}
