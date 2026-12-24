using System;
using System.Collections.Generic;

namespace DvMp.Core.Net
{
    /// <summary>
    /// Gives a transport whose unreliable messages are unordered (Steam's) the
    /// <see cref="Channel.Unreliable"/> contract: each packet carries its channel and, when
    /// unreliable, a 16-bit sequence number per peer; one older than the newest delivered is dropped.
    /// </summary>
    public sealed class SequencedFraming
    {
        private readonly Dictionary<int, ushort> sent = new Dictionary<int, ushort>();
        private readonly Dictionary<int, ushort> newest = new Dictionary<int, ushort>();

        public byte[] Frame(int peer, Channel channel, byte[] data)
        {
            if (channel == Channel.Reliable)
            {
                var r = new byte[data.Length + 1];
                r[0] = (byte)Channel.Reliable;
                Buffer.BlockCopy(data, 0, r, 1, data.Length);
                return r;
            }
            sent.TryGetValue(peer, out var seq);
            seq++;
            sent[peer] = seq;
            var u = new byte[data.Length + 3];
            u[0] = (byte)Channel.Unreliable;
            u[1] = (byte)seq;
            u[2] = (byte)(seq >> 8);
            Buffer.BlockCopy(data, 0, u, 3, data.Length);
            return u;
        }

        /// <summary>The payload and its channel; false for a stale unreliable packet or a malformed one.</summary>
        public bool Unframe(int peer, byte[] packet, out Channel channel, out byte[] data)
        {
            data = null;
            channel = Channel.Reliable;
            if (packet == null || packet.Length < 1 || packet[0] > (byte)Channel.Unreliable)
            {
                return false;
            }
            channel = (Channel)packet[0];
            int header = 1;
            if (channel == Channel.Unreliable)
            {
                if (packet.Length < 3)
                {
                    return false;
                }
                ushort seq = (ushort)(packet[1] | packet[2] << 8);
                if (newest.TryGetValue(peer, out var last) && (short)(seq - last) <= 0)
                {
                    return false;
                }
                newest[peer] = seq;
                header = 3;
            }
            data = new byte[packet.Length - header];
            Buffer.BlockCopy(packet, header, data, 0, data.Length);
            return true;
        }

        public void Forget(int peer)
        {
            sent.Remove(peer);
            newest.Remove(peer);
        }
    }
}
