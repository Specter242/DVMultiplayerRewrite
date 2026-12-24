using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DV.CabControls;
using DV.Customization;
using DV.Customization.Gadgets;
using DV.JObjectExtstensions;
using DV.InventorySystem;
using DV.ThingTypes;
using DV.Utils;
using DvMp.Core.Geometry;
using DvMp.Core.Session;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DvMp
{
    public sealed class NetItem : MonoBehaviour
    {
        public uint Id;
        public bool Simulated = true;

        /// <summary>
        /// The item's solid colliders this adapter made triggers while it follows
        /// (<see cref="GameItems.SetFollower"/>), or null: given back when it stops following.
        /// </summary>
        internal List<Collider> Triggered;

        /// <summary>This adapter took the item out of collisions while it follows.</summary>
        public bool CollisionsOff => Triggered != null;
        internal bool Hooked;
        internal bool HasTarget;

        /// <summary>State waiting until the item has set itself up (the lantern's knob comes a few frames after spawning).</summary>
        internal string PendingState;
        internal float Born;

        /// <summary>While in the inventory (and when taken out): the host's entry for it.</summary>
        internal string StashKey;

        /// <summary>That entry as the host last heard it: slot, its lock, state.</summary>
        internal int StashSlot = -1;
        internal bool StashLocked;
        internal string StashState;

        internal string LostKey;

        /// <summary>
        /// Handed to this machine at rest where its scene or terrain is not loaded here: kept
        /// kinematic until it is, or it would fall through the ground (items-6).
        /// </summary>
        internal bool Frozen;

        /// <summary>Come to rest since a player here last grabbed it (or placed at rest): only then held in a car.</summary>
        internal bool Rested = true;

        /// <summary>When this player last let go of it (Time.time), or -1.</summary>
        internal float LetGoAt = -1;

        internal bool HeldInCar;
        internal TrainCar HeldIn;

        internal string LastState;

        /// <summary>Since when a mounted gadget's state waits for its customization (a car not here yet).</summary>
        internal float WaitingSince = -1;
        internal Transform TargetParent;
        internal Vector3 TargetPosition;
        internal Quaternion TargetRotation;
    }

    /// <summary>
    /// The player's world items (the game's <c>StorageWorld</c>) as networked items. Additions and
    /// removals are judged once a frame: equipping an item takes it out of the world list and puts
    /// it back in the same call.
    /// </summary>
    public sealed class GameItems : IItemWorld, IDisposable
    {
        private static GameItems active;

        private readonly GameWorld world;
        private readonly bool isHost;
        private readonly StorageBase storage;
        private readonly Dictionary<uint, ItemBase> byId = new Dictionary<uint, ItemBase>();
        private float nextThaw;
        private readonly Dictionary<int, ItemBase> handles = new Dictionary<int, ItemBase>();
        private readonly HashSet<ItemBase> added = new HashSet<ItemBase>();
        private readonly Dictionary<ItemBase, uint> removed = new Dictionary<ItemBase, uint>();
        private readonly HashSet<ItemBase> changedContainers = new HashSet<ItemBase>();
        private readonly HashSet<ItemBase> intoInventory = new HashSet<ItemBase>();
        private readonly HashSet<ItemBase> outOfInventory = new HashSet<ItemBase>();
        private readonly Dictionary<(int container, int slot), int> contentTokens = new Dictionary<(int, int), int>();
        private readonly StorageBase inventoryStorage;
        private readonly StorageBase containerStorage;
        private readonly StorageBase installedStorage;
        private readonly HashSet<ItemBase> unmounted = new HashSet<ItemBase>();
        private float nextGadgetCheck;
        private float nextPocketCheck;
        private int pocketTurn;
        private bool applying;

        /// <summary>How often mounted gadgets' states are compared with the last sent or applied (s).</summary>
        private const float GadgetCheckInterval = 0.5f;

        /// <summary>How often a guest's pockets are compared with what the host keeps (s), and the most entries sent each time (the host takes 20 requests a second).</summary>
        private const float PocketCheckInterval = 0.5f;
        private const int PocketReports = 4;

        /// <summary>A gadget item's state key naming the customization it is mounted on (the game's).</summary>
        private const string PlacedOnKey = "placedOn";

        private const string ContentsKey = "DvMpContents";

        /// <summary>The save's per-machine container name: never sent, each machine keeps its own.</summary>
        private const string ContainerIdKey = "ContainerId";

        /// <summary>A shovel's coal, [kg loaded, kg capacity], in its networked state, so every game shows it.</summary>
        private const string ShovelKey = "DvMpShovelCoal";

        private static readonly AccessTools.FieldRef<ShovelNonPhysicalCoal, float> ShovelLoaded = AccessTools.FieldRefAccess<ShovelNonPhysicalCoal, float>("_coalMassLoaded");
        private static readonly AccessTools.FieldRef<ShovelNonPhysicalCoal, float> ShovelCapacity = AccessTools.FieldRefAccess<ShovelNonPhysicalCoal, float>("_coalMassCapacity");
        private static readonly AccessTools.FieldRef<ShovelNonPhysicalCoal, GameObject[]> ShovelVisuals = AccessTools.FieldRefAccess<ShovelNonPhysicalCoal, GameObject[]>("loadedCoalVisuals");
        private static readonly Func<ShovelNonPhysicalCoal, bool> ShovelShow = AccessTools.MethodDelegate<Func<ShovelNonPhysicalCoal, bool>>(AccessTools.Method(typeof(ShovelNonPhysicalCoal), "UpdateLoadedCoal"));

        /// <summary>A guest takes no local item as new until the host's list replaced its own.</summary>
        private bool ready;

        public GameItems(GameWorld world, bool isHost)
        {
            this.world = world;
            this.isHost = isHost;
            ready = isHost;
            storage = SingletonBehaviour<StorageController>.Instance.StorageWorld;
            storage.ItemAdded += OnAdded;
            storage.ItemRemoved += OnRemoved;
            inventoryStorage = SingletonBehaviour<StorageController>.Instance.StorageInventory;
            containerStorage = SingletonBehaviour<StorageController>.Instance.StorageItemContainers;
            installedStorage = SingletonBehaviour<StorageController>.Instance.StorageInstalledGadgets;
            installedStorage.ItemRemoved += OnUnmounted;
            inventoryStorage.ItemAdded += OnIntoInventory;
            inventoryStorage.ItemRemoved += OnOutOfInventory;
            active = this;
            if (!SingletonBehaviour<StartingItemsController>.Instance.itemsLoaded)
            {
                Main.Log.Warn("items: the save's items are still loading");
            }
        }

        /// <summary>A session's items are networked on this machine.</summary>
        public static bool Active => active != null;

        public int Count => byId.Count;

        public JArray Snapshot()
        {
            var list = new JArray();
            foreach (var kv in byId.OrderBy(kv => kv.Key))
            {
                if (kv.Value == null)
                {
                    continue;
                }
                var p = PlaceOf(kv.Value);
                list.Add(new JObject
                {
                    ["id"] = kv.Key,
                    ["prefab"] = PrefabOf(kv.Value),
                    ["car"] = p.Car,
                    ["x"] = p.Position.X,
                    ["y"] = p.Position.Y,
                    ["z"] = p.Position.Z,
                    ["simulated"] = SimulatedHere(kv.Value),
                    // A follower item is out of collisions, so trains pass it (SetFollower).
                    ["collides"] = Collides(kv.Value),
                    ["snapped"] = kv.Value.IsSnapped,
                    ["mounted"] = installedStorage.ContainsItem(kv.Value),
                    ["contents"] = kv.Value.GetComponent<AItemContainer>() is AItemContainer c
                        ? string.Join(",", Enumerable.Range(0, c.Capacity).Select(i => c[i] != null && c[i].GetComponent<ItemBase>() is ItemBase content ? PrefabOf(content) : "-"))
                        : null,
                });
            }
            return list;
        }

        /// <summary>
        /// Whether the game may move this world item to this machine's lost and found: an item no
        /// session networks, or (on the host) a networked one it simulates with no other player
        /// within 200 m. A follower, and on a guest every networked item, stays where its owner has
        /// it; an item near a player stays in the world.
        /// </summary>
        internal static bool MaySweep(ItemBase item)
        {
            var n = active != null && item != null ? item.GetComponent<NetItem>() : null;
            if (n == null || n.Id == 0)
            {
                return true;
            }
            return HostMayMove(n, item.transform.position, RespawnOnDrop.STANDARD_ESSENTIAL_RESPAWN_DISTANCE);
        }

        /// <summary>
        /// The host's own free item with no other player within <paramref name="distance"/>: the
        /// host's game may take it out of the world (to lost and found, or back where it spawned).
        /// </summary>
        private static bool HostMayMove(NetItem n, Vector3 at, float distance)
        {
            var runner = Runner.Instance;
            if (!active.isHost || !n.Simulated || runner?.Players == null)
            {
                return false;
            }
            var limit = distance * distance;
            return runner.Players.AvatarEyes().All(eye => (eye - at).sqrMagnitude > limit);
        }

        public static bool SimulatedHere(Component item)
        {
            if (active == null || item == null)
            {
                return true;
            }
            var n = item.GetComponent<NetItem>();
            return n == null || n.Id == 0 || n.Simulated;
        }

        public bool TryGetItem(uint id, out ItemBase item) => byId.TryGetValue(id, out item) && item != null;

        public uint IdOf(ItemBase item)
        {
            var n = item != null ? item.GetComponent<NetItem>() : null;
            return n != null ? n.Id : 0;
        }

        private static string PrefabOf(ItemBase item) => item.GetComponent<InventoryItemSpec>()?.ItemPrefabName;

        private static string StateOf(ItemBase item)
        {
            try
            {
                return StateJson(item)?.ToString(Formatting.None);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"item {item.name}: state not read ({e.GetBaseException().Message})");
                return null;
            }
        }

        private ItemPlace PlaceOf(ItemBase item)
        {
            var t = item.transform;
            var car = TrainCar.Resolve(item.gameObject);
            if (car != null && car.interior != null && world.TryGetId(car, out var carId))
            {
                var local = car.interior.InverseTransformPoint(t.position);
                var rot = Quaternion.Inverse(car.interior.rotation) * t.rotation;
                return new ItemPlace { Car = carId, Position = new Vec3(local.x, local.y, local.z), Rotation = new Quat(rot.x, rot.y, rot.z, rot.w) };
            }
            var abs = GameWorld.Absolute(t.position);
            var r = t.rotation;
            return new ItemPlace { Position = new Vec3(abs.x, abs.y, abs.z), Rotation = new Quat(r.x, r.y, r.z, r.w) };
        }

        private ItemInfo Describe(ItemBase item) => new ItemInfo { Prefab = PrefabOf(item), State = StateOf(item), Place = PlaceOf(item) };

        public IEnumerable<(int handle, ItemInfo item)> Existing()
        {
            var list = new List<(int, ItemInfo)>();
            foreach (var item in storage.GetStorageItemList().Concat(installedStorage.GetStorageItemList()).ToList())
            {
                if (item == null || string.IsNullOrEmpty(PrefabOf(item)))
                {
                    continue;
                }
                int h = item.GetInstanceID();
                handles[h] = item;
                list.Add((h, Describe(item)));
            }
            return list;
        }

        public void Bind(int handle, uint id)
        {
            if (handles.TryGetValue(handle, out var item))
            {
                handles.Remove(handle);
                if (item != null)
                {
                    Tag(item, id, simulated: true);
                    if (installedStorage.ContainsItem(item))
                    {
                        item.GetComponent<NetItem>().LastState = StateOf(item);
                    }
                }
            }
        }

        private void Tag(ItemBase item, uint id, bool simulated)
        {
            var n = item.GetComponent<NetItem>() ?? item.gameObject.AddComponent<NetItem>();
            n.Id = id;
            n.Simulated = simulated;
            n.HasTarget = false;
            byId[id] = item;
            if (!n.Hooked)
            {
                n.Hooked = true;
                item.Grabbed += OnGrabbedControl;
                item.Ungrabbed += OnUngrabbedControl;
            }
        }

        private static ItemBase Outermost(ItemBase item)
        {
            for (int depth = 0; depth < 16 && item.InContainer != null && item.InContainer.GetComponent<ItemBase>() is ItemBase outer; depth++)
            {
                item = outer;
            }
            return item;
        }

        /// <summary>Any container's contents changed here (<see cref="ContainersReportChanges"/>).</summary>
        internal static void ContainerChanged(AItemContainer container)
        {
            var self = active;
            if (self != null && !self.applying && container != null && container.GetComponent<ItemBase>() is ItemBase item)
            {
                self.changedContainers.Add(item);
            }
        }

        private void OnIntoInventory(ItemBase item)
        {
            if (!applying && item != null)
            {
                intoInventory.Add(item);
            }
        }

        private void OnOutOfInventory(ItemBase item)
        {
            if (!applying && item != null)
            {
                outOfInventory.Add(item);
            }
        }

        public void ClearLocal()
        {
            applying = true;
            try
            {
                foreach (var item in storage.GetStorageItemList().ToList())
                {
                    if (item != null)
                    {
                        // The save's item in the host's hand comes back in this player's hand.
                        ReleaseFromHand(item, notify: false);
                        SingletonBehaviour<StorageController>.Instance.RemoveItemFromStorageItemList(storage, item);
                        EmptyContainer(item);
                        UnityEngine.Object.Destroy(item.gameObject);
                    }
                }
                // This save's mounted gadgets: the host's come as its items.
                foreach (var item in installedStorage.GetStorageItemList().ToList())
                {
                    if (item != null)
                    {
                        SingletonBehaviour<StorageController>.Instance.RemoveItemFromStorageItemList(installedStorage, item);
                        DropGadget(item);
                        UnityEngine.Object.Destroy(item.gameObject);
                    }
                }
                byId.Clear();
                handles.Clear();
                added.Clear();
                removed.Clear();
                ready = true;
                Main.Log.Info("items: this save's world items removed for the host's");
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>
        /// An item's prefab as the game finds one: its list of item specs, where mods add
        /// theirs (Realistic Firing's tablet), then the stock resources.
        /// </summary>
        private static GameObject PrefabNamed(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            var specs = DV.Globals.G?.Items?.items;
            if (specs != null)
            {
                foreach (var spec in specs)
                {
                    if (spec != null && string.Equals(spec.ItemPrefabName, name, StringComparison.OrdinalIgnoreCase))
                        return spec.gameObject;
                }
            }
            return Resources.Load<GameObject>(name);
        }

        /// <summary>
        /// A license booklet (or its sample) a mod added outside the item catalog, by its prefab
        /// name: PassengerJobs' passenger licenses are mock prefabs the game's license creator
        /// sets up (PJ patches it), as the game's own respawn of starting items does.
        /// </summary>
        private static GameObject CreateModLicense(string name, Vector3 at, Quaternion rotation)
        {
            var types = DV.Globals.G?.Types;
            if (types == null || string.IsNullOrEmpty(name))
                return null;
            foreach (var license in types.jobLicenses ?? new List<DV.ThingTypes.JobLicenseType_v2>())
            {
                if (license != null && license.licensePrefab != null && license.licensePrefab.name == name)
                    return DV.Booklets.BookletCreator_Licenses.CreateLicense(license, at, rotation, null, dontAddToStorage: true);
                if (license != null && license.licenseInfoPrefab != null && license.licenseInfoPrefab.name == name)
                    return DV.Booklets.BookletCreator_Licenses.CreateLicenseInfo(license, at, rotation, null, dontAddToStorage: true);
            }
            foreach (var license in types.generalLicenses ?? new List<DV.ThingTypes.GeneralLicenseType_v2>())
            {
                if (license != null && license.licensePrefab != null && license.licensePrefab.name == name)
                    return DV.Booklets.BookletCreator_Licenses.CreateLicense(license, at, rotation, null, dontAddToStorage: true);
                if (license != null && license.licenseInfoPrefab != null && license.licenseInfoPrefab.name == name)
                    return DV.Booklets.BookletCreator_Licenses.CreateLicenseInfo(license, at, rotation, null, dontAddToStorage: true);
            }
            return null;
        }

        /// <summary>An item made from its prefab name: its prefab, else a mod's license booklet; null if neither is here.</summary>
        private static GameObject Create(string name, Vector3? at, Quaternion rotation)
        {
            var prefab = PrefabNamed(name);
            if (prefab != null)
                return at.HasValue ? UnityEngine.Object.Instantiate(prefab, at.Value, rotation) : UnityEngine.Object.Instantiate(prefab);
            return CreateModLicense(name, at ?? Vector3.zero, rotation);
        }

        public void Spawn(ItemInfo info, bool simulate)
        {
            applying = true;
            try
            {
                var go = Create(info.Prefab, null, Quaternion.identity);
                if (go == null)
                {
                    Main.Log.Warn($"item {info.Id}: no prefab {info.Prefab} here");
                    return;
                }
                go.name = info.Prefab;
                var item = go.GetComponent<ItemBase>();
                var spec = go.GetComponent<InventoryItemSpec>();
                if (item == null || spec == null)
                {
                    UnityEngine.Object.Destroy(go);
                    Main.Log.Warn($"item {info.Id}: {info.Prefab} is not an item");
                    return;
                }
                spec.BelongsToPlayer = true;
                SingletonBehaviour<StorageController>.Instance.AddItemToWorldStorage(item);
                Tag(item, info.Id, simulate);
                item.GetComponent<NetItem>().Born = Time.time;
                Place(item, info.Place, snap: true);
                item.GetComponent<NetItem>().PendingState = info.State;
                SetFollower(item, !simulate);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"item {info.Id} ({info.Prefab}) not made: {e.GetBaseException().Message}");
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>
        /// A gadget item's gadget is its own object: unlinked from its customization (wires and
        /// all) and destroyed with the item.
        /// </summary>
        private static void DropGadget(ItemBase item)
        {
            var gadget = item != null && item.GetComponent<GadgetItem>() is GadgetItem gi ? gi.Gadget : null;
            if (gadget == null)
            {
                return;
            }
            if (gadget.IsLinked)
            {
                gadget.Unlink();
            }
            UnityEngine.Object.Destroy(gadget.gameObject);
        }

        /// <summary>This player changed the item's state: it is sent, and is the new baseline.</summary>
        private void Changed(ItemBase item, uint id)
        {
            if (item.GetComponent<NetItem>() is NetItem n)
            {
                n.LastState = StateOf(item);
            }
            LocalChanged?.Invoke(id);
        }

        private void OnUnmounted(ItemBase item)
        {
            if (!applying && item != null && item.GetComponent<NetItem>() is NetItem n && n.Id != 0)
            {
                unmounted.Add(item);
            }
        }

        public void Remove(uint id, bool stashed)
        {
            if (!byId.TryGetValue(id, out var item))
            {
                return;
            }
            byId.Remove(id);
            if (item == null)
            {
                return;
            }
            if (stashed && item.TryGetComponent<DV.Shops.ShopRestocker>(out var restocker))
            {
                // In a player's inventory, still out of the shop.
                restocker.restockOnItemDestroyed = false;
            }
            applying = true;
            try
            {
                SingletonBehaviour<StorageController>.Instance.RemoveItemFromStorageItemList(installedStorage.ContainsItem(item) ? installedStorage : storage, item);
                ReleaseFromHand(item, notify: false);
                // What it holds lives on with its owner (in the stash, or its lost and found).
                EmptyContainer(item);
                DropGadget(item);
                UnityEngine.Object.Destroy(item.gameObject);
            }
            finally
            {
                applying = false;
            }
        }

        public void Move(uint id, ItemPlace place)
        {
            if (TryGetItem(id, out var item))
            {
                Place(item, place, snap: false);
            }
        }

        /// <summary>Puts the item at a place: a follower glides there; <paramref name="snap"/> or a simulated item jumps.</summary>
        private void Place(ItemBase item, ItemPlace place, bool snap)
        {
            var n = item.GetComponent<NetItem>();
            Transform parent;
            Rigidbody carBody = null;
            Vector3 position;
            var rotation = new Quaternion(place.Rotation.X, place.Rotation.Y, place.Rotation.Z, place.Rotation.W);
            if (place.Car != 0 && world.TryGetCar(place.Car, out var car) && car != null && car.interior != null)
            {
                parent = car.interior;
                carBody = car.rb;
                position = new Vector3(place.Position.X, place.Position.Y, place.Position.Z);
            }
            else
            {
                parent = WorldMover.OriginShiftParent;
                var scene = new Vector3(place.Position.X, place.Position.Y, place.Position.Z) + WorldMover.currentMove;
                position = parent != null ? parent.InverseTransformPoint(scene) : scene;
                rotation = parent != null ? Quaternion.Inverse(parent.rotation) * rotation : rotation;
            }
            if (item.transform.parent != parent)
            {
                var reparenting = item.GetComponent<ItemReparentingBase>();
                if (reparenting != null)
                {
                    reparenting.ParentItemExternal(parent, carBody);
                }
                else
                {
                    item.transform.SetParent(parent, true);
                }
                snap = true;
            }
            if (n == null || snap || n.Simulated || !n.HasTarget)
            {
                item.transform.localPosition = position;
                item.transform.localRotation = rotation;
            }
            if (n != null)
            {
                n.TargetParent = parent;
                n.TargetPosition = position;
                n.TargetRotation = rotation;
                n.HasTarget = true;
            }
        }

        /// <summary>The item's save data, and for a container what it holds (recursively); never the per-machine container name.</summary>
        private static JObject StateJson(ItemBase item)
        {
            var data = item.GetComponent<ItemSaveData>()?.SaveItemData();
            var container = item.GetComponent<AItemContainer>();
            var shovel = item.GetComponent<ShovelNonPhysicalCoal>();
            if (data == null && container == null && shovel == null)
            {
                return null;
            }
            data = data ?? new JObject();
            data.Remove(ContainerIdKey);
            if (shovel != null)
            {
                data[ShovelKey] = new JArray(ShovelLoaded(shovel), ShovelCapacity(shovel));
            }
            if (container != null)
            {
                var contents = new JArray();
                for (int slot = 0; slot < container.Capacity; slot++)
                {
                    var content = container[slot] != null ? container[slot].GetComponent<ItemBase>() : null;
                    string prefab = content != null ? PrefabOf(content) : null;
                    if (!string.IsNullOrEmpty(prefab))
                    {
                        contents.Add(new JObject { ["slot"] = slot, ["prefab"] = prefab, ["state"] = StateJson(content) });
                    }
                }
                data[ContentsKey] = contents;
            }
            return data;
        }

        private void ApplyState(ItemBase item, string state)
        {
            if (string.IsNullOrEmpty(state) || item == null)
            {
                return;
            }
            JArray contents = null;
            var gadgetItem = item.GetComponent<GadgetItem>();
            try
            {
                var json = JObject.Parse(state);
                contents = json[ContentsKey] as JArray;
                json.Remove(ContentsKey);
                json.Remove(ContainerIdKey);
                var coal = json[ShovelKey] as JArray;
                json.Remove(ShovelKey);
                if (coal != null && !ApplyShovelCoal(item, coal))
                {
                    // Not set up yet (its coal models come in its first frame): again shortly.
                    item.GetComponent<NetItem>().PendingState = state;
                    return;
                }
                if (gadgetItem != null && gadgetItem.Gadget != null && !PrepareGadget(item, gadgetItem.Gadget, json))
                {
                    item.GetComponent<NetItem>().PendingState = state;
                    return;
                }
                var data = item.GetComponent<ItemSaveData>();
                if (data != null)
                {
                    data.LoadItemData(json);
                    data.PostLoadItemData();
                }
                if (item.GetComponent<JobBooklet>() is JobBooklet booklet && booklet.job == null)
                {
                    GameJobs.Bind(booklet);
                }
            }
            catch (Exception e)
            {
                Main.Log.Warn($"item {item.name}: state not applied ({e.GetBaseException()})");
            }
            if (contents != null && item.GetComponent<AItemContainer>() is AItemContainer container)
            {
                ApplyContents(container, contents);
            }
            if (gadgetItem != null)
            {
                Rebase(item, gadgetItem.Gadget);
            }
        }

        /// <summary>
        /// Shows the coal another game's player has on this shovel, as the game shows its own: the
        /// load and capacity, then the coal model for that fill. False until the shovel is set up.
        /// </summary>
        private static bool ApplyShovelCoal(ItemBase item, JArray coal)
        {
            var shovel = item.GetComponent<ShovelNonPhysicalCoal>();
            if (shovel == null || coal.Count != 2)
            {
                return true;
            }
            float loaded = coal[0].Value<float>(), capacity = coal[1].Value<float>();
            if (!IsFinite(loaded) || !IsFinite(capacity) || loaded < 0 || capacity < 0 || loaded > capacity * 1.001f || (loaded > 0 && capacity <= 0))
            {
                Main.Log.Warn($"item {item.name}: shovel coal [{loaded}, {capacity}] refused");
                return true;
            }
            if (ShovelVisuals(shovel) == null)
            {
                return false;
            }
            if (ShovelLoaded(shovel) == loaded && ShovelCapacity(shovel) == capacity)
            {
                return true;
            }
            ShovelCapacity(shovel) = capacity;
            ShovelLoaded(shovel) = Math.Min(loaded, capacity);
            ShovelShow(shovel);
            return true;
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        /// <summary>How long a mounted gadget's state waits for its customization before it is applied unmounted (s).</summary>
        private const float GadgetWaitSeconds = 30;

        private bool PrepareGadget(ItemBase item, GadgetBase gadget, JObject json)
        {
            var n = item.GetComponent<NetItem>();
            var gadgetItem = item.GetComponent<GadgetItem>();
            if (gadgetItem.Item == null)
            {
                // Set in the gadget item's Start, which has not run (or never runs while the item is
                // inactive); the game's mount uses it (gadgets-4: a NullReferenceException left the
                // gadget linked and its item in the world, with a UID of this machine's).
                GadgetItemOf(gadgetItem, item);
            }
            string placedOn = json.Value<string>(PlacedOnKey);
            if (string.IsNullOrWhiteSpace(placedOn))
            {
                if (gadget.IsLinked)
                {
                    Unmount(item, gadget);
                }
                return true;
            }
            if (!Customization.TryGetFromIdentificationKey(placedOn, out var target))
            {
                if (n != null && n.WaitingSince < 0)
                {
                    n.WaitingSince = Time.time;
                }
                if (n != null && Time.time - n.WaitingSince < GadgetWaitSeconds)
                {
                    return false;
                }
                // Never here: the game would put it in lost and found, which ends it for everyone.
                Main.Log.Warn($"item {n?.Id}: gadget on {placedOn}, which is not here; left unmounted");
                json[PlacedOnKey] = string.Empty;
                if (gadget.IsLinked)
                {
                    Unmount(item, gadget);
                }
                return true;
            }
            if (n != null)
            {
                n.WaitingSince = -1;
            }
            if (gadget.IsLinked)
            {
                gadget.wiring.UnwireAll();
            }
            if (gadget.IsLinked && gadget.Custom == target)
            {
                var position = json.GetVector3("position");
                var rotation = json.GetVector3("rotation");
                if (position.HasValue)
                {
                    gadget.transform.localPosition = position.Value;
                }
                if (rotation.HasValue)
                {
                    gadget.transform.localEulerAngles = rotation.Value;
                }
                json[PlacedOnKey] = string.Empty;
            }
            else if (gadget.IsLinked)
            {
                gadget.Unlink();
            }
            return true;
        }

        private static readonly System.Reflection.MethodInfo SetGadgetItemItem = AccessTools.PropertySetter(typeof(GadgetItem), nameof(GadgetItem.Item)) ?? throw new MissingMethodException("GadgetItem.Item");

        private static void GadgetItemOf(GadgetItem gadgetItem, ItemBase item) => SetGadgetItemItem.Invoke(gadgetItem, new object[] { item });

        /// <summary>Takes this machine's copy of a gadget off its customization, back into the world where it was.</summary>
        private void Unmount(ItemBase item, GadgetBase gadget)
        {
            if (gadget.Remove(reparentToTrainCar: true) == null)
            {
                // Another gadget on top: the game refuses; the state is the owner's, so it goes anyway.
                gadget.Unlink();
                SingletonBehaviour<StorageController>.Instance.MoveFromInstalledGadgetsToWorld(item.gameObject);
                gadget.gameObject.SetActive(false);
            }
            if (item.GetComponent<NetItem>() is NetItem n)
            {
                SetFollower(item, !n.Simulated);
            }
        }

        /// <summary>
        /// After a gadget's state is applied: it and the gadgets sharing its customization (whose
        /// wires it may have changed) take their states now as the baseline, so only a player's own
        /// later changes are sent.
        /// </summary>
        private void Rebase(ItemBase item, GadgetBase gadget)
        {
            if (item.GetComponent<NetItem>() is NetItem n)
            {
                n.LastState = installedStorage.ContainsItem(item) ? StateOf(item) : null;
            }
            if (gadget == null || gadget.Custom == null)
            {
                return;
            }
            foreach (var other in gadget.Custom.Customizers.OfType<GadgetBase>())
            {
                var otherItem = other.GadgetItem != null ? other.GadgetItem.Item : null;
                if (otherItem != null && otherItem != item && otherItem.GetComponent<NetItem>() is NetItem o && o.LastState != null)
                {
                    o.LastState = StateOf(otherItem);
                }
            }
        }

        /// <summary>Makes a container hold what its owner's holds: only the slots that differ change.</summary>
        private void ApplyContents(AItemContainer container, JArray contents)
        {
            var want = new Dictionary<int, (string prefab, JObject state)>();
            foreach (var c in contents.OfType<JObject>())
            {
                int slot = c.Value<int?>("slot") ?? -1;
                string prefab = c.Value<string>("prefab");
                if (slot >= 0 && slot < container.Capacity && !string.IsNullOrEmpty(prefab))
                {
                    want[slot] = (prefab, c["state"] as JObject);
                }
            }
            for (int slot = 0; slot < container.Capacity; slot++)
            {
                var have = container[slot] != null ? container[slot].GetComponent<ItemBase>() : null;
                bool wanted = want.TryGetValue(slot, out var w);
                var key = (container.GetInstanceID(), slot);
                if (have != null && wanted && PrefabOf(have) == w.prefab)
                {
                    string ws = w.state?.ToString(Formatting.None);
                    if (ws != null && ws != StateOf(have))
                    {
                        applying = true;
                        try
                        {
                            ApplyState(have, ws);
                        }
                        finally
                        {
                            applying = false;
                        }
                    }
                    continue;
                }
                if (have != null)
                {
                    RemoveContent(container, slot, have);
                }
                contentTokens[key] = contentTokens.TryGetValue(key, out var t) ? t + 1 : 1;
                if (wanted)
                {
                    Runner.Instance?.StartCoroutine(AddContent(container, slot, w.prefab, w.state, contentTokens[key]));
                }
            }
        }

        /// <summary>Takes this machine's copy out of a container and destroys it: the item lives on elsewhere, so no restock.</summary>
        private void RemoveContent(AItemContainer container, int slot, ItemBase content)
        {
            bool was = applying;
            applying = true;
            try
            {
                if (content.TryGetComponent<DV.Shops.ShopRestocker>(out var restocker))
                {
                    restocker.restockOnItemDestroyed = false;
                }
                EmptyContainer(content);
                container.RemoveItem(slot, false, false);
                SingletonBehaviour<StorageController>.Instance.RemoveItemFromStorageItemList(content);
                UnityEngine.Object.Destroy(content.gameObject);
            }
            catch (Exception e)
            {
                Main.Log.Warn($"container {container.name} slot {slot}: not emptied ({e.GetBaseException().Message})");
            }
            finally
            {
                applying = was;
            }
        }

        /// <summary>Destroys this machine's copies of what a container holds, before the container goes (the game would move them to lost and found).</summary>
        private void EmptyContainer(ItemBase item)
        {
            var container = item != null ? item.GetComponent<AItemContainer>() : null;
            if (container == null)
            {
                return;
            }
            for (int slot = 0; slot < container.Capacity; slot++)
            {
                if (container[slot] != null && container[slot].GetComponent<ItemBase>() is ItemBase content)
                {
                    RemoveContent(container, slot, content);
                }
            }
        }

        private IEnumerator AddContent(AItemContainer container, int slot, string prefabName, JObject state, int token)
        {
            var player = PlayerManager.PlayerTransform;
            var go = player == null ? null : Create(prefabName, player.position + Vector3.up * 50, Quaternion.identity);
            if (go == null)
            {
                Main.Log.Warn($"container item {prefabName} not made here");
                yield break;
            }
            go.name = prefabName;
            var item = go.GetComponent<ItemBase>();
            var spec = go.GetComponent<InventoryItemSpec>();
            if (item == null || spec == null)
            {
                UnityEngine.Object.Destroy(go);
                yield break;
            }
            spec.BelongsToPlayer = true;
            SetKinematic(item, true);
            // As the save loader does: state once the item has set itself up.
            yield return new WaitForSeconds(SetUpTime);
            var key = (container != null ? container.GetInstanceID() : 0, slot);
            if (go == null)
            {
                yield break;
            }
            if (container == null || !contentTokens.TryGetValue(key, out var current) || current != token || container[slot] != null)
            {
                // Replaced by a later state, or the slot was filled meanwhile.
                if (go.TryGetComponent<DV.Shops.ShopRestocker>(out var restocker))
                {
                    restocker.restockOnItemDestroyed = false;
                }
                UnityEngine.Object.Destroy(go);
                yield break;
            }
            applying = true;
            try
            {
                ApplyState(item, state?.ToString(Formatting.None));
                if (!container.AddItem(go, slot))
                {
                    Main.Log.Warn($"container {container.name}: {prefabName} does not fit slot {slot}");
                    if (go.TryGetComponent<DV.Shops.ShopRestocker>(out var restocker))
                    {
                        restocker.restockOnItemDestroyed = false;
                    }
                    UnityEngine.Object.Destroy(go);
                }
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>An item's state is applied once it is <see cref="SetUpTime"/> old, as the save loader does it frames after spawning.</summary>
        public const float SetUpTime = 0.5f;

        public void SetState(uint id, string state)
        {
            if (TryGetItem(id, out var item) && item.GetComponent<NetItem>() is NetItem n)
            {
                n.PendingState = state;
            }
        }

        private static void SetKinematic(ItemBase item, bool kinematic)
        {
            var rb = item.ItemRigidbody;
            if (rb != null && rb.isKinematic != kinematic)
            {
                rb.isKinematic = kinematic;
            }
        }

        public void SetSimulated(uint id, bool simulated)
        {
            if (!TryGetItem(id, out var item))
            {
                return;
            }
            var n = item.GetComponent<NetItem>();
            if (n != null && n.Simulated != simulated)
            {
                if (simulated && n.HasTarget && item.transform.parent == n.TargetParent)
                {
                    // Taken over (it settled at its owner's place): from that place.
                    item.transform.localPosition = n.TargetPosition;
                    item.transform.localRotation = n.TargetRotation;
                }
                else if (!simulated)
                {
                    // Handed over where it lies here: it stays put until its new owner moves it.
                    n.TargetParent = item.transform.parent;
                    n.TargetPosition = item.transform.localPosition;
                    n.TargetRotation = item.transform.localRotation;
                    n.HasTarget = true;
                }
                n.Simulated = simulated;
                // Handed over: who simulates it now decides afresh whether it is held in a car.
                // Handed back here, it came to rest on the other game.
                n.HeldInCar = false;
                if (simulated && !item.IsGrabbed())
                {
                    n.Rested = true;
                }
            }
            if (simulated && n != null && !item.IsGrabbed())
            {
                SetFollower(item, false);
                Settle(item, n);
                return;
            }
            if (n != null)
            {
                n.Frozen = false;
            }
            SetFollower(item, !simulated);
        }

        private static void RestoreCollisions(ItemBase item)
        {
            var n = item != null ? item.GetComponent<NetItem>() : null;
            if (n != null)
            {
                Untrigger(n);
            }
        }

        internal static void SetFollower(ItemBase item, bool follower)
        {
            SetKinematic(item, follower);
            var n = item.GetComponent<NetItem>();
            if (n == null)
            {
                return;
            }
            // In VR a hand finds items by contacts with their solid colliders: there a follower
            // keeps its collisions (and stays a wall to trains). One still in this hand waits for
            // the game to make its colliders solid again on release (the next call does it). A
            // concave mesh cannot be a trigger and stays solid. Only the item's own body's
            // colliders: a nested part with its own body is left as it is.
            var rb = item.ItemRigidbody;
            if (follower && !n.CollisionsOff && rb != null && !item.IsGrabbed() && !VRManager.IsVREnabled())
            {
                var solid = item.GetComponentsInChildren<Collider>(true)
                    .Where(c => c != null && c.attachedRigidbody == rb && !c.isTrigger && !(c is MeshCollider mesh && !mesh.convex)).ToList();
                foreach (var c in solid)
                {
                    c.isTrigger = true;
                }
                n.Triggered = solid;
            }
            else if (!follower)
            {
                Untrigger(n);
            }
        }

        /// <summary>The colliders <see cref="SetFollower"/> made triggers are solid again.</summary>
        private static void Untrigger(NetItem n)
        {
            if (n.Triggered == null)
            {
                return;
            }
            foreach (var c in n.Triggered)
            {
                if (c != null)
                {
                    c.isTrigger = false;
                }
            }
            n.Triggered = null;
        }

        /// <summary>Whether the item takes part in collisions as far as this adapter goes: not taken out by <see cref="SetFollower"/>.</summary>
        internal static bool Collides(ItemBase item) =>
            item.ItemRigidbody != null && item.ItemRigidbody.detectCollisions && item.GetComponent<NetItem>()?.CollisionsOff != true;

        /// <summary>
        /// An item this machine takes over at rest stays at rest: asleep, and frozen while the world
        /// under it is not loaded here. Items in a car are left to the game, which makes them
        /// kinematic by the train's physics level of detail.
        /// </summary>
        private static void Settle(ItemBase item, NetItem n)
        {
            var streaming = SingletonBehaviour<WorldStreamingInit>.Instance;
            bool loaded = TrainCar.Resolve(item.gameObject) != null || streaming == null || streaming.IsSceneAndTerrainRegionLoaded(item.transform.position);
            n.Frozen = !loaded;
            SetKinematic(item, !loaded);
            if (loaded && item.ItemRigidbody != null)
            {
                item.ItemRigidbody.Sleep();
            }
        }

        private const float RestAfter = 3f;

        private void HoldInCar(ItemBase item, NetItem n)
        {
            var rb = item.ItemRigidbody;
            if (rb == null || n.Frozen)
            {
                return;
            }
            if (item.IsGrabbed())
            {
                // In hand (grabbed, or made straight into the hand with no grab event): let go,
                // it must fall and settle before it is held.
                n.Rested = false;
                n.HeldInCar = false;
                n.LetGoAt = -1;
                return;
            }
            if (!n.Rested && n.LetGoAt < 0)
            {
                n.LetGoAt = Time.time;
            }
            // Asleep, or let go a while ago: a car drawn from another game's samples keeps waking
            // what lies in it, so it may never sleep while the car moves.
            if (!n.Rested && (!rb.isKinematic && rb.IsSleeping() || Time.time - n.LetGoAt > RestAfter))
            {
                n.Rested = true;
            }
            var car = TrainCar.Resolve(item.gameObject);
            bool hold = n.Rested && !item.IsSnapped && car != null && world.TryGetId(car, out var carId) && !world.IsSimulated(carId);
            if (hold)
            {
                n.HeldInCar = true;
                n.HeldIn = car;
                // Again each frame: the game's train item handler sets cab items dynamic as the
                // car's physics level of detail changes (TrainItemActivityHandler).
                if (!rb.isKinematic)
                {
                    rb.isKinematic = true;
                }
            }
            else if (n.HeldInCar)
            {
                n.HeldInCar = false;
                // Back to the game's physics: dynamic only where the car's item floor is loaded
                // (its physics level of detail 0 or nearer), as the game's own handler leaves it.
                var lod = n.HeldIn != null ? n.HeldIn.GetComponent<TrainPhysicsLod>() : null;
                if (!item.IsSnapped && (lod == null || lod.CurrentLod <= 0))
                {
                    rb.isKinematic = false;
                    rb.Sleep();
                }
                n.HeldIn = null;
            }
        }

        public void LetGo(uint id)
        {
            if (TryGetItem(id, out var item))
            {
                ReleaseFromHand(item, notify: true);
            }
        }

        private static void ReleaseFromHand(ItemBase item, bool notify)
        {
            var inventory = SingletonBehaviour<Inventory>.Instance;
            var equipped = Traverse.Create(inventory).Property<GameObject[]>("EquippedItems").Value;
            for (int slot = 0; equipped != null && slot < equipped.Length; slot++)
            {
                if (equipped[slot] == item.gameObject)
                {
                    inventory.UnequipItem(false, slot);
                    if (notify)
                    {
                        Runner.Instance?.Notify("Someone else has that.");
                    }
                    return;
                }
            }
        }

        public bool TryGetPlace(uint id, out ItemPlace place, out bool resting)
        {
            place = default;
            resting = false;
            if (!TryGetItem(id, out var item))
            {
                return false;
            }
            place = PlaceOf(item);
            var rb = item.ItemRigidbody;
            resting = !InHand(item) && (rb == null || rb.isKinematic || rb.IsSleeping());
            return true;
        }

        public bool IsHeld(uint id) => TryGetItem(id, out var item) && InHand(item);

        /// <summary>
        /// In this player's hand, or put away while they look through the external camera: the game
        /// hides the item then and gives it back after, and its own save counts it as in hand.
        /// </summary>
        private static bool InHand(ItemBase item) => item.IsGrabbed() || HiddenSlot(item, out _);

        private static bool HiddenSlot(ItemBase item, out int slot)
        {
            var cameras = SingletonBehaviour<PlayerCameraSwitcher>.Instance;
            bool hidden = cameras != null && cameras.HiddenItem != null && cameras.HiddenItem == item.gameObject;
            slot = hidden ? cameras.HiddenItemSlot : -1;
            return hidden;
        }

        public bool TryGetHand(uint id, out int slot, out bool locked)
        {
            slot = -1;
            locked = false;
            if (!TryGetItem(id, out var item) || !InHand(item) || item.GetComponent<IMoney>() is IMoney money && money.ShouldDestroyOnUse)
            {
                return false;
            }
            (slot, locked) = SlotOf(item);
            if (slot < 0 && HiddenSlot(item, out int kept))
            {
                slot = kept;
            }
            return true;
        }

        private static (int slot, bool locked) SlotOf(ItemBase item)
        {
            var inventory = SingletonBehaviour<Inventory>.Instance;
            int slot = inventory.IndexOf(item.gameObject);
            return (slot, slot >= 0 && inventory.GetSlotLockState(slot));
        }

        /// <summary>The host's entry for an item in this player's inventory, as it is now.</summary>
        private static StashedItem Stashed(ItemBase item, NetItem n)
        {
            (n.StashSlot, n.StashLocked) = SlotOf(item);
            n.StashState = StateOf(item);
            return new StashedItem { Key = n.StashKey, Prefab = PrefabOf(item), State = n.StashState, Slot = n.StashSlot, Locked = n.StashLocked };
        }

        /// <summary>
        /// A guest's items moved between slots, locked or changed in the pockets (a tablet's page):
        /// the host's entries follow, so they come back as they were. Slots each time; states one
        /// item at a time.
        /// </summary>
        private void CheckPockets()
        {
            var pockets = inventoryStorage.GetStorageItemList();
            int sent = 0;
            for (int i = 0; i < pockets.Count && sent < PocketReports; i++)
            {
                var item = pockets[i];
                var n = item != null ? item.GetComponent<NetItem>() : null;
                if (n == null || n.StashKey == null || n.Id != 0)
                {
                    continue;
                }
                var (slot, locked) = SlotOf(item);
                bool moved = slot >= 0 && (slot != n.StashSlot || locked != n.StashLocked);
                if (moved || i == pocketTurn % pockets.Count && StateOf(item) != n.StashState)
                {
                    LocalStashed?.Invoke(0, Stashed(item, n));
                    sent++;
                }
            }
            pocketTurn++;
        }

        public string GetState(uint id) => TryGetItem(id, out var item) ? StateOf(item) : null;

        public event Action<int, ItemInfo, string, string> LocalCreated;
        public event Action<uint, StashedItem> LocalStashed;


        private StorageBase LostStorage => SingletonBehaviour<StorageController>.Instance.StorageLostAndFound;

        public IEnumerable<StashedItem> ExistingLost()
        {
            var list = new List<StashedItem>();
            foreach (var item in LostStorage.GetStorageItemList().ToList())
            {
                if (item == null || string.IsNullOrEmpty(PrefabOf(item)))
                {
                    continue;
                }
                var n = item.GetComponent<NetItem>() ?? item.gameObject.AddComponent<NetItem>();
                if (n.LostKey == null)
                {
                    n.LostKey = Guid.NewGuid().ToString("N");
                }
                list.Add(new StashedItem { Key = n.LostKey, Prefab = PrefabOf(item), State = StateOf(item) });
            }
            return list;
        }

        public void SetLost(IReadOnlyList<StashedItem> items)
        {
            foreach (var item in LostStorage.GetStorageItemList().ToList())
            {
                DestroyLost(item);
            }
            Main.Log.Info($"lost and found: this save's replaced by the host's {items.Count}");
            Runner.Instance?.StartCoroutine(MakeLost(items.ToList()));
        }

        public void AddLost(StashedItem entry) => Runner.Instance?.StartCoroutine(MakeLost(new List<StashedItem> { entry }));

        public void RemoveLost(string key)
        {
            foreach (var item in LostStorage.GetStorageItemList().ToList())
            {
                if (item != null && item.GetComponent<NetItem>()?.LostKey == key)
                {
                    DestroyLost(item);
                    Main.Log.Info($"lost and found: {PrefabOf(item)} taken by another player");
                    RefreshLost();
                    return;
                }
            }
            pendingLostRemovals.Add(key);
        }

        /// <summary>Keys taken by others while their copies were still being made here.</summary>
        private readonly HashSet<string> pendingLostRemovals = new HashSet<string>();

        private void DestroyLost(ItemBase item)
        {
            if (item == null)
            {
                return;
            }
            applying = true;
            try
            {
                if (item.TryGetComponent<DV.Shops.ShopRestocker>(out var restocker))
                {
                    // It lives on elsewhere: no restock.
                    restocker.restockOnItemDestroyed = false;
                }
                SingletonBehaviour<StorageController>.Instance.RemoveItemFromLostAndFound(item);
                EmptyContainer(item);
                UnityEngine.Object.Destroy(item.gameObject);
            }
            finally
            {
                applying = false;
            }
        }

        private IEnumerator MakeLost(List<StashedItem> entries)
        {
            var made = new List<(GameObject go, StashedItem s)>();
            var player = PlayerManager.PlayerTransform;
            foreach (var s in entries)
            {
                var go = player == null ? null : Create(s.Prefab, player.position + Vector3.up * 50, Quaternion.identity);
                if (go == null)
                {
                    Main.Log.Warn($"lost and found item {s.Prefab} not made here");
                    continue;
                }
                go.name = s.Prefab;
                var spec = go.GetComponent<InventoryItemSpec>();
                var item = go.GetComponent<ItemBase>();
                if (spec == null || item == null)
                {
                    UnityEngine.Object.Destroy(go);
                    continue;
                }
                spec.BelongsToPlayer = true;
                SetKinematic(item, true);
                go.AddComponent<NetItem>().LostKey = s.Key;
                made.Add((go, s));
            }
            // As the save loader does: state once the items have set themselves up.
            yield return new WaitForSeconds(SetUpTime);
            foreach (var (go, s) in made)
            {
                if (go == null)
                {
                    continue;
                }
                var item = go.GetComponent<ItemBase>();
                if (pendingLostRemovals.Remove(s.Key))
                {
                    DestroyLost(item);
                    continue;
                }
                applying = true;
                try
                {
                    ApplyState(item, s.State);
                    SetKinematic(item, false);
                    SingletonBehaviour<StorageController>.Instance.AddItemToLostAndFound(item, updateTransformData: false);
                    go.SetActive(false);
                }
                finally
                {
                    applying = false;
                }
            }
            if (made.Count > 0)
            {
                RefreshLost();
            }
        }

        /// <summary>
        /// The lost and found laid out at a shed now shows what changed: the game lays it out again
        /// once its player is checked near a shed (every 1.5 s).
        /// </summary>
        private static void RefreshLost()
        {
            var controller = SingletonBehaviour<StorageController>.Instance;
            if (controller.StorageLostAndFound == null || !controller.StorageLostAndFound.itemsActiveOrActivating)
            {
                return;
            }
            controller.ItemTransformControllerLostAndFound.DeactivateItems();
            foreach (var sap in controller.allAccessPoints)
            {
                if (sap != null && sap.AccessPointStorageType == DV.ThingTypes.StorageType.LostAndFound)
                {
                    sap.shouldCheckForActivation = true;
                }
            }
        }

        public void Discard(int handle)
        {
            if (!handles.TryGetValue(handle, out var item))
            {
                return;
            }
            handles.Remove(handle);
            if (item == null)
            {
                return;
            }
            Main.Log.Info($"lost and found: {PrefabOf(item)} was taken by another player first");
            applying = true;
            try
            {
                if (item.TryGetComponent<DV.Shops.ShopRestocker>(out var restocker))
                {
                    restocker.restockOnItemDestroyed = false;
                }
                ReleaseFromHand(item, notify: false);
                var controller = SingletonBehaviour<StorageController>.Instance;
                controller.RemoveItemFromStorageItemList(storage, item);
                if (controller.StorageInventory.ContainsItem(item))
                {
                    int slot = SingletonBehaviour<Inventory>.Instance.IndexOf(item.gameObject);
                    if (slot >= 0)
                    {
                        // Kept inactive: back in the world it would queue entity work for this
                        // frame, and destroyed now that work would find no entity (items-kit-1's crash).
                        SingletonBehaviour<Inventory>.Instance.DropItemFromHandsOrInventory(slot, keepInactive: true);
                    }
                    controller.RemoveItemFromStorageItemList(controller.StorageInventory, item);
                }
                EmptyContainer(item);
                UnityEngine.Object.Destroy(item.gameObject);
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>A returning guest's inventory, as the host kept it: made and put in its slots.</summary>
        public void GiveInventory(IReadOnlyList<StashedItem> stashed, IReadOnlyCollection<string> had, bool tidy)
        {
            // Squared with the starting kit the game held back at the join: the kit items it lacks are added.
            stashed = GameStartingKit.Square(stashed, had, tidy, key => LocalUnstashed?.Invoke(key));
            // Those with a slot first, or one without takes it.
            Runner.Instance?.StartCoroutine(Give(stashed.OrderBy(s => s.Slot < 0 ? 1 : 0).ToList()));
        }

        private IEnumerator Give(List<StashedItem> stashed)
        {
            // The game made no starting kit at this join (GameStartingKit): the kept inventory is the
            // player's, with the kit items it lacks added after it.
            var made = new List<(GameObject go, StashedItem s)>();
            var player = PlayerManager.PlayerTransform;
            foreach (var s in stashed)
            {
                var go = player == null ? null : Create(s.Prefab, player.position + Vector3.up * 50, Quaternion.identity);
                if (go == null)
                {
                    Main.Log.Warn($"inventory item {s.Prefab} not made here");
                    continue;
                }
                go.name = s.Prefab;
                var spec = go.GetComponent<InventoryItemSpec>();
                var item = go.GetComponent<ItemBase>();
                if (spec == null || item == null)
                {
                    UnityEngine.Object.Destroy(go);
                    continue;
                }
                spec.BelongsToPlayer = true;
                SetKinematic(item, true);
                var n = go.AddComponent<NetItem>();
                n.StashKey = s.Key;
                made.Add((go, s));
            }
            // As the save loader does: state once the items have set themselves up.
            yield return new WaitForSeconds(SetUpTime);
            var inventory = SingletonBehaviour<Inventory>.Instance;
            foreach (var (go, s) in made)
            {
                if (go == null)
                {
                    continue;
                }
                var item = go.GetComponent<ItemBase>();
                ApplyState(item, s.State);
                // What the host has: only a change from here is sent, so a state this game could not
                // apply (a mod's item without its mod) stays as kept.
                var n = go.GetComponent<NetItem>();
                (n.StashSlot, n.StashLocked, n.StashState) = (s.Slot, s.Locked, StateOf(item));
                int slot = s.Slot >= 0 ? inventory.AddItemToInventory(go, s.Slot) : -1;
                if (slot < 0)
                {
                    slot = inventory.AddItemToInventory(go);
                }
                if (slot < 0)
                {
                    Main.Log.Warn($"inventory item {s.Prefab} found no slot; left at the player's feet");
                    go.transform.position = PlayerManager.PlayerTransform.position + Vector3.up;
                    SetKinematic(item, false);
                    SingletonBehaviour<StorageController>.Instance.AddItemToWorldStorage(item);
                }
                else if (s.Locked && slot == s.Slot && !inventory.GetSlotLockState(slot))
                {
                    inventory.ToggleSlotLock(slot);
                }
            }
            Main.Log.Info($"inventory: {made.Count} items given back by the host");
        }
        public event Action<uint> LocalDestroyed;
        public event Action<uint, StashedItem> LocalLost;
        public event Action<uint> LocalGrabbed;
        public event Action<uint> LocalReleased;
        public event Action<uint> LocalChanged;
        public event Action<uint> LocalContained;
        public event Action<string> LocalUnstashed;

        private void OnGrabbedControl(ControlImplBase control)
        {
            var n = control != null ? control.GetComponent<NetItem>() : null;
            if (n != null && (n.Frozen || n.HeldInCar))
            {
                n.Frozen = false;
                n.HeldInCar = false;
                SetKinematic(control.GetComponent<ItemBase>(), false);
            }
            if (n != null)
            {
                n.Rested = false;
                // A follower grabbed here is this player's at once (the host sends the claimant no
                // ownership change): its collisions come back, or let go it falls through the floor.
                // The game's grab (ItemNonVR) runs this before it makes the solid colliders
                // triggers for the hold, so it sees them solid and makes them solid again on release.
                Untrigger(n);
            }
            if (n != null && n.Id != 0)
            {
                n.Simulated = true;
                LocalGrabbed?.Invoke(n.Id);
            }
        }

        private void OnUngrabbedControl(ControlImplBase control)
        {
            var n = control != null ? control.GetComponent<NetItem>() : null;
            if (n != null && n.Id != 0)
            {
                LocalReleased?.Invoke(n.Id);
            }
        }

        private void OnAdded(ItemBase item)
        {
            if (applying || item == null)
            {
                return;
            }
            var n = item.GetComponent<NetItem>();
            if (n != null && n.Id != 0)
            {
                removed.Remove(item);
            }
            else
            {
                added.Add(item);
            }
        }

        private void OnRemoved(ItemBase item)
        {
            if (applying || item == null)
            {
                return;
            }
            var n = item.GetComponent<NetItem>();
            if (n != null && n.Id != 0)
            {
                removed[item] = n.Id;
            }
            added.Remove(item);
        }

        /// <summary>Once a frame: followers glide to their places; this frame's additions and removals are reported.</summary>
        public void Tick(float dt)
        {
            float k = 1 - Mathf.Exp(-dt * 20);
            bool thaw = Time.time >= nextThaw;
            if (thaw)
            {
                nextThaw = Time.time + 1;
            }
            foreach (var kv in byId)
            {
                var item = kv.Value;
                if (item == null)
                {
                    continue;
                }
                var n = item.GetComponent<NetItem>();
                if (n == null)
                {
                    continue;
                }
                if (n.PendingState != null && Time.time - n.Born >= SetUpTime)
                {
                    string state = n.PendingState;
                    n.PendingState = null;
                    applying = true;
                    try
                    {
                        ApplyState(item, state);
                    }
                    finally
                    {
                        applying = false;
                    }
                }
                if (thaw && n.Frozen && n.Simulated)
                {
                    Settle(item, n);
                }
                if (n.Simulated)
                {
                    HoldInCar(item, n);
                }
                if (n.Simulated || !n.HasTarget || item.transform.parent != n.TargetParent)
                {
                    continue;
                }
                // The game's train LOD and distance checks may wake a follower: it stays kinematic.
                SetFollower(item, true);
                var t = item.transform;
                t.localPosition = Vector3.Lerp(t.localPosition, n.TargetPosition, k);
                t.localRotation = Quaternion.Slerp(t.localRotation, n.TargetRotation, k);
            }

            if (removed.Count > 0)
            {
                foreach (var kv in removed.ToList())
                {
                    var item = kv.Key;
                    if (item != null && storage.ContainsItem(item))
                    {
                        continue;
                    }
                    if (item != null && installedStorage.ContainsItem(item))
                    {
                        Changed(item, kv.Value);
                        continue;
                    }
                    byId.Remove(kv.Value);
                    var inventoryStorage = SingletonBehaviour<StorageController>.Instance.StorageInventory;
                    if (item != null && inventoryStorage != null && inventoryStorage.ContainsItem(item))
                    {
                        // Stashed: kept by the host; taken out again, it is a new item.
                        var n = item.GetComponent<NetItem>();
                        n.Id = 0;
                        n.Simulated = true;
                        RestoreCollisions(item);
                        n.StashKey = Guid.NewGuid().ToString("N");
                        LocalStashed?.Invoke(kv.Value, Stashed(item, n));
                        continue;
                    }
                    var lostAndFound = SingletonBehaviour<StorageController>.Instance.StorageLostAndFound;
                    if (item != null && lostAndFound != null && lostAndFound.ContainsItem(item))
                    {
                        // Swept into this machine's lost and found (the host's own items only):
                        // it still exists there, so no restock, and it joins the shared one.
                        var found = item.GetComponent<NetItem>() ?? item.gameObject.AddComponent<NetItem>();
                        found.Id = 0;
                        found.Simulated = true;
                        RestoreCollisions(item);
                        found.LostKey = Guid.NewGuid().ToString("N");
                        LocalLost?.Invoke(kv.Value, new StashedItem { Key = found.LostKey, Prefab = PrefabOf(item), State = StateOf(item) });
                        continue;
                    }
                    if (item != null && containerStorage != null && containerStorage.ContainsItem(item))
                    {
                        // In a container: kept in the container's state, no longer an item of its own.
                        if (item.GetComponent<NetItem>() is NetItem contained)
                        {
                            contained.Id = 0;
                            contained.Simulated = true;
                            RestoreCollisions(item);
                        }
                        LocalContained?.Invoke(kv.Value);
                        continue;
                    }
                    if (item != null && item.GetComponent<NetItem>() is NetItem gone)
                    {
                        gone.Id = 0;
                        gone.Simulated = true;
                        RestoreCollisions(item);
                    }
                    LocalDestroyed?.Invoke(kv.Value);
                }
                removed.Clear();
            }
            if (added.Count > 0 && ready)
            {
                foreach (var item in added.ToList())
                {
                    if (item == null || !storage.ContainsItem(item) || string.IsNullOrEmpty(PrefabOf(item)))
                    {
                        continue;
                    }
                    var n = item.GetComponent<NetItem>();
                    if (n != null && n.Id != 0)
                    {
                        continue;
                    }
                    int h = item.GetInstanceID();
                    handles[h] = item;
                    string fromInventory = n?.StashKey, fromLost = n?.LostKey;
                    if (n != null)
                    {
                        n.StashKey = null;
                        n.LostKey = null;
                    }
                    LocalCreated?.Invoke(h, Describe(item), fromInventory, fromLost);
                }
                added.Clear();
            }
            if (unmounted.Count > 0)
            {
                foreach (var item in unmounted)
                {
                    // Taken off its customization by this player: back in the world, its state says so.
                    if (item != null && item.GetComponent<NetItem>() is NetItem n && n.Id != 0 && byId.ContainsKey(n.Id))
                    {
                        Changed(item, n.Id);
                    }
                }
                unmounted.Clear();
            }
            if (ready && Time.time >= nextGadgetCheck)
            {
                // A mounted gadget's settings, wires and soldering: any player may change them.
                nextGadgetCheck = Time.time + GadgetCheckInterval;
                foreach (var item in installedStorage.GetStorageItemList())
                {
                    if (item != null && item.GetComponent<NetItem>() is NetItem n && n.Id != 0 && n.PendingState == null && n.LastState != null && StateOf(item) != n.LastState)
                    {
                        Changed(item, n.Id);
                    }
                }
            }
            if (outOfInventory.Count > 0)
            {
                foreach (var item in outOfInventory)
                {
                    // Into a container, never through the world: the host's entry for it ends.
                    var n = item != null ? item.GetComponent<NetItem>() : null;
                    if (n != null && n.StashKey != null && containerStorage != null && containerStorage.ContainsItem(item))
                    {
                        LocalUnstashed?.Invoke(n.StashKey);
                        n.StashKey = null;
                    }
                }
                outOfInventory.Clear();
            }
            if (intoInventory.Count > 0)
            {
                foreach (var item in intoInventory)
                {
                    // From a container, never through the world: the host keeps a new entry.
                    if (item == null || inventoryStorage == null || !inventoryStorage.ContainsItem(item) || string.IsNullOrEmpty(PrefabOf(item)))
                    {
                        continue;
                    }
                    var n = item.GetComponent<NetItem>() ?? item.gameObject.AddComponent<NetItem>();
                    if (n.StashKey != null || n.Id != 0)
                    {
                        continue;
                    }
                    n.StashKey = Guid.NewGuid().ToString("N");
                    LocalStashed?.Invoke(0, Stashed(item, n));
                }
                intoInventory.Clear();
            }
            if (changedContainers.Count > 0 && ready)
            {
                // A nested container's change is its outermost container's.
                foreach (var item in changedContainers.Where(i => i != null).Select(Outermost).Distinct())
                {
                    var n = item.GetComponent<NetItem>();
                    if (n != null && n.Id != 0)
                    {
                        LocalChanged?.Invoke(n.Id);
                    }
                    else if (n != null && n.StashKey != null && inventoryStorage != null && inventoryStorage.ContainsItem(item))
                    {
                        // In this player's inventory: the host's entry for it is replaced.
                        LocalStashed?.Invoke(0, Stashed(item, n));
                    }
                }
                changedContainers.Clear();
            }
            if (!isHost && ready && Time.time >= nextPocketCheck)
            {
                nextPocketCheck = Time.time + PocketCheckInterval;
                CheckPockets();
            }
        }

        public void Dispose()
        {
            if (storage != null)
            {
                storage.ItemAdded -= OnAdded;
                storage.ItemRemoved -= OnRemoved;
            }
            if (installedStorage != null)
            {
                installedStorage.ItemRemoved -= OnUnmounted;
            }
            if (inventoryStorage != null)
            {
                inventoryStorage.ItemAdded -= OnIntoInventory;
                inventoryStorage.ItemRemoved -= OnOutOfInventory;
            }
            foreach (var item in byId.Values)
            {
                if (item != null)
                {
                    item.Grabbed -= OnGrabbedControl;
                    item.Ungrabbed -= OnUngrabbedControl;
                    var n = item.GetComponent<NetItem>();
                    if (n != null)
                    {
                        n.Hooked = false;
                        n.Id = 0;
                        n.Simulated = true;
                        SetFollower(item, false);
                    }
                }
            }
            byId.Clear();
            if (active == this)
            {
                active = null;
            }
        }

        /// <summary>
        /// What a guest has in hand is kept with the guest's inventory (<see cref="ItemHost.KeptOf"/>),
        /// so the host's save leaves it out, with what it holds: else a reload would have it twice.
        /// </summary>
        [HarmonyPatch(typeof(StorageSerializer), nameof(StorageSerializer.SaveStorage))]
        private static class SaveLeavesOutWhatGuestsHold
        {
            private static void Prefix(StorageBase storage, out List<DV.CabControls.Spec.Item> __state)
            {
                __state = null;
                var kept = Runner.Instance?.Host?.ItemHost;
                if (active == null || !active.isHost || kept == null || storage.storageType != StorageType.World && storage.storageType != StorageType.ItemContainers)
                {
                    return;
                }
                foreach (var item in storage.GetStorageItemList())
                {
                    var spec = item != null ? item.SpecItem : null;
                    if (spec != null && (spec.excludeFromStorageSerialization & storage.storageType) == 0
                        && Outermost(item).GetComponent<NetItem>() is NetItem n && n.Id != 0 && kept.InGuestsHand(n.Id))
                    {
                        spec.excludeFromStorageSerialization |= storage.storageType;
                        (__state ?? (__state = new List<DV.CabControls.Spec.Item>())).Add(spec);
                    }
                }
                if (__state != null)
                {
                    Main.Log.Info($"save: {__state.Count} items guests have in hand left out of {storage.storageType} (kept with their inventories)");
                }
            }

            private static Exception Finalizer(StorageBase storage, List<DV.CabControls.Spec.Item> __state, Exception __exception)
            {
                foreach (var spec in __state ?? new List<DV.CabControls.Spec.Item>())
                {
                    spec.excludeFromStorageSerialization &= ~storage.storageType;
                }
                return __exception;
            }
        }

        /// <summary>A follower item never reparents itself by touching things: the owner's place says where it is.</summary>
        [HarmonyPatch(typeof(ItemReparentingBase), "OnCollisionEnter")]
        private static class FollowersDoNotReparent
        {
            private static bool Prefix(ItemReparentingBase __instance) => SimulatedHere(__instance);
        }

        /// <summary>
        /// The game moves a player's item that fell or was left 200 m from *the* player to lost and
        /// found (or puts another item back where it spawned). In a session only the host does, for
        /// its own free items, and only when every player is that far: a guest near the item keeps it
        /// in the world. A follower is never moved; its owner decides where it is. With the host's
        /// "dropped items stay" setting (<see cref="Main.KeepDroppedItems"/>, on by default), a
        /// player's item is never moved for distance at all; other items still go back where they
        /// spawned, and the shed's summons still gathers everything.
        /// </summary>
        [HarmonyPatch(typeof(RespawnOnDrop), nameof(RespawnOnDrop.RespawnOrDestroy))]
        private static class NetworkedItemsStay
        {
            private static bool Prefix(RespawnOnDrop __instance, float delay, ref IEnumerator __result)
            {
                if (active == null)
                {
                    return true;
                }
                if (active.isHost && Main.KeepDroppedItems && __instance.GetComponent<ItemBase>() is ItemBase own && own.BelongsToPlayer()
                    && (__instance.GetComponent<NetItem>() is not NetItem un || un.Id == 0))
                {
                    // A player's item DvMp does not network: the host's setting keeps it too.
                    __result = CheckAgain(__instance, delay);
                    return false;
                }
                if (__instance.GetComponent<NetItem>() is not NetItem n || n.Id == 0)
                {
                    return true;
                }
                bool kept = active.isHost && Main.KeepDroppedItems && n.Simulated && __instance.GetComponent<ItemBase>() is ItemBase mine && mine.BelongsToPlayer();
                bool may = !kept && HostMayMove(n, __instance.transform.position, __instance.maxDistance);
                if (!Decided.TryGetValue(n.Id, out var before) || before != may)
                {
                    Decided[n.Id] = may;
                    string why = kept ? "it stays (host setting: dropped items stay)" : "it stays (a follower, or a player near)";
                    Main.Log.Info($"item {n.Id} left {__instance.maxDistance:0} m from this player: {(may ? "the game may move it" : why)}");
                }
                if (may)
                {
                    return true;
                }
                __result = CheckAgain(__instance, delay);
                return false;
            }

            /// <summary>The last decision per item, so the log shows each change once.</summary>
            private static readonly Dictionary<uint, bool> Decided = new Dictionary<uint, bool>();

            private static readonly AccessTools.FieldRef<RespawnOnDrop, bool> WentOutOfRange = AccessTools.FieldRefAccess<RespawnOnDrop, bool>("wentOutOfRange");

            /// <summary>
            /// The game's checker stops looking at an item once it went out of range, until the
            /// respawn clears the flag; a refused one clears it after the same delay, so the item
            /// goes once the last player has left it.
            /// </summary>
            private static IEnumerator CheckAgain(RespawnOnDrop respawn, float delay)
            {
                yield return new WaitForSeconds(delay);
                if (respawn != null)
                {
                    WentOutOfRange(respawn) = false;
                }
            }
        }

    }

    /// <summary>Every container's change, whichever object it is (networked, in the inventory, nested).</summary>
    [HarmonyPatch]
    internal static class ContainersReportChanges
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(AItemContainer), nameof(AItemContainer.AddItem), new[] { typeof(GameObject), typeof(int) });
            yield return AccessTools.Method(typeof(AItemContainer), nameof(AItemContainer.RemoveItem), new[] { typeof(int), typeof(bool), typeof(bool) });
        }

        private static void Postfix(AItemContainer __instance, bool __result)
        {
            if (__result)
            {
                GameItems.ContainerChanged(__instance);
            }
        }
    }

    /// <summary>
    /// The game's sweep of world items to lost and found (after a fast travel, and from the shed's
    /// summoner; by default items not in a car or on a static parent) moves only items this machine
    /// may (<see cref="GameItems.MaySweep"/>).
    /// The rules are the game's own (<c>StorageController.MoveItemsFromWorldToLostAndFound</c>).
    /// </summary>
    /// <summary>Marks the sweep fast travel runs (<c>RequestLostAndFoundItemActivation</c>), apart from the shed's summons.</summary>
    [HarmonyPatch(typeof(StorageController), nameof(StorageController.RequestLostAndFoundItemActivation))]
    internal static class FastTravelSweep
    {
        public static bool Running;

        private static void Prefix() => Running = true;

        private static Exception Finalizer(Exception __exception)
        {
            Running = false;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(StorageController), nameof(StorageController.MoveItemsFromWorldToLostAndFound))]
    internal static class LostAndFoundSweepsOnlyOwnItems
    {
        private static readonly Func<StorageController, ItemBase, bool> Prepare =
            AccessTools.MethodDelegate<Func<StorageController, ItemBase, bool>>(AccessTools.Method(typeof(StorageController), "PrepareItemForLostAndFound"));

        private static bool Prefix(StorageController __instance, bool includeNonRespawnParents, bool includeRespawnParents, bool includeSnappedItems)
        {
            if (!GameItems.Active)
            {
                return true;
            }
            if (FastTravelSweep.Running && Main.KeepDroppedItems)
            {
                // Fast travel's sweep, not a summons the player asked for: dropped items stay.
                return false;
            }
            foreach (var item in new List<ItemBase>(__instance.StorageWorld.GetStorageItemList()))
            {
                if (item == null || item.IsGrabbed() || !item.GetComponent<InventoryItemSpec>().BelongsToPlayer || !GameItems.MaySweep(item))
                {
                    continue;
                }
                bool snapped = item.IsSnapped;
                if (snapped && !includeSnappedItems)
                {
                    continue;
                }
                bool sweep;
                if (item.GetComponent<RespawnOnDrop>().OnValidRespawnParent)
                {
                    sweep = includeRespawnParents && Prepare(__instance, item);
                }
                else if (!includeNonRespawnParents)
                {
                    sweep = includeSnappedItems && snapped && Prepare(__instance, item);
                }
                else
                {
                    sweep = !snapped || Prepare(__instance, item);
                }
                if (sweep)
                {
                    __instance.StorageWorld.RemoveItem(item);
                    __instance.StorageLostAndFound.AddItem(item);
                }
            }
            return false;
        }
    }
}
