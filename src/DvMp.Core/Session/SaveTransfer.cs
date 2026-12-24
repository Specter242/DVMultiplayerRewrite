using System;
using System.Collections;
using System.Collections.Generic;
using System.Security.Cryptography;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public sealed class SaveBegin
    {
        public const int ChunkSize = 32 * 1024;
        /// <summary>
        /// The most a packed (gzipped) save may be, allocated by the guest at SaveBegin: kept well
        /// under the 128 MB a save may expand to (real saves pack to a few MB).
        /// </summary>
        public const int MaxBytes = 64 * 1024 * 1024;

        public int Length;
        public int Chunks;
        public byte[] Sha256 = Array.Empty<byte>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.SaveBegin);
            w.UInt((uint)Length);
            w.UInt((uint)Chunks);
            w.Blob(Sha256);
        }

        public static SaveBegin Read(NetReader r)
        {
            var m = new SaveBegin { Length = (int)r.UInt(), Chunks = (int)r.UInt(), Sha256 = r.Blob(64) };
            if (m.Length < 0 || m.Length > MaxBytes || m.Chunks != (m.Length + ChunkSize - 1) / ChunkSize)
            {
                throw new MalformedMessageException($"save of {m.Length} bytes in {m.Chunks} chunks");
            }
            return m;
        }

        /// <summary>The messages that carry <paramref name="data"/>: a begin, then its chunks in order.</summary>
        public static IEnumerable<byte[]> Messages(byte[] data)
        {
            var begin = new SaveBegin { Length = data.Length, Chunks = (data.Length + ChunkSize - 1) / ChunkSize };
            using (var sha = SHA256.Create())
            {
                begin.Sha256 = sha.ComputeHash(data);
            }
            var w = new NetWriter(64);
            begin.Write(w);
            yield return w.ToArray();
            for (int i = 0; i < begin.Chunks; i++)
            {
                int offset = i * ChunkSize;
                int count = Math.Min(ChunkSize, data.Length - offset);
                var c = new NetWriter(count + 16);
                c.Byte((byte)MsgType.SaveChunk);
                c.UInt((uint)i);
                c.UInt((uint)count);
                c.Bytes(data, offset, count);
                yield return c.ToArray();
            }
        }
    }

    public enum DownloadState
    {
        Connecting,
        Downloading,
        Done,
        Refused,
        Failed,
    }

    public sealed class SaveDownload : IDisposable
    {
        private readonly ITransport transport;
        private readonly Hello hello;
        private byte[] data;
        private byte[] expectedHash;
        private int received;
        private int chunks;
        private readonly Func<double> clock;
        private double lastProgress = double.NaN;

        /// <summary>With nothing heard from the host for this long, the fetch fails.</summary>
        public const double StallSeconds = 60;

        public SaveDownload(ITransport transport, string modVersion, string playerKey, string name, IEnumerable<ModInfo> mods, Func<double> clock = null,
            IEnumerable<KeyValuePair<string, string>> settingsDigests = null)
        {
            this.transport = transport;
            if (clock == null)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                clock = () => watch.Elapsed.TotalSeconds;
            }
            this.clock = clock;
            hello = new Hello { ModVersion = modVersion, PlayerKey = playerKey, Name = name, Purpose = HelloPurpose.FetchSave };
            hello.Mods.AddRange(mods ?? Array.Empty<ModInfo>());
            foreach (var kv in settingsDigests ?? Array.Empty<KeyValuePair<string, string>>())
            {
                hello.SettingsDigests[kv.Key] = kv.Value;
            }
            transport.PeerConnected += _ =>
            {
                lastProgress = this.clock();
                var w = new NetWriter();
                hello.Write(w);
                transport.Send(TransportConstants.ServerPeer, Channel.Reliable, w.ToArray());
            };
            transport.PeerDisconnected += (_, reason) =>
            {
                if (State == DownloadState.Connecting || State == DownloadState.Downloading)
                {
                    if (Refusal.TryRead(reason, out var refused))
                    {
                        State = DownloadState.Refused;
                        Reason = refused;
                    }
                    else
                    {
                        State = DownloadState.Failed;
                        Reason = "disconnected: " + reason;
                    }
                }
            };
            transport.Received += (_, __, bytes) =>
            {
                if (State != DownloadState.Connecting && State != DownloadState.Downloading)
                {
                    return;
                }
                try
                {
                    OnReceived(bytes);
                }
                catch (Exception e)
                {
                    State = DownloadState.Failed;
                    Reason = $"{e.GetType().Name}: {e.Message}";
                    transport.Disconnect(TransportConstants.ServerPeer, "bad save transfer");
                }
            };
        }

        public DownloadState State { get; private set; } = DownloadState.Connecting;

        public event Action<ModSettingsMessage> SettingsReceived;

        public string Reason { get; private set; }

        /// <summary>The save, once <see cref="State"/> is <see cref="DownloadState.Done"/>.</summary>
        public byte[] Data => State == DownloadState.Done ? data : null;

        public float Progress => State == DownloadState.Done ? 1 : chunks == 0 ? 0 : (float)received / chunks;

        public void Tick()
        {
            if (double.IsNaN(lastProgress))
            {
                lastProgress = clock();
            }
            transport.Poll();
            if ((State == DownloadState.Connecting || State == DownloadState.Downloading) && clock() - lastProgress > StallSeconds)
            {
                Reason = State == DownloadState.Connecting
                    ? $"no answer from the host in {StallSeconds:0} s"
                    : $"the host stopped sending the save ({received} of {chunks} parts after {StallSeconds:0} s)";
                State = DownloadState.Failed;
                transport.Disconnect(TransportConstants.ServerPeer, "save fetch stalled");
            }
        }

        private void OnReceived(byte[] bytes)
        {
            var r = new NetReader(bytes);
            var type = (MsgType)r.Byte();
            switch (type)
            {
                case MsgType.Refuse:
                    State = DownloadState.Refused;
                    Reason = r.String();
                    break;
                case MsgType.ModSettings:
                    if (State != DownloadState.Connecting)
                    {
                        throw new MalformedMessageException("mod settings after the save began");
                    }
                    SettingsReceived?.Invoke(ModSettingsMessage.Read(r));
                    break;
                case MsgType.SaveBegin:
                    if (State != DownloadState.Connecting)
                    {
                        // One save per fetch: a second begin would restart the transfer and its deadline.
                        throw new MalformedMessageException("a second save begin");
                    }
                    var begin = SaveBegin.Read(r);
                    data = new byte[begin.Length];
                    expectedHash = begin.Sha256;
                    chunks = begin.Chunks;
                    received = 0;
                    State = DownloadState.Downloading;
                    lastProgress = clock();
                    if (chunks == 0)
                    {
                        Finish();
                    }
                    break;
                case MsgType.SaveChunk:
                    if (State != DownloadState.Downloading)
                    {
                        throw new MalformedMessageException("save chunk before its begin");
                    }
                    int index = (int)r.UInt();
                    int count = (int)r.UInt();
                    if (index != received || count != Math.Min(SaveBegin.ChunkSize, data.Length - index * SaveBegin.ChunkSize) || r.Remaining < count)
                    {
                        throw new MalformedMessageException($"save chunk {index} of {count} bytes (expected chunk {received})");
                    }
                    Buffer.BlockCopy(bytes, r.Position, data, index * SaveBegin.ChunkSize, count);
                    received++;
                    lastProgress = clock();
                    if (received == chunks)
                    {
                        Finish();
                    }
                    break;
                default:
                    // Nothing else is meant for a fetch; ignore rather than fail.
                    break;
            }
        }

        private void Finish()
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(data);
                if (!((IStructuralEquatable)hash).Equals(expectedHash, StructuralComparisons.StructuralEqualityComparer))
                {
                    throw new MalformedMessageException("save hash differs");
                }
            }
            State = DownloadState.Done;
            transport.Disconnect(TransportConstants.ServerPeer, "save fetched");
        }

        public void Dispose() => transport.Dispose();
    }
}
