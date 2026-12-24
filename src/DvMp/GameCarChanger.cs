using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using DvMp.Core.Net;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    public static class GameCarChanger
    {
        public const string ModId = "DVCarChanger";
        public const string Key = "DvMp.carchanger";
        public const string Channel = "DvMp.carchanger";

        private static bool installed;
        private static bool unavailable;
        private static Type appliedType;
        private static FieldInfo configField;
        private static FieldInfo idField;
        private static MethodInfo tryGetConfig;
        private static MethodInfo addChange;
        private static MethodInfo canCombine;

        private static LocalReplica local;
        private static HostSession host;
        private static GameWorld world;

        /// <summary>Changes made here by DvMp itself, never reported.</summary>
        private static int applying;

        /// <summary>Car Changer is setting up a spawned car by itself (not a player's change).</summary>
        private static int setup;

        /// <summary>Components going away not by a player's hand (DvMp's, a deleted car's); their OnDestroy comes later.</summary>
        private static readonly HashSet<Component> ourRemovals = new HashSet<Component>();

        /// <summary>Components the radio removed (their OnDestroy comes later).</summary>
        private static readonly HashSet<Component> radioRemovals = new HashSet<Component>();

        /// <summary>Cars whose changes moved here: true when a player here moved them.</summary>
        private static readonly Dictionary<TrainCar, bool> dirty = new Dictionary<TrainCar, bool>();

        /// <summary>
        /// The frame a car's changes last moved. A car is reported once they have stood still for
        /// <see cref="SettleFrames"/>: Car Changer's radio removes a change and adds the next a frame
        /// later, and the host must not get the empty list in between.
        /// </summary>
        private static readonly Dictionary<TrainCar, int> movedAt = new Dictionary<TrainCar, int>();

        private const int SettleFrames = 2;

        /// <summary>
        /// Lists to finish once this frame's removals are gone: a removed change puts the car back
        /// to its default only at the end of the frame (its OnDestroy), which would undo a change
        /// added in the same frame. Car Changer's radio waits a frame the same way.
        /// </summary>
        private static readonly Dictionary<TrainCar, Deferral> deferred = new Dictionary<TrainCar, Deferral>();

        private sealed class Deferral
        {
            public List<string> Want;
            public int Frame;
            public uint Id;
        }

        public static bool Active => installed;

        public static void Attach(LocalReplica session, HostSession hostSession, GameWorld gameWorld)
        {
            if (!Install())
            {
                return;
            }
            if (world != null)
            {
                world.CarRegistered -= OnCarRegistered;
            }
            local = session;
            host = hostSession;
            world = gameWorld;
            dirty.Clear();
            movedAt.Clear();
            deferred.Clear();
            world.CarRegistered += OnCarRegistered;
            local.Mods.CarChanged += (car, key, by) =>
            {
                // The host's key: the host refuses it from anyone else (HostSession.HostKeyPrefix).
                if (key == Key && by == HostSession.HostId && local == session && world.TryGetCar(car, out var c))
                {
                    Reconcile(c, Wanted(car));
                }
            };
            host?.ModServer.Register(Channel, OnRequest);
            // The host refused part of this player's change: back to the host's list.
            local.ModClient.Register(Channel, (player, payload) =>
            {
                uint refusedId = new NetReader(payload).UInt();
                if (player == HostSession.HostId && host == null && world.TryGetCar(refusedId, out var c))
                {
                    Reconcile(c, Wanted(refusedId));
                }
            });
            if (host != null)
            {
                // Hosting: what the host's cars carry now is everyone's (published once each is networked).
                foreach (var kv in world.Cars.ToList())
                {
                    if (kv.Value != null && Applied(kv.Value).Count > 0)
                    {
                        MarkDirty(kv.Value, false);
                    }
                }
            }
        }

        private static bool Install()
        {
            if (installed || unavailable)
            {
                return installed;
            }
            var mod = UnityModManagerNet.UnityModManager.FindMod(ModId);
            if (mod == null || !mod.Active)
            {
                return false; // looked for again at the next session
            }
            try
            {
                appliedType = AccessTools.TypeByName("CarChanger.Game.Components.AppliedChange");
                var configType = AccessTools.TypeByName("CarChanger.Common.ModelConfig");
                var managerType = AccessTools.TypeByName("CarChanger.Game.ChangeManager");
                var radioType = AccessTools.TypeByName("CarChanger.Game.CommsRadioCarChanger");
                var spawnType = AccessTools.TypeByName("CarChanger.Game.Patches.CarSpawnerPatches");
                configField = AccessTools.Field(appliedType, "Config");
                idField = AccessTools.Field(configType, "ModificationId");
                tryGetConfig = AccessTools.Method(managerType, "TryGetConfig");
                addChange = AccessTools.Method(appliedType, "AddChange");
                canCombine = AccessTools.Method(configType, "CanCombine", new[] { configType, configType });
                var onDestroy = AccessTools.Method(appliedType, "OnDestroy");
                var unapply = AccessTools.Method(radioType, "UnapplyChange");
                var initialSetup = AccessTools.Method(spawnType, "DoInitialSetup");
                var despawn = AccessTools.Method(spawnType, "DespawnSequence");
                if (new object[] { configField, idField, tryGetConfig, addChange, canCombine, onDestroy, unapply, initialSetup, despawn }.Any(m => m == null))
                {
                    throw new MissingMemberException("Car Changer's members are not the expected ones (another version?)");
                }
                var harmony = new Harmony("DvMp.carchanger");
                var self = typeof(GameCarChanger);
                harmony.Patch(addChange, postfix: new HarmonyMethod(self, nameof(AddChangePostfix)));
                harmony.Patch(onDestroy, prefix: new HarmonyMethod(self, nameof(OnDestroyPrefix)));
                harmony.Patch(unapply, prefix: new HarmonyMethod(self, nameof(UnapplyPrefix)));
                harmony.Patch(initialSetup, prefix: new HarmonyMethod(self, nameof(SetupPrefix)), finalizer: new HarmonyMethod(self, nameof(SetupFinalizer)));
                harmony.Patch(despawn, prefix: new HarmonyMethod(self, nameof(DespawnPrefix)));
                installed = true;
                Main.Log.Info($"Car Changer {mod.Info.Version}: its changes are synced in sessions");
            }
            catch (Exception e)
            {
                unavailable = true;
                Main.Log.Warn($"Car Changer found but not synced in sessions: {e.GetBaseException().Message}");
            }
            return installed;
        }

        private static string IdOf(Component change)
        {
            var config = configField.GetValue(change);
            return config == null ? null : idField.GetValue(config) as string;
        }

        /// <summary>The changes a car carries here, sorted (without the ones going away).</summary>
        private static List<string> Applied(TrainCar car) => car.GetComponents(appliedType)
            .Where(c => c != null && !ourRemovals.Contains(c) && !radioRemovals.Contains(c))
            .Select(IdOf).Where(id => !string.IsNullOrEmpty(id))
            .Distinct().OrderBy(id => id, StringComparer.Ordinal).ToList();

        /// <summary>The host's list for a car (none when it has published none).</summary>
        private static List<string> Wanted(uint id) => local != null && local.Mods.TryGetCar(id, Key, out var value) ? Decode(value) : new List<string>();

        private static List<string> Decode(byte[] value) => Encoding.UTF8.GetString(value)
            .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();

        private static byte[] Encode(List<string> ids) => Encoding.UTF8.GetBytes(string.Join("\n", ids));

        /// <summary>Makes a car carry exactly <paramref name="want"/>; changes this game lacks are logged and skipped.</summary>
        private static void Reconcile(TrainCar car, List<string> want)
        {
            if (car == null || car.logicCar == null)
            {
                return;
            }
            deferred.Remove(car); // a newer list replaces one waiting for its removals
            var have = Applied(car);
            if (have.SequenceEqual(want))
            {
                return;
            }
            applying++;
            try
            {
                bool removed = false;
                foreach (var c in car.GetComponents(appliedType))
                {
                    string id = IdOf(c);
                    if (!ourRemovals.Contains(c) && !radioRemovals.Contains(c) && (id == null || !want.Contains(id)))
                    {
                        ourRemovals.Add(c);
                        UnityEngine.Object.Destroy(c);
                        removed = true;
                    }
                }
                if (removed && want.Any(id => !have.Contains(id)) && world.TryGetId(car, out var carId))
                {
                    deferred[car] = new Deferral { Want = want, Frame = Time.frameCount, Id = carId };
                    return;
                }
                foreach (var id in want.Where(id => !have.Contains(id)))
                {
                    var config = ConfigFor(car, id);
                    if (config == null)
                    {
                        Main.Log.Warn($"Car Changer: {car.ID} carries {id} on the host, which this game does not have");
                        continue;
                    }
                    addChange.Invoke(null, new[] { car, config });
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"Car Changer: putting {car.ID} to [{string.Join(", ", want)}] failed: {e.GetBaseException().Message}");
            }
            finally
            {
                applying--;
            }
        }

        private static object ConfigFor(TrainCar car, string id)
        {
            var args = new object[] { car.carLivery, id, null };
            return (bool)tryGetConfig.Invoke(null, args) ? args[2] : null;
        }

        private static List<string> Combinable(TrainCar car, IEnumerable<string> ids)
        {
            var kept = new List<string>();
            var configs = new List<object>();
            foreach (var id in ids)
            {
                var config = ConfigFor(car, id);
                if (config != null && configs.All(other => (bool)canCombine.Invoke(null, new[] { config, other })))
                {
                    kept.Add(id);
                    configs.Add(config);
                }
            }
            return kept;
        }

        private static void OnCarRegistered(uint id, TrainCar car)
        {
            if (local == null)
            {
                return;
            }
            if (host != null)
            {
                if (Applied(car).Count > 0)
                {
                    MarkDirty(car, false); // published once the car is networked (announced after its registration)
                }
            }
            else
            {
                Reconcile(car, Wanted(id));
            }
        }

        private static void Publish(uint id, List<string> ids)
        {
            if (host != null && !(local.Mods.TryGetCar(id, Key, out var have) && Decode(have).SequenceEqual(ids)))
            {
                host.SetCarStateAsHost(id, Key, Encode(ids));
            }
        }

        /// <summary>A guest's radio change: the car's whole new list. The host applies what it has.</summary>
        private static void OnRequest(byte player, byte[] payload)
        {
            var r = new NetReader(payload);
            uint id = r.UInt();
            int count = r.Int();
            if (count < 0 || count > 64 || !world.TryGetCar(id, out var car))
            {
                return;
            }
            var want = new List<string>();
            for (int i = 0; i < count; i++)
            {
                want.Add(r.String());
            }
            var asked = want.Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
            want = Combinable(car, asked);
            Main.Log.Info($"player {player} changed {car.ID} with Car Changer: [{string.Join(", ", want)}]"
                + (want.Count < asked.Count ? $" (refused: {string.Join(", ", asked.Except(want))})" : ""));
            Reconcile(car, want);
            if (!deferred.ContainsKey(car))
            {
                Publish(id, Applied(car));
            }
            if (want.Count < asked.Count)
            {
                // The list may not change, so no state goes out: the player puts its car back itself.
                var w = new NetWriter(8);
                w.UInt(id);
                local.SendModToPlayer(player, Channel, w.ToArray());
            }
        }

        /// <summary>Every frame: the changes that moved here since the last.</summary>
        public static void Tick()
        {
            if (!installed || local == null || world == null)
            {
                return;
            }
            if (deferred.Count > 0)
            {
                foreach (var kv in deferred.Where(kv => kv.Value.Frame < Time.frameCount).ToList())
                {
                    deferred.Remove(kv.Key);
                    // The same car still (a pooled car may come back as another).
                    if (kv.Key != null && world.TryGetId(kv.Key, out var deferredId) && deferredId == kv.Value.Id)
                    {
                        Reconcile(kv.Key, kv.Value.Want);
                        if (host != null && !deferred.ContainsKey(kv.Key))
                        {
                            Publish(deferredId, Applied(kv.Key));
                        }
                    }
                }
            }
            if (dirty.Count == 0)
            {
                return;
            }
            var moved = dirty.Where(kv => kv.Key == null || !movedAt.TryGetValue(kv.Key, out var at) || Time.frameCount - at >= SettleFrames).ToList();
            if (moved.Count == 0)
            {
                return;
            }
            foreach (var kv in moved)
            {
                dirty.Remove(kv.Key);
                movedAt.Remove(kv.Key);
            }
            ourRemovals.RemoveWhere(c => c == null);
            radioRemovals.RemoveWhere(c => c == null);
            foreach (var kv in moved)
            {
                var car = kv.Key;
                bool byPlayer = kv.Value;
                if (car == null || !world.TryGetId(car, out var id))
                {
                    continue;
                }
                var now = Applied(car);
                if (host != null)
                {
                    if (!host.IsNetworked(id))
                    {
                        MarkDirty(car, byPlayer); // not announced yet: its state would be dropped
                        continue;
                    }
                    Publish(id, now);
                }
                else if (!byPlayer)
                {
                    // The guest's own Car Changer (its setup of a spawned car): the host's list stands.
                    Reconcile(car, Wanted(id));
                }
                else if (local.PlayerId != HostSession.HostId)
                {
                    var w = new NetWriter(64);
                    w.UInt(id);
                    w.Int(now.Count);
                    foreach (var s in now)
                    {
                        w.String(s);
                    }
                    local.SendModToServer(Channel, w.ToArray());
                    Main.Log.Info($"asked the host to change {car.ID} with Car Changer: [{string.Join(", ", now)}]");
                }
            }
        }

        private static void MarkDirty(TrainCar car, bool byPlayer)
        {
            if (car == null || local == null)
            {
                return;
            }
            dirty[car] = (dirty.TryGetValue(car, out var was) && was) || byPlayer;
            movedAt[car] = Time.frameCount;
        }

        private static void AddChangePostfix(TrainCar car)
        {
            if (applying == 0)
            {
                MarkDirty(car, setup == 0);
            }
        }

        private static void OnDestroyPrefix(Component __instance)
        {
            if (ourRemovals.Remove(__instance) || GuestCars.WorldEnding)
            {
                return;
            }
            radioRemovals.Remove(__instance);
            // Removed by a player here: the radio, the Comms Tablet's Change page.
            MarkDirty(TrainCar.Resolve(__instance.gameObject), true);
        }

        private static void SetupPrefix() => setup++;

        private static Exception SetupFinalizer(Exception __exception)
        {
            setup = Math.Max(0, setup - 1);
            return __exception;
        }

        /// <summary>A deleted car's changes go with it: not a player's removal.</summary>
        private static void DespawnPrefix(TrainCar car)
        {
            if (car == null || appliedType == null)
            {
                return;
            }
            foreach (var c in car.GetComponents(appliedType))
            {
                ourRemovals.Add(c);
            }
        }

        private static void UnapplyPrefix(object change)
        {
            if (change is Component c && c != null)
            {
                radioRemovals.Add(c);
                MarkDirty(TrainCar.Resolve(c.gameObject), true);
            }
        }
    }
}
