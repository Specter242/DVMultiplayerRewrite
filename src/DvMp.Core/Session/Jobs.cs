using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public interface IJobWorld
    {
        /// <summary>Host: every chain the game has now, for a joining player.</summary>
        IEnumerable<(uint id, string json)> Chains();

        /// <summary>Guest: builds (or rebuilds) this chain here. False if it cannot yet (its cars are not here).</summary>
        bool ApplyChain(uint id, string json);

        /// <summary>Guest: removes this machine's copy of a chain, without consequences for its cars.</summary>
        void RemoveChain(uint id);

        /// <summary>Host: a chain was made or its current job changed.</summary>
        event Action<uint, string> ChainChanged;

        /// <summary>Host: a chain ended.</summary>
        event Action<uint> ChainRemoved;
    }

    /// <summary>A chain made or changed on the host, its save data gzipped.</summary>
    public sealed class JobChain
    {
        /// <summary>Gzipped save data of one chain; a chain is a few kilobytes.</summary>
        public const int MaxBytes = 1024 * 1024;

        public uint Id;
        public string Json;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.JobChain);
            w.UInt(Id);
            w.Blob(Pack(Json));
        }

        public static JobChain Read(NetReader r) => new JobChain { Id = r.UInt(), Json = Unpack(r.Blob(MaxBytes)) };

        internal static byte[] Pack(string text)
        {
            var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress))
            {
                var bytes = Encoding.UTF8.GetBytes(text ?? "");
                gzip.Write(bytes, 0, bytes.Length);
            }
            return output.ToArray();
        }

        internal static string Unpack(byte[] packed)
        {
            try
            {
                using (var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
                {
                    var output = new MemoryStream();
                    var buffer = new byte[16 * 1024];
                    int n;
                    while ((n = gzip.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, n);
                        if (output.Length > 16 * MaxBytes)
                        {
                            throw new MalformedMessageException("job chain too large unpacked");
                        }
                    }
                    return Encoding.UTF8.GetString(output.ToArray());
                }
            }
            catch (InvalidDataException e)
            {
                throw new MalformedMessageException("job chain: " + e.Message);
            }
        }
    }

    public sealed class JobChainRemoved
    {
        public uint Id;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.JobChainRemoved);
            w.UInt(Id);
        }

        public static JobChainRemoved Read(NetReader r) => new JobChainRemoved { Id = r.UInt() };
    }

    /// <summary>
    /// A guest's copy of the host's job chains. A chain whose cars have not arrived yet (they are
    /// announced once they settle) waits and is tried again; the newest data of a chain wins.
    /// </summary>
    public sealed class JobReplica
    {
        /// <summary>How often a waiting chain is tried again (s).</summary>
        public const double RetryInterval = 1.0;

        /// <summary>A chain still not built after this long is reported once (s).</summary>
        public const double WarnAfter = 30.0;

        private readonly ILog log;
        private readonly Func<bool> isGuest;
        private readonly Dictionary<uint, (string json, double since, bool warned)> waiting = new Dictionary<uint, (string, double, bool)>();
        private readonly HashSet<uint> built = new HashSet<uint>();
        private double nextTry;
        private double now;

        public JobReplica(ILog log, Func<bool> isGuest)
        {
            this.log = log;
            this.isGuest = isGuest;
        }

        public IJobWorld World { get; set; }

        /// <summary>Chains built here (guest).</summary>
        public int Built => built.Count;

        /// <summary>Chains waiting for their cars (guest).</summary>
        public int Waiting => waiting.Count;

        internal void OnChain(JobChain m)
        {
            if (!isGuest())
            {
                // The host's own chains are the source.
                return;
            }
            waiting[m.Id] = (m.Json, now, false);
            TryBuild(m.Id);
        }

        internal void OnRemoved(JobChainRemoved m)
        {
            if (!isGuest())
            {
                return;
            }
            waiting.Remove(m.Id);
            if (built.Remove(m.Id))
            {
                World?.RemoveChain(m.Id);
            }
        }

        private void TryBuild(uint id)
        {
            if (World == null || !waiting.TryGetValue(id, out var w))
            {
                return;
            }
            bool ok;
            try
            {
                ok = World.ApplyChain(id, w.json);
            }
            catch (Exception e)
            {
                log.Warn($"job chain {id}: {e.GetBaseException().Message}");
                ok = false;
            }
            if (ok)
            {
                waiting.Remove(id);
                built.Add(id);
            }
        }

        /// <summary>Host time went back (the guest's clock re-seeded): the next retry is due at once.</summary>
        internal void Rebase()
        {
            nextTry = 0;
            foreach (var id in new List<uint>(waiting.Keys))
            {
                var w = waiting[id];
                waiting[id] = (w.json, Math.Min(w.since, now), w.warned);
            }
        }

        internal void Tick(double hostNow)
        {
            now = hostNow;
            if (waiting.Count == 0 || hostNow < nextTry)
            {
                return;
            }
            nextTry = hostNow + RetryInterval;
            foreach (var id in new List<uint>(waiting.Keys))
            {
                TryBuild(id);
                if (waiting.TryGetValue(id, out var w) && !w.warned && hostNow - w.since > WarnAfter)
                {
                    log.Warn($"job chain {id} still cannot be built here after {WarnAfter:0} s (its cars?)");
                    waiting[id] = (w.json, w.since, true);
                }
            }
        }

        internal void Clear()
        {
            waiting.Clear();
            built.Clear();
        }
    }
}
