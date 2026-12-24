using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Geometry;
using DvMp.Core.Net;
using DvMp.Core.Ownership;
using DvMp.Core.Replication;

namespace DvMp.Core.Session
{
    public sealed partial class PlayerInfo
    {
        internal string SteamAccount;
        internal bool Kicked;
    }

    // Handshake, save download and the initial reliable baseline for a joining player.
    public sealed partial class HostSession
    {
        private void SendSettings(int peer, Hello hello)
        {
            List<ModSettingsMessage> differing;
            try
            {
                differing = ModSettingsMessage.Differing(SharedSettings?.Invoke(), hello.SettingsDigests);
            }
            catch (Exception e)
            {
                log.Warn($"settings for {hello.PlayerKey} not read: {e.GetBaseException().Message}");
                return;
            }
            foreach (var m in differing)
            {
                transport.Send(peer, Channel.Reliable, Bytes(m.Write));
            }
            if (differing.Count > 0)
            {
                log.Info($"sent {hello.PlayerKey} the host's settings for {string.Join(", ", differing.Select(m => m.ModId))}");
            }
        }

        /// <summary>Players in a session, the host included.</summary>
        public const int MaxPlayers = PlayerStates.MaxPlayers;

        private HostPolicy policy = new HostPolicy();
        public HostPolicy Policy
        {
            get => policy;
            set
            {
                if (value == null) throw new ArgumentNullException(nameof(value));
                if (value.SteamReconnectSeconds != policy.SteamReconnectSeconds) reconnectUntil.Clear();
                foreach (var account in reconnectUntil.Keys.Where(id => !value.Admits(id)).ToArray())
                    reconnectUntil.Remove(account);
                policy = value;
            }
        }
        private bool? advertised;
        private readonly Dictionary<string, double> reconnectUntil = new Dictionary<string, double>();

        private void HoldPlace(PlayerInfo player)
        {
            if (!player.Kicked && player.SteamAccount != null && Policy.SteamReconnectSeconds > 0)
                reconnectUntil[player.SteamAccount] = now + Policy.SteamReconnectSeconds;
        }

        // Publish before polling for joins so the host replica and all join snapshots agree.
        private void PublishPresenceRule()
        {
            if (advertised == Policy.AdvertiseOnSteam) return;
            advertised = Policy.AdvertiseOnSteam;
            SetWorldModState(HostPolicy.PresenceKey, new[] { (byte)(Policy.AdvertiseOnSteam ? 1 : 0) });
        }

        /// <summary>A connection that says nothing for this long is closed.</summary>
        public const double HelloTimeout = 30;

        /// <summary>Connected peers that have not said hello yet, and since when.</summary>
        private readonly Dictionary<int, double> awaitingHello = new Dictionary<int, double>();

        /// <summary>At most this many guests fetch the save at once; each save is built in memory.</summary>
        public const int MaxFetches = 4;

        private readonly Dictionary<int, double> fetching = new Dictionary<int, double>();

        /// <summary>Long enough for a large save over Steam's relays.</summary>
        public const double FetchTimeout = 300;

        private void OnReceived(int peer, byte[] data)
        {
            if (fetching.ContainsKey(peer))
            {
                transport.Disconnect(peer, "a fetch connection gets one save");
                return;
            }
            if (!byPeer.TryGetValue(peer, out var player))
            {
                if (awaitingHello.ContainsKey(peer))
                {
                    OnHello(peer, data);
                }
                return;
            }
            FromPlayer(player, data);
        }

        public List<ModInfo> Mods { get; } = new List<ModInfo>();

        public Func<IReadOnlyDictionary<string, string>> JoinSettings { get; set; }

        public Func<IReadOnlyDictionary<string, SharedSetting>> SharedSettings { get; set; }

        public Func<byte[]> SaveProvider { get; set; }

        /// <summary>
        /// How long a built save is reused. Building it stalls the host's frame, so guests joining
        /// together (or one reconnecting in a loop) share one build; the world a guest gets is at
        /// most this old, and what changes in step 1 (junctions, turntables, time) is sent at join.
        /// </summary>
        public const double SaveReuseSeconds = 5;

        private byte[] cachedSave;
        private double cachedSaveAt = double.NegativeInfinity;

        private Exception cachedFailure;

        /// <summary>The save built at most <see cref="SaveReuseSeconds"/> ago; a failed build is reused as long.</summary>
        private byte[] CachedSave()
        {
            if (now - cachedSaveAt > SaveReuseSeconds)
            {
                cachedSave = null;
                cachedFailure = null;
                cachedSaveAt = now;
                try
                {
                    cachedSave = SaveProvider();
                }
                catch (Exception e)
                {
                    cachedFailure = e;
                }
            }
            if (cachedFailure != null)
            {
                // Rethrown with the first failure's own stack trace.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cachedFailure).Throw();
            }
            return cachedSave;
        }

        public Dictionary<string, string> Tables { get; } = new Dictionary<string, string>();

        /// <summary>
        /// Refuses a peer: the reason goes as a message and again in the disconnect, since a
        /// transport may close before the message is delivered.
        /// </summary>
        private void Refuse(int peer, string reason, string why)
        {
            log.Info($"refused peer {peer} ({why})");
            transport.Send(peer, Channel.Reliable, SimpleMessages.Refuse(reason));
            transport.Disconnect(peer, Refusal.Wrap(reason));
        }

        /// <summary>
        /// The checks every hello passes, a save fetch's too: the player is who the transport
        /// says, the session has room, and the player is not connected already. Refuses the
        /// peer and returns false otherwise.
        /// </summary>
        private bool Admits(int peer, Hello hello, out string proven)
        {
            // null: the transport proves nothing (direct IP); empty: it should, but has not yet.
            proven = transport.PeerIdentity(peer);
            if (proven != null && proven.Length == 0)
            {
                Refuse(peer, "Steam has not confirmed who you are yet; try joining again", "identity unknown");
                return false;
            }
            if (proven != null && hello.PlayerKey != proven && !(hello.PlayerKey ?? "").StartsWith(proven + "#", StringComparison.Ordinal))
            {
                log.Info($"refused peer {peer}: key {hello.PlayerKey} is not its identity {proven}");
                Refuse(peer, "your player key does not match your Steam account", "wrong identity");
                return false;
            }
            if (!Policy.Admits(proven))
            {
                Refuse(peer, "this session requires an approved Steam account", "private session");
                return false;
            }
            if (byId.Count >= Policy.Capacity)
            {
                Refuse(peer, $"the session is full ({Policy.Capacity} players)", "full");
                return false;
            }
            if (Policy.SteamReconnectSeconds > 0)
            {
                // Reserve capacity only. Never hold an ID, train, role or inventory in the session.
                foreach (var account in reconnectUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToArray())
                    reconnectUntil.Remove(account);
                string identity = proven;
                if (identity != null && byId.Values.Any(p => p.SteamAccount == identity))
                {
                    Refuse(peer, "this Steam account is already connected", "duplicate account");
                    return false;
                }
                if (byId.Count + reconnectUntil.Count >= Policy.Capacity &&
                    (identity == null || !reconnectUntil.ContainsKey(identity)))
                {
                    Refuse(peer, "remaining places are reserved for reconnecting players. Try again shortly.", "reserved");
                    return false;
                }
            }
            if (byId.Values.Any(p => p.Key == hello.PlayerKey))
            {
                Refuse(peer, $"player {hello.PlayerKey} is already connected", "duplicate player");
                return false;
            }
            return true;
        }

        private void OnHello(int peer, byte[] data)
        {
            awaitingHello.Remove(peer);
            var r = new NetReader(data);
            if ((MsgType)r.Byte() != MsgType.Hello)
            {
                transport.Disconnect(peer, "expected hello");
                return;
            }
            uint protocol = Hello.ReadProtocol(r);
            if (protocol != Hello.Protocol)
            {
                Refuse(peer, $"DvMp protocol {protocol}, the host has {Hello.Protocol}: install the host's DvMp version ({modVersion})", "protocol mismatch");
                return;
            }
            var hello = Hello.ReadBody(r, protocol);
            if (hello.ModVersion != modVersion)
            {
                Refuse(peer, $"DvMp {hello.ModVersion}, the host has {modVersion}", "version mismatch");
                return;
            }
            // Refuse before exposing mod, table or shared-setting differences.
            if (!Admits(peer, hello, out var proven))
                return;
            if (hello.Purpose == HelloPurpose.FetchSave)
            {
                var modsOnly = ModCheck.Compare(Mods, hello.Mods, null, null);
                if (!modsOnly.Ok)
                {
                    log.Info($"refused save fetch by {hello.PlayerKey}: {modsOnly.Reason().Replace("\n", " | ")}");
                    Refuse(peer, modsOnly.Reason(), "mods differ");
                    return;
                }
                if (SaveProvider == null)
                {
                    Refuse(peer, "the host cannot send its save right now", "no save");
                    return;
                }
                if (fetching.Count >= MaxFetches)
                {
                    Refuse(peer, "the host is sending its save to other players; try again in a minute", "busy");
                    return;
                }
                fetching[peer] = now;
                SendSettings(peer, hello);
                byte[] save;
                try
                {
                    save = CachedSave();
                }
                catch (Exception e)
                {
                    log.Warn($"could not build the save for {hello.PlayerKey}: {e}");
                    fetching.Remove(peer);
                    Refuse(peer, $"the host could not build its save ({e.GetType().Name}); try again in a moment", "no save");
                    return;
                }
                int n = 0;
                foreach (var message in SaveBegin.Messages(save))
                {
                    transport.Send(peer, Channel.Reliable, message);
                    n++;
                }
                log.Info($"sent the save to {hello.PlayerKey} ({save.Length} bytes, {n - 1} chunks)");
                return;
            }
            var check = ModCheck.Compare(Mods, hello.Mods, Tables, hello.Tables, JoinSettings?.Invoke(), hello.Settings);
            if (!check.Ok)
            {
                log.Info($"refused {hello.PlayerKey}: {check.Reason().Replace("\n", " | ")}");
                Refuse(peer, check.Reason(), "mods differ");
                return;
            }
            byte id = 1;
            while (id < MaxPlayers && (byId.ContainsKey(id) || Authority.PendingTransfers.Any(t => t.From == id)))
            {
                id++;
            }
            if (id == MaxPlayers)
            {
                Refuse(peer, "Waiting for departing players' trains. Please retry in a moment.", "full");
                return;
            }
            // A blank name would be an invisible tag: give one the others can tell apart.
            if (string.IsNullOrWhiteSpace(hello.Name))
            {
                hello.Name = $"Player {id}";
            }
            var player = new PlayerInfo { Id = id, Peer = peer, SteamAccount = proven, Key = hello.PlayerKey, Name = hello.Name, InputBaseline = lastInputs[id] };
            byPeer[peer] = player;
            byId[id] = player;
            try
            {
                SendJoinState(player);
            }
            catch (Exception e)
            {
                byPeer.Remove(peer);
                byId.Remove(id);
                log.Warn($"could not synchronize player {id}: {e}");
                Refuse(peer, $"The host could not send the world ({e.GetType().Name}). Please try again.", "join failed");
                return;
            }
            if (proven != null) reconnectUntil.Remove(proven);
            EndVote("Time vote canceled. A player joined.");
            Broadcast(Channel.Reliable, SimpleMessages.Player(MsgType.PlayerJoined, id, hello.Name), except: id);
            log.Info($"player {id} '{hello.Name}' ({hello.PlayerKey}) joined from peer {peer}");
        }

        private void SendJoinState(PlayerInfo player)
        {
            int peer = player.Peer;
            byte id = player.Id;
            transport.Send(peer, Channel.Reliable, Bytes(new Welcome { PlayerId = id, HostTime = now, LastInput = player.InputBaseline }.Write));
            if (GameClock != null)
            {
                transport.Send(peer, Channel.Reliable, Bytes(TimeNow(TimeReason.Join).Write));
            }
            if (junctions != null)
            {
                transport.Send(peer, Channel.Reliable, Bytes(JunctionSnapshot().Write));
            }
            for (int i = 0; Turntables != null && i < Turntables.Count; i++)
            {
                transport.Send(peer, Channel.Reliable, Bytes(new TurntableAngle { Index = i, Angle = Turntables.Angle(i), By = HostId, Final = true }.Write));
            }

            // Late join: every car with its owner and epoch, then transfers still in progress.
            var spawn = SpawnOf(spawned);
            spawn.Complete = true;
            transport.Send(peer, Channel.Reliable, Bytes(spawn.Write));
            foreach (var t in Authority.PendingTransfers)
            {
                transport.Send(peer, Channel.Reliable, Bytes(OwnerMessage(t, pending: true).Write));
            }
            if (economy != null)
            {
                transport.Send(peer, Channel.Reliable, Bytes(WalletMessage().Write));
                transport.Send(peer, Channel.Reliable, Bytes(economy.Licenses().Write));
                var stock = economy.Stock();
                if (stock != null)
                {
                    transport.Send(peer, Channel.Reliable, Bytes(stock.Write));
                }
            }
            // After the cars, before the items: a gadget is mounted on one.
            if (customizations != null)
            {
                foreach (var (key, custom) in customizations.All())
                {
                    if (!string.IsNullOrEmpty(key) && custom != null && key.Length <= CustomizationState.MaxKey && custom.Length <= CustomizationState.MaxData)
                    {
                        transport.Send(peer, Channel.Reliable, Bytes(new CustomizationState { Key = key, Data = custom }.Write));
                    }
                }
            }
            // After the cars: a mod's state may be a car's.
            SendModStates(peer);
            // After the cars: an item may be in a car.
            ItemHost.Join(player);
            // After the cars: a chain names its cars.
            if (jobs != null)
            {
                foreach (var (chainId, json) in jobs.Chains())
                {
                    transport.Send(peer, Channel.Reliable, Bytes(new JobChain { Id = chainId, Json = json }.Write));
                }
            }
            foreach (var other in byId.Values.Where(p => p.Id != id).ToList())
            {
                transport.Send(peer, Channel.Reliable, SimpleMessages.Player(MsgType.PlayerJoined, other.Id, other.Name));
            }
            // After the cars: a place may be in a car's frame.
            PlayerState place = null;
            try
            {
                place = PlaceFor?.Invoke(player);
            }
            catch (Exception e)
            {
                log.Warn($"no place for player {id}: {e.GetBaseException().Message}");
            }
            if (place != null && (place.Car == 0 || spawned.Contains(place.Car)))
            {
                var s = place.Clone();
                s.Player = id;
                transport.Send(peer, Channel.Reliable, Bytes(new PlayerPlace { State = s }.Write));
            }
            // Keep the completion marker behind the entire reliable baseline.
            transport.Send(peer, Channel.Reliable, new[] { (byte)MsgType.JoinComplete });
        }
    }
}
