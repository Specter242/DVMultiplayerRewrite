using System;
using System.IO;
using System.Linq;
using System.Reflection;
using DV.Utils;
using DvMp.Api;
using DvMp.Core.Mpapi;
using DvMp.Core.Session;
using UnityModManagerNet;

namespace DvMp
{
    internal static class MpapiLoader
    {
        public const string Folder = "mpapi";

        /// <summary>DvMp's layer registered the API (not Multiplayer's own).</summary>
        public static bool LayerStarted { get; private set; }

        public static void Load(UnityModManager.ModEntry dvmp, Runner runner)
        {
            try
            {
                var multiplayer = UnityModManager.FindMod("Multiplayer");
                // Enabled, not Active: Multiplayer may load after DvMp.
                bool enabled = multiplayer != null && multiplayer.Enabled;
                var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "MultiplayerAPI");
                var decision = MpapiGate.Decide(enabled, loaded == null ? null : ApiVersionOf(loaded), out var reason);
                Main.Log.Info($"MPAPI layer: {reason}");
                if (decision == MpapiGateDecision.Off)
                {
                    return;
                }
                string dir = Path.Combine(dvmp.Path, Folder);
                if (decision == MpapiGateDecision.LoadOwn)
                {
                    Assembly.LoadFrom(Path.Combine(dir, "MultiplayerAPI.dll"));
                }
                var layer = Assembly.LoadFrom(Path.Combine(dir, "DvMp.Mpapi.dll"));
                var start = layer.GetType("DvMp.Mpapi.Layer", true).GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
                start.Invoke(null, new object[] { new MpapiHost(runner) });
                LayerStarted = true;
            }
            catch (Exception e)
            {
                Main.Log.Warn($"MPAPI layer not started (DvMp runs without it): {e.GetBaseException()}");
            }
        }

        /// <summary>The informational version MPAPI reports (<c>MultiplayerAPI.LoadedApiVersion</c>), else the assembly's.</summary>
        private static string ApiVersionOf(Assembly a)
        {
            var info = a.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false).OfType<AssemblyInformationalVersionAttribute>().FirstOrDefault();
            return info?.InformationalVersion ?? a.GetName().Version?.ToString() ?? "";
        }
    }

    /// <summary>DvMp's side of the MPAPI layer: the mode, the time, kicks and mod check registrations.</summary>
    internal sealed class MpapiHost : IMpapiHost
    {
        private readonly Runner runner;
        private string localName;

        public MpapiHost(Runner runner)
        {
            this.runner = runner;
        }

        /// <summary>
        /// Hosting and joined follow the mod API's role, so the layer's sends work from its first
        /// frame. A guest joins from the main menu: its world load (the host's save) is not single
        /// player, and its client starts when its session connects.
        /// </summary>
        public MpapiMode Mode
        {
            get
            {
                if (DvMpApi.IsHost)
                {
                    return MpapiMode.Hosting;
                }
                if (DvMpApi.IsGuest)
                {
                    return MpapiMode.Joined;
                }
                var client = runner.Client;
                if (client != null && client.State != ClientState.Refused && client.State != ClientState.Disconnected)
                {
                    return MpapiMode.Joining;
                }
                if (runner.Host != null)
                {
                    // Hosting starts this frame; the mod API's role follows in the runner's update.
                    return MpapiMode.Single;
                }
                if (!runner.Idle || UnloadWatcher.isUnloading || Runner.InMainMenu || !Runner.InWorld)
                {
                    return MpapiMode.Off;
                }
                return MpapiMode.Single;
            }
        }

        public double Time => runner.HostNow;

        public bool Unloading => UnloadWatcher.isUnloading;

        public string LocalName
        {
            get
            {
                if (DvMpApi.InSession)
                {
                    return DvMpApi.Players.FirstOrDefault(p => p.IsLocal).Name ?? "";
                }
                if (localName == null)
                {
                    try
                    {
                        localName = runner.TestHostName ?? Main.Identity(overSteam: true).name;
                    }
                    catch (Exception)
                    {
                        localName = "Player";
                    }
                }
                return localName;
            }
        }

        public string Version => Main.Version;

        public int HostRoundTripMs => DvMpApi.IsGuest && runner.Client != null ? (int)(runner.Client.HostClock.RoundTrip * 1000) : -1;

        public bool Kick(byte player, string reason) => DvMpApi.IsHost && runner.Host != null && runner.Host.Kick(player, reason);

        public void SetCompatibility(string modId, string mpapiCompatibility) => GameIdentity.RegisterMpapiCompatibility(modId, mpapiCompatibility);

        public ILog Log => Main.Log;
    }
}
