using System.Collections.Generic;
using System.Linq;

namespace DvMp.Core.Session
{
    /// <summary>Where a car with a paid order stands on the host, for <see cref="PaidOrders{T}.Tick"/>.</summary>
    public enum PaidCar
    {
        /// <summary>Deleted, or not in the world any more.</summary>
        Gone,

        /// <summary>Another game simulates it and it still needs the order (a rerail: still derailed).</summary>
        Waiting,

        /// <summary>The host simulates it now and it still needs the order.</summary>
        Here,

        /// <summary>The host simulates it and the game is carrying something out on it (a rerail under way).</summary>
        Busy,

        /// <summary>It no longer needs the order: its owner carried it out.</summary>
        Done,
    }

    /// <summary>What becomes of a paid order at a tick.</summary>
    public enum PaidOutcome
    {
        /// <summary>The host carries it out itself (the car came to it): ended.</summary>
        CarryOut,

        /// <summary>Not carried out and no longer possible or awaited: the price goes back, once. Ended.</summary>
        Refund,

        /// <summary>Its owner carried it out: ended, paid.</summary>
        Done,
    }

    /// <summary>
    /// The host's paid orders on cars other games simulate (a guest's rerail, which the host
    /// checks and pays for and the car's owner carries out). Each order ends exactly once:
    /// done by the car's owner, carried out by the host if the car comes to it (its owner left
    /// before carrying it out), or refunded if the car is gone or the owner has not carried it
    /// out in time. A second order on the car waits until the first has ended.
    /// </summary>
    public sealed class PaidOrders<T>
    {
        public sealed class Order
        {
            public uint Car;
            public double Price;

            /// <summary>Until when its owner may carry it out (the clock passed to <see cref="Tick"/>).</summary>
            public double Until;

            public T What;
        }

        private readonly Dictionary<uint, Order> orders = new Dictionary<uint, Order>();

        public int Count => orders.Count;

        public bool Conflicts(uint car, System.Func<T, bool> overlaps) =>
            orders.Values.Any(order => order.Car != car && overlaps(order.What));

        public bool TryGet(uint car, out Order order) => orders.TryGetValue(car, out order);

        /// <summary>Forgets every order (a new session: its car numbers are new).</summary>
        public void Clear() => orders.Clear();

        /// <summary>A new order on <paramref name="car"/>; false (nothing kept) while one stands.</summary>
        public bool Add(uint car, double price, double until, T what)
        {
            if (orders.ContainsKey(car))
            {
                return false;
            }
            orders[car] = new Order { Car = car, Price = price, Until = until, What = what };
            return true;
        }

        /// <summary>The order on <paramref name="car"/> ends now (carried out, or done by its owner); false if there was none.</summary>
        public bool End(uint car, out Order order) => orders.TryGetValue(car, out order) && orders.Remove(car);

        /// <summary>The orders that end at <paramref name="now"/>, each with what becomes of it; they are removed.</summary>
        public List<(Order order, PaidOutcome outcome)> Tick(double now, System.Func<uint, PaidCar> status)
        {
            var ended = new List<(Order, PaidOutcome)>();
            foreach (var o in orders.Values.ToList())
            {
                PaidOutcome? outcome;
                switch (status(o.Car))
                {
                    case PaidCar.Gone:
                        outcome = PaidOutcome.Refund;
                        break;
                    case PaidCar.Done:
                        outcome = PaidOutcome.Done;
                        break;
                    case PaidCar.Here:
                        outcome = PaidOutcome.CarryOut;
                        break;
                    case PaidCar.Waiting:
                        outcome = now >= o.Until ? PaidOutcome.Refund : (PaidOutcome?)null;
                        break;
                    default:
                        outcome = null;
                        break;
                }
                if (outcome.HasValue)
                {
                    orders.Remove(o.Car);
                    ended.Add((o, outcome.Value));
                }
            }
            return ended;
        }
    }
}
