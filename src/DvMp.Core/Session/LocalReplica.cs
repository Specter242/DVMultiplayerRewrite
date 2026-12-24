using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Net;
using DvMp.Core.Replication;

namespace DvMp.Core.Session
{
    public sealed class CarRecord
    {
        public uint NetId;
        public string Livery;
        public byte Owner;
        public uint Epoch;
        public bool Pending;
        public bool Simulated;

        /// <summary>While permission has lapsed, keep the motion from before physics was stopped.</summary>
        internal CarState Suspended;
        public readonly SnapshotBuffer Buffer = new SnapshotBuffer();

        /// <summary>Owner: a resting car's next keep-alive snapshot (host time).</summary>
        internal double NextRest;

        /// <summary>Owner: the car moved in its last snapshot, so its first resting state goes out at once.</summary>
        internal bool WasMoving;

        /// <summary>A guest owner: the car's next checkpoint to the host (host time); 0 until it is scheduled.</summary>
        internal double NextCheckpoint;

        /// <summary>Follower: the newest sample already applied as a resting pose; nothing to place until a newer one.</summary>
        internal double SettledAt = double.NaN;

        /// <summary>Follower: the state last applied to the car here.</summary>
        internal CarState Applied;

        /// <summary>Follower: when a settled car's brakes are next set to the owner's again.</summary>
        internal double NextHold;

        /// <summary>Owner: the car as last sent, and when it is next compared with that while it rests.</summary>
        internal CarState Sent;
        internal double NextLook;
    }

    public sealed class LocalReplica
    {
        /// <summary>Cars per snapshot packet, so a packet stays under a typical MTU.</summary>
        public const int CarsPerSnapshot = 8;

        /// <summary>A car at rest is sent this often (s), so a lost last snapshot heals; a moving one every tick.</summary>
        public const double RestInterval = 2.0;

        /// <summary>...and this often (s) while its brakes, heat or damage change: a parked loco's gauges are read too.</summary>
        public const double RestChangeInterval = 0.1;

        /// <summary>A settled follower's brakes are set to its owner's this often (s).</summary>
        public const double HoldInterval = 0.5;

        public const double CheckpointInterval = 5.0;

        public const int CheckpointsPerTick = 2;

        private readonly ITrainWorld world;
        private readonly ILog log;
        private readonly Action<Channel, byte[]> uplink;
        private readonly Dictionary<uint, CarRecord> cars = new Dictionary<uint, CarRecord>();
        private readonly NetWriter writer = new NetWriter(1024);
        private uint snapshotSequence;
        private uint requestCounter;
        private double nextSnapshot;
        internal TimeVote PendingVote;
        private double hostNow;
        public double HostTime => hostNow;
        private bool applyingRemote;

        public LocalReplica(ITrainWorld world, ILog log, Action<Channel, byte[]> uplink)
        {
            this.world = world;
            this.log = log ?? new NullLog();
            this.uplink = uplink;
            world.LocalTopology += OnLocalTopology;
            Requests = new RequestClient(uplink, this.log);
            Time = new GameTimeReplica(Requests, this.log, () => PlayerId != HostSession.HostId);
            Players = new PlayerReplica(uplink, () => PlayerId);
            Turntables = new TurntableReplica(Requests, uplink, () => PlayerId, text => Notice?.Invoke(text));
            Jobs = new JobReplica(this.log, () => PlayerId != HostSession.HostId);
            Economy = new EconomyReplica(Requests, this.log, () => PlayerId != HostSession.HostId);
            Customizations = new CustomizationReplica(Requests, this.log, () => PlayerId != HostSession.HostId);
            ModClient = new ModHub(this.log);
            Items = new ItemReplica(Requests, uplink, () => PlayerId, this.log);
            Junctions = new JunctionReplica(Requests, this.log, () => PlayerId != HostSession.HostId, text => Notice?.Invoke(text));
            Controls = new ControlReplica(uplink, () => PlayerId, id => cars.TryGetValue(id, out var rec) ? rec : null, ClaimDrive, ReleaseDrive, this.log, text => Notice?.Invoke(text),
                (a, b) => world.GetTrainsets().Any(t => t.Cars.Contains(a) && t.Cars.Contains(b)));
            DrivingHandover.Listen(this);
            CallSigns.Listen(this, text => Notice?.Invoke(text));
            TimeVote.Listen(this, text => Notice?.Invoke(text));
        }

        public ControlReplica Controls { get; }

        /// <summary>Turntables: an operator lease, the angle streamed.</summary>
        public TurntableReplica Turntables { get; }

        public JobReplica Jobs { get; }

        public ItemReplica Items { get; }

        public EconomyReplica Economy { get; }

        public CustomizationReplica Customizations { get; }

        public ModHub ModClient { get; }

        public ModStates Mods { get; } = new ModStates();

        public void SendModToServer(string channel, byte[] payload, bool reliable = true) =>
            SendMod(new ModMessage { Route = ModRoute.Host }, channel, payload, reliable);

        /// <summary>A mod's message to the side of the player simulating <paramref name="car"/> (this one's included).</summary>
        public void SendModToOwner(uint car, string channel, byte[] payload, bool reliable = true) =>
            SendMod(new ModMessage { Route = ModRoute.Owner, Car = car }, channel, payload, reliable);

        /// <summary>A mod's message to every other player's side.</summary>
        public void SendModToOthers(string channel, byte[] payload, bool reliable = true) =>
            SendMod(new ModMessage { Route = ModRoute.All }, channel, payload, reliable);

        /// <summary>A mod's message to one player's side.</summary>
        public void SendModToPlayer(byte player, string channel, byte[] payload, bool reliable = true) =>
            SendMod(new ModMessage { Route = ModRoute.Player, Player = player }, channel, payload, reliable);

        private void SendMod(ModMessage m, string channel, byte[] payload, bool reliable)
        {
            ModMessage.Check(channel, payload);
            m.Channel = channel;
            m.Payload = payload;
            m.Reliable = reliable;
            var w = new NetWriter(payload.Length + channel.Length + 16);
            m.WriteToServer(w);
            uplink(ModMessage.ChannelFor(reliable, payload), w.ToArray());
        }

        public bool SetCarModState(uint car, string key, byte[] value)
        {
            ModMessage.Check(key, value);
            if (!IsSimulatedHere(car))
            {
                return false;
            }
            Mods.SetCar(car, key, value);
            var w = new NetWriter(value.Length + key.Length + 16);
            new CarModState { Car = car, Key = key, Value = value }.Write(w);
            uplink(Channel.Reliable, w.ToArray());
            return true;
        }

        /// <summary>Players and their avatars.</summary>
        public PlayerReplica Players { get; }

        public JunctionReplica Junctions { get; }

        public RequestClient Requests { get; }

        public GameTimeReplica Time { get; }

        public byte PlayerId { get; set; }

        internal bool ReceivedCarList { get; private set; }

        /// <summary>The host's join state has all arrived (the host's own player: always).</summary>
        public bool JoinComplete { get; internal set; }

        /// <summary>Followers render at least this far behind host time (s).</summary>
        public double InterpolationDelay { get; set; } = 0.1;

        public double FollowerDelay => followDelay.Now;

        private readonly FollowDelay followDelay = new FollowDelay();

        /// <summary>Seconds between log lines on how often followers ran past their newest snapshot.</summary>
        public const double ExtrapolationReport = 60;

        private readonly Tally extrapolated = new Tally(ExtrapolationReport);

        /// <summary>
        /// Seconds between ticks (the game's fixed step), so followers are drawn at an evenly
        /// advancing time (<see cref="RenderClock"/>); 0 draws them at the clock.
        /// </summary>
        public double Step { get; set; }

        private readonly RenderClock renderClock = new RenderClock();

        public int RenderClockJumps => renderClock.Jumps;

        public double SnapshotInterval { get; set; } = 1.0 / 30;

        public IReadOnlyDictionary<uint, CarRecord> Cars => cars;

        public event Action<string> BarrierReleased;

        public event Action<string> Notice;

        /// <summary>Another player joined (its ID, name); everything sent to it after this arrives after its join state.</summary>
        public event Action<byte, string> PlayerJoined;

        /// <summary>Another player left.</summary>
        public event Action<byte> PlayerLeft;

        /// <summary>
        /// This machine is about to hand a car it simulates to another player: still simulated
        /// here, so a mod's last car state (<see cref="SetCarModState"/>) set now reaches the new
        /// owner before it takes the car.
        /// </summary>
        public event Action<uint> CarReleasing;

        /// <summary>A car became simulated here (true) or stopped being (false).</summary>
        public event Action<uint, bool> SimulationChanged;

        /// <summary>A car's owner changed (the car, the new owner).</summary>
        public event Action<uint, byte> CarOwnerChanged;

        /// <summary>The player simulating a car (or taking it over), as this player last heard; false if no such car.</summary>
        public bool TryGetOwner(uint car, out byte owner)
        {
            owner = cars.TryGetValue(car, out var r) ? r.Owner : byte.MaxValue;
            return owner != byte.MaxValue;
        }

        private void SetOwner(CarRecord rec, byte owner)
        {
            if (rec.Owner != owner)
            {
                rec.Owner = owner;
                try
                {
                    CarOwnerChanged?.Invoke(rec.NetId, owner);
                }
                catch (Exception e)
                {
                    log.Warn($"car {rec.NetId}: owner listener failed: {e}");
                }
            }
        }

        /// <summary>The host time messages are taken at before the first tick (the join's burst).</summary>
        internal void SeedHostTime(double hostTime) => hostNow = hostTime;

        /// <summary>
        /// Lets go of the game's world, junctions, turntables, controls and jobs, so their events
        /// stop reaching this replica; a replaced session's replica must not report its events.
        /// </summary>
        public void Detach()
        {
            world.LocalTopology -= OnLocalTopology;
            Junctions.World = null;
            Turntables.World = null;
            Controls.World = null;
            Jobs.World = null;
            Jobs.Clear();
            Economy.World = null;
            Economy.Clear();
            Customizations.World = null;
            Customizations.Clear();
            Items.World = null;
            Items.Clear();
            PendingVote = null;
            Mods.Clear();
            JoinComplete = false;
        }

        public bool IsSimulatedHere(uint car) => cars.TryGetValue(car, out var r) && r.Simulated;

        /// <summary>Registers a car this machine created and simulates (the host's own spawns).</summary>
        internal void AddLocalCar(uint netId, string livery, byte owner)
        {
            cars[netId] = new CarRecord { NetId = netId, Livery = livery, Owner = owner, Simulated = owner == PlayerId };
            world.SetSimulated(netId, owner == PlayerId);
            if (owner == PlayerId)
            {
                NotifySimulation(netId, true);
            }
        }

        /// <summary>Drops a car that left the world; the host's own world already removed it.</summary>
        internal void Forget(uint netId)
        {
            cars.Remove(netId);
            lacking.Remove(netId);
            spawnRequests.Remove(netId);
            takeoverFailures.Remove(netId);
            Controls.Forget(netId);
            Mods.Forget(netId);
        }

        public void ClaimDrive(uint car) => uplink(Channel.Reliable, SimpleMessages.Claim(MsgType.ClaimDrive, car));

        public void ReleaseDrive()
        {
            Controls.ForgetClaim();
            uplink(Channel.Reliable, SimpleMessages.Claim(MsgType.ReleaseDrive, 0));
        }

        /// <summary>This player's mod drives the car's train (an AI engineer): the host keeps the train here, unless a player drives it.</summary>
        public void HoldTrain(uint car) => uplink(Channel.Reliable, SimpleMessages.Claim(MsgType.HoldTrain, car));

        public void ReleaseTrain(uint car) => uplink(Channel.Reliable, SimpleMessages.Claim(MsgType.ReleaseTrain, car));

        public void ReachBarrier(string name) => uplink(Channel.Reliable, SimpleMessages.Barrier(MsgType.TestBarrier, name));

        /// <summary>Couples a car's coupler to whatever is in range: here if this machine simulates it, else by the owner.</summary>
        public void RequestTopology(TopologyAction action, CouplerRef a)
        {
            if (IsSimulatedHere(a.Car))
            {
                Execute(action, a);
                return;
            }
            var m = new Topology { Type = MsgType.TopologyRequest, RequestId = ++requestCounter, Sender = PlayerId, Action = action, A = a };
            writer.Reset();
            m.Write(writer);
            uplink(Channel.Reliable, writer.ToArray());
        }

        private void Execute(TopologyAction action, CouplerRef a)
        {
            bool ok = action.IsCouple() ? world.TryCouple(a, action.ViaChain(), out var b) : world.TryUncouple(a, action.ViaChain(), out b);
            if (!ok)
            {
                log.Info($"{action} at {a}: nothing to do here");
            }
            // A success raises LocalTopology, which reports it.
        }

        private void OnLocalTopology(TopologyAction action, CouplerRef a, CouplerRef b)
        {
            if (applyingRemote)
            {
                return;
            }
            if (!IsSimulatedHere(a.Car) || !IsSimulatedHere(b.Car))
            {
                // A player here coupled or uncoupled cars another machine simulates (the chain):
                // it stands here while the owner carries it out, and is undone if the owner does not.
                var owned = IsSimulatedHere(a.Car) ? b : a;
                var req = new Topology { Type = MsgType.TopologyRequest, RequestId = ++requestCounter, Sender = PlayerId, Action = action, A = owned, B = owned.Car == a.Car ? b : a };
                writer.Reset();
                req.Write(writer);
                uplink(Channel.Reliable, writer.ToArray());
                unconfirmed.Add((action, a, b, hostNow));
                log.Info($"{action} {a}-{b} by hand on cars simulated elsewhere; asked their owner");
                return;
            }
            ReportTopology(action, a, b);
        }

        private void ReportTopology(TopologyAction action, CouplerRef a, CouplerRef b)
        {
            var m = new Topology
            {
                Sender = PlayerId, Action = action, A = a, B = b,
                EpochA = cars[a.Car].Epoch, EpochB = cars[b.Car].Epoch,
            };
            writer.Reset();
            m.Write(writer);
            uplink(Channel.Reliable, writer.ToArray());
        }

        public void Tick(double hostTime)
        {
            hostNow = hostTime;
            Customizations.Tick(hostTime);
            if (hostTime >= nextSnapshot)
            {
                nextSnapshot = hostTime + SnapshotInterval;
                SendSnapshots(hostTime);
            }
            if (PlayerId != HostSession.HostId)
            {
                SendCheckpoints(hostTime);
            }
            double render = renderClock.Next(hostTime - followDelay.Next(hostTime, Step, InterpolationDelay, SnapshotInterval), Step);
            foreach (var r in cars.Values)
            {
                if (r.Simulated || !world.HasCar(r.NetId))
                {
                    continue;
                }
                if (r.Buffer.Count == 0 || r.SettledAt == r.Buffer.NewestTime)
                {
                    // A parked car stays where it was last placed: only its brakes run on.
                    if (r.Applied != null && hostTime >= r.NextHold)
                    {
                        r.NextHold = hostTime + HoldInterval;
                        world.HoldFollower(r.Applied);
                    }
                    continue;
                }
                var s = r.Buffer.Sample(render, out float ahead);
                if (ahead > 0)
                {
                    extrapolated.Count(ahead);
                }
                else
                {
                    extrapolated.Pass();
                }
                if (!world.ApplyFollower(s))
                {
                    continue;
                }
                r.Applied = s;
                r.NextHold = hostTime + HoldInterval;
                if (r.Buffer.IsResting(render))
                {
                    r.SettledAt = r.Buffer.NewestTime;
                }
            }
            if (extrapolated.Due(hostTime, out int late, out int placed, out double furthest))
            {
                // Snapshots later than the interpolation delay: the owner's link or clock.
                log.Info($"followers: {late} of {placed} placements extrapolated past the newest snapshot in the last {ExtrapolationReport:0} s, up to {furthest:0.00} s ahead");
            }
            Time.Tick(hostTime);
            Players.Tick(hostTime, render);
            Turntables.Tick(hostTime);
            Jobs.Tick(hostTime);
            Items.Tick(hostTime);
            Controls.Tick(hostTime, cars.Values, OnTrainOf, Crewed);
            if (unconfirmed.Count > 0)
            {
                ExpireUnconfirmed();
            }
        }

        private double trainCheckedAt = double.NegativeInfinity;
        private bool onTrain;

        /// <summary>Whether this player rides the train of <paramref name="car"/> (checked once a second).</summary>
        private bool OnTrainOf(uint car)
        {
            if (hostNow - trainCheckedAt < 1)
            {
                return onTrain;
            }
            trainCheckedAt = hostNow;
            uint riding = Players.RidingCar;
            onTrain = riding != 0 && (riding == car || world.GetTrainsets().Any(t => t.Cars.Contains(car) && t.Cars.Contains(riding)));
            return onTrain;
        }

        private double crewCheckedAt = double.NegativeInfinity;
        private readonly HashSet<uint> crewedCars = new HashSet<uint>();

        /// <summary>Whether another player rides the train of <paramref name="car"/> (checked once a second).</summary>
        private bool Crewed(uint car)
        {
            if (hostNow - crewCheckedAt >= 1)
            {
                crewCheckedAt = hostNow;
                crewedCars.Clear();
                var riding = Players.Remote.Values
                    .Select(p => p.Samples.Count > 0 ? p.Samples[p.Samples.Count - 1].state.Car : 0u)
                    .Where(c => c != 0)
                    .ToList();
                if (riding.Count > 0)
                {
                    foreach (var c in riding)
                    {
                        crewedCars.Add(c);
                    }
                    foreach (var t in world.GetTrainsets())
                    {
                        if (t.Cars.Any(riding.Contains))
                        {
                            crewedCars.UnionWith(t.Cars);
                        }
                    }
                }
            }
            return crewedCars.Contains(car);
        }

        public bool TestHoldCheckpoints { get; set; }

        private void SendCheckpoints(double hostTime)
        {
            if (TestHoldCheckpoints)
            {
                return;
            }
            int sent = 0;
            foreach (var r in cars.Values)
            {
                if (!r.Simulated || r.Owner != PlayerId || r.Pending || !world.HasCar(r.NetId))
                {
                    r.NextCheckpoint = 0;
                    continue;
                }
                if (r.NextCheckpoint == 0)
                {
                    // Just granted: the host has the handoff's full state already.
                    r.NextCheckpoint = hostTime + CheckpointInterval;
                    continue;
                }
                if (hostTime < r.NextCheckpoint || sent >= CheckpointsPerTick)
                {
                    continue;
                }
                r.NextCheckpoint = hostTime + CheckpointInterval;
                var s = world.Capture(r.NetId, handoff: true);
                s.Epoch = r.Epoch;
                Controls.FillControls(s);
                var m = new Handoff { Type = MsgType.Checkpoint, Epoch = r.Epoch, HostTime = hostTime };
                m.States.Add(s);
                writer.Reset();
                m.Write(writer);
                uplink(Channel.Reliable, writer.ToArray());
                sent++;
            }
        }

        private void SendSnapshots(double hostTime)
        {
            var mine = new List<CarRecord>();
            foreach (var r in cars.Values)
            {
                if (!r.Simulated || r.Owner != PlayerId || r.Pending || !world.HasCar(r.NetId))
                {
                    continue;
                }
                // Moving cars go out every tick; a resting one once as it stops, then as a keep-alive.
                bool moving = world.IsMoving(r.NetId);
                bool changed = false;
                if (!moving && r.Sent != null && hostTime >= r.NextLook)
                {
                    r.NextLook = hostTime + RestChangeInterval;
                    changed = world.ChangedAtRest(r.NetId, r.Sent);
                }
                if (moving || r.WasMoving || changed || hostTime >= r.NextRest)
                {
                    r.WasMoving = moving;
                    if (!moving)
                    {
                        r.NextRest = hostTime + RestInterval;
                    }
                    mine.Add(r);
                }
            }
            for (int i = 0; i < mine.Count; i += CarsPerSnapshot)
            {
                var snap = new Snapshot { Sender = PlayerId, Sequence = ++snapshotSequence, HostTime = hostTime };
                foreach (var r in mine.Skip(i).Take(CarsPerSnapshot))
                {
                    var s = world.Capture(r.NetId, handoff: false);
                    s.Epoch = r.Epoch;
                    r.Sent = s;
                    snap.States.Add(s);
                }
                writer.Reset();
                snap.Write(writer);
                uplink(Channel.Unreliable, writer.ToArray());
                SnapshotsSent++;
            }
        }

        /// <summary>Snapshots sent since the session began (for the clock report).</summary>
        public int SnapshotsSent { get; private set; }

        public void Rebase(double hostTime)
        {
            hostNow = hostTime;
            nextSnapshot = 0;
            foreach (var r in cars.Values)
            {
                r.NextRest = r.NextLook = r.NextHold = 0;
                // Re-armed at the next tick: a checkpoint a full interval later.
                r.NextCheckpoint = 0;
            }
            for (int i = 0; i < unconfirmed.Count; i++)
            {
                var u = unconfirmed[i];
                unconfirmed[i] = (u.action, u.a, u.b, Math.Min(u.at, hostTime));
            }
            trainCheckedAt = double.NegativeInfinity;
            crewCheckedAt = double.NegativeInfinity;
            followDelay.Clear();
            renderClock.Reset();
            extrapolated.Reset();
            Players.Rebase();
            Turntables.Rebase(hostTime);
            Jobs.Rebase();
            Items.Rebase(hostTime);
            Controls.Rebase(hostTime);
            Time.Follower.Rebase(hostTime);
        }

        /// <summary>Handles a message from the host. Malformed input throws; the session isolates it.</summary>
        public void Handle(byte[] data)
        {
            var r = new NetReader(data);
            var type = (MsgType)r.Byte();
            switch (type)
            {
                case MsgType.SpawnCars:
                    OnSpawn(SpawnCars.Read(r));
                    break;
                case MsgType.DeleteCars:
                    foreach (var gone in DeleteCars.Read(r).Cars)
                    {
                        Forget(gone);
                        if (world.HasCar(gone))
                        {
                            world.Delete(gone);
                        }
                    }
                    break;
                case MsgType.OwnerChanged:
                    OnOwnerChanged(OwnerChanged.Read(r));
                    break;
                case MsgType.Release:
                    OnRelease(Release.Read(r));
                    break;
                case MsgType.Grant:
                    OnGrant(Handoff.Read(type, r));
                    break;
                case MsgType.Snapshot:
                    OnSnapshot(Snapshot.Read(r));
                    break;
                case MsgType.CouplingState:
                    Reconcile(CouplingState.Read(r));
                    break;
                case MsgType.Topology:
                    OnTopology(Topology.Read(type, r));
                    break;
                case MsgType.TopologyRequest:
                    var req = Topology.Read(type, r);
                    if (IsSimulatedHere(req.A.Car))
                    {
                        bool linked = req.B.Car != 0 && world.GetCouplings().Any(c => SamePair(c.a, c.b, req.A, req.B));
                        if (req.B.Car != 0 && linked == req.Action.IsCouple())
                        {
                            // Already so here (the requester's view was behind): confirm it to everyone.
                            if (IsSimulatedHere(req.B.Car))
                            {
                                ReportTopology(req.Action, req.A, req.B);
                            }
                        }
                        else
                        {
                            Execute(req.Action, req.A);
                        }
                    }
                    else
                    {
                        log.Warn($"topology request for {req.A} from {req.Sender}, which this machine does not simulate");
                    }
                    break;
                case MsgType.Response:
                    Requests.OnResponse(Response.Read(r));
                    break;
                case MsgType.TimeSet:
                    Time.OnTimeSet(TimeSet.Read(r), hostNow);
                    break;
                case MsgType.JunctionEvent:
                    Junctions.OnEvent(JunctionEvent.Read(r));
                    break;
                case MsgType.JunctionState:
                    Junctions.OnState(JunctionState.Read(r));
                    break;
                case MsgType.RefreshControls:
                    Controls.SendFullState(new[] { r.UInt() });
                    break;
                case MsgType.TestRelease:
                    BarrierReleased?.Invoke(r.String());
                    break;
                case MsgType.PlayerJoined:
                case MsgType.PlayerLeft:
                    var id = r.Byte();
                    var name = r.String();
                    if (type == MsgType.PlayerJoined)
                    {
                        Players.OnJoined(id, name);
                        Controls.SendFullState(cars.Values.Where(c => c.Simulated).Select(c => c.NetId).ToList());
                        if (id != PlayerId)
                        {
                            PlayerJoined?.Invoke(id, name);
                        }
                    }
                    else
                    {
                        Controls.PlayerLeft(id);
                        Players.OnLeft(id);
                        PlayerLeft?.Invoke(id);
                    }
                    // The game says who joined or left (Players.Joined and Left), in the player's words.
                    break;
                case MsgType.PlayerStates:
                    Players.OnStates(PlayerStates.Read(r));
                    break;
                case MsgType.TurntableAngle:
                    Turntables.OnAngle(TurntableAngle.Read(r));
                    break;
                case MsgType.PlayerPlace:
                    var place = PlayerPlace.Read(r);
                    if (PlayerId != HostSession.HostId && (place.State.Car == 0 || cars.ContainsKey(place.State.Car)))
                    {
                        Players.World?.PlaceLocal(place.State);
                    }
                    break;
                case MsgType.CarCargo:
                    var cargo = CarCargo.Read(r);
                    if (PlayerId != HostSession.HostId && cars.ContainsKey(cargo.Car))
                    {
                        world.ApplyCargo(cargo.Car, cargo.Cargo, cargo.Amount);
                    }
                    break;
                case MsgType.JobChain:
                    Jobs.OnChain(JobChain.Read(r));
                    break;
                case MsgType.Wallet:
                    Economy.OnWallet(Wallet.Read(r));
                    break;
                case MsgType.LicenseSet:
                    Economy.OnLicenses(LicenseSet.Read(r));
                    break;
                case MsgType.ShopStock:
                    Economy.OnStock(ShopStock.Read(r));
                    break;
                case MsgType.Customization:
                    Customizations.OnState(CustomizationState.Read(r));
                    break;
                case MsgType.ModToClient:
                    var mod = ModMessage.ReadToClient(r);
                    ModClient.Deliver(mod.Player, mod.Channel, mod.Payload);
                    break;
                case MsgType.CarModState:
                    Mods.OnCar(CarModState.Read(r));
                    break;
                case MsgType.WorldModState:
                    Mods.OnWorld(WorldModState.Read(r));
                    break;
                case MsgType.JobChainRemoved:
                    Jobs.OnRemoved(JobChainRemoved.Read(r));
                    break;
                case MsgType.ControlInput:
                    Controls.OnInput(ControlInput.Read(r));
                    break;
                case MsgType.ControlState:
                    Controls.OnState(ControlState.Read(r));
                    break;
                case MsgType.Readouts:
                    Controls.OnReadouts(Readouts.Read(r));
                    break;
                case MsgType.ItemsReset:
                case MsgType.ItemSpawned:
                case MsgType.ItemRemoved:
                case MsgType.ItemPoses:
                case MsgType.ItemState:
                case MsgType.ItemOwner:
                case MsgType.ItemInventory:
                case MsgType.LostAndFound:
                    Items.Handle(type, r);
                    break;
                default:
                    throw new MalformedMessageException($"unexpected message {type} for a replica");
            }
        }

        private void OnSpawn(SpawnCars m)
        {
            var found = new CarsMissing { Found = true };
            var lacks = new CarsMissing();
            foreach (var (car, owner) in m.Cars)
            {
                var id = car.State.NetId;
                if (cars.TryGetValue(id, out var known))
                {
                    if (lacking.Contains(id) && !known.Simulated)
                    {
                        if (!world.HasCar(id) && !TrySpawn(car))
                        {
                            AskAgain(id, lacks);
                            continue;
                        }
                        world.SetSimulated(id, false);
                        SetOwner(known, owner);
                        known.Epoch = car.State.Epoch;
                        known.Buffer.Clear();
                        known.Applied = null;
                        known.Buffer.Add(hostNow, car.State);
                        lacking.Remove(id);
                        spawnRequests.Remove(id);
                        found.Cars.Add(id);
                    }
                    continue;
                }
                var rec = new CarRecord { NetId = id, Livery = car.Livery, Owner = owner, Epoch = car.State.Epoch, Simulated = false };
                cars[id] = rec;
                if (!world.HasCar(id) && !TrySpawn(car))
                {
                    lacking.Add(id);
                    AskAgain(id, lacks);
                    continue;
                }
                world.SetSimulated(id, false);
                rec.Buffer.Add(hostNow, car.State);
                if (lacking.Remove(id) && world.HasCar(id))
                {
                    spawnRequests.Remove(id);
                    found.Cars.Add(id);
                }
            }
            if (lacks.Cars.Count > 0)
            {
                log.Warn($"cars [{string.Join(",", lacks.Cars)}] did not spawn here: the host is asked to send them again");
                writer.Reset();
                lacks.Write(writer);
                uplink(Channel.Reliable, writer.ToArray());
            }
            if (found.Cars.Count > 0)
            {
                log.Info($"cars [{string.Join(",", found.Cars)}] this game lacked are here now");
                writer.Reset();
                found.Write(writer);
                uplink(Channel.Reliable, writer.ToArray());
            }
            if (m.Complete)
            {
                int removed = world.DeleteUnregistered();
                log.Info($"join: {m.Cars.Count} cars from the host; {removed} of this machine's own removed");
                Reconcile(CouplingState.Capture(m.Cars.Select(c => c.car.State.NetId), m.Couplings));
                ReceivedCarList = true;
                return;
            }
            // Incremental spawns can include a link to a previously registered car.
            ApplyCouplings(m.Couplings, null);
        }

        private void Reconcile(CouplingState state)
        {
            unconfirmed.RemoveAll(u => state.Includes(u.a, u.b));
            ApplyCouplings(state.Links, state);
        }

        private void ApplyCouplings(List<(CouplerRef a, CouplerRef b)> links, CouplingState complete)
        {
            applyingRemote = true;
            try
            {
                if (complete != null)
                {
                    foreach (var (a, b) in world.GetCouplings())
                    {
                        if (complete.Includes(a, b) && !complete.Linked(a, b))
                        {
                            world.ApplyTopology(TopologyAction.Uncouple, a, b);
                        }
                    }
                }
                foreach (var (a, b) in links)
                {
                    if (world.HasCar(a.Car) && world.HasCar(b.Car))
                    {
                        world.ApplyTopology(TopologyAction.Couple, a, b);
                    }
                }
            }
            finally
            {
                applyingRemote = false;
            }
        }

        private void OnOwnerChanged(OwnerChanged m)
        {
            foreach (var id in m.Cars)
            {
                if (!cars.TryGetValue(id, out var rec) || m.Epoch < rec.Epoch)
                {
                    continue;
                }
                bool lost = m.Owner != PlayerId && (rec.Simulated || rec.Suspended != null);
                bool changed = m.Owner != rec.Owner;
                if (m.Owner != PlayerId)
                {
                    StopSimulation(rec);
                    rec.Suspended = null;
                }
                if (lost || changed)
                {
                    Controls.OwnerChanged(id, m.Owner, lost);
                }
                rec.Epoch = m.Epoch;
                rec.Pending = m.Pending;
                SetOwner(rec, m.Owner);
            }
        }

        private bool permitted = true;

        internal bool HasSuspendedCars => cars.Values.Any(r => r.Suspended != null);

        private void StopSimulation(CarRecord rec)
        {
            if (!rec.Simulated)
            {
                return;
            }
            world.SetSimulated(rec.NetId, false);
            rec.Simulated = false;
            NotifySimulation(rec.NetId, false);
        }

        private void NotifySimulation(uint id, bool active)
        {
            try
            {
                SimulationChanged?.Invoke(id, active);
            }
            catch (Exception e)
            {
                log.Warn($"car {id}: simulation listener failed: {e}");
            }
        }

        /// <summary>Called after polling, before the next physics step. Release and renewal are ordered.</summary>
        internal bool SetSimulationPermission(bool allow)
        {
            if (allow && permitted)
            {
                return true;
            }
            bool ok = true;
            // Check every poll while paused, including grants that arrived during the pause.
            permitted = allow;
            var resumed = new List<uint>();
            foreach (var rec in cars.Values)
            {
                if (rec.Owner != PlayerId || rec.Pending || !world.HasCar(rec.NetId))
                {
                    continue;
                }
                if (!allow && rec.Simulated)
                {
                    try
                    {
                        rec.Suspended = world.Capture(rec.NetId, handoff: false);
                        rec.Suspended.Epoch = rec.Epoch;
                    }
                    catch (Exception e)
                    {
                        ok = false;
                        log.Warn($"car {rec.NetId}: could not save motion while pausing: {e}");
                    }
                    try
                    {
                        StopSimulation(rec);
                    }
                    catch (Exception e)
                    {
                        ok = false;
                        rec.Simulated = false;
                        log.Warn($"car {rec.NetId}: could not be stopped: {e}");
                    }
                }
                else if (allow && rec.Suspended != null)
                {
                    try
                    {
                        Controls.Load(world, rec.Suspended);
                        Controls.Start(world, rec.NetId);
                        rec.Suspended = null;
                        rec.Simulated = true;
                        resumed.Add(rec.NetId);
                    }
                    catch (Exception e)
                    {
                        ok = false;
                        rec.Simulated = false;
                        log.Warn($"car {rec.NetId}: could not restore motion after pausing: {e}");
                        try
                        {
                            world.SetSimulated(rec.NetId, false);
                        }
                        catch (Exception again)
                        {
                            log.Warn($"car {rec.NetId}: nor stopped: {again.Message}");
                        }
                    }
                }
            }
            if (!ok && allow)
            {
                // The host gets them all back: those that did resume pause again, having told nobody.
                SetSimulationPermission(false);
                return false;
            }
            TakeInputs(resumed);
            foreach (var id in resumed)
            {
                NotifySimulation(id, true);
            }
            return ok;
        }

        /// <summary>What came for cars now simulated here applies; one car's trouble does not keep the rest from being told of.</summary>
        private void TakeInputs(List<uint> here)
        {
            try
            {
                Controls.OnGranted(here);
            }
            catch (Exception e)
            {
                log.Warn($"[{string.Join(",", here)}]: waiting inputs not applied: {e}");
                try
                {
                    Controls.SendFullState(here);
                }
                catch (Exception again)
                {
                    log.Warn($"[{string.Join(",", here)}]: nor their controls sent: {again.Message}");
                }
            }
        }

        private void OnRelease(Release m)
        {
            var handoff = new Handoff { Type = MsgType.Released, Epoch = m.Epoch, HostTime = hostNow };
            // Before any is captured: an input to one loco also moves the ones joined to it.
            try
            {
                Controls.ApplyWaiting(m.Cars);
            }
            catch (Exception e)
            {
                log.Warn($"[{string.Join(",", m.Cars)}]: waiting inputs not applied before the release: {e}");
            }
            foreach (var id in m.Cars)
            {
                if (!cars.TryGetValue(id, out var rec) || !world.HasCar(id))
                {
                    continue;
                }
                if (rec.Simulated)
                {
                    try
                    {
                        CarReleasing?.Invoke(id);
                    }
                    catch (Exception e)
                    {
                        log.Warn($"car {id}: release listener failed: {e}");
                    }
                }
                rec.Buffer.Clear();
                rec.Applied = null;
                rec.Sent = null;
                try
                {
                    var s = world.Capture(id, handoff: true);
                    if (rec.Suspended != null)
                    {
                        s.Speed = rec.Suspended.Speed;
                        s.Velocity = rec.Suspended.Velocity;
                    }
                    s.Epoch = m.Epoch;
                    Controls.FillHandoff(s);
                    handoff.States.Add(s);
                    rec.Buffer.Add(hostNow, s);
                }
                catch (Exception e)
                {
                    // The host substitutes its last known state for an omitted car.
                    log.Warn($"car {id}: release capture failed: {e}");
                    Controls.OwnerChanged(id, m.To, lost: true);
                }
                rec.Suspended = null;
                rec.Epoch = m.Epoch;
                rec.Pending = true;
                StopSimulation(rec);
                SetOwner(rec, m.To);
            }
            writer.Reset();
            handoff.Couplings.AddRange(CouplingState.Capture(m.Cars, world.GetCouplings()).Links);
            handoff.Write(writer);
            uplink(Channel.Reliable, writer.ToArray());
            log.Info($"released [{string.Join(",", m.Cars)}] to player {m.To} (epoch {m.Epoch})");
        }

        private readonly HashSet<uint> lacking = new HashSet<uint>();

        /// <summary>How often this game has asked the host again for each car that did not spawn here.</summary>
        private readonly Dictionary<uint, int> spawnRequests = new Dictionary<uint, int>();

        /// <summary>A car that will not spawn here is asked for this many times, then left lacking (the host keeps it from this game).</summary>
        public const int SpawnRequests = 2;

        /// <summary>Spawns <paramref name="car"/> on its own: whether it is in this game's world after.</summary>
        private bool TrySpawn(SpawnedCar car)
        {
            try
            {
                world.Spawn(car);
            }
            catch (Exception e)
            {
                log.Warn($"car {car.State.NetId} ({car.Livery}): its spawn failed here: {e}");
                return false;
            }
            return world.HasCar(car.State.NetId);
        }

        /// <summary>Asks the host for <paramref name="id"/>'s spawn again, up to <see cref="SpawnRequests"/> times.</summary>
        private void AskAgain(uint id, CarsMissing lacks)
        {
            spawnRequests.TryGetValue(id, out var asked);
            if (asked >= SpawnRequests)
            {
                if (asked == SpawnRequests)
                {
                    spawnRequests[id] = asked + 1;
                    log.Warn($"car {id} did not spawn here after {SpawnRequests} more tries: this game goes on without it");
                }
                return;
            }
            spawnRequests[id] = asked + 1;
            lacks.Cars.Add(id);
        }

        private void OnGrant(Handoff m)
        {
            var lacks = new CarsMissing { Epoch = m.Epoch };
            var here = new List<uint>();
            // Every car first: what a crew member's input sets off reaches the locos joined to it,
            // and one restored after that would undo it.
            foreach (var s in m.States)
            {
                if (!cars.TryGetValue(s.NetId, out var rec) || !world.HasCar(s.NetId))
                {
                    // Owned here and simulated nowhere otherwise: the host takes it back.
                    lacks.Cars.Add(s.NetId);
                    lacking.Add(s.NetId);
                    continue;
                }
                rec.Epoch = m.Epoch;
                rec.Suspended = null;
                rec.Pending = false;
                rec.Buffer.Clear();
                rec.Applied = null;
                rec.Sent = null;
                try
                {
                    // The state is as of m.HostTime; carry it forward to now (bounded) before resuming.
                    float age = (float)Math.Max(0, Math.Min(hostNow - m.HostTime, SnapshotBuffer.MaxExtrapolation));
                    var now = age > 0 ? CarState.Extrapolate(s, age) : s;
                    now.SimState = s.SimState;
                    now.EngineState = s.EngineState;
                    Controls.Load(world, now);
                    // After the game's own state, so the handed-over control values are what stays.
                    Controls.TakeHandoff(s);
                    Controls.Start(world, s.NetId);
                    takeoverFailures.Remove(s.NetId);
                }
                catch (Exception e)
                {
                    // Each car on its own: the rest of the train was granted too.
                    log.Warn($"car {s.NetId}: could not be taken over: {e}");
                    if (!TakeAsItStands(rec, s))
                    {
                        lacks.Cars.Add(s.NetId);
                        continue;
                    }
                }
                here.Add(s.NetId);
            }
            try
            {
                Controls.TakeOwnMoves(here);
            }
            catch (Exception e)
            {
                log.Warn($"[{string.Join(",", here)}]: this player's own moves not applied: {e}");
            }
            foreach (var id in here)
            {
                // Only now: what restoring one loco sets off on another is nothing to tell the others.
                cars[id].Simulated = true;
            }
            TakeInputs(here);
            foreach (var id in here)
            {
                NotifySimulation(id, true);
                SetOwner(cars[id], PlayerId);
            }
            log.Info($"granted [{string.Join(",", m.States.Select(s => s.NetId))}] (epoch {m.Epoch})");
            if (lacks.Cars.Count > 0)
            {
                log.Warn($"granted cars [{string.Join(",", lacks.Cars)}] are not in this game's world: the host takes them back");
                writer.Reset();
                lacks.Write(writer);
                uplink(Channel.Reliable, writer.ToArray());
            }
        }

        /// <summary>How often this game failed to take over each car.</summary>
        private readonly Dictionary<uint, int> takeoverFailures = new Dictionary<uint, int>();

        /// <summary>A car this game fails to take over this many times is left to the others.</summary>
        public const int MaxTakeovers = 3;

        /// <summary>
        /// A car whose handoff could not be applied. The host, which has nobody to give it back to,
        /// simulates it as it stands here; a guest gives it back (false).
        /// </summary>
        private bool TakeAsItStands(CarRecord rec, CarState s)
        {
            bool host = PlayerId == HostSession.HostId;
            try
            {
                if (host)
                {
                    Controls.Start(world, rec.NetId);
                }
                else
                {
                    world.SetSimulated(rec.NetId, false);
                }
            }
            catch (Exception e)
            {
                log.Warn($"car {rec.NetId}: nor simulated as it stands: {e}");
            }
            if (host)
            {
                try
                {
                    // Its levers, who holds them and whose inputs they include, all the same.
                    Controls.TakeHandoff(s);
                }
                catch (Exception e)
                {
                    log.Warn($"car {rec.NetId}: nor its controls taken: {e.Message}");
                }
                return true;
            }
            rec.Simulated = false;
            Controls.OwnerChanged(rec.NetId, HostSession.HostId, lost: true);
            takeoverFailures.TryGetValue(rec.NetId, out int failed);
            takeoverFailures[rec.NetId] = ++failed;
            // Its spawn comes again and says it is here after all, unless it keeps failing.
            if (failed < MaxTakeovers)
            {
                lacking.Add(rec.NetId);
            }
            return false;
        }

        private void OnSnapshot(Snapshot m)
        {
            if (m.Sender != PlayerId)
            {
                followDelay.Heard(m.Sender, hostNow - m.HostTime, hostNow);
            }
            foreach (var s in m.States)
            {
                if (cars.TryGetValue(s.NetId, out var rec) && !rec.Simulated && s.Epoch == rec.Epoch)
                {
                    bool wasSettled = rec.SettledAt == rec.Buffer.NewestTime;
                    bool added = rec.Buffer.Add(m.HostTime, s);
                    if (!added)
                    {
                        StateDropped?.Invoke(m.Sender, s.NetId, "older");
                    }
                    else if (wasSettled && SnapshotBuffer.RestsAs(rec.Applied, s))
                    {
                        // A parked car's keep-alive: it is already where this says.
                        rec.SettledAt = rec.Buffer.NewestTime;
                    }
                }
                else if (StateDropped != null)
                {
                    StateDropped(m.Sender, s.NetId, rec == null ? "unknown car" : rec.Simulated ? "simulated here" : "wrong epoch");
                }
            }
        }

        /// <summary>A follower's state was thrown away: sender, car and why (the host's stream report).</summary>
        internal Action<byte, uint, string> StateDropped;

        /// <summary>Topology changes made here by hand on followed cars, waiting for their owner to carry them out.</summary>
        private readonly List<(TopologyAction action, CouplerRef a, CouplerRef b, double at)> unconfirmed = new List<(TopologyAction, CouplerRef, CouplerRef, double)>();

        /// <summary>A change by hand that the owner has not carried out in this long (s) is undone here.</summary>
        public const double TopologyConfirmTimeout = 3;

        private static bool SamePair(CouplerRef a, CouplerRef b, CouplerRef c, CouplerRef d) =>
            (a.Car == c.Car && a.Front == c.Front && b.Car == d.Car && b.Front == d.Front) || (a.Car == d.Car && a.Front == d.Front && b.Car == c.Car && b.Front == c.Front);

        private void ExpireUnconfirmed()
        {
            for (int i = unconfirmed.Count - 1; i >= 0; i--)
            {
                var u = unconfirmed[i];
                if (hostNow - u.at <= TopologyConfirmTimeout)
                {
                    continue;
                }
                unconfirmed.RemoveAt(i);
                if (!world.HasCar(u.a.Car) || !world.HasCar(u.b.Car))
                {
                    continue;
                }
                log.Warn($"{u.action} {u.a}-{u.b} was not carried out by the owner; undone here");
                Notice?.Invoke(u.action.IsCouple() ? "The coupling did not take: the train's owner could not couple there." : "The uncoupling did not take: the train's owner could not uncouple there.");
                applyingRemote = true;
                try
                {
                    world.ApplyTopology(u.action.Opposite(), u.a, u.b);
                }
                finally
                {
                    applyingRemote = false;
                }
            }
        }

        private void OnTopology(Topology m)
        {
            unconfirmed.RemoveAll(u => u.action.IsCouple() == m.Action.IsCouple() && SamePair(u.a, u.b, m.A, m.B));
            if (m.Sender == PlayerId)
            {
                return;
            }
            applyingRemote = true;
            try
            {
                world.ApplyTopology(m.Action, m.A, m.B);
            }
            finally
            {
                applyingRemote = false;
            }
        }
    }
}
