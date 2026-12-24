using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DV.CabControls;
using DV.MultipleUnit;
using HarmonyLib;
using LocoSim.Implementations;
using UnityEngine;

namespace DvMp
{
    [HarmonyPatch(typeof(ControlImplBase), "RequestValueUpdate")]
    internal static class HandsOnLevers
    {
        /// <summary>A lever let go or scrolled may still be moving this long (s).</summary>
        private const float Settles = 5f;

        private sealed class Touch
        {
            public float At = float.NegativeInfinity;
        }

        private static readonly ConditionalWeakTable<ControlImplBase, Touch> Touched = new ConditionalWeakTable<ControlImplBase, Touch>();
        private static readonly Action<ControlImplBase, float> PutBack =
            AccessTools.MethodDelegate<Action<ControlImplBase, float>>(AccessTools.Method(typeof(ControlImplBase), "AcceptSetValue"));

        internal static int Ignored;

        internal static void Touches(ControlImplBase control) => Touched.GetOrCreateValue(control).At = Time.realtimeSinceStartup;

        private static bool Prefix(ControlImplBase __instance, float newValue)
        {
            if (newValue == __instance.Value || !SessionMenu.Live
                || !(__instance is LeverBase || __instance is RotaryBase || __instance is WheelBase || __instance is PullerBase))
            {
                return true;
            }
            if (HandcarBar.Idle(__instance))
            {
                // It swings along with the car's own; only whoever holds a bar says where it is.
                return false;
            }
            if (__instance.IsGrabbed() || Touched.TryGetValue(__instance, out var touch) && Time.realtimeSinceStartup - touch.At < Settles)
            {
                return true;
            }
            var world = Runner.Instance?.World;
            var car = world != null ? TrainCar.Resolve(__instance.gameObject) : null;
            if (car == null || !world.TryGetId(car, out var id) || world.IsSimulated(id))
            {
                return true;
            }
            Ignored++;
            PutBack(__instance, __instance.Value);
            return false;
        }
    }

    [HarmonyPatch(typeof(ControlImplBase), "FireGrabbed")]
    internal static class LeverGrabbed
    {
        private static void Prefix(ControlImplBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(ControlImplBase), "FireUngrabbed")]
    internal static class LeverLetGo
    {
        private static void Prefix(ControlImplBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(ControlImplBase), nameof(ControlImplBase.Use))]
    internal static class LeverUsed
    {
        private static void Prefix(ControlImplBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(LeverBase), nameof(LeverBase.Scroll))]
    internal static class LeverScrolled
    {
        private static void Prefix(LeverBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(LeverBase), nameof(LeverBase.MoveLeverAndReset))]
    internal static class LeverMoved
    {
        private static void Prefix(LeverBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(RotaryBase), nameof(RotaryBase.Scroll))]
    internal static class RotaryScrolled
    {
        private static void Prefix(RotaryBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(WheelBase), nameof(WheelBase.Scroll))]
    internal static class WheelScrolled
    {
        private static void Prefix(WheelBase __instance) => HandsOnLevers.Touches(__instance);
    }

    [HarmonyPatch(typeof(PullerBase), nameof(PullerBase.Scroll))]
    internal static class PullerScrolled
    {
        private static void Prefix(PullerBase __instance) => HandsOnLevers.Touches(__instance);
    }

    /// <summary>Keys that push a lever's body, as a hand would, instead of setting its value.</summary>
    [HarmonyPatch]
    internal static class LeverPushed
    {
        private static IEnumerable<MethodBase> TargetMethods() => new MethodBase[]
        {
            AccessTools.DeclaredMethod(typeof(DV.KeyboardInput.PhysicsForceKeyboardInput), "Apply"),
            AccessTools.DeclaredMethod(typeof(DV.KeyboardInput.PhysicsTorqueKeyboardInput), "Apply"),
        };

        private static void Prefix(DV.KeyboardInput.PhysicsForceKeyboardInput __instance)
        {
            var control = __instance.GetComponent<ControlImplBase>();
            if (control != null)
            {
                HandsOnLevers.Touches(control);
            }
        }
    }

    /// <summary>
    /// A handcar's bar tells its simulation every frame whether someone here has hold of it. In a
    /// session that is only this player: each game with nobody at the bar let it go for whoever
    /// was pumping. Only this player's own taking hold and letting go count.
    /// </summary>
    [HarmonyPatch(typeof(DV.Simulation.Controllers.HandcarBarController), "Update")]
    internal static class HandcarBar
    {
        private sealed class Hold
        {
            public bool Here;
        }

        private static readonly ConditionalWeakTable<DV.Simulation.Controllers.HandcarBarController, Hold> Holds =
            new ConditionalWeakTable<DV.Simulation.Controllers.HandcarBarController, Hold>();
        private static readonly AccessTools.FieldRef<DV.Simulation.Controllers.HandcarBarController, Port> Engaged =
            AccessTools.FieldRefAccess<DV.Simulation.Controllers.HandcarBarController, Port>("handleEngagedPort");
        private static readonly AccessTools.FieldRef<DV.Simulation.Controllers.HandcarBarController, bool> Initialized =
            AccessTools.FieldRefAccess<DV.Simulation.Controllers.HandcarBarController, bool>("initialized");

        /// <summary>The bar is writing what this game's own hand does: not yet anyone's input.</summary>
        internal static bool Quiet { get; private set; }

        /// <summary>Whether this is a handcar's bar nobody here has hold of.</summary>
        internal static bool Idle(ControlImplBase control)
        {
            var bar = control.GetComponent<DV.Simulation.Controllers.HandcarBarController>();
            return bar != null && !(Holds.TryGetValue(bar, out var hold) && hold.Here);
        }

        /// <summary>Lets the game's code write the port unheard; null when it is not to be minded.</summary>
        internal static float? Begin(DV.Simulation.Controllers.HandcarBarController bar)
        {
            var port = Engaged(bar);
            if (!SessionMenu.Live || port == null)
            {
                return null;
            }
            Quiet = true;
            return port.Value;
        }

        /// <summary>Puts back what the session had, then says what this player's hand changed.</summary>
        internal static void End(DV.Simulation.Controllers.HandcarBarController bar, float? before)
        {
            if (before == null)
            {
                return;
            }
            var port = Engaged(bar);
            bool here = port.Value > 0;
            var hold = Holds.GetOrCreateValue(bar);
            float want = here ? 1f : hold.Here ? 0f : before.Value;
            hold.Here = here;
            port.ExternalValueUpdate(before.Value);
            Quiet = false;
            if (want != before.Value)
            {
                port.ExternalValueUpdate(want);
            }
        }

        private static void Prefix(DV.Simulation.Controllers.HandcarBarController __instance, out float? __state) =>
            __state = Initialized(__instance) && PlayerManager.PlayerTransform != null ? Begin(__instance) : null;

        private static void Finalizer(DV.Simulation.Controllers.HandcarBarController __instance, float? __state) => End(__instance, __state);
    }

    /// <summary>A handcar's cab unloading here lets go of the bar only for this player.</summary>
    [HarmonyPatch(typeof(DV.Simulation.Controllers.HandcarBarController), "OnDestroy")]
    internal static class HandcarBarUnload
    {
        private static void Prefix(DV.Simulation.Controllers.HandcarBarController __instance, out float? __state) =>
            __state = UnloadWatcher.isUnloading ? null : HandcarBar.Begin(__instance);

        private static void Finalizer(DV.Simulation.Controllers.HandcarBarController __instance, float? __state) => HandcarBar.End(__instance, __state);
    }

    /// <summary>
    /// Joining a multiple-unit cable, the game puts both locos' throttle, reverser and brakes to rest.
    /// Nobody drove: that claims no train.
    /// </summary>
    [HarmonyPatch(typeof(MultipleUnitCable), nameof(MultipleUnitCable.Connect))]
    internal static class CableJoining
    {
        private static int depth;

        internal static bool Now => depth > 0;

        private static void Prefix() => depth++;

        private static void Finalizer() => depth--;
    }

    [HarmonyPatch(typeof(DV.Wheels.WheelslipController), "ApplyWheelslip")]
    internal static class FollowerWheelslip
    {
        private static void Prefix(DV.Wheels.WheelslipController __instance, ref float newWheelslip, ref float orientedMaxWheelslipRpm)
        {
            if (GameControls.OwnersSlip(__instance, out var slip))
            {
                newWheelslip = slip.Wheelslip;
                orientedMaxWheelslipRpm = slip.MaxRpm;
            }
        }
    }

    [HarmonyPatch(typeof(DV.Wheels.AdhesionController), "ApplyWheelSlide")]
    internal static class FollowerWheelSlide
    {
        private static void Prefix(DV.Wheels.AdhesionController __instance, ref float newWheelSlide)
        {
            if (GameControls.OwnersSlip(__instance, out var slip))
            {
                newWheelSlide = slip.Slide;
            }
        }
    }
}
