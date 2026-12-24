using System;
using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public enum LicenseKind : byte
    {
        General = 0,
        Job = 1,
        Garage = 2,
    }

    public interface IEconomy
    {
        double Money { get; }

        /// <summary>Host: the licenses, job licenses and garages held now (IDs).</summary>
        LicenseSet Licenses();

        /// <summary>Host: adds (or with a negative amount, spends) money. False if the wallet cannot pay.</summary>
        bool AddMoney(double amount);

        /// <summary>
        /// Host: the wallet's money owed (<see cref="OwedMoney"/>), kept with the save: the host
        /// session sets it, and reads it back as hosting starts.
        /// </summary>
        double Owed { get; set; }

        /// <summary>Host: acquires a license or garage for everyone. False if there is no such one.</summary>
        bool Acquire(LicenseKind kind, string id);

        /// <summary>Guest: shows the host's wallet.</summary>
        void ApplyMoney(double money);

        /// <summary>Guest: holds exactly the host's licenses and garages.</summary>
        void ApplyLicenses(LicenseSet licenses);

        /// <summary>Host: the wallet changed (the new amount).</summary>
        event Action<double> MoneyChanged;

        /// <summary>Host: a license or garage was acquired.</summary>
        event Action LicensesChanged;

        /// <summary>Guest: this player's game spent or earned money (the amount, negative for spending).</summary>
        event Action<double> LocalMoney;

        /// <summary>Guest: this player's game acquired a license or garage.</summary>
        event Action<LicenseKind, string> LocalAcquired;

        /// <summary>Host: the shops' stock now (the host compares it with what it last sent).</summary>
        ShopStock Stock();

        /// <summary>Host: a guest bought items at a shop. False if no shop sells that prefab.</summary>
        bool Bought(string prefab, int amount);

        /// <summary>Guest: shows the host's stock.</summary>
        void ApplyStock(ShopStock stock);

        /// <summary>Guest: this player bought items at a shop (prefab, amount).</summary>
        event Action<string, int> LocalBought;
    }

    public sealed class ShopStock
    {
        /// <summary>More than the game sells.</summary>
        public const int MaxItems = 512;

        public readonly List<(string prefab, int allowed, int purchased)> Items = new List<(string, int, int)>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.ShopStock);
            w.UShort((ushort)Items.Count);
            foreach (var (prefab, allowed, purchased) in Items)
            {
                w.String(prefab);
                w.Int(allowed);
                w.Int(purchased);
            }
        }

        public static ShopStock Read(NetReader r)
        {
            int n = r.UShort();
            if (n > MaxItems)
            {
                throw new MalformedMessageException($"{n} shop items");
            }
            var m = new ShopStock();
            for (int i = 0; i < n; i++)
            {
                string prefab = r.String();
                if (string.IsNullOrEmpty(prefab) || prefab.Length > ItemInfo.MaxPrefab)
                {
                    throw new MalformedMessageException("shop item prefab");
                }
                m.Items.Add((prefab, r.Int(), r.Int()));
            }
            return m;
        }

        public bool SameAs(ShopStock o) => o != null && Items.SequenceEqual(o.Items);
    }

    public sealed class Wallet
    {
        public double Money;

        public double Owed;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Wallet);
            w.Double(Money);
            w.Double(Owed);
        }

        public static Wallet Read(NetReader r)
        {
            var m = new Wallet { Money = r.Double(), Owed = r.Double() };
            if (double.IsNaN(m.Money) || double.IsInfinity(m.Money) || double.IsNaN(m.Owed) || double.IsInfinity(m.Owed) || m.Owed < 0)
            {
                throw new MalformedMessageException("wallet");
            }
            return m;
        }
    }

    public static class OwedMoney
    {
        /// <summary>A spend of <paramref name="amount"/> from <paramref name="wallet"/>: what the wallet pays and what is owed.</summary>
        public static (double paid, double owed) Spend(double wallet, double amount)
        {
            double paid = Math.Max(0, Math.Min(wallet, amount));
            return (paid, amount - paid);
        }

        /// <summary>Of <paramref name="earned"/> money, what repays <paramref name="owed"/>.</summary>
        public static double Repays(double owed, double earned) => Math.Max(0, Math.Min(owed, earned));
    }

    public sealed class LicenseSet
    {
        /// <summary>More than the game has of any kind.</summary>
        public const int MaxPerKind = 1024;

        public List<string> General = new List<string>();
        public List<string> Job = new List<string>();
        public List<string> Garages = new List<string>();

        public List<string> Of(LicenseKind kind) => kind == LicenseKind.General ? General : kind == LicenseKind.Job ? Job : Garages;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.LicenseSet);
            foreach (var list in new[] { General, Job, Garages })
            {
                w.UShort((ushort)list.Count);
                foreach (var id in list)
                {
                    w.String(id);
                }
            }
        }

        public static LicenseSet Read(NetReader r)
        {
            var m = new LicenseSet();
            foreach (var list in new[] { m.General, m.Job, m.Garages })
            {
                int n = r.UShort();
                if (n > MaxPerKind)
                {
                    throw new MalformedMessageException($"{n} licenses");
                }
                for (int i = 0; i < n; i++)
                {
                    list.Add(r.String() ?? throw new MalformedMessageException("license ID"));
                }
            }
            return m;
        }

        public bool SameAs(LicenseSet o) =>
            o != null && General.OrderBy(x => x).SequenceEqual(o.General.OrderBy(x => x))
            && Job.OrderBy(x => x).SequenceEqual(o.Job.OrderBy(x => x))
            && Garages.OrderBy(x => x).SequenceEqual(o.Garages.OrderBy(x => x));
    }

    /// <summary>A guest's side of the shared career: shows the host's, sends its own changes there.</summary>
    public sealed class EconomyReplica
    {
        /// <summary>A single change beyond this is refused (more than the game's prices and pay).</summary>
        public const double MaxAmount = 100_000_000;

        private readonly RequestClient requests;
        private readonly ILog log;
        private readonly Func<bool> isGuest;
        private IEconomy world;

        public EconomyReplica(RequestClient requests, ILog log, Func<bool> isGuest)
        {
            this.requests = requests;
            this.log = log;
            this.isGuest = isGuest;
        }

        /// <summary>The host's wallet as last heard (guest).</summary>
        public double? HostMoney { get; private set; }

        /// <summary>What the shared wallet owes, as last heard (guest).</summary>
        public double HostOwed { get; private set; }

        /// <summary>Guest: the shared wallet owes more than before (what it owes now).</summary>
        public event Action<double> OwesMore;

        public IEconomy World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalMoney -= OnLocalMoney;
                    world.LocalAcquired -= OnLocalAcquired;
                    world.LocalBought -= OnLocalBought;
                }
                world = value;
                if (world != null)
                {
                    world.LocalMoney += OnLocalMoney;
                    world.LocalAcquired += OnLocalAcquired;
                    world.LocalBought += OnLocalBought;
                }
            }
        }

        private void OnLocalMoney(double amount)
        {
            if (!isGuest() || amount == 0 || double.IsNaN(amount) || Math.Abs(amount) > MaxAmount)
            {
                return;
            }
            var w = new NetWriter();
            w.Double(amount);
            requests.Send(RequestKind.Money, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"the host refused {amount:0}: {r.Reason}");
                }
            });
        }

        private void OnLocalAcquired(LicenseKind kind, string id)
        {
            if (!isGuest() || string.IsNullOrEmpty(id))
            {
                return;
            }
            var w = new NetWriter();
            w.Byte((byte)kind);
            w.String(id);
            requests.Send(RequestKind.License, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"the host refused {kind} {id}: {r.Reason}");
                }
            });
        }

        private void OnLocalBought(string prefab, int amount)
        {
            if (!isGuest() || string.IsNullOrEmpty(prefab) || amount <= 0)
            {
                return;
            }
            var w = new NetWriter();
            w.String(prefab);
            w.Int(amount);
            requests.Send(RequestKind.ShopBuy, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"the host refused the purchase of {amount} {prefab}: {r.Reason}");
                }
            });
        }

        internal void OnStock(ShopStock m)
        {
            if (isGuest())
            {
                world?.ApplyStock(m);
            }
        }

        internal void OnWallet(Wallet m)
        {
            if (!isGuest())
            {
                return;
            }
            HostMoney = m.Money;
            bool more = m.Owed > HostOwed;
            HostOwed = m.Owed;
            world?.ApplyMoney(m.Money);
            if (more)
            {
                OwesMore?.Invoke(m.Owed);
            }
        }

        internal void OnLicenses(LicenseSet m)
        {
            if (isGuest())
            {
                world?.ApplyLicenses(m);
            }
        }

        internal void Clear()
        {
            HostMoney = null;
            HostOwed = 0;
        }
    }
}
