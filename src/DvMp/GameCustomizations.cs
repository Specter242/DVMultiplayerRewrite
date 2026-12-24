using System;
using System.Collections.Generic;
using System.Linq;
using DV.Customization;
using DV.Customization.Gadgets;
using DV.JObjectExtstensions;
using DvMp.Core.Session;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DvMp
{
    public sealed class GameCustomizations : ICustomizationWorld, IDisposable
    {
        private static GameCustomizations active;

        /// <summary>Holes within this of each other (m) are the same hole.</summary>
        private const float SameHole = 0.002f;

        private readonly HashSet<Customization> changed = new HashSet<Customization>();
        private readonly Func<int> playerId;
        private bool applying;

        /// <param name="playerId">This machine's player ID: the UIDs it gives new gadgets are its own.</param>
        public GameCustomizations(Func<int> playerId)
        {
            this.playerId = playerId;
            active = this;
        }

        public event Action<string, string> LocalChanged;

        private static IEnumerable<Customization> Statics()
        {
            foreach (var key in new[] { ":global:", ":storage:", ":player_house:", ":paint_station:" })
            {
                var c = Customization.GetFromIdentificationKey(key);
                if (c != null)
                {
                    yield return c;
                }
            }
        }

        public IEnumerable<(string key, string data)> All()
        {
            var list = new List<(string, string)>();
            var cars = UnityEngine.Object.FindObjectsOfType<TrainCarCustomization>();
            foreach (var c in Statics().Concat(cars))
            {
                if (c != null && c.HoleCount > 0)
                {
                    list.Add((c.GetIdentificationKey(), DataOf(c)));
                }
            }
            return list;
        }

        private static string DataOf(Customization c) => c.Serialize().ToString(Formatting.None);

        private static string Mm(Vector3 v) => $"{v.x:0.000} {v.y:0.000} {v.z:0.000}";

        public static JObject Snapshot()
        {
            var result = new JObject();
            foreach (var c in Statics().Concat(UnityEngine.Object.FindObjectsOfType<TrainCarCustomization>()))
            {
                if (c == null || c.Customizers == null || (c.HoleCount == 0 && c.Customizers.Count == 0))
                {
                    continue;
                }
                var gadgets = new List<string>();
                foreach (var g in c.Customizers.OfType<GadgetBase>())
                {
                    var item = g.GadgetItem != null ? g.GadgetItem.Item : null;
                    var links = new List<GadgetWiringModule.WireLinkPort>();
                    foreach (var port in g.WireLinkPorts)
                    {
                        port.GetLinks(links);
                    }
                    gadgets.Add($"item {(item != null && item.GetComponent<NetItem>() is NetItem n ? n.Id : 0)} {item?.InventorySpecs.ItemPrefabName} uid {g.UID} at {Mm(g.transform.localPosition)} "
                        + $"wired [{string.Join(",", links.Select(l => l.owner.UID).OrderBy(u => u))}]"
                        + (g is DV.Customization.Gadgets.Implementations.GadgetSwitch sw ? $" value {sw.RawOutputValue:0.00}" : ""));
                }
                result[c.GetIdentificationKey()] = new JObject
                {
                    ["holes"] = new JArray(c.Holes.Where(h => h != null).Select(h => Mm(h.transform.localPosition)).OrderBy(x => x, StringComparer.Ordinal)),
                    ["gadgets"] = new JArray(gadgets.OrderBy(x => x, StringComparer.Ordinal)),
                };
            }
            return result;
        }

        public bool Apply(string key, string data)
        {
            if (!Customization.TryGetFromIdentificationKey(key, out var c))
            {
                return false;
            }
            JObject json;
            try
            {
                json = JObject.Parse(data);
            }
            catch (JsonException e)
            {
                Main.Log.Warn($"customization {key}: data not read ({e.Message})");
                return true;
            }
            applying = true;
            try
            {
                var keep = new HashSet<Collider>();
                foreach (var hole in json.GetJObjectArray("holes") ?? Array.Empty<JObject>())
                {
                    var pos = hole.GetVector3("pos");
                    var dir = hole.GetVector3("dir");
                    if (!pos.HasValue || !dir.HasValue || dir.Value.sqrMagnitude < 1e-6f)
                    {
                        continue;
                    }
                    var have = c.Holes.FirstOrDefault(h => h != null && !keep.Contains(h) && (h.transform.localPosition - pos.Value).sqrMagnitude < SameHole * SameHole);
                    if (have == null)
                    {
                        have = c.AddHole(pos.Value, dir.Value);
                    }
                    else if (Vector3.Angle(have.transform.localRotation * Vector3.forward, dir.Value) > 0.5f)
                    {
                        c.MoveHole(have, pos.Value, dir.Value);
                    }
                    keep.Add(have);
                }
                foreach (var extra in c.Holes.Where(h => !keep.Contains(h)).ToList())
                {
                    c.RemoveHole(extra);
                }
            }
            finally
            {
                applying = false;
            }
            changed.Remove(c);
            return true;
        }

        /// <summary>Once a frame: this frame's local changes are reported.</summary>
        public void Tick()
        {
            if (changed.Count == 0)
            {
                return;
            }
            foreach (var c in changed.ToList())
            {
                if (c != null)
                {
                    LocalChanged?.Invoke(c.GetIdentificationKey(), DataOf(c));
                }
            }
            changed.Clear();
        }

        private static void Changed(Customization c)
        {
            if (active != null && !active.applying && c != null)
            {
                active.changed.Add(c);
            }
        }

        public void Dispose()
        {
            if (active == this)
            {
                active = null;
            }
            changed.Clear();
        }

        /// <summary>
        /// Gadget UIDs (what wires and mounts refer to) come from one counter per machine. In a
        /// session each machine takes them from its own residue class: the next multiple of
        /// <see cref="UidStride"/> above the counter, plus its player ID. Two players mounting at
        /// once never give the same UID; a loaded UID still raises the counter as in the game.
        /// </summary>
        public const int UidStride = 64;

        [HarmonyPatch(typeof(TrainCarCustomization.TrainCarCustomizerBase), "AssignNewUID")]
        private static class UidsNeverCollide
        {
            private static readonly AccessTools.FieldRef<int> Counter =
                AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(typeof(TrainCarCustomization.TrainCarCustomizerBase), "uidCounter"));

            private static readonly System.Reflection.MethodInfo SetUid =
                AccessTools.PropertySetter(typeof(TrainCarCustomization.TrainCarCustomizerBase), nameof(TrainCarCustomization.TrainCarCustomizerBase.UID)) ?? throw new MissingMethodException("TrainCarCustomization.TrainCarCustomizerBase.UID");

            private static bool Prefix(TrainCarCustomization.TrainCarCustomizerBase __instance)
            {
                var self = active;
                if (self == null)
                {
                    return true;
                }
                int slot = ((self.playerId() % UidStride) + UidStride) % UidStride;
                int uid = (Counter() / UidStride + 1) * UidStride + slot;
                SetUid.Invoke(__instance, new object[] { uid });
                Counter() = uid;
                return false;
            }
        }

        /// <summary>
        /// Whether a gadget on a car may act on it here: off a car, outside a session, or on a car
        /// this machine simulates. A follower's copy shows the owner's train, whose own gadgets act.
        /// </summary>
        internal static bool ActsHere(GadgetBase gadget)
        {
            var world = active != null ? Runner.Instance?.World : null;
            var car = gadget != null ? gadget.TrainCar : null;
            if (world == null || car == null || !world.TryGetId(car, out var id))
            {
                return true;
            }
            return world.IsSimulated(id);
        }

        [HarmonyPatch]
        private static class TrainGadgetsActOnTheOwner
        {
            private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(DV.Customization.Gadgets.Implementations.GadgetATS), "Update");
                yield return AccessTools.Method(typeof(DV.Customization.Gadgets.Implementations.GadgetAntiSlip), "Update");
                yield return AccessTools.Method(typeof(DV.Customization.Gadgets.Implementations.GadgetAmpLimiter), "Update");
                yield return AccessTools.Method(typeof(DV.Customization.Gadgets.Implementations.GadgetRoadrunner), "Update");
                yield return AccessTools.Method(typeof(DV.Customization.Gadgets.Implementations.GadgetOverheatProtection), "OnThrottleUpdated");
                yield return AccessTools.Method(typeof(DV.Customization.Gadgets.Implementations.GadgetOverheatProtection), "OnDynBrakeUpdated");
            }

            private static bool Prefix(GadgetBase __instance) => ActsHere(__instance);
        }

        /// <summary>Every change to a customization's holes (drilling, filling, the game's own loads).</summary>
        [HarmonyPatch]
        private static class HolesReportChanges
        {
            private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Customization), nameof(Customization.AddHole));
                yield return AccessTools.Method(typeof(Customization), nameof(Customization.RemoveHole));
                yield return AccessTools.Method(typeof(Customization), nameof(Customization.MoveHole));
                yield return AccessTools.Method(typeof(Customization), nameof(Customization.ClearHoles));
            }

            private static void Postfix(Customization __instance) => Changed(__instance);
        }
    }
}
