using System;
using System.Collections.Generic;

namespace DvMp.Core.Session
{
    internal sealed class ControlTrail
    {
        /// <summary>A reversal smaller than this is a hand's tremble on a lever, not a press.</summary>
        public const float Swing = 0.1f;

        /// <summary>Values of one control waiting at most; beyond it the oldest gives way.</summary>
        public const int MaxPerControl = 6;

        /// <summary>Impulses of one control waiting at most: one goes to each run of the simulation. Later ones are dropped.</summary>
        public const int MaxImpulses = 256;

        internal struct Step
        {
            public int Index;
            public float Value;
            public byte Sender;
            public uint Seq;
            public bool Impulse;

            /// <summary>Its place among the values of all cars: one loco's lever also moves the ones joined to it.</summary>
            public long Order;
        }

        private readonly List<Step> steps = new List<Step>();

        /// <summary>How many of them are impulses, by control.</summary>
        private readonly Dictionary<int, int> impulses = new Dictionary<int, int>();

        /// <summary>The value each control had before the first one waiting here.</summary>
        private readonly Dictionary<int, float> before = new Dictionary<int, float>();

        public int Count => steps.Count;

        public Step this[int i] => steps[i];

        /// <summary>Where the value of that <see cref="Step.Order"/> waits; -1 if it does not.</summary>
        public int IndexOf(long order)
        {
            // In order nearly always; only a move sent again sits behind later ones.
            int low = 0, high = steps.Count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (steps[mid].Order == order)
                {
                    return mid;
                }
                if (steps[mid].Order < order)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i].Order == order)
                {
                    return i;
                }
            }
            return -1;
        }

        public void Clear()
        {
            steps.Clear();
            before.Clear();
            impulses.Clear();
        }

        public void RemoveAt(int i)
        {
            if (!steps[i].Impulse)
            {
                before[steps[i].Index] = steps[i].Value;
            }
            else
            {
                impulses[steps[i].Index]--;
            }
            steps.RemoveAt(i);
        }

        /// <summary>Drops a control's waiting values (a newer one from elsewhere replaces them); its impulses stay.</summary>
        public void Drop(int index)
        {
            steps.RemoveAll(s => s.Index == index && !s.Impulse);
            before.Remove(index);
        }

        /// <summary>A departed player's values still count, but are nobody's to acknowledge.</summary>
        public void Disown(byte sender)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                if (s.Sender == sender && s.Seq != 0)
                {
                    s.Sender = 0;
                    s.Seq = 0;
                    steps[i] = s;
                }
            }
        }

        /// <summary>Sets what a control stands at now, where that is known better than from this trail.</summary>
        public void Standing(int index, float value)
        {
            foreach (var s in steps)
            {
                if (s.Index == index && !s.Impulse)
                {
                    return;
                }
            }
            before[index] = value;
        }

        public void Add(int index, float value, bool impulse = false, byte sender = 0, uint seq = 0, long order = 0)
        {
            var step = new Step { Index = index, Value = value, Sender = sender, Seq = seq, Impulse = impulse, Order = order };
            if (impulse)
            {
                impulses.TryGetValue(index, out int waiting);
                if (waiting < MaxImpulses)
                {
                    impulses[index] = waiting + 1;
                    steps.Add(step);
                }
                return;
            }
            int last = -1, earlier = -1, first = -1, count = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i].Index == index && !steps[i].Impulse)
                {
                    first = first < 0 ? i : first;
                    earlier = last;
                    last = i;
                    count++;
                }
            }
            if (last >= 0 && steps[last].Sender != sender)
            {
                // Another player's: taken out, it would count as applied before anything of it was.
                if (count >= MaxPerControl)
                {
                    steps.RemoveAt(first);
                }
            }
            else if (last >= 0)
            {
                float at = steps[last].Value;
                bool known = true;
                float from = 0;
                if (earlier >= 0)
                {
                    from = steps[earlier].Value;
                }
                else
                {
                    known = before.TryGetValue(index, out from);
                }
                if (value == at || (known ? !Turns(from, at, value) : Math.Abs(value - at) < Swing))
                {
                    steps.RemoveAt(last);
                }
                else if (count >= MaxPerControl)
                {
                    steps.RemoveAt(first);
                }
            }
            steps.Add(step);
        }

        /// <summary>The newest waiting value of a control, if any.</summary>
        public bool TryNewest(int index, out float value)
        {
            for (int i = steps.Count - 1; i >= 0; i--)
            {
                if (steps[i].Index == index && !steps[i].Impulse)
                {
                    value = steps[i].Value;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        /// <summary>The oldest input of a player still waiting; 0 for none.</summary>
        public uint OldestSeq(byte sender)
        {
            uint oldest = 0;
            foreach (var s in steps)
            {
                if (s.Seq != 0 && s.Sender == sender && (oldest == 0 || s.Seq < oldest))
                {
                    oldest = s.Seq;
                }
            }
            return oldest;
        }

        private static bool Turns(float from, float at, float to)
        {
            float there = at - from, back = to - at;
            return Math.Abs(there) >= Swing && Math.Abs(back) >= Swing && (there > 0) != (back > 0);
        }
    }
}
