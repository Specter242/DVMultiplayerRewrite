using System;
using System.Collections.Generic;

namespace DvMp.Core.Net
{
    /// <summary>
    /// An in-memory network for tests: one server transport and any number of client transports,
    /// with simulated one-way latency and loss on the unreliable channel, driven by an explicit clock.
    /// </summary>
    public sealed class LoopbackNetwork
    {
        private readonly List<Pending> inFlight = new List<Pending>();
        private readonly Random random;
        private long sequence;

        public LoopbackNetwork(int seed = 1)
        {
            random = new Random(seed);
        }

        public double Now { get; private set; }

        public double LatencySeconds { get; set; }

        public double UnreliableLoss { get; set; }

        public LoopbackTransport Server { get; private set; }

        public LoopbackTransport CreateServer()
        {
            Server = new LoopbackTransport(this, isServer: true);
            return Server;
        }

        public LoopbackTransport Connect()
        {
            var client = new LoopbackTransport(this, isServer: false);
            var id = Server.AddPeer(client);
            client.ServerSide = id;
            client.Enqueue(new Event(EventKind.Connected, TransportConstants.ServerPeer, Channel.Reliable, null));
            Server.Enqueue(new Event(EventKind.Connected, id, Channel.Reliable, null));
            return client;
        }

        public void Advance(double seconds)
        {
            Now += seconds;
            inFlight.Sort((a, b) => a.DeliverAt != b.DeliverAt ? a.DeliverAt.CompareTo(b.DeliverAt) : a.Order.CompareTo(b.Order));
            var due = inFlight.FindAll(p => p.DeliverAt <= Now);
            inFlight.RemoveAll(p => p.DeliverAt <= Now);
            foreach (var p in due)
            {
                p.Target.Enqueue(new Event(EventKind.Data, p.FromPeer, p.Channel, p.Data));
            }
        }

        internal void Transmit(LoopbackTransport target, int fromPeer, Channel channel, byte[] data)
        {
            if (channel == Channel.Unreliable && UnreliableLoss > 0 && random.NextDouble() < UnreliableLoss)
            {
                return;
            }
            double at = Now + LatencySeconds;
            if (channel == Channel.Reliable)
            {
                // Reducing latency cannot let a renewal overtake a release already on this stream.
                var previous = inFlight.FindLast(p => p.Channel == channel && p.Target == target && p.FromPeer == fromPeer);
                if (previous != null)
                {
                    at = Math.Max(at, previous.DeliverAt);
                }
            }
            var copy = (byte[])data.Clone();
            inFlight.Add(new Pending { Target = target, FromPeer = fromPeer, Channel = channel, Data = copy, DeliverAt = at, Order = sequence++ });
        }

        private sealed class Pending
        {
            public LoopbackTransport Target;
            public int FromPeer;
            public Channel Channel;
            public byte[] Data;
            public double DeliverAt;
            public long Order;
        }

        internal enum EventKind
        {
            Connected,
            Disconnected,
            Data,
        }

        internal readonly struct Event
        {
            public Event(EventKind kind, int peer, Channel channel, byte[] data)
            {
                Kind = kind;
                Peer = peer;
                Channel = channel;
                Data = data;
            }

            public EventKind Kind { get; }
            public int Peer { get; }
            public Channel Channel { get; }
            public byte[] Data { get; }
        }
    }

    public sealed class LoopbackTransport : ITransport
    {
        private readonly LoopbackNetwork network;
        private readonly bool isServer;
        private readonly Dictionary<int, LoopbackTransport> peers = new Dictionary<int, LoopbackTransport>();
        private readonly Queue<LoopbackNetwork.Event> events = new Queue<LoopbackNetwork.Event>();
        private int nextPeer = 1;

        internal LoopbackTransport(LoopbackNetwork network, bool isServer)
        {
            this.network = network;
            this.isServer = isServer;
        }

        /// <summary>This client's peer ID on the server.</summary>
        internal int ServerSide { get; set; }

        internal LoopbackTransport ServerTransport => network.Server;

        public event Action<int> PeerConnected;

        public event Action<int, string> PeerDisconnected;

        public event Action<int, Channel, byte[]> Received;

        internal int AddPeer(LoopbackTransport client)
        {
            var id = nextPeer++;
            peers[id] = client;
            return id;
        }

        internal void Enqueue(LoopbackNetwork.Event e) => events.Enqueue(e);

        public void Send(int peer, Channel channel, byte[] data)
        {
            if (isServer)
            {
                if (peers.TryGetValue(peer, out var client))
                {
                    network.Transmit(client, TransportConstants.ServerPeer, channel, data);
                }
            }
            else if (ServerSide != 0)
            {
                network.Transmit(network.Server, ServerSide, channel, data);
            }
        }

        public void Disconnect(int peer, string reason)
        {
            if (isServer)
            {
                if (peers.TryGetValue(peer, out var client))
                {
                    peers.Remove(peer);
                    client.Enqueue(new LoopbackNetwork.Event(LoopbackNetwork.EventKind.Disconnected, TransportConstants.ServerPeer, Channel.Reliable, System.Text.Encoding.UTF8.GetBytes(reason ?? "")));
                    client.ServerSide = 0;
                }
                Enqueue(new LoopbackNetwork.Event(LoopbackNetwork.EventKind.Disconnected, peer, Channel.Reliable, System.Text.Encoding.UTF8.GetBytes(reason ?? "")));
            }
            else if (ServerSide != 0)
            {
                network.Server.Disconnect(ServerSide, reason);
            }
        }

        public void Poll()
        {
            while (events.Count > 0)
            {
                var e = events.Dequeue();
                switch (e.Kind)
                {
                    case LoopbackNetwork.EventKind.Connected:
                        PeerConnected?.Invoke(e.Peer);
                        break;
                    case LoopbackNetwork.EventKind.Disconnected:
                        PeerDisconnected?.Invoke(e.Peer, System.Text.Encoding.UTF8.GetString(e.Data));
                        break;
                    default:
                        Received?.Invoke(e.Peer, e.Channel, e.Data);
                        break;
                }
            }
        }

        public int RoundTripMs(int peer) => (int)(network.LatencySeconds * 2000);

        /// <summary>A client's proven identity, as a Steam connection would carry; null by default.</summary>
        public string Identity { get; set; }

        public string PeerIdentity(int peer) => peers.TryGetValue(peer, out var p) ? p.Identity : null;

        public void Dispose()
        {
        }
    }
}
