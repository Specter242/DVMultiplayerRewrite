using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>A mod's message: the player it is from (<see cref="HostSession.HostId"/> for the host's session), and its bytes.</summary>
    public delegate void ModHandler(byte player, byte[] payload);

    public enum ModRoute : byte
    {
        /// <summary>The host's session (<see cref="HostSession.ModServer"/>).</summary>
        Host = 0,

        /// <summary>The side of the player simulating a car, whoever that is now (a request about the car).</summary>
        Owner = 1,

        /// <summary>Every other player's side.</summary>
        All = 2,

        /// <summary>One player's side.</summary>
        Player = 3,
    }

    public sealed class ModMessage
    {
        public const int MaxChannel = 128;
        public const int MaxPayload = 60 * 1024;

        /// <summary>An unreliable message larger than this goes reliably (one datagram).</summary>
        public const int MaxUnreliable = 1000;

        private const int UnreliableBit = 0x80;

        public ModRoute Route;

        /// <summary>To the server: whether the host relays it reliably.</summary>
        public bool Reliable = true;

        /// <summary><see cref="ModRoute.Owner"/>: the car.</summary>
        public uint Car;

        /// <summary>To the server: the target of <see cref="ModRoute.Player"/>. To a client: who sent it.</summary>
        public byte Player;

        public string Channel;
        public byte[] Payload;

        public void WriteToServer(NetWriter w)
        {
            w.Byte((byte)MsgType.ModToServer);
            w.Byte((byte)((byte)Route | (Reliable ? 0 : UnreliableBit)));
            if (Route == ModRoute.Owner)
            {
                w.UInt(Car);
            }
            else if (Route == ModRoute.Player)
            {
                w.Byte(Player);
            }
            w.String(Channel);
            w.Blob(Payload);
        }

        public static ModMessage ReadToServer(NetReader r)
        {
            byte route = r.Byte();
            var m = new ModMessage { Route = (ModRoute)(route & ~UnreliableBit), Reliable = (route & UnreliableBit) == 0 };
            if (m.Route > ModRoute.Player)
            {
                throw new MalformedMessageException("mod route");
            }
            if (m.Route == ModRoute.Owner)
            {
                m.Car = r.UInt();
            }
            else if (m.Route == ModRoute.Player)
            {
                m.Player = r.Byte();
            }
            ReadBody(r, m);
            return m;
        }

        public void WriteToClient(NetWriter w)
        {
            w.Byte((byte)MsgType.ModToClient);
            w.Byte(Player);
            w.String(Channel);
            w.Blob(Payload);
        }

        public static ModMessage ReadToClient(NetReader r)
        {
            var m = new ModMessage { Player = r.Byte() };
            ReadBody(r, m);
            return m;
        }

        private static void ReadBody(NetReader r, ModMessage m)
        {
            m.Channel = r.String();
            if (string.IsNullOrEmpty(m.Channel) || m.Channel.Length > MaxChannel)
            {
                throw new MalformedMessageException("mod message channel");
            }
            m.Payload = r.Blob(MaxPayload);
        }

        internal static void Check(string channel, byte[] payload)
        {
            if (string.IsNullOrEmpty(channel) || channel.Length > MaxChannel)
            {
                throw new ArgumentException("a mod channel or key is 1 to 128 characters", nameof(channel));
            }
            if (payload == null || payload.Length > MaxPayload)
            {
                throw new ArgumentException($"a mod message or state is at most {MaxPayload} bytes", nameof(payload));
            }
        }

        internal static Channel ChannelFor(bool reliable, byte[] payload) =>
            reliable || payload.Length > MaxUnreliable ? Net.Channel.Reliable : Net.Channel.Unreliable;
    }

    public sealed class CarModState
    {
        public uint Car;
        public string Key;
        public byte[] Value;

        /// <summary>To a client: who set it.</summary>
        public byte Player;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.CarModState);
            w.UInt(Car);
            w.Byte(Player);
            w.String(Key);
            w.Blob(Value);
        }

        public static CarModState Read(NetReader r)
        {
            var m = new CarModState { Car = r.UInt(), Player = r.Byte(), Key = r.String() };
            if (string.IsNullOrEmpty(m.Key) || m.Key.Length > ModMessage.MaxChannel)
            {
                throw new MalformedMessageException("car mod state key");
            }
            m.Value = r.Blob(ModMessage.MaxPayload);
            return m;
        }
    }

    public sealed class WorldModState
    {
        public string Key;
        public byte[] Value;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.WorldModState);
            w.String(Key);
            w.Blob(Value);
        }

        public static WorldModState Read(NetReader r)
        {
            var m = new WorldModState { Key = r.String() };
            if (string.IsNullOrEmpty(m.Key) || m.Key.Length > ModMessage.MaxChannel)
            {
                throw new MalformedMessageException("world mod state key");
            }
            m.Value = r.Blob(ModMessage.MaxPayload);
            return m;
        }
    }

    /// <summary>One side's handlers of mod messages, by channel.</summary>
    public sealed class ModHub
    {
        private readonly Dictionary<string, ModHandler> handlers = new Dictionary<string, ModHandler>(StringComparer.Ordinal);
        private readonly ILog log;

        public ModHub(ILog log)
        {
            this.log = log;
        }

        /// <summary>Messages that arrived for a channel nobody here handles (a mod one side lacks).</summary>
        public int Unhandled { get; private set; }

        public void Register(string channel, ModHandler handler)
        {
            ModMessage.Check(channel, Array.Empty<byte>());
            handlers[channel] = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public void Unregister(string channel) => handlers.Remove(channel);

        /// <summary>Called for a channel with no handler here; true if it handled the message.</summary>
        public Func<byte, string, byte[], bool> Fallback { get; set; }

        internal void Deliver(byte player, string channel, byte[] payload)
        {
            if (!handlers.TryGetValue(channel, out var handler))
            {
                if (Fallback != null && Fallback(player, channel, payload))
                {
                    return;
                }
                if (Unhandled++ == 0)
                {
                    log.Warn($"mod message on {channel}, which nothing here handles");
                }
                return;
            }
            handler(player, payload);
        }
    }

    public sealed class ModStates
    {
        private readonly Dictionary<(uint car, string key), byte[]> cars = new Dictionary<(uint, string), byte[]>();
        private readonly Dictionary<string, byte[]> world = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        /// <summary>Another player's (or the host's) state of a car arrived: car, key, who set it.</summary>
        public event Action<uint, string, byte> CarChanged;

        /// <summary>The host's world state arrived.</summary>
        public event Action<string> WorldChanged;

        /// <summary>A car's state held here changed, set here or heard: car, key.</summary>
        public event Action<uint, string> CarStored;

        public bool TryGetCar(uint car, string key, out byte[] value) => cars.TryGetValue((car, key), out value);

        public bool TryGetWorld(string key, out byte[] value) => world.TryGetValue(key, out value);

        /// <summary>Every car's states held here.</summary>
        public IEnumerable<(uint car, string key, byte[] value)> CarEntries() =>
            new List<(uint, string, byte[])>(System.Linq.Enumerable.Select(cars, kv => (kv.Key.car, kv.Key.key, kv.Value)));

        /// <summary>Every world state held here.</summary>
        public IEnumerable<(string key, byte[] value)> WorldEntries() =>
            new List<(string, byte[])>(System.Linq.Enumerable.Select(world, kv => (kv.Key, kv.Value)));

        internal void SetCar(uint car, string key, byte[] value)
        {
            cars[(car, key)] = value;
            CarStored?.Invoke(car, key);
        }

        internal void OnCar(CarModState m)
        {
            cars[(m.Car, m.Key)] = m.Value;
            CarStored?.Invoke(m.Car, m.Key);
            CarChanged?.Invoke(m.Car, m.Key, m.Player);
        }

        internal void OnWorld(WorldModState m)
        {
            world[m.Key] = m.Value;
            WorldChanged?.Invoke(m.Key);
        }

        internal void Forget(uint car)
        {
            foreach (var k in new List<(uint, string)>(cars.Keys))
            {
                if (k.Item1 == car)
                {
                    cars.Remove(k);
                }
            }
        }

        internal void Clear()
        {
            cars.Clear();
            world.Clear();
        }
    }
}
