using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DV.Logic.Job;
using HarmonyLib;
using UnityModManagerNet;

namespace DvMp
{
    internal static class PassengerJobsCompat
    {
        public const string ModId = "PassengerJobs";

        /// <summary>The PJ version (major.minor) the members below were read from.</summary>
        public static readonly Version Known = new Version(5, 3);

        /// <summary>The guards and the sign cleanup are on.</summary>
        public static bool Attached { get; private set; }

        /// <summary>PJ's own multiplayer part runs over DvMp's MPAPI layer.</summary>
        public static bool MultiplayerPart { get; private set; }

        public static int GuestGenerationsBlocked;

        /// <summary>Boarding steps a guest's platforms tried to run and were kept from.</summary>
        public static int GuestBoardingBlocked;

        private static Type controllerType, jobInfoType, generatorType;
        private static PropertyInfo allControllers, platform, signs;
        private static FieldInfo currentJobs, jobInfoIncoming, jobInfoOriginalId, stationRange, generatorPlatforms;
        private static MethodInfo unregisterOutgoing, unregisterIncoming, tryGetGenerator;
        private static bool sawSignFailure;

        /// <summary>
        /// Waits until PJ has loaded (UMM loads every mod before the first frame; a few hundred
        /// frames are allowed, still before any world) and attaches if it is active.
        /// </summary>
        public static IEnumerator AttachAfterModsLoad()
        {
            for (int frame = 0; frame < 300; frame++)
            {
                yield return null;
                var pj = UnityModManager.FindMod(ModId);
                if (pj == null || !pj.Enabled || pj.Active)
                {
                    break;
                }
            }
            try
            {
                Attach();
            }
            catch (Exception e)
            {
                Main.Log.Warn($"PassengerJobs: not attached ({e.GetBaseException().Message}); passenger jobs are not synchronized");
            }
        }

        private static void Attach()
        {
            var pj = UnityModManager.FindMod(ModId);
            if (pj == null || !pj.Active)
            {
                if (pj != null && pj.Enabled)
                {
                    Main.Log.Warn("PassengerJobs is enabled but did not load; DvMp's adapter is not attached");
                }
                return;
            }
            if (!Version.TryParse(pj.Info.Version, out var version) || version.Major != Known.Major || version.Minor != Known.Minor)
            {
                Main.Log.Warn($"PassengerJobs {pj.Info.Version}: DvMp's adapter knows {Known.Major}.{Known.Minor} only; passenger jobs are not synchronized");
                return;
            }
            controllerType = AccessTools.TypeByName("PassengerJobs.Platforms.PlatformController");
            jobInfoType = AccessTools.TypeByName("PassengerJobs.Platforms.SignData+JobInfo");
            generatorType = AccessTools.TypeByName("PassengerJobs.Generation.PassengerJobGenerator");
            var machineType = AccessTools.TypeByName("PassengerJobs.Platforms.PlatformControllerStateMachine");
            allControllers = controllerType == null ? null : AccessTools.Property(controllerType, "AllPlatformControllers");
            platform = controllerType == null ? null : AccessTools.Property(controllerType, "Platform");
            signs = controllerType == null ? null : AccessTools.Property(controllerType, "Signs");
            currentJobs = controllerType == null ? null : AccessTools.Field(controllerType, "_currentJobs");
            unregisterOutgoing = controllerType == null ? null : AccessTools.Method(controllerType, "UnregisterOutgoingJob", new[] { typeof(Job) });
            unregisterIncoming = controllerType == null ? null : AccessTools.Method(controllerType, "UnregisterIncomingJob", new[] { typeof(Job) });
            jobInfoIncoming = jobInfoType == null ? null : AccessTools.Field(jobInfoType, "Incoming");
            jobInfoOriginalId = jobInfoType == null ? null : AccessTools.Field(jobInfoType, "OriginalID");
            stationRange = generatorType == null ? null : AccessTools.Field(generatorType, "_stationRange");
            generatorPlatforms = generatorType == null ? null : AccessTools.Field(generatorType, "PlatformControllers");
            tryGetGenerator = generatorType == null ? null : AccessTools.Method(generatorType, "TryGetInstance");
            var generate = generatorType == null ? null : AccessTools.Method(generatorType, "GenerateController");
            var start = generatorType == null ? null : AccessTools.Method(generatorType, "StartGenerationAsync");
            var startFromConsist = generatorType == null ? null : AccessTools.Method(generatorType, "StartGenerationFromConsistAsync");
            var inRange = generatorType == null ? null : AccessTools.PropertyGetter(generatorType, "PlayerIsInRange");
            var moveNext = machineType == null ? null : AccessTools.Method(machineType, "MoveNext");
            var missing = new (string name, object member)[]
            {
                ("PlatformController", controllerType), ("SignData.JobInfo", jobInfoType), ("PassengerJobGenerator", generatorType),
                ("PlatformControllerStateMachine", machineType), ("AllPlatformControllers", allControllers), ("Platform", platform),
                ("Signs", signs), ("_currentJobs", currentJobs), ("UnregisterOutgoingJob", unregisterOutgoing),
                ("UnregisterIncomingJob", unregisterIncoming), ("JobInfo.Incoming", jobInfoIncoming), ("JobInfo.OriginalID", jobInfoOriginalId),
                ("_stationRange", stationRange), ("PlatformControllers", generatorPlatforms), ("TryGetInstance", tryGetGenerator),
                ("GenerateController", generate), ("StartGenerationAsync", start), ("StartGenerationFromConsistAsync", startFromConsist),
                ("PlayerIsInRange", inRange), ("MoveNext", moveNext),
            }.Where(m => m.member == null).Select(m => m.name).ToList();
            if (missing.Count > 0)
            {
                Main.Log.Warn($"PassengerJobs {pj.Info.Version}: {string.Join(", ", missing)} not found; passenger jobs are not synchronized");
                return;
            }

            var harmony = new Harmony(Main.Mod.Info.Id + ".passengerjobs");
            harmony.Patch(generate, prefix: Hook(nameof(GuestGeneratesNothing)));
            harmony.Patch(start, prefix: Hook(nameof(GuestStartsNothing)));
            harmony.Patch(startFromConsist, prefix: Hook(nameof(GuestStartsNothing)));
            harmony.Patch(inRange, postfix: Hook(nameof(GuestSeesSignsNearby)));
            harmony.Patch(moveNext, prefix: Hook(nameof(GuestBoardsNoOne)));
            Attached = true;
            Main.Log.Info($"PassengerJobs {pj.Info.Version}: attached (a guest generates and boards nothing; signs follow the host's chains)");

            if (MpapiLoader.LayerStarted)
            {
                StartMultiplayerPart(pj, harmony);
            }
            else
            {
                Main.Log.Info("PassengerJobs: DvMp's MPAPI layer is not running, so PJ's multiplayer part stays off");
            }
        }

        /// <summary>The world whose rural stations PJ built last (gone with its scene).</summary>
        private static UnityEngine.Object stationsBuiltIn;

        private static MethodInfo clientStationsCreated;
        private static FieldInfo clientField;
        private static MethodInfo serverStationsCreated;
        private static EventInfo stationsCreatedEvent;

        /// <summary>
        /// Under DvMp, PJ's client and server start in a loaded world, after its rural stations
        /// were built, so their "stations created" handlers never run and stay subscribed: the
        /// client's then throws on the next world's stations (its client is gone), and a stopped
        /// server would listen to that world's platforms. A client that starts late runs its handler
        /// at once (it clears its ready block and unsubscribes); a server that starts late drops
        /// its handler, as PJ's platform messages have not run under DvMp (DvMp's chains carry
        /// the jobs).
        /// </summary>
        private static void LateStartFix(Type client, Harmony harmony)
        {
            var server = client.Assembly.GetType("PassengerJobs.MP.Multiplayer.PJServer");
            var routes = AccessTools.TypeByName("PassengerJobs.Generation.RouteManager");
            var create = routes == null ? null : AccessTools.Method(routes, "CreateRuralStations");
            stationsCreatedEvent = routes?.GetEvent("RuralStationsCreated", BindingFlags.Public | BindingFlags.Static);
            clientStationsCreated = AccessTools.Method(client, "OnStationsCreated");
            clientField = AccessTools.Field(client, "_client");
            serverStationsCreated = server == null ? null : AccessTools.Method(server, "Server_OnStationsCreated");
            var clientCtor = AccessTools.Constructor(client, new[] { AccessTools.TypeByName("MPAPI.Interfaces.IClient") });
            var serverCtor = server == null ? null : AccessTools.Constructor(server, new[] { AccessTools.TypeByName("MPAPI.Interfaces.IServer") });
            if (new object[] { create, stationsCreatedEvent, clientStationsCreated, clientField, serverStationsCreated, clientCtor, serverCtor }.Any(m => m == null))
            {
                Main.Log.Warn("PassengerJobs: its stations-created hooks not found; a later world load may log PJ errors");
                return;
            }
            harmony.Patch(create, postfix: Hook(nameof(StationsBuilt)));
            harmony.Patch(clientCtor, postfix: Hook(nameof(ClientStartedLate)));
            harmony.Patch(serverCtor, postfix: Hook(nameof(ServerStartedLate)));
        }

        private static void StationsBuilt() => stationsBuiltIn = DV.Utils.SingletonBehaviour<WorldStreamingInit>.Instance;

        private static void ClientStartedLate()
        {
            if (stationsBuiltIn != null && clientField.GetValue(null) != null)
            {
                clientStationsCreated.Invoke(null, null);
                Main.Log.Info("PassengerJobs: its client started after the stations were built; its ready block is cleared");
            }
        }

        private static void ServerStartedLate(object __instance)
        {
            if (stationsBuiltIn != null)
            {
                stationsCreatedEvent.RemoveEventHandler(null, Delegate.CreateDelegate(typeof(Action), __instance, serverStationsCreated));
            }
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(AccessTools.Method(typeof(PassengerJobsCompat), name));

        private static void StartMultiplayerPart(UnityModManager.ModEntry pj, Harmony harmony)
        {
            var shim = AccessTools.TypeByName("PassengerJobs.MultiplayerShim");
            var tryInitialise = shim == null ? null : AccessTools.Method(shim, "TryInitialise");
            var initialized = shim == null ? null : AccessTools.PropertyGetter(shim, "IsInitialized");
            if (tryInitialise == null || initialized == null)
            {
                Main.Log.Warn("PassengerJobs: MultiplayerShim.TryInitialise or IsInitialized not found; PJ's multiplayer part stays off");
                return;
            }
            if ((bool)initialized.Invoke(null, null))
            {
                Main.Log.Info("PassengerJobs: its multiplayer part is already running");
                MultiplayerPart = true;
                return;
            }
            // PJ loads PassengerJobs.MP.dll from this path; loading it first (the same assembly)
            // checks its client's sign hook before anything of it runs.
            string dll = Path.Combine(pj.Path, "PassengerJobs.MP.dll");
            if (!File.Exists(dll))
            {
                Main.Log.Warn($"PassengerJobs: {dll} not found; PJ's multiplayer part stays off");
                return;
            }
            var client = Assembly.LoadFrom(dll).GetType("PassengerJobs.MP.Multiplayer.PJClient");
            var register = client == null ? null : AccessTools.Method(client, "RegisterForJobAddedEvents");
            var unregister = client == null ? null : AccessTools.Method(client, "UnregisterForJobAddedEvents");
            if (register == null || unregister == null)
            {
                Main.Log.Warn("PassengerJobs: PJClient's job-added hooks not found; PJ's multiplayer part stays off");
                return;
            }
            harmony.Patch(register, prefix: Hook(nameof(Skip)));
            harmony.Patch(unregister, prefix: Hook(nameof(Skip)));
            LateStartFix(client, harmony);

            if (!MultiplayerStandIn.Cover(tryInitialise, "PassengerJobs"))
            {
                return;
            }
            tryInitialise.Invoke(null, null);
            MultiplayerPart = (bool)initialized.Invoke(null, null);
            Main.Log.Info(MultiplayerPart
                ? "PassengerJobs: its multiplayer part runs over DvMp's MPAPI layer"
                : "PassengerJobs: its multiplayer part did not start (PJ's log says why)");
        }

        // The patches.

        private static bool Skip() => false;

        /// <summary>Returns no chain (PJ logs "No job was generated") instead of spawning a guest's own coaches.</summary>
        private static bool GuestGeneratesNothing()
        {
            if (!GuestCars.Active)
            {
                return true;
            }
            GuestGenerationsBlocked++;
            return false;
        }

        private static bool GuestStartsNothing() => !GuestCars.Active;

        /// <summary>
        /// PJ's multiplayer part reports a guest out of every station's range, which keeps its
        /// generator still but also hides the platform signs; generation is kept off above, so a
        /// guest's range is its player's, as in single player.
        /// </summary>
        private static void GuestSeesSignsNearby(object __instance, ref bool __result)
        {
            if (!GuestCars.Active || !(stationRange.GetValue(__instance) is StationJobGenerationRange range) || range == null)
            {
                return;
            }
            __result = range.IsPlayerInJobGenerationZone(range.PlayerSqrDistanceFromStationCenter);
        }

        /// <summary>
        /// A guest's platform boards no one: the host's platform loads the cars, whose cargo comes
        /// over. PJ's multiplayer part stops starting the state machine on a guest, but one
        /// started in this player's own world before joining keeps running.
        /// </summary>
        private static bool GuestBoardsNoOne(ref bool __result)
        {
            if (!GuestCars.Active)
            {
                return true;
            }
            GuestBoardingBlocked++;
            __result = true;
            return false;
        }

        // The signs.

        /// <summary>
        /// A guest took down its copy of <paramref name="job"/> without the game's abandon or
        /// expiry (which is what tells PJ's signs): the job leaves every platform's sign.
        /// </summary>
        public static void JobTakenDown(Job job)
        {
            if (!Attached || job == null)
            {
                return;
            }
            try
            {
                foreach (var controller in Controllers())
                {
                    bool? incoming = null;
                    foreach (var info in (IList)currentJobs.GetValue(controller))
                    {
                        if ((string)jobInfoOriginalId.GetValue(info) == job.ID)
                        {
                            incoming = (bool)jobInfoIncoming.GetValue(info);
                            break;
                        }
                    }
                    if (incoming.HasValue)
                    {
                        (incoming.Value ? unregisterIncoming : unregisterOutgoing).Invoke(controller, new object[] { job });
                    }
                }
            }
            catch (Exception e)
            {
                if (!sawSignFailure)
                {
                    sawSignFailure = true;
                    Main.Log.Warn($"PassengerJobs: job {job.ID} left on the platform signs ({e.GetBaseException().Message})");
                }
            }
        }

        private static IEnumerable<object> Controllers() =>
            ((IEnumerable)allControllers.GetValue(null)).Cast<object>().Where(c => c != null && !c.Equals(null));

        private static string PlatformId(object controller) =>
            platform.GetValue(controller) is object p ? p.GetType().GetProperty("Id")?.GetValue(p) as string : null;

        public static SortedDictionary<string, List<string>> SignEntries()
        {
            var result = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            if (!Attached)
            {
                return result;
            }
            foreach (var controller in Controllers())
            {
                var entries = new List<string>();
                foreach (var info in (IList)currentJobs.GetValue(controller))
                {
                    entries.Add(((bool)jobInfoIncoming.GetValue(info) ? "in " : "out ") + (string)jobInfoOriginalId.GetValue(info));
                }
                result[PlatformId(controller) ?? "?"] = entries;
            }
            return result;
        }

        /// <summary>A station's platform IDs and whether each shows its signs, or null if PJ has no generator there.</summary>
        public static Dictionary<string, bool> StationSigns(string yardId)
        {
            if (!Attached)
            {
                return null;
            }
            var args = new object[] { yardId, null };
            if (!(bool)tryGetGenerator.Invoke(null, args) || args[1] == null)
            {
                return null;
            }
            var shown = new Dictionary<string, bool>();
            foreach (var controller in (IEnumerable)generatorPlatforms.GetValue(args[1]))
            {
                var printers = (signs.GetValue(controller) as Array)?.Cast<UnityEngine.Component>().Where(s => s != null).ToList();
                shown[PlatformId(controller) ?? "?"] = printers != null && printers.Count > 0 && printers.Any(s => s.gameObject.activeSelf);
            }
            return shown;
        }

        /// <summary>A passenger job (PJ's job types 101 express and 102 local).</summary>
        public static bool IsPassengerJob(Job job) => job != null && ((int)job.jobType == 101 || (int)job.jobType == 102);
    }
}
