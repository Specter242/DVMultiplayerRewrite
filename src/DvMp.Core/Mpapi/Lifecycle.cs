using System;
using System.Collections.Generic;
using DvMp.Core.Session;

namespace DvMp.Core.Mpapi
{
    public enum MpapiMode
    {
        /// <summary>Menu, loading, or fetching a host's save: no server, no client.</summary>
        Off,

        /// <summary>In this player's own world, no session: server and client, as Multiplayer's single player.</summary>
        Single,

        /// <summary>Hosting a DvMp session: server and client.</summary>
        Hosting,

        /// <summary>A guest connecting and receiving the host's world: client only, not yet connected.</summary>
        Joining,

        /// <summary>A guest in the session: client only.</summary>
        Joined,
    }

    /// <summary>What the layer raises when the mode changes, in Multiplayer's order.</summary>
    public enum MpapiEvent
    {
        /// <summary><c>RegisterServer</c>, raising <c>MultiplayerAPI.ServerStarted</c>.</summary>
        ServerStarted,

        /// <summary><c>RegisterClient</c>, raising <c>MultiplayerAPI.ClientStarted</c>.</summary>
        ClientStarted,

        /// <summary><c>ClearServer</c>, raising <c>MultiplayerAPI.ServerStopped</c>.</summary>
        ServerStopped,

        /// <summary><c>ClearClient</c>, raising <c>MultiplayerAPI.ClientStopped</c>.</summary>
        ClientStopped,

        /// <summary>A guest's join completed: its sends now reach the host.</summary>
        Joined,

        /// <summary>The server's single-player game became a DvMp session (after the server's restart).</summary>
        HostingStarted,

        /// <summary>The DvMp session ended (before the server stops; it starts again in single player unless the world ends).</summary>
        HostingEnded,
    }

    /// <summary>
    /// The MPAPI server's and client's lives from the mode, once a frame. A server starts before
    /// its client and stops before it, as Multiplayer's <c>NetworkLifecycle</c>. A guest's client
    /// starts when it connects, before the host's world arrives, so a mod registers its packets
    /// (on <c>ClientStarted</c>) before the host's first packet can come. Single player turning
    /// into hosting (and back) restarts the server, as MPAPI mods see it: it stops, then starts
    /// with <c>IsSinglePlayer</c> already the new answer. The client goes on (a guest never
    /// joins it), so a mod's client state in this world is kept.
    /// </summary>
    public sealed class MpapiLifecycle
    {
        public MpapiMode Mode { get; private set; } = MpapiMode.Off;

        public bool ServerRunning => HasServer(Mode);

        public bool ClientRunning => Mode != MpapiMode.Off;

        /// <summary>Multiplayer's <c>IsSinglePlayer</c>: a server with no session.</summary>
        public bool IsSinglePlayer => Mode == MpapiMode.Single;

        /// <summary>The client reaches its server: always for the host's own, once joined for a guest.</summary>
        public bool ClientConnected => Mode == MpapiMode.Single || Mode == MpapiMode.Hosting || Mode == MpapiMode.Joined;

        private static bool HasServer(MpapiMode m) => m == MpapiMode.Single || m == MpapiMode.Hosting;

        private static bool IsGuest(MpapiMode m) => m == MpapiMode.Joining || m == MpapiMode.Joined;

        /// <summary>Moves to <paramref name="next"/> and says what to raise, in order.</summary>
        public List<MpapiEvent> Update(MpapiMode next)
        {
            var events = new List<MpapiEvent>();
            var was = Mode;
            if (next == was)
            {
                return events;
            }
            Mode = next;
            bool clientRestarts = was != MpapiMode.Off && (next == MpapiMode.Off || IsGuest(was) != IsGuest(next));
            // Single player to hosting and back: Multiplayer never turns one server into the
            // other (it starts a new one with the world), and mods read IsSinglePlayer when a
            // server starts, so the server stops and starts again with the new answer.
            bool serverRestarts = HasServer(was) && HasServer(next);
            if (HasServer(was) && (!HasServer(next) || serverRestarts))
            {
                if (was == MpapiMode.Hosting)
                {
                    events.Add(MpapiEvent.HostingEnded);
                }
                events.Add(MpapiEvent.ServerStopped);
            }
            if (clientRestarts)
            {
                events.Add(MpapiEvent.ClientStopped);
            }
            if (HasServer(next) && (!HasServer(was) || serverRestarts))
            {
                events.Add(MpapiEvent.ServerStarted);
            }
            if (next != MpapiMode.Off && (was == MpapiMode.Off || clientRestarts))
            {
                events.Add(MpapiEvent.ClientStarted);
            }
            if (was == MpapiMode.Single && next == MpapiMode.Hosting)
            {
                events.Add(MpapiEvent.HostingStarted);
            }
            if (next == MpapiMode.Joined)
            {
                events.Add(MpapiEvent.Joined);
            }
            return events;
        }
    }

    /// <summary>
    /// MPAPI's <c>OnTick</c> at Multiplayer's 24 Hz. The tick number is the time in 24ths of a
    /// second; in a session the time is the host's, so every player's ticks agree within the
    /// host clock's error (Multiplayer syncs a guest's tick to the host's too). At most one tick a
    /// frame: a slow frame skips numbers rather than firing a burst. A change of time source (a
    /// session starting or ending) moves the number to the new time, backwards too.
    /// </summary>
    public sealed class TickPacer
    {
        public const uint Rate = 24;

        private bool started;

        public uint Current { get; private set; }

        /// <summary>Whether a tick is due at <paramref name="seconds"/>; if so, <see cref="Current"/> is its number.</summary>
        public bool Advance(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return false;
            }
            double ticks = Math.Floor(Math.Max(0, seconds) * Rate);
            uint index = ticks >= uint.MaxValue ? uint.MaxValue : (uint)ticks;
            if (started && index == Current)
            {
                return false;
            }
            started = true;
            Current = index;
            return true;
        }
    }

    public enum MpapiGateDecision
    {
        /// <summary>Load DvMp's MultiplayerAPI.dll and the layer.</summary>
        LoadOwn,

        /// <summary>A compatible MultiplayerAPI is already loaded (another mod shipped it): the layer registers on it.</summary>
        UseLoaded,

        /// <summary>The layer stays off.</summary>
        Off,
    }

    public static class MpapiGate
    {
        /// <summary>The MPAPI version the layer implements.</summary>
        public const string ApiVersion = "1.1.0.0";

        /// <summary>
        /// The layer stays off when Multiplayer itself is installed and enabled (it provides MPAPI,
        /// and a second copy of the assembly would conflict), or when another MultiplayerAPI than
        /// 1.1 is already loaded. <paramref name="loadedApiVersion"/> is a loaded MultiplayerAPI's
        /// informational version (the NuGet build's assembly version says 1.0.0.0), null for none.
        /// </summary>
        public static MpapiGateDecision Decide(bool multiplayerEnabled, string loadedApiVersion, out string reason)
        {
            if (multiplayerEnabled)
            {
                reason = "Multiplayer is installed and enabled: it provides MPAPI itself, and a second MultiplayerAPI.dll would conflict";
                return MpapiGateDecision.Off;
            }
            if (loadedApiVersion == null)
            {
                reason = $"loading DvMp's MultiplayerAPI {ApiVersion}";
                return MpapiGateDecision.LoadOwn;
            }
            string v = loadedApiVersion.Split('+')[0].Trim();
            if (Version.TryParse(v, out var loaded) && loaded.Major == 1 && loaded.Minor == 1)
            {
                reason = $"MultiplayerAPI {v} is already loaded (DvMp's preloader, or another mod that ships it): using that copy";
                return MpapiGateDecision.UseLoaded;
            }
            reason = $"MultiplayerAPI {(v.Length > 0 ? v : "of unknown version")} is already loaded and is not {ApiVersion}, which this layer implements";
            return MpapiGateDecision.Off;
        }
    }

    /// <summary>IDs the layer makes up where DvMp has none of its own.</summary>
    public static class MpapiIds
    {
        /// <summary>
        /// A paint theme's ID from its asset name (FNV-1a, never 0): the same on every machine
        /// without a handshake. Multiplayer numbers themes as they register; a mod only passes
        /// the number back to the API.
        /// </summary>
        public static uint ThemeId(string assetName)
        {
            if (string.IsNullOrEmpty(assetName))
            {
                return 0;
            }
            uint h = 2166136261;
            foreach (byte b in System.Text.Encoding.UTF8.GetBytes(assetName))
            {
                h ^= b;
                h *= 16777619;
            }
            return h == 0 ? 1 : h;
        }

        /// <summary>A DvMp NetId as MPAPI's 16-bit one; false above 65535.</summary>
        public static bool TryNarrow(uint id, out ushort narrow)
        {
            narrow = id <= ushort.MaxValue ? (ushort)id : (ushort)0;
            return id != 0 && id <= ushort.MaxValue;
        }
    }

    public interface IMpapiHost
    {
        /// <summary>Where this game is now.</summary>
        MpapiMode Mode { get; }

        /// <summary>Seconds: the host's time in a session, this game's otherwise.</summary>
        double Time { get; }

        /// <summary>The world is unloading: ticks pause, as Multiplayer's do.</summary>
        bool Unloading { get; }

        /// <summary>This player's name (the host's player in single player).</summary>
        string LocalName { get; }

        /// <summary>DvMp's version, for logs.</summary>
        string Version { get; }

        /// <summary>The round trip to the host in milliseconds on a guest, else -1.</summary>
        int HostRoundTripMs { get; }

        /// <summary>The host removes a guest from the session; false when not hosting or no such guest.</summary>
        bool Kick(byte player, string reason);

        void SetCompatibility(string modId, string mpapiCompatibility);

        ILog Log { get; }
    }
}
