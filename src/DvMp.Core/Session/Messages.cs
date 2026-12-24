using System.Collections.Generic;
using DvMp.Core.Net;
using DvMp.Core.Replication;

namespace DvMp.Core.Session
{
    public enum MsgType : byte
    {
        Hello = 1,
        Welcome = 2,
        Refuse = 3,
        Ping = 4,
        Pong = 5,
        PlayerJoined = 6,
        PlayerLeft = 7,

        SpawnCars = 20,
        OwnerChanged = 21,
        Release = 22,
        Released = 23,
        Grant = 24,
        Snapshot = 25,
        Topology = 26,
        TopologyRequest = 27,
        ClaimDrive = 28,
        ReleaseDrive = 29,

        Request = 30,
        Response = 31,
        TimeSet = 32,
        JunctionEvent = 33,
        JunctionState = 34,
        PlayerStates = 35,
        TurntableAngle = 36,
        SaveBegin = 37,
        SaveChunk = 38,
        DeleteCars = 39,
        ControlInput = 40,
        ControlState = 41,
        Readouts = 42,
        JobChain = 43,
        JobChainRemoved = 44,
        CarCargo = 45,
        PlayerPlace = 46,
        Wallet = 47,
        LicenseSet = 48,
        ItemSpawned = 49,
        ItemRemoved = 50,
        ItemsReset = 51,
        ItemPoses = 52,
        ItemState = 53,
        ItemRest = 54,
        ItemOwner = 55,
        ItemInventory = 56,
        ShopStock = 57,
        Customization = 58,
        ModToServer = 59,
        ModToClient = 60,
        CarModState = 61,
        WorldModState = 62,
        HoldTrain = 63,
        ReleaseTrain = 64,
        JoinComplete = 65,

        /// <summary>A guest owner's full state of one car (a <see cref="Handoff"/>), kept by the host in case the owner is lost.</summary>
        Checkpoint = 66,

        LostAndFound = 67,

        /// <summary>A game's report (<see cref="CarsMissing"/>) of granted cars its world lacks, or has again.</summary>
        CarsMissing = 68,

        ModSettings = 69,

        /// <summary>uint car: its owner sends every control again (one side's differ, or it had not listed them).</summary>
        RefreshControls = 70,
        SimulationLease = 71,
        CouplingState = 72,

        ItemHand = 73,

        TestBarrier = 100,
        TestRelease = 101,
    }

    public enum TopologyAction : byte
    {
        /// <summary>Coupled tight, hoses joined and cocks opened (a buffer-to-buffer couple, the radio, a keybind).</summary>
        Couple = 1,

        /// <summary>Uncoupled, hoses parted and cocks closed.</summary>
        Uncouple = 2,

        /// <summary>A player's chain on the hook: coupled loose, hoses and cocks untouched.</summary>
        ChainCouple = 3,

        /// <summary>A player's chain lifted off: hoses and cocks untouched.</summary>
        ChainUncouple = 4,

        /// <summary>
        /// A coupling broken by force on the owner (the game's breaker, a coupler mod's): uncoupled
        /// as a break, hoses torn and cocks left open, so the brakes dump (protocol 20).
        /// </summary>
        Break = 5,
    }

    public static class TopologyActions
    {
        public static bool IsCouple(this TopologyAction a) => a == TopologyAction.Couple || a == TopologyAction.ChainCouple;

        public static bool ViaChain(this TopologyAction a) => a == TopologyAction.ChainCouple || a == TopologyAction.ChainUncouple;

        public static TopologyAction Opposite(this TopologyAction a) => a switch
        {
            TopologyAction.Couple => TopologyAction.Uncouple,
            TopologyAction.Uncouple => TopologyAction.Couple,
            TopologyAction.ChainCouple => TopologyAction.ChainUncouple,
            TopologyAction.Break => TopologyAction.Couple,
            _ => TopologyAction.ChainCouple,
        };
    }

    /// <summary>A coupler: its car's NetId and which end.</summary>
    public struct CouplerRef
    {
        public uint Car;
        public bool Front;

        public CouplerRef(uint car, bool front)
        {
            Car = car;
            Front = front;
        }

        public void Write(NetWriter w)
        {
            w.UInt(Car);
            w.Bool(Front);
        }

        public static CouplerRef Read(NetReader r) => new CouplerRef(r.UInt(), r.Bool());

        public override string ToString() => $"{Car}{(Front ? "F" : "R")}";
    }

    public enum HelloPurpose : byte
    {
        Join = 0,
        FetchSave = 1,
    }

    public sealed class Hello
    {
        public const uint Protocol = 29;
        public uint ProtocolVersion = Protocol;
        public string ModVersion;
        public string PlayerKey;
        public string Name;

        public HelloPurpose Purpose = HelloPurpose.Join;

        public List<ModInfo> Mods = new List<ModInfo>();

        public Dictionary<string, string> Tables = new Dictionary<string, string>();

        public Dictionary<string, string> Settings = new Dictionary<string, string>();

        public const int MaxSettings = 256, MaxSettingKey = 128, MaxSettingValue = 1024;

        public Dictionary<string, string> SettingsDigests = new Dictionary<string, string>();

        public void Write(NetWriter w)
        {
            // Protocol first, alone, so any later version can still read it and refuse cleanly.
            w.Byte((byte)MsgType.Hello);
            w.UInt(ProtocolVersion);
            w.String(ModVersion);
            w.String(PlayerKey);
            w.String(Name);
            w.Byte((byte)Purpose);
            w.UShort((ushort)Mods.Count);
            foreach (var m in Mods)
            {
                m.Write(w);
            }
            w.UShort((ushort)Tables.Count);
            foreach (var kv in Tables)
            {
                w.String(kv.Key);
                w.String(kv.Value);
            }
            w.UShort((ushort)Settings.Count);
            foreach (var kv in Settings)
            {
                w.String(kv.Key);
                w.String(kv.Value);
            }
            w.UShort((ushort)SettingsDigests.Count);
            foreach (var kv in SettingsDigests)
            {
                w.String(kv.Key);
                w.String(kv.Value);
            }
        }

        /// <summary>The protocol number alone, read before anything else of a hello.</summary>
        public static uint ReadProtocol(NetReader r) => r.UInt();

        /// <summary>The rest of a hello, once its protocol is known to be this one.</summary>
        public static Hello ReadBody(NetReader r, uint protocol)
        {
            var h = new Hello { ProtocolVersion = protocol, ModVersion = r.String(), PlayerKey = r.String(), Name = r.String() };
            if (h.ModVersion == null || string.IsNullOrEmpty(h.PlayerKey) || h.Name == null)
            {
                throw new MalformedMessageException("hello without version, key or name");
            }
            byte purpose = r.Byte();
            if (purpose > (byte)HelloPurpose.FetchSave)
            {
                throw new MalformedMessageException($"hello purpose {purpose}");
            }
            h.Purpose = (HelloPurpose)purpose;
            int n = r.Count(1024);
            for (int i = 0; i < n; i++)
            {
                h.Mods.Add(ModInfo.Read(r));
            }
            n = r.Count(64);
            for (int i = 0; i < n; i++)
            {
                h.Tables[r.String() ?? throw new MalformedMessageException("table without a name")] = r.String();
            }
            n = r.Count(MaxSettings);
            for (int i = 0; i < n; i++)
            {
                string key = r.String();
                string value = r.String();
                if (string.IsNullOrEmpty(key) || key.Length > MaxSettingKey || value == null || value.Length > MaxSettingValue)
                {
                    throw new MalformedMessageException("bad join setting");
                }
                h.Settings[key] = value;
            }
            n = r.Count(1024);
            for (int i = 0; i < n; i++)
            {
                string mod = r.String();
                string digest = r.String();
                if (string.IsNullOrEmpty(mod) || mod.Length > ModSettingsMessage.MaxModId || digest == null || digest.Length > ModSettingsMessage.MaxDigest)
                {
                    throw new MalformedMessageException("bad settings digest");
                }
                h.SettingsDigests[mod] = digest;
            }
            return h;
        }

        public static Hello Read(NetReader r) => ReadBody(r, ReadProtocol(r));
    }

    public sealed class Welcome
    {
        public byte PlayerId;
        public double HostTime;
        public uint LastInput;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Welcome);
            w.Byte(PlayerId);
            w.Double(HostTime);
            w.UInt(LastInput);
        }

        public static Welcome Read(NetReader r) => new Welcome { PlayerId = r.Byte(), HostTime = r.Double(), LastInput = r.UInt() };
    }

    public sealed class SpawnedCar
    {
        public string Livery;

        /// <summary>The game's car ID (e.g. "L-001") and GUID, the same on every machine.</summary>
        public string GameId;
        public string Guid;
        public CarState State;

        /// <summary>The logic car's cargo (the game's CargoType value, 0 none) and amount.</summary>
        public int Cargo;
        public float CargoAmount;
    }

    /// <summary>Host to everyone: a car's cargo changed (loaded, unloaded, dumped).</summary>
    public sealed class CarCargo
    {
        public uint Car;
        public int Cargo;
        public float Amount;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.CarCargo);
            w.UInt(Car);
            w.Int(Cargo);
            w.Float(Amount);
        }

        public static CarCargo Read(NetReader r)
        {
            var m = new CarCargo { Car = r.UInt(), Cargo = r.Int(), Amount = r.Float() };
            if (float.IsNaN(m.Amount) || float.IsInfinity(m.Amount) || m.Amount < 0)
            {
                throw new MalformedMessageException($"car {m.Car} cargo amount {m.Amount}");
            }
            return m;
        }
    }

    /// <summary>Cars the receiver must create, with their current owner and epoch.</summary>
    public sealed class SpawnCars
    {
        /// <summary>
        /// The join's list of every car in the host's world: the receiver takes its own copy of
        /// each (same GUID, from the host's save) and removes any car not listed.
        /// </summary>
        public bool Complete;

        public readonly List<(SpawnedCar car, byte owner)> Cars = new List<(SpawnedCar, byte)>();

        /// <summary>The most cars one message may list (a world holds a few hundred).</summary>
        public const int MaxCars = 4096;

        /// <summary>Couplings among these cars (and cars the receiver already has).</summary>
        public readonly List<(CouplerRef a, CouplerRef b)> Couplings = new List<(CouplerRef, CouplerRef)>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.SpawnCars);
            w.Bool(Complete);
            w.UShort((ushort)Cars.Count);
            foreach (var (car, owner) in Cars)
            {
                w.String(car.Livery);
                w.String(car.GameId);
                w.String(car.Guid);
                w.Byte(owner);
                car.State.Write(w, full: false);
                w.Int(car.Cargo);
                w.Float(car.CargoAmount);
            }
            CouplingState.WriteLinks(w, Couplings);
        }

        public static SpawnCars Read(NetReader r)
        {
            var m = new SpawnCars { Complete = r.Bool() };
            int n = r.Count(MaxCars);
            for (int i = 0; i < n; i++)
            {
                var car = new SpawnedCar { Livery = r.String(), GameId = r.String(), Guid = r.String() };
                var owner = r.Byte();
                car.State = CarState.Read(r);
                car.Cargo = r.Int();
                car.CargoAmount = r.Float();
                if (float.IsNaN(car.CargoAmount) || float.IsInfinity(car.CargoAmount) || car.CargoAmount < 0)
                {
                    throw new MalformedMessageException($"car {car.GameId} cargo amount {car.CargoAmount}");
                }
                m.Cars.Add((car, owner));
            }
            CouplingState.ReadLinks(r, m.Couplings);
            return m;
        }
    }

    /// <summary>Host to everyone: these cars left the host's world (deleted, sold, scrapped).</summary>
    public sealed class DeleteCars
    {
        public readonly List<uint> Cars = new List<uint>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.DeleteCars);
            OwnerChanged.WriteIds(w, Cars);
        }

        public static DeleteCars Read(NetReader r)
        {
            var m = new DeleteCars();
            OwnerChanged.ReadIds(r, m.Cars);
            return m;
        }
    }

    /// <summary>
    /// Host to everyone: these cars now belong to <see cref="Owner"/> under <see cref="Epoch"/>.
    /// <see cref="Pending"/> while the old owner has not yet released them.
    /// </summary>
    public sealed class OwnerChanged
    {
        public uint Epoch;
        public byte Owner;
        public bool Pending;
        public readonly List<uint> Cars = new List<uint>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.OwnerChanged);
            w.UInt(Epoch);
            w.Byte(Owner);
            w.Bool(Pending);
            WriteIds(w, Cars);
        }

        public static OwnerChanged Read(NetReader r)
        {
            var m = new OwnerChanged { Epoch = r.UInt(), Owner = r.Byte(), Pending = r.Bool() };
            ReadIds(r, m.Cars);
            return m;
        }

        internal static void WriteIds(NetWriter w, List<uint> ids)
        {
            w.UShort((ushort)ids.Count);
            foreach (var id in ids)
            {
                w.UInt(id);
            }
        }

        internal static void ReadIds(NetReader r, List<uint> ids)
        {
            int n = r.Count(4096);
            for (int i = 0; i < n; i++)
            {
                ids.Add(r.UInt());
            }
        }
    }

    /// <summary>Host to the old owner: stop simulating these cars and send their state.</summary>
    public sealed class Release
    {
        public uint Epoch;
        public byte To;
        public readonly List<uint> Cars = new List<uint>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Release);
            w.UInt(Epoch);
            w.Byte(To);
            OwnerChanged.WriteIds(w, Cars);
        }

        public static Release Read(NetReader r)
        {
            var m = new Release { Epoch = r.UInt(), To = r.Byte() };
            OwnerChanged.ReadIds(r, m.Cars);
            return m;
        }
    }

    public sealed class CarsMissing
    {
        public bool Found;
        public uint Epoch;
        public readonly List<uint> Cars = new List<uint>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.CarsMissing);
            w.Bool(Found);
            w.UInt(Epoch);
            OwnerChanged.WriteIds(w, Cars);
        }

        public static CarsMissing Read(NetReader r)
        {
            var m = new CarsMissing { Found = r.Bool(), Epoch = r.UInt() };
            OwnerChanged.ReadIds(r, m.Cars);
            return m;
        }
    }

    /// <summary>Released (old owner to host) and Grant (host to new owner) carry the same handoff state.</summary>
    public sealed class Handoff
    {
        public MsgType Type;
        public uint Epoch;
        public double HostTime;
        public readonly List<(CouplerRef a, CouplerRef b)> Couplings = new List<(CouplerRef, CouplerRef)>();
        public readonly List<CarState> States = new List<CarState>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)Type);
            w.UInt(Epoch);
            w.Double(HostTime);
            w.UShort((ushort)States.Count);
            foreach (var s in States)
            {
                s.Write(w, full: true);
            }
            if (Type == MsgType.Released)
            {
                CouplingState.WriteLinks(w, Couplings);
            }
        }

        public static Handoff Read(MsgType type, NetReader r)
        {
            var m = new Handoff { Type = type, Epoch = r.UInt(), HostTime = r.Double() };
            int n = r.Count(4096);
            for (int i = 0; i < n; i++)
            {
                m.States.Add(CarState.Read(r));
            }
            if (type == MsgType.Released)
            {
                CouplingState.ReadLinks(r, m.Couplings);
            }
            return m;
        }
    }

    /// <summary>Owner's fast state of the cars it simulates, at a host time.</summary>
    public sealed class Snapshot
    {
        public byte Sender;
        public uint Sequence;
        public double HostTime;
        public readonly List<CarState> States = new List<CarState>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Snapshot);
            w.Byte(Sender);
            w.UInt(Sequence);
            w.Double(HostTime);
            w.UShort((ushort)States.Count);
            foreach (var s in States)
            {
                s.Write(w, full: false);
            }
        }

        public static Snapshot Read(NetReader r)
        {
            var m = new Snapshot { Sender = r.Byte(), Sequence = r.UInt(), HostTime = r.Double() };
            int n = r.Count(4096);
            for (int i = 0; i < n; i++)
            {
                m.States.Add(CarState.Read(r));
            }
            return m;
        }
    }

    /// <summary>A coupling change made by the owner of both cars (or a request for one).</summary>
    public sealed class Topology
    {
        public MsgType Type = MsgType.Topology;
        public uint RequestId;
        public byte Sender;
        public TopologyAction Action;
        public CouplerRef A;
        public CouplerRef B;
        public uint EpochA, EpochB;

        public void Write(NetWriter w)
        {
            w.Byte((byte)Type);
            w.UInt(RequestId);
            w.Byte(Sender);
            w.Byte((byte)Action);
            A.Write(w);
            B.Write(w);
            w.UInt(EpochA);
            w.UInt(EpochB);
        }

        public static Topology Read(MsgType type, NetReader r)
        {
            var m = new Topology { Type = type, RequestId = r.UInt(), Sender = r.Byte() };
            var action = r.Byte();
            if (action < (byte)TopologyAction.Couple || action > (byte)TopologyAction.Break)
            {
                throw new MalformedMessageException("bad topology action");
            }
            m.Action = (TopologyAction)action;
            m.A = CouplerRef.Read(r);
            m.B = CouplerRef.Read(r);
            m.EpochA = r.UInt();
            m.EpochB = r.UInt();
            return m;
        }
    }

    public static class SimpleMessages
    {
        public static byte[] Refuse(string reason)
        {
            var w = new NetWriter();
            w.Byte((byte)MsgType.Refuse);
            w.String(reason);
            return w.ToArray();
        }

        public static byte[] SimulationLease(double clientTime)
        {
            var w = new NetWriter(9);
            w.Byte((byte)MsgType.SimulationLease);
            w.Double(clientTime);
            return w.ToArray();
        }

        public static byte[] Ping(double clientTime)
        {
            var w = new NetWriter(16);
            w.Byte((byte)MsgType.Ping);
            w.Double(clientTime);
            return w.ToArray();
        }

        public static byte[] Pong(double clientTime, double hostTime)
        {
            var w = new NetWriter(24);
            w.Byte((byte)MsgType.Pong);
            w.Double(clientTime);
            w.Double(hostTime);
            return w.ToArray();
        }

        public static byte[] Player(MsgType type, byte id, string name)
        {
            var w = new NetWriter();
            w.Byte((byte)type);
            w.Byte(id);
            w.String(name);
            return w.ToArray();
        }

        public static byte[] Claim(MsgType type, uint car)
        {
            var w = new NetWriter(8);
            w.Byte((byte)type);
            w.UInt(car);
            return w.ToArray();
        }

        public static byte[] Barrier(MsgType type, string name)
        {
            var w = new NetWriter();
            w.Byte((byte)type);
            w.String(name);
            return w.ToArray();
        }
    }
}
