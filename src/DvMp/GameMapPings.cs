using System;
using System.Collections.Generic;
using DvMp.Core.Session;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace DvMp
{
    /// <summary>One short-lived location per player. Keep absolute coordinates across origin shifts.</summary>
    internal sealed class GameMapPings
    {
        private readonly Dictionary<byte, (Vector3 point, double until)> pins = new();
        private readonly List<byte> expired = new();
        private LocalReplica local;
        private int revision;
        internal Vector3 Position(byte id) => pins[id].point;

        internal void Attach(LocalReplica session, Action<byte> announce, Action<string> refused)
        {
            Clear();
            local = session;
            MapPings.Listen(session, (sender, point, until) =>
            {
                if (local != session) return;
                pins[sender] = (new Vector3(point.X, point.Y, point.Z), until);
                revision++;
                announce(sender);
            }, reason => { if (local == session) refused(reason); });
            session.Players.Left += (id, _) =>
            {
                if (local == session && pins.Remove(id)) revision++;
            };
        }

        internal void Clear()
        {
            local = null;
            if (pins.Count == 0) return;
            pins.Clear();
            revision++;
        }

        internal void Tick()
        {
            if (pins.Count == 0) return;
            expired.Clear();
            foreach (var pair in pins)
                if (pair.Value.until <= local.HostTime) expired.Add(pair.Key);
            foreach (byte id in expired) pins.Remove(id);
            if (expired.Count > 0) revision++;
        }

        [HarmonyPatch(typeof(MapMarkersController), "OnEnable")]
        private static class OpenMap
        {
            internal static readonly Func<MapMarkersController, Vector3, bool, Vector3> Project =
                AccessTools.MethodDelegate<Func<MapMarkersController, Vector3, bool, Vector3>>(
                    AccessTools.Method(typeof(MapMarkersController), "GetMapPosition"));
            private static void Postfix(MapMarkersController __instance)
            {
                if (__instance.GetComponent<Overlay>() == null)
                    __instance.gameObject.AddComponent<Overlay>();
            }
        }

        // Use only the paper's typography. A marker prefab would also create a travel button.
        internal sealed class Overlay : MonoBehaviour
        {
            private readonly List<GameObject> labels = new();
            private int drawn = -1;

            private void OnDisable() => ClearLabels();

            private void ClearLabels()
            {
                foreach (var label in labels)
                {
                    if (label == null) continue;
                    label.SetActive(false);
                    Destroy(label);
                }
                labels.Clear();
                drawn = -1;
            }

            private void LateUpdate()
            {
                var state = Runner.Instance?.MapPins;
                if (state == null || drawn == state.revision) return;
                ClearLabels();
                drawn = state.revision;
                if (state.pins.Count == 0) return;
                var names = transform.Find("MapPaper/Names");
                if (names == null) return;
                if (!names.gameObject.activeInHierarchy)
                {
                    drawn = -1;
                    return;
                }
                var sample = names.Find("MF")?.GetComponent<TMP_Text>() ?? names.GetComponentInChildren<TMP_Text>();
                if (sample == null) return;
                var map = GetComponent<MapMarkersController>();
                foreach (var pin in state.pins)
                {
                    Vector3 at = OpenMap.Project(map, pin.Value.point, true);
                    var point = names.InverseTransformPoint(transform.TransformPoint(at));
                    var root = new GameObject($"DvMp ping {pin.Key}", typeof(RectTransform)) { layer = sample.gameObject.layer };
                    labels.Add(root);
                    root.transform.SetParent(names, false);
                    root.transform.localPosition = point;
                    root.transform.localRotation = sample.transform.localRotation;
                    root.transform.localScale = sample.transform.localScale;
                    var text = root.AddComponent<TextMeshPro>();
                    text.font = sample.font;
                    text.fontSharedMaterial = sample.fontSharedMaterial;
                    text.fontSize = sample.fontSize;
                    text.fontStyle = sample.fontStyle;
                    text.color = new Color32(255, 190, 72, 255);
                    text.alignment = TextAlignmentOptions.Center;
                    text.overflowMode = TextOverflowModes.Overflow;
                    text.textWrappingMode = TextWrappingModes.NoWrap;
                    text.text = $"+ #{pin.Key}";
                    text.ForceMeshUpdate();
                    // Anchor the cross itself, not the centre of the entire caption.
                    if (text.textInfo.characterCount == 0) continue;
                    var cross = text.textInfo.characterInfo[0];
                    root.transform.position -= root.transform.TransformVector((cross.bottomLeft + cross.topRight) * 0.5f);
                }
            }
        }
    }
}
