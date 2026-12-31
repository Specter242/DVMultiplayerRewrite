using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DV.UserManagement;
using DV.Utils;
using DvMp.Core.Geometry;
using DvMp.Core.Session;
using Newtonsoft.Json;
using UnityEngine;

namespace DvMp
{
    public sealed partial class GamePlaces
    {
        /// <summary>A new player stands this far to the host's right (m).</summary>
        public const float BesideHost = 0.8f;

        private readonly GameWorld world;
        private readonly GamePlayers players;
        internal const string SaveKey = "DvMp_Players";
        private readonly SaveGameData save;
        private readonly Dictionary<string, Place> byKey;

        public GamePlaces(GameWorld world, GamePlayers players, SaveGameData save)
        {
            this.world = world;
            this.players = players;
            this.save = save ?? throw new InvalidOperationException("No world save for guest inventories.");
            byKey = ReadRecords(save.GetJsonObject()[SaveKey], ReadLegacy);
        }

        private static string ReadLegacy()
        {
            string path = LegacyFile();
            try
            {
                string json = File.ReadAllText(path);
                Main.Log.Info($"Importing guest records from {path}");
                return json;
            }
            catch (FileNotFoundException) { return "{}"; }
            catch (DirectoryNotFoundException) { return "{}"; }
        }

        internal static string LegacyFile()
        {
            var users = SingletonBehaviour<UserManager>.Instance;
            var session = users.CurrentUser.CurrentSession;
            return Path.Combine(users.Storage.GetFilesystemPath(session.BasePath), "DvMp", "players.json");
        }

        public int Count => byKey.Values.Count(p => p.HasPlace);

        /// <summary>Every kept inventory, by player key (hosting gives them to the item registry).</summary>
        public IEnumerable<(string key, List<StashedItem> items, List<string> had)> Inventories() =>
            byKey.Where(kv => kv.Value.Inventory != null).Select(kv => (kv.Key, kv.Value.Inventory, kv.Value.Had)).ToList();

        /// <summary>A player's inventory changed. Keep it until the next world snapshot.</summary>
        public void SetInventory(string key, IReadOnlyList<StashedItem> items, IReadOnlyCollection<string> had)
        {
            if (!byKey.TryGetValue(key, out var p))
            {
                byKey[key] = p = new Place { HasPlace = false };
            }
            p.Inventory = items.ToList();
            p.Had = had.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public void ForgetAll()
        {
            foreach (var p in byKey.Values)
            {
                p.HasPlace = false;
            }
        }

        public bool TryGet(string key, out Place place) => byKey.TryGetValue(key, out place);

        /// <summary>Where a joining player starts: their kept place, or beside the host.</summary>
        public PlayerState PlaceFor(PlayerInfo player, HostSession host)
        {
            PlayerState rider = null, onFoot = null;
            if (byKey.TryGetValue(player.Key, out var p) && p.HasPlace)
            {
                if (!string.IsNullOrWhiteSpace(p.Car))
                {
                    var registry = SingletonBehaviour<TrainCarRegistry>.Instance;
                    var car = registry != null ? registry.GetTrainCarByCarGuid(p.Car) : null;
                    if (car != null && world.TryGetId(car, out var id) && id != 0)
                    {
                        rider = new PlayerState { Car = id, Position = new Vec3(p.LX, p.LY, p.LZ), Yaw = p.Yaw };
                    }
                }
                onFoot = new PlayerState { Position = new Vec3(p.X, p.Y, p.Z), Yaw = p.Car != null ? 0 : p.Yaw };
            }
            return JoinPlace.Choose(rider, onFoot, BesideHostPlace,
                state => (state.Car == 0 || host.IsNetworked(state.Car)) && ValidInWorld(state));
        }

        private bool ValidInWorld(PlayerState state)
        {
            var abs = new Vector3(state.Position.X, state.Position.Y, state.Position.Z);
            if (state.Car != 0)
            {
                if (!world.TryGetCar(state.Car, out var car) || car == null)
                    return false;
                abs = GameWorld.Absolute(car.transform.TransformPoint(abs));
            }
            return Math.Abs(abs.x) < PlayerState.MaxCoordinate && Math.Abs(abs.y) < PlayerState.MaxCoordinate &&
                Math.Abs(abs.z) < PlayerState.MaxCoordinate && PlayerManager.IsPlayerPositionValid(abs);
        }

        private PlayerState BesideHostPlace()
        {
            var host = players.CaptureLocal();
            if (host == null)
            {
                return null;
            }
            float yaw = host.Yaw * Mathf.Deg2Rad;
            host.Position = host.Position + new Vec3(Mathf.Cos(yaw) * BesideHost, 0, -Mathf.Sin(yaw) * BesideHost);
            host.Pitch = 0;
            return host;
        }

        /// <summary>Keeps where a leaving player was.</summary>
        public void Leaving(PlayerInfo player)
        {
            Keep(player);
        }

        /// <summary>Hosting ends: keeps every guest's place.</summary>
        public void KeepAll(IEnumerable<PlayerInfo> all)
        {
            foreach (var p in all)
            {
                if (p.Id != HostSession.HostId)
                {
                    Keep(p);
                }
            }
            Snapshot(save);
        }

        private void Keep(PlayerInfo player)
        {
            var s = player.LastState;
            if (s == null || string.IsNullOrEmpty(player.Key))
            {
                return;
            }
            byKey.TryGetValue(player.Key, out var old);
            var place = new Place { Name = player.Name, Left = DateTime.UtcNow, Yaw = s.Yaw, HasPlace = true, Inventory = old?.Inventory, Had = old?.Had };
            if (s.Car != 0)
            {
                if (!world.TryGetCar(s.Car, out var car) || car == null)
                {
                    return;
                }
                var local = new Vector3(s.Position.X, s.Position.Y, s.Position.Z);
                var abs = GameWorld.Absolute(car.transform.TransformPoint(local));
                place.Car = car.CarGUID;
                (place.LX, place.LY, place.LZ) = (local.x, local.y, local.z);
                (place.X, place.Y, place.Z) = (abs.x, abs.y, abs.z);
            }
            else
            {
                (place.X, place.Y, place.Z) = (s.Position.X, s.Position.Y, s.Position.Z);
            }
            byKey[player.Key] = place;
            Main.Log.Info($"kept the place of {player.Name}: {(place.Car != null ? $"in car {place.Car}" : $"at {place.X:0},{place.Y:0},{place.Z:0}")}");
        }

        // Replace the entire value so later inventory edits cannot mutate a captured save.
        internal void Snapshot(SaveGameData data)
        {
            if (ReferenceEquals(save, data))
            {
                data.GetJsonObject()[SaveKey] = JsonConvert.SerializeObject(byKey);
            }
        }
    }
}
