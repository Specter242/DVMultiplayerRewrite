using System;
using DvMp.Core.Net;

namespace DvMp.Core.Geometry
{
    /// <summary>A Unity-free vector; the game adapter converts to and from UnityEngine.Vector3.</summary>
    public readonly struct Vec3 : IEquatable<Vec3>
    {
        public readonly float X, Y, Z;

        public Vec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static readonly Vec3 Zero = new Vec3(0, 0, 0);

        public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static Vec3 operator *(Vec3 a, float s) => new Vec3(a.X * s, a.Y * s, a.Z * s);

        public float Length => (float)Math.Sqrt(X * X + Y * Y + Z * Z);

        public static float Distance(Vec3 a, Vec3 b) => (a - b).Length;

        public static float Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Vec3 Lerp(Vec3 a, Vec3 b, float t) => new Vec3(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

        public void Write(NetWriter w)
        {
            w.Float(X);
            w.Float(Y);
            w.Float(Z);
        }

        public static Vec3 Read(NetReader r) => new Vec3(r.Float(), r.Float(), r.Float());

        public bool Equals(Vec3 o) => X == o.X && Y == o.Y && Z == o.Z;

        public override bool Equals(object obj) => obj is Vec3 v && Equals(v);

        public override int GetHashCode() => X.GetHashCode() ^ (Y.GetHashCode() * 397) ^ (Z.GetHashCode() * 7919);

        public override string ToString() => $"({X:0.###}, {Y:0.###}, {Z:0.###})";
    }

    public readonly struct Quat
    {
        public readonly float X, Y, Z, W;

        public Quat(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public static readonly Quat Identity = new Quat(0, 0, 0, 1);

        public static float Dot(Quat a, Quat b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        public static Quat Slerp(Quat a, Quat b, float t)
        {
            float dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
            if (dot < 0)
            {
                b = new Quat(-b.X, -b.Y, -b.Z, -b.W);
                dot = -dot;
            }
            float wa, wb;
            if (dot > 0.9995f)
            {
                wa = 1 - t;
                wb = t;
            }
            else
            {
                double theta = Math.Acos(dot);
                double sin = Math.Sin(theta);
                wa = (float)(Math.Sin((1 - t) * theta) / sin);
                wb = (float)(Math.Sin(t * theta) / sin);
            }
            var q = new Quat(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb);
            float n = (float)Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
            return n > 0 ? new Quat(q.X / n, q.Y / n, q.Z / n, q.W / n) : Identity;
        }

        public void Write(NetWriter w)
        {
            w.Float(X);
            w.Float(Y);
            w.Float(Z);
            w.Float(W);
        }

        public static Quat Read(NetReader r) => new Quat(r.Float(), r.Float(), r.Float(), r.Float());
    }
}
