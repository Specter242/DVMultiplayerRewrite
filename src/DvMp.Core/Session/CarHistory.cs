using System.Collections.Generic;
using System.Linq;
using DvMp.Core.Replication;

namespace DvMp.Core.Session
{
    /// <summary>Host recovery data. Fast motion updates must never evict the last full simulation.</summary>
    internal sealed class CarHistory
    {
        private readonly Dictionary<uint, CarState> latest = new Dictionary<uint, CarState>();
        private readonly Dictionary<uint, (CarState state, bool fromOwner)> full = new Dictionary<uint, (CarState, bool)>();

        internal int CheckpointCount => full.Values.Count(c => c.fromOwner);
        internal int CheckpointsUsed { get; private set; }

        internal void Forget(uint id)
        {
            latest.Remove(id);
            full.Remove(id);
        }

        internal CarState Latest(uint id) => latest.TryGetValue(id, out var state) ? state : null;

        internal void Observe(CarState state) => latest[state.NetId] = state;

        internal void Checkpoint(CarState state) => full[state.NetId] = (state, true);

        internal void Granted(CarState state, bool toGuest)
        {
            Observe(state);
            if (toGuest)
            {
                // The owner may disappear before its first periodic checkpoint.
                full[state.NetId] = (state, false);
            }
            else
            {
                full.Remove(state.NetId);
            }
        }

        internal CarState Recover(uint id)
        {
            var state = Latest(id)?.Clone();
            if (state != null && full.TryGetValue(id, out var saved) && saved.state.Epoch == state.Epoch)
            {
                // Retain the newer snapshot's motion, pressures and damage. Only restore
                // the fields omitted from fast snapshots.
                var checkpoint = saved.state;
                state.AuxReservoir = checkpoint.AuxReservoir;
                state.ControlReservoir = checkpoint.ControlReservoir;
                state.SimState = checkpoint.SimState;
                state.Controls = checkpoint.Controls;
                state.ControlLayout = checkpoint.ControlLayout;
                state.ControlAcks = checkpoint.ControlAcks;
                if (saved.fromOwner)
                {
                    CheckpointsUsed++;
                }
            }
            return state;
        }
    }
}
