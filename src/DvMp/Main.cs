using System;
using System.Linq;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using DvMp.Core.Session;
using DV.UserManagement;
using DV.Utils;
using DvMp.Core.Net;
using DvMp.Transport.LiteNet;
using UnityEngine;
using UnityModManagerNet;

namespace DvMp
{
    public static class Main
    {
        public const string Version = "0.2.0";

        public static UnityModManager.ModEntry Mod { get; private set; }

        public static FileLog Log { get; private set; }

        private static string hostPort = "7777";

        /// <summary>The UDP port a direct host listens on (the panel's field; 7777 unless changed).</summary>
        public static int HostPort
        {
            get => int.TryParse(hostPort, out var p) && p > 0 && p < 65536 ? p : 7777;
            set => hostPort = value.ToString(CultureInfo.InvariantCulture);
        }
        private static string joinAddress = "127.0.0.1:7777";

        public static TimeSkipPolicy TimeSkip = TimeSkipPolicy.Anyone;

        public static bool FastTravelSkipsTime;

        public static bool KeepDroppedItems = true;

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            Mod = modEntry;
            Log = new FileLog(modEntry.Logger, null);
            const bool automated = false;
            modEntry.OnGUI = OnGUI;
            var harmony = new HarmonyLib.Harmony(modEntry.Info.Id);
            GameObject go = null;
            Runner runner = null;
            try
            {
                Patch(harmony);
                if (!startup.HasRequiredFailures)
                {
                    go = new GameObject("DvMp");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    go.SetActive(false);
                    runner = go.AddComponent<Runner>();
                    runner.Initialize(automated);
                    go.SetActive(true);
                    runner.StartCoroutine(PassengerJobsCompat.AttachAfterModsLoad());
                    runner.StartCoroutine(RearrangedCompat.AttachAfterModsLoad());
                    runner.StartCoroutine(GameIdentity.PrepareBuilds());
                    // Publish compatibility hooks only after runner setup has succeeded.
                    GameStartingKit.Install();
                    MpapiLoader.Load(modEntry, runner);
                    startup.Complete();
                }
            }
            catch (Exception e)
            {
                startup.Failed("initialization");
                Log.Warn($"Multiplayer startup failed: {e}");
                if (e is System.Reflection.ReflectionTypeLoadException discovery)
                {
                    foreach (var error in discovery.LoaderExceptions)
                    {
                        Log.Warn($"Type loading failed: {error}");
                    }
                }
            }
            if (StartupBlock is string reason)
            {
                try
                {
                    harmony.UnpatchAll(harmony.Id);
                }
                catch (Exception e)
                {
                    Log.Warn($"Could not remove multiplayer patches: {e}");
                }
                if (go != null)
                {
                    runner?.Detach();
                    go.SetActive(false);
                    UnityEngine.Object.Destroy(go);
                }
                // No Runner ticks. Still recover personal settings after a previous crash.
                modEntry.OnUpdate = RestoreAfterFailedStartup;
                Log.Warn(reason);
                return true;
            }
            return true;
        }

        private static void RestoreAfterFailedStartup(UnityModManager.ModEntry entry, float dt)
        {
            entry.OnUpdate = null;
            try
            {
                if (GameModSettings.HasBackups)
                {
                    GameModSettings.Restore();
                }
            }
            catch (Exception e)
            {
                Log.Warn($"own settings not restored: {e}");
            }
        }

        private static readonly StartupChecks startup = new StartupChecks();
        internal static string StartupBlock => startup.BlockReason(Application.version);

        /// <summary>Names of the patch classes that failed to apply; the panel shows them.</summary>
        public static readonly System.Collections.Generic.List<string> PatchFailures = new System.Collections.Generic.List<string>();

        /// <summary>
        /// Applies each patch class on its own, so one that fails (a game update renamed a method)
        /// is logged and shown while the others still apply.
        /// </summary>
        private static void Patch(HarmonyLib.Harmony harmony)
        {
            int applied = 0;
            // Assembly.GetTypes fails on incomplete discovery. Silently dropping an unloadable
            // class could otherwise hide a required patch. Bind private members before hooking.
            GuestMode.CheckBindings();
            var types = typeof(Main).Assembly.GetTypes();
            foreach (var type in types)
            {
                try
                {
                    bool patch = type.IsDefined(typeof(HarmonyLib.HarmonyPatch), false);
                    if (!patch && type != typeof(GameJobs) && type != typeof(GameItems) && type != typeof(SpawnerRange))
                    {
                        continue;
                    }
                    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                    if (!patch)
                    {
                        continue;
                    }
                    var replacements = harmony.CreateClassProcessor(type).Patch();
                    if (replacements == null || replacements.Count == 0)
                    {
                        throw new InvalidOperationException("Harmony applied no methods");
                    }
                    applied++;
                }
                catch (Exception e)
                {
                    PatchFailures.Add(type.Name);
                    // These shortcuts have equivalent controls in the mod manager.
                    startup.Failed(type.Name, optional: type == typeof(Menu.LauncherHostButton)
                        || type == typeof(Menu.PauseHostButton) || type == typeof(Menu.MultiplayerMenuInstall));
                    Log.Warn($"patch {type.Name} not applied: {e.GetBaseException().Message}");
                }
            }
            Log.Info($"patches: {applied} applied, {PatchFailures.Count} failed{(PatchFailures.Count > 0 ? ": " + string.Join(", ", PatchFailures) : "")}");
        }

        public static (string key, string name) Identity(bool overSteam)
        {
            string profile = SingletonBehaviour<UserManager>.Instance?.CurrentUser?.Name ?? "default";
            if (SteamTransport.Available)
            {
                string id = SteamTransport.OwnId.ToString(CultureInfo.InvariantCulture);
                return (overSteam ? id : id + "#" + profile, Steamworks.SteamClient.Name);
            }
            return (Environment.MachineName + "#" + profile, profile);
        }

        private static void OnGUI(UnityModManager.ModEntry entry)
        {
            if (StartupBlock is string reason)
            {
                GUILayout.Label(reason);
                return;
            }
            var runner = Runner.Instance;
            GUILayout.Label("Prototype: host on Steam or a UDP port; join with a host's Steam ID or address.");
            GUILayout.BeginHorizontal();
            if (SteamTransport.Available)
            {
                if (GUILayout.Button("Host on Steam", GUILayout.Width(120)) && runner.Idle)
                {
                    runner.StartSteamHost();
                }
                GUILayout.Label($"Your Steam ID: {SteamTransport.OwnId}", GUILayout.ExpandWidth(false));
                if (GUILayout.Button("Copy", GUILayout.Width(60)))
                {
                    GUIUtility.systemCopyBuffer = SteamTransport.OwnId.ToString();
                }
            }
            else
            {
                GUILayout.Label(SteamTransport.Unavailable + ": direct IP only.");
            }
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            hostPort = GUILayout.TextField(hostPort, GUILayout.Width(80));
            if (GUILayout.Button("Host on UDP port", GUILayout.Width(140)) && runner.Idle && int.TryParse(hostPort, out var port))
            {
                runner.StartHost(port);
            }
            GUILayout.EndHorizontal();
            bool anyone = GUILayout.Toggle(TimeSkip == TimeSkipPolicy.Anyone, "Guests may skip time (sleep, fast travel); off: only the host");
            TimeSkip = anyone ? TimeSkipPolicy.Anyone : TimeSkipPolicy.HostOnly;
            FastTravelSkipsTime = GUILayout.Toggle(FastTravelSkipsTime, "Fast travel skips time (as in single player); off: the clock stays put");
            KeepDroppedItems = GUILayout.Toggle(KeepDroppedItems, "Dropped items stay in the world; off: the game sends them to lost and found once every player is far away");
            if (runner.Host != null)
            {
                runner.Host.TimeSkip = TimeSkip;
                runner.Host.FastTravelSkipsTime = FastTravelSkipsTime;
            }
            GUILayout.BeginHorizontal();
            joinAddress = GUILayout.TextField(joinAddress, GUILayout.Width(200));
            if (GUILayout.Button("Join", GUILayout.Width(80)) && runner.Idle)
            {
                var host = Endpoint.Parse(joinAddress);
                if (host == null)
                {
                    runner.Notify("Enter a Steam ID (17 digits) or an address such as 192.168.1.20:7777.");
                }
                else if (host.OverSteam && !SteamTransport.Available)
                {
                    runner.Notify(SteamTransport.Unavailable + ": join by address instead.");
                }
                else
                {
                    var (key, name) = Identity(host.OverSteam);
                    runner.StartJoin(host, key, name);
                }
            }
            GUILayout.EndHorizontal();
            GUILayout.Label(runner.Status());
            if (runner.Incident != null)
            {
                GUILayout.Label("Last 90 seconds of session timing, train, job and wallet data. Saved locally only.");
                if (GUILayout.Button("Export incident report", GUILayout.Width(220)))
                {
                    runner.ExportIncident();
                }
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label("Mods whose settings stay your own (IDs, comma separated):", GUILayout.ExpandWidth(false));
            GameModSettings.PersonalText = GUILayout.TextField(GameModSettings.PersonalText, GUILayout.Width(300));
            GUILayout.EndHorizontal();
            int backups = GameModSettings.BackupCount;
            if (backups > 0 && GUILayout.Button($"Restore my settings ({backups} mods)", GUILayout.Width(220)))
            {
                if (!runner.Idle)
                {
                    runner.Notify("Leave the session first: your settings come back once you play alone.");
                }
                else
                {
                    var (now, later) = GameModSettings.Restore();
                    runner.Notify($"Your own settings are back{(now.Count > 0 ? " for " + string.Join(", ", now) : "")}"
                        + (later.Count > 0 ? $"; from the next start for {string.Join(", ", later)} (restart the game for them)" : "") + ".");
                }
            }
            if (PatchFailures.Count > 0)
            {
                GUILayout.Label("Unavailable menu shortcuts: " + string.Join(", ", PatchFailures));
            }
            if (runner.DownloadStatus != null)
            {
                GUILayout.Label(runner.DownloadStatus);
            }
            if (!string.IsNullOrEmpty(runner.LastNotice))
            {
                GUILayout.Label(runner.LastNotice);
            }
        }
    }

    /// <summary>Owns the session and ticks it with physics, so followers move in step with FixedUpdate.</summary>
    public sealed class Runner : MonoBehaviour
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();

        public static Runner Instance { get; private set; }

        public GameWorld World { get; private set; }

        public HostSession Host { get; private set; }

        public ClientSession Client { get; private set; }

        /// <summary>Not hosting, and not joined or joining (a refused or dropped join may be retried).</summary>
        public bool Idle => Host == null && download == null && !pendingJoin.HasValue
            && (Client == null || Client.State == ClientState.Refused || Client.State == ClientState.Disconnected);

        public LocalReplica Local => Host?.Local ?? Client?.Local;

        internal string TestHostName => null;

        public double Now => clock.Elapsed.TotalSeconds;

        public double HostNow => Host != null ? Host.HostTime : Client != null ? Client.HostNow : Now;

        // Called explicitly so initialization exceptions reach Main.Load instead of Unity.
        internal void Initialize(bool inTest)
        {
            World = new GameWorld(Main.Log);
            Players = new GamePlayers(World);
            Controls = new GameControls(World);
            api = new ApiBackend(this);
            // Unity catches OnEnable failures. Subscribe explicitly inside the startup guard.
            Subscribe();
            Instance = this;
            Api.DvMpApi.Attach(api);
        }

        private ApiBackend api;

        public void StartHost(int port)
        {
            if (CanHost())
            {
                StartHost(LiteNetTransport.Listen(port), $"UDP {port}");
            }
        }

        /// <summary>Hosts on Steam's relays: guests join with this player's Steam ID.</summary>
        public void StartSteamHost()
        {
            if (CanHost())
            {
                StartHost(SteamTransport.Listen(), $"Steam {SteamTransport.OwnId}");
            }
        }

        private bool StartupReady()
        {
            if (!GameIdentity.CheckNewMods(this))
            {
                Notify("Checking multiplayer mod files. Try again in a moment.");
                return false;
            }
            if (Main.StartupBlock is string reason)
            {
                Notify(reason);
                return false;
            }
            return true;
        }

        /// <summary>Whether this player's world can be shared now; says why not. Checked before a port or socket opens.</summary>
        private bool CanHost()
        {
            if (!StartupReady())
            {
                return false;
            }
            if (!InWorld)
            {
                Notify("Load a world first: hosting shares the world you are in.");
                return false;
            }
            if (GuestMode.Active)
            {
                // The host's world, after the host left: it is not this player's to share or save.
                Notify("This is another host's world: leave to the main menu and load your own to host.");
                return false;
            }
            return true;
        }

        public void StartHost(ITransport transport, string label)
        {
            if (!CanHost())
            {
                transport.Dispose();
                return;
            }
            HostPolicy policy;
            try
            {
                policy = HostPolicy.Load(Path.Combine(Main.Mod.Path, "host-policy.ini"));
            }
            catch (Exception e)
            {
                transport.Dispose();
                Main.Log.Warn($"Cannot read host-policy.ini: {e.Message}");
                Notify("Hosting stopped. Check host-policy.ini and the log.");
                return;
            }
            if (policy.SteamOnly && !(transport is SteamTransport))
            {
                transport.Dispose();
                Notify("Approved Steam guests require Steam hosting. Direct hosting is disabled.");
                return;
            }
            EndSession();
            try
            {
                places = new GamePlaces(World, Players, SingletonBehaviour<SaveGameManager>.Instance.data);
            }
            catch (Exception e)
            {
                transport.Dispose();
                Main.Log.Warn($"Cannot read guest records: {e.GetBaseException().Message}");
                Notify("Could not read guest records. Hosting stopped to protect inventories. Check the log.");
                return;
            }
            var host = new HostSession(transport, World, Main.Log, () => Now, Main.Version) { Policy = policy, HasDrivingControls = Controls.HasDrivingControls };
            try
            {
                SetUpHost(host, transport is SteamTransport);
            }
            catch
            {
                host.Dispose();
                throw;
            }
            Host = host;
            Main.Log.Info($"host policy: capacity {policy.Capacity}, Steam list {policy.SteamOnly}, guest spawn {policy.GuestSpawn}, guest delete {policy.GuestDelete}, radio limit {policy.RadioSpendLimit}, ready engineer handover {policy.ReadyEngineerHandover}, time votes {policy.RequireTimeVote}, advertise on Steam {policy.AdvertiseOnSteam}, Steam reconnect window {policy.SteamReconnectSeconds} s");
            StartIncident();
            hostingOverSteam = transport is SteamTransport;
            KeepTimeRunning();
            Attach(Host.Local);
            cars = new GameCars(World, host);
            cars.Start();
            Main.Log.Info($"hosting on {label}; {Host.Mods.Count} other mods: {string.Join(", ", Host.Mods)}; time skip {Host.TimeSkip}, fast travel skips time {Host.FastTravelSkipsTime}, dropped items stay {Main.KeepDroppedItems}");
        }

        private void SetUpHost(HostSession host, bool overSteam)
        {
            host.Mods.AddRange(GameIdentity.Mods());
            foreach (var kv in GameIdentity.Tables())
            {
                host.Tables[kv.Key] = kv.Value;
            }
            host.JoinSettings = () => Api.DvMpApi.JoinSettings;
            host.SharedSettings = GameModSettings.Shared;
            host.TimeSkip = Main.TimeSkip;
            host.FastTravelSkipsTime = Main.FastTravelSkipsTime;
            host.GameClock = clockAdapter;
            host.Junctions = new GameJunctions();
            host.CarName = id => World.TryGetCar(id, out var car) && car != null ? car.ID : null;
            host.HostName = TestHostName ?? Main.Identity(overSteam).name;
            host.Local.Players.World = Players;
            host.PlaceFor = player => places.PlaceFor(player, host);
            host.PlayerLeaving += places.Leaving;
            var turntables = new GameTurntables();
            host.Turntables = turntables;
            host.SaveProvider = SaveCodec.HostSave;
            host.Local.Turntables.World = turntables;
            host.Local.Controls.World = Controls;
            jobs = new GameJobs(isHost: true);
            host.Jobs = jobs;
            jobs.PublishCrewJobsTo(host.CrewJobs);
            host.PlayerLeaving += jobs.Disconnected;
            host.TakeJob = jobs.Take;
            host.CompleteJob = jobs.Complete;
            host.AbandonJob = jobs.Abandon;
            economy = new GameEconomy(isHost: true);
            host.Economy = economy;
            host.OwesMore += NotifyOwed;
            customizations = new GameCustomizations(() => HostSession.HostId);
            host.Customizations = customizations;
            items = new GameItems(World, isHost: true);
            host.Local.Items.World = items;
            host.AdoptItems(items);
            foreach (var (key, kept, had) in places.Inventories())
            {
                host.ItemHost.LoadInventory(key, kept, had);
            }
            int counted = economy.CountKept(places.Inventories().SelectMany(x => x.items), 1);
            if (counted > 0)
            {
                Main.Log.Info($"{counted} shop items in guests' kept inventories are out of the shops");
            }
            host.ItemHost.InventoryChanged += key => places?.SetInventory(key, host.ItemHost.KeptOf(key), host.ItemHost.HadBy(key));
            GameRadio.Register(host, World);
            GameWarehouse.Register(host);
        }

        private readonly GameClock clockAdapter = new GameClock();

        /// <summary>The host's car registry while hosting.</summary>
        private GameCars cars;

        /// <summary>A joined guest's removal of cars its game spawned on its own.</summary>
        private GuestStrays strays;
        private GameJobs jobs;

        private GamePlaces places;
        private GameEconomy economy;
        private GameCustomizations customizations;
        private GameItems items;

        public GameItems Items => items;

        public GamePlaces Places => places;

        public GameClock Clock => clockAdapter;

        public GamePlayers Players { get; private set; }

        public GameControls Controls { get; private set; }

        private float nextControlRefresh;

        internal readonly GameMapPings MapPins = new GameMapPings();

        private void Attach(LocalReplica local)
        {
            api.Attach(local, Host);
            LastCall = LastChat = "";
            string Sender(byte id)
            {
                // The session can receive a call before the next Update publishes the API role.
                string name = null;
                if (Host != null)
                {
                    if (Host.Players.TryGetValue(id, out var player)) name = player.Name;
                }
                else if (id == local.PlayerId) name = Client?.Name;
                else if (local.Players.Remote.TryGetValue(id, out var remote)) name = remote.Name;
                string sign = CallSigns.Read(local, id);
                if (sign.Length > 0) return $"#{id} [{sign}]";
                string sender = SessionPanel.Label(name);
                if (string.IsNullOrWhiteSpace(sender)) sender = "Player";
                return $"#{id} {sender}";
            }
            uint lastRequest = 0;
            local.Mods.WorldChanged += key =>
            {
                if (Local != local || key != DrivingHandover.Key) return;
                var seat = DrivingHandover.Read(local, local.Players.RidingCar);
                if (seat.driver == local.PlayerId && seat.token != 0 && seat.token != lastRequest && InWorld)
                    Menu.MenuKit.Toast($"#{seat.requester} requests control. Open Session → Crew → Driving.");
                lastRequest = seat.token;
            };
            SessionChat.Listen(local, (id, text) =>
            {
                if (Local != local) return;
                LastChat = $"Chat  ·  {Sender(id)}  ·  {text}";
                if (InWorld) Menu.MenuKit.Toast(LastChat);
            });
            SessionChat.ListenCrew(local, (id, token, text) =>
            {
                if (Local != local) return;
                var job = CrewJobs.List(local).FirstOrDefault(j => j.token == token).job;
                string channel = job == null ? "Crew" : "Crew " + SessionPanel.Label(job);
                LastChat = $"{channel}  ·  {Sender(id)}  ·  {text}";
                if (InWorld) Menu.MenuKit.Toast(LastChat);
            }, reason =>
            {
                if (Local == local && InWorld) Menu.MenuKit.Toast(reason);
            });
            MapPins.Attach(local, id =>
            {
                LastCall = $"{Sender(id)}  ·  Location marked on map for 30 s";
                if (InWorld) Menu.MenuKit.Toast(LastCall);
            }, Notify);
            JobLeads.Listen(local, message =>
            {
                if (Local == local && InWorld) Menu.MenuKit.Toast(message);
            });
            CrewJobs.ListenInvites(local, (id, token) =>
            {
                if (Local != local) return;
                string job = SessionPanel.Label(CrewJobs.List(local).First(j => j.token == token).job);
                LastCall = $"{Sender(id)}  ·  Crew invitation  ·  {job}";
                invitation = token;
                inviter = id;
                inviteUntil = local.HostTime + 30;
                if (InWorld) Menu.MenuKit.Toast(lastCall);
            }, reason =>
            {
                if (Local == local && InWorld) Menu.MenuKit.Toast(reason);
            });
            CrewCallouts.Listen(local, (id, call) =>
            {
                if (Local != local) return;
                LastCall = $"{Sender(id)}  ·  {CrewCallouts.Label(call)}";
                Main.Log.Info("crew call: " + LastCall);
                if (InWorld) Menu.MenuKit.Toast(LastCall);
            });
            GameRadio.Attach(local);
            GamePaint.Attach(local, Host, World);
            GameWeather.Attach(local, Host);
            GameCarChanger.Attach(local, Host, World);
            local.Notice += Notify;
            local.Players.Joined += OnPlayerJoined;
            local.Players.Left += OnPlayerLeft;
            local.Time.Clock = clockAdapter;
            local.Time.TimeAdvanced += (from, to, by) => GameClock.OnTimeAdvanced(local, from, to, by);
        }

        /// <summary>The last thing the player should know (a refused request), shown under the status.</summary>
        public string LastNotice { get; private set; }
        internal string LastChat { get; private set; } = "";
        private string lastCall = "";
        private uint invitation;
        private byte inviter;
        private double inviteUntil;
        internal string LastCall
        {
            get
            {
                if (invitation != 0 && (Local == null || Local.HostTime >= inviteUntil ||
                    CrewJobs.Selected(Local, inviter) != invitation))
                    return "";
                return lastCall;
            }
            private set
            {
                invitation = 0;
                lastCall = value;
            }
        }
        internal int NoticeCount { get; private set; }

        private void NotifyOwed(double owed) =>
            Notify($"Spent at the same time as another player: the shared wallet owes ${owed:N0}, repaid from the next earnings.");

        public void Notify(string text)
        {
            LastNotice = text;
            NoticeCount++;
            Main.Log.Info("notice: " + text);
            if (InWorld)
            {
                Menu.MenuKit.Toast(text);
            }
        }

        /// <summary>A join from the menu ended before the world loaded: why (the menu shows it).</summary>
        public event Action<string> JoinEnded;

        private void EndJoin(string notice)
        {
            Notify(notice);
            download?.Dispose();
            download = null;
            pendingJoin = null;
            JoinEnded?.Invoke(notice);
        }

        /// <summary>The player cancelled a join while the host's save came in.</summary>
        public void CancelJoin()
        {
            if (download != null)
            {
                // Once the save is in, the host's world is loading: that is left to the menu (Exit).
                Main.Log.Info("join cancelled by the player");
                EndJoin("Join cancelled.");
            }
        }

        internal bool InTest => false;

        /// <summary>How the world being loaded is to be hosted once it is up (the menus' Host).</summary>
        public enum HostWay { Steam, Direct }

        private HostWay? hostOnLoad;

        /// <summary>Hosts the world the player is starting, once it has loaded.</summary>
        public void HostOnLoad(HostWay way)
        {
            Menu.MultiplayerMenu.CancelDeferredJoin();
            hostOnLoad = way;
            Main.Log.Info($"hosting once the world is up: {way}");
        }

        /// <summary>Hosts this world now, over Steam or the direct port.</summary>
        public void HostThisWorld(HostWay way)
        {
            if (way == HostWay.Steam)
            {
                StartSteamHost();
            }
            else
            {
                StartHost(Main.HostPort);
            }
        }

        private void HostWhenLoaded()
        {
            if (!hostOnLoad.HasValue || !InWorld || PlayerManager.PlayerTransform == null || departing || !GameIdentity.CheckNewMods(this))
            {
                return;
            }
            var way = hostOnLoad.Value;
            hostOnLoad = null;
            if (!Idle)
            {
                return;
            }
            HostThisWorld(way);
        }

        private Endpoint joining;
        private string joiningName;
        private bool joinedSeen;
        private float quietPlayersUntil;
        private float nextPresence;
        private bool publishedPresence;

        private void ClearSessionPresence()
        {
            if (!publishedPresence) return;
            Menu.SteamPresence.Clear();
            publishedPresence = false;
        }

        /// <summary>What happened in the session for the player to see: joins, leaves, presence.</summary>
        private void WatchSession()
        {
            if (Client != null && !joinedSeen && Client.State == ClientState.Joined)
            {
                joinedSeen = true;
                // Those already in the session arrive with the welcome: not news.
                quietPlayersUntil = Time.realtimeSinceStartup + 5;
                if (joining != null)
                {
                    Menu.RecentHosts.Add(joining.Address, joiningName);
                    Notify($"Joined {joiningName}.");
                    if (joining.OverSteam && !InTest && HostPolicy.GuestMayAdvertise(Client.Local))
                    {
                        publishedPresence = true;
                        Menu.SteamPresence.Joined(ulong.Parse(joining.Address, CultureInfo.InvariantCulture));
                    }
                }
            }
            // A refusal or a lost host, once, where the player sees it (the world stays, alone).
            if (Client != null && Client != endReported && (Client.State == ClientState.Refused || Client.State == ClientState.Disconnected))
            {
                endReported = Client;
                MapPins.Clear();
                ClearSessionPresence();
                if (!InTest && !departing && GuestMode.Active && joining != null)
                {
                    Menu.MultiplayerMenu.RememberDisconnect(joining, joiningName, joinedSeen, Client);
                }
                Notify(Client.State == ClientState.Refused
                    ? "The host refused to let you join: " + Client.Reason
                    : "Disconnected from the host" + (string.IsNullOrEmpty(Client.Reason) ? "." : ": " + Client.Reason)
                      + (GuestMode.Active ? " Exit to the main menu to join again; nothing here is saved." : ""));
            }
            if (CanInviteOnSteam && Time.realtimeSinceStartup >= nextPresence)
            {
                nextPresence = Time.realtimeSinceStartup + 5;
                publishedPresence = true;
                Menu.SteamPresence.Hosting(SteamTransport.OwnId, Host.Players.Count);
            }
        }

        private bool hostingOverSteam;

        /// <summary>The client whose refusal or disconnection the player was told of.</summary>
        private ClientSession endReported;

        /// <summary>The host allows Steam presence and the invite shortcut.</summary>
        public bool CanInviteOnSteam => HostingOverSteam && !InTest && Host.Policy.AdvertiseOnSteam;
        public bool HostingOverSteam => Host != null && hostingOverSteam;

        private void OnPlayerJoined(byte id, string name)
        {
            // A guest hears of those already in the session as it joins: not news.
            if ((Client == null || joinedSeen) && Time.realtimeSinceStartup >= quietPlayersUntil)
            {
                Notify($"{name} joined.");
            }
        }

        private void OnPlayerLeft(byte id, string name) => Notify($"{name} left.");

        public void StartClient(string address, int port, string key, string name) => StartClient(Endpoint.Direct(address, port), key, name);

        public void StartClient(Endpoint host, string key, string name)
        {
            if (!StartupReady())
            {
                return;
            }
            EndSession();
            Client = new ClientSession(host.Connect(), World, Main.Log, () => Now, Main.Version, key, name,
                GameIdentity.Mods(), GameIdentity.Tables(), Api.DvMpApi.JoinSettings);
            KeepTimeRunning();
            Attach(Client.Local);
            Client.Local.Junctions.World = new GameJunctions();
            Client.Local.Players.World = Players;
            Client.Local.Turntables.World = new GameTurntables();
            Client.Local.Controls.World = Controls;
            jobs = new GameJobs(isHost: false);
            Client.Local.Jobs.World = jobs;
            economy = new GameEconomy(isHost: false);
            Client.Local.Economy.World = economy;
            Client.Local.Economy.OwesMore += NotifyOwed;
            customizations = new GameCustomizations(() => Client?.Local.PlayerId ?? 0);
            Client.Local.Customizations.World = customizations;
            items = new GameItems(World, isHost: false);
            Client.Local.Items.World = items;
            StartIncident();
            strays = new GuestStrays();
            strays.Start();
            Main.Log.Info($"connecting to {host.Label} as {key}");
        }

        private SaveDownload download;
        private readonly System.Collections.Generic.List<string> takenNow = new System.Collections.Generic.List<string>();
        private readonly System.Collections.Generic.List<string> takenAtStart = new System.Collections.Generic.List<string>();
        private (Endpoint host, string key, string name)? pendingJoin;

        /// <summary>
        /// Joins a host, from the main menu only: fetches the host's save, loads it as a guest
        /// (nothing of this player's own is written), then joins once the world is up.
        /// </summary>
        public bool StartJoin(string address, int port, string key, string name) => StartJoin(Endpoint.Direct(address, port), key, name);

        public static bool InMainMenu => UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex == (int)DVScenes.MainMenu;

        private static WorldStreamingInit worldLoader;

        public static bool InWorld
        {
            get
            {
                if (worldLoader == null)
                {
                    worldLoader = FindObjectOfType<WorldStreamingInit>();
                }
                return worldLoader != null && WorldStreamingInit.IsLoaded;
            }
        }

        public bool StartJoin(Endpoint host, string key, string name, string hostName = null)
        {
            Menu.MultiplayerMenu.CancelDeferredJoin();
            if (!StartupReady())
            {
                return false;
            }
            if (!CanJoinFromMenu)
            {
                Notify("Leave to the main menu to join: your own world is not changed by a join.");
                return false;
            }
            if (pendingJoin.HasValue)
            {
                Notify("A join is already under way.");
                return false;
            }
            hostOnLoad = null;
            joining = host;
            joiningName = string.IsNullOrEmpty(hostName) ? host.Label : hostName;
            download?.Dispose();
            var personal = GameModSettings.Personal();
            download = new SaveDownload(host.Connect(), Main.Version, key, name, GameIdentity.Mods(), settingsDigests: GameModSettings.Digests());
            takenNow.Clear();
            takenAtStart.Clear();
            download.SettingsReceived += m =>
            {
                // Here, at the main menu, before the world: mods that read their settings as it loads see the host's.
                var taken = GameModSettings.Take(m, personal);
                if (taken == true)
                {
                    takenNow.Add(m.ModId);
                }
                else if (taken == false)
                {
                    takenAtStart.Add(m.ModId);
                }
            };
            pendingJoin = (host, key, name);
            Notify($"Fetching the host's save from {joiningName}");
            return true;
        }

        private void Update()
        {
            Controls.Frame(Time.deltaTime);
            items?.Tick(Time.deltaTime);
            customizations?.Tick();
            api.Tick();
            MapPins.Tick();
            GameWeather.Tick(this);
            GameCarChanger.Tick();
            GameOverviews.Tick();
            if (Host != null)
            {
                GameRadio.Tick(World);
            }
            if (holdingTime && Idle)
            {
                // A refused or dropped guest plays on alone: the world is theirs to pause again.
                ReleaseTime();
            }
            RestoreSettingsWhenAlone();
            try
            {
                UpdateJoin();
            }
            catch (Exception e)
            {
                Main.Log.Warn($"join: {e}");
                EndJoin("Join failed: " + e.Message);
            }
            HostWhenLoaded();
            WatchSession();
        }

        private void UpdateJoin()
        {
            if (download != null && !InMainMenu)
            {
                // The player loaded a world of their own while the save came in: the join is off.
                Main.Log.Info("join abandoned: the main menu was left during the save fetch");
                EndJoin("Join cancelled: you left the main menu while the host's save was coming in.");
            }
            else if (download != null)
            {
                download.Tick();
                switch (download.State)
                {
                    case DownloadState.Done:
                        var (json, chunks) = SaveCodec.Unpack(download.Data);
                        Main.Log.Info($"host save received: {download.Data.Length} bytes; loading it");
                        NotifySettingsTaken();
                        download.Dispose();
                        download = null;
                        StartGameData_HostSave.Create(json, chunks).MakeCurrent();
                        joinSwitch = true;
                        try
                        {
                            SceneSwitcher.SwitchToScene(DVScenes.Game);
                        }
                        finally
                        {
                            joinSwitch = false;
                        }
                        break;
                    case DownloadState.Refused:
                    case DownloadState.Failed:
                        EndJoin((download.State == DownloadState.Refused ? "The host refused to send its save:\n" : "Fetching the save failed: ") + download.Reason);
                        break;
                }
            }
            else if (pendingJoin.HasValue && InWorld && PlayerManager.PlayerTransform != null && GameIdentity.CheckNewMods(this))
            {
                var j = pendingJoin.Value;
                pendingJoin = null;
                StartClient(j.host, j.key, j.name);
            }
        }

        // True while a session (or a join) is under way, and at start: the next idle frame restores.
        private bool restoreDue = true;

        private void RestoreSettingsWhenAlone()
        {
            if (!Idle)
            {
                restoreDue = true;
                return;
            }
            if (!restoreDue)
            {
                return;
            }
            restoreDue = false;
            if (!GameModSettings.HasBackups)
            {
                return;
            }
            try
            {
                var (now, later) = GameModSettings.Restore();
                Notify($"Your own mod settings are back{(now.Count > 0 ? " for " + string.Join(", ", now) : "")}"
                    + (later.Count > 0 ? $"; from the next start for {string.Join(", ", later)}" : "") + ".");
            }
            catch (Exception e)
            {
                Main.Log.Warn($"own settings not restored: {e}");
            }
        }

        private void NotifySettingsTaken()
        {
            if (takenNow.Count == 0 && takenAtStart.Count == 0)
            {
                return;
            }
            var text = "Using the host's settings";
            if (takenNow.Count > 0)
            {
                text += " for " + string.Join(", ", takenNow);
            }
            if (takenAtStart.Count > 0)
            {
                text += (takenNow.Count > 0 ? "; " : " ") + "from the next start for " + string.Join(", ", takenAtStart) + " (restart the game for them)";
            }
            Notify(text + ". Your own come back when you leave.");
        }

        public string DownloadStatus => download == null ? null : $"Save: {download.State} {download.Progress * 100:0}%";

        /// <summary>How much of the host's save is in (0 while connecting); null when none is coming.</summary>
        public float? DownloadProgress => download?.Progress;

        /// <summary>
        /// Quitting: the player's own mod settings go back before Unity Mod Manager saves every
        /// mod's settings as it closes (no Update runs between), so the files keep the player's own.
        /// </summary>
        private void OnQuitting()
        {
            try
            {
                if (GameModSettings.HasBackups)
                {
                    GameModSettings.Restore();
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"own settings not restored at quit: {e}");
            }
        }

        private void Subscribe()
        {
            Application.quitting += OnQuitting;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
            SceneSwitcher.SceneRequested += OnSceneRequested;
            UnloadWatcher.UnloadRequested += OnUnloadRequested;
        }

        internal void Detach()
        {
            if (Instance == this)
            {
                Instance = null;
                Api.DvMpApi.Attach(null);
            }
            try
            {
                Unsubscribe();
            }
            catch (Exception e)
            {
                Main.Log.Warn($"Could not detach all game events: {e}");
            }
        }

        private void Unsubscribe()
        {
            Application.quitting -= OnQuitting;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
            SceneSwitcher.SceneRequested -= OnSceneRequested;
            UnloadWatcher.UnloadRequested -= OnUnloadRequested;
        }

        /// <summary>
        /// The world is about to go (leaving to the menu, quitting): the session ends first. Its
        /// teardown parts every hose, closes every cock and uncouples cars as it destroys them;
        /// still connected, a guest sent all of that to the owners (yard-2: every cock in the
        /// host's world closed when the guest quit). The menu scene unloading for a join is not
        /// a world, so a join is not ended here.
        /// </summary>
        private void OnUnloadRequested()
        {
            if ((Host != null || Client != null) && InWorld)
            {
                Main.Log.Info("the world is unloading: the session ends first");
                EndSession();
            }
        }

        /// <summary>A scene switch was asked for and the menu is still up for a moment (the game waits before unloading).</summary>
        private bool departing;

        internal bool CanJoinFromMenu => InMainMenu && !departing && !UnloadWatcher.isUnloading;

        /// <summary>The switch below is the join's own, into the host's world.</summary>
        private bool joinSwitch;

        /// <summary>
        /// The player chose a world of their own (or quit to another scene) while a join was under
        /// way: the join is off at once, before its download could replace the chosen start data.
        /// </summary>
        private void OnSceneRequested(DVScenes to)
        {
            if (joinSwitch)
            {
                return;
            }
            // Keep the disconnect offer and accepted Steam invite on the way back to the menu.
            if (InMainMenu && to != DVScenes.MainMenu)
                Menu.MultiplayerMenu.CancelDeferredJoin();
            departing = true;
            if (download != null || pendingJoin.HasValue)
            {
                Main.Log.Info($"join abandoned: the player switched to {to} during the join");
                EndJoin(GuestMode.Active
                    ? "Join cancelled: you switched away while the host's world was loading. Nothing is saved until you return to the main menu."
                    : "Join cancelled: you left the main menu while the host's save was coming in.");
            }
        }

        /// <summary>Back in the menu: the session ends and the player's own session comes back.</summary>
        private void OnSceneChanged(UnityEngine.SceneManagement.Scene from, UnityEngine.SceneManagement.Scene to)
        {
            departing = false;
            if (to.buildIndex == (int)DVScenes.MainMenu)
            {
                pendingJoin = null;
                hostOnLoad = null;
                joining = null;
                EndSession();
                GuestMode.Leave();
            }
        }

        public void DropClient() => EndSession();

        /// <summary>
        /// Ends hosting or playing as a guest: closes the connections and lets go of this world's
        /// junctions, turntables, avatars and cars, so the next world starts clean.
        /// </summary>
        public void EndSession()
        {
            Incident?.Dispose();
            if (Host != null)
            {
                Main.Log.Info($"hosting ended; {Host.Players.Count - 1} guest(s) disconnected");
            }
            GameJunctions.Stop();
            GameTurntables.Stop();
            GameOverviews.Stop();
            cars?.Stop();
            cars = null;
            strays?.Stop();
            jobs?.Stop();
            jobs = null;
            if (Host != null && places != null)
            {
                // What guests hold goes home with them: out of this world, or the host's save has it too.
                foreach (uint id in Host.ItemHost.PocketHands())
                {
                    items?.Remove(id, stashed: true);
                }
                places.KeepAll(Host.Players.Values);
                economy?.CountKept(places.Inventories().SelectMany(x => x.items), -1);
            }
            places = null;
            economy?.Dispose();
            economy = null;
            customizations?.Dispose();
            customizations = null;
            items?.Dispose();
            items = null;
            strays = null;
            MapPins.Clear();
            Players.Clear();
            Controls.Clear();
            Client?.Dispose();
            Client = null;
            Host?.Dispose();
            Host = null;
            LastCall = LastChat = "";
            World.Forget();
            ReleaseTime();
            ClearSessionPresence();
            hostingOverSteam = false;
            joinedSeen = false;
        }

        /// <summary>The session's hold on time ends: the game's own pauses apply again.</summary>
        private void ReleaseTime()
        {
            if (holdingTime)
            {
                holdingTime = false;
                SingletonBehaviour<DV.AppUtil>.Instance?.RemovePauseRequest(this);
            }
        }

        private bool holdingTime;

        /// <summary>
        /// A pause that began before the session (the pause menu open while Host was clicked, or a
        /// guest's world coming up paused) is outranked for the session's length: new pauses are
        /// already refused (SessionNoPause).
        /// </summary>
        private void KeepTimeRunning()
        {
            var app = SingletonBehaviour<DV.AppUtil>.Instance;
            if (app != null)
            {
                app.RequestPause(this, false, int.MaxValue);
                holdingTime = true;
            }
        }

        internal IncidentRecorder Incident { get; private set; }

        private void StartIncident()
        {
            Incident = new IncidentRecorder(() => Now, Host, Client, Controls, economy, jobs);
        }

        internal void ExportIncident()
        {
            try
            {
                var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrEmpty(documents))
                {
                    Notify("Cannot export the incident report because Documents is unavailable.");
                    return;
                }
                var folder = Path.Combine(documents, "DvMp");
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, $"incident-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.txt");
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file))
                {
                    Incident.Write(writer);
                }
                Notify("Incident report saved to " + path);
            }
            catch (Exception e)
            {
                Notify($"Cannot save the incident report ({e.GetType().Name}). Check Documents and available disk space.");
            }
        }

        public string Status()
        {
            if (Host != null)
            {
                return $"Hosting: {Host.Players.Count} player(s), {Host.Authority.Cars.Count} networked car(s)";
            }
            if (Client != null)
            {
                return Client.State == ClientState.Refused
                    ? "The host refused to let you join:\n" + Client.Reason
                    : $"Client: {Client.State} {Client.Reason}; round trip {Client.HostClock.RoundTrip * 1000:0} ms, "
                      + (double.IsNaN(Client.PongAge) ? "no pong yet" : $"last pong {Client.PongAge:0.0} s ago");
            }
            return "Not connected";
        }

        private void FixedUpdate()
        {
            try
            {
                World.FixedStep(Time.fixedDeltaTime);
                cars?.Tick();
                strays?.Tick(World);
                jobs?.Tick();
                if ((Host != null || Client != null) && Time.realtimeSinceStartup >= nextControlRefresh)
                {
                    nextControlRefresh = Time.realtimeSinceStartup + 1;
                    Controls.Refresh();
                }
                // Followers are drawn at a time that advances one fixed step per tick (RenderClock).
                if (Host != null)
                {
                    Host.Local.Step = Time.fixedDeltaTime;
                }
                if (Client?.Local != null)
                {
                    Client.Local.Step = Time.fixedDeltaTime;
                }
                Host?.Tick();
                Client?.Tick();
                if (Client?.State == ClientState.Refused || Client?.State == ClientState.Disconnected)
                {
                    Incident?.Dispose();
                }
                else
                {
                    Incident?.Tick();
                }
            }
            catch (Exception e)
            {
                Incident?.TickException();
                Main.Log.Warn($"tick: {e}");
            }
        }

        private void OnDestroy()
        {
            if (Instance != this)
            {
                return;
            }
            Detach();
            download?.Dispose();
            download = null;
            EndSession();
        }
    }

    public sealed class FileLog : Core.Session.ILog
    {
        private readonly UnityModManager.ModEntry.ModLogger logger;
        private readonly StreamWriter file;

        public FileLog(UnityModManager.ModEntry.ModLogger logger, string path)
        {
            this.logger = logger;
            if (!string.IsNullOrEmpty(path))
            {
                file = new StreamWriter(path, append: false) { AutoFlush = true };
            }
        }

        private void Write(string level, string message)
        {
            file?.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {level} {message}");
        }

        public void Info(string message)
        {
            logger.Log(message);
            Write("INFO", message);
        }

        public void Warn(string message)
        {
            logger.Warning(message);
            Write("WARN", message);
        }
    }
}
