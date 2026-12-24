using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DvMp.Core.Net;
using LiteNetLib;

namespace DvMp.Transport.LiteNet
{
    /// <summary>
    /// Direct-IP transport over LiteNetLib (UDP). <see cref="Channel.Reliable"/> maps to
    /// ReliableOrdered, <see cref="Channel.Unreliable"/> to Sequenced. A server's peers are numbered
    /// from 1; a client's only peer, the server, is <see cref="TransportConstants.ServerPeer"/>.
    /// Events are raised only from <see cref="Poll"/>.
    /// </summary>
    public sealed class LiteNetTransport : ITransport
    {
        public const string ConnectionKey = "DvMp/1";

        private readonly EventBasedNetListener listener = new EventBasedNetListener();
        private readonly NetManager manager;
        private readonly bool isServer;
        private readonly Dictionary<int, NetPeer> peers = new Dictionary<int, NetPeer>();
        private readonly Dictionary<NetPeer, int> ids = new Dictionary<NetPeer, int>();
        private int nextId = 1;

        private LiteNetTransport(bool isServer)
        {
            this.isServer = isServer;
            manager = new NetManager(listener)
            {
                AutoRecycle = true,
                UnsyncedEvents = false,
                DisconnectTimeout = 10000,
                ChannelsCount = 1,
            };
            listener.ConnectionRequestEvent += request =>
            {
                if (this.isServer)
                {
                    request.AcceptIfKey(ConnectionKey);
                }
                else
                {
                    request.Reject();
                }
            };
            listener.PeerConnectedEvent += peer =>
            {
                int id = this.isServer ? nextId++ : TransportConstants.ServerPeer;
                peers[id] = peer;
                ids[peer] = id;
                PeerConnected?.Invoke(id);
            };
            listener.PeerDisconnectedEvent += (peer, info) =>
            {
                if (!ids.TryGetValue(peer, out var id))
                {
                    if (!this.isServer)
                    {
                        // A client that never connected: report the failure on the server's ID.
                        PeerDisconnected?.Invoke(TransportConstants.ServerPeer, Describe(info));
                    }
                    return;
                }
                ids.Remove(peer);
                peers.Remove(id);
                PeerDisconnected?.Invoke(id, Describe(info));
            };
            listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
            {
                if (!ids.TryGetValue(peer, out var id))
                {
                    return;
                }
                var data = reader.GetRemainingBytes();
                Received?.Invoke(id, method == DeliveryMethod.ReliableOrdered ? Channel.Reliable : Channel.Unreliable, data);
            };
        }

        public event Action<int> PeerConnected;

        public event Action<int, string> PeerDisconnected;

        public event Action<int, Channel, byte[]> Received;

        public int LocalPort => manager.LocalPort;

        /// <summary>Listens on <paramref name="port"/> (0 picks a free one) on every IPv4 address.</summary>
        public static LiteNetTransport Listen(int port)
        {
            var t = new LiteNetTransport(isServer: true);
            if (!t.manager.Start(IPAddress.Any, IPAddress.IPv6Any, port))
            {
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
            }
            return t;
        }

        public static LiteNetTransport ConnectTo(string host, int port)
        {
            var t = new LiteNetTransport(isServer: false);
            if (!t.manager.Start())
            {
                throw new SocketException((int)SocketError.SocketError);
            }
            t.manager.Connect(host, port, ConnectionKey);
            return t;
        }

        /// <summary>Adds latency and loss on this side, for tests (LiteNetLib's own simulation).</summary>
        public void Simulate(int minLatencyMs, int maxLatencyMs, int lossPercent)
        {
            manager.SimulateLatency = maxLatencyMs > 0;
            manager.SimulationMinLatency = minLatencyMs;
            manager.SimulationMaxLatency = maxLatencyMs;
            manager.SimulatePacketLoss = lossPercent > 0;
            manager.SimulationPacketLossChance = lossPercent;
        }

        public void Send(int peer, Channel channel, byte[] data)
        {
            if (peers.TryGetValue(peer, out var p))
            {
                p.Send(data, Method(channel, data.Length, p.GetMaxSinglePacketSize(DeliveryMethod.Sequenced)));
            }
        }

        /// <summary>
        /// LiteNetLib cannot split a Sequenced packet, so an unreliable message bigger than one
        /// packet (a loco with many readouts, a snapshot of cars carrying mods' state) goes
        /// ReliableUnordered, which it splits; the receiver still sees it as unreliable.
        /// </summary>
        public static DeliveryMethod Method(Channel channel, int length, int maxSequenced) =>
            channel == Channel.Reliable ? DeliveryMethod.ReliableOrdered
            : length > maxSequenced ? DeliveryMethod.ReliableUnordered
            : DeliveryMethod.Sequenced;

        public void Disconnect(int peer, string reason)
        {
            if (peers.TryGetValue(peer, out var p))
            {
                // Flush what is queued (a refusal's reason) before the disconnect.
                manager.TriggerUpdate();
                manager.DisconnectPeer(p, Encoding.UTF8.GetBytes(reason ?? ""));
            }
        }

        public void Poll() => manager.PollEvents();

        public int RoundTripMs(int peer) => peers.TryGetValue(peer, out var p) ? p.RoundTripTime : -1;

        /// <summary>Direct IP proves no identity.</summary>
        public string PeerIdentity(int peer) => null;

        public void Dispose() => manager.Stop();

        private static string Describe(DisconnectInfo info)
        {
            string extra = "";
            if (info.AdditionalData != null && info.AdditionalData.AvailableBytes > 0)
            {
                extra = ": " + Encoding.UTF8.GetString(info.AdditionalData.GetRemainingBytes());
            }
            return info.Reason + extra;
        }
    }
}
