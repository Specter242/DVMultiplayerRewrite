using System;
using System.Text;

namespace DvMp.Core.Mpapi
{
    /// <summary>A packet that cannot be read: too short, too long, or holding bad text.</summary>
    public sealed class MalformedPacketException : Exception
    {
        public MalformedPacketException(string message, Exception inner = null) : base(message, inner) { }
    }

    public sealed class PacketWriter
    {
        /// <summary>LiteNetLib's strict UTF-8: no byte order mark, and invalid text throws.</summary>
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private byte[] buffer;
        private int length;

        public PacketWriter(int capacity = 64)
        {
            buffer = new byte[Math.Max(16, capacity)];
        }

        public int Length => length;

        public byte[] ToArray()
        {
            var copy = new byte[length];
            Buffer.BlockCopy(buffer, 0, copy, 0, length);
            return copy;
        }

        private void Grow(int more)
        {
            if (length + more <= buffer.Length)
            {
                return;
            }
            var bigger = new byte[Math.Max(buffer.Length * 2, length + more)];
            Buffer.BlockCopy(buffer, 0, bigger, 0, length);
            buffer = bigger;
        }

        public void Byte(byte v)
        {
            Grow(1);
            buffer[length++] = v;
        }

        public void SByte(sbyte v) => Byte((byte)v);

        /// <summary>One byte, 1 or 0.</summary>
        public void Bool(bool v) => Byte(v ? (byte)1 : (byte)0);

        public void UShort(ushort v)
        {
            Grow(2);
            buffer[length++] = (byte)v;
            buffer[length++] = (byte)(v >> 8);
        }

        public void Short(short v) => UShort((ushort)v);

        public void Char(char v) => UShort(v);

        public void UInt(uint v)
        {
            Grow(4);
            buffer[length++] = (byte)v;
            buffer[length++] = (byte)(v >> 8);
            buffer[length++] = (byte)(v >> 16);
            buffer[length++] = (byte)(v >> 24);
        }

        public void Int(int v) => UInt((uint)v);

        public void ULong(ulong v)
        {
            UInt((uint)v);
            UInt((uint)(v >> 32));
        }

        public void Long(long v) => ULong((ulong)v);

        public unsafe void Float(float v) => UInt(*(uint*)&v);

        public unsafe void Double(double v) => ULong(*(ulong*)&v);

        public void Bytes(byte[] data)
        {
            Grow(data.Length);
            Buffer.BlockCopy(data, 0, buffer, length, data.Length);
            length += data.Length;
        }

        /// <summary>
        /// A string as LiteNetLib's <c>Put(string, maxLength)</c>: a ushort of its UTF-8 size plus
        /// one (0 for null or empty), then the bytes; cut to <paramref name="maxLength"/>
        /// characters (never inside a surrogate pair). More than 65534 bytes throws.
        /// </summary>
        public void String(string v, int maxLength)
        {
            if (string.IsNullOrEmpty(v))
            {
                UShort(0);
                return;
            }
            int chars = maxLength > 0 && v.Length > maxLength ? maxLength : v.Length;
            if (chars < v.Length && chars > 0 && char.IsHighSurrogate(v[chars - 1]))
            {
                chars--;
            }
            byte[] bytes;
            try
            {
                bytes = Utf8.GetBytes(v.ToCharArray(0, chars));
            }
            catch (EncoderFallbackException e)
            {
                throw new ArgumentException("a string holds invalid UTF-16 (a lone surrogate)", e);
            }
            if (bytes.Length == 0)
            {
                UShort(0);
                return;
            }
            if (bytes.Length > ushort.MaxValue - 1)
            {
                throw new ArgumentException($"a packet's string is at most {ushort.MaxValue - 1} UTF-8 bytes, this one {bytes.Length}");
            }
            UShort((ushort)(bytes.Length + 1));
            Bytes(bytes);
        }

        /// <summary>An array's or list's count, as LiteNetLib writes it: a ushort.</summary>
        public void Count(int count)
        {
            if (count > ushort.MaxValue)
            {
                throw new ArgumentException($"a packet's array or list holds at most {ushort.MaxValue} items, this one {count}");
            }
            UShort((ushort)count);
        }
    }

    /// <summary>Reads what <see cref="PacketWriter"/> writes; a read past the end throws <see cref="MalformedPacketException"/>.</summary>
    public sealed class PacketReader
    {
        private readonly byte[] data;
        private int position;

        public PacketReader(byte[] data)
        {
            this.data = data ?? throw new ArgumentNullException(nameof(data));
        }

        public int Remaining => data.Length - position;

        public bool AtEnd => position == data.Length;

        private void Need(int n)
        {
            if (n < 0 || position + n > data.Length)
            {
                throw new MalformedPacketException($"packet ends early: {n} more bytes needed at {position} of {data.Length}");
            }
        }

        public byte Byte()
        {
            Need(1);
            return data[position++];
        }

        public sbyte SByte() => (sbyte)Byte();

        /// <summary>True only for 1, as LiteNetLib's <c>GetBool</c>.</summary>
        public bool Bool() => Byte() == 1;

        public ushort UShort()
        {
            Need(2);
            ushort v = (ushort)(data[position] | data[position + 1] << 8);
            position += 2;
            return v;
        }

        public short Short() => (short)UShort();

        public char Char() => (char)UShort();

        public uint UInt()
        {
            Need(4);
            uint v = (uint)(data[position] | data[position + 1] << 8 | data[position + 2] << 16 | data[position + 3] << 24);
            position += 4;
            return v;
        }

        public int Int() => (int)UInt();

        public ulong ULong()
        {
            ulong lo = UInt();
            ulong hi = UInt();
            return lo | hi << 32;
        }

        public long Long() => (long)ULong();

        public unsafe float Float()
        {
            uint v = UInt();
            return *(float*)&v;
        }

        public unsafe double Double()
        {
            ulong v = ULong();
            return *(double*)&v;
        }

        public byte[] Bytes(int count)
        {
            Need(count);
            var b = new byte[count];
            Buffer.BlockCopy(data, position, b, 0, count);
            position += count;
            return b;
        }

        /// <summary>As LiteNetLib's <c>GetString(maxLength)</c>: empty for 0, and empty for a string longer than <paramref name="maxLength"/> characters.</summary>
        public string String(int maxLength)
        {
            int size = UShort();
            if (size == 0)
            {
                return string.Empty;
            }
            int bytes = size - 1;
            Need(bytes);
            string s;
            try
            {
                s = PacketWriter.Utf8.GetString(data, position, bytes);
            }
            catch (DecoderFallbackException e)
            {
                throw new MalformedPacketException("a packet's string is not UTF-8", e);
            }
            position += bytes;
            return maxLength > 0 && s.Length > maxLength ? string.Empty : s;
        }

        /// <summary>An array's or list's count, checked against what is left: each item takes at least <paramref name="minItemSize"/> bytes.</summary>
        public int Count(int minItemSize)
        {
            int count = UShort();
            if ((long)count * Math.Max(0, minItemSize) > Remaining)
            {
                throw new MalformedPacketException($"packet ends early: {count} items need at least {count * minItemSize} bytes, {Remaining} left");
            }
            return count;
        }
    }
}
