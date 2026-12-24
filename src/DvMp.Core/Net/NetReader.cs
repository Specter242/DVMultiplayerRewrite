using System;
using System.Text;

namespace DvMp.Core.Net
{
    /// <summary>Thrown for a malformed message; the session drops that message only.</summary>
    public sealed class MalformedMessageException : Exception
    {
        public MalformedMessageException(string message) : base(message)
        {
        }
    }

    /// <summary>Little-endian binary reader with bounds checks on every read.</summary>
    public sealed class NetReader
    {
        private readonly byte[] data;
        private readonly int end;

        public NetReader(byte[] data) : this(data, 0, data.Length)
        {
        }

        public NetReader(byte[] data, int offset, int count)
        {
            if (offset < 0 || count < 0 || offset + count > data.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            this.data = data;
            Position = offset;
            end = offset + count;
        }

        public int Position { get; private set; }

        public int Remaining => end - Position;

        private void Need(int n)
        {
            if (Position + n > end)
            {
                throw new MalformedMessageException($"read past end ({n} bytes at {Position}, end {end})");
            }
        }

        public byte Byte()
        {
            Need(1);
            return data[Position++];
        }

        public bool Bool()
        {
            var b = Byte();
            if (b > 1)
            {
                throw new MalformedMessageException("bad bool");
            }
            return b == 1;
        }

        public sbyte SByte() => unchecked((sbyte)Byte());

        public ushort UShort()
        {
            Need(2);
            var v = (ushort)(data[Position] | (data[Position + 1] << 8));
            Position += 2;
            return v;
        }

        public uint UInt()
        {
            Need(4);
            var v = (uint)(data[Position] | (data[Position + 1] << 8) | (data[Position + 2] << 16) | (data[Position + 3] << 24));
            Position += 4;
            return v;
        }

        public int Int() => unchecked((int)UInt());

        public ulong ULong()
        {
            ulong lo = UInt();
            ulong hi = UInt();
            return lo | (hi << 32);
        }

        public float Float() => BitConverterCompat.UInt32ToSingle(UInt());

        public double Double() => BitConverter.Int64BitsToDouble(unchecked((long)ULong()));

        public string String()
        {
            var len = UShort();
            if (len == ushort.MaxValue)
            {
                return null;
            }
            Need(len);
            var s = Encoding.UTF8.GetString(data, Position, len);
            Position += len;
            return s;
        }

        public byte[] Blob(int max = 16 * 1024 * 1024)
        {
            var len = UInt();
            if (len > max)
            {
                throw new MalformedMessageException($"blob of {len} bytes over the limit {max}");
            }
            Need((int)len);
            var v = new byte[len];
            Buffer.BlockCopy(data, Position, v, 0, (int)len);
            Position += (int)len;
            return v;
        }

        /// <summary>A count read from the wire, bounded so a bad message cannot allocate without limit.</summary>
        public int Count(int max)
        {
            var n = UShort();
            if (n > max)
            {
                throw new MalformedMessageException($"count {n} over the limit {max}");
            }
            return n;
        }
    }
}
