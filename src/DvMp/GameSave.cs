using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Runtime.CompilerServices;
using DV.Common;
using DV.JObjectExtstensions;
using DV.Scenarios.Common;
using DV.UserManagement;
using DV.UserManagement.Data;
using DV.Utils;
using DvMp.Core.Net;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DvMp
{
    // Capture the guest records at the same point as Storage_World, including autosaves.
    [HarmonyPatch(typeof(SaveGameManager), "UpdateInternalData")]
    internal static class SaveGuestRecords
    {
        private static void Postfix(SaveGameManager __instance)
        {
            var runner = Runner.Instance;
            if (runner?.Host != null)
            {
                runner.Host.ItemHost.FlushHeldState();
                runner.Places.Snapshot(__instance.data);
            }
        }
    }

    // FindStartGameData reads DifficultyToUse before GetSaveGameData initializes it.
    // The saved chunk can therefore be missing or predate a launcher override. Keep
    // the final selection for this world only, without changing local saves.
    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.FindStartGameData))]
    internal static class HostDifficulty
    {
        private static readonly ConditionalWeakTable<SaveGameManager, IDifficulty> Selections =
            new ConditionalWeakTable<SaveGameManager, IDifficulty>();

        private static void Postfix(SaveGameManager __instance, AStartGameData __result)
        {
            Selections.Remove(__instance);
            if (__result?.DifficultyToUse is IDifficulty difficulty)
            {
                Selections.Add(__instance, difficulty);
            }
        }

        internal static List<(int Type, byte[] Data)> ForGuest(SaveGameManager manager)
        {
            var chunks = manager.data.CustomChunks;
            if (!Selections.TryGetValue(manager, out var selected))
            {
                return chunks;
            }
            var json = new JObject();
            DifficultyDataUtils.SetDifficultyToJSON(json, selected);
            var copy = chunks?.FindAll(chunk => chunk.Type != SaveGameManager.CHUNK_DIFFICULTY)
                ?? new List<(int Type, byte[] Data)>();
            copy.Add((SaveGameManager.CHUNK_DIFFICULTY, UserManager.ENCODING.GetBytes(json.ToString(Newtonsoft.Json.Formatting.None))));
            Main.Log.Info($"host difficulty sent: {selected.Name}, HUD {selected.HUD}");
            return copy;
        }
    }

    public static class SaveCodec
    {
        public static readonly string[] HostPlayerKeys = { "Player_position", "Player_rotation", "Player_car_guid", "Storage_Inventory", GamePlaces.SaveKey };

        public static readonly string[] GivenOnceKeys =
        {
            "Mapify_RouteMapGiven", "Mapify_FreightGuideGiven",
            "RealisticFiring_FiringManualGiven", "RealisticFiring_FiringTabletGiven", "RealisticFiring_ChecklistBookletGiven",
            "AIEngineer_TabletGiven", "CommsTablet_TabletGiven",
        };

        /// <summary>A save's JSON as it is: no date-like string turned into a date and back.</summary>
        private static JObject ParseExact(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
            {
                return JObject.Load(reader);
            }
        }

        /// <summary>
        /// The most a save may expand to. Real saves are a few MB; the limit keeps a damaged or
        /// hostile save from exhausting the guest's memory while it is unpacked.
        /// </summary>
        public const int MaxExpandedBytes = 128 * 1024 * 1024;

        public static byte[] Pack(string json, List<(int Type, byte[] Data)> chunks)
        {
            var obj = ParseExact(json);
            foreach (var key in HostPlayerKeys)
            {
                obj.Remove(key);
            }
            foreach (var key in GivenOnceKeys)
            {
                obj.Remove(key);
            }
            var w = new NetWriter(json.Length + 1024);
            w.Blob(Encoding.UTF8.GetBytes(obj.ToString(Formatting.None)));
            w.UShort((ushort)(chunks?.Count ?? 0));
            foreach (var (type, data) in chunks ?? new List<(int, byte[])>())
            {
                w.Int(type);
                w.Blob(data);
            }
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
                {
                    var raw = w.ToArray();
                    if (raw.Length > MaxExpandedBytes)
                    {
                        throw new InvalidOperationException($"the save is {raw.Length / 1048576} MB, more than the {MaxExpandedBytes / 1048576} MB a guest accepts");
                    }
                    gzip.Write(raw, 0, raw.Length);
                }
                return output.ToArray();
            }
        }

        public static (JObject json, List<(int Type, byte[] Data)> chunks) Unpack(byte[] packed)
        {
            byte[] raw;
            using (var input = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxExpandedBytes)
                    {
                        throw new InvalidDataException($"the host's save expands past {MaxExpandedBytes / 1048576} MB");
                    }
                    output.Write(buffer, 0, read);
                }
                raw = output.ToArray();
            }
            var r = new NetReader(raw);
            var json = ParseExact(Encoding.UTF8.GetString(r.Blob(MaxExpandedBytes)));
            var chunks = new List<(int, byte[])>();
            int n = r.Count(64);
            for (int i = 0; i < n; i++)
            {
                chunks.Add((r.Int(), r.Blob(MaxExpandedBytes)));
            }
            return (json, chunks);
        }

        /// <summary>
        /// The host's save, from the live world: the game's own <c>UpdateInternalData</c> fills
        /// <c>SaveGameManager.data</c> in memory (no files) as it does before every save.
        /// </summary>
        public static byte[] HostSave()
        {
            var manager = SingletonBehaviour<SaveGameManager>.Instance;
            AccessTools.Method(typeof(SaveGameManager), "UpdateInternalData").Invoke(manager, null);
            var bytes = Pack(manager.data.GetJsonString(), HostDifficulty.ForGuest(manager));
            Main.Log.Info($"host save packed: {bytes.Length} bytes");
            return bytes;
        }
    }

    /// <summary>
    /// The guest's start data: the game's own load-from-save path, fed the host's save instead of
    /// a snapshot on disk (<c>DoLoad</c> allows a null snapshot). Nothing here touches files.
    /// </summary>
    public sealed class StartGameData_HostSave : StartGameData_FromSaveGame
    {
        private SaveGameData hostData;
        private string gameMode;

        public static StartGameData_HostSave Create(JObject json, List<(int Type, byte[] Data)> chunks)
        {
            var start = CreateNew<StartGameData_HostSave>();
            start.hostData = SaveGameData.LoadFromJson(json, chunks);
            start.gameMode = json.GetString("Game_mode") ?? "Career";
            // FindStartGameData reads the difficulty before it asks for the data.
            start.Initialize();
            return start;
        }

        public override bool IsStartingNewSession => false;

        public string GameMode => gameMode;

        protected override void Initialize()
        {
            var t = Traverse.Create(this);
            if (t.Field("initialized").GetValue<bool>())
            {
                return;
            }
            t.Field("initialized").SetValue(true);
            t.Field("saveGameData").SetValue(hostData);
            t.Field("tutorialInitialSave").SetValue(false);
            IDifficulty difficulty = null;
            var chunk = hostData.GetCustomChunkData(SaveGameManager.CHUNK_DIFFICULTY);
            if (chunk != null)
            {
                difficulty = DifficultyDataUtils.GetDifficultyFromJSON(JObject.Parse(UserManager.ENCODING.GetString(chunk)), autoFill: false);
            }
            DifficultyToUse = difficulty ?? DifficultyParamsSetter.Standard;
            Main.Log.Info($"host save: {gameMode}, difficulty {DifficultyToUse.Name}");
        }

        public override void MakeCurrent() => GuestMode.Enter(gameMode, DifficultyToUse);
    }

    public static class GuestMode
    {
        internal static void CheckBindings()
        {
            // Resolve the paths into and out of the temporary session before installing hooks.
            foreach (var name in new[] { "initialized", "saveGameData", "tutorialInitialSave" })
                if (AccessTools.Field(typeof(StartGameData_HostSave), name) == null)
                    throw new MissingFieldException(typeof(StartGameData_HostSave).FullName, name);
            foreach (var name in new[] { nameof(User.CurrentSession), nameof(User.GameData) })
                if (AccessTools.PropertySetter(typeof(User), name) == null)
                    throw new MissingMethodException(typeof(User).FullName, "set_" + name);
            var initialize = AccessTools.Method(typeof(UnlockablesManager), "InitializeUser");
            if (initialize == null || initialize.GetParameters().Length != 1 ||
                !initialize.GetParameters()[0].ParameterType.IsAssignableFrom(typeof(User)))
                throw new MissingMethodException(typeof(UnlockablesManager).FullName, "InitializeUser");
        }

        private static IGameSession realSession;

        /// <summary>
        /// The profile's game data as it was: a guest's cab and camera positions and tutorial
        /// flags are kept in it in memory, and would reach the profile at its next save.
        /// </summary>
        private static JObject realProfileData;

        public static bool Active { get; private set; }

        public static void Enter(string gameMode, IDifficulty difficulty)
        {
            var user = SingletonBehaviour<UserManager>.Instance.CurrentUser as User;
            if (!Active)
            {
                realSession = user?.CurrentSession;
                realProfileData = user?.GameData?.DeepClone() as JObject;
            }
            Active = true;
            var session = new GuestSession(gameMode, user);
            session.SetDifficulty(difficulty);
            SetCurrent(user, session);
            Main.Log.Info($"guest mode: stand-in {gameMode} session; own session '{realSession?.Name}' kept aside");
        }

        /// <summary>Back to the player's own session and unlocks (the host's are only in memory).</summary>
        public static void Leave()
        {
            if (!Active)
            {
                return;
            }
            var user = SingletonBehaviour<UserManager>.Instance.CurrentUser as User;
            SetCurrent(user, realSession);
            if (user != null && realProfileData != null)
            {
                AccessTools.PropertySetter(typeof(User), nameof(User.GameData)).Invoke(user, new object[] { realProfileData });
            }
            realProfileData = null;
            Active = false;
            var unlockables = SingletonBehaviour<UnlockablesManager>.Instance;
            if (unlockables != null && user != null)
            {
                AccessTools.Method(typeof(UnlockablesManager), "InitializeUser").Invoke(unlockables, new object[] { user });
            }
            Main.Log.Info("guest mode left; own session restored");
        }

        private static void SetCurrent(User user, IGameSession session)
        {
            if (user != null)
            {
                AccessTools.PropertySetter(typeof(User), nameof(User.CurrentSession)).Invoke(user, new object[] { session });
            }
        }
    }

    /// <summary>A session that is current but never stored: no saves, no files.</summary>
    internal sealed class GuestSession : IGameSession
    {
        private static readonly ReadOnlyObservableCollection<ISaveGame> NoSaves = new ReadOnlyObservableCollection<ISaveGame>(new ObservableCollection<ISaveGame>());

        public GuestSession(string gameMode, IUserProfile owner)
        {
            GameMode = gameMode;
            Owner = owner;
        }

        public string Name { get; set; } = "Multiplayer (the host's world)";

        public int DataVersion => 0;

        public string GameMode { get; }

        public string World => "Default";

        public int SessionID => -1;

        public JObject GameData { get; } = new JObject();

        public IUserProfile Owner { get; }

        public string BasePath => Path.Combine(Path.GetTempPath(), "DvMp-guest-session");

        public ReadOnlyObservableCollection<ISaveGame> Saves => NoSaves;

        public ISaveGame LatestSave => null;

        public void Save()
        {
        }

        public void MakeCurrent()
        {
        }

        public ISaveGame SaveGame(SaveType type, JObject data, Texture2D thumbnail, List<(int Type, byte[] Data)> customChunks = null, ISaveGame overwrite = null) => null;

        public void DeleteSaveGame(ISaveGame save)
        {
        }

        public int TrimSaves(SaveType type, int maxCount, ISaveGame excluded = null) => 0;

        public int GetSavesCountByType(SaveType type) => 0;

        public bool CanCreateNewSaves(SaveType saveType) => false;

        public void Dispose()
        {
        }
    }

    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.SaveAllowed))]
    internal static class GuestNoSave
    {
        private static bool Prefix(ref bool __result)
        {
            if (!GuestMode.Active)
            {
                return true;
            }
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.MakeSaveBackup))]
    internal static class GuestNoBackup
    {
        private static bool Prefix(ref bool __result)
        {
            if (!GuestMode.Active)
            {
                return true;
            }
            __result = false;
            return false;
        }
    }

    /// <summary>Every profile write (unlocks, cab and camera positions, tutorial flags) ends in <c>User.Save</c>.</summary>
    [HarmonyPatch(typeof(User), nameof(User.Save))]
    internal static class GuestNoProfileSave
    {
        private static bool Prefix() => !GuestMode.Active;
    }

    [HarmonyPatch(typeof(UserProfileExtensions), nameof(UserProfileExtensions.SaveProgressionState))]
    internal static class GuestNoProgression
    {
        private static bool Prefix() => !GuestMode.Active;
    }

    [HarmonyPatch(typeof(GameSession), nameof(GameSession.Save))]
    internal static class GuestNoSessionSave
    {
        private static bool Prefix() => !GuestMode.Active;
    }

    [HarmonyPatch(typeof(GameSession), nameof(GameSession.SaveGame), typeof(SaveType), typeof(JObject), typeof(Texture2D), typeof(List<(int, byte[])>), typeof(ISaveGame))]
    internal static class GuestNoSessionSaveGame
    {
        private static bool Prefix(ref ISaveGame __result)
        {
            if (!GuestMode.Active)
            {
                return true;
            }
            __result = null;
            return false;
        }
    }
}
