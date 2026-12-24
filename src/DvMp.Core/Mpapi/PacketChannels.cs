using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using DvMp.Core.Session;

namespace DvMp.Core.Mpapi
{
    public static class PacketChannels
    {
        public const string Prefix = "mpapi.";

        /// <summary>Characters of hash ('#' and 16 hex digits) at the end of a shortened channel.</summary>
        private const int HashPart = 17;

        public static string For(Type type) => For(type.FullName ?? type.Name);

        public static string For(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
            {
                throw new ArgumentException("a packet type has a name", nameof(typeName));
            }
            string channel = Prefix + typeName;
            if (channel.Length <= ModMessage.MaxChannel)
            {
                return channel;
            }
            int keep = ModMessage.MaxChannel - Prefix.Length - HashPart;
            return Prefix + typeName.Substring(0, keep) + "#" + Fnv64(typeName).ToString("x16");
        }

        /// <summary>FNV-1a over the name's UTF-8 bytes: stable across runs and machines, unlike <see cref="string.GetHashCode"/>.</summary>
        internal static ulong Fnv64(string text)
        {
            ulong h = 14695981039346656037UL;
            foreach (byte b in Encoding.UTF8.GetBytes(text))
            {
                h ^= b;
                h *= 1099511628211UL;
            }
            return h;
        }
    }

    /// <summary>
    /// The payload of an MPAPI <c>ISerializablePacket</c>: one byte (0 as written, 1 gzip) and the
    /// mod's own bytes. Like Multiplayer, bytes from 1024 up are compressed (here only when that
    /// makes them smaller), so a larger packet fits DvMp's 60 KiB message.
    /// </summary>
    public static class SerializedEnvelope
    {
        public const int CompressFrom = 1024;

        /// <summary>The most a compressed packet may expand to (a guard against a hostile one).</summary>
        public const int MaxExpanded = 8 * 1024 * 1024;

        private const byte Plain = 0, Gzip = 1;

        public static byte[] Wrap(byte[] raw)
        {
            if (raw == null)
            {
                throw new ArgumentNullException(nameof(raw));
            }
            byte[] body = raw;
            byte flag = Plain;
            if (raw.Length >= CompressFrom)
            {
                var packed = Compress(raw);
                if (packed.Length < raw.Length)
                {
                    body = packed;
                    flag = Gzip;
                }
            }
            var payload = new byte[body.Length + 1];
            payload[0] = flag;
            Buffer.BlockCopy(body, 0, payload, 1, body.Length);
            return payload;
        }

        public static byte[] Unwrap(byte[] payload)
        {
            if (payload == null || payload.Length == 0)
            {
                throw new MalformedPacketException("an empty serializable packet");
            }
            var body = new byte[payload.Length - 1];
            Buffer.BlockCopy(payload, 1, body, 0, body.Length);
            switch (payload[0])
            {
                case Plain:
                    return body;
                case Gzip:
                    return Expand(body);
                default:
                    throw new MalformedPacketException($"a serializable packet's flag {payload[0]}");
            }
        }

        private static byte[] Compress(byte[] data)
        {
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionMode.Compress))
                {
                    gzip.Write(data, 0, data.Length);
                }
                return output.ToArray();
            }
        }

        private static byte[] Expand(byte[] data)
        {
            try
            {
                using (var input = new MemoryStream(data))
                using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[8192];
                    int n;
                    while ((n = gzip.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (output.Length + n > MaxExpanded)
                        {
                            throw new MalformedPacketException($"a serializable packet expands past {MaxExpanded} bytes");
                        }
                        output.Write(buffer, 0, n);
                    }
                    return output.ToArray();
                }
            }
            catch (InvalidDataException e)
            {
                throw new MalformedPacketException("a serializable packet's gzip data is bad", e);
            }
        }
    }
}
