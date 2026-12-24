using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>All links with both ends in a specific set of cars. A missing link within that set means uncoupled.</summary>
    internal sealed class CouplingState
    {
        internal readonly List<uint> Cars;
        internal readonly List<(CouplerRef a, CouplerRef b)> Links = new List<(CouplerRef, CouplerRef)>();
        private readonly HashSet<uint> scope;
        private readonly Dictionary<CouplerRef, CouplerRef> partners = new Dictionary<CouplerRef, CouplerRef>();

        private CouplingState(IEnumerable<uint> cars)
        {
            scope = new HashSet<uint>(cars);
            Cars = new List<uint>(scope);
        }

        internal bool Includes(CouplerRef a, CouplerRef b) => scope.Contains(a.Car) && scope.Contains(b.Car);

        internal bool Linked(CouplerRef a, CouplerRef b) => partners.TryGetValue(a, out var other) && other.Equals(b);

        internal static CouplingState Capture(IEnumerable<uint> cars, IEnumerable<(CouplerRef a, CouplerRef b)> links)
        {
            var state = new CouplingState(cars);
            foreach (var (a, b) in links)
            {
                if (a.Car == b.Car || !state.Includes(a, b) || state.partners.ContainsKey(a) || state.partners.ContainsKey(b))
                {
                    continue;
                }
                state.partners.Add(a, b);
                state.partners.Add(b, a);
                state.Links.Add((a, b));
            }
            return state;
        }

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.CouplingState);
            OwnerChanged.WriteIds(w, Cars);
            WriteLinks(w, Links);
        }

        public static CouplingState Read(NetReader r)
        {
            var cars = new List<uint>();
            OwnerChanged.ReadIds(r, cars);
            var links = new List<(CouplerRef, CouplerRef)>();
            ReadLinks(r, links);
            return Capture(cars, links);
        }

        internal static void WriteLinks(NetWriter w, List<(CouplerRef a, CouplerRef b)> links)
        {
            w.UShort((ushort)links.Count);
            foreach (var (a, b) in links)
            {
                a.Write(w);
                b.Write(w);
            }
        }

        internal static void ReadLinks(NetReader r, List<(CouplerRef, CouplerRef)> links)
        {
            int n = r.Count(8192);
            for (int i = 0; i < n; i++)
            {
                links.Add((CouplerRef.Read(r), CouplerRef.Read(r)));
            }
        }
    }
}
