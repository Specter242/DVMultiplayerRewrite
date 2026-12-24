using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Geometry;

namespace DvMp.Core.Ownership
{
    /// <summary>The host's view of one game trainset: its cars in order, its two end couplers, its velocity.</summary>
    public sealed class TrainsetView
    {
        public uint[] Cars;
        public Vec3 EndA;
        public Vec3 EndB;
        public Vec3 Velocity;

        public float Speed => Velocity.Length;
    }

    public sealed class OwnershipSettings
    {
        public byte Host = 0;

        /// <summary>Merge radius at rest, between the nearest end couplers of two trainsets (m).</summary>
        public float MergeBase = 30f;

        /// <summary>Seconds of closing speed added to the merge radius.</summary>
        public float MergeLookahead = 2f;

        /// <summary>A merged pair splits only beyond the merge radius plus this margin (m)...</summary>
        public float SplitMargin = 20f;

        /// <summary>...held for this many seconds.</summary>
        public float SplitHold = 5f;

        /// <summary>Below this speed (m/s) a trainset counts as stopped.</summary>
        public float MovingSpeed = 0.1f;

        /// <summary>An owner that does not release within this time is treated as lost.</summary>
        public float ReleaseTimeout = 1f;

        // A guest's own clock starts its lease before the host echoes the renewal.
        // Leave room for different fixed steps and clock drift before forcing a grant.
        internal const double LeaseSeconds = 0.8;
        internal const double LeaseGuard = 0.15;
    }

    public sealed class CarOwner
    {
        public byte Owner;
        public uint Epoch;
        public bool Pending;
        internal uint PreviousEpoch;
    }

    public enum TransferKind
    {
        /// <summary>Ask the old owner to release; grant when it answers.</summary>
        Begin,

        /// <summary>The old owner is gone or silent: grant from the host's last known state.</summary>
        GrantFromLast,

        /// <summary>The receiving player left; the same transfer now goes to <see cref="Transfer.To"/>.</summary>
        Retarget,
    }

    public sealed class Transfer
    {
        public TransferKind Kind;
        public uint Epoch;
        public byte From;
        public byte To;
        public List<uint> Cars;
        public double Started;
        internal double ForceAfter;

        public override string ToString() => $"{Kind} epoch {Epoch}: {From} -> {To} [{string.Join(",", Cars)}]";
    }

    public sealed class OwnershipAuthority
    {
        private readonly OwnershipSettings settings;
        private readonly Dictionary<uint, CarOwner> cars = new Dictionary<uint, CarOwner>();
        private readonly Dictionary<byte, (uint car, double since)> claims = new Dictionary<byte, (uint, double)>();
        private readonly Dictionary<uint, (byte player, double since)> holds = new Dictionary<uint, (byte, double)>();

        /// <summary>The most cars one player's mods may hold at once.</summary>
        public const int MaxHoldsPerPlayer = 64;
        private readonly Dictionary<uint, Transfer> pending = new Dictionary<uint, Transfer>();
        private readonly Dictionary<(uint, uint), double?> links = new Dictionary<(uint, uint), double?>();
        private readonly List<Transfer> queued = new List<Transfer>();

        private readonly Dictionary<byte, HashSet<uint>> missing = new Dictionary<byte, HashSet<uint>>();
        private uint epochCounter;

        public OwnershipAuthority(OwnershipSettings settings = null)
        {
            this.settings = settings ?? new OwnershipSettings();
        }

        public OwnershipSettings Settings => settings;

        public IReadOnlyDictionary<uint, CarOwner> Cars => cars;

        public IReadOnlyDictionary<byte, (uint car, double since)> Claims => claims;

        /// <summary>Cars a player's mod keeps on that player's machine (an AI engineer driving), with since when.</summary>
        public IReadOnlyDictionary<uint, (byte player, double since)> Holds => holds;

        public IEnumerable<Transfer> PendingTransfers => pending.Values;

        public bool TryGet(uint car, out CarOwner owner) => cars.TryGetValue(car, out owner);

        public void RegisterCar(uint car, byte owner)
        {
            cars[car] = new CarOwner { Owner = owner, Epoch = 0 };
        }

        public void RemoveCar(uint car)
        {
            cars.Remove(car);
            holds.Remove(car);
            foreach (var lacking in missing.Values)
            {
                lacking.Remove(car);
            }
            // A transfer under way goes on without it: a grant or a leaving player must not look it up.
            foreach (var t in pending.Values)
            {
                t.Cars.Remove(car);
            }
            foreach (var p in claims.Where(c => c.Value.car == car).Select(c => c.Key).ToList())
            {
                claims.Remove(p);
            }
        }

        /// <summary>A player takes a locomotive's controls; their claim decides its cluster's owner.</summary>
        public bool Claim(byte player, uint car, double now)
        {
            if (!cars.ContainsKey(car))
            {
                return false;
            }
            if (claims.TryGetValue(player, out var c) && c.car == car)
            {
                return true;
            }
            priority[player] = player;
            claims[player] = (car, now);
            return true;
        }

        // Evaluate an accepted request only after grouping this tick's trainsets. The
        // inherited tie breaker keeps simultaneous claims in their original order.
        internal Func<byte, uint, List<uint>, byte?> Handover;
        private readonly byte[] priority = new byte[256];

        public void Unclaim(byte player) => claims.Remove(player);

        /// <summary>
        /// A player's mod drives a car's train (an AI engineer): its cluster stays with that player,
        /// moving or not, unless a player drives it. The first hold on a car keeps it; false if
        /// another player holds it, there is no such car, or the player holds too many.
        /// </summary>
        public bool Hold(byte player, uint car, double now)
        {
            if (!cars.ContainsKey(car))
            {
                return false;
            }
            if (holds.TryGetValue(car, out var h))
            {
                return h.player == player;
            }
            if (holds.Values.Count(x => x.player == player) >= MaxHoldsPerPlayer)
            {
                return false;
            }
            holds[car] = (player, now);
            return true;
        }

        public void Unhold(byte player, uint car)
        {
            if (holds.TryGetValue(car, out var h) && h.player == player)
            {
                holds.Remove(car);
            }
        }

        /// <summary>A snapshot is valid from the current owner, under the current epoch, outside a transfer.</summary>
        public bool AcceptsState(byte sender, uint car, uint epoch) => StateRefusal(sender, car, epoch) == null;

        /// <summary>Why a car state from <paramref name="sender"/> is not taken; null when it is.</summary>
        public string StateRefusal(byte sender, uint car, uint epoch)
        {
            if (!cars.TryGetValue(car, out var o))
            {
                return "unknown car";
            }
            if (o.Owner != sender)
            {
                return "not owner";
            }
            if (o.Epoch != epoch)
            {
                return "wrong epoch";
            }
            return o.Pending ? "handoff pending" : null;
        }

        /// <summary>Two cars may couple only when one peer simulates both.</summary>
        public bool CanCouple(uint a, uint b, out byte owner)
        {
            owner = 0;
            if (!cars.TryGetValue(a, out var oa) || !cars.TryGetValue(b, out var ob) || oa.Pending || ob.Pending || oa.Owner != ob.Owner)
            {
                return false;
            }
            owner = oa.Owner;
            return true;
        }

        /// <summary>
        /// Whether <paramref name="player"/> simulates the car now: its owner, or, while the car is
        /// being handed over, the player handing it over (it simulates until it releases).
        /// </summary>
        public bool IsSimulator(byte player, uint car)
        {
            if (!cars.TryGetValue(car, out var o))
            {
                return false;
            }
            if (o.Pending && pending.TryGetValue(o.Epoch, out var t))
            {
                return t.From == player;
            }
            return o.Owner == player;
        }

        internal bool AcceptsTopology(byte player, uint a, uint epochA, uint b, uint epochB)
        {
            if (a == b || !IsSimulator(player, a) || !IsSimulator(player, b))
            {
                return false;
            }
            var left = cars[a];
            var right = cars[b];
            // Never join cars headed to different simulators.
            return left.Owner == right.Owner
                && (left.Pending ? left.PreviousEpoch : left.Epoch) == epochA
                && (right.Pending ? right.PreviousEpoch : right.Epoch) == epochB;
        }

        public byte OwnerOf(uint car) => cars.TryGetValue(car, out var o) ? o.Owner : settings.Host;

        /// <summary>The old owner answered a release. Returns the completed transfer, or null if stale.</summary>
        public Transfer OnReleased(byte sender, uint epoch)
        {
            if (!pending.TryGetValue(epoch, out var t) || t.From != sender)
            {
                return null;
            }
            Complete(t);
            return t;
        }

        public List<uint> Missing(byte player, uint epoch, IEnumerable<uint> carIds, double now)
        {
            var back = new List<uint>();
            if (player == settings.Host)
            {
                return back;
            }
            if (!missing.TryGetValue(player, out var lacking))
            {
                missing[player] = lacking = new HashSet<uint>();
            }
            foreach (var car in carIds.Distinct())
            {
                if (!cars.TryGetValue(car, out var o))
                {
                    continue;
                }
                lacking.Add(car);
                if (o.Owner == player && o.Epoch == epoch && !o.Pending)
                {
                    back.Add(car);
                }
            }
            if (back.Count > 0)
            {
                var t = Start(player, settings.Host, back, now);
                t.Kind = TransferKind.GrantFromLast;
                queued.Add(t);
            }
            return back;
        }

        /// <summary>A player's game has these cars again.</summary>
        public void Found(byte player, IEnumerable<uint> carIds)
        {
            if (missing.TryGetValue(player, out var lacking))
            {
                lacking.ExceptWith(carIds);
                if (lacking.Count == 0)
                {
                    missing.Remove(player);
                }
            }
        }

        /// <summary>Whether a player's game reported it lacks the car.</summary>
        public bool Lacks(byte player, uint car) => missing.TryGetValue(player, out var lacking) && lacking.Contains(car);

        /// <summary>A player left: claims end, their cars go to the host from the last known state.</summary>
        public void PlayerLeft(byte player, double now, double leaseDeadline = 0)
        {
            claims.Remove(player);
            missing.Remove(player);
            foreach (var car in holds.Where(h => h.Value.player == player).Select(h => h.Key).ToList())
            {
                holds.Remove(car);
            }
            foreach (var t in pending.Values.ToList())
            {
                if (t.From == player)
                {
                    // Never extend the transfer's original deadline with renewals sent
                    // after Release. Reliable ordering puts those behind the release.
                    t.ForceAfter = Math.Min(t.ForceAfter, leaseDeadline);
                    if (t.To == player)
                    {
                        t.To = settings.Host;
                    }
                }
                else if (t.To == player)
                {
                    t.To = settings.Host;
                    foreach (var car in t.Cars)
                    {
                        if (cars.TryGetValue(car, out var o))
                        {
                            o.Owner = settings.Host;
                        }
                    }
                    queued.Add(new Transfer { Kind = TransferKind.Retarget, Epoch = t.Epoch, From = t.From, To = t.To, Cars = t.Cars, Started = t.Started });
                }
            }
            var owned = cars.Where(c => c.Value.Owner == player && !c.Value.Pending).Select(c => c.Key).ToList();
            if (owned.Count > 0)
            {
                var t = Start(player, settings.Host, owned, now);
                t.ForceAfter = leaseDeadline;
            }
        }

        /// <summary>Completes a GrantFromLast transfer once the session has granted it.</summary>
        public void CompleteForced(Transfer t)
        {
            if (pending.ContainsKey(t.Epoch))
            {
                Complete(t);
            }
        }

        public List<Transfer> Update(IReadOnlyList<TrainsetView> trainsets, double now)
        {
            var result = new List<Transfer>(queued);
            queued.Clear();
            foreach (var t in pending.Values)
            {
                if (t.Kind == TransferKind.Begin && now >= t.ForceAfter)
                {
                    t.Kind = TransferKind.GrantFromLast;
                    result.Add(t);
                }
            }

            views.Clear();
            for (int i = 0; i < trainsets.Count; i++)
            {
                var v = trainsets[i];
                if (v.Cars != null && v.Cars.Length > 0 && AllKnown(v.Cars))
                {
                    views.Add(v);
                }
            }
            Cluster(now);
            int n = views.Count;
            for (int i = 0; i < n; i++)
            {
                // Each cluster once, at its first member; its members follow in index order.
                if (head[Find(i)] != i)
                {
                    continue;
                }
                clusterViews.Clear();
                clusterCars.Clear();
                bool pendingCar = false;
                for (int m = i; m >= 0; m = next[m])
                {
                    clusterViews.Add(views[m]);
                    foreach (var c in views[m].Cars)
                    {
                        clusterCars.Add(c);
                        pendingCar |= cars[c].Pending;
                    }
                }
                if (pendingCar)
                {
                    continue;
                }
                byte desired = Desired(clusterViews, clusterCars);
                if (AllOwnedBy(clusterCars, desired))
                {
                    continue;
                }
                foreach (var group in clusterCars.GroupBy(c => cars[c].Owner).ToList())
                {
                    if (group.Key != desired)
                    {
                        result.Add(Start(group.Key, desired, group.ToList(), now));
                    }
                }
            }
            return result;
        }

        private bool AllKnown(uint[] carIds)
        {
            foreach (var c in carIds)
            {
                if (!cars.ContainsKey(c))
                {
                    return false;
                }
            }
            return true;
        }

        private bool AllOwnedBy(List<uint> carIds, byte owner)
        {
            foreach (var c in carIds)
            {
                if (cars[c].Owner != owner)
                {
                    return false;
                }
            }
            return true;
        }

        internal bool Can(byte player, List<uint> carIds)
        {
            if (player == settings.Host || !missing.TryGetValue(player, out var lacking))
            {
                return true;
            }
            foreach (var c in carIds)
            {
                if (lacking.Contains(c))
                {
                    return false;
                }
            }
            return true;
        }

        private byte Desired(List<TrainsetView> cluster, List<uint> clusterCars)
        {
            // The earliest claim on a car of the cluster, by a player able to take it, then the earliest hold.
            bool found = false;
            byte best = 0;
            double bestSince = 0;
            foreach (var c in claims)
            {
                if ((!found || c.Value.since < bestSince || (c.Value.since == bestSince && priority[c.Key] < priority[best]))
                    && clusterCars.Contains(c.Value.car) && Can(c.Key, clusterCars))
                {
                    found = true;
                    best = c.Key;
                    bestSince = c.Value.since;
                }
            }
            if (found)
            {
                var claim = claims[best];
                if (Handover?.Invoke(best, claim.car, clusterCars) is byte nextDriver)
                {
                    claims.Remove(best);
                    claims[nextDriver] = claim;
                    priority[nextDriver] = priority[best];
                    return nextDriver;
                }
                return best;
            }
            if (holds.Count > 0)
            {
                foreach (var car in clusterCars)
                {
                    if (holds.TryGetValue(car, out var h) && (!found || h.since < bestSince || (h.since == bestSince && h.player < best)) && Can(h.player, clusterCars))
                    {
                        found = true;
                        best = h.player;
                        bestSince = h.since;
                    }
                }
                if (found)
                {
                    return best;
                }
            }
            byte first = cars[clusterCars[0]].Owner;
            bool oneOwner = AllOwnedBy(clusterCars, first);
            // The fastest moving trainset; the earliest of equals.
            TrainsetView fastest = null;
            foreach (var v in cluster)
            {
                if (v.Speed > settings.MovingSpeed && (fastest == null || v.Speed > fastest.Speed) && (oneOwner || Can(cars[v.Cars[0]].Owner, clusterCars)))
                {
                    fastest = v;
                }
            }
            if (oneOwner)
            {
                // An unmanned train keeps its last owner while it rolls, then returns to the host.
                return fastest != null && Can(first, clusterCars) ? first : settings.Host;
            }
            return fastest != null ? cars[fastest.Cars[0]].Owner : settings.Host;
        }

        // Clustering state, reused every step.
        private readonly List<TrainsetView> views = new List<TrainsetView>();
        private readonly List<TrainsetView> clusterViews = new List<TrainsetView>();
        private readonly List<uint> clusterCars = new List<uint>();
        private readonly HashSet<(uint, uint)> joined = new HashSet<(uint, uint)>();
        private readonly List<(uint, uint)> unvisited = new List<(uint, uint)>();
        private readonly Dictionary<uint, int> viewByKey = new Dictionary<uint, int>();
        private int[] parent = new int[0], head = new int[0], tail = new int[0], next = new int[0], order = new int[0];
        private uint[] keys = new uint[0];
        private float[] lo = new float[0], hi = new float[0];

        private int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        private void Union(int i, int j)
        {
            int a = Find(i), b = Find(j);
            if (a != b)
            {
                parent[a] = b;
            }
        }

        private void Cluster(double now)
        {
            int n = views.Count;
            if (parent.Length < n)
            {
                int size = Math.Max(n, parent.Length * 2);
                parent = new int[size];
                head = new int[size];
                tail = new int[size];
                next = new int[size];
                order = new int[size];
                keys = new uint[size];
                lo = new float[size];
                hi = new float[size];
            }
            viewByKey.Clear();
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                var v = views[i];
                parent[i] = i;
                uint key = v.Cars[0];
                foreach (var c in v.Cars)
                {
                    key = Math.Min(key, c);
                }
                keys[i] = key;
                viewByKey[key] = i;
                minX = Math.Min(minX, Math.Min(v.EndA.X, v.EndB.X));
                maxX = Math.Max(maxX, Math.Max(v.EndA.X, v.EndB.X));
                minZ = Math.Min(minZ, Math.Min(v.EndA.Z, v.EndB.Z));
                maxZ = Math.Max(maxZ, Math.Max(v.EndA.Z, v.EndB.Z));
            }
            // Any pair that could be within merge plus margin has its ends' intervals on the axis
            // overlapping once each is widened by its reach: merge plus margin is at most
            // MergeBase + SplitMargin + MergeLookahead * (|va| + |vb|).
            bool alongX = maxX - minX >= maxZ - minZ;
            for (int i = 0; i < n; i++)
            {
                var v = views[i];
                float a = alongX ? v.EndA.X : v.EndA.Z, b = alongX ? v.EndB.X : v.EndB.Z;
                float reach = (settings.MergeBase + settings.SplitMargin) / 2 + settings.MergeLookahead * v.Speed + 1f;
                lo[i] = Math.Min(a, b) - reach;
                hi[i] = Math.Max(a, b) + reach;
                order[i] = i;
            }
            Array.Sort(lo, order, 0, n);
            // Array.Sort moved lo with order; hi stays by view index.
            joined.Clear();
            for (int s = 0; s < n; s++)
            {
                int i = order[s];
                for (int t = s + 1; t < n && lo[t] <= hi[i]; t++)
                {
                    Compare(i, order[t], now);
                }
            }
            // Joined pairs not compared above are far apart: they stay joined for the split hold.
            unvisited.Clear();
            foreach (var key in links.Keys)
            {
                if (!joined.Contains(key))
                {
                    unvisited.Add(key);
                }
            }
            foreach (var key in unvisited)
            {
                if (!viewByKey.TryGetValue(key.Item1, out int i) || !viewByKey.TryGetValue(key.Item2, out int j))
                {
                    links.Remove(key);
                    continue;
                }
                var since = links[key] ?? now;
                if (now - since < settings.SplitHold)
                {
                    links[key] = since;
                    Union(i, j);
                }
                else
                {
                    links.Remove(key);
                }
            }
            // Members of each cluster in index order: head[root] -> next[] -> -1.
            for (int i = 0; i < n; i++)
            {
                head[i] = -1;
            }
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                next[i] = -1;
                if (head[r] < 0)
                {
                    head[r] = i;
                }
                else
                {
                    next[tail[r]] = i;
                }
                tail[r] = i;
            }
        }

        private void Compare(int i, int j, double now)
        {
            var a = views[i];
            var b = views[j];
            float d = Math.Min(Math.Min(Vec3.Distance(a.EndA, b.EndA), Vec3.Distance(a.EndA, b.EndB)), Math.Min(Vec3.Distance(a.EndB, b.EndA), Vec3.Distance(a.EndB, b.EndB)));
            float closing = (a.Velocity - b.Velocity).Length;
            float merge = settings.MergeBase + settings.MergeLookahead * closing;
            uint ka = keys[i], kb = keys[j];
            var key = ka < kb ? (ka, kb) : (kb, ka);
            bool join;
            if (d <= merge)
            {
                links[key] = null;
                join = true;
            }
            else if (links.TryGetValue(key, out var farSince))
            {
                if (d <= merge + settings.SplitMargin)
                {
                    links[key] = null;
                    join = true;
                }
                else
                {
                    var since = farSince ?? now;
                    links[key] = since;
                    join = now - since < settings.SplitHold;
                    if (!join)
                    {
                        links.Remove(key);
                    }
                }
            }
            else
            {
                join = false;
            }
            if (join)
            {
                joined.Add(key);
                Union(i, j);
            }
        }

        /// <summary>Test: the cluster of each trainset (its lowest index), as <see cref="Update"/> would form them.</summary>
        internal int[] ClusterOf(IReadOnlyList<TrainsetView> trainsets, double now)
        {
            views.Clear();
            views.AddRange(trainsets);
            Cluster(now);
            var result = new int[views.Count];
            for (int i = 0; i < views.Count; i++)
            {
                result[i] = head[Find(i)];
            }
            return result;
        }

        private Transfer Start(byte from, byte to, List<uint> carIds, double now)
        {
            var t = new Transfer { Kind = TransferKind.Begin, Epoch = ++epochCounter, From = from, To = to, Cars = carIds, Started = now };
            t.ForceAfter = now + Math.Max(settings.ReleaseTimeout, OwnershipSettings.LeaseSeconds + OwnershipSettings.LeaseGuard);
            foreach (var car in carIds)
            {
                var o = cars[car];
                o.Owner = to;
                o.PreviousEpoch = o.Epoch;
                o.Epoch = t.Epoch;
                o.Pending = true;
            }
            pending[t.Epoch] = t;
            return t;
        }

        private void Complete(Transfer t)
        {
            pending.Remove(t.Epoch);
            foreach (var car in t.Cars)
            {
                if (cars.TryGetValue(car, out var o) && o.Epoch == t.Epoch)
                {
                    o.Pending = false;
                    o.Owner = t.To;
                }
            }
        }
    }
}
