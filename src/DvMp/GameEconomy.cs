using System;
using System.Collections.Generic;
using System.Linq;
using DV.InventorySystem;
using DV.Shops;
using DV.ThingTypes;
using DV.Utils;
using DvMp.Core.Session;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace DvMp
{
    public sealed class GameEconomy : IEconomy, IDisposable
    {
        private readonly bool isHost;
        private readonly Inventory wallet;
        private readonly LicenseManager licenses;
        private bool applying;

        /// <summary>This machine's shared career while a session runs (the patches below read it).</summary>
        private static GameEconomy active;

        public GameEconomy(bool isHost)
        {
            this.isHost = isHost;
            active = this;
            wallet = SingletonBehaviour<Inventory>.Instance;
            licenses = SingletonBehaviour<LicenseManager>.Instance;
            wallet.MoneyChanged += OnMoneyChanged;
            licenses.LicenseAcquired += OnGeneral;
            licenses.JobLicenseAcquired += OnJob;
            licenses.GarageUnlocked += OnGarage;
        }

        private Inventory Wallet => wallet;

        private LicenseManager Manager => licenses;

        public double Money => Wallet.PlayerMoney;

        public LicenseSet Licenses() => new LicenseSet
        {
            General = Manager.GetGeneralAcquiredLicenses().Where(l => l != null).Select(l => l.id).ToList(),
            Job = Manager.GetAcquiredJobLicenses().Where(l => l != null).Select(l => l.id).ToList(),
            Garages = Manager.GetUnlockedGarages().Where(g => g != null).Select(g => g.id).ToList(),
        };

        public bool AddMoney(double amount) => amount >= 0 ? Wallet.AddMoney(amount) : Wallet.RemoveMoney(-amount);

        public const string OwedKey = "DvMp_owed_money";

        private static SaveGameData SaveData => SingletonBehaviour<SaveGameManager>.Instance?.data;

        /// <summary>
        /// The shared wallet's money owed, in the game's save data: the game writes that with its
        /// next save, and a save without the key owes nothing. The host session reads it as hosting
        /// starts and sets it as it changes.
        /// </summary>
        public double Owed
        {
            get => SaveData?.GetDouble(OwedKey) is double owed && owed > 0 && !double.IsInfinity(owed) ? owed : 0;
            set
            {
                var data = SaveData;
                if (data == null)
                {
                    Main.Log.Warn($"no save data for the shared wallet's {value:0} owed");
                    return;
                }
                if (value > 0)
                {
                    data.SetDouble(OwedKey, value);
                }
                else
                {
                    data.RemoveData(OwedKey);
                }
            }
        }

        public bool Acquire(LicenseKind kind, string id)
        {
            var types = DV.Globals.G.Types;
            switch (kind)
            {
                case LicenseKind.General:
                    var general = types.generalLicenses.Find(l => l.id == id);
                    if (general == null)
                    {
                        return false;
                    }
                    Manager.AcquireGeneralLicense(general);
                    return true;
                case LicenseKind.Job:
                    var job = types.jobLicenses.Find(l => l.id == id);
                    if (job == null)
                    {
                        return false;
                    }
                    if (!Manager.IsJobLicenseAcquired(job))
                    {
                        Manager.AcquireJobLicense(job);
                    }
                    return true;
                default:
                    var garage = types.garages.Find(g => g.id == id);
                    if (garage == null)
                    {
                        return false;
                    }
                    Manager.UnlockGarage(garage);
                    return true;
            }
        }

        public void ApplyMoney(double money)
        {
            applying = true;
            try
            {
                Wallet.SetMoney(money);
            }
            finally
            {
                applying = false;
            }
        }

        public void ApplyLicenses(LicenseSet host)
        {
            applying = true;
            try
            {
                var mine = Licenses();
                foreach (var kind in new[] { LicenseKind.General, LicenseKind.Job, LicenseKind.Garage })
                {
                    foreach (var id in host.Of(kind).Except(mine.Of(kind)))
                    {
                        Acquire(kind, id);
                    }
                }
                var types = DV.Globals.G.Types;
                foreach (var id in mine.General.Except(host.General))
                {
                    Manager.RemoveGeneralLicense(types.generalLicenses.Find(l => l.id == id));
                }
                var extraJobs = mine.Job.Except(host.Job).Select(id => types.jobLicenses.Find(l => l.id == id)).Where(l => l != null).ToList();
                if (extraJobs.Count > 0)
                {
                    Manager.RemoveJobLicense(extraJobs);
                }
            }
            finally
            {
                applying = false;
            }
        }

        /// <summary>A guest session's career is on this machine.</summary>
        internal static bool GuestActive => active != null && !active.isHost;

        internal static void GuestBought(string prefab, int amount) => active?.LocalBought?.Invoke(prefab, amount);

        private static GlobalShopController Shops => SingletonBehaviour<GlobalShopController>.Instance;

        public ShopStock Stock()
        {
            if (Shops == null)
            {
                return null;
            }
            var stock = new ShopStock();
            foreach (var d in Shops.shopItemsData.Where(d => d?.item != null && !string.IsNullOrEmpty(d.item.ItemPrefabName)).OrderBy(d => d.item.ItemPrefabName, StringComparer.Ordinal))
            {
                stock.Items.Add((d.item.ItemPrefabName, d.allowedToHaveAmount, d.purchasedItems));
            }
            return stock;
        }

        public bool Bought(string prefab, int amount)
        {
            var d = Shops?.GetShopItemData(prefab);
            if (d == null)
            {
                return false;
            }
            d.purchasedItems += amount;
            Shops.Fire_GlobalShopDataChanged();
            return true;
        }

        public void ApplyStock(ShopStock stock)
        {
            if (Shops == null)
            {
                return;
            }
            foreach (var (prefab, allowed, purchased) in stock.Items)
            {
                var d = Shops.GetShopItemData(prefab);
                if (d != null)
                {
                    d.allowedToHaveAmount = allowed;
                    d.purchasedItems = purchased;
                }
            }
            Shops.Fire_GlobalShopDataChanged();
        }

        /// <summary>
        /// Host: shop items in guests' kept inventories are out of the shops while hosting
        /// (<paramref name="sign"/> 1 at the start), as the game counts its own player's items at load
        /// (<see cref="GlobalShopController.UpdateItemStocksOnGameLoad"/>); at the end (-1) they are
        /// uncounted, so hosting again in the same game counts them once.
        /// </summary>
        public int CountKept(IEnumerable<StashedItem> kept, int sign)
        {
            int n = 0;
            foreach (var s in kept)
            {
                var d = Shops?.GetShopItemData(s.Prefab);
                if (d == null || string.IsNullOrEmpty(s.State) || (sign > 0 ? d.purchasedItems >= d.allowedToHaveAmount : d.purchasedItems <= 0))
                {
                    continue;
                }
                try
                {
                    if (JObject.Parse(s.State).Value<bool?>(ShopRestocker.RESTOCK_SHOP_KEY) == true)
                    {
                        d.purchasedItems += sign;
                        n++;
                    }
                }
                catch (Newtonsoft.Json.JsonException)
                {
                }
            }
            if (n > 0)
            {
                Shops.Fire_GlobalShopDataChanged();
            }
            return n;
        }

        public event Action<double> MoneyChanged;
        public event Action LicensesChanged;
        public event Action<double> LocalMoney;
        public event Action<LicenseKind, string> LocalAcquired;
        public event Action<string, int> LocalBought;

        private void OnMoneyChanged(double before, double after)
        {
            if (isHost)
            {
                MoneyChanged?.Invoke(after);
            }
            else if (!applying)
            {
                LocalMoney?.Invoke(after - before);
            }
        }

        private void OnLicense(LicenseKind kind, string id)
        {
            if (isHost)
            {
                LicensesChanged?.Invoke();
            }
            else if (!applying)
            {
                LocalAcquired?.Invoke(kind, id);
            }
        }

        private void OnGeneral(GeneralLicenseType_v2 l) => OnLicense(LicenseKind.General, l?.id);

        private void OnJob(JobLicenseType_v2 l) => OnLicense(LicenseKind.Job, l?.id);

        private void OnGarage(GarageType_v2 g) => OnLicense(LicenseKind.Garage, g?.id);

        public void Dispose()
        {
            if (active == this)
            {
                active = null;
            }
            if (wallet != null)
            {
                wallet.MoneyChanged -= OnMoneyChanged;
            }
            if (licenses != null)
            {
                licenses.LicenseAcquired -= OnGeneral;
                licenses.JobLicenseAcquired -= OnJob;
                licenses.GarageUnlocked -= OnGarage;
            }
        }
    }

    /// <summary>A guest's game does not restock a shop: an item ends on the host, which restocks for everyone.</summary>
    [HarmonyPatch(typeof(GlobalShopController), nameof(GlobalShopController.Restock))]
    internal static class GuestShopsDoNotRestock
    {
        private static bool Prefix() => !GameEconomy.GuestActive;
    }

    /// <summary>A guest's purchase goes to the host's stock.</summary>
    [HarmonyPatch(typeof(GlobalShopController), nameof(GlobalShopController.AddItemToInstantiationQueue))]
    internal static class GuestPurchasesGoToTheHost
    {
        private static void Postfix(InventoryItemSpec boughtItemSpec, int amountBought)
        {
            if (GameEconomy.GuestActive && boughtItemSpec != null && amountBought > 0)
            {
                GameEconomy.GuestBought(boughtItemSpec.ItemPrefabName, amountBought);
            }
        }
    }
}
