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
            moved.Remove(id);
            taken.Remove(id);
        }

        internal CarState Latest(uint id) => latest.TryGetValue(id, out var state) ? state : null;

        /// <summary>A car's fast state as of <paramref name="hostTime"/>; one that comes after a newer one is no news.</summary>
        internal void Observe(CarState state, double hostTime)
        {
            if (latest.TryGetValue(state.NetId, out var last) && last.Epoch == state.Epoch && taken.TryGetValue(state.NetId, out var at) && hostTime < at)
            {
                return;
            }
            latest[state.NetId] = state;
            taken[state.NetId] = hostTime;
        }

        private readonly Dictionary<uint, double> taken = new Dictionary<uint, double>();

        internal void Checkpoint(CarState state)
        {
            full[state.NetId] = (state, true);
            // Its controls are as of now: states and checkpoints come in the order they were sent.
            moved.Remove(state.NetId);
        }

        /// <summary>
        /// Controls a guest owner changed since its last checkpoint. A train taken back from a lost
        /// owner starts from them, not from levers up to 5 s old.
        /// </summary>
        internal void Controls(ControlState state)
        {
            if (!moved.TryGetValue(state.Car, out var since) || since.Epoch != state.Epoch || since.Layout != state.Layout)
            {
                moved[state.Car] = since = new Moved { Epoch = state.Epoch, Layout = state.Layout };
            }
            foreach (var v in state.Values)
            {
                since.Values[v.Index] = v.Value;
            }
            since.Acks = state.Acks.ToList();
        }

        private sealed class Moved
        {
            public uint Epoch, Layout;
            public readonly Dictionary<int, float> Values = new Dictionary<int, float>();
            public List<(byte player, uint seq)> Acks = new List<(byte, uint)>();
        }

        private readonly Dictionary<uint, Moved> moved = new Dictionary<uint, Moved>();

        internal void Granted(CarState state, bool toGuest)
        {
            // The new owner's clock may run behind: whatever it sends first is newer than this.
            latest[state.NetId] = state;
            taken.Remove(state.NetId);
            moved.Remove(state.NetId);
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
                state.Complete = checkpoint.Complete;
                state.AuxReservoir = checkpoint.AuxReservoir;
                state.ControlReservoir = checkpoint.ControlReservoir;
                state.SimState = checkpoint.SimState;
                state.EngineState = checkpoint.EngineState;
                state.Controls = checkpoint.Controls;
                state.ControlLayout = checkpoint.ControlLayout;
                state.ControlAcks = checkpoint.ControlAcks;
                if (state.Controls != null && moved.TryGetValue(id, out var since) && since.Epoch == state.Epoch && since.Layout == state.ControlLayout)
                {
                    state.Controls = (float[])state.Controls.Clone();
                    foreach (var kv in since.Values)
                    {
                        if (kv.Key < state.Controls.Length)
                        {
                            state.Controls[kv.Key] = kv.Value;
                        }
                    }
                    state.ControlAcks = since.Acks.ToList();
                }
                if (saved.fromOwner)
                {
                    CheckpointsUsed++;
                }
            }
            return state;
        }
    }
}
