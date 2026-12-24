using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>How a junction was thrown; values match the game's <c>Junction.SwitchMode</c>.</summary>
    public enum SwitchMode : byte
    {
        /// <summary>A lever, the radio, a remote or a gadget.</summary>
        Regular = 0,

        /// <summary>A train ran through it from the branch it was not set for.</summary>
        Forced = 1,

        NoSound = 2,
    }

    /// <summary>
    /// The game's junctions by index into its ordered junction table (the same on every machine,
    /// checked by the table hash in the handshake).
    /// </summary>
    public interface IJunctionWorld
    {
        int Count { get; }

        byte Selected(int index);

        int Branches(int index);

        /// <summary>Sets a junction for the session; must not raise <see cref="LocalSwitched"/>.</summary>
        void Apply(int index, byte branch, SwitchMode mode);

        /// <summary>This machine's player or physics threw a junction (index, new branch, mode).</summary>
        event Action<int, byte, SwitchMode> LocalSwitched;
    }

    /// <summary>A junction thrown, as a world event with the host's world sequence number.</summary>
    public sealed class JunctionEvent
    {
        public uint Seq;
        public int Index;
        public byte Branch;
        public SwitchMode Mode;
        public byte By;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.JunctionEvent);
            w.UInt(Seq);
            w.UInt((uint)Index);
            w.Byte(Branch);
            w.Byte((byte)Mode);
            w.Byte(By);
        }

        public static JunctionEvent Read(NetReader r)
        {
            var e = new JunctionEvent { Seq = r.UInt(), Index = (int)r.UInt(), Branch = r.Byte() };
            byte mode = r.Byte();
            if (mode > (byte)SwitchMode.NoSound)
            {
                throw new MalformedMessageException($"switch mode {mode}");
            }
            e.Mode = (SwitchMode)mode;
            e.By = r.Byte();
            return e;
        }
    }

    /// <summary>Every junction's branch as of world sequence <see cref="Seq"/>: late join and resync.</summary>
    public sealed class JunctionState
    {
        public const int MaxJunctions = 65535;

        public uint Seq;
        public byte[] Branches = Array.Empty<byte>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.JunctionState);
            w.UInt(Seq);
            w.Blob(Branches);
        }

        public static JunctionState Read(NetReader r) => new JunctionState { Seq = r.UInt(), Branches = r.Blob(MaxJunctions) };
    }

    /// <summary>The <see cref="RequestKind.JunctionSwitch"/> arguments.</summary>
    public struct SwitchArgs
    {
        public int Index;
        public byte Branch;
        public SwitchMode Mode;

        public byte[] ToBytes()
        {
            var w = new NetWriter(8);
            w.UInt((uint)Index);
            w.Byte(Branch);
            w.Byte((byte)Mode);
            return w.ToArray();
        }

        public static SwitchArgs Read(NetReader r) => new SwitchArgs { Index = (int)r.UInt(), Branch = r.Byte(), Mode = (SwitchMode)Math.Min(r.Byte(), (byte)SwitchMode.NoSound) };
    }

    /// <summary>
    /// One player's junctions. On a guest a thrown lever moves at once and becomes a request; the
    /// host's events set the authoritative branch, which the guest shows whenever it has no request
    /// of its own in flight for that junction, so a refused throw springs back. On the host the
    /// game's junctions are the authority and this component only listens.
    /// </summary>
    public sealed class JunctionReplica
    {
        private readonly RequestClient requests;
        private readonly ILog log;
        private readonly Func<bool> isGuest;
        private readonly Action<string> notice;
        private readonly Dictionary<int, int> pending = new Dictionary<int, int>();
        private byte[] authoritative;
        private IJunctionWorld world;
        private bool resyncing;

        internal JunctionReplica(RequestClient requests, ILog log, Func<bool> isGuest, Action<string> notice)
        {
            this.requests = requests;
            this.log = log ?? new NullLog();
            this.isGuest = isGuest;
            this.notice = notice;
        }

        /// <summary>The last world sequence number applied; a gap asks the host for the full state.</summary>
        public uint Seq { get; private set; }

        public bool Known => authoritative != null;

        public int Resyncs { get; private set; }

        /// <summary>The game's junctions; null in tests that leave junctions alone.</summary>
        public IJunctionWorld World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalSwitched -= OnLocalSwitched;
                }
                world = value;
                if (world != null)
                {
                    world.LocalSwitched += OnLocalSwitched;
                }
            }
        }

        /// <summary>The host's branch for a junction, as this player last heard it.</summary>
        public byte? Authoritative(int index) => authoritative != null && index >= 0 && index < authoritative.Length ? authoritative[index] : (byte?)null;

        private void OnLocalSwitched(int index, byte branch, SwitchMode mode)
        {
            if (!isGuest() || !Known)
            {
                return;
            }
            pending.TryGetValue(index, out var n);
            pending[index] = n + 1;
            requests.Send(RequestKind.JunctionSwitch, new SwitchArgs { Index = index, Branch = branch, Mode = mode }.ToBytes(), r =>
            {
                pending[index]--;
                if (!r.Ok)
                {
                    log.Info($"junction {index} to {branch} refused: {r.Reason}");
                    notice?.Invoke("Switch refused: " + r.Reason);
                }
                if (pending[index] == 0)
                {
                    pending.Remove(index);
                    Show(index, SwitchMode.Regular);
                }
            });
        }

        internal void OnEvent(JunctionEvent e)
        {
            if (!isGuest() || !Known || resyncing)
            {
                return;
            }
            if (e.Seq <= Seq)
            {
                return;
            }
            if (e.Seq != Seq + 1)
            {
                log.Warn($"world events {Seq + 1} to {e.Seq - 1} missing; asking for the junction state");
                Resync();
                return;
            }
            Seq = e.Seq;
            if (e.Index < 0 || e.Index >= authoritative.Length)
            {
                throw new MalformedMessageException($"junction {e.Index} of {authoritative.Length}");
            }
            authoritative[e.Index] = e.Branch;
            if (!pending.ContainsKey(e.Index))
            {
                Show(e.Index, e.Mode);
            }
        }

        internal void OnState(JunctionState s)
        {
            if (!isGuest())
            {
                return;
            }
            if (world != null && s.Branches.Length != world.Count)
            {
                throw new MalformedMessageException($"junction state for {s.Branches.Length} junctions, this world has {world.Count}");
            }
            authoritative = s.Branches;
            Seq = s.Seq;
            resyncing = false;
            for (int i = 0; i < authoritative.Length; i++)
            {
                if (!pending.ContainsKey(i))
                {
                    Show(i, SwitchMode.NoSound);
                }
            }
            log.Info($"junction state: {authoritative.Length} junctions at world event {Seq}");
        }

        private void Resync()
        {
            Resyncs++;
            resyncing = true;
            requests.Send(RequestKind.Resync, new[] { (byte)Subsystem.Junctions }, r =>
            {
                if (!r.Ok)
                {
                    // Without this, every later event would wait for a state that never comes;
                    // the next gap asks again.
                    resyncing = false;
                    log.Warn("junction resync refused: " + r.Reason);
                }
            });
        }

        private void Show(int index, SwitchMode mode)
        {
            if (world != null && world.Selected(index) != authoritative[index])
            {
                world.Apply(index, authoritative[index], mode);
            }
        }
    }

    /// <summary>World state a guest can ask the host to send again in full.</summary>
    public enum Subsystem : byte
    {
        Junctions = 1,
    }
}
