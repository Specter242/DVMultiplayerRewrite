using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Runtime.Serialization;

namespace DvMp.Core.Mpapi
{
    /// <summary>A packet type with a property the serializer cannot carry, found when the type is registered.</summary>
    public sealed class PacketTypeException : ArgumentException
    {
        public PacketTypeException(string message) : base(message) { }
    }

    public sealed class PacketSerializer
    {
        /// <summary>LiteNetLib's string limit for a <c>NetSerializer</c> made without one (characters).</summary>
        public const int MaxStringLength = short.MaxValue;

        private readonly Dictionary<Type, Element> nested = new Dictionary<Type, Element>();
        private readonly Dictionary<Type, Member[]> plans = new Dictionary<Type, Member[]>();
        private readonly object gate = new object();

        /// <summary>
        /// A type a packet property may have, with its writer and reader: a value of
        /// <paramref name="minSize"/> bytes or more. Usable alone, in arrays and in lists. Register
        /// before the first packet type that uses it.
        /// </summary>
        public void RegisterNested<T>(Action<PacketWriter, T> write, Func<PacketReader, T> read, int minSize = 1)
        {
            if (write == null || read == null)
            {
                throw new ArgumentNullException(write == null ? nameof(write) : nameof(read));
            }
            lock (gate)
            {
                nested[typeof(T)] = new Element(typeof(T).Name, minSize, (w, v) => write(w, (T)v), r => read(r), list: true);
            }
        }

        /// <summary>Checks the packet type and prepares it; throws <see cref="PacketTypeException"/> naming a property it cannot carry.</summary>
        public void Register(Type type) => Plan(type);

        public byte[] Serialize<T>(T packet) where T : class => Serialize(typeof(T), packet);

        /// <summary>The packet's properties as <paramref name="type"/> declares them (the type a mod sends it as).</summary>
        public byte[] Serialize(Type type, object packet)
        {
            if (packet == null)
            {
                throw new ArgumentNullException(nameof(packet));
            }
            var w = new PacketWriter();
            foreach (var m in Plan(type))
            {
                m.Write(w, packet);
            }
            return w.ToArray();
        }

        public T Deserialize<T>(byte[] data) where T : class, new() => (T)Deserialize(typeof(T), data);

        /// <summary>A new packet of <paramref name="type"/> read from <paramref name="data"/>; malformed data throws <see cref="MalformedPacketException"/>.</summary>
        public object Deserialize(Type type, byte[] data)
        {
            var plan = Plan(type);
            var packet = Activator.CreateInstance(type);
            var r = new PacketReader(data);
            foreach (var m in plan)
            {
                m.Read(r, packet);
            }
            if (!r.AtEnd)
            {
                throw new MalformedPacketException($"{type.Name}: {r.Remaining} bytes left after the last property");
            }
            return packet;
        }

        private Member[] Plan(Type type)
        {
            if (type == null)
            {
                throw new ArgumentNullException(nameof(type));
            }
            lock (gate)
            {
                if (plans.TryGetValue(type, out var plan))
                {
                    return plan;
                }
                var members = new List<Member>();
                foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.GetProperty | BindingFlags.SetProperty))
                {
                    if (p.IsDefined(typeof(IgnoreDataMemberAttribute), true))
                    {
                        continue;
                    }
                    var get = p.GetGetMethod();
                    var set = p.GetSetMethod();
                    if (get == null || set == null)
                    {
                        continue;
                    }
                    if (p.GetIndexParameters().Length > 0)
                    {
                        throw new PacketTypeException($"{type.FullName}.{p.Name}: an indexer cannot be a packet property");
                    }
                    members.Add(MemberFor(type, p));
                }
                plan = members.ToArray();
                plans[type] = plan;
                return plan;
            }
        }

        private Member MemberFor(Type owner, PropertyInfo p)
        {
            var t = p.PropertyType;
            string where = $"{owner.FullName}.{p.Name}";
            if (t.IsEnum)
            {
                var under = Enum.GetUnderlyingType(t);
                if (under == typeof(byte))
                {
                    return new Member(p, Kind.Basic, new Element(t.Name, 1, (w, v) => w.Byte(Convert.ToByte(v)), r => Enum.ToObject(t, r.Byte()), list: false));
                }
                if (under == typeof(int))
                {
                    return new Member(p, Kind.Basic, new Element(t.Name, 4, (w, v) => w.Int(Convert.ToInt32(v)), r => Enum.ToObject(t, r.Int()), list: false));
                }
                throw new PacketTypeException($"{where}: an enum over {under.Name}; only byte and int enums are supported");
            }
            var kind = Kind.Basic;
            var element = t;
            if (t.IsArray)
            {
                if (t.GetArrayRank() != 1)
                {
                    throw new PacketTypeException($"{where}: unsupported property type {t.FullName}");
                }
                kind = Kind.Array;
                element = t.GetElementType();
            }
            else if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            {
                kind = Kind.List;
                element = t.GetGenericArguments()[0];
            }
            var e = Builtin(element);
            if (e == null && !nested.TryGetValue(element, out e))
            {
                throw new PacketTypeException($"{where}: unsupported property type {t.FullName}");
            }
            return new Member(p, kind, e);
        }

        /// <summary>LiteNetLib's built-in property types; lists of them are not supported there (they fail when used).</summary>
        private static Element Builtin(Type t)
        {
            if (t == typeof(string)) return new Element("string", 2, (w, v) => w.String((string)v, MaxStringLength), r => r.String(MaxStringLength), list: false);
            if (t == typeof(bool)) return new Element("bool", 1, (w, v) => w.Bool((bool)v), r => r.Bool(), list: false, arrayRead: r => r.Byte() != 0);
            if (t == typeof(byte)) return new Element("byte", 1, (w, v) => w.Byte((byte)v), r => r.Byte(), list: false);
            if (t == typeof(sbyte)) return new Element("sbyte", 1, (w, v) => w.SByte((sbyte)v), r => r.SByte(), list: false);
            if (t == typeof(short)) return new Element("short", 2, (w, v) => w.Short((short)v), r => r.Short(), list: false);
            if (t == typeof(ushort)) return new Element("ushort", 2, (w, v) => w.UShort((ushort)v), r => r.UShort(), list: false);
            if (t == typeof(int)) return new Element("int", 4, (w, v) => w.Int((int)v), r => r.Int(), list: false);
            if (t == typeof(uint)) return new Element("uint", 4, (w, v) => w.UInt((uint)v), r => r.UInt(), list: false);
            if (t == typeof(long)) return new Element("long", 8, (w, v) => w.Long((long)v), r => r.Long(), list: false);
            if (t == typeof(ulong)) return new Element("ulong", 8, (w, v) => w.ULong((ulong)v), r => r.ULong(), list: false);
            if (t == typeof(float)) return new Element("float", 4, (w, v) => w.Float((float)v), r => r.Float(), list: false);
            if (t == typeof(double)) return new Element("double", 8, (w, v) => w.Double((double)v), r => r.Double(), list: false);
            if (t == typeof(char)) return new Element("char", 2, (w, v) => w.Char((char)v), r => r.Char(), list: false);
            if (t == typeof(Guid)) return new Element("Guid", 18, WriteGuid, ReadGuid, list: false);
            if (t == typeof(IPEndPoint)) return new Element("IPEndPoint", 6, WriteEndPoint, ReadEndPoint, list: false);
            return null;
        }

        private static void WriteGuid(PacketWriter w, object v)
        {
            var bytes = ((Guid)v).ToByteArray();
            w.Count(bytes.Length);
            w.Bytes(bytes);
        }

        private static object ReadGuid(PacketReader r)
        {
            int n = r.Count(1);
            if (n != 16)
            {
                throw new MalformedPacketException($"a Guid of {n} bytes");
            }
            return new Guid(r.Bytes(16));
        }

        private static void WriteEndPoint(PacketWriter w, object v)
        {
            var ep = (IPEndPoint)v ?? throw new ArgumentException("a packet's IPEndPoint is null");
            w.String(ep.Address.ToString(), 0);
            w.Int(ep.Port);
        }

        private static object ReadEndPoint(PacketReader r)
        {
            string host = r.String(1000);
            int port = r.Int();
            // LiteNetLib resolves a host name here; a packet's address is only ever written as one.
            if (!IPAddress.TryParse(host, out var address) || port < IPEndPoint.MinPort || port > IPEndPoint.MaxPort)
            {
                throw new MalformedPacketException($"an IPEndPoint '{host}' port {port}");
            }
            return new IPEndPoint(address, port);
        }

        private enum Kind
        {
            Basic,
            Array,
            List,
        }

        private sealed class Element
        {
            public readonly string Name;
            public readonly int MinSize;
            public readonly Action<PacketWriter, object> Write;
            public readonly Func<PacketReader, object> Read;
            public readonly Func<PacketReader, object> ArrayRead;
            public readonly bool ListOk;

            public Element(string name, int minSize, Action<PacketWriter, object> write, Func<PacketReader, object> read, bool list, Func<PacketReader, object> arrayRead = null)
            {
                Name = name;
                MinSize = minSize;
                Write = write;
                Read = read;
                ArrayRead = arrayRead ?? read;
                ListOk = list;
            }
        }

        private sealed class Member
        {
            private readonly PropertyInfo property;
            private readonly Kind kind;
            private readonly Element element;

            public Member(PropertyInfo property, Kind kind, Element element)
            {
                this.property = property;
                this.kind = kind;
                this.element = element;
            }

            private string Where => $"{property.DeclaringType?.FullName}.{property.Name}";

            public void Write(PacketWriter w, object packet)
            {
                var value = property.GetValue(packet, null);
                switch (kind)
                {
                    case Kind.Basic:
                        element.Write(w, value);
                        break;
                    case Kind.Array:
                        var array = (Array)value;
                        int n = array?.Length ?? 0;
                        w.Count(n);
                        for (int i = 0; i < n; i++)
                        {
                            element.Write(w, array.GetValue(i));
                        }
                        break;
                    case Kind.List:
                        if (!element.ListOk)
                        {
                            throw new InvalidOperationException($"{Where}: unsupported type List<{element.Name}>");
                        }
                        var list = (IList)value;
                        int c = list?.Count ?? 0;
                        w.Count(c);
                        for (int i = 0; i < c; i++)
                        {
                            element.Write(w, list[i]);
                        }
                        break;
                }
            }

            public void Read(PacketReader r, object packet)
            {
                var t = property.PropertyType;
                switch (kind)
                {
                    case Kind.Basic:
                        property.SetValue(packet, element.Read(r), null);
                        break;
                    case Kind.Array:
                        int n = r.Count(element.MinSize);
                        var array = Array.CreateInstance(t.GetElementType(), n);
                        for (int i = 0; i < n; i++)
                        {
                            array.SetValue(element.ArrayRead(r), i);
                        }
                        property.SetValue(packet, array, null);
                        break;
                    case Kind.List:
                        if (!element.ListOk)
                        {
                            throw new InvalidOperationException($"{Where}: unsupported type List<{element.Name}>");
                        }
                        int c = r.Count(element.MinSize);
                        var list = (IList)property.GetValue(packet, null);
                        if (list == null)
                        {
                            list = (IList)Activator.CreateInstance(t);
                            property.SetValue(packet, list, null);
                        }
                        list.Clear();
                        for (int i = 0; i < c; i++)
                        {
                            list.Add(element.Read(r));
                        }
                        break;
                }
            }
        }
    }
}
