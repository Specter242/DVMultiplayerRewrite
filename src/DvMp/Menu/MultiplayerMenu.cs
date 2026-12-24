using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.Linq;
using DvMp.Core.Session;
using DV.UI;
using DV.UIFramework;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DvMp.Menu
{
    internal sealed class HostGridView : AGridView<HostEntry>
    {
    }

    /// <summary>A row of the Multiplayer list, on a copy of the game's save row.</summary>
    internal sealed class HostViewElement : AViewElement<HostEntry>
    {
        public TextMeshProUGUI nameText;
        public TextMeshProUGUI dateText;
        public TextMeshProUGUI timeText;
        public GameObject icon;

        public HostEntry Data { get; private set; }

        public override void SetData(HostEntry data, AGridView<HostEntry> parentView)
        {
            Data = data;
            if (nameText != null)
            {
                nameText.text = data.Name;
            }
            if (dateText != null)
            {
                dateText.text = data.Friend ? "Steam friend" : data.LastJoined?.ToString("d MMM") ?? "";
            }
            if (timeText != null)
            {
                timeText.text = data.Friend ? "" : data.LastJoined?.ToString("HH:mm") ?? "";
            }
            if (icon != null)
            {
                icon.SetActive(false);
            }
        }
    }

    internal sealed class MultiplayerPane : MonoBehaviour
    {
        public UIMenuController menus;
        public MainMenuController mainMenu;
        public HostGridView grid;
        public TextMeshProUGUI title;
        public TextMeshProUGUI subtitle;
        public TextMeshProUGUI details;
        public Button join;
        public Button byAddress;
        public Button host;
        public Button back;

        private readonly ObservableCollection<HostEntry> model = new ObservableCollection<HostEntry>();

        public static MultiplayerPane Current { get; private set; }

        private void Awake()
        {
            Current = this;
            join.onClick.AddListener(OnJoin);
            byAddress.onClick.AddListener(OnByAddress);
            host.onClick.AddListener(OnHost);
            back.onClick.AddListener(() => menus.SwitchMenu(menus.defaultMenuIndex));
            grid.SelectedIndexChanged += _ => ShowSelected();
            grid.SetModel(model);
        }

        private void OnEnable()
        {
            Refresh();
        }

        private float nextRefresh;

        private void Update()
        {
            if (Time.realtimeSinceStartup >= nextRefresh)
            {
                Refresh();
            }
            var runner = Runner.Instance;
            bool idle = runner != null && runner.Idle;
            join.interactable = idle && Selected != null;
            byAddress.interactable = idle;
            host.interactable = idle;
        }

        public HostEntry Selected => grid.SelectedModelIndex >= 0 && grid.SelectedModelIndex < model.Count ? model[grid.SelectedModelIndex] : null;

        public int Count => model.Count;

        /// <summary>Lists friends' games and recent hosts again (every few seconds while open), keeping the selection.</summary>
        public void Refresh()
        {
            nextRefresh = Time.realtimeSinceStartup + 5;
            var runner = Runner.Instance;
            var friends = runner != null && !runner.InTest ? SteamPresence.FriendsPlaying() : new System.Collections.Generic.List<HostEntry>();
            var recent = RecentHosts.Load().Where(r => friends.All(f => f.Address != r.Address)).ToList();
            var now = friends.Concat(recent).ToList();
            string selected = Selected?.Address;
            if (!now.Select(e => e.Address + "\t" + e.Name + "\t" + e.Detail).SequenceEqual(model.Select(e => e.Address + "\t" + e.Name + "\t" + e.Detail)))
            {
                model.Clear();
                foreach (var e in now)
                {
                    model.Add(e);
                }
                if (model.Count > 0)
                {
                    int keep = now.FindIndex(e => e.Address == selected);
                    grid.SetSelected(Math.Max(0, keep));
                }
            }
            subtitle.text = SteamTransport.Available
                ? $"{friends.Count} friend game{(friends.Count == 1 ? "" : "s")} on Steam, {recent.Count} recent"
                : $"{SteamTransport.Unavailable}: join by address";
            ShowSelected();
        }

        private void ShowSelected()
        {
            var e = Selected;
            string text;
            if (e != null)
            {
                text = $"<b>{e.Name}</b>\n{e.Detail}\n\n{(Endpoint.Parse(e.Address)?.OverSteam == true ? "Over Steam" : "Address " + e.Address)}";
            }
            else
            {
                text = "No friends are hosting right now.\n\nJoin a friend's game here once they host: they open a save, press Host and choose Steam. "
                    + "Or use Join by address with a host's Steam ID or address.";
            }
            string notice = Runner.Instance?.LastNotice;
            if (!string.IsNullOrEmpty(notice))
            {
                text += "\n\n<i>" + notice + "</i>";
            }
            details.text = text;
        }

        private void OnJoin()
        {
            var e = Selected;
            if (e != null)
            {
                MultiplayerMenu.Join(Endpoint.Parse(e.Address), e.Name);
            }
        }

        private void OnByAddress()
        {
            MenuKit.Input("Host's Steam ID (17 digits), or address and port such as 192.168.1.20:7777", MultiplayerMenu.LastAddress, text =>
            {
                var endpoint = Endpoint.Parse(text);
                if (endpoint == null)
                {
                    MenuKit.Message("That is neither a Steam ID (17 digits) nor an address such as 192.168.1.20:7777.");
                    return;
                }
                MultiplayerMenu.LastAddress = text;
                // The popup that took the text closes after this returns: the join's own opens next frame.
                Runner.Instance.StartCoroutine(NextFrame(() => MultiplayerMenu.Join(endpoint, endpoint.Label)));
            });
        }

        private static IEnumerator NextFrame(Action then)
        {
            yield return null;
            then();
        }

        /// <summary>Hosting starts from a save: the launcher (Continue, or Sessions) has the Host button.</summary>
        private void OnHost()
        {
            var to = mainMenu.continueButton.gameObject.activeInHierarchy ? mainMenu.continueButton : mainMenu.sessionsButton;
            MenuKit.Click(to);
        }

        public void ShowNotice() => ShowSelected();
    }

    internal static class MultiplayerMenu
    {
        public static string LastAddress = "";

        /// <summary>A Steam "Join Game" that came while in a world: started at the next main menu.</summary>
        private static (ulong host, string name)? steamJoin;

        private static ReconnectOffer reconnect;
        private static Popup reconnectPopup;

        // An older coroutine must not join after a later choice, even if that choice failed.
        private static int joinGeneration;

        internal static void CancelDeferredJoin()
        {
            joinGeneration++;
            steamJoin = null;
            reconnect = null;
            var previous = reconnectPopup;
            reconnectPopup = null;
            MenuKit.Close(previous);
        }

        internal static void RememberDisconnect(Endpoint host, string name, bool joined, ClientSession client)
        {
            reconnect = ReconnectOffer.AfterDisconnect(host.Address, name, client.PlayerKey, joined, client.State);
        }

        private static bool commandLineChecked;

        private static Popup progress;

        /// <summary>Joins from the main menu with the game's progress popup; a failure shows why.</summary>
        public static void Join(Endpoint endpoint, string name)
        {
            var runner = Runner.Instance;
            if (endpoint == null || runner == null)
            {
                return;
            }
            CancelDeferredJoin();
            if (endpoint.OverSteam && !SteamTransport.Available)
            {
                MenuKit.Message(SteamTransport.Unavailable + ": join by address instead.");
                return;
            }
            var (key, player) = Main.Identity(endpoint.OverSteam);
            if (!runner.StartJoin(endpoint, key, player, name))
            {
                MenuKit.Message(runner.LastNotice);
                return;
            }
            Popup shown = null;
            shown = progress = MenuKit.Progress($"Joining {name}\nConnecting…", () =>
            {
                // The menu unloading for the host's world closes it too: only a cancel while the save comes in counts.
                if (progress == shown)
                {
                    progress = null;
                    runner.CancelJoin();
                }
            });
            runner.StartCoroutine(Follow(runner, name));
        }

        private static IEnumerator Follow(Runner runner, string name)
        {
            void Ended(string notice)
            {
                var p = progress;
                progress = null;
                MenuKit.Close(p);
                if (notice != "Join cancelled.")
                {
                    MenuKit.Message(notice);
                }
                MultiplayerPane.Current?.ShowNotice();
            }
            runner.JoinEnded += Ended;
            try
            {
                while (progress != null && runner.DownloadProgress.HasValue)
                {
                    float p = runner.DownloadProgress.Value;
                    MenuKit.SetText(progress, p > 0
                        ? $"Joining {name}\nReceiving the world: {p * 100:0}%"
                        : $"Joining {name}\nConnecting…");
                    yield return null;
                }
            }
            finally
            {
                runner.JoinEnded -= Ended;
            }
            if (progress != null && Runner.InMainMenu)
            {
                // The save is in: the world loads now (the game's loading screen follows), and
                // the popup closing with the menu is no cancel.
                var p = progress;
                progress = null;
                MenuKit.SetText(p, $"Joining {name}\nLoading the world…");
                p.negativeButton?.gameObject.SetActive(false);
            }
        }

        /// <summary>Steam's "Join Game" on a friend (or an invite accepted) while the game runs.</summary>
        public static void SteamJoinRequested(ulong host, string name)
        {
            CancelDeferredJoin();
            var runner = Runner.Instance;
            if (runner.CanJoinFromMenu && runner.Idle)
            {
                runner.StartCoroutine(JoinSoon(runner, host, name, joinGeneration, false));
                return;
            }
            steamJoin = (host, name);
            runner.Notify($"Joining {name} through Steam: leave to the main menu and the join starts there.");
        }

        /// <summary>The main menu is up: a Steam join from the command line or from a world starts now.</summary>
        internal static void MainMenuReady()
        {
            var runner = Runner.Instance;
            if (runner == null || runner.InTest)
            {
                return;
            }
            SteamPresence.Listen(SteamJoinRequested);
            if (!commandLineChecked)
            {
                commandLineChecked = true;
                var id = SteamPresence.FromCommandLine();
                if (id.HasValue)
                {
                    steamJoin = (id.Value, new Steamworks.Friend(id.Value).Name);
                }
            }
            // An accepted invitation takes precedence over the game we just left.
            if (steamJoin.HasValue)
            {
                reconnect = null;
                var (host, name) = steamJoin.Value;
                steamJoin = null;
                runner.StartCoroutine(JoinSoon(runner, host, name, joinGeneration, true));
            }
            else if (reconnect != null)
            {
                runner.StartCoroutine(OfferReconnect(runner, reconnect, joinGeneration));
            }
        }

        private static IEnumerator OfferReconnect(Runner runner, ReconnectOffer offer, int generation)
        {
            // Let the old guest session unload and the profile and main menu finish loading.
            yield return new WaitForSecondsRealtime(2);
            // Content verification can outlast the normal menu settling timeout.
            float deadline = Time.realtimeSinceStartup + 30;
            while (offer == reconnect && generation == joinGeneration && Runner.InMainMenu)
            {
                if (!GameIdentity.CheckNewMods(runner))
                    deadline = Time.realtimeSinceStartup + 30;
                else if (runner.CanJoinFromMenu && !GuestMode.Active && runner.Idle && MenuKit.CanShow)
                    break;
                else if (Time.realtimeSinceStartup >= deadline)
                {
                    reconnect = null;
                    yield break;
                }
                yield return null;
            }
            if (offer != reconnect || generation != joinGeneration || !runner.CanJoinFromMenu)
                yield break;
            reconnect = null;
            var endpoint = Endpoint.Parse(offer.Address);
            if (endpoint == null || !offer.CanOffer(Main.Identity(endpoint.OverSteam).key))
                yield break;
            bool? accepted = null;
            var popup = reconnectPopup = MenuKit.Choice("Connection lost. Reconnect to " + offer.Name
                + "? This will load a fresh copy of the host's world.", "Reconnect", "Cancel", null,
                action => accepted = action == PopupClosedByAction.Positive);
            while (popup != null && popup == reconnectPopup && !accepted.HasValue && runner.CanJoinFromMenu && runner.Idle)
            {
                yield return null;
            }
            // Programmatic closure also reports Positive. Only accept a click on our own live offer.
            if (!ReferenceEquals(popup, reconnectPopup))
                yield break;
            reconnectPopup = null;
            // Allow the choice to close before opening the ordinary join progress popup.
            yield return null;
            if (accepted != true)
                yield break;
            while (generation == joinGeneration && runner.CanJoinFromMenu && runner.Idle && !GameIdentity.CheckNewMods(runner))
                yield return null;
            if (generation == joinGeneration && runner.CanJoinFromMenu && !GuestMode.Active && runner.Idle &&
                offer.Consume(true, Main.Identity(endpoint.OverSteam).key))
            {
                Join(endpoint, offer.Name);
            }
        }

        private static IEnumerator JoinSoon(Runner runner, ulong host, string name, int generation, bool settling)
        {
            if (settling)
                yield return new WaitForSecondsRealtime(2);
            while (generation == joinGeneration && Runner.InMainMenu)
            {
                if (runner.CanJoinFromMenu && !GuestMode.Active && runner.Idle && GameIdentity.CheckNewMods(runner))
                {
                    Join(Endpoint.Steam(host), name);
                    yield break;
                }
                yield return null;
            }
        }

        /// <summary>
        /// Builds the pane from a copy of the Load pane and the button from a copy of Sessions.
        /// Every step that does not find what it expects logs and gives up: the game's menu
        /// stays as it was, and the mod's panel still joins.
        /// </summary>
        internal static void Install(RightPaneController panes)
        {
            if (panes.transform.Find("PaneRight Multiplayer") != null)
            {
                return;
            }
            var mainMenu = UnityEngine.Object.FindObjectOfType<MainMenuController>();
            var load = panes.saveLoadController;
            if (mainMenu == null || load == null)
            {
                Main.Log.Warn("menu: no main menu or Load pane; the Multiplayer button is not added");
                return;
            }
            var source = load.gameObject;
            bool was = source.activeSelf;
            source.SetActive(false);
            var pane = UnityEngine.Object.Instantiate(source, source.transform.parent, false);
            source.SetActive(was);
            pane.name = "PaneRight Multiplayer";
            try
            {
                Build(pane, panes, mainMenu);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"menu: the Multiplayer pane was not built: {e}");
                UnityEngine.Object.Destroy(pane);
            }
        }

        private static Button TextButton(Button like, string name, string label)
        {
            var b = MenuKit.CloneButton(like, like.transform.parent, name, label);
            b.transform.SetSiblingIndex(0);
            b.transform.Find("[icon]")?.gameObject.SetActive(false);
            return b;
        }

        private static void Build(GameObject pane, RightPaneController panes, MainMenuController mainMenu)
        {
            var copy = pane.GetComponent<SaveLoadController>();
            var ui = pane.AddComponent<MultiplayerPane>();
            ui.menus = panes.menuController;
            ui.mainMenu = mainMenu;
            ui.title = copy.titleBar;
            ui.subtitle = copy.subtitle;
            ui.details = copy.saveInfoTMPro;
            ui.join = copy.loadButton;
            ui.back = copy.backButton;
            foreach (var b in new[] { ui.join, ui.back })
            {
                b.onClick = new Button.ButtonClickedEvent();
                b.gameObject.SetActive(true);
            }
            // Text buttons left of Back, in its row's layout (the save pane's own are icons).
            ui.host = TextButton(ui.back, "ButtonTextIcon DvMp Host", "Host a game");
            ui.byAddress = TextButton(ui.back, "ButtonTextIcon DvMp Address", "Join by address");
            foreach (var hidden in new Component[] { copy.deleteButton, copy.renameButton, copy.openFolderButton, copy.branchOutButton,
                copy.saveButton, copy.overwriteButton, copy.thumbnail })
            {
                if (hidden != null)
                {
                    hidden.gameObject.SetActive(false);
                }
            }
            foreach (var note in new[] { copy.hardcoreNote, copy.tutorialNote, copy.photoModeNote })
            {
                note?.SetActive(false);
            }
            MenuKit.Literal(ui.title, "Multiplayer");
            MenuKit.Literal(ui.subtitle, "");
            MenuKit.Literal(ui.details, "");
            MenuKit.Literal(ui.join, "Join");
            ui.details.textWrappingMode = TextWrappingModes.Normal;
            ui.details.overflowMode = TextOverflowModes.Overflow;

            // The list: the save grid's object with a grid of hosts on it, rows made from its save row.
            var saves = copy.gridView;
            var gridObject = saves.gameObject;
            var rowSource = saves.viewElementPrefab;
            var dummy = saves.dummyElementPrefab;
            UnityEngine.Object.DestroyImmediate(saves);
            for (int i = gridObject.transform.childCount - 1; i >= 0; i--)
            {
                UnityEngine.Object.DestroyImmediate(gridObject.transform.GetChild(i).gameObject);
            }
            var holder = new GameObject("[DvMp row prefab]");
            holder.SetActive(false);
            holder.transform.SetParent(pane.transform, false);
            var row = UnityEngine.Object.Instantiate(rowSource, holder.transform, false);
            row.name = "HostRow";
            var saveRow = row.GetComponent<SaveLoadViewElement>();
            var element = row.AddComponent<HostViewElement>();
            element.nameText = (TextMeshProUGUI)AccessTools.Field(typeof(SaveLoadViewElement), "saveName").GetValue(saveRow);
            element.dateText = (TextMeshProUGUI)AccessTools.Field(typeof(SaveLoadViewElement), "saveDate").GetValue(saveRow);
            element.timeText = (TextMeshProUGUI)AccessTools.Field(typeof(SaveLoadViewElement), "saveTime").GetValue(saveRow);
            element.icon = (GameObject)AccessTools.Field(typeof(SaveLoadViewElement), "autoSaveIcon").GetValue(saveRow);
            UnityEngine.Object.DestroyImmediate(saveRow);
            var grid = gridObject.AddComponent<HostGridView>();
            grid.viewElementPrefab = row;
            grid.dummyElementPrefab = null;
            grid.showDummyElement = false;
            ui.grid = grid;
            _ = dummy;

            UnityEngine.Object.DestroyImmediate(copy);
            foreach (var c in pane.GetComponents<MonoBehaviour>().Where(c => c != null && c.GetType().Name == "PlatformSpecificElements").ToList())
            {
                UnityEngine.Object.DestroyImmediate(c);
            }

            panes.menuController.controlledMenus.Add(pane.GetComponent<UIMenu>());
            int index = panes.menuController.controlledMenus.Count - 1;

            // The button: a copy of Sessions under it, opening the pane.
            var sessions = mainMenu.sessionsButton;
            bool was = sessions.gameObject.activeSelf;
            sessions.gameObject.SetActive(false);
            var button = UnityEngine.Object.Instantiate(sessions.gameObject, sessions.transform.parent, false);
            sessions.gameObject.SetActive(was);
            button.name = "ButtonSelectable Multiplayer";
            button.transform.SetSiblingIndex(sessions.transform.GetSiblingIndex() + 1);
            foreach (var c in button.GetComponentsInChildren<MonoBehaviour>(true).Where(c => c != null && c.GetType().Name == "UIElementTooltip").ToList())
            {
                UnityEngine.Object.DestroyImmediate(c);
            }
            MenuKit.Literal(button.transform, "Multiplayer");
            var requester = button.GetComponent<UIMenuRequester>();
            requester.targetMenuController = panes.menuController;
            requester.requestedMenuIndex = index;
            button.SetActive(true);
            pane.SetActive(false);
            Main.Log.Info($"menu: Multiplayer button and pane added (menu {index})");
        }
    }

    [HarmonyPatch(typeof(RightPaneController), "OnEnable")]
    internal static class MultiplayerMenuInstall
    {
        private static void Prefix(RightPaneController __instance)
        {
            try
            {
                MultiplayerMenu.Install(__instance);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"menu: {e}");
            }
            MultiplayerMenu.MainMenuReady();
        }
    }
}
