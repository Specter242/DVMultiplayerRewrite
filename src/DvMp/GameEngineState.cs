using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LocoSim.Implementations;

namespace DvMp
{
    internal static class GameEngineState
    {
        /// <summary>One running value of a component, or of an object it owns.</summary>
        private sealed class Slot
        {
            public FieldInfo Owned;
            public FieldInfo Field;
        }

        private static readonly Dictionary<Type, Slot[]> Slots = new Dictionary<Type, Slot[]>();

        private static readonly AccessTools.FieldRef<DV.Simulation.Ports.TractionPortsFeeder, float> WheelRpmVelocity =
            AccessTools.FieldRefAccess<DV.Simulation.Ports.TractionPortsFeeder, float>("wheelRpmRefVel");

        private static readonly AccessTools.FieldRef<Port, float> PortValue = AccessTools.FieldRefAccess<Port, float>("value");
        private static readonly AccessTools.FieldRef<Port, float> PortBefore = AccessTools.FieldRefAccess<Port, float>("prevValue");
        private static readonly AccessTools.FieldRef<Port, Action<float>> PortUpdated = AccessTools.FieldRefAccess<Port, Action<float>>("ValueUpdatedInternally");

        /// <summary>Where the wheels stand, which every game turns by itself: taking the owner's would make the rods jump.</summary>
        private static bool OwnPose(FieldInfo f) =>
            f.DeclaringType == typeof(ReciprocatingSteamEngine) && (f.Name == "crankRotation" || f.Name == "prevCrankRotation");

        private static SimulationFlow Flow(TrainCar car) => car != null && car.SimController != null ? car.SimController.simFlow : null;

        /// <summary>Looks at the car's kinds of component now, while it loads, so that the first handoff does not.</summary>
        public static void Prepare(SimulationFlow flow)
        {
            foreach (var comp in flow.OrderedSimComps)
            {
                SlotsOf(comp.GetType());
            }
        }

        public static byte[] Capture(TrainCar car)
        {
            var flow = Flow(car);
            if (flow == null)
            {
                return null;
            }
            using (var stream = new MemoryStream(4096))
            using (var w = new BinaryWriter(stream))
            {
                w.Write(0u);
                uint schema = Walk(flow, port => w.Write(port.Value), (on, field) =>
                {
                    var value = field.GetValue(on);
                    if (value is float f)
                    {
                        w.Write(f);
                    }
                    else
                    {
                        w.Write(value is bool b ? b ? 1 : 0 : (int)value);
                    }
                });
                w.Flush();
                var data = stream.ToArray();
                BitConverter.GetBytes(schema).CopyTo(data, 0);
                return data;
            }
        }

        /// <summary>Continues the engine as its old owner had it; false when the state is of another build of it.</summary>
        public static bool Restore(TrainCar car, byte[] data)
        {
            var flow = Flow(car);
            if (flow == null || data == null || data.Length < 4)
            {
                return false;
            }
            int values = 0;
            uint schema = Walk(flow, _ => values++, (on, field) => values++);
            if (BitConverter.ToUInt32(data, 0) != schema || data.Length != 4 + 4 * values)
            {
                return false;
            }
            int at = 4;
            // Requests: set again they would be carried out again; the old owner did. And what a
            // steam engine's crank gives, which goes on from where this game's own stands.
            var kept = GameControls.ImpulsePorts(car, flow);
            foreach (var engine in flow.OrderedSimComps.OfType<ReciprocatingSteamEngine>())
            {
                kept.UnionWith(new[] { engine.crankRotationReadOut, engine.chuffEventReadOut, engine.cylindersInletValveOpen });
            }
            var changed = new List<Port>();
            Walk(flow, port =>
            {
                float v = BitConverter.ToSingle(data, at);
                at += 4;
                if (kept.Contains(port))
                {
                    return;
                }
                if (PortValue(port) != v)
                {
                    changed.Add(port);
                }
                // Both: a value just taken over is not one that just rose (a repair, a lamp's chime).
                PortValue(port) = PortBefore(port) = v;
            }, (on, field) =>
            {
                if (!OwnPose(field))
                {
                    field.SetValue(on, field.FieldType == typeof(float) ? BitConverter.ToSingle(data, at)
                        : field.FieldType == typeof(bool) ? (object)(BitConverter.ToInt32(data, at) != 0) : BitConverter.ToInt32(data, at));
                }
                at += 4;
            });
            // Levers, lamps and sounds hear of it once all of it stands: told one by one, they
            // worked out values from half the old state and half the new.
            foreach (var port in changed)
            {
                PortUpdated(port)?.Invoke(PortValue(port));
            }
            var feeder = car.SimController.tractionPortsFeeder;
            if (feeder != null)
            {
                var rpm = flow.AllPorts.FirstOrDefault(p => p.id == feeder.wheelRpmPortId);
                if (rpm != null && !float.IsNaN(rpm.Value) && !float.IsInfinity(rpm.Value))
                {
                    feeder.wheelRpm = rpm.Value;
                }
                WheelRpmVelocity(feeder) = 0f;
            }
            return true;
        }

        /// <summary>Every running value in order; returns the hash of what they are.</summary>
        private static uint Walk(SimulationFlow flow, Action<Port> onPort, Action<object, FieldInfo> onField)
        {
            uint h = 2166136261;
            foreach (var comp in flow.OrderedSimComps)
            {
                var type = comp.GetType();
                Mix(ref h, comp.id);
                Mix(ref h, type.FullName);
                foreach (var port in comp.GetAllPorts())
                {
                    Mix(ref h, port.id);
                    onPort(port);
                }
                foreach (var slot in SlotsOf(type))
                {
                    if (slot.Owned == null)
                    {
                        Mix(ref h, slot.Field.Name);
                        onField(comp, slot.Field);
                        continue;
                    }
                    var owned = slot.Owned.GetValue(comp);
                    if (owned is Array many)
                    {
                        foreach (var one in many)
                        {
                            if (one != null)
                            {
                                Mix(ref h, slot.Field.Name);
                                onField(one, slot.Field);
                            }
                        }
                    }
                    else if (owned != null)
                    {
                        Mix(ref h, slot.Field.Name);
                        onField(owned, slot.Field);
                    }
                }
            }
            return h;
        }

        private static void Mix(ref uint h, string s)
        {
            foreach (char c in s)
            {
                h = unchecked((h ^ c) * 16777619);
            }
            h = unchecked((h ^ '\n') * 16777619);
        }

        private static Slot[] SlotsOf(Type type)
        {
            if (Slots.TryGetValue(type, out var known))
            {
                return known;
            }
            var found = new List<Slot>();
            try
            {
                found.AddRange(Written(type, type).Select(f => new Slot { Field = f }));
                foreach (var f in Fields(type))
                {
                    var owned = f.FieldType.IsArray ? f.FieldType.GetElementType() : f.FieldType;
                    if (Owned(owned))
                    {
                        // Written by its own code or its owner's (a transmission fills its converters).
                        found.AddRange(Written(owned, type).Select(inner => new Slot { Owned = f, Field = inner }));
                    }
                }
            }
            catch (Exception e)
            {
                // It starts from the game's own save, as before.
                Main.Log.Warn($"{type.Name}: its running state cannot be handed over: {e.GetBaseException().Message}");
                found.Clear();
            }
            return Slots[type] = found.ToArray();
        }

        private static bool Owned(Type t) =>
            t.IsClass && !t.IsArray && t.Namespace == typeof(SimComponent).Namespace && !typeof(SimComponent).IsAssignableFrom(t)
            && t != typeof(Port) && t != typeof(PortReference) && t != typeof(Fuse) && t != typeof(FuseReference) && t != typeof(SimGameParams);

        private const BindingFlags Own = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static IEnumerable<Type> Line(Type type)
        {
            for (var t = type; t != null && t != typeof(object) && t != typeof(SimComponent); t = t.BaseType)
            {
                yield return t;
            }
        }

        private static IEnumerable<FieldInfo> Fields(Type type) =>
            Line(type).SelectMany(t => t.GetFields(Own).OrderBy(f => f.Name, StringComparer.Ordinal));

        /// <summary>The numbers and switches of a type that it or the component it is part of writes after it was built: its running state, not its settings.</summary>
        private static List<FieldInfo> Written(Type type, Type by)
        {
            var written = new HashSet<FieldInfo>();
            foreach (var t in Line(type).Concat(Line(by)).Distinct())
            {
                foreach (var method in t.GetMethods(Own).Where(m => m.GetMethodBody() != null))
                {
                    foreach (var code in PatchProcessor.ReadMethodBody(method))
                    {
                        if (code.Value is FieldInfo f && (code.Key == OpCodes.Stfld || code.Key == OpCodes.Ldflda))
                        {
                            written.Add(f);
                        }
                    }
                }
            }
            return Fields(type).Where(f => !f.IsInitOnly && written.Contains(f)
                && (f.FieldType == typeof(float) || f.FieldType == typeof(bool) || f.FieldType == typeof(int))).ToList();
        }
    }
}
