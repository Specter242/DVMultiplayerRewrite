using System.Collections.Generic;
using System.Linq;
using DvMp.Api;
using DvMp.Core.Session;
using UnityEngine;
using PlayerInfo = DvMp.Api.PlayerInfo;

namespace DvMp
{
    internal sealed class ApiBackend : DvMpApi.IBackend
    {
        private readonly Runner runner;
        private LocalReplica local;
        private HostSession host;
        private Role role = Role.None;

        public ApiBackend(Runner runner)
        {
            this.runner = runner;
        }

        public Role Role => role;

        public bool Joining => role == Role.None && (GuestMode.Active || runner.Client?.State == ClientState.Connecting || runner.Client?.State == ClientState.Synchronizing);

        public byte LocalPlayerId => local?.PlayerId ?? HostSession.HostId;

        /// <summary>The runner made a session (not yet joined, for a guest).</summary>
        public void Attach(LocalReplica replica, HostSession hostSession)
        {
            if (role != Role.None)
            {
                // A session replaced in one frame still ends before the next starts.
                role = Role.None;
                DvMpApi.RaiseSessionEnded();
            }
            Detach();
            local = replica;
            host = hostSession;
            local.ModClient.Fallback = DvMpApi.DeliverToPlayer;
            if (host != null)
            {
                host.ModServer.Fallback = DvMpApi.DeliverToHost;
            }
            local.PlayerJoined += OnPlayerJoined;
            local.PlayerLeft += OnPlayerLeft;
            local.SimulationChanged += OnSimulationChanged;
            local.CarReleasing += OnReleasing;
            local.CarOwnerChanged += OnOwnerChanged;
            local.Mods.CarChanged += OnCarChanged;
            local.Mods.WorldChanged += OnWorldChanged;
        }

        private void Detach()
        {
            if (local != null)
            {
                local.ModClient.Fallback = null;
                local.PlayerJoined -= OnPlayerJoined;
                local.PlayerLeft -= OnPlayerLeft;
                local.SimulationChanged -= OnSimulationChanged;
                local.CarReleasing -= OnReleasing;
                local.CarOwnerChanged -= OnOwnerChanged;
                local.Mods.CarChanged -= OnCarChanged;
                local.Mods.WorldChanged -= OnWorldChanged;
            }
            if (host != null)
            {
                host.ModServer.Fallback = null;
            }
            local = null;
            host = null;
        }

        /// <summary>Once a frame: a session starts when hosting or once joined, and ends with the runner's.</summary>
        public void Tick()
        {
            var now = runner.Host != null && runner.Host.Local == local ? Role.Host
                : runner.Client != null && runner.Client.Local == local && runner.Client.State == ClientState.Joined && local.JoinComplete ? Role.Guest
                : Role.None;
            if (now == role)
            {
                return;
            }
            if (role != Role.None)
            {
                role = Role.None;
                DvMpApi.RaiseSessionEnded();
            }
            if (now == Role.None)
            {
                Detach();
                return;
            }
            role = now;
            DvMpApi.RaiseSessionStarted();
        }

        public IReadOnlyList<PlayerInfo> Players()
        {
            var list = new List<PlayerInfo>();
            if (local == null)
            {
                return list;
            }
            if (host != null)
            {
                list.AddRange(host.Players.Values.Select(p => new PlayerInfo(p.Id, p.Name, p.Id == HostSession.HostId)));
            }
            else
            {
                list.Add(new PlayerInfo(local.PlayerId, runner.Client?.Name, true));
                list.AddRange(local.Players.Remote.Values.Select(p => new PlayerInfo(p.Id, p.Name, false)));
            }
            return list.OrderBy(p => p.Id).ToList();
        }

        public bool TryGetPlace(byte player, out Vector3 position, out TrainCar car)
        {
            position = default;
            car = null;
            if (local == null)
            {
                return false;
            }
            if (player == local.PlayerId)
            {
                var t = PlayerManager.PlayerTransform;
                if (t == null)
                {
                    return false;
                }
                position = t.position;
                car = PlayerManager.Car;
                return true;
            }
            var eye = runner.Players?.AvatarEye(player);
            if (!eye.HasValue)
            {
                return false;
            }
            position = eye.Value;
            var id = local.Players.CarOf(player);
            if (id != 0)
            {
                runner.World.TryGetCar(id, out car);
            }
            return true;
        }

        public bool TryGetNetId(TrainCar car, out uint id) => runner.World.TryGetId(car, out id);

        public bool TryGetCar(uint id, out TrainCar car) => runner.World.TryGetCar(id, out car);

        public bool IsSimulatedHere(uint car) => local != null && local.IsSimulatedHere(car);

        public bool TryGetOwner(uint car, out byte player)
        {
            player = HostSession.HostId;
            return local != null && local.TryGetOwner(car, out player);
        }

        public void Send(DvMpApi.Route route, uint car, byte player, string channel, byte[] payload, bool reliable)
        {
            if (local == null)
            {
                return;
            }
            switch (route)
            {
                case DvMpApi.Route.Host:
                    local.SendModToServer(channel, payload, reliable);
                    break;
                case DvMpApi.Route.Owner:
                    local.SendModToOwner(car, channel, payload, reliable);
                    break;
                case DvMpApi.Route.Others:
                    local.SendModToOthers(channel, payload, reliable);
                    break;
                case DvMpApi.Route.Player:
                    local.SendModToPlayer(player, channel, payload, reliable);
                    break;
            }
        }

        public bool SetCarState(uint car, string key, byte[] value) => local != null && local.SetCarModState(car, key, value);

        public void HoldTrain(uint car, bool hold)
        {
            if (local == null)
            {
                return;
            }
            if (hold)
            {
                local.HoldTrain(car);
            }
            else
            {
                local.ReleaseTrain(car);
            }
        }

        public bool TryGetCarState(uint car, string key, out byte[] value)
        {
            value = null;
            return local != null && local.Mods.TryGetCar(car, key, out value);
        }

        public void SetWorldState(string key, byte[] value) => host?.SetWorldModState(key, value);

        public bool TryGetWorldState(string key, out byte[] value)
        {
            value = null;
            return local != null && local.Mods.TryGetWorld(key, out value);
        }

        public bool TryGetItemId(DV.CabControls.ItemBase item, out uint id)
        {
            id = runner.Items != null ? runner.Items.IdOf(item) : 0;
            return id != 0;
        }

        public bool TryGetItem(uint id, out DV.CabControls.ItemBase item)
        {
            item = null;
            return runner.Items != null && runner.Items.TryGetItem(id, out item);
        }

        public bool IsItemSimulatedHere(DV.CabControls.ItemBase item) => GameItems.SimulatedHere(item);

        public void Warn(string text) => Main.Log.Warn("mod API: " + text);

        // Events before the session started (a guest's join state) are not raised: a mod reads
        // the state it needs on SessionStarted.

        private void OnPlayerJoined(byte id, string name)
        {
            if (role != Role.None)
            {
                DvMpApi.RaisePlayerJoined(new PlayerInfo(id, name, false));
            }
        }

        private void OnPlayerLeft(byte id)
        {
            if (role != Role.None)
            {
                DvMpApi.RaisePlayerLeft(id);
            }
        }

        private void OnSimulationChanged(uint id, bool here)
        {
            if (role != Role.None && runner.World.TryGetCar(id, out var car))
            {
                DvMpApi.RaiseSimulationChanged(car, here);
            }
        }

        private void OnReleasing(uint id)
        {
            if (role != Role.None && runner.World.TryGetCar(id, out var car))
            {
                DvMpApi.RaiseSimulationEnding(car);
            }
        }

        private void OnOwnerChanged(uint id, byte owner)
        {
            if (role != Role.None && runner.World.TryGetCar(id, out var car))
            {
                DvMpApi.RaiseOwnerChanged(car, owner);
            }
        }

        private void OnCarChanged(uint id, string key, byte by)
        {
            if (role != Role.None && runner.World.TryGetCar(id, out var car))
            {
                DvMpApi.RaiseCarStateChanged(car, key, by);
            }
        }

        private void OnWorldChanged(string key)
        {
            if (role != Role.None)
            {
                DvMpApi.RaiseWorldStateChanged(key);
            }
        }
    }
}
