using DV;
using DV.Common;
using DV.UI;
using DV.UIFramework;
using HarmonyLib;

namespace DvMp
{
    internal static class SessionMenu
    {
        public static bool InSession => GuestMode.Active || Live;

        /// <summary>Hosting, or joined or joining: other players share this world's time.</summary>
        public static bool Live => Runner.Instance != null && !Runner.Instance.Idle;

        public static void Refused(string what) => Runner.Instance?.Notify($"{what} is not available during a multiplayer session.");
    }

    [HarmonyPatch(typeof(PauseMenuController), "RefreshInterface")]
    internal static class SessionMenuButtons
    {
        private static void Postfix(PauseMenuController __instance)
        {
            if (!SessionMenu.InSession)
            {
                return;
            }
            __instance.loadSaveButton.ToggleInteractable(false);
            __instance.tutorialsButton.ToggleInteractable(false);
            __instance.tutorialHighlight.SetActive(false);
            if (GuestMode.Active)
            {
                __instance.hackySaveButton.ToggleInteractable(false);
            }
        }
    }

    [HarmonyPatch(typeof(PauseMenuController), "OnLoadGameClicked")]
    internal static class SessionNoLoad
    {
        private static bool Prefix()
        {
            if (!SessionMenu.InSession)
            {
                return true;
            }
            SessionMenu.Refused("Loading a save");
            return false;
        }
    }

    [HarmonyPatch(typeof(PauseMenuController), "OnLoadSaveClicked")]
    internal static class SessionNoLoadMenu
    {
        /// <summary><c>CachePanels</c> calls it with null when the menu is set up; that must still run.</summary>
        private static bool Prefix(IClickable __0) => __0 == null || !SessionMenu.InSession;
    }

    [HarmonyPatch(typeof(PauseMenuController), "OnTutorialsClicked")]
    internal static class SessionNoTutorials
    {
        private static bool Prefix(IClickable __0) => __0 == null || !SessionMenu.InSession;
    }

    /// <summary>A guest has nothing to save: no "save before leaving?" question, no save on quit.</summary>
    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.HasUnsavedProgress), MethodType.Getter)]
    internal static class GuestNothingUnsaved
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

    /// <summary>
    /// The shared world cannot stop for one player: during a session the game's pause requests
    /// (the pause menu, other menus) leave time running, so the session keeps ticking with
    /// physics for everyone. The menus still open.
    /// </summary>
    [HarmonyPatch(typeof(AppUtil), nameof(AppUtil.RequestPause))]
    internal static class SessionNoPause
    {
        private static void Prefix(ref bool paused)
        {
            // Only while others share the world: a guest left alone in the host's world (still in
            // guest mode, so Load stays off) may pause it.
            if (paused && SessionMenu.Live)
            {
                paused = false;
            }
        }
    }
}
