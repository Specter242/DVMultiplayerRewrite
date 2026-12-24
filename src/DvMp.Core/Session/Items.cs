using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Geometry;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>Where an item is: absolute, or in a networked car's interior frame.</summary>
    public struct ItemPlace
    {
        /// <summary>The car whose interior frame the pose is in; 0 for absolute.</summary>
        public uint Car;
        public Vec3 Position;
        public Quat Rotation;

        public void Write(NetWriter w)
        {
            w.UInt(Car);
            Position.Write(w);
            Rotation.Write(w);
        }

        public static ItemPlace Read(NetReader r)
        {
            var p = new ItemPlace { Car = r.UInt(), Position = Vec3.Read(r), Rotation = Quat.Read(r) };
            foreach (var v in new[] { p.Position.X, p.Position.Y, p.Position.Z, p.Rotation.X, p.Rotation.Y, p.Rotation.Z, p.Rotation.W })
            {
                if (float.IsNaN(v) || float.IsInfinity(v) || Math.Abs(v) > PlayerState.MaxCoordinate)
                {
                    throw new MalformedMessageException("item place out of range");
                }
            }
            return p;
        }
    }

    /// <summary>What a <see cref="MsgType.LostAndFound"/> message says.</summary>
    public enum LostAndFoundOp : byte
    {
        /// <summary>The whole list, to a joining guest.</summary>
        List = 0,

        /// <summary>An item joined it.</summary>
        Added = 1,

        /// <summary>A player took an item out (its key).</summary>
        Removed = 2,
    }

    public sealed class ItemInfo
    {
        /// <summary>The longest prefab name and save state accepted.</summary>
        public const int MaxPrefab = 128, MaxState = 60000;

        public uint Id;
        public string Prefab;

        /// <summary>The game's per-item save data (JSON), or null.</summary>
        public string State;

        public ItemPlace Place;

        /// <summary>Who simulates it: the host at rest, a player while holding it and until it settles.</summary>
        public byte Owner;

        public ItemInfo Clone() => (ItemInfo)MemberwiseClone();

        internal void Write(NetWriter w)
        {
            w.UInt(Id);
            w.String(Prefab);
            w.String(State);
            Place.Write(w);
            w.Byte(Owner);
        }

        internal static ItemInfo Read(NetReader r)
        {
            var i = new ItemInfo { Id = r.UInt(), Prefab = r.String(), State = r.String(), Place = ItemPlace.Read(r), Owner = r.Byte() };
            Check(i.Prefab, i.State);
            return i;
        }

        internal static void Check(string prefab, string state)
        {
            if (string.IsNullOrEmpty(prefab) || prefab.Length > MaxPrefab || (state != null && state.Length > MaxState))
            {
                throw new MalformedMessageException("item prefab or state");
            }
        }
    }

    public sealed class StashedItem
    {
        /// <summary>Names the entry while it is kept (a GUID the game that put it away makes).</summary>
        public string Key;
        public string Prefab;
        public string State;

        /// <summary>The inventory slot it was put in (a hint; -1 for any).</summary>
        public int Slot = -1;

        /// <summary>The player locked that slot for it.</summary>
        public bool Locked;

        internal StashedItem Clone() => (StashedItem)MemberwiseClone();

        internal void Write(NetWriter w)
        {
            w.String(Key);
            w.String(Prefab);
            w.String(State);
            w.Int(Slot);
            w.Bool(Locked);
        }

        internal static StashedItem Read(NetReader r)
        {
            var s = new StashedItem { Key = r.String(), Prefab = r.String(), State = r.String(), Slot = r.Int(), Locked = r.Bool() };
            CheckKey(s.Key);
            ItemInfo.Check(s.Prefab, s.State);
            return s;
        }

        internal static void CheckKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 64)
            {
                throw new MalformedMessageException("stash key");
            }
        }
    }

    /// <summary>The game's side of items on one machine.</summary>
    public interface IItemWorld
    {
        /// <summary>Host, at hosting: the networked items its world has (a local handle each).</summary>
        IEnumerable<(int handle, ItemInfo item)> Existing();

        /// <summary>A local item gets its NetId.</summary>
        void Bind(int handle, uint id);

        /// <summary>A local item the host refused (taken from lost and found by someone else first): it goes.</summary>
        void Discard(int handle);

        /// <summary>Host, at hosting: the items in its lost and found (keys made by its game).</summary>
        IEnumerable<StashedItem> ExistingLost();

        /// <summary>Guest, joining: its lost and found holds the host's, instead of its own save's.</summary>
        void SetLost(IReadOnlyList<StashedItem> items);

        /// <summary>An item joined the shared lost and found.</summary>
        void AddLost(StashedItem item);

        /// <summary>Another player took an item out of the shared lost and found.</summary>
        void RemoveLost(string key);

        /// <summary>Guest, joining: removes the networked items its own copy of the save made.</summary>
        void ClearLocal();

        /// <summary>An item from the host; <paramref name="simulate"/> if this machine owns it.</summary>
        void Spawn(ItemInfo item, bool simulate);

        /// <summary>
        /// An item left the world: destroyed, or <paramref name="stashed"/> in a player's inventory
        /// (then it still exists, and a shop must not restock it).
        /// </summary>
        void Remove(uint id, bool stashed);

        /// <summary>A followed item's place now.</summary>
        void Move(uint id, ItemPlace place);

        void SetState(uint id, string state);

        /// <summary>This machine simulates the item (its owner) or follows it (kinematic).</summary>
        void SetSimulated(uint id, bool simulated);

        /// <summary>A refused grab: this player's hand lets go of it.</summary>
        void LetGo(uint id);

        bool TryGetPlace(uint id, out ItemPlace place, out bool resting);

        /// <summary>Whether this machine's player has the item in hand. A held item never settles.</summary>
        bool IsHeld(uint id);

        /// <summary>
        /// The inventory slot kept for an item in this player's hand (-1 without one) and its lock;
        /// false if the item is not in hand, or is not one an inventory keeps (money).
        /// </summary>
        bool TryGetHand(uint id, out int slot, out bool locked);

        string GetState(uint id);

        /// <summary>
        /// This machine's game made a networked item (a purchase, a booklet, one taken out of the
        /// inventory or the lost and found: then with that entry's key, inventory first).
        /// </summary>
        event Action<int, ItemInfo, string, string> LocalCreated;

        /// <summary>This machine's game moved a networked item into its lost and found (it leaves the world).</summary>
        event Action<uint, StashedItem> LocalLost;

        /// <summary>This machine's game destroyed a networked item.</summary>
        event Action<uint> LocalDestroyed;

        /// <summary>This machine's player put a networked item in their inventory (it leaves the world).</summary>
        event Action<uint, StashedItem> LocalStashed;

        /// <summary>
        /// Guest, joining: the items the host kept in this player's inventory (maybe none), and the
        /// prefabs of every item the player has had in it. Not called for a player the host does not
        /// know. <paramref name="tidy"/>: kept by a build before protocol 28, whose joins left extra
        /// starting items in it.
        /// </summary>
        void GiveInventory(IReadOnlyList<StashedItem> items, IReadOnlyCollection<string> had, bool tidy);

        event Action<uint> LocalGrabbed;

        event Action<uint> LocalReleased;

        /// <summary>This machine's player changed what is in a networked container (its state).</summary>
        event Action<uint> LocalChanged;

        /// <summary>This machine's player put a networked item in a container: it is kept in the container's state.</summary>
        event Action<uint> LocalContained;

        /// <summary>This machine's player moved an item out of their inventory, not into the world (the entry's key).</summary>
        event Action<string> LocalUnstashed;
    }

    public sealed class ItemSpawned
    {
        public ItemInfo Item;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ItemSpawned);
            Item.Write(w);
        }

        public static ItemSpawned Read(NetReader r) => new ItemSpawned { Item = ItemInfo.Read(r) };
    }

    /// <summary>Simple item messages: removed (id), reset (none), state (id, json), rest (id, place, json), owner (id, owner, place, json), hand (id, in hand, slot, locked).</summary>
    public static class ItemMessages
    {
        public static void Removed(NetWriter w, uint id, bool stashed)
        {
            w.Byte((byte)MsgType.ItemRemoved);
            w.UInt(id);
            w.Bool(stashed);
        }

        public static void Reset(NetWriter w) => w.Byte((byte)MsgType.ItemsReset);

        public static void State(NetWriter w, uint id, string state)
        {
            w.Byte((byte)MsgType.ItemState);
            w.UInt(id);
            w.String(state);
        }

        public static void Rest(NetWriter w, uint id, ItemPlace place, string state)
        {
            w.Byte((byte)MsgType.ItemRest);
            w.UInt(id);
            place.Write(w);
            w.String(state);
        }

        public static void Hand(NetWriter w, uint id, bool inHand, int slot, bool locked)
        {
            w.Byte((byte)MsgType.ItemHand);
            w.UInt(id);
            w.Bool(inHand);
            w.Int(slot);
            w.Bool(locked);
        }

        public static void Owner(NetWriter w, uint id, byte owner, ItemPlace place, string state)
        {
            w.Byte((byte)MsgType.ItemOwner);
            w.UInt(id);
            w.Byte(owner);
            place.Write(w);
            w.String(state);
        }
    }

    /// <summary>Places of moving items (unreliable): those a player simulates.</summary>
    public sealed class ItemPoses
    {
        public const int Max = 64;

        public readonly List<(uint id, ItemPlace place)> Poses = new List<(uint, ItemPlace)>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ItemPoses);
            w.Byte((byte)Poses.Count);
            foreach (var (id, place) in Poses)
            {
                w.UInt(id);
                place.Write(w);
            }
        }

        public static ItemPoses Read(NetReader r)
        {
            var m = new ItemPoses();
            int n = r.Byte();
            if (n > Max)
            {
                throw new MalformedMessageException($"{n} item poses");
            }
            for (int i = 0; i < n; i++)
            {
                m.Poses.Add((r.UInt(), ItemPlace.Read(r)));
            }
            return m;
        }
    }

    public sealed class ItemHost
    {
        private sealed class Record
        {
            public ItemInfo Info;

            /// <summary>Its owner is holding it or letting it settle (a host-owned item at rest is free).</summary>
            public bool Held;

            /// <summary>
            /// In a guest's hand: the entry that guest's inventory gets for it if the guest leaves
            /// now (its key, slot and lock; prefab and state are <see cref="Info"/>'s), and the
            /// guest's key. Null otherwise.
            /// </summary>
            public StashedItem Hand;
            public string HandOf;
        }

        private readonly Dictionary<uint, Record> items = new Dictionary<uint, Record>();
        private readonly Dictionary<string, Dictionary<string, StashedItem>> inventories = new Dictionary<string, Dictionary<string, StashedItem>>();

        /// <summary>The most items one player's inventory keeps here.</summary>
        public const int MaxInventory = 256;

        /// <summary>The most prefab names remembered as once a player's.</summary>
        public const int MaxHad = 1024;

        /// <summary>How often a held item's changed state (a shovel's coal) goes to the kept inventory, s.</summary>
        public const double KeepStateInterval = 10;

        /// <summary>By player key, the prefabs of every item that was ever in the player's inventory.</summary>
        private readonly Dictionary<string, HashSet<string>> had = new Dictionary<string, HashSet<string>>();

        /// <summary>Players whose inventory an older build kept (no record of what they have had), until they get it back.</summary>
        private readonly HashSet<string> untidy = new HashSet<string>();

        /// <summary>Guests whose held item's state changed since their inventory was last kept.</summary>
        private readonly HashSet<string> staleHands = new HashSet<string>();
        private double nextKeep;

        /// <summary>The most items the shared lost and found keeps.</summary>
        public const int MaxLost = 1024;

        private readonly Dictionary<string, StashedItem> lost = new Dictionary<string, StashedItem>();

        /// <summary>The shared lost and found's items now.</summary>
        public IReadOnlyCollection<StashedItem> Lost => lost.Values;

        /// <summary>A player's inventory changed (the game keeps it in the world save).</summary>
        public event Action<string> InventoryChanged;

        /// <summary>Hosting: the inventories kept from earlier sessions.</summary>
        public void LoadInventory(string playerKey, IEnumerable<StashedItem> stashed, IEnumerable<string> everHad = null)
        {
            var inv = new Dictionary<string, StashedItem>();
            foreach (var s in stashed ?? Enumerable.Empty<StashedItem>())
            {
                if (s != null && !string.IsNullOrEmpty(s.Key) && !string.IsNullOrEmpty(s.Prefab))
                {
                    inv[s.Key] = s;
                    Had(playerKey, s.Prefab);
                }
            }
            foreach (var prefab in everHad ?? Enumerable.Empty<string>())
            {
                Had(playerKey, prefab);
            }
            inventories[playerKey] = inv;
            if (everHad == null)
            {
                untidy.Add(playerKey);
            }
        }

        public IReadOnlyList<StashedItem> InventoryOf(string playerKey) =>
            inventories.TryGetValue(playerKey, out var inv) ? inv.Values.ToList() : new List<StashedItem>();

        /// <summary>
        /// What a player gets back on their return if the session ended now: their inventory and
        /// what is in their hand, as the game's own save counts a held item as the player's.
        /// </summary>
        public IReadOnlyList<StashedItem> KeptOf(string playerKey) =>
            InventoryOf(playerKey).Concat(items.Values.Where(r => r.Hand != null && r.HandOf == playerKey).Select(HandEntry)).Take(MaxInventory).ToList();

        /// <summary>The prefabs of every item a player has had in their inventory.</summary>
        public IReadOnlyCollection<string> HadBy(string playerKey) =>
            had.TryGetValue(playerKey, out var set) ? set.ToList() : new List<string>();

        /// <summary>A networked item is in a guest's hand: kept with the guest's inventory, so the host's save leaves it out.</summary>
        public bool InGuestsHand(uint id) => items.TryGetValue(id, out var r) && r.Hand != null;

        private void Had(string playerKey, string prefab)
        {
            if (string.IsNullOrEmpty(prefab) || prefab.Length > ItemInfo.MaxPrefab)
            {
                return;
            }
            if (!had.TryGetValue(playerKey, out var set))
            {
                had[playerKey] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            if (set.Count < MaxHad)
            {
                set.Add(prefab);
            }
        }

        private static StashedItem HandEntry(Record r)
        {
            var s = r.Hand.Clone();
            s.Prefab = r.Info.Prefab;
            s.State = r.Info.State;
            return s;
        }

        private void SetHand(Record r, PlayerInfo player, StashedItem hand)
        {
            if (hand == null && r.Hand == null)
            {
                return;
            }
            string of = hand != null ? player.Key : r.HandOf;
            r.Hand = hand;
            r.HandOf = hand != null ? player.Key : null;
            InventoryChanged?.Invoke(of);
        }

        private readonly ILog log;
        private readonly Action<byte, Channel, byte[]> sendTo;
        private readonly Action<Channel, byte[], byte> broadcast;
        private readonly NetWriter writer = new NetWriter(1024);
        private uint next = 1;
        private IItemWorld world;
        private double nextWatch;

        /// <summary>How often the host looks for its free items that moved on their own, and how far counts.</summary>
        public const double WatchInterval = 0.5;
        public const float Drift = 0.05f, TurnDot = 0.999f;

        internal ItemHost(ILog log, Action<byte, Channel, byte[]> sendTo, Action<Channel, byte[], byte> broadcast)
        {
            this.log = log;
            this.sendTo = sendTo;
            this.broadcast = broadcast;
        }

        public int Count => items.Count;

        public bool TryGet(uint id, out ItemInfo item, out bool held)
        {
            item = null;
            held = false;
            if (!items.TryGetValue(id, out var r))
            {
                return false;
            }
            item = r.Info.Clone();
            held = r.Held;
            return true;
        }

        private byte[] Bytes(Action<NetWriter> write)
        {
            writer.Reset();
            write(writer);
            return writer.ToArray();
        }

        /// <summary>Hosting starts: the host's world items get NetIds. Returns those in the host player's hand.</summary>
        internal List<uint> Adopt(IItemWorld world)
        {
            this.world = world;
            var held = new List<uint>();
            foreach (var (handle, item) in world.Existing().ToList())
            {
                var info = item.Clone();
                info.Id = next++;
                info.Owner = HostSession.HostId;
                items[info.Id] = new Record { Info = info };
                world.Bind(handle, info.Id);
                if (world.IsHeld(info.Id))
                {
                    held.Add(info.Id);
                }
            }
            foreach (var s in world.ExistingLost().ToList())
            {
                if (s != null && !string.IsNullOrEmpty(s.Key) && !string.IsNullOrEmpty(s.Prefab) && lost.Count < MaxLost)
                {
                    lost[s.Key] = s;
                }
            }
            log.Info($"items: {items.Count} networked, {lost.Count} in lost and found{(held.Count > 0 ? $", {held.Count} in the host's hand" : "")}");
            return held;
        }

        internal void Join(PlayerInfo player)
        {
            sendTo(player.Id, Channel.Reliable, Bytes(ItemMessages.Reset));
            foreach (var r in items.Values)
            {
                sendTo(player.Id, Channel.Reliable, Bytes(new ItemSpawned { Item = r.Info }.Write));
            }
            sendTo(player.Id, Channel.Reliable, Bytes(w => WriteLost(w, LostAndFoundOp.List, lost.Values.ToList())));
            // A player known here gets an empty inventory too: one who left with nothing in their
            // pockets is not new (a new player gets the whole starting kit).
            if (KeepsInventory(player) && inventories.ContainsKey(player.Key))
            {
                var inv = InventoryOf(player.Key);
                var prefabs = HadBy(player.Key);
                bool tidy = untidy.Remove(player.Key);
                sendTo(player.Id, Channel.Reliable, Bytes(w =>
                {
                    w.Byte((byte)MsgType.ItemInventory);
                    w.UShort((ushort)inv.Count);
                    foreach (var s in inv)
                    {
                        s.Write(w);
                    }
                    w.UShort((ushort)prefabs.Count);
                    foreach (var prefab in prefabs)
                    {
                        w.String(prefab);
                    }
                    w.Bool(tidy);
                }));
            }
        }

        internal static void WriteLost(NetWriter w, LostAndFoundOp op, IReadOnlyList<StashedItem> list = null, StashedItem item = null, string key = null)
        {
            w.Byte((byte)MsgType.LostAndFound);
            w.Byte((byte)op);
            switch (op)
            {
                case LostAndFoundOp.List:
                    w.UShort((ushort)list.Count);
                    foreach (var s in list)
                    {
                        s.Write(w);
                    }
                    break;
                case LostAndFoundOp.Added:
                    item.Write(w);
                    break;
                case LostAndFoundOp.Removed:
                    w.String(key);
                    break;
            }
        }

        internal static List<StashedItem> ReadLostList(NetReader r)
        {
            int n = r.UShort();
            if (n > MaxLost)
            {
                throw new MalformedMessageException($"{n} items in lost and found");
            }
            var list = new List<StashedItem>();
            for (int i = 0; i < n; i++)
            {
                list.Add(StashedItem.Read(r));
            }
            return list;
        }

        internal static List<StashedItem> ReadInventory(NetReader r)
        {
            int n = r.UShort();
            if (n > MaxInventory)
            {
                throw new MalformedMessageException($"{n} items in an inventory");
            }
            var list = new List<StashedItem>();
            for (int i = 0; i < n; i++)
            {
                list.Add(StashedItem.Read(r));
            }
            return list;
        }

        internal static List<string> ReadHad(NetReader r)
        {
            int n = r.UShort();
            if (n > MaxHad)
            {
                throw new MalformedMessageException($"{n} prefabs in an inventory's history");
            }
            var list = new List<string>();
            for (int i = 0; i < n; i++)
            {
                string prefab = r.String();
                ItemInfo.Check(prefab, null);
                list.Add(prefab);
            }
            return list;
        }

        private bool KeepsInventory(PlayerInfo player) => player.Id != HostSession.HostId && !string.IsNullOrEmpty(player.Key);

        internal RequestResult Stash(PlayerInfo player, NetReader args)
        {
            uint id = args.UInt();
            var stashed = StashedItem.Read(args);
            if (items.TryGetValue(id, out var r))
            {
                if (r.Info.Owner != player.Id && (r.Held || r.Info.Owner != HostSession.HostId))
                {
                    return RequestResult.Refuse("someone else has it");
                }
                items.Remove(id);
                broadcast(Channel.Reliable, Bytes(w => ItemMessages.Removed(w, id, true)), player.Id);
            }
            if (KeepsInventory(player))
            {
                if (!inventories.TryGetValue(player.Key, out var inv))
                {
                    inventories[player.Key] = inv = new Dictionary<string, StashedItem>();
                }
                if (inv.Count >= MaxInventory && !inv.ContainsKey(stashed.Key))
                {
                    return RequestResult.Refuse("that inventory is full");
                }
                inv[stashed.Key] = stashed;
                Had(player.Key, stashed.Prefab);
                InventoryChanged?.Invoke(player.Key);
            }
            return RequestResult.Accept();
        }

        internal RequestResult Create(PlayerInfo player, NetReader args)
        {
            string prefab = args.String(), state = args.String();
            var place = ItemPlace.Read(args);
            string fromInventory = args.String();
            string fromLost = args.String();
            ItemInfo.Check(prefab, state);
            if (fromLost != null)
            {
                if (!lost.Remove(fromLost))
                {
                    return RequestResult.Refuse("someone else took it from lost and found");
                }
                broadcast(Channel.Reliable, Bytes(w => WriteLost(w, LostAndFoundOp.Removed, key: fromLost)), player.Id);
            }
            var info = new ItemInfo { Id = next++, Prefab = prefab, State = state, Place = place, Owner = player.Id };
            var rec = new Record { Info = info, Held = true };
            items[info.Id] = rec;
            if (fromInventory != null && KeepsInventory(player) && inventories.TryGetValue(player.Key, out var inv) && inv.TryGetValue(fromInventory, out var entry))
            {
                // Out of the pockets into the hand: still the player's until their game says it is
                // not in hand (it does either way, ItemReplica.ReportHands).
                inv.Remove(fromInventory);
                SetHand(rec, player, entry.Clone());
            }
            broadcast(Channel.Reliable, Bytes(new ItemSpawned { Item = info }.Write), player.Id);
            var w = new NetWriter();
            w.UInt(info.Id);
            return RequestResult.Accept(w.ToArray());
        }

        internal RequestResult Claim(PlayerInfo player, NetReader args)
        {
            uint id = args.UInt();
            if (!items.TryGetValue(id, out var r))
            {
                return RequestResult.Refuse("that item is gone");
            }
            if (r.Info.Owner != player.Id && (r.Held || r.Info.Owner != HostSession.HostId))
            {
                return RequestResult.Refuse("someone else has it");
            }
            r.Held = true;
            if (r.Info.Owner != player.Id)
            {
                r.Info.Owner = player.Id;
                broadcast(Channel.Reliable, Bytes(w => ItemMessages.Owner(w, id, player.Id, r.Info.Place, null)), player.Id);
            }
            return RequestResult.Accept();
        }

        internal RequestResult Destroy(PlayerInfo player, NetReader args)
        {
            uint id = args.UInt();
            bool kept = args.Bool();
            if (!items.TryGetValue(id, out var r))
            {
                return RequestResult.Accept();
            }
            if (r.Info.Owner != player.Id && (r.Held || r.Info.Owner != HostSession.HostId))
            {
                return RequestResult.Refuse("someone else has it");
            }
            items.Remove(id);
            broadcast(Channel.Reliable, Bytes(w => ItemMessages.Removed(w, id, kept)), player.Id);
            return RequestResult.Accept();
        }

        internal RequestResult Unstash(PlayerInfo player, NetReader args)
        {
            string key = args.String();
            StashedItem.CheckKey(key);
            if (KeepsInventory(player) && inventories.TryGetValue(player.Key, out var inv) && inv.Remove(key))
            {
                InventoryChanged?.Invoke(player.Key);
            }
            return RequestResult.Accept();
        }

        internal RequestResult Lose(PlayerInfo player, NetReader args)
        {
            uint id = args.UInt();
            var entry = StashedItem.Read(args);
            if (items.TryGetValue(id, out var r))
            {
                if (r.Info.Owner != player.Id && (r.Held || r.Info.Owner != HostSession.HostId))
                {
                    return RequestResult.Refuse("someone else has it");
                }
                items.Remove(id);
                broadcast(Channel.Reliable, Bytes(w => ItemMessages.Removed(w, id, true)), player.Id);
            }
            if (lost.Count >= MaxLost && !lost.ContainsKey(entry.Key))
            {
                log.Warn($"lost and found full: {entry.Prefab} kept only by player {player.Id}");
                return RequestResult.Refuse("the lost and found is full");
            }
            entry.Slot = -1;
            lost[entry.Key] = entry;
            broadcast(Channel.Reliable, Bytes(w => WriteLost(w, LostAndFoundOp.Added, item: entry)), player.Id);
            return RequestResult.Accept();
        }

        /// <summary>A message from a player about items; false if it is not one.</summary>
        internal bool FromPlayer(PlayerInfo player, MsgType type, NetReader r)
        {
            switch (type)
            {
                case MsgType.ItemPoses:
                    var poses = ItemPoses.Read(r);
                    var relay = new ItemPoses();
                    foreach (var (id, place) in poses.Poses)
                    {
                        if (items.TryGetValue(id, out var rec) && rec.Info.Owner == player.Id)
                        {
                            rec.Info.Place = place;
                            relay.Poses.Add((id, place));
                        }
                    }
                    if (relay.Poses.Count > 0)
                    {
                        broadcast(Channel.Unreliable, Bytes(relay.Write), player.Id);
                    }
                    return true;
                case MsgType.ItemRest:
                    uint restId = r.UInt();
                    var restPlace = ItemPlace.Read(r);
                    string restState = r.String();
                    ItemInfo.Check("x", restState);
                    if (items.TryGetValue(restId, out var resting) && resting.Info.Owner == player.Id)
                    {
                        resting.Info.Place = restPlace;
                        resting.Info.State = restState ?? resting.Info.State;
                        resting.Info.Owner = HostSession.HostId;
                        resting.Held = false;
                        SetHand(resting, player, null);
                        broadcast(Channel.Reliable, Bytes(w => ItemMessages.Owner(w, restId, HostSession.HostId, restPlace, resting.Info.State)), player.Id);
                    }
                    return true;
                case MsgType.ItemState:
                    uint stateId = r.UInt();
                    string state = r.String();
                    ItemInfo.Check("x", state);
                    // From its holder, or from anyone while nobody holds it (a container's contents
                    // changed by a player who opened it where it lies).
                    if (items.TryGetValue(stateId, out var changed) && (changed.Info.Owner == player.Id || !changed.Held))
                    {
                        changed.Info.State = state;
                        if (changed.Hand != null)
                        {
                            staleHands.Add(changed.HandOf);
                        }
                        broadcast(Channel.Reliable, Bytes(w => ItemMessages.State(w, stateId, state)), player.Id);
                    }
                    return true;
                case MsgType.ItemHand:
                    uint handId = r.UInt();
                    bool inHand = r.Bool();
                    int slot = r.Int();
                    bool locked = r.Bool();
                    if (KeepsInventory(player) && items.TryGetValue(handId, out var hand) && hand.Info.Owner == player.Id)
                    {
                        SetHand(hand, player, !inHand ? null : new StashedItem { Key = hand.Hand?.Key ?? Guid.NewGuid().ToString("N"), Slot = slot, Locked = locked });
                    }
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Bring held items up to date before a world save, even between periodic updates.</summary>
        public void FlushHeldState()
        {
            foreach (var key in staleHands.ToList())
            {
                InventoryChanged?.Invoke(key);
            }
            staleHands.Clear();
        }

        /// <summary>
        /// The host's free items that its physics moved (knocked, sliding in a braking car) since
        /// their place went out: everyone gets the new place, and so does a joining player.
        /// </summary>
        internal void Watch(double now)
        {
            if (now >= nextKeep)
            {
                nextKeep = now + KeepStateInterval;
                FlushHeldState();
            }
            if (world == null || now < nextWatch)
            {
                return;
            }
            nextWatch = now + WatchInterval;
            var poses = new ItemPoses();
            foreach (var r in items.Values)
            {
                if (r.Held || r.Info.Owner != HostSession.HostId || !world.TryGetPlace(r.Info.Id, out var place, out _))
                {
                    continue;
                }
                var was = r.Info.Place;
                if (place.Car == was.Car && Vec3.Distance(place.Position, was.Position) < Drift && Math.Abs(Quat.Dot(place.Rotation, was.Rotation)) > TurnDot)
                {
                    continue;
                }
                r.Info.Place = place;
                poses.Poses.Add((r.Info.Id, place));
                if (poses.Poses.Count == ItemPoses.Max)
                {
                    broadcast(Channel.Reliable, Bytes(poses.Write), HostSession.HostId);
                    poses.Poses.Clear();
                }
            }
            if (poses.Poses.Count > 0)
            {
                broadcast(Channel.Reliable, Bytes(poses.Write), HostSession.HostId);
            }
        }

        /// <summary>
        /// Hosting ends: what each guest has in hand goes into their kept inventory. Returns those
        /// items, which the caller takes out of the host's world (messages no longer reach it).
        /// </summary>
        public IReadOnlyList<uint> PocketHands() =>
            items.Values.Where(r => r.Hand != null).Select(r => r.HandOf).Distinct().ToList().SelectMany(Pocket).ToList();

        /// <summary>A guest's held items into their kept inventory, as far as it has room; returns the items that left the world.</summary>
        private List<uint> Pocket(string playerKey)
        {
            var pocketed = new List<uint>();
            var held = items.Values.Where(r => r.Hand != null && r.HandOf == playerKey).ToList();
            if (held.Count == 0)
            {
                return pocketed;
            }
            if (!inventories.TryGetValue(playerKey, out var inv))
            {
                inventories[playerKey] = inv = new Dictionary<string, StashedItem>();
            }
            foreach (var r in held)
            {
                var entry = HandEntry(r);
                r.Hand = null;
                r.HandOf = null;
                if (inv.Count >= MaxInventory)
                {
                    log.Warn($"item {r.Info.Id} ({entry.Prefab}) stays in the world: the kept inventory is full");
                    continue;
                }
                inv[entry.Key] = entry;
                Had(playerKey, entry.Prefab);
                items.Remove(r.Info.Id);
                pocketed.Add(r.Info.Id);
                log.Info($"item {r.Info.Id} ({entry.Prefab}) was in the leaving player's hand: kept in their inventory");
            }
            staleHands.Remove(playerKey);
            InventoryChanged?.Invoke(playerKey);
            return pocketed;
        }

        internal void PlayerLeft(PlayerInfo player)
        {
            foreach (uint id in Pocket(player.Key))
            {
                broadcast(Channel.Reliable, Bytes(w => ItemMessages.Removed(w, id, true)), byte.MaxValue);
            }
            foreach (var r in items.Values.Where(x => x.Info.Owner == player.Id).ToList())
            {
                r.Hand = null;
                r.HandOf = null;
                r.Info.Owner = HostSession.HostId;
                r.Held = false;
                broadcast(Channel.Reliable, Bytes(w => ItemMessages.Owner(w, r.Info.Id, HostSession.HostId, r.Info.Place, r.Info.State)), byte.MaxValue);
            }
        }
    }

    /// <summary>
    /// One machine's items: claims what its player grabs, sends the places of what it simulates,
    /// hands an item back to the host once it settles, and follows everyone else's.
    /// </summary>
    public sealed class ItemReplica
    {
        public const double PoseInterval = 1.0 / 15, StateInterval = 0.5, SettleLimit = 10;

        private readonly RequestClient requests;
        private readonly Action<Channel, byte[]> uplink;
        private readonly Func<byte> playerId;
        private readonly ILog log;
        private readonly HashSet<uint> owned = new HashSet<uint>();
        private readonly Dictionary<uint, double> settling = new Dictionary<uint, double>();
        private readonly Dictionary<uint, string> sentState = new Dictionary<uint, string>();

        /// <summary>Guest: the slot and lock the host last heard for each owned item in this hand. Slot -2: the host took the item as in hand without hearing it from here.</summary>
        private readonly Dictionary<uint, (int slot, bool locked)> sentHands = new Dictionary<uint, (int, bool)>();
        private readonly NetWriter writer = new NetWriter(1024);
        private IItemWorld world;
        private double now, nextPose, nextState;

        internal ItemReplica(RequestClient requests, Action<Channel, byte[]> uplink, Func<byte> playerId, ILog log)
        {
            this.requests = requests;
            this.uplink = uplink;
            this.playerId = playerId;
            this.log = log;
        }

        /// <summary>Items this machine simulates for its player (held or settling).</summary>
        public IReadOnlyCollection<uint> Owned => owned;

        public IItemWorld World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalCreated -= OnCreated;
                    world.LocalDestroyed -= OnDestroyed;
                    world.LocalStashed -= OnStashed;
                    world.LocalGrabbed -= OnGrabbed;
                    world.LocalReleased -= OnReleased;
                    world.LocalChanged -= OnChanged;
                    world.LocalContained -= OnContained;
                    world.LocalUnstashed -= OnUnstashed;
                    world.LocalLost -= OnLost;
                }
                world = value;
                if (world != null)
                {
                    world.LocalCreated += OnCreated;
                    world.LocalDestroyed += OnDestroyed;
                    world.LocalStashed += OnStashed;
                    world.LocalGrabbed += OnGrabbed;
                    world.LocalReleased += OnReleased;
                    world.LocalChanged += OnChanged;
                    world.LocalContained += OnContained;
                    world.LocalUnstashed += OnUnstashed;
                    world.LocalLost += OnLost;
                }
            }
        }

        private byte[] Bytes(Action<NetWriter> write)
        {
            writer.Reset();
            write(writer);
            return writer.ToArray();
        }

        private void OnCreated(int handle, ItemInfo item, string fromInventory, string fromLost)
        {
            var w = new NetWriter();
            w.String(item.Prefab);
            w.String(item.State);
            item.Place.Write(w);
            w.String(fromInventory);
            w.String(fromLost);
            requests.Send(RequestKind.ItemCreate, w.ToArray(), r =>
            {
                if (!r.Ok || r.Result == null || r.Result.Length < 4)
                {
                    if (fromLost != null)
                    {
                        // Taken from lost and found by someone else first: this copy goes.
                        log.Info($"item {item.Prefab}: {r.Reason}");
                        world?.Discard(handle);
                        return;
                    }
                    log.Warn($"item {item.Prefab} not networked: {r.Reason}");
                    return;
                }
                uint id = new NetReader(r.Result).UInt();
                world?.Bind(handle, id);
                owned.Add(id);
                settling[id] = now;
                if (fromInventory != null)
                {
                    // The host takes it as in hand: it hears the truth either way.
                    sentHands[id] = (-2, false);
                }
            });
        }

        private void OnDestroyed(uint id) => Destroy(id, false);

        private void OnContained(uint id) => Destroy(id, true);

        private void Destroy(uint id, bool kept)
        {
            owned.Remove(id);
            settling.Remove(id);
            sentState.Remove(id);
            sentHands.Remove(id);
            var w = new NetWriter();
            w.UInt(id);
            w.Bool(kept);
            requests.Send(RequestKind.ItemDestroy, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"item {id} not destroyed for everyone: {r.Reason}");
                }
            });
        }

        private void OnStashed(uint id, StashedItem stashed)
        {
            owned.Remove(id);
            settling.Remove(id);
            sentState.Remove(id);
            sentHands.Remove(id);
            var w = new NetWriter();
            w.UInt(id);
            stashed.Write(w);
            requests.Send(RequestKind.ItemStash, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"item {id} not kept in the inventory: {r.Reason}");
                }
            });
        }

        private void OnLost(uint id, StashedItem entry)
        {
            owned.Remove(id);
            settling.Remove(id);
            sentState.Remove(id);
            sentHands.Remove(id);
            var w = new NetWriter();
            w.UInt(id);
            entry.Write(w);
            requests.Send(RequestKind.ItemLose, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"item {id} not in the shared lost and found: {r.Reason}");
                }
            });
        }

        private void OnChanged(uint id)
        {
            string state = world?.GetState(id);
            if (state == null)
            {
                return;
            }
            sentState[id] = state;
            uplink(Channel.Reliable, Bytes(w => ItemMessages.State(w, id, state)));
        }

        private void OnUnstashed(string key)
        {
            var w = new NetWriter();
            w.String(key);
            requests.Send(RequestKind.ItemUnstash, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"inventory entry {key} not ended: {r.Reason}");
                }
            });
        }

        /// <summary>An item already in this player's hand as the session starts: held, as if grabbed now.</summary>
        internal void HeldAtStart(uint id) => OnGrabbed(id);

        private void OnGrabbed(uint id)
        {
            owned.Add(id);
            settling.Remove(id);
            var w = new NetWriter();
            w.UInt(id);
            requests.Send(RequestKind.ItemClaim, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    owned.Remove(id);
                    settling.Remove(id);
                    sentHands.Remove(id);
                    world?.LetGo(id);
                    world?.SetSimulated(id, false);
                    log.Info($"item {id}: {r.Reason}");
                }
            });
        }

        private void OnReleased(uint id)
        {
            if (owned.Contains(id))
            {
                settling[id] = now;
            }
        }

        internal void Handle(MsgType type, NetReader r)
        {
            switch (type)
            {
                case MsgType.ItemsReset:
                    if (playerId() != HostSession.HostId)
                    {
                        Clear();
                        world?.ClearLocal();
                    }
                    break;
                case MsgType.ItemInventory:
                    var inventory = ItemHost.ReadInventory(r);
                    var had = ItemHost.ReadHad(r);
                    bool tidy = r.Bool();
                    if (playerId() != HostSession.HostId)
                    {
                        world?.GiveInventory(inventory, had, tidy);
                    }
                    break;
                case MsgType.LostAndFound:
                    var op = (LostAndFoundOp)r.Byte();
                    switch (op)
                    {
                        case LostAndFoundOp.List:
                            var list = ItemHost.ReadLostList(r);
                            if (playerId() != HostSession.HostId)
                            {
                                world?.SetLost(list);
                            }
                            break;
                        case LostAndFoundOp.Added:
                            world?.AddLost(StashedItem.Read(r));
                            break;
                        case LostAndFoundOp.Removed:
                            string key = r.String();
                            StashedItem.CheckKey(key);
                            world?.RemoveLost(key);
                            break;
                        default:
                            throw new MalformedMessageException($"lost and found op {op}");
                    }
                    break;
                case MsgType.ItemSpawned:
                    var spawned = ItemSpawned.Read(r).Item;
                    world?.Spawn(spawned, spawned.Owner == playerId());
                    break;
                case MsgType.ItemRemoved:
                    uint removed = r.UInt();
                    bool stashed = r.Bool();
                    owned.Remove(removed);
                    settling.Remove(removed);
                    sentHands.Remove(removed);
                    world?.Remove(removed, stashed);
                    break;
                case MsgType.ItemPoses:
                    foreach (var (poseId, posePlace) in ItemPoses.Read(r).Poses)
                    {
                        if (!owned.Contains(poseId) && world != null && !world.IsHeld(poseId))
                        {
                            world.Move(poseId, posePlace);
                        }
                    }
                    break;
                case MsgType.ItemState:
                    uint stateId = r.UInt();
                    string state = r.String();
                    if (!owned.Contains(stateId))
                    {
                        world?.SetState(stateId, state);
                    }
                    break;
                case MsgType.ItemOwner:
                    uint ownedId = r.UInt();
                    byte owner = r.Byte();
                    var place = ItemPlace.Read(r);
                    string ownerState = r.String();
                    bool mine = owner == playerId();
                    if (!mine)
                    {
                        owned.Remove(ownedId);
                        settling.Remove(ownedId);
                        sentHands.Remove(ownedId);
                        if (world != null && world.IsHeld(ownedId))
                        {
                            // Another player's now: out of this hand, or it would follow stuck in it.
                            world.LetGo(ownedId);
                        }
                    }
                    world?.Move(ownedId, place);
                    if (ownerState != null)
                    {
                        world?.SetState(ownedId, ownerState);
                    }
                    world?.SetSimulated(ownedId, mine);
                    break;
            }
        }

        /// <summary>Host time went back (the guest's clock re-seeded): poses and states go out at once; settling counts from now.</summary>
        internal void Rebase(double hostTime)
        {
            now = Math.Min(now, hostTime);
            nextPose = 0;
            nextState = 0;
            foreach (var id in settling.Keys.ToList())
            {
                settling[id] = Math.Min(settling[id], hostTime);
            }
        }

        internal void Tick(double hostNow)
        {
            now = hostNow;
            if (world == null || owned.Count == 0)
            {
                return;
            }
            if (playerId() != HostSession.HostId)
            {
                ReportHands();
            }
            if (now >= nextPose)
            {
                nextPose = now + PoseInterval;
                var poses = new ItemPoses();
                foreach (var id in owned.ToList())
                {
                    if (!world.TryGetPlace(id, out var place, out bool resting))
                    {
                        continue;
                    }
                    if (settling.ContainsKey(id) && world.IsHeld(id))
                    {
                        // Made straight into the hand (taken out of the inventory, a split out of a
                        // crate): no grab event came, so it is held from here, and settles once let go.
                        settling.Remove(id);
                    }
                    if (settling.TryGetValue(id, out var since) && (resting || now - since > SettleLimit))
                    {
                        // Settled: the item is the host's again, at this place.
                        owned.Remove(id);
                        settling.Remove(id);
                        sentState.Remove(id);
                        sentHands.Remove(id);
                        string state = world.GetState(id);
                        uplink(Channel.Reliable, Bytes(w => ItemMessages.Rest(w, id, place, state)));
                        if (playerId() != HostSession.HostId)
                        {
                            world.SetSimulated(id, false);
                        }
                        continue;
                    }
                    poses.Poses.Add((id, place));
                    if (poses.Poses.Count == ItemPoses.Max)
                    {
                        uplink(Channel.Unreliable, Bytes(poses.Write));
                        poses.Poses.Clear();
                    }
                }
                if (poses.Poses.Count > 0)
                {
                    uplink(Channel.Unreliable, Bytes(poses.Write));
                }
            }
            if (now >= nextState)
            {
                nextState = now + StateInterval;
                foreach (var id in owned)
                {
                    string state = world.GetState(id);
                    if (state != null && (!sentState.TryGetValue(id, out var last) || last != state))
                    {
                        sentState[id] = state;
                        uplink(Channel.Reliable, Bytes(w => ItemMessages.State(w, id, state)));
                    }
                }
            }
        }

        private void ReportHands()
        {
            foreach (var id in owned)
            {
                bool told = sentHands.TryGetValue(id, out var sent);
                bool inHand = world.TryGetHand(id, out int slot, out bool locked);
                if (inHand ? told && sent == (slot, locked) : !told)
                {
                    continue;
                }
                if (inHand)
                {
                    sentHands[id] = (slot, locked);
                }
                else
                {
                    sentHands.Remove(id);
                }
                uplink(Channel.Reliable, Bytes(w => ItemMessages.Hand(w, id, inHand, slot, locked)));
            }
        }

        internal void Clear()
        {
            owned.Clear();
            settling.Clear();
            sentState.Clear();
            sentHands.Clear();
        }
    }
}
