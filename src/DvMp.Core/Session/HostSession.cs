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
        public byte Id;
        public int Peer;
        public string Key;
        public string Name;

        internal double LastPoseAt;
        internal double LeaseDeadline;
        internal uint InputBaseline;

        /// <summary>Inputs that came from this player.</summary>
        internal uint InputsHeard;

        /// <summary>Inputs this player may still send on now, and as of when (<see cref="HostSession.MaxInputsPerSecond"/>).</summary>
        internal double InputAllowance = HostSession.MaxInputsPerSecond, InputAllowanceAt;

        /// <summary>Inputs past the allowance, sent on in order as it comes back.</summary>
        internal readonly Queue<ControlInput> WaitingInputs = new Queue<ControlInput>();

        /// <summary>Where this player is (absolute; a rider at their car), for snapshot interest; null until known.</summary>
        internal Vec3? Position;

        /// <summary>This player's last state as they sent it (a rider in their car's frame); null until known.</summary>
        public PlayerState LastState { get; internal set; }

        /// <summary>What the host heard of this player's timed streams, dropped and why (logged once a minute when wrong).</summary>
        internal readonly StreamReport Streams = new StreamReport();

        /// <summary>Per car: when a snapshot of it last went to this player, and whether it was moving then.</summary>
        internal readonly Dictionary<uint, (double time, bool moving)> SentCars = new Dictionary<uint, (double, bool)>();

        /// <summary>Per car: when its readouts last went to this player.</summary>
        internal readonly Dictionary<uint, double> SentReadouts = new Dictionary<uint, double>();
    }

    /// <summary>
    /// The host: accepts players, decides ownership, validates and relays snapshots and topology, and
    /// runs its own player's <see cref="LocalReplica"/>. Every inbound message is handled in isolation.
    /// </summary>
    public sealed partial class HostSession : IDisposable
    {
        public const byte HostId = 0;
        public const double PingInterval = 1.0;
        public const double TimeInterval = 1.0;

        /// <summary>The longest skip one request may ask for, in game seconds (two days).</summary>
        public const double MaxSkipSeconds = 2 * 24 * 3600;

        private readonly ITransport transport;
        private readonly ITrainWorld world;
        private readonly ILog log;
        private readonly Func<double> clock;
        private readonly string modVersion;
        private readonly Dictionary<int, PlayerInfo> byPeer = new Dictionary<int, PlayerInfo>();
        private readonly Dictionary<byte, PlayerInfo> byId = new Dictionary<byte, PlayerInfo>();
        private readonly CarHistory history = new CarHistory();
        private readonly HashSet<uint> spawned = new HashSet<uint>();
        private readonly Dictionary<string, HashSet<byte>> barriers = new Dictionary<string, HashSet<byte>>();
        private readonly Queue<byte[]> toHost = new Queue<byte[]>();
        private readonly Queue<byte[]> toLocal = new Queue<byte[]>();
        private readonly NetWriter writer = new NetWriter(1024);
        private readonly Dictionary<string, int> failures = new Dictionary<string, int>();
        // Slot numbers are reused. Even an old acknowledgment in a checkpoint must precede
        // every input of the next connection using the same slot.
        private readonly uint[] lastInputs = new uint[MaxPlayers];
        private uint nextNetId = 1;
        private double now;
        private double nextTime;
        private double nextStock;
        private ShopStock sentStock;

        /// <summary>How often the host compares the shops' stock with what it last sent (s).</summary>
        public const double StockInterval = 0.5;
        private uint worldSeq;
        private IJunctionWorld junctions;
        private bool applyingJunction;
        private readonly TurntableLeases leases = new TurntableLeases();

        public HostSession(ITransport transport, ITrainWorld world, ILog log, Func<double> clock, string modVersion, OwnershipSettings settings = null)
        {
            this.transport = transport;
            this.world = world;
            this.log = log ?? new NullLog();
            this.clock = clock;
            this.modVersion = modVersion;
            Authority = new OwnershipAuthority(settings);
            Local = new LocalReplica(world, log, (ch, data) => toHost.Enqueue(data)) { PlayerId = HostId, JoinComplete = true };
            Local.StateDropped = (sender, car, reason) =>
            {
                if (sender != HostId && byId.TryGetValue(sender, out var p))
                {
                    p.Streams.DroppedState(reason, NameOf(car));
                }
            };
            Local.Players.PositionDropped = sender =>
            {
                if (sender != HostId && byId.TryGetValue(sender, out var p))
                {
                    p.Streams.DroppedPosition();
                }
            };
            transport.PeerConnected += peer =>
            {
                awaitingHello[peer] = now;
                this.log.Info($"peer {peer} connected; waiting for hello");
            };
            transport.PeerDisconnected += OnPeerDisconnected;
            world.LocalCargo += OnLocalCargo;
            transport.Received += OnPeerMessage;
            byId[HostId] = new PlayerInfo { Id = HostId, Peer = -1, Key = "host", Name = "host" };
            RegisterRequest(RequestKind.TimeSkip, OnTimeSkip);
            RegisterRequest(RequestKind.JunctionSwitch, OnJunctionSwitch);
            RegisterRequest(RequestKind.Resync, OnResync);
            RegisterRequest(RequestKind.TurntableLease, OnTurntableLease);
            RegisterRequest(RequestKind.TakeJob, (p, a) => OnJobRequest(p, a, TakeJob, "taking jobs"));
            RegisterRequest(RequestKind.CompleteJob, (p, a) => OnJobRequest(p, a, CompleteJob, "handing in jobs"));
            RegisterRequest(RequestKind.AbandonJob, (p, a) => OnJobRequest(p, a, AbandonJob, "abandoning jobs"));
            ItemHost = new ItemHost(this.log, SendTo, Broadcast);
            RegisterRequest(RequestKind.ItemCreate, ItemHost.Create);
            RegisterRequest(RequestKind.ItemClaim, ItemHost.Claim);
            RegisterRequest(RequestKind.ItemDestroy, ItemHost.Destroy);
            RegisterRequest(RequestKind.ItemStash, ItemHost.Stash);
            RegisterRequest(RequestKind.ItemUnstash, ItemHost.Unstash);
            RegisterRequest(RequestKind.ItemLose, ItemHost.Lose);
            RegisterRequest(RequestKind.Money, OnMoneyRequest);
            RegisterRequest(RequestKind.License, OnLicenseRequest);
            RegisterRequest(RequestKind.ShopBuy, OnShopBuyRequest);
            RegisterRequest(RequestKind.Customize, OnCustomizeRequest);
            ModServer = new ModHub(this.log);
            ModServer.Register(TimeVote.Key, OnVote);
            Crew.Install(this);
            CrewJobs = new CrewJobs(this);
            MapPings.Install(this);
            CallSigns.Install(this);
            CrewCallouts.Install(this);
            SessionChat.Install(this);
            handover = new DrivingHandover(this);
        }

        public ModHub ModServer { get; }
        public CrewJobs CrewJobs { get; }

        /// <summary>A mod's message to one player's side (the host's own player included).</summary>
        public void SendModToPlayer(byte player, string channel, byte[] payload, bool reliable = true)
        {
            ModMessage.Check(channel, payload);
            SendTo(player, ModMessage.ChannelFor(reliable, payload), ModBytes(HostId, channel, payload));
        }

        /// <summary>A mod's message to every player's side; <paramref name="except"/> leaves one out (<see cref="HostId"/>: the host's own).</summary>
        public void SendModToAll(string channel, byte[] payload, bool reliable = true, byte except = byte.MaxValue)
        {
            ModMessage.Check(channel, payload);
            Broadcast(ModMessage.ChannelFor(reliable, payload), ModBytes(HostId, channel, payload), except);
        }

        /// <summary>A mod's message to the side of the player simulating <paramref name="car"/>; false if there is no such car.</summary>
        public bool SendModToOwner(uint car, string channel, byte[] payload, bool reliable = true)
        {
            ModMessage.Check(channel, payload);
            return RelayToOwner(car, ModMessage.ChannelFor(reliable, payload), ModBytes(HostId, channel, payload));
        }

        /// <summary>The most mod messages kept for a car while it changes hands.</summary>
        public const int MaxHeldForOwner = 256;

        private readonly Dictionary<uint, List<(Channel channel, byte[] data)>> heldForOwner = new Dictionary<uint, List<(Channel, byte[])>>();

        internal int HeldForOwnerCount => heldForOwner.Values.Sum(l => l.Count);

        /// <summary>
        /// To the car's owner; while the car changes hands, kept until the new owner has it, so a
        /// request never reaches a player not simulating the car yet.
        /// </summary>
        private bool RelayToOwner(uint car, Channel channel, byte[] data)
        {
            if (!Authority.TryGet(car, out var o))
            {
                return false;
            }
            if (!o.Pending)
            {
                SendTo(o.Owner, channel, data);
                return true;
            }
            if (!heldForOwner.TryGetValue(car, out var list))
            {
                heldForOwner[car] = list = new List<(Channel, byte[])>();
            }
            if (list.Count >= MaxHeldForOwner)
            {
                list.RemoveAt(0);
                log.Warn($"car {car}: more than {MaxHeldForOwner} mod messages while it changes hands; the oldest dropped");
            }
            list.Add((channel, (byte[])data.Clone()));
            return true;
        }

        /// <summary>After a grant: the messages kept for these cars go to their owner now.</summary>
        private void FlushHeldForOwner(IEnumerable<uint> cars)
        {
            foreach (var car in cars)
            {
                if (heldForOwner.TryGetValue(car, out var list))
                {
                    heldForOwner.Remove(car);
                    foreach (var (channel, data) in list)
                    {
                        RelayToOwner(car, channel, data);
                    }
                }
            }
        }

        /// <summary>
        /// Control inputs for cars changing hands, in the order they came. The game that gets the
        /// train may drop out before it does, and the host does not know the next one until then.
        /// </summary>
        private readonly List<ControlInput> heldInputs = new List<ControlInput>();

        private void RelayInput(ControlInput m)
        {
            if (!Authority.TryGet(m.Car, out var o))
            {
                return;
            }
            if (!o.Pending)
            {
                SendTo(o.Owner, Channel.Reliable, Bytes(m.Write));
                return;
            }
            if (heldInputs.Count(h => h.Car == m.Car) >= MaxHeldForOwner)
            {
                heldInputs.RemoveAt(heldInputs.FindIndex(h => h.Car == m.Car));
                log.Warn($"car {m.Car}: more than {MaxHeldForOwner} control inputs while it changes hands; the oldest dropped");
            }
            heldInputs.Add(m);
        }

        private void FlushHeldInputs(ICollection<uint> cars)
        {
            var ready = heldInputs.Where(m => cars.Contains(m.Car)).ToList();
            heldInputs.RemoveAll(m => cars.Contains(m.Car));
            foreach (var m in ready)
            {
                RelayInput(m);
            }
        }

        private byte[] ModBytes(byte from, string channel, byte[] payload) =>
            Bytes(new ModMessage { Player = from, Channel = channel, Payload = payload }.WriteToClient);

        /// <summary>Lost owners' trains granted from the owner's own checkpoint rather than the host's stale sim state.</summary>
        public int CheckpointsUsed => history.CheckpointsUsed;

        /// <summary>Checkpoints held (tests).</summary>
        internal int CheckpointCount => history.CheckpointCount;

        /// <summary>Mods' messages the host could not route: an owner's car or a player gone.</summary>
        public int ModUndeliverable { get; private set; }

        private void OnModToServer(PlayerInfo player, ModMessage m)
        {
            var channel = ModMessage.ChannelFor(m.Reliable, m.Payload);
            switch (m.Route)
            {
                case ModRoute.Host:
                    ModServer.Deliver(player.Id, m.Channel, m.Payload);
                    return;
                case ModRoute.All:
                    Broadcast(channel, ModBytes(player.Id, m.Channel, m.Payload), except: player.Id);
                    return;
                case ModRoute.Owner:
                    if (RelayToOwner(m.Car, channel, ModBytes(player.Id, m.Channel, m.Payload)))
                    {
                        return;
                    }
                    break;
                case ModRoute.Player:
                    if (m.Player == HostId || byId.ContainsKey(m.Player))
                    {
                        SendTo(m.Player, channel, ModBytes(player.Id, m.Channel, m.Payload));
                        return;
                    }
                    break;
            }
            if (ModUndeliverable++ == 0)
            {
                log.Warn($"mod message on {m.Channel} from player {player.Id}: no {(m.Route == ModRoute.Owner ? $"car {m.Car}" : $"player {m.Player}")}");
            }
        }

        private readonly Dictionary<(uint car, string key), (byte by, byte[] value)> carModStates = new Dictionary<(uint, string), (byte, byte[])>();
        private readonly Dictionary<string, byte[]> worldModStates = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        /// <summary>Car mod states refused: from a player not simulating the car, or for a car not here.</summary>
        public int ModStatesRefused { get; private set; }

        private void OnCarModState(PlayerInfo player, CarModState m)
        {
            // The player handing the car over still simulates it: its last state before the
            // release is the one the new owner continues from.
            // DvMp's own keys are the host's (SetCarStateAsHost): a player's would skip the host's checks.
            if (!Authority.IsSimulator(player.Id, m.Car) || m.Key.StartsWith(HostKeyPrefix, StringComparison.Ordinal))
            {
                if (ModStatesRefused++ == 0)
                {
                    log.Warn($"car {m.Car} mod state {m.Key} from player {player.Id}, who does not simulate it: refused");
                }
                return;
            }
            m.Player = player.Id;
            carModStates[(m.Car, m.Key)] = (player.Id, m.Value);
            Broadcast(Channel.Reliable, Bytes(m.Write), except: player.Id);
        }

        /// <summary>Car state keys only the host sets (<see cref="SetCarStateAsHost"/>).</summary>
        public const string HostKeyPrefix = "DvMp.";

        /// <summary>
        /// DvMp's own state of a car that the host decides, whoever simulates the car (its paint):
        /// kept, sent to joiners and dropped with the car like a mod's car state. Keys start with "DvMp.".
        /// </summary>
        public void SetCarStateAsHost(uint car, string key, byte[] value)
        {
            ModMessage.Check(key, value);
            if (!spawned.Contains(car))
            {
                return;
            }
            carModStates[(car, key)] = (HostId, value);
            Broadcast(Channel.Reliable, Bytes(new CarModState { Car = car, Key = key, Player = HostId, Value = value }.Write));
        }

        public void SetWorldModState(string key, byte[] value)
        {
            ModMessage.Check(key, value);
            worldModStates[key] = value;
            Broadcast(Channel.Reliable, Bytes(new WorldModState { Key = key, Value = value }.Write));
        }

        private void SendModStates(int peer)
        {
            foreach (var kv in worldModStates)
            {
                transport.Send(peer, Channel.Reliable, Bytes(new WorldModState { Key = kv.Key, Value = kv.Value }.Write));
            }
            foreach (var kv in carModStates)
            {
                transport.Send(peer, Channel.Reliable, Bytes(new CarModState { Car = kv.Key.car, Key = kv.Key.key, Player = kv.Value.by, Value = kv.Value.value }.Write));
            }
        }

        private ICustomizationWorld customizations;

        public ICustomizationWorld Customizations
        {
            get => customizations;
            set
            {
                if (customizations != null)
                {
                    customizations.LocalChanged -= OnCustomizationChanged;
                }
                customizations = value;
                if (customizations != null)
                {
                    customizations.LocalChanged += OnCustomizationChanged;
                }
            }
        }

        /// <summary>The host's own player changed one: every guest gets it.</summary>
        private void OnCustomizationChanged(string key, string data)
        {
            if (string.IsNullOrEmpty(key) || data == null || key.Length > CustomizationState.MaxKey || data.Length > CustomizationState.MaxData)
            {
                return;
            }
            BroadcastRemote(Channel.Reliable, Bytes(new CustomizationState { Key = key, Data = data }.Write));
        }

        private RequestResult OnCustomizeRequest(PlayerInfo player, NetReader args)
        {
            var m = CustomizationState.Read(args);
            if (customizations == null)
            {
                return RequestResult.Refuse("customizations are not shared in this session");
            }
            if (!customizations.Apply(m.Key, m.Data))
            {
                return RequestResult.Refuse($"no customization {m.Key} on the host");
            }
            BroadcastRemote(Channel.Reliable, Bytes(m.Write), except: player.Id);
            return RequestResult.Accept();
        }

        private IEconomy economy;

        public ItemHost ItemHost { get; }

        /// <summary>Hosting: the host's world items become networked (once, before players join).</summary>
        public void AdoptItems(IItemWorld world)
        {
            foreach (var id in ItemHost.Adopt(world))
            {
                Local.Items.HeldAtStart(id);
            }
        }

        public IEconomy Economy
        {
            get => economy;
            set
            {
                if (economy != null)
                {
                    economy.MoneyChanged -= OnMoneyChanged;
                    economy.LicensesChanged -= OnLicensesChanged;
                }
                economy = value;
                if (economy != null)
                {
                    economy.MoneyChanged += OnMoneyChanged;
                    economy.LicensesChanged += OnLicensesChanged;
                    walletWas = economy.Money;
                    // A save may hold money owed beside money (its registers' deposits count as money):
                    // the invariant holds from the start.
                    if (economy.Owed > 0 && economy.Money > 0)
                    {
                        OnMoneyChanged(economy.Money, 0);
                    }
                }
            }
        }

        public double Owed => economy?.Owed ?? 0;

        /// <summary>The shared wallet owes more than before (what it owes now).</summary>
        public event Action<double> OwesMore;

        private double walletWas;
        private bool repaying;

        private Wallet WalletMessage() => new Wallet { Money = economy.Money, Owed = economy.Owed };

        /// <summary>Test: the wallet is not sent while set (a guest spends from its older copy, as when spending at once).</summary>
        public bool TestHoldWallet { get; set; }

        /// <summary>Test: sends the wallet now.</summary>
        public void TestSendWallet() => BroadcastRemote(Channel.Reliable, Bytes(WalletMessage().Write));

        private void SendWallet()
        {
            if (!TestHoldWallet)
            {
                BroadcastRemote(Channel.Reliable, Bytes(WalletMessage().Write));
            }
        }

        private void OnMoneyChanged(double money) => OnMoneyChanged(money, walletWas);

        /// <summary>The wallet changed: earnings repay what it owes before they count; then everyone has it.</summary>
        private void OnMoneyChanged(double money, double was)
        {
            walletWas = money;
            if (repaying)
            {
                return;
            }
            double repay = OwedMoney.Repays(economy.Owed, money - was);
            if (repay > 0)
            {
                repaying = true;
                try
                {
                    economy.AddMoney(-repay);
                }
                finally
                {
                    repaying = false;
                }
                economy.Owed -= repay;
                log.Info($"{repay:0} of the shared wallet's earnings repaid what it owed; it owes {economy.Owed:0}");
            }
            SendWallet();
        }

        private void OnLicensesChanged() => BroadcastRemote(Channel.Reliable, Bytes(economy.Licenses().Write));

        private RequestResult OnMoneyRequest(PlayerInfo player, NetReader args)
        {
            double amount = args.Double();
            if (double.IsNaN(amount) || double.IsInfinity(amount) || Math.Abs(amount) > EconomyReplica.MaxAmount)
            {
                throw new MalformedMessageException("money amount");
            }
            if (economy == null)
            {
                return RequestResult.Refuse("money is not shared in this session");
            }
            if (amount >= 0)
            {
                if (!economy.AddMoney(amount))
                {
                    return RequestResult.Refuse("the host's game did not take the money");
                }
                log.Info($"player {player.Id}: {amount:+0} to the shared wallet, now {economy.Money:0}");
                return RequestResult.Accept();
            }
            var (paid, owed) = OwedMoney.Spend(economy.Money, -amount);
            if (paid > 0 && !economy.AddMoney(-paid))
            {
                transport.Send(player.Peer, Channel.Reliable, Bytes(WalletMessage().Write));
                return RequestResult.Refuse("the host's game did not take the money");
            }
            if (owed > 0)
            {
                economy.Owed += owed;
                log.Warn($"player {player.Id} spent {-amount:0}, {owed:0} beyond the shared wallet (spent at once elsewhere): it owes {economy.Owed:0}");
                SendWallet();
                OwesMore?.Invoke(economy.Owed);
            }
            log.Info($"player {player.Id}: {amount:+0;-0} to the shared wallet, now {economy.Money:0}");
            return RequestResult.Accept();
        }

        private RequestResult OnLicenseRequest(PlayerInfo player, NetReader args)
        {
            byte kind = args.Byte();
            string id = args.String();
            if (kind > (byte)LicenseKind.Garage || string.IsNullOrEmpty(id) || id.Length > 128)
            {
                throw new MalformedMessageException("license");
            }
            if (economy == null)
            {
                return RequestResult.Refuse("licenses are not shared in this session");
            }
            if (!economy.Acquire((LicenseKind)kind, id))
            {
                transport.Send(player.Peer, Channel.Reliable, Bytes(economy.Licenses().Write));
                return RequestResult.Refuse($"no {(LicenseKind)kind} {id}");
            }
            log.Info($"player {player.Id} acquired {(LicenseKind)kind} {id} for everyone");
            return RequestResult.Accept();
        }

        private RequestResult OnShopBuyRequest(PlayerInfo player, NetReader args)
        {
            string prefab = args.String();
            int amount = args.Int();
            if (string.IsNullOrEmpty(prefab) || prefab.Length > ItemInfo.MaxPrefab || amount <= 0 || amount > 1000)
            {
                throw new MalformedMessageException("shop purchase");
            }
            if (economy == null)
            {
                return RequestResult.Refuse("shops are not shared in this session");
            }
            // Two players taking the last one at once both have it: the stock counts both and
            // shows none left, rather than taking an item from a player.
            if (!economy.Bought(prefab, amount))
            {
                return RequestResult.Refuse($"no shop sells {prefab}");
            }
            log.Info($"player {player.Id} bought {amount} {prefab}");
            return RequestResult.Accept();
        }

        /// <summary>The host's turntables; null leaves turntables out. The host's own player turns them through its replica.</summary>
        public ITurntableWorld Turntables { get; set; }

        private IJobWorld jobs;

        public IJobWorld Jobs
        {
            get => jobs;
            set
            {
                if (jobs != null)
                {
                    jobs.ChainChanged -= OnChainChanged;
                    jobs.ChainRemoved -= OnChainRemoved;
                }
                jobs = value;
                if (jobs != null)
                {
                    jobs.ChainChanged += OnChainChanged;
                    jobs.ChainRemoved += OnChainRemoved;
                }
            }
        }

        /// <summary>Host: takes, completes or abandons a job for a player (the game's checks and calls).</summary>
        public Func<PlayerInfo, string, RequestResult> TakeJob, CompleteJob, AbandonJob;

        /// <summary>Where a joining player starts (the game keeps players' places by key); null leaves them where they loaded.</summary>
        public Func<PlayerInfo, PlayerState> PlaceFor { get; set; }

        /// <summary>A player left; their <see cref="PlayerInfo.LastState"/> is where they were (before the cars are taken over).</summary>
        public event Action<PlayerInfo> PlayerLeaving;

        private void OnLocalCargo(uint car, int cargo, float amount)
        {
            if (spawned.Contains(car))
            {
                BroadcastRemote(Channel.Reliable, Bytes(new CarCargo { Car = car, Cargo = cargo, Amount = amount }.Write));
            }
        }

        private void OnChainChanged(uint id, string json) => BroadcastRemote(Channel.Reliable, Bytes(new JobChain { Id = id, Json = json }.Write));

        private void OnChainRemoved(uint id) => BroadcastRemote(Channel.Reliable, Bytes(new JobChainRemoved { Id = id }.Write));

        private RequestResult OnJobRequest(PlayerInfo player, NetReader args, Func<PlayerInfo, string, RequestResult> handler, string what)
        {
            string jobId = args.String();
            if (string.IsNullOrEmpty(jobId) || jobId.Length > 64)
            {
                throw new MalformedMessageException("job ID");
            }
            return handler == null ? RequestResult.Refuse($"{what} is not available in this session") : handler(player, jobId);
        }

        public IJunctionWorld Junctions
        {
            get => junctions;
            set
            {
                if (junctions != null)
                {
                    junctions.LocalSwitched -= OnHostSwitched;
                }
                junctions = value;
                if (junctions != null)
                {
                    junctions.LocalSwitched += OnHostSwitched;
                }
            }
        }

        /// <summary>The host player's name, as the others see it.</summary>
        public string HostName
        {
            get => byId[HostId].Name;
            set => byId[HostId].Name = value;
        }

        /// <summary>The last world event's sequence number.</summary>
        public uint WorldSeq => worldSeq;

        public TimeSkipPolicy TimeSkip { get; set; } = TimeSkipPolicy.Anyone;

        public bool FastTravelSkipsTime { get; set; }

        /// <summary>The host's game clock; null leaves game time out of the session (tests).</summary>
        public IGameClock GameClock { get; set; }

        public OwnershipAuthority Authority { get; }

        public LocalReplica Local { get; }

        public IReadOnlyDictionary<byte, PlayerInfo> Players => byId;

        public int RoundTripMs(byte id) =>
            id != HostId && byId.TryGetValue(id, out var player) ? transport.RoundTripMs(player.Peer) : -1;

        /// <summary>
        /// Removes a guest from the session (a mod's kick, MPAPI's <c>KickPlayer</c>): the guest is
        /// told <paramref name="reason"/> as a refusal, and leaves as any disconnect does. False for
        /// the host or a player not here.
        /// </summary>
        public bool Kick(byte player, string reason)
        {
            if (player == HostId || !byId.TryGetValue(player, out var p))
            {
                return false;
            }
            p.Kicked = true;
            Refuse(p.Peer, string.IsNullOrEmpty(reason) ? "The host removed you from the session." : reason, "kicked");
            return true;
        }

        public IReadOnlyDictionary<string, int> Failures => failures;

        public double HostTime => now;

        public uint AllocateNetId() => nextNetId++;

        /// <summary>Announces cars the host's game created; the world must already know their NetIds.</summary>
        public void AnnounceSpawn(IEnumerable<uint> cars)
        {
            var m = new SpawnCars();
            foreach (var id in cars)
            {
                var car = world.Describe(id);
                spawned.Add(id);
                Authority.RegisterCar(id, HostId);
                Local.AddLocalCar(id, car.Livery, HostId);
                history.Observe(car.State, now);
                m.Cars.Add((car, HostId));
            }
            var ids = new HashSet<uint>(m.Cars.Select(c => c.car.State.NetId));
            m.Couplings.AddRange(world.GetCouplings().Where(c => ids.Contains(c.a.Car) || ids.Contains(c.b.Car)));
            writer.Reset();
            m.Write(writer);
            BroadcastRemote(Channel.Reliable, writer.ToArray());
            Local.Controls.SendFullState(ids);
        }

        /// <summary>Announces cars the host's game removed; they are gone from the host's world already.</summary>
        public void AnnounceDelete(IEnumerable<uint> cars)
        {
            var m = new DeleteCars();
            foreach (var id in cars)
            {
                if (!spawned.Remove(id))
                {
                    continue;
                }
                Authority.RemoveCar(id);
                CrewCarRemoved?.Invoke(id);
                history.Forget(id);
                Local.Forget(id);
                heldForOwner.Remove(id);
                heldInputs.RemoveAll(m => m.Car == id);
                foreach (var key in new List<(uint car, string key)>(carModStates.Keys))
                {
                    if (key.car == id)
                    {
                        carModStates.Remove(key);
                    }
                }
                foreach (var p in byPeer.Values)
                {
                    p.SentCars.Remove(id);
                    p.SentReadouts.Remove(id);
                }
                m.Cars.Add(id);
            }
            if (m.Cars.Count > 0)
            {
                BroadcastRemote(Channel.Reliable, Bytes(m.Write));
                log.Info($"deleted cars [{string.Join(",", m.Cars)}]");
            }
        }

        /// <summary>Whether a car is networked in this session.</summary>
        public bool IsNetworked(uint car) => spawned.Contains(car);

        internal event Action<uint> CrewCarRemoved;
        public Func<uint, bool> HasDrivingControls { get; set; }
        internal Func<byte, uint, bool> ReadyEngineer;
        private readonly DrivingHandover handover;

        public void Tick()
        {
            now = clock();
            // A train released or taken over while messages are read is as of now, not of the last tick.
            Local.SeedHostTime(now);
            PublishPresenceRule();
            CheckVote();
            foreach (var player in byId.Values)
            {
                SendWaitingInputs(player);
            }
            transport.Poll();
            Drain();
            foreach (var t in Authority.Update(world.GetTrainsets(), now))
            {
                Isolated("transfer", () => Execute(t));
            }
            Drain();
            handover.Tick();
            CrewJobs.Tick();
            foreach (var kv in awaitingHello.Where(kv => now - kv.Value > HelloTimeout).ToList())
            {
                awaitingHello.Remove(kv.Key);
                transport.Disconnect(kv.Key, "no hello");
            }
            if (now - cachedSaveAt > SaveReuseSeconds)
            {
                cachedSave = null;
                cachedFailure = null;
            }
            foreach (var kv in fetching.Where(kv => now - kv.Value > FetchTimeout).ToList())
            {
                fetching.Remove(kv.Key);
                transport.Disconnect(kv.Key, "fetch took too long");
            }
            foreach (var (index, angle, lease) in leases.Lapsed(now))
            {
                log.Info($"turntable {index} lease {lease} lapsed at {angle:F1} degrees");
                Broadcast(Channel.Reliable, Bytes(new TurntableAngle { Index = index, Angle = angle, By = HostId, Final = true, Lease = lease }.Write));
            }
            if (GameClock != null && now >= nextTime)
            {
                nextTime = now + TimeInterval;
                BroadcastRemote(Channel.Unreliable, Bytes(TimeNow(TimeReason.Tick).Write));
            }
            Local.Tick(now);
            ReportStreams();
            ItemHost.Watch(now);
            if (economy != null && now >= nextStock)
            {
                nextStock = now + StockInterval;
                var stock = economy.Stock();
                if (stock != null && !stock.SameAs(sentStock))
                {
                    sentStock = stock;
                    BroadcastRemote(Channel.Reliable, Bytes(stock.Write));
                }
            }
            Drain();
        }

        private TimeSet TimeNow(TimeReason reason) => new TimeSet { Ticks = GameClock.Now, Rate = GameClock.Rate, HostTime = now, Reason = reason };

        private void Drain()
        {
            for (int guard = 0; guard < 1000 && (toHost.Count > 0 || toLocal.Count > 0); guard++)
            {
                if (toHost.Count > 0)
                {
                    var data = toHost.Dequeue();
                    Isolated("host player", () => FromPlayer(byId[HostId], data));
                }
                if (toLocal.Count > 0)
                {
                    var data = toLocal.Dequeue();
                    Isolated("local replica", () => Local.Handle(data));
                }
            }
        }

        public const int MaxFailuresPerSecond = 50;

        private readonly Dictionary<int, (double second, int count)> peerFailures = new Dictionary<int, (double, int)>();

        /// <summary>
        /// One message from a peer, isolated: a bad message is counted under its exception type.
        /// A peer that has not joined is closed at its first bad message; a player, when its bad
        /// messages pass <see cref="MaxFailuresPerSecond"/>.
        /// </summary>
        private void OnPeerMessage(int peer, Channel channel, byte[] data)
        {
            try
            {
                OnReceived(peer, data);
            }
            catch (Exception e)
            {
                string type = data != null && data.Length > 0 ? ((MsgType)data[0]).ToString() : "empty";
                string key = "peer messages: " + type + " " + e.GetType().Name;
                failures.TryGetValue(key, out var n);
                failures[key] = n + 1;
                if (n < 5 || n % 100 == 0)
                {
                    log.Warn($"peer {peer} ({type}): {(n < 3 ? e.ToString() : e.GetType().Name + ": " + e.Message)} (failure {n + 1})");
                }
                if (!byPeer.ContainsKey(peer))
                {
                    awaitingHello.Remove(peer);
                    transport.Disconnect(peer, "bad hello");
                    return;
                }
                double second = Math.Floor(now);
                peerFailures.TryGetValue(peer, out var f);
                f = f.second == second ? (second, f.count + 1) : (second, 1);
                peerFailures[peer] = f;
                if (f.count > MaxFailuresPerSecond)
                {
                    log.Warn($"peer {peer}: more than {MaxFailuresPerSecond} bad messages in a second; disconnected");
                    if (byPeer.TryGetValue(peer, out var offender)) offender.Kicked = true;
                    transport.Disconnect(peer, "too many bad messages");
                }
            }
        }

        private void Isolated(string where, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                failures.TryGetValue(where, out var n);
                failures[where] = n + 1;
                if (n < 5 || n % 100 == 0)
                {
                    log.Warn($"{where}: {(n < 3 ? e.ToString() : e.GetType().Name + ": " + e.Message)} (failure {n + 1})");
                }
            }
        }

        private void SendTo(byte player, Channel channel, byte[] data)
        {
            if (player == HostId)
            {
                toLocal.Enqueue(data);
            }
            else if (byId.TryGetValue(player, out var p))
            {
                transport.Send(p.Peer, channel, data);
            }
        }

        private void BroadcastRemote(Channel channel, byte[] data, byte except = byte.MaxValue)
        {
            foreach (var p in byPeer.Values)
            {
                if (p.Id != except)
                {
                    transport.Send(p.Peer, channel, data);
                }
            }
        }

        private void Broadcast(Channel channel, byte[] data, byte except = byte.MaxValue)
        {
            BroadcastRemote(channel, data, except);
            if (except != HostId)
            {
                toLocal.Enqueue(data);
            }
        }

        private byte[] Bytes(Action<NetWriter> write)
        {
            writer.Reset();
            write(writer);
            return writer.ToArray();
        }

        private void Execute(Transfer t)
        {
            log.Info($"ownership: {t}");
            switch (t.Kind)
            {
                case TransferKind.Begin:
                    // Poll may have spent time preparing a join before echoing a renewal.
                    if (byId.TryGetValue(t.From, out var sender))
                    {
                        t.ForceAfter = Math.Max(t.ForceAfter, sender.LeaseDeadline);
                    }
                    var release = new Release { Epoch = t.Epoch, To = t.To };
                    release.Cars.AddRange(t.Cars);
                    SendTo(t.From, Channel.Reliable, Bytes(release.Write));
                    Broadcast(Channel.Reliable, Bytes(OwnerMessage(t, pending: true).Write));
                    break;
                case TransferKind.Retarget:
                    Broadcast(Channel.Reliable, Bytes(OwnerMessage(t, pending: true).Write));
                    break;
                case TransferKind.GrantFromLast:
                    var grant = new Handoff { Type = MsgType.Grant, Epoch = t.Epoch, HostTime = now };
                    foreach (var id in t.Cars)
                    {
                        var s = LastKnown(id, t.Epoch);
                        if (s != null)
                        {
                            grant.States.Add(s);
                        }
                    }
                    Authority.CompleteForced(t);
                    FinishGrant(t, grant, CouplingState.Capture(t.Cars, world.GetCouplings()));
                    break;
            }
        }

        /// <summary>
        /// A car's newest state the host has for a grant without its owner's release: the owner's
        /// last snapshot (its pose, speed and damage) over its last checkpoint (its simulation),
        /// else the host's own copy; null for a car gone or never spawned.
        /// </summary>
        private CarState LastKnown(uint id, uint epoch)
        {
            if (!spawned.Contains(id))
            {
                return null;
            }
            var s = history.Recover(id);
            if (s == null)
            {
                if (!world.HasCar(id))
                {
                    return null;
                }
                s = world.Capture(id, handoff: true);
            }
            s.Epoch = epoch;
            Local.Controls.LetGo(s);
            return s;
        }

        private static OwnerChanged OwnerMessage(Transfer t, bool pending)
        {
            var m = new OwnerChanged { Epoch = t.Epoch, Owner = t.To, Pending = pending };
            m.Cars.AddRange(t.Cars);
            return m;
        }

        public bool TestBarriers { get; set; }

        private void OnPeerDisconnected(int peer, string reason)
        {
            peerFailures.Remove(peer);
            fetching.Remove(peer);
            awaitingHello.Remove(peer);
            if (!byPeer.TryGetValue(peer, out var player))
            {
                return;
            }
            // Its last moves count, also those for a train still changing hands, but not what it held down.
            SendWaitingInputs(player, all: true);
            heldInputs.RemoveAll(m => m.Sender == player.Id && Local.Controls.WithoutHolds(m) == null);
            byPeer.Remove(peer);
            byId.Remove(player.Id);
            HoldPlace(player);
            nextProposal.Remove(player.Id);
            EndVote("Time vote canceled. A player left.");
            log.Info($"player {player.Id} left: {reason}");
            try
            {
                PlayerLeaving?.Invoke(player);
            }
            catch (Exception e)
            {
                log.Warn($"player {player.Id} leaving: {e.GetBaseException().Message}");
            }
            Authority.PlayerLeft(player.Id, now, player.LeaseDeadline);
            leases.PlayerLeft(player.Id, now);
            ItemHost.PlayerLeft(player);
            foreach (var b in barriers.Values)
            {
                b.Remove(player.Id);
            }
            Broadcast(Channel.Reliable, SimpleMessages.Player(MsgType.PlayerLeft, player.Id, player.Name));
        }

        private void FromPlayer(PlayerInfo player, byte[] data)
        {
            var r = new NetReader(data);
            var type = (MsgType)r.Byte();
            switch (type)
            {
                case MsgType.SimulationLease:
                    // Reply on the Release stream. A renewal issued after a transfer began
                    // can only reach that guest after it has stopped the transferred cars.
                    var stamp = r.Double();
                    player.LeaseDeadline = clock() + OwnershipSettings.LeaseSeconds + OwnershipSettings.LeaseGuard;
                    transport.Send(player.Peer, Channel.Reliable, SimpleMessages.SimulationLease(stamp));
                    break;
                case MsgType.Ping:
                    transport.Send(player.Peer, Channel.Unreliable, SimpleMessages.Pong(r.Double(), clock()));
                    break;
                case MsgType.Snapshot:
                    OnSnapshot(player, Snapshot.Read(r));
                    break;
                case MsgType.Checkpoint:
                    foreach (var s in Handoff.Read(type, r).States)
                    {
                        if (player.Id != HostId && Authority.AcceptsState(player.Id, s.NetId, s.Epoch) && spawned.Contains(s.NetId))
                        {
                            history.Checkpoint(s);
                        }
                    }
                    break;
                case MsgType.Released:
                    OnReleased(player, Handoff.Read(type, r));
                    break;
                case MsgType.Topology:
                    OnTopology(player, Topology.Read(type, r));
                    break;
                case MsgType.TopologyRequest:
                    var req = Topology.Read(type, r);
                    if (!Authority.TryGet(req.A.Car, out var o) || o.Pending)
                    {
                        log.Info($"topology request {req.A} from {player.Id} dropped: car unknown or in transfer");
                        break;
                    }
                    req.Sender = player.Id;
                    SendTo(o.Owner, Channel.Reliable, Bytes(req.Write));
                    break;
                case MsgType.ClaimDrive:
                    Authority.Claim(player.Id, r.UInt(), now);
                    break;
                case MsgType.HoldTrain:
                    var held = r.UInt();
                    if (!Authority.Hold(player.Id, held, now))
                    {
                        log.Warn($"player {player.Id}'s hold on car {held} refused (held by another, no such car, or too many)");
                    }
                    break;
                case MsgType.ReleaseTrain:
                    Authority.Unhold(player.Id, r.UInt());
                    break;
                case MsgType.ControlInput:
                    OnControlInput(player, ControlInput.Read(r));
                    break;
                case MsgType.ControlState:
                    var state = ControlState.Read(r);
                    if (!Authority.TryGet(state.Car, out var stateOwner) || stateOwner.Owner != player.Id || stateOwner.Epoch != state.Epoch)
                    {
                        break;
                    }
                    state.Sender = player.Id;
                    state.Acks.RemoveAll(ObsoleteAck);
                    if (player.Id != HostId)
                    {
                        history.Controls(state);
                    }
                    Broadcast(Channel.Reliable, Bytes(state.Write), except: player.Id);
                    break;
                case MsgType.Readouts:
                    OnReadouts(player, Readouts.Read(r));
                    break;
                case MsgType.RefreshControls:
                    // A follower whose controls differ from the owner's; a pending grant sends them all anyway.
                    var differs = r.UInt();
                    if (Authority.TryGet(differs, out var asked) && !asked.Pending && asked.Owner != player.Id)
                    {
                        SendTo(asked.Owner, Channel.Reliable, SimpleMessages.Claim(MsgType.RefreshControls, differs));
                    }
                    break;
                case MsgType.ReleaseDrive:
                    Authority.Unclaim(player.Id);
                    break;
                case MsgType.CarsMissing:
                    OnCarsMissing(player, CarsMissing.Read(r));
                    break;
                case MsgType.Request:
                    OnRequest(player, Request.Read(r));
                    break;
                case MsgType.ModToServer:
                    OnModToServer(player, ModMessage.ReadToServer(r));
                    break;
                case MsgType.CarModState:
                    OnCarModState(player, CarModState.Read(r));
                    break;
                case MsgType.TurntableAngle:
                    var angle = TurntableAngle.Read(r);
                    angle.By = player.Id;
                    if (!leases.Heard(angle.Index, player.Id, angle.Lease, angle.Angle, now))
                    {
                        break;
                    }
                    if (angle.Final)
                    {
                        leases.Remove(angle.Index);
                    }
                    Broadcast(angle.Final ? Channel.Reliable : Channel.Unreliable, Bytes(angle.Write), except: player.Id);
                    break;
                case MsgType.PlayerStates:
                    var states = PlayerStates.Read(r);
                    if (states.States.Count != 1)
                    {
                        throw new MalformedMessageException($"player {player.Id} sent {states.States.Count} player states");
                    }
                    states.States[0].Player = player.Id;
                    player.Position = AbsolutePosition(states.States[0]);
                    player.LastState = states.States[0].Clone();
                    player.LastPoseAt = now;
                    player.Streams.Position();
                    player.Streams.Stamp(states.HostTime - now);
                    states.HostTime = WithinReason(states.HostTime);
                    Broadcast(Channel.Unreliable, Bytes(states.Write), except: player.Id);
                    break;
                case MsgType.TestBarrier:
                    if (!TestBarriers)
                    {
                        throw new MalformedMessageException("test barriers are off in this session");
                    }
                    OnBarrier(player.Id, r.String() ?? throw new MalformedMessageException("barrier without a name"));
                    break;
                default:
                    if (!ItemHost.FromPlayer(player, type, r))
                    {
                        throw new MalformedMessageException($"unexpected {type} from player {player.Id}");
                    }
                    break;
            }
        }

        private void OnSnapshot(PlayerInfo player, Snapshot m)
        {
            if (player.Id != HostId)
            {
                player.Streams.Stamp(m.HostTime - now);
                m.HostTime = WithinReason(m.HostTime);
            }
            var accepted = new Snapshot { Sender = player.Id, Sequence = m.Sequence, HostTime = m.HostTime };
            foreach (var s in m.States)
            {
                string refusal = Authority.StateRefusal(player.Id, s.NetId, s.Epoch);
                if (refusal == null)
                {
                    accepted.States.Add(s);
                    history.Observe(s, m.HostTime);
                }
                else if (player.Id != HostId)
                {
                    player.Streams.DroppedState(refusal, NameOf(s.NetId));
                }
                if (player.Id != HostId)
                {
                    player.Streams.State();
                }
            }
            if (accepted.States.Count == 0)
            {
                return;
            }
            if (player.Id != HostId)
            {
                toLocal.Enqueue(Bytes(accepted.Write));
            }
            foreach (var receiver in byPeer.Values)
            {
                if (receiver.Id == player.Id)
                {
                    continue;
                }
                var forReceiver = new Snapshot { Sender = accepted.Sender, Sequence = accepted.Sequence, HostTime = accepted.HostTime };
                foreach (var s in accepted.States)
                {
                    if (Interest.ShouldSend(receiver.SentCars, receiver.Position, s, m.HostTime))
                    {
                        forReceiver.States.Add(s);
                    }
                }
                if (forReceiver.States.Count > 0)
                {
                    transport.Send(receiver.Peer, Channel.Unreliable, Bytes(forReceiver.Write));
                }
            }
        }

        /// <summary>A guest's stamp this far behind host time (s) at most is taken as it is.</summary>
        public const double StampBehind = 5;

        /// <summary>A guest's stamp this far ahead of host time (s) at most is taken as it is.</summary>
        public const double StampAhead = 1;

        /// <summary>
        /// A guest's host-time stamp, kept within reason: a far-future stamp would freeze what it
        /// stamps for everyone (newer samples would all look older), a far-past one would be drawn
        /// late. Each guest's stream report logs how far its stamps were off.
        /// </summary>
        private double WithinReason(double stamp) =>
            double.IsNaN(stamp) ? now : Math.Min(Math.Max(stamp, now - StampBehind), now + StampAhead);

        /// <summary>The game's name for a car (its number), for the log; set by the game.</summary>
        public Func<uint, string> CarName { get; set; }

        private string NameOf(uint car)
        {
            string name = null;
            try
            {
                name = CarName?.Invoke(car);
            }
            catch (Exception)
            {
            }
            return string.IsNullOrEmpty(name) ? $"car {car}" : $"{name} ({car})";
        }

        private double nextStreamReport;

        /// <summary>Once a minute per guest, when something was wrong: what the host heard of its streams.</summary>
        private void ReportStreams()
        {
            if (now < nextStreamReport)
            {
                return;
            }
            nextStreamReport = now + 1;
            foreach (var p in byPeer.Values)
            {
                bool ownsCars = Authority.Cars.Values.Any(o => o.Owner == p.Id);
                string line = p.Streams.Due(now, ownsCars);
                if (line != null)
                {
                    log.Info($"player {p.Id} '{p.Name}' streams {line}");
                }
            }
        }

        /// <summary>A player's absolute position: on foot as sent, riding at their car's last known place.</summary>
        private Vec3? AbsolutePosition(PlayerState s)
        {
            if (s.Car == 0)
            {
                return s.Position;
            }
            return history.Latest(s.Car)?.Position;
        }

        // An in-flight state or a saved checkpoint may still name the previous occupant of a slot.
        private bool ObsoleteAck((byte player, uint seq) ack) =>
            !byId.TryGetValue(ack.player, out var player) || ack.seq <= player.InputBaseline || ack.seq > lastInputs[ack.player];

        public const int MaxInputsPerSecond = 600;

        /// <summary>The most inputs of one player that wait; past it they are dropped.</summary>
        public const int MaxWaitingInputs = 1200;

        /// <summary>Inputs that may have been lost to a failure here before one is out of order.</summary>
        private const uint MaxInputsMissed = 1024;

        private void OnControlInput(PlayerInfo player, ControlInput m)
        {
            // Numbered one by one from the baseline: a number far ahead would leave none for whoever gets this place next.
            player.InputsHeard++;
            if (m.Seq > (ulong)player.InputBaseline + player.InputsHeard + MaxInputsMissed)
            {
                return;
            }
            if (!spawned.Contains(m.Car))
            {
                return;
            }
            if (m.Seq <= lastInputs[player.Id] || player.WaitingInputs.Count >= MaxWaitingInputs)
            {
                return;
            }
            lastInputs[player.Id] = m.Seq;
            m.Sender = player.Id;
            player.WaitingInputs.Enqueue(m);
            SendWaitingInputs(player);
        }

        private void SendWaitingInputs(PlayerInfo player, bool all = false)
        {
            player.InputAllowance = Math.Min(MaxInputsPerSecond, player.InputAllowance + Math.Max(0, now - player.InputAllowanceAt) * MaxInputsPerSecond);
            player.InputAllowanceAt = now;
            while (player.WaitingInputs.Count > 0 && (all || player.InputAllowance >= 1))
            {
                player.InputAllowance--;
                RelayInput(player.WaitingInputs.Dequeue());
            }
        }

        /// <summary>Readouts of a car beyond <see cref="Interest.Near"/>, heard but not read, go this seldom (s).</summary>
        public const double FarReadoutInterval = 0.4;

        /// <summary>Readouts passed on to guests, all together (for tests).</summary>
        public long ReadoutsSent { get; private set; }

        /// <summary>The owner's readouts go to players near enough to see them.</summary>
        private void OnReadouts(PlayerInfo player, Readouts m)
        {
            if (!Authority.TryGet(m.Car, out var o) || o.Owner != player.Id || o.Epoch != m.Epoch)
            {
                return;
            }
            m.Sender = player.Id;
            m.HostTime = WithinReason(m.HostTime);
            var data = Bytes(m.Write);
            if (player.Id != HostId)
            {
                toLocal.Enqueue(data);
            }
            var car = history.Latest(m.Car);
            foreach (var receiver in byPeer.Values)
            {
                if (receiver.Id == player.Id)
                {
                    continue;
                }
                float distance = car != null && receiver.Position.HasValue ? Vec3.Distance(receiver.Position.Value, car.Position) : 0;
                if (distance > Interest.Medium)
                {
                    continue;
                }
                if (distance > Interest.Near && m.Digest == 0 && !m.Edge && receiver.SentReadouts.TryGetValue(m.Car, out var sent) && now - sent < FarReadoutInterval && now >= sent)
                {
                    continue;
                }
                receiver.SentReadouts[m.Car] = now;
                ReadoutsSent++;
                transport.Send(receiver.Peer, Channel.Unreliable, data);
            }
        }

        /// <summary>The spawn of <paramref name="ids"/> as the host has them now: each with its owner and epoch, and their couplings.</summary>
        private SpawnCars SpawnOf(IEnumerable<uint> ids)
        {
            var spawn = new SpawnCars();
            var listed = new HashSet<uint>();
            foreach (var carId in ids)
            {
                if (!Authority.TryGet(carId, out var o) || !world.HasCar(carId) || !listed.Add(carId))
                {
                    continue;
                }
                var car = world.Describe(carId);
                car.State = (history.Latest(carId) ?? car.State).Clone();
                car.State.Epoch = o.Epoch;
                spawn.Cars.Add((car, o.Owner));
            }
            spawn.Couplings.AddRange(world.GetCouplings().Where(c => listed.Contains(c.a.Car) || listed.Contains(c.b.Car)));
            return spawn;
        }

        private void OnCarsMissing(PlayerInfo player, CarsMissing m)
        {
            var known = m.Cars.Where(spawned.Contains).Distinct().ToList();
            if (m.Found)
            {
                foreach (var id in known)
                {
                    // A car's original controls could arrive while it had no layout. A pending
                    // grant already schedules a full state when the receiver starts simulation.
                    if (Authority.Lacks(player.Id, id) && Authority.TryGet(id, out var owner) && !owner.Pending)
                    {
                        SendTo(owner.Owner, Channel.Reliable, SimpleMessages.Claim(MsgType.RefreshControls, id));
                    }
                }
                Authority.Found(player.Id, known);
                log.Info($"player {player.Id}'s game has [{string.Join(",", known)}] again");
                return;
            }
            var back = Authority.Missing(player.Id, m.Epoch, known, now);
            log.Warn(m.Epoch == 0
                ? $"player {player.Id}'s game could not spawn cars [{string.Join(",", known)}]: their spawn sent again"
                : $"player {player.Id}'s game lacks granted cars [{string.Join(",", known)}] (epoch {m.Epoch}): [{string.Join(",", back)}] back to the host, and their spawn sent again");
            if (known.Count > 0)
            {
                SendTo(player.Id, Channel.Reliable, Bytes(SpawnOf(known).Write));
            }
        }

        private void OnReleased(PlayerInfo player, Handoff m)
        {
            var t = Authority.OnReleased(player.Id, m.Epoch);
            if (t == null)
            {
                log.Info($"stale release epoch {m.Epoch} from {player.Id}");
                return;
            }
            if (player.Id != HostId)
            {
                m.HostTime = WithinReason(m.HostTime);
            }
            // The grant carries exactly the transfer's cars, each once: the releasing game's state
            // where it sent one, else the host's newest (a car missing from that game's world would
            // otherwise be owned by the receiver and simulated nowhere). Other cars it sent are dropped.
            var sent = new Dictionary<uint, CarState>();
            foreach (var s in m.States)
            {
                if (t.Cars.Contains(s.NetId) && !sent.ContainsKey(s.NetId))
                {
                    sent[s.NetId] = s;
                }
            }
            if (sent.Count != m.States.Count)
            {
                log.Warn($"release epoch {m.Epoch} from {player.Id}: {m.States.Count - sent.Count} states for cars not in [{string.Join(",", t.Cars)}] (or repeated) dropped");
            }
            var grant = new Handoff { Type = MsgType.Grant, Epoch = t.Epoch, HostTime = m.HostTime };
            foreach (var id in t.Cars)
            {
                if (sent.TryGetValue(id, out var s))
                {
                    s.Epoch = t.Epoch;
                    grant.States.Add(s);
                }
                else if (LastKnown(id, t.Epoch) is CarState known)
                {
                    log.Warn($"release epoch {m.Epoch} from {player.Id}: no state for car {id}; granted from the host's last");
                    grant.States.Add(known);
                }
            }
            // Omitted cars have no authoritative link information from this sender.
            FinishGrant(t, grant, CouplingState.Capture(sent.Keys, m.Couplings));
        }

        /// <summary>
        /// A horn whose holder left while the car changed hands: the new owner heard of the player
        /// leaving before it got the car, so nobody else would let it go.
        /// </summary>
        private void LetGoOfTheDeparted(CarState s)
        {
            if (s.Controls == null || s.ControlHolders == null)
            {
                return;
            }
            foreach (var (index, player) in s.ControlHolders)
            {
                if (!byId.ContainsKey(player) && index < s.Controls.Length)
                {
                    Local.Controls.LetGo(s, index);
                }
            }
            s.ControlHolders.RemoveAll(h => !byId.ContainsKey(h.player));
        }

        private void FinishGrant(Transfer t, Handoff grant, CouplingState links)
        {
            foreach (var s in grant.States)
            {
                s.ControlAcks?.RemoveAll(ObsoleteAck);
                LetGoOfTheDeparted(s);
                history.Granted(s, t.To != HostId);
            }
            if (links.Cars.Count > 1)
            {
                Broadcast(Channel.Reliable, Bytes(links.Write));
            }
            SendTo(t.To, Channel.Reliable, Bytes(grant.Write));
            Broadcast(Channel.Reliable, Bytes(OwnerMessage(t, pending: false).Write));
            FlushHeldForOwner(t.Cars);
            FlushHeldInputs(t.Cars);
        }

        private void OnTopology(PlayerInfo player, Topology m)
        {
            if (!spawned.Contains(m.A.Car) || !spawned.Contains(m.B.Car))
            {
                // The game uncouples a car it deletes, and the host's own uncouple arrives here
                // after the delete went out (items-6): every machine deletes the car anyway.
                log.Info($"topology {m.Action} {m.A}-{m.B} from {player.Id}: a car is gone");
                return;
            }
            // A change made before the release travels ahead of Released on this stream.
            // Preserve its specific action (a break tears the hoses) even during handback.
            if (!Authority.AcceptsTopology(player.Id, m.A.Car, m.EpochA, m.B.Car, m.EpochB))
            {
                log.Warn($"topology {m.Action} {m.A}-{m.B} from {player.Id} refused: not the owner of both");
                return;
            }
            m.Sender = player.Id;
            Broadcast(Channel.Reliable, Bytes(m.Write), except: player.Id);
            log.Info($"topology {m.Action} {m.A}-{m.B} by {player.Id}");
        }

        private RequestResult OnTimeSkip(PlayerInfo player, NetReader args)
        {
            CheckVote();
            double seconds = args.Double();
            byte kind = args.Byte();
            if (kind > (byte)TimeSkipKind.FastTravel)
            {
                return RequestResult.Refuse($"unknown time skip kind {kind}");
            }
            if (GameClock == null)
            {
                return RequestResult.Refuse("this session does not keep game time");
            }
            if (kind == (byte)TimeSkipKind.FastTravel && !FastTravelSkipsTime)
            {
                // Not a refusal: the travel itself goes ahead, and nobody needs a notice about it.
                return RequestResult.Accept();
            }
            if (player.Id != HostId && TimeSkip == TimeSkipPolicy.HostOnly)
            {
                return RequestResult.Refuse("only the host can skip time in this session");
            }
            if (double.IsNaN(seconds) || seconds <= 0 || seconds > MaxSkipSeconds)
            {
                return RequestResult.Refuse($"a skip of {seconds} s is out of range");
            }
            if (player.Id != HostId && Policy.RequireTimeVote)
                return Propose(player.Id, seconds, (TimeSkipKind)kind);
            return ApplySkip(player.Id, seconds);
        }

        private RequestResult ApplySkip(byte player, double seconds)
        {
            long from = GameClock.Now;
            GameClock.Advance(seconds);
            if (GameClock.Now == from)
            {
                return RequestResult.Refuse("the host's time of day is fixed right now, so time cannot be skipped");
            }
            if (player == HostId) EndVote("Time vote canceled. The host skipped time.");
            BroadcastSkip(from, player);
            return RequestResult.Accept();
        }

        /// <summary>
        /// The host's game already skipped time on its own (the host's player slept or fast
        /// travelled, applied at once so the game's own bookkeeping sees it): tell everyone.
        /// </summary>
        public void OnHostSkipped(long fromTicks)
        {
            // A skip that did not move the clock (time of day fixed) is not news.
            if (GameClock != null && GameClock.Now != fromTicks)
            {
                EndVote("Time vote canceled. The host skipped time.");
                BroadcastSkip(fromTicks, HostId);
            }
        }

        private void BroadcastSkip(long fromTicks, byte by)
        {
            // A host skip comes from the game's Update, after this frame's tick went out at the
            // same `now`: stamp it later, so that tick cannot be taken as newer than the skip.
            now = Math.Max(now, clock());
            var skip = TimeNow(TimeReason.Skip);
            skip.FromTicks = fromTicks;
            skip.By = by;
            Broadcast(Channel.Reliable, Bytes(skip.Write));
            log.Info($"player {by} skipped {(skip.Ticks - fromTicks) / (double)TimeSpan.TicksPerSecond:F0} game seconds");
        }

        private JunctionState JunctionSnapshot()
        {
            var state = new JunctionState { Seq = worldSeq, Branches = new byte[junctions.Count] };
            for (int i = 0; i < state.Branches.Length; i++)
            {
                state.Branches[i] = junctions.Selected(i);
            }
            return state;
        }

        private RequestResult OnJunctionSwitch(PlayerInfo player, NetReader args)
        {
            var a = SwitchArgs.Read(args);
            if (junctions == null)
            {
                return RequestResult.Refuse("this session does not share junctions");
            }
            if (a.Index < 0 || a.Index >= junctions.Count || a.Branch >= junctions.Branches(a.Index))
            {
                return RequestResult.Refuse($"no junction {a.Index} branch {a.Branch}");
            }
            if (junctions.Selected(a.Index) != a.Branch)
            {
                applyingJunction = true;
                try
                {
                    junctions.Apply(a.Index, a.Branch, a.Mode);
                }
                finally
                {
                    applyingJunction = false;
                }
                BroadcastJunction(a.Index, a.Branch, a.Mode, player.Id);
            }
            return RequestResult.Accept();
        }

        private void OnHostSwitched(int index, byte branch, SwitchMode mode)
        {
            if (!applyingJunction)
            {
                BroadcastJunction(index, branch, mode, HostId);
            }
        }

        private void BroadcastJunction(int index, byte branch, SwitchMode mode, byte by)
        {
            var e = new JunctionEvent { Seq = ++worldSeq, Index = index, Branch = branch, Mode = mode, By = by };
            BroadcastRemote(Channel.Reliable, Bytes(e.Write));
        }

        private RequestResult OnTurntableLease(PlayerInfo player, NetReader args)
        {
            int index = args.UShort();
            if (Turntables == null || index >= Turntables.Count)
            {
                return RequestResult.Refuse($"no turntable {index}");
            }
            if (leases.TryTake(index, player.Id, now, Turntables.Angle(index), out var holder, out var lease))
            {
                var granted = new NetWriter(4);
                granted.UInt(lease);
                return RequestResult.Accept(granted.ToArray());
            }
            var w = new NetWriter(4);
            w.Float(Turntables.Angle(index));
            var name = byId.TryGetValue(holder, out var h) ? h.Name : $"player {holder}";
            return new RequestResult { Ok = false, Reason = $"{name} is turning it", Result = w.ToArray() };
        }

        private RequestResult OnResync(PlayerInfo player, NetReader args)
        {
            var subsystem = (Subsystem)args.Byte();
            switch (subsystem)
            {
                case Subsystem.Junctions when junctions != null:
                    SendTo(player.Id, Channel.Reliable, Bytes(JunctionSnapshot().Write));
                    return RequestResult.Accept();
                default:
                    return RequestResult.Refuse($"nothing to resync for {subsystem}");
            }
        }

        private void OnBarrier(byte player, string name)
        {
            if (!barriers.TryGetValue(name, out var reached))
            {
                barriers[name] = reached = new HashSet<byte>();
            }
            reached.Add(player);
            if (byId.Keys.All(reached.Contains))
            {
                barriers.Remove(name);
                Broadcast(Channel.Reliable, SimpleMessages.Barrier(MsgType.TestRelease, name));
            }
        }

        public void Dispose()
        {
            Junctions = null;
            Turntables = null;
            Jobs = null;
            Economy = null;
            Customizations = null;
            world.LocalCargo -= OnLocalCargo;
            Local.Detach();
            transport.Dispose();
        }
    }
}
