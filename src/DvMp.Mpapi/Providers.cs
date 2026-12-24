using System;
using System.Collections.Generic;
using System.Linq;
using DV.Customization.Paint;
using DV.Logic.Job;
using DvMp.Api;
using DvMp.Core.Mpapi;
using MPAPI.Interfaces;
using MPAPI.Interfaces.Packets;
using MPAPI.Types;
using UnityEngine;
using static UnityModManagerNet.UnityModManager;

namespace DvMp.Mpapi
{
    /// <summary>Raises each handler on its own: one mod's throw does not keep the others from running.</summary>
    internal static class Safe
    {
        public static void Raise<T>(Action<T> handlers, T arg, Notes notes, string what)
        {
            if (handlers == null)
            {
                return;
            }
            foreach (Action<T> h in handlers.GetInvocationList())
            {
                try
                {
                    h(arg);
                }
                catch (Exception e)
                {
                    notes.Throttled($"{what} {h.Method.DeclaringType?.FullName}.{h.Method.Name}", $"{what} handler {h.Method.DeclaringType?.FullName}.{h.Method.Name} threw: {e}");
                }
            }
        }
    }

    internal sealed class ApiProvider : IMultiplayerAPI
    {
        private readonly Session session;
        private readonly Tasks tasks;

        public ApiProvider(Session session)
        {
            this.session = session;
            tasks = new Tasks(session.Notes);
        }

        public string SupportedApiVersion => MpapiGate.ApiVersion;

        public string MultiplayerVersion => "0.1.16.0";

        public bool IsMultiplayerLoaded => true;

        public void SetModCompatibility(string modId, MultiplayerCompatibility compatibility)
        {
            if (string.IsNullOrEmpty(modId))
            {
                return;
            }
            session.Host.SetCompatibility(modId, compatibility.ToString());
            session.Notes.Info($"{modId} declares itself {compatibility}");
        }

        /// <summary>As Multiplayer: a server or a client runs (single player included).</summary>
        public bool IsConnected => session.Life.ClientRunning;

        public bool IsHost => session.Life.ServerRunning;

        public bool IsDedicatedServer => false;

        public bool IsSinglePlayer => session.Life.IsSinglePlayer;

        private Action<uint> onTick;

        public event Action<uint> OnTick
        {
            add => onTick += value;
            remove => onTick -= value;
        }

        public void RaiseTick(uint tick) => Safe.Raise(onTick, tick, session.Notes, "OnTick");

        public uint TICK_RATE => TickPacer.Rate;

        public uint CurrentTick => session.Ticks.Current;

        public bool TryGetNetId<T>(T obj, out ushort netId) where T : class => session.NetIds.TryGetNetId(obj, out netId);

        public bool TryGetObjectFromNetId<T>(ushort netId, out T obj) where T : class => session.NetIds.TryGetObject(netId, out obj);

        public bool TryGetNetId<T>(T obj, out uint netId) where T : class => session.NetIds.TryGetNetId(obj, out netId);

        public bool TryGetObjectFromNetId<T>(uint netId, out T obj) where T : class => session.NetIds.TryGetObject(netId, out obj);

        public uint RegisterPaintTheme(PaintTheme theme) => session.NetIds.RegisterTheme(theme);

        public void UnregisterPaintTheme(PaintTheme theme) => session.NetIds.UnregisterTheme(theme);

        public bool RegisterTaskType<TCustomTask, TTaskNetworkData>(TaskType taskType)
            where TCustomTask : Task
            where TTaskNetworkData : TaskNetworkData<TTaskNetworkData>, new() => tasks.Register<TCustomTask, TTaskNetworkData>(taskType);

        public bool UnregisterTaskType<TCustomTask>(TaskType taskType) where TCustomTask : Task => tasks.Unregister<TCustomTask>(taskType);

        public TaskNetworkData[] ConvertTasks(IEnumerable<Task> tasksToConvert) => tasksToConvert.Select(tasks.Convert).ToArray();

        public TaskNetworkData ConvertTask(Task task) => tasks.Convert(task);

        public TaskNetworkData ConvertTask(TaskType taskType) => tasks.Empty(taskType);
    }

    /// <summary>
    /// <see cref="IServer"/>: the host's side, in single player or hosting a DvMp session. A
    /// player is connected and ready at once (DvMp reports a player when its join state is sent).
    /// DvMp has no chat or crews: those calls log once and do nothing.
    /// </summary>
    internal sealed class ServerProvider : IServer
    {
        private readonly Session session;

        public ServerProvider(Session session)
        {
            this.session = session;
        }

        private Action<IPlayer> connected, disconnected, ready;

        public event Action<IPlayer> OnPlayerConnected { add => connected += value; remove => connected -= value; }

        public event Action<IPlayer> OnPlayerDisconnected { add => disconnected += value; remove => disconnected -= value; }

        public event Action<IPlayer> OnPlayerReady { add => ready += value; remove => ready -= value; }

        public void RaiseConnected(Player p) => Safe.Raise(connected, (IPlayer)p, session.Notes, "OnPlayerConnected");

        public void RaiseDisconnected(Player p) => Safe.Raise(disconnected, (IPlayer)p, session.Notes, "OnPlayerDisconnected");

        public void RaiseReady(Player p) => Safe.Raise(ready, (IPlayer)p, session.Notes, "OnPlayerReady");

        public int PlayerCount => session.Players.All().Count();

        public IReadOnlyCollection<IPlayer> Players => session.Players.Wrap(session.Players.All());

        public IPlayer GetPlayer(byte id) => session.Players.Present(id) ? session.Players.Get(id) : null;

        public void RegisterPacket<T>(ServerPacketHandler<T> handler) where T : class, IPacket, new() =>
            session.Bus.AddServer(session.Bus.AutoDecoder<T>(), handler);

        public void RegisterSerializablePacket<T>(ServerPacketHandler<T> handler) where T : class, ISerializablePacket, new() =>
            session.Bus.AddServer(PacketBus.SerializableDecoder<T>(), handler);

        public void SendPacketToAll<T>(T packet, bool reliable = true, bool excludeSelf = false, IPlayer excludePlayer = null) where T : class, IPacket, new() =>
            ToAll(packet, session.Bus.EncodeAuto, reliable, excludeSelf, excludePlayer);

        public void SendSerializablePacketToAll<T>(T packet, bool reliable = true, bool excludeSelf = false, IPlayer excludePlayer = null) where T : class, ISerializablePacket, new() =>
            ToAll(packet, PacketBus.EncodeSerializable, reliable, excludeSelf, excludePlayer);

        public void SendPacketToPlayer<T>(T packet, IPlayer player, bool reliable = true) where T : class, IPacket, new() =>
            ToPlayer(packet, session.Bus.EncodeAuto, player, reliable);

        public void SendSerializablePacketToPlayer<T>(T packet, IPlayer player, bool reliable = true) where T : class, ISerializablePacket, new() =>
            ToPlayer(packet, PacketBus.EncodeSerializable, player, reliable);

        private bool Live(string what)
        {
            if (session.Server == this)
            {
                return true;
            }
            session.Notes.Once("stale server " + what, $"{what} on a stopped server was ignored");
            return false;
        }

        private void ToAll<T>(T packet, Func<T, byte[]> encode, bool reliable, bool excludeSelf, IPlayer excludePlayer) where T : class
        {
            string channel = PacketBus.ChannelOf<T>();
            if (!Live("a send"))
            {
                return;
            }
            var payload = session.Bus.Encode(packet, encode, channel);
            if (payload != null)
            {
                session.Bus.ServerToAll(channel, payload, reliable, excludeSelf, excludePlayer?.PlayerId);
            }
        }

        private void ToPlayer<T>(T packet, Func<T, byte[]> encode, IPlayer player, bool reliable) where T : class
        {
            string channel = PacketBus.ChannelOf<T>();
            if (player == null || !Live("a send"))
            {
                return;
            }
            var payload = session.Bus.Encode(packet, encode, channel);
            if (payload != null)
            {
                session.Bus.ServerToPlayer(channel, payload, reliable, player.PlayerId);
            }
        }

        public float AnyPlayerSqrMag(GameObject gameObject) => gameObject == null ? float.MaxValue : AnyPlayerSqrMag(gameObject.transform.position);

        public float AnyPlayerSqrMag(Vector3 anchor)
        {
            float best = float.MaxValue;
            foreach (var id in session.Players.All())
            {
                var p = session.Players.Get(id);
                if (!p.IsLoaded)
                {
                    continue;
                }
                best = Mathf.Min(best, (p.Position - anchor).sqrMagnitude);
            }
            return best;
        }

        public void SendServerChatMessage(string message, IPlayer excludePlayer = null) =>
            session.Notes.Once("chat", "DvMp has no chat: chat messages, commands and filters do nothing");

        public void SendWhisperChatMessage(string message, IPlayer player) =>
            session.Notes.Once("chat", "DvMp has no chat: chat messages, commands and filters do nothing");

        public bool RegisterChatCommand(string commandLong, string commandShort, Func<string> helpMessage, ChatCommandCallback callback)
        {
            session.Notes.Once("chat", "DvMp has no chat: chat messages, commands and filters do nothing");
            return false;
        }

        public void RegisterChatFilter(ChatFilterDelegate callback) =>
            session.Notes.Once("chat", "DvMp has no chat: chat messages, commands and filters do nothing");

        public void KickPlayer(IPlayer player)
        {
            if (player == null || !Live("a kick"))
            {
                return;
            }
            if (session.Host.Kick(player.PlayerId, "The host removed you from the session."))
            {
                session.Notes.Info($"a mod kicked player {player.PlayerId}");
            }
            else
            {
                session.Notes.Once("kick " + player.PlayerId, $"kick of player {player.PlayerId} ignored: not a guest in a hosted session");
            }
        }

        public void SetPlayerCrewName(IPlayer player, string crewName) =>
            session.Notes.Once("crew", "DvMp has no crews: SetPlayerCrewName does nothing");
    }

    /// <summary>
    /// <see cref="IClient"/>: every machine's client. A guest's starts when it connects, before
    /// the host's world arrives; it is connected once the join completes. DvMp's join does not
    /// wait for mods, so ready blocks log once and do nothing.
    /// </summary>
    internal sealed class ClientProvider : IClient
    {
        private readonly Session session;

        public ClientProvider(Session session)
        {
            this.session = session;
        }

        private Action<IPlayer> connected, disconnected;

        public event Action<IPlayer> OnPlayerConnected { add => connected += value; remove => connected -= value; }

        public event Action<IPlayer> OnPlayerDisconnected { add => disconnected += value; remove => disconnected -= value; }

        public void RaiseConnected(Player p) => Safe.Raise(connected, (IPlayer)p, session.Notes, "client OnPlayerConnected");

        public void RaiseDisconnected(Player p) => Safe.Raise(disconnected, (IPlayer)p, session.Notes, "client OnPlayerDisconnected");

        public void RegisterReadyBlock(ModInfo modInfo) =>
            session.Notes.Once("ready block", $"ready blocks do nothing under DvMp ({modInfo?.DisplayName}): its join does not wait for mods; a mod's ClientStarted comes before the host's world");

        public void CancelReadyBlock(ModInfo modInfo)
        {
        }

        public byte PlayerId => DvMpApi.LocalPlayerId;

        /// <summary>The other players (the local one has no <see cref="IPlayer"/>, as in Multiplayer).</summary>
        public IReadOnlyCollection<IPlayer> Players => session.Players.Wrap(session.Players.Remote());

        public int PlayerCount => session.Players.Remote().Count() + 1;

        public IPlayer GetPlayer(byte playerId) =>
            playerId != PlayerId && session.Players.Present(playerId) ? session.Players.Get(playerId) : null;

        public bool IsConnected => session.Client == this && session.Life.ClientConnected;

        public int Ping
        {
            get
            {
                int rtt = session.Host.HostRoundTripMs;
                return DvMpApi.IsGuest && rtt >= 0 ? rtt / 2 : 0;
            }
        }

        public void RegisterPacket<T>(ClientPacketHandler<T> handler) where T : class, IPacket, new() =>
            session.Bus.AddClient(session.Bus.AutoDecoder<T>(), handler);

        public void RegisterSerializablePacket<T>(ClientPacketHandler<T> handler) where T : class, ISerializablePacket, new() =>
            session.Bus.AddClient(PacketBus.SerializableDecoder<T>(), handler);

        public void SendPacketToServer<T>(T packet, bool reliable = true) where T : class, IPacket, new() =>
            ToServer(packet, session.Bus.EncodeAuto, reliable);

        public void SendSerializablePacketToServer<T>(T packet, bool reliable = true) where T : class, ISerializablePacket, new() =>
            ToServer(packet, PacketBus.EncodeSerializable, reliable);

        private void ToServer<T>(T packet, Func<T, byte[]> encode, bool reliable) where T : class
        {
            string channel = PacketBus.ChannelOf<T>();
            if (session.Client != this)
            {
                session.Notes.Once("stale client", "a send on a stopped client was ignored");
                return;
            }
            var payload = session.Bus.Encode(packet, encode, channel);
            if (payload != null)
            {
                session.Bus.ClientToServer(channel, payload, reliable);
            }
        }
    }
}
