using System;
using System.Collections.Generic;
using DvMp.Core.Geometry;

namespace DvMp.Core.Replication
{
    public static class Interest
    {
        /// <summary>Within this distance (m) every snapshot is sent (the full 30 Hz).</summary>
        public const float Near = 500f;

        /// <summary>Within this distance (m), 10 Hz; beyond, 2 Hz.</summary>
        public const float Medium = 1500f;

        public static double Interval(float distance) => distance <= Near ? 0 : distance <= Medium ? 0.1 : 0.5;

        /// <summary>Decides and records whether this state goes to a receiver at <paramref name="receiver"/> (unknown: always).</summary>
        public static bool ShouldSend(Dictionary<uint, (double time, bool moving)> sent, Vec3? receiver, CarState s, double hostTime)
        {
            bool moving = Math.Abs(s.Speed) >= SnapshotBuffer.RestSpeed || s.Velocity.Length >= SnapshotBuffer.RestSpeed;
            double interval = receiver.HasValue ? Interval(Vec3.Distance(receiver.Value, s.Position)) : 0;
            bool send = !sent.TryGetValue(s.NetId, out var last)
                || hostTime - last.time >= interval
                || hostTime < last.time
                || last.moving && !moving;
            if (send)
            {
                sent[s.NetId] = (hostTime, moving);
            }
            return send;
        }
    }
}
