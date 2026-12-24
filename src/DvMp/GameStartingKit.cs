using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DV.CabControls;
using DV.InventorySystem;
using DV.Items;
using DV.Utils;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    internal static class GameStartingKit
    {
        /// <summary>Time for the host's kept inventory to arrive before the whole kit is given.</summary>
        private const float FallbackSeconds = 15f;

        /// <summary>After the give-back has put the kept items in the pockets (it waits <see cref="GameItems.SetUpTime"/>).</summary>
        private const float AfterGiveBackSeconds = 2f;

        /// <summary>The kit the safeguard would have made at this join, until it is given or settled.</summary>
        private static List<StorageItemData> withheld;

        /// <summary>The whole starting kit, mods' gifts included: what a new player gets, whatever the host's world has.</summary>
        private static List<StorageItemData> whole = new List<StorageItemData>();

        /// <summary>The kit items mods added, given once a player.</summary>
        private static HashSet<string> gifts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static IReadOnlyList<string> KitNames => whole.Select(d => d.itemPrefabName).ToList();
        internal static IReadOnlyCollection<string> GiftNames => gifts;

        private static bool capturing;
        private static List<string> stockKit, fullKit;

        private static List<string> Names(List<StartingItems.StartingItem> kit) =>
            (kit ?? new List<StartingItems.StartingItem>()).Where(i => i.item != null && !string.IsNullOrEmpty(i.ItemPrefabName)).Select(i => i.ItemPrefabName).ToList();

        internal static void Install()
        {
            Api.DvMpApi.SessionStarted += OnSessionStarted;
        }

        [HarmonyPatch(typeof(StartingItemsController), "StartingItemsSafeguard")]
        private static class SafeguardMakesNoKitWhileJoining
        {
            private static void Prefix(ref List<StorageItemData> itemsInventory)
            {
                withheld = null;
                if (!Api.DvMpApi.IsJoining)
                {
                    return;
                }
                capturing = true;
                stockKit = fullKit = null;
                withheld = new List<StorageItemData>();
                itemsInventory = withheld;
            }

            private static void Postfix()
            {
                if (withheld == null)
                {
                    return;
                }
                // The safeguard leaves out kit items the host's world already has (the host's own).
                whole = new List<StorageItemData>(withheld);
                foreach (var g in (fullKit ?? new List<string>()).GroupBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    for (int n = withheld.Count(d => Same(d.itemPrefabName, g.Key)); n < g.Count(); n++)
                    {
                        whole.Add(new StorageItemData(g.Key, Vector3.zero, Quaternion.identity, belongsToPlayer: true));
                    }
                }
                gifts = new HashSet<string>((fullKit ?? new List<string>()).Except(stockKit ?? new List<string>(), StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                Main.Log.Info($"joining: the game's new starting kit held back ({Describe(withheld.Select(d => d.itemPrefabName))}); whole kit: {Describe(whole.Select(d => d.itemPrefabName))}; mods' gifts: {(gifts.Count == 0 ? "none" : Describe(gifts))}");
            }

            private static Exception Finalizer(Exception __exception)
            {
                capturing = false;
                return __exception;
            }
        }

        /// <summary>The kit before mods' postfixes: the game's own.</summary>
        [HarmonyPatch(typeof(StartingItemsController), "GetStartingItemsPrefabs")]
        private static class StockKitSeen
        {
            [HarmonyPriority(Priority.First)]
            private static void Postfix(List<StartingItems.StartingItem> __result)
            {
                if (capturing)
                {
                    stockKit = Names(__result);
                }
            }
        }

        /// <summary>The kit after mods' postfixes: with their gifts.</summary>
        [HarmonyPatch(typeof(StartingItemsController), "GetStartingItemsPrefabs")]
        private static class FullKitSeen
        {
            [HarmonyPriority(Priority.Last)]
            private static void Postfix(List<StartingItems.StartingItem> __result)
            {
                if (capturing)
                {
                    fullKit = Names(__result);
                }
            }
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The host's kept inventory, before it is made: the kit items still missing come after.
        /// <paramref name="had"/>: the prefabs this player has had in their inventory.
        /// <paramref name="tidy"/>, for one an older build kept: extra kit items are left out and the
        /// host is told to forget them (<paramref name="forget"/>). In any other a second lantern is
        /// one the player bought or picked up, and theirs.
        /// </summary>
        internal static IReadOnlyList<StashedItem> Square(IReadOnlyList<StashedItem> stashed, IReadOnlyCollection<string> had, bool tidy, Action<string> forget)
        {
            var notInWorld = withheld;
            if (notInWorld == null || stashed == null)
            {
                return stashed;
            }
            withheld = null;
            var allowed = whole.GroupBy(d => d.itemPrefabName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var have = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var keep = new List<StashedItem>();
            var extra = new List<StashedItem>();
            // Those in a slot first: the copy where the player keeps it stays.
            foreach (var s in stashed.OrderBy(s => s.Slot < 0 ? 1 : 0))
            {
                if (s.Prefab != null && allowed.TryGetValue(s.Prefab, out int max))
                {
                    have.TryGetValue(s.Prefab, out int n);
                    if (tidy && n >= max)
                    {
                        extra.Add(s);
                        continue;
                    }
                    have[s.Prefab] = n + 1;
                }
                keep.Add(s);
            }
            if (extra.Count > 0)
            {
                foreach (var s in extra)
                {
                    forget(s.Key);
                }
                Main.Log.Info($"kept inventory: {extra.Count} extra kit items left out and forgotten by the host ({Describe(extra.Select(s => s.Prefab))})");
            }
            var hadOnce = new HashSet<string>(had ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var missing = new List<StorageItemData>();
            foreach (var d in whole)
            {
                string name = d.itemPrefabName;
                have.TryGetValue(name, out int n);
                if (n > 0)
                {
                    have[name] = n - 1;
                }
                else if (!hadOnce.Contains(name) || !gifts.Contains(name) && notInWorld.Contains(d))
                {
                    // Never theirs yet; or a stock item, which the game replaces once it is in no
                    // storage of the save (one they left in the world is still theirs to fetch).
                    missing.Add(d);
                }
            }
            Main.Log.Info($"kept inventory: {keep.Count} items given back; kit items still missing: {(missing.Count == 0 ? "none" : Describe(missing.Select(d => d.itemPrefabName)))}");
            if (missing.Count > 0)
            {
                Runner.Instance?.StartCoroutine(GiveKit(missing, AfterGiveBackSeconds));
            }
            return keep;
        }

        private static void OnSessionStarted()
        {
            if (Api.DvMpApi.IsGuest && withheld != null)
            {
                Runner.Instance?.StartCoroutine(Fallback(withheld, whole));
            }
        }

        private static IEnumerator Fallback(List<StorageItemData> held, List<StorageItemData> kit)
        {
            yield return new WaitForSecondsRealtime(FallbackSeconds);
            if (held != withheld || !Api.DvMpApi.IsGuest)
            {
                // The host gave back what it kept (and the kit was squared with it), or the session ended.
                yield break;
            }
            withheld = null;
            Main.Log.Info("the host kept no inventory for this player: the starting kit is given now");
            yield return GiveKit(kit, 0);
        }

        private static IEnumerator GiveKit(List<StorageItemData> kit, float delay)
        {
            // Runner survives menu changes. A delayed kit belongs to this client only,
            // even when a new connection has already reached the same map.
            var client = Runner.Instance?.Client;
            bool CurrentGuest() => client != null && Runner.Instance?.Client == client
                && (Api.DvMpApi.IsGuest || Api.DvMpApi.IsJoining);
            if (delay > 0)
            {
                yield return new WaitForSecondsRealtime(delay);
            }
            if (!CurrentGuest())
            {
                yield break;
            }
            var player = PlayerManager.PlayerTransform;
            if (player == null)
            {
                yield break;
            }
            var made = new List<(GameObject go, int slot)>();
            foreach (var data in kit)
            {
                var prefab = PrefabNamed(data.itemPrefabName);
                if (prefab == null)
                {
                    Main.Log.Warn($"starting item {data.itemPrefabName}: no prefab");
                    continue;
                }
                var go = UnityEngine.Object.Instantiate(prefab, player.position + Vector3.up * 50, Quaternion.identity);
                go.name = data.itemPrefabName;
                var spec = go.GetComponent<InventoryItemSpec>();
                var item = go.GetComponent<ItemBase>();
                if (spec == null || item == null)
                {
                    UnityEngine.Object.Destroy(go);
                    continue;
                }
                spec.BelongsToPlayer = true;
                if (item.ItemRigidbody != null)
                {
                    item.ItemRigidbody.isKinematic = true;
                }
                made.Add((go, data.inventorySlotIndex));
            }
            // As the kept inventory is given back: into the pockets once the items have set themselves up.
            yield return new WaitForSeconds(0.5f);
            if (!CurrentGuest() || player == null)
            {
                yield break;
            }
            var inventory = SingletonBehaviour<Inventory>.Instance;
            if (inventory == null)
            {
                yield break;
            }
            foreach (var (go, slot) in made)
            {
                if (go == null)
                {
                    continue;
                }
                int at = slot >= 0 ? inventory.AddItemToInventory(go, slot) : -1;
                if (at < 0)
                {
                    at = inventory.AddItemToInventory(go);
                }
                if (at < 0)
                {
                    var item = go.GetComponent<ItemBase>();
                    go.transform.position = PlayerManager.PlayerTransform.position + Vector3.up;
                    if (item.ItemRigidbody != null)
                    {
                        item.ItemRigidbody.isKinematic = false;
                    }
                    SingletonBehaviour<StorageController>.Instance.AddItemToWorldStorage(item);
                    Main.Log.Warn($"starting item {go.name} found no slot; left at the player's feet");
                }
                // Each item in the pockets is a request to the host, which takes 20 a second from a
                // player and refused the rest when the whole kit went at once (kit-items-4).
                yield return new WaitForSecondsRealtime(0.1f);
                if (!CurrentGuest() || player == null || inventory == null)
                {
                    yield break;
                }
            }
            var pockets = SingletonBehaviour<StorageController>.Instance.StorageInventory.GetStorageItemList()
                .Where(i => i != null).Select(i => i.GetComponent<InventoryItemSpec>()?.ItemPrefabName);
            Main.Log.Info($"starting kit: {made.Count} items given; pockets now: {Describe(pockets)}");
        }

        private static string Describe(IEnumerable<string> names) =>
            string.Join(", ", names.Where(n => n != null).GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));

        private static GameObject PrefabNamed(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            var specs = DV.Globals.G?.Items?.items;
            if (specs != null)
            {
                foreach (var spec in specs)
                {
                    if (spec != null && string.Equals(spec.ItemPrefabName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return spec.gameObject;
                    }
                }
            }
            return Resources.Load<GameObject>(name);
        }
    }
}
