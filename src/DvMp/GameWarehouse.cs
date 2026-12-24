using DvMp.Core.Net;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    public static class GameWarehouse
    {
        public static int GuestLevers;

        public static void Register(HostSession host)
        {
            GuestLevers = 0;
            host.RegisterRequest(RequestKind.WarehouseLever, (player, r) => Lever(r.String(), r.Bool()));
        }

        private static RequestResult Lever(string track, bool loading)
        {
            var machine = WarehouseMachineController.allControllers.Find(c => c != null && c.warehouseTrackName == track);
            if (machine == null || machine.warehouseMachine == null)
            {
                return RequestResult.Refuse($"the host has no warehouse machine at {track}");
            }
            if (machine.LoadOrUnloadOngoing)
            {
                return RequestResult.Refuse("the machine is busy");
            }
            AccessTools.Method(typeof(WarehouseMachineController), loading ? "StartLoadSequence" : "StartUnloadSequence").Invoke(machine, null);
            GuestLevers++;
            Main.Log.Info($"warehouse {track}: {(loading ? "loading" : "unloading")} for a guest");
            return RequestResult.Accept();
        }

        /// <summary>A guest's lever: the host's machine works instead of this one.</summary>
        [HarmonyPatch(typeof(WarehouseMachineController), "StartLoadSequence")]
        private static class GuestLoadsThroughHost
        {
            private static bool Prefix(WarehouseMachineController __instance) => !Ask(__instance, loading: true);
        }

        [HarmonyPatch(typeof(WarehouseMachineController), "StartUnloadSequence")]
        private static class GuestUnloadsThroughHost
        {
            private static bool Prefix(WarehouseMachineController __instance) => !Ask(__instance, loading: false);
        }

        /// <summary>The external camera's (and console's) activation: unloads then loads, on the host.</summary>
        [HarmonyPatch(typeof(WarehouseMachineController), nameof(WarehouseMachineController.ActivateExternally))]
        private static class GuestActivatesThroughHost
        {
            private static bool Prefix(WarehouseMachineController __instance)
            {
                if (!GuestCars.Active)
                {
                    return true;
                }
                Ask(__instance, loading: false);
                Ask(__instance, loading: true);
                return false;
            }
        }

        /// <summary>Guest: sends the lever to the host. True if handled here (the local machine must not run).</summary>
        public static bool Ask(WarehouseMachineController machine, bool loading)
        {
            if (!GuestCars.Active)
            {
                return false;
            }
            var local = Runner.Instance?.Local;
            if (local == null || machine == null)
            {
                return true;
            }
            var w = new NetWriter();
            w.String(machine.warehouseTrackName);
            w.Bool(loading);
            local.Requests.Send(RequestKind.WarehouseLever, w.ToArray(), response =>
            {
                if (!response.Ok)
                {
                    if (machine != null && machine.errorSound != null)
                    {
                        AudioSource.PlayClipAtPoint(machine.errorSound, machine.transform.position);
                    }
                    Runner.Instance?.Notify($"Warehouse: {response.Reason}");
                    return;
                }
                if (machine != null && machine.machineSound != null)
                {
                    AudioSource.PlayClipAtPoint(machine.machineSound, machine.transform.position);
                }
            });
            return true;
        }
    }
}
