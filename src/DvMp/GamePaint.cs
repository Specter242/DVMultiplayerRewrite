using System;
using System.Text;
using DV.Customization.Paint;
using DvMp.Core.Net;
using DvMp.Core.Session;
using HarmonyLib;

namespace DvMp
{
    /// <summary>
    /// Cars' paint (the radio's paint job, the Comms Tablet's paint mode): the host decides it and
    /// keeps it as DvMp's own car state (<see cref="HostSession.SetCarStateAsHost"/>), so every
    /// player and every later joiner shows it, and it goes with the car. A guest's paint is
    /// shown at once and asked of the host, whose answer is the car state.
    /// </summary>
    public static class GamePaint
    {
        /// <summary>A guest's request: car NetId, area, theme asset name.</summary>
        public const string Channel = "DvMp.paint";

        private const string KeyPrefix = "DvMp.paint.";

        private static LocalReplica local;
        private static HostSession host;
        private static GameWorld world;
        private static bool applying;

        private static string Key(TrainCarPaint.Target area) => KeyPrefix + (area == TrainCarPaint.Target.Exterior ? "exterior" : "interior");

        public static void Attach(LocalReplica session, HostSession hostSession, GameWorld gameWorld)
        {
            if (world != null)
            {
                world.CarRegistered -= OnCarRegistered;
            }
            local = session;
            host = hostSession;
            world = gameWorld;
            world.CarRegistered += OnCarRegistered;
            local.Mods.CarChanged += (car, key, by) =>
            {
                if (key.StartsWith(KeyPrefix, StringComparison.Ordinal) && world.TryGetCar(car, out var c))
                {
                    Apply(car, c);
                }
            };
            host?.ModServer.Register(Channel, OnRequest);
        }

        private static void OnCarRegistered(uint id, TrainCar car)
        {
            if (local != null)
            {
                Apply(id, car);
            }
        }

        /// <summary>Shows the host's paint of the car, if it has decided one.</summary>
        private static void Apply(uint id, TrainCar car)
        {
            foreach (var area in new[] { TrainCarPaint.Target.Exterior, TrainCarPaint.Target.Interior })
            {
                var paint = area == TrainCarPaint.Target.Exterior ? car.PaintExterior : car.PaintInterior;
                if (paint == null || !local.Mods.TryGetCar(id, Key(area), out var value))
                {
                    continue;
                }
                string name = Encoding.UTF8.GetString(value);
                if (paint.CurrentTheme != null && paint.CurrentTheme.AssetName == name)
                {
                    continue;
                }
                if (!PaintTheme.TryLoad(name, out var theme))
                {
                    Main.Log.Warn($"paint {name} of {car.ID} is not in this game");
                    continue;
                }
                applying = true;
                try
                {
                    paint.CurrentTheme = theme;
                }
                finally
                {
                    applying = false;
                }
            }
        }

        private static void OnRequest(byte player, byte[] payload)
        {
            var r = new NetReader(payload);
            uint id = r.UInt();
            var area = (TrainCarPaint.Target)r.Byte();
            string name = r.String();
            if (!world.TryGetCar(id, out var car) || name == null)
            {
                return;
            }
            var paint = area == TrainCarPaint.Target.Exterior ? car.PaintExterior : area == TrainCarPaint.Target.Interior ? car.PaintInterior : null;
            if (paint == null || !PaintTheme.TryLoad(name, out var theme) || !paint.IsSupported(theme))
            {
                Main.Log.Warn($"player {player}'s paint {name} for {car.ID} refused");
                // The car state stands; the asking player's game goes back to it.
                Publish(id, area, paint?.CurrentTheme?.AssetName);
                return;
            }
            Main.Log.Info($"player {player} painted {car.ID} {area} {name}");
            paint.CurrentTheme = theme; // the setter's patch publishes it
            Publish(id, area, name);
        }

        private static void Publish(uint id, TrainCarPaint.Target area, string name)
        {
            if (host != null && name != null)
            {
                host.SetCarStateAsHost(id, Key(area), Encoding.UTF8.GetBytes(name));
            }
        }

        /// <summary>A car going back to the game's pool takes its original paint: not a player's change.</summary>
        [HarmonyPatch(typeof(TrainCar), nameof(TrainCar.ReturnCarToPool))]
        private static class Pooled
        {
            private static void Prefix() => applying = true;

            private static Exception Finalizer(Exception __exception)
            {
                applying = false;
                return __exception;
            }
        }

        /// <summary>A car's paint changed here: the host publishes it; a guest asks the host.</summary>
        [HarmonyPatch(typeof(TrainCarPaint), nameof(TrainCarPaint.CurrentTheme), MethodType.Setter)]
        private static class ThemeSet
        {
            private static void Postfix(TrainCarPaint __instance)
            {
                if (applying || local == null || world == null || __instance.CurrentTheme == null)
                {
                    return;
                }
                var car = __instance.GetComponentInParent<TrainCar>();
                if (car == null || (car.PaintExterior != __instance && car.PaintInterior != __instance) || !world.TryGetId(car, out var id))
                {
                    return;
                }
                var area = __instance.TargetArea;
                string name = __instance.CurrentTheme.AssetName;
                if (local.Mods.TryGetCar(id, Key(area), out var have) && Encoding.UTF8.GetString(have) == name)
                {
                    return;
                }
                if (host != null)
                {
                    Publish(id, area, name);
                    return;
                }
                if (local.PlayerId == HostSession.HostId)
                {
                    return; // not joined yet
                }
                var w = new NetWriter(64);
                w.UInt(id);
                w.Byte((byte)area);
                w.String(name);
                local.SendModToServer(Channel, w.ToArray());
            }
        }
    }
}
