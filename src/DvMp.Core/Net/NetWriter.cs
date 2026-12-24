using System;
using System.Text;

namespace DvMp.Core.Net
{
    /// <summary>Little-endian binary writer over a growable buffer.</summary>
    public sealed class NetWriter
    {
        private byte[] buffer;

        public NetWriter(int capacity = 256)
        {
            buffer = new byte[Math.Max(16, capacity)];
        }

        public int Length { get; private set; }

        public void Reset() => Length = 0;

        public byte[] ToArray()
        {
            var copy = new byte[Length];
            Buffer.BlockCopy(buffer, 0, copy, 0, Length);
            return copy;
        }

        private void Ensure(int more)
        {
            if (Length + more <= buffer.Length)
            {
                return;
            }
            var bigger = new byte[Math.Max(buffer.Length * 2, Length + more)];
            Buffer.BlockCopy(buffer, 0, bigger, 0, Length);
            buffer = bigger;
        }

        public void Byte(byte v)
        {
            Ensure(1);
            buffer[Length++] = v;
        }

        public void Bool(bool v) => Byte(v ? (byte)1 : (byte)0);

        public void SByte(sbyte v) => Byte(unchecked((byte)v));

        public void UShort(ushort v)
        {
            Ensure(2);
            buffer[Length++] = (byte)v;
            buffer[Length++] = (byte)(v >> 8);
        }

        public void UInt(uint v)
        {
            Ensure(4);
            buffer[Length++] = (byte)v;
            buffer[Length++] = (byte)(v >> 8);
            buffer[Length++] = (byte)(v >> 16);
            buffer[Length++] = (byte)(v >> 24);
        }

        public void Int(int v) => UInt(unchecked((uint)v));

        public void ULong(ulong v)
        {
            UInt((uint)v);
            UInt((uint)(v >> 32));
        }

        public void Float(float v) => UInt(BitConverterCompat.SingleToUInt32(v));

        public void Double(double v) => ULong(unchecked((ulong)BitConverter.DoubleToInt64Bits(v)));

        public void String(string v)
        {
            if (v == null)
            {
                UShort(ushort.MaxValue);
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(v);
            if (bytes.Length >= ushort.MaxValue)
            {
                throw new ArgumentException("string too long for the wire");
            }
            UShort((ushort)bytes.Length);
            Bytes(bytes, 0, bytes.Length);
        }

        public void Bytes(byte[] src, int offset, int count)
        {
            Ensure(count);
            Buffer.BlockCopy(src, offset, buffer, Length, count);
            Length += count;
        }

        public void Blob(byte[] v)
        {
            UInt((uint)(v?.Length ?? 0));
            if (v != null)
            {
                Bytes(v, 0, v.Length);
            }
        }
    }

    internal static class BitConverterCompat
    {
        public static unsafe uint SingleToUInt32(float v) => *(uint*)&v;

        public static unsafe float UInt32ToSingle(uint v) => *(float*)&v;
    }
}
