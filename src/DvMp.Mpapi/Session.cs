using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Api;
using DvMp.Core.Mpapi;
using MPAPI.Interfaces;
using UnityEngine;

namespace DvMp.Mpapi
{
    /// <summary>
    /// The layer's state: the MPAPI server and client following DvMp's mode (<see cref="MpapiLifecycle"/>),
    /// the tick, the packets, the players. Everything runs on Unity's main thread.
    /// </summary>
    internal sealed class Session
    {
        public readonly IMpapiHost Host;
        public readonly Notes Notes;
        public readonly MpapiLifecycle Life = new MpapiLifecycle();
        public readonly TickPacer Ticks = new TickPacer();
        public readonly Players Players;
        public readonly PacketBus Bus;
        public readonly NetIds NetIds;
        public readonly ApiProvider Api;

        private readonly Registrar registrar;

        /// <summary>The running server and client (Multiplayer makes new ones each time).</summary>
        public ServerProvider Server { get; private set; }

        public ClientProvider Client { get; private set; }

        /// <summary>Remote players this machine's MPAPI client was told of, so none is announced twice.</summary>
        private readonly HashSet<byte> announced = new HashSet<byte>();

        public Session(IMpapiHost host, Registrar registrar)
        {
            Host = host;
            this.registrar = registrar;
            Notes = new Notes(host.Log);
            Players = new Players(this);
            Bus = new PacketBus(this);
            NetIds = new NetIds(this);
            Api = new ApiProvider(this);
            DvMpApi.PlayerJoined += OnPlayerJoined;
            DvMpApi.PlayerLeft += OnPlayerLeft;
        }

        public void Update()
        {
            foreach (var e in Life.Update(Host.Mode))
            {
                Raise(e);
            }
            if (!Host.Unloading && Ticks.Advance(Host.Time))
            {
                Api.RaiseTick(Ticks.Current);
            }
            Bus.Drain();
        }

        private void Raise(MpapiEvent e)
        {
            switch (e)
            {
                case MpapiEvent.ServerStarted:
                    Bus.ResetServer();
                    NetIds.Reset();
                    Server = new ServerProvider(this);
                    Notes.Info($"server started ({(Life.IsSinglePlayer ? "single player" : "hosting")})");
                    registrar.RegisterServer(Server);
                    break;
                case MpapiEvent.ClientStarted:
                    Bus.ResetClient();
                    announced.Clear();
                    Client = new ClientProvider(this);
                    Notes.Info($"client started ({Life.Mode})");
                    registrar.RegisterClient(Client);
                    break;
                case MpapiEvent.ServerStopped:
                    Server = null;
                    Bus.ResetServer();
                    Players.Clear();
                    Notes.Info("server stopped");
                    registrar.ClearServer();
                    break;
                case MpapiEvent.ClientStopped:
                    Client = null;
                    Bus.ResetClient();
                    announced.Clear();
                    Players.Clear();
                    Notes.Info("client stopped");
                    registrar.ClearClient();
                    break;
                case MpapiEvent.Joined:
                    NetIds.Reset();
                    Bus.FlushPending();
                    foreach (var p in DvMpApi.Players.Where(p => !p.IsLocal))
                    {
                        Players.Seen(p);
                        AnnounceToClient(p.Id);
                    }
                    break;
                case MpapiEvent.HostingStarted:
                    NetIds.Reset();
                    Notes.Info("single player became a DvMp session: the server restarted as the host's");
                    break;
                case MpapiEvent.HostingEnded:
                    NetIds.Reset();
                    // The session is gone: its players leave the server that goes on.
                    foreach (var id in Players.KnownOthers().ToList())
                    {
                        OnPlayerLeft(id);
                    }
                    break;
            }
        }

        private void OnPlayerJoined(PlayerInfo p)
        {
            Players.Seen(p);
            if (Server != null && DvMpApi.IsHost)
            {
                // DvMp reports a player once its join state is sent: connected and ready at once.
                var player = Players.Get(p.Id);
                Server.RaiseConnected(player);
                Server.RaiseReady(player);
            }
            AnnounceToClient(p.Id);
        }

        private void AnnounceToClient(byte id)
        {
            if (Client != null && announced.Add(id))
            {
                Client.RaiseConnected(Players.Get(id));
            }
        }

        private void OnPlayerLeft(byte id)
        {
            if (!Players.Known(id))
            {
                return;
            }
            var player = Players.Get(id);
            Server?.RaiseDisconnected(player);
            if (Client != null && announced.Remove(id))
            {
                Client.RaiseDisconnected(player);
            }
            Players.Forget(id);
        }
    }

    /// <summary>
    /// The players as MPAPI sees them: DvMp's in a session, this player alone (the host) in
    /// single player. One <see cref="Player"/> per ID while the player is here.
    /// </summary>
    internal sealed class Players
    {
        private readonly Session session;
        private readonly Dictionary<byte, Player> byId = new Dictionary<byte, Player>();
        private readonly Dictionary<byte, string> names = new Dictionary<byte, string>();

        public Players(Session session)
        {
            this.session = session;
        }

        public byte LocalId => DvMpApi.LocalPlayerId;

        /// <summary>Every player here now, this one included.</summary>
        public IEnumerable<byte> All()
        {
            if (!DvMpApi.InSession)
            {
                return session.Life.ServerRunning ? new[] { DvMpApi.HostPlayerId } : Array.Empty<byte>();
            }
            return DvMpApi.Players.Select(p => p.Id);
        }

        public IEnumerable<byte> Remote() => DvMpApi.InSession ? DvMpApi.Players.Where(p => !p.IsLocal).Select(p => p.Id) : Enumerable.Empty<byte>();

        public bool Present(byte id) => All().Contains(id);

        public bool Known(byte id) => byId.ContainsKey(id) || names.ContainsKey(id);

        /// <summary>Players heard of here other than the host's (DvMp's player 0).</summary>
        public IEnumerable<byte> KnownOthers() => byId.Keys.Union(names.Keys).Where(id => id != DvMpApi.HostPlayerId);

        public void Clear()
        {
            byId.Clear();
            names.Clear();
        }

        public void Seen(PlayerInfo p) => names[p.Id] = p.Name;

        public Player Get(byte id)
        {
            if (!byId.TryGetValue(id, out var p))
            {
                p = new Player(session, id);
                byId[id] = p;
            }
            return p;
        }

        public void Forget(byte id)
        {
            byId.Remove(id);
            names.Remove(id);
        }

        public string NameOf(byte id)
        {
            if (DvMpApi.InSession)
            {
                foreach (var p in DvMpApi.Players)
                {
                    if (p.Id == id)
                    {
                        names[id] = p.Name;
                        return p.Name ?? "";
                    }
                }
            }
            else if (id == LocalId)
            {
                return session.Host.LocalName ?? "";
            }
            return names.TryGetValue(id, out var n) ? n ?? "" : "";
        }

        public IReadOnlyCollection<IPlayer> Wrap(IEnumerable<byte> ids) => ids.Select(id => (IPlayer)Get(id)).ToList().AsReadOnly();
    }

    /// <summary>
    /// MPAPI's <see cref="IPlayer"/> for a DvMp player, read live. DvMp has no crews (the crew
    /// name is empty) and shows no other player's facing (0); a ping is known on a guest for the
    /// host only.
    /// </summary>
    internal sealed class Player : IPlayer
    {
        private readonly Session session;

        public Player(Session session, byte id)
        {
            this.session = session;
            PlayerId = id;
        }

        public byte PlayerId { get; }

        public string Username => session.Players.NameOf(PlayerId);

        public string CrewName => "";

        public string DisplayName => Username;

        private bool IsLocal => PlayerId == session.Players.LocalId;

        public Vector3 Position
        {
            get
            {
                if (IsLocal || !DvMpApi.InSession)
                {
                    return PlayerManager.PlayerTransform != null ? PlayerManager.PlayerTransform.position : Vector3.zero;
                }
                return DvMpApi.TryGetPlace(PlayerId, out var position, out _) ? position : Vector3.zero;
            }
        }

        public float RotationY
        {
            get
            {
                if (IsLocal && PlayerManager.PlayerTransform != null)
                {
                    return PlayerManager.PlayerTransform.eulerAngles.y;
                }
                session.Notes.Once("rotation", "IPlayer.RotationY is 0 for other players: DvMp does not report their facing to mods");
                return 0;
            }
        }

        public bool IsLoaded => session.Players.Present(PlayerId);

        public bool IsHost => PlayerId == DvMpApi.HostPlayerId;

        public int Ping
        {
            get
            {
                int rtt = session.Host.HostRoundTripMs;
                return IsHost && DvMpApi.IsGuest && rtt >= 0 ? rtt / 2 : 0;
            }
        }

        public bool IsOnCar => OccupiedCar != null;

        public TrainCar OccupiedCar
        {
            get
            {
                if (IsLocal || !DvMpApi.InSession)
                {
                    return PlayerManager.Car;
                }
                return DvMpApi.TryGetPlace(PlayerId, out _, out var car) ? car : null;
            }
        }

        public override string ToString() => $"{PlayerId} {Username}";
    }
}
