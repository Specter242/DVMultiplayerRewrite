using System;

namespace DvMp.Core.Net
{
    public enum Channel : byte
    {
        /// <summary>Delivered once, in order.</summary>
        Reliable = 0,

        /// <summary>May be lost; older packets than one already delivered are dropped.</summary>
        Unreliable = 1,
    }

    /// <summary>
    /// A connection-oriented transport. A server transport has many peers; a client transport has one
    /// peer, the host, with ID <see cref="ServerPeer"/>. Events are raised only from <see cref="Poll"/>,
    /// on the caller's thread.
    /// </summary>
    public interface ITransport : IDisposable
    {
        event Action<int> PeerConnected;

        event Action<int, string> PeerDisconnected;

        event Action<int, Channel, byte[]> Received;

        void Send(int peer, Channel channel, byte[] data);

        void Disconnect(int peer, string reason);

        void Poll();

        /// <summary>Round-trip time to a peer in milliseconds, or -1 when not known.</summary>
        int RoundTripMs(int peer);

        string PeerIdentity(int peer);
    }

    public static class TransportConstants
    {
        public const int ServerPeer = 0;
    }
}
