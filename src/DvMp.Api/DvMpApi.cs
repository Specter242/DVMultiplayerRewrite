using System;
using System.Collections.Generic;
using DV.CabControls;
using UnityEngine;

namespace DvMp.Api
{
    /// <summary>This machine's part in a session.</summary>
    public enum Role
    {
        /// <summary>No session: single player, or DvMp not loaded.</summary>
        None,

        /// <summary>Hosting: the world's state (jobs, wallet, items at rest) is this machine's.</summary>
        Host,

        /// <summary>Joined another player's session.</summary>
        Guest,
    }

    /// <summary>A mod's message: the player that sent it (<see cref="DvMpApi.HostPlayerId"/> for the host), and its bytes.</summary>
    public delegate void MessageHandler(byte player, byte[] payload);

    /// <summary>A player in the session.</summary>
    public readonly struct PlayerInfo
    {
        public PlayerInfo(byte id, string name, bool isLocal)
        {
            Id = id;
            Name = name;
            IsLocal = isLocal;
        }

        public byte Id { get; }

        public string Name { get; }

        /// <summary>This machine's own player.</summary>
        public bool IsLocal { get; }

        public bool IsHost => Id == DvMpApi.HostPlayerId;

        public override string ToString() => $"{Id} {Name}";
    }

    public static class DvMpApi
    {
        /// <summary>This interface's version; a later DvMp keeps what this one has.</summary>
        public const int Version = 1;

        /// <summary>The host's player ID.</summary>
        public const byte HostPlayerId = 0;

        /// <summary>The longest channel or state key (characters).</summary>
        public const int MaxKey = 128;

        /// <summary>The largest message or state (bytes).</summary>
        public const int MaxPayload = 60 * 1024;

        /// <summary>An unreliable message larger than this goes reliably.</summary>
        public const int MaxUnreliable = 1000;

        private static readonly Dictionary<string, MessageHandler> hostHandlers = new Dictionary<string, MessageHandler>(StringComparer.Ordinal);
        private static readonly Dictionary<string, MessageHandler> playerHandlers = new Dictionary<string, MessageHandler>(StringComparer.Ordinal);
        private static readonly SortedDictionary<string, string> joinSettings = new SortedDictionary<string, string>(StringComparer.Ordinal);

        /// <summary>The most join settings, and the longest value (<see cref="SetJoinSetting"/>).</summary>
        public const int MaxJoinSettings = 256, MaxJoinSettingValue = 1024;
        private static IBackend backend;

        /// <summary>DvMp is loaded (it may still not be in a session).</summary>
        public static bool IsLoaded => backend != null;

        public static Role Role => backend?.Role ?? Role.None;

        public static bool InSession => Role != Role.None;

        public static bool IsHost => Role == Role.Host;

        public static bool IsGuest => Role == Role.Guest;

        /// <summary>
        /// This game is joining a host: fetching or loading the host's world (DvMp's guest mode),
        /// or connected and waiting for the join's state, before <see cref="SessionStarted"/>. A
        /// world that loads now is the host's, not a single-player one: a mod that runs a world
        /// of its own (contracts, a timetable) should not start it.
        /// </summary>
        public static bool IsJoining => backend?.Joining ?? false;

        /// <summary>This player's ID in the session (<see cref="HostPlayerId"/> when hosting or alone).</summary>
        public static byte LocalPlayerId => InSession ? backend.LocalPlayerId : HostPlayerId;

        /// <summary>Items (and their contents) are the session's, not each player's own; always so in DvMp.</summary>
        public static bool ItemsShared => InSession;

        /// <summary>Every player in the session, this one included.</summary>
        public static IReadOnlyList<PlayerInfo> Players => InSession ? backend.Players() : (IReadOnlyList<PlayerInfo>)Array.Empty<PlayerInfo>();

        /// <summary>
        /// Where a player is: its position in the world (Unity coordinates, as this machine
        /// shows it) and the car it is in, if any. False for a player not shown here.
        /// </summary>
        public static bool TryGetPlace(byte player, out Vector3 position, out TrainCar car)
        {
            position = default;
            car = null;
            return InSession && backend.TryGetPlace(player, out position, out car);
        }

        /// <summary>A session started: hosting, or joined (the world's state has arrived).</summary>
        public static event Action SessionStarted;

        /// <summary>The session ended.</summary>
        public static event Action SessionEnded;

        /// <summary>
        /// Another player joined. What this machine sends it from now on arrives after its join
        /// state (the cars, car and world states).
        /// </summary>
        public static event Action<PlayerInfo> PlayerJoined;

        /// <summary>Another player left.</summary>
        public static event Action<byte> PlayerLeft;

        /// <summary>
        /// A setting of this mod that every player's must match, such as one that adds or removes
        /// a car's sim ports. A player whose value differs from the host's (or who has none where
        /// the host has one) cannot join, and is told the key and both values. Set it at load and
        /// whenever the setting changes; null removes it. The host's value is read at each join,
        /// a joining player's when it connects. Keys start with the mod's ID.
        /// </summary>
        public static void SetJoinSetting(string key, string value)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaxKey)
            {
                throw new ArgumentException($"a join setting's key is 1 to {MaxKey} characters", nameof(key));
            }
            if (value == null)
            {
                joinSettings.Remove(key);
                return;
            }
            if (value.Length > MaxJoinSettingValue)
            {
                throw new ArgumentException($"a join setting's value is at most {MaxJoinSettingValue} characters", nameof(value));
            }
            if (!joinSettings.ContainsKey(key) && joinSettings.Count >= MaxJoinSettings)
            {
                throw new InvalidOperationException($"at most {MaxJoinSettings} join settings");
            }
            joinSettings[key] = value;
        }

        // ---- Cars and who simulates them ----

        /// <summary>The car's ID in the session, the same on every machine.</summary>
        public static bool TryGetNetId(TrainCar car, out uint id)
        {
            id = 0;
            return InSession && car != null && backend.TryGetNetId(car, out id);
        }

        public static bool TryGetCar(uint id, out TrainCar car)
        {
            car = null;
            return InSession && backend.TryGetCar(id, out car);
        }

        /// <summary>Whether this machine simulates the car (always, outside a session).</summary>
        public static bool IsSimulatedHere(TrainCar car)
        {
            if (!InSession)
            {
                return true;
            }
            return car != null && backend.TryGetNetId(car, out var id) && backend.IsSimulatedHere(id);
        }

        /// <summary>The player simulating the car (or taking it over); false outside a session or for a car not in it.</summary>
        public static bool TryGetOwner(TrainCar car, out byte player)
        {
            player = HostPlayerId;
            return InSession && car != null && backend.TryGetNetId(car, out var id) && backend.TryGetOwner(id, out player);
        }

        /// <summary>
        /// Keeps <paramref name="car"/>'s train simulated on this game while this mod drives it
        /// (an AI engineer), moving or stopped, as a player driving it would; a train another
        /// game simulates comes here (watch <see cref="SimulationChanged"/>). A player who takes
        /// its controls still takes it, and it comes back when they let go. The first game to
        /// hold a car keeps it; the hold ends with <see cref="ReleaseTrain"/>, the car, or the
        /// session. False outside a session or for a car not in it.
        /// </summary>
        public static bool HoldTrain(TrainCar car)
        {
            if (!TryGetNetId(car, out var id))
            {
                return false;
            }
            backend.HoldTrain(id, true);
            return true;
        }

        /// <summary>Ends this game's hold on <paramref name="car"/>'s train.</summary>
        public static bool ReleaseTrain(TrainCar car)
        {
            if (!TryGetNetId(car, out var id))
            {
                return false;
            }
            backend.HoldTrain(id, false);
            return true;
        }

        /// <summary>A car started (true) or stopped (false) being simulated here.</summary>
        public static event Action<TrainCar, bool> SimulationChanged;

        /// <summary>
        /// This game is about to hand a car it simulates to another player's game. The car is
        /// still simulated here: a <see cref="SetCarState"/> now reaches the new owner before it
        /// takes the car, so set what it needs to continue. Messages sent to the car's owner
        /// meanwhile wait at the host and go to the new owner once it has the car.
        /// </summary>
        public static event Action<TrainCar> SimulationEnding;

        /// <summary>A car's owner changed (the car, the player now simulating it).</summary>
        public static event Action<TrainCar, byte> OwnerChanged;

        // ---- Items ----

        /// <summary>The item's ID in the session, the same on every machine; false outside a session or for an item not shared.</summary>
        public static bool TryGetItemId(ItemBase item, out uint id)
        {
            id = 0;
            return InSession && item != null && backend.TryGetItemId(item, out id);
        }

        public static bool TryGetItem(uint id, out ItemBase item)
        {
            item = null;
            return InSession && backend.TryGetItem(id, out item);
        }

        /// <summary>
        /// Whether this machine simulates the item: the host for an item at rest, a player while
        /// holding it and until it settles. Change an item's save data (a burning rag's fuel) only
        /// where it is simulated; DvMp sends it to the others. Always true outside a session and
        /// for an item not shared.
        /// </summary>
        public static bool IsItemSimulatedHere(ItemBase item) => !InSession || item == null || backend.IsItemSimulatedHere(item);

        // ---- Messages ----

        /// <summary>
        /// Handles messages on <paramref name="channel"/> sent to the host (<see cref="SendToHost"/>);
        /// called only while hosting. One handler per channel; a mod's channels start with its ID.
        /// </summary>
        public static void RegisterHostHandler(string channel, MessageHandler handler) => Register(hostHandlers, channel, handler);

        public static void UnregisterHostHandler(string channel) => hostHandlers.Remove(channel ?? "");

        /// <summary>Handles messages on <paramref name="channel"/> sent to this player (by the host or another player).</summary>
        public static void RegisterHandler(string channel, MessageHandler handler) => Register(playerHandlers, channel, handler);

        public static void UnregisterHandler(string channel) => playerHandlers.Remove(channel ?? "");

        /// <summary>To the host (its <see cref="RegisterHostHandler"/>); the host may send to itself. False outside a session.</summary>
        public static bool SendToHost(string channel, byte[] payload, bool reliable = true) =>
            Send(Route.Host, 0, 0, channel, payload, reliable);

        /// <summary>
        /// To the player simulating <paramref name="car"/>, whoever that is when the host relays it
        /// (this player included). For a request about a car: the owner applies it and the car's
        /// state shows the result.
        /// </summary>
        public static bool SendToOwner(TrainCar car, string channel, byte[] payload, bool reliable = true)
        {
            if (!TryGetNetId(car, out var id))
            {
                Check(channel, payload);
                return false;
            }
            return Send(Route.Owner, id, 0, channel, payload, reliable);
        }

        /// <summary>To every other player.</summary>
        public static bool SendToOthers(string channel, byte[] payload, bool reliable = true) =>
            Send(Route.Others, 0, 0, channel, payload, reliable);

        /// <summary>To one player.</summary>
        public static bool SendToPlayer(byte player, string channel, byte[] payload, bool reliable = true) =>
            Send(Route.Player, 0, player, channel, payload, reliable);

        // ---- State ----

        /// <summary>
        /// Sets a mod's state of a car this machine simulates; false (nothing sent) otherwise.
        /// Every player gets it, players who join later too; the car's next owner continues from
        /// it. Set it when it changes, not every frame.
        /// </summary>
        public static bool SetCarState(TrainCar car, string key, byte[] value)
        {
            Check(key, value);
            return TryGetNetId(car, out var id) && backend.SetCarState(id, key, value);
        }

        /// <summary>A car's state as this machine last heard or set it.</summary>
        public static bool TryGetCarState(TrainCar car, string key, out byte[] value)
        {
            value = null;
            return TryGetNetId(car, out var id) && backend.TryGetCarState(id, key, out value);
        }

        /// <summary>Another player's state of a car arrived (the car, the key, who set it).</summary>
        public static event Action<TrainCar, string, byte> CarStateChanged;

        /// <summary>Sets a world state; the host's alone (false on a guest or outside a session). Every player gets it.</summary>
        public static bool SetWorldState(string key, byte[] value)
        {
            Check(key, value);
            if (!IsHost)
            {
                return false;
            }
            backend.SetWorldState(key, value);
            return true;
        }

        public static bool TryGetWorldState(string key, out byte[] value)
        {
            value = null;
            return InSession && backend.TryGetWorldState(key, out value);
        }

        /// <summary>The host's world state arrived (on the host too, once set).</summary>
        public static event Action<string> WorldStateChanged;

        // ---- For DvMp ----

        internal enum Route
        {
            Host,
            Owner,
            Others,
            Player,
        }

        internal interface IBackend
        {
            Role Role { get; }
            bool Joining { get; }
            byte LocalPlayerId { get; }
            IReadOnlyList<PlayerInfo> Players();
            bool TryGetPlace(byte player, out Vector3 position, out TrainCar car);
            bool TryGetNetId(TrainCar car, out uint id);
            bool TryGetCar(uint id, out TrainCar car);
            bool IsSimulatedHere(uint car);
            bool TryGetOwner(uint car, out byte player);
            void Send(Route route, uint car, byte player, string channel, byte[] payload, bool reliable);
            bool SetCarState(uint car, string key, byte[] value);
            void HoldTrain(uint car, bool hold);
            bool TryGetCarState(uint car, string key, out byte[] value);
            void SetWorldState(string key, byte[] value);
            bool TryGetWorldState(string key, out byte[] value);
            bool TryGetItemId(ItemBase item, out uint id);
            bool TryGetItem(uint id, out ItemBase item);
            bool IsItemSimulatedHere(ItemBase item);
            void Warn(string text);
        }

        internal static void Attach(IBackend b) => backend = b;

        internal static IReadOnlyDictionary<string, string> JoinSettings => new Dictionary<string, string>(joinSettings, StringComparer.Ordinal);

        internal static bool DeliverToHost(byte player, string channel, byte[] payload) => Deliver(hostHandlers, player, channel, payload);

        internal static bool DeliverToPlayer(byte player, string channel, byte[] payload) => Deliver(playerHandlers, player, channel, payload);

        internal static void RaiseSessionStarted() => Raise(SessionStarted, h => h());

        internal static void RaiseSessionEnded() => Raise(SessionEnded, h => h());

        internal static void RaisePlayerJoined(PlayerInfo p) => Raise(PlayerJoined, h => h(p));

        internal static void RaisePlayerLeft(byte id) => Raise(PlayerLeft, h => h(id));

        internal static void RaiseSimulationChanged(TrainCar car, bool here) => Raise(SimulationChanged, h => h(car, here));

        internal static void RaiseSimulationEnding(TrainCar car) => Raise(SimulationEnding, h => h(car));

        internal static void RaiseOwnerChanged(TrainCar car, byte owner) => Raise(OwnerChanged, h => h(car, owner));

        internal static void RaiseCarStateChanged(TrainCar car, string key, byte by) => Raise(CarStateChanged, h => h(car, key, by));

        internal static void RaiseWorldStateChanged(string key) => Raise(WorldStateChanged, h => h(key));

        private static void Register(Dictionary<string, MessageHandler> table, string channel, MessageHandler handler)
        {
            Check(channel, Array.Empty<byte>());
            table[channel] = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        private static bool Send(Route route, uint car, byte player, string channel, byte[] payload, bool reliable)
        {
            Check(channel, payload);
            if (!InSession)
            {
                return false;
            }
            backend.Send(route, car, player, channel, payload, reliable);
            return true;
        }

        private static void Check(string key, byte[] payload)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaxKey)
            {
                throw new ArgumentException($"a channel or key is 1 to {MaxKey} characters", nameof(key));
            }
            if (payload == null || payload.Length > MaxPayload)
            {
                throw new ArgumentException($"a message or state is at most {MaxPayload} bytes", nameof(payload));
            }
        }

        /// <summary>One mod's handler throwing must not stop the others or DvMp.</summary>
        private static bool Deliver(Dictionary<string, MessageHandler> table, byte player, string channel, byte[] payload)
        {
            if (!table.TryGetValue(channel, out var handler))
            {
                return false;
            }
            try
            {
                handler(player, payload);
            }
            catch (Exception e)
            {
                backend?.Warn($"handler of {channel} threw: {e}");
            }
            return true;
        }

        private static void Raise<T>(T handlers, Action<T> invoke) where T : Delegate
        {
            if (handlers == null)
            {
                return;
            }
            foreach (var d in handlers.GetInvocationList())
            {
                try
                {
                    invoke((T)d);
                }
                catch (Exception e)
                {
                    backend?.Warn($"{d.Method.DeclaringType?.FullName}.{d.Method.Name} threw: {e}");
                }
            }
        }
    }
}
