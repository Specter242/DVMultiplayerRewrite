using System;
using DV.UI;
using DV.UIFramework;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace DvMp.Menu
{
    /// <summary>How a game is hosted, asked as the player hosts: over Steam, or on the direct port.</summary>
    internal static class HostChoice
    {
        public static string Text(bool steam) => steam
            ? "Host this game?\n\n<b>Steam</b>: friends join from their Multiplayer menu, or with Join Game in Steam.\n"
              + $"<b>Direct</b>: players join with your address and UDP port {Main.HostPort} (open it on your router for players outside your network)."
            : $"Host this game?\n\nPlayers join with your address and UDP port {Main.HostPort}"
              + (SteamTransport.Unavailable != null ? $" ({SteamTransport.Unavailable})." : ".");

        /// <summary>Asks, then gives the way chosen (nothing on Cancel).</summary>
        public static void Ask(Action<Runner.HostWay> chosen, PopupManager manager = null, Popup two = null, Popup three = null)
        {
            if (Main.StartupBlock is string reason)
            {
                Runner.Instance?.Notify(reason);
                if (manager == null)
                {
                    MenuKit.Message(reason);
                }
                return;
            }
            bool steam = SteamTransport.Available && !(Runner.Instance?.InTest ?? false);
            Action<PopupClosedByAction> answer = steam
                ? a =>
                {
                    if (a == PopupClosedByAction.Positive)
                    {
                        chosen(Runner.HostWay.Steam);
                    }
                    else if (a == PopupClosedByAction.Negative)
                    {
                        chosen(Runner.HostWay.Direct);
                    }
                }
                : a =>
                {
                    if (a == PopupClosedByAction.Positive)
                    {
                        chosen(Runner.HostWay.Direct);
                    }
                };
            if (steam)
            {
                MenuKit.Choice(Text(true), "Steam", "Direct", "Cancel", answer, manager, three);
            }
            else
            {
                MenuKit.Choice(Text(false), "Host", "Cancel", null, answer, manager, two);
            }
        }
    }

    /// <summary>Keeps a copied button as usable as the one it was copied from.</summary>
    internal sealed class FollowInteractable : MonoBehaviour
    {
        public Button source;

        private Button own;

        private void Awake() => own = GetComponent<Button>();

        private void Update()
        {
            if (source != null && own != null && own.interactable != source.interactable)
            {
                own.interactable = source.interactable;
            }
        }
    }

    /// <summary>
    /// Host beside Run in the game's launcher (the save or new game the player picked): asks how,
    /// starts the game as Run does, and hosts once the world is up.
    /// </summary>
    [HarmonyPatch(typeof(LauncherController), "OnEnable")]
    internal static class LauncherHostButton
    {
        public const string Name = "ButtonTextIcon Host";

        public static Button Current { get; private set; }

        private static void Postfix(LauncherController __instance)
        {
            try
            {
                var run = __instance.runButton;
                var existing = run.transform.parent.Find(Name);
                if (existing != null)
                {
                    Current = existing.GetComponent<Button>();
                    return;
                }
                var host = MenuKit.CloneButton(run, run.transform.parent, Name, "Host");
                var follow = host.gameObject.AddComponent<FollowInteractable>();
                follow.source = run;
                if (run.transform.parent.GetComponent<LayoutGroup>() != null)
                {
                    host.transform.SetSiblingIndex(run.transform.GetSiblingIndex());
                }
                else
                {
                    var rect = (RectTransform)host.transform;
                    rect.anchoredPosition = ((RectTransform)run.transform).anchoredPosition - new Vector2(rect.rect.width + 10, 0);
                }
                host.onClick.AddListener(() => HostChoice.Ask(way =>
                {
                    Runner.Instance.HostOnLoad(way);
                    run.onClick.Invoke();
                }));
                Current = host;
                Main.Log.Info("menu: Host button added to the launcher");
            }
            catch (Exception e)
            {
                Main.Log.Warn($"menu: no Host button in the launcher: {e}");
            }
        }
    }

    /// <summary>
    /// The pause menu's multiplayer button: Host for one's own world; Session for a connected
    /// player. Steam hosts can also open the invite overlay.
    /// </summary>
    [HarmonyPatch(typeof(PauseMenuController), "OnEnable")]
    internal static class PauseHostButton
    {
        public const string Name = "ButtonDV DvMp Host";

        public static Button Current { get; private set; }

        private static void Postfix(PauseMenuController __instance)
        {
            try
            {
                var button = __instance.settingsButton.transform.parent.Find(Name)?.GetComponent<Button>();
                if (button == null)
                {
                    button = MenuKit.CloneButton(__instance.settingsButton, __instance.settingsButton.transform.parent, Name, "Host");
                    button.transform.SetSiblingIndex(__instance.hackySaveButton.transform.GetSiblingIndex() + 1);
                    var menu = __instance;
                    button.onClick.AddListener(() => Clicked(menu));
                }
                Current = button;
                Refresh(button);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"menu: no Host button in the pause menu: {e}");
            }
        }

        private static void Refresh(Button button)
        {
            var runner = Runner.Instance;
            bool guest = GuestMode.Active || runner.Client != null;
            button.gameObject.SetActive(!guest || Api.DvMpApi.InSession);
            if (guest)
            {
                MenuKit.Literal(button, "Session");
                button.interactable = Api.DvMpApi.InSession;
                return;
            }
            if (runner.Host == null)
            {
                MenuKit.Literal(button, "Host multiplayer");
                button.interactable = runner.Idle;
            }
            else
            {
                MenuKit.Literal(button, runner.CanInviteOnSteam ? "Session / Invite" :
                    runner.HostingOverSteam ? "Session" : $"Session · Port {Main.HostPort}");
                button.interactable = true;
            }
        }

        private static void Clicked(PauseMenuController menu)
        {
            var runner = Runner.Instance;
            if (runner.CanInviteOnSteam)
            {
                var host = runner.Host;
                MenuKit.Choice("Multiplayer", "Session", "Invite friends", "Cancel", action =>
                {
                    if (runner.Host != host || !runner.CanInviteOnSteam) return;
                    if (action == PopupClosedByAction.Positive) SessionPanel.Open(menu);
                    else if (action == PopupClosedByAction.Negative) Steamworks.SteamFriends.OpenOverlay("friends");
                }, menu.popupManager, menu.yesNoCancelPopupPrefab);
                return;
            }
            if (runner.Host != null || runner.Client != null)
            {
                SessionPanel.Open(menu);
                return;
            }
            if (GuestMode.Active || !runner.Idle)
            {
                return;
            }
            HostChoice.Ask(way =>
            {
                runner.HostThisWorld(way);
                if (Current != null)
                {
                    Refresh(Current);
                }
            }, menu.popupManager, menu.yesNoPopupPrefab, menu.yesNoCancelPopupPrefab);
        }
    }
}
