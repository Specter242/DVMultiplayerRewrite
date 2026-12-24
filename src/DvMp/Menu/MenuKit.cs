using System;
using System.Linq;
using DV.UI;
using DV.UIFramework;
using DV.Utils;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DvMp.Menu
{
    /// <summary>
    /// The game's own popups and notifications for the multiplayer menus: a message, a choice of
    /// up to three, a text field, a progress popup, and a short notice in the world. The popups
    /// are the game's prefabs (<see cref="PopupNotificationReferences"/>), so they look and behave
    /// as the game's do, in the main menu and in the pause menu alike.
    /// </summary>
    internal static class MenuKit
    {
        private static PopupNotificationReferences References()
        {
            // One per scene (main menu, world); found again after a scene change.
            if (references == null)
            {
                references = UnityEngine.Object.FindObjectOfType<PopupNotificationReferences>();
            }
            return references;
        }

        private static PopupNotificationReferences references;

        private static PopupManager Manager() => References()?.popupManager;

        public static bool CanShow => Manager() != null && Manager().CanShowPopup();

        private static Popup Show(Func<PopupNotificationReferences, Popup> prefab, PopupLocalizationKeys keys, PopupManager manager = null, Popup own = null)
        {
            var refs = manager != null && own != null ? null : References();
            manager = manager ?? refs?.popupManager;
            var chosen = own ?? (refs != null ? prefab(refs) : null);
            if (manager == null || chosen == null)
            {
                Main.Log.Warn("menu: no popup manager in this scene");
                return null;
            }
            if (!manager.CanShowPopup())
            {
                // One popup at a time: the one open (a join's progress) goes first.
                manager.CloseActivePopup();
            }
            return manager.ShowPopup(chosen, keys, null, keepLiteralData: true);
        }

        /// <summary>A message with one button.</summary>
        public static Popup Message(string text, Action closed = null)
        {
            var popup = Show(r => r.popupOk, new PopupLocalizationKeys { labelKey = text, positiveKey = "OK" });
            if (popup != null && closed != null)
            {
                popup.Closed += _ => closed();
            }
            return popup;
        }

        /// <summary>
        /// A question with two or three answers: <paramref name="first"/> (Positive),
        /// <paramref name="second"/> (Negative) and, when given, <paramref name="third"/>
        /// (Abortion, also Escape).
        /// </summary>
        public static Popup Choice(string text, string first, string second, string third, Action<PopupClosedByAction> chosen,
            PopupManager manager = null, Popup prefab = null)
        {
            var popup = third == null
                ? Show(r => r.popupYesNo, new PopupLocalizationKeys { labelKey = text, positiveKey = first, negativeKey = second }, manager, prefab)
                : Show(r => r.popup3Buttons, new PopupLocalizationKeys { labelKey = text, positiveKey = first, negativeKey = second, abortionKey = third }, manager, prefab);
            if (popup != null)
            {
                popup.Closed += r => chosen(r.closedBy);
            }
            return popup;
        }

        /// <summary>A text field: <paramref name="entered"/> gets the text on OK, nothing on Cancel.</summary>
        public static Popup Input(string text, string initial, Action<string> entered,
            PopupManager manager = null, Popup prefab = null)
        {
            var popup = Show(r => r.popupTextInput, new PopupLocalizationKeys { labelKey = text, positiveKey = "OK", negativeKey = "Cancel" }, manager, prefab);
            if (popup == null)
            {
                return null;
            }
            var field = popup.GetComponent<PopupTextInputFieldController>();
            if (field != null)
            {
                field.SetText(initial ?? "");
            }
            popup.Closed += r =>
            {
                if (r.closedBy == PopupClosedByAction.Positive && !string.IsNullOrWhiteSpace(r.data))
                {
                    entered(r.data.Trim());
                }
            };
            return popup;
        }

        /// <summary>A popup whose text the caller keeps current, with Cancel (Escape too).</summary>
        public static Popup Progress(string text, Action cancelled)
        {
            var popup = Show(r => r.popupWaitSpinner, new PopupLocalizationKeys { labelKey = text, negativeKey = "Cancel", positiveKey = "-" });
            if (popup != null)
            {
                popup.positiveButton?.gameObject.SetActive(false);
                popup.Closed += r =>
                {
                    if (r.closedBy != PopupClosedByAction.Positive)
                    {
                        cancelled?.Invoke();
                    }
                };
            }
            return popup;
        }

        public static void SetText(Popup popup, string text)
        {
            if (popup != null && popup.labelTMPro != null && popup.labelTMPro.text != text)
            {
                popup.labelTMPro.text = text;
            }
        }

        public static void Close(Popup popup)
        {
            if (popup != null)
            {
                // Closed by the program: Positive, so no handler takes it for a cancel.
                popup.RequestClose(PopupClosedByAction.Positive, null);
            }
        }

        /// <summary>A short notice in the world, as the game shows "Loading area" (no-op elsewhere).</summary>
        public static void Toast(string text, float seconds = 6)
        {
            try
            {
                var canvas = Runner.InWorld ? SingletonBehaviour<ACanvasController<CanvasController.ElementType>>.Instance : null;
                canvas?.NotificationManager?.ShowNotification(text, null, seconds, clearExisting: false, localize: false);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"notice not shown: {e.Message}");
            }
        }

        /// <summary>
        /// Text that stays as set: the game's localization components on a cloned element would
        /// put the original's words back.
        /// </summary>
        public static void Literal(Component root, string text)
        {
            if (root == null)
            {
                return;
            }
            foreach (var c in root.GetComponentsInChildren<MonoBehaviour>(true).Where(c => c != null && c.GetType().Name == "Localize").ToList())
            {
                UnityEngine.Object.DestroyImmediate(c);
            }
            var tmp = root as TMP_Text ?? root.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                tmp.text = text;
            }
        }

        /// <summary>A copy of a button with none of the original's listeners or tooltip.</summary>
        public static Button CloneButton(Button original, Transform parent, string name, string label)
        {
            bool was = original.gameObject.activeSelf;
            original.gameObject.SetActive(false);
            var go = UnityEngine.Object.Instantiate(original.gameObject, parent, false);
            original.gameObject.SetActive(was);
            go.name = name;
            var button = go.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            foreach (var c in go.GetComponentsInChildren<MonoBehaviour>(true).Where(c => c != null && c.GetType().Name == "UIElementTooltip").ToList())
            {
                UnityEngine.Object.DestroyImmediate(c);
            }
            Literal(button, label);
            go.SetActive(true);
            return button;
        }

        public static void Click(Button button)
        {
            button.onClick.Invoke();
            if (button is ButtonDV dv)
            {
                dv.Click();
            }
        }
    }
}
