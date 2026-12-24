using System;
using System.Collections.Generic;
using System.Linq;
using DV.HUD;
using DvMp.Core.Session;
using LocoSim.Definitions;
using LocoSim.Implementations;

namespace DvMp
{
    public sealed class GameControls : IControlWorld
    {
        private static readonly InteriorControlsManager.ControlType[] DriveTypes =
        {
            InteriorControlsManager.ControlType.Throttle,
            InteriorControlsManager.ControlType.TrainBrake,
            InteriorControlsManager.ControlType.IndBrake,
            InteriorControlsManager.ControlType.Reverser,
            InteriorControlsManager.ControlType.DynamicBrake,
        };

        /// <summary>Controls that are on only while held (<see cref="IControlWorld.IsMomentary"/>).</summary>
        private static readonly InteriorControlsManager.ControlType[] HeldTypes =
        {
            InteriorControlsManager.ControlType.Horn,
            InteriorControlsManager.ControlType.StarterControl,
            InteriorControlsManager.ControlType.FuelCutoff,
        };

        /// <summary>One control: how to read it and how to set it for the session.</summary>
        private sealed class Entry
        {
            public string Name;
            public Func<float> Get;
            public Action<float> Set;

            /// <summary>Sets it on a car taken over, where setting it would do something anew; null: <see cref="Set"/>.</summary>
            public Action<float> Restore;
        }

        private sealed class CarControls
        {
            public TrainCar Car;
            public readonly List<Entry> Entries = new List<Entry>();
            public Port[] Readouts = Array.Empty<Port>();

            /// <summary>Readouts a follower works out itself, smoother than they can be sent (a steam engine's crank and beats).</summary>
            public HashSet<int> Worked = new HashSet<int>();

            /// <summary>The traction feeder whose wheel speed turns the drivers, and its readout (-1: none).</summary>
            public DV.Simulation.Ports.TractionPortsFeeder Traction;
            public int WheelRpm = -1;
            public Slip Slip;
            public readonly List<Crank> Cranks = new List<Crank>();
            public readonly HashSet<int> Impulses = new HashSet<int>();
            public readonly List<Port> ImpulsePorts = new List<Port>();
            /// <summary>Controls on only while held, and where each stands let go.</summary>
            public readonly Dictionary<int, float> Momentary = new Dictionary<int, float>();
            /// <summary>FNV-1a of the control and readout names in index order (<see cref="IControlWorld.Layout"/>).</summary>
            public uint Layout;
            public HashSet<int> Drive = new HashSet<int>();
            public readonly List<Action> Unhook = new List<Action>();

            public int Count => Entries.Count;
        }

        /// <summary>A followed loco's wheels as its owner has them.</summary>
        internal sealed class Slip
        {
            public const int Count = 3;
            public uint Car;
            public DV.Wheels.WheelslipController Slipping;
            public DV.Wheels.AdhesionController Sliding;
            public float Wheelslip, MaxRpm, Slide;
            public bool Known;
        }

        /// <summary>A followed steam engine, whose crank and beats are worked out here (<see cref="Core.Replication.SteamCrank"/>).</summary>
        private sealed class Crank
        {
            public ReciprocatingSteamEngine Engine;
        }

        private static readonly Dictionary<object, Slip> Slips = new Dictionary<object, Slip>();
        private static readonly HarmonyLib.AccessTools.FieldRef<ReciprocatingSteamEngine, float> CrankRotation =
            HarmonyLib.AccessTools.FieldRefAccess<ReciprocatingSteamEngine, float>("crankRotation");

        /// <summary>The owner's wheelslip and slide for a followed loco's controller; false when they are this game's own.</summary>
        internal static bool OwnersSlip(object controller, out Slip slip) =>
            Slips.TryGetValue(controller, out slip) && slip.Known && SessionMenu.Live && Runner.Instance?.World?.IsSimulated(slip.Car) == false;

        private readonly GameWorld world;
        private readonly Dictionary<uint, CarControls> cars = new Dictionary<uint, CarControls>();
        private bool applying;

        /// <summary>The control being set for the session: that it changes is no news, unlike what it sets off.</summary>
        private (uint car, int index) setting = (0, -1);

        public GameControls(GameWorld world)
        {
            this.world = world;
        }

        public event Action<uint, int, float> LocalControl;

        public event Action<uint> ReadoutEdge;

        /// <summary>The state of a car just taken over is being set: nothing is done anew.</summary>
        private bool restoring;

        /// <summary>
        /// A car's controls: its external-input ports (levers, switches, buttons), its fuses and its
        /// handbrake, then per coupler (front, rear) its brake cock and air hose, then its
        /// multiple-unit cables. Ports and fuses are sorted by ID; the rest are fixed, so the same
        /// car type numbers them alike on every machine.
        /// </summary>
        private CarControls Get(uint id)
        {
            if (!world.TryGetCar(id, out var car))
            {
                if (cars.TryGetValue(id, out var gone))
                {
                    Detach(id, gone);
                }
                return null;
            }
            if (cars.TryGetValue(id, out var c))
            {
                if (c.Car == car)
                {
                    return c;
                }
                Detach(id, c);
            }
            var flow = car.SimController != null ? car.SimController.simFlow : null;
            if (car.SimController != null && flow == null)
            {
                // Not initialized yet: ask again later.
                return null;
            }
            c = new CarControls { Car = car };
            if (flow != null)
            {
                GameEngineState.Prepare(flow);
                var fed = Fed(car);
                var impulses = ImpulsePorts(car, flow);
                var inputs = flow.AllPorts.Where(p => p.type == PortType.EXTERNAL_IN && !fed.Contains(p.id)).OrderBy(p => p.id, StringComparer.Ordinal).ToArray();
                var overrider = car.SimController.controlsOverrider;
                if (overrider != null)
                {
                    foreach (var type in DriveTypes)
                    {
                        var control = overrider.GetControl(type);
                        int index = control != null ? Array.FindIndex(inputs, p => p.id == control.portId) : -1;
                        if (index >= 0)
                        {
                            c.Drive.Add(index);
                        }
                    }
                    foreach (var type in HeldTypes)
                    {
                        var control = overrider.GetControl(type);
                        int index = control != null ? Array.FindIndex(inputs, p => p.id == control.portId) : -1;
                        if (index >= 0)
                        {
                            // HornControl.Set and Horn.Tick: such a lever rests in the middle and sounds pushed either way.
                            c.Momentary[index] = control is DV.Simulation.Controllers.HornControl horn && !horn.neutralAt0 ? 0.5f : 0;
                        }
                    }
                }
                foreach (var handcar in flow.OrderedSimComps.OfType<HandcarDrive>())
                {
                    int index = Array.IndexOf(inputs, handcar.handleEngagedExtIn);
                    if (index >= 0)
                    {
                        c.Momentary[index] = 0;
                    }
                }
                foreach (var points in flow.OrderedSimComps.OfType<ManualOilingPoints>())
                {
                    foreach (var point in points.oilingPoints)
                    {
                        int index = Array.IndexOf(inputs, point.refillExtIn);
                        if (index >= 0)
                        {
                            c.Momentary[index] = 0;
                        }
                    }
                }
                foreach (var port in inputs)
                {
                    int index = c.Entries.Count;
                    bool impulse = impulses.Contains(port);
                    if (!impulse)
                    {
                        Add(c, port.id, () => port.Value, v => port.ExternalValueUpdate(v));
                    }
                    else
                    {
                        Add(c, port.id, () => 0, v =>
                        {
                            if (port.Value == v)
                            {
                                // Not every one goes back to 0 by itself (the lubricator's request).
                                port.ExternalValueUpdate(0);
                            }
                            port.ExternalValueUpdate(v);
                        });
                        c.Impulses.Add(index);
                        c.ImpulsePorts.Add(port);
                    }
                    Action<float> handler = v =>
                    {
                        // The owner's own simulation takes these every tick (fuel, sand, water).
                        if (!impulse || !world.IsSimulated(id))
                        {
                            Raise(id, index, v);
                        }
                    };
                    port.ValueUpdatedInternally += handler;
                    c.Unhook.Add(() => port.ValueUpdatedInternally -= handler);
                }
                // A paid fee clears the loco's environment damage, on whichever game it was paid.
                foreach (var port in EnvironmentDamage(car, flow))
                {
                    int index = c.Entries.Count;
                    Add(c, "clear " + port.id, () => 0, v =>
                    {
                        if (v != 0)
                        {
                            port.ExternalValueUpdate(0);
                        }
                    });
                    c.Impulses.Add(index);
                    Action<float> handler = v =>
                    {
                        if (v == 0 && !world.IsSimulated(id))
                        {
                            Raise(id, index, 1);
                        }
                    };
                    port.ValueUpdatedInternally += handler;
                    c.Unhook.Add(() => port.ValueUpdatedInternally -= handler);
                }
                foreach (var fuse in flow.AllFuses.OrderBy(f => f.id, StringComparer.Ordinal))
                {
                    int index = c.Entries.Count;
                    Add(c, "fuse " + fuse.id, () => fuse.State ? 1 : 0, v =>
                    {
                        if (fuse.State != v > 0.5f)
                        {
                            fuse.ChangeState(v > 0.5f);
                        }
                    });
                    Action<bool> handler = on => Raise(id, index, on ? 1 : 0);
                    fuse.StateUpdated += handler;
                    c.Unhook.Add(() => fuse.StateUpdated -= handler);
                }
                // A chuff event plays its sound from the exhaust pressure, chuff frequency and
                // cylinder water ports as they stand (ChuffClipsSimReader.OnChuff): set it last.
                c.Readouts = flow.AllPorts.Where(p => p.type != PortType.EXTERNAL_IN || fed.Contains(p.id))
                    .OrderBy(p => p.id.EndsWith(".CHUFF_EVENT", StringComparison.Ordinal))
                    .ThenBy(p => p.id, StringComparer.Ordinal).ToArray();
                // Followers hear a horn or whistle from its readout: a short pull could begin and end between two of them.
                foreach (var port in c.Readouts.Where(p => p.id.EndsWith(".HORN", StringComparison.Ordinal) || p.id.EndsWith(".WHISTLE_FLOW_NORMALIZED", StringComparison.Ordinal)))
                {
                    bool sounding = port.Value > SoundingFrom;
                    Action<float> onSound = v =>
                    {
                        if (sounding != v > SoundingFrom)
                        {
                            sounding = !sounding;
                            ReadoutEdge?.Invoke(id);
                        }
                    };
                    port.ValueUpdatedInternally += onSound;
                    c.Unhook.Add(() => port.ValueUpdatedInternally -= onSound);
                }
                c.Traction = car.SimController?.tractionPortsFeeder;
                if (c.Traction != null && !string.IsNullOrEmpty(c.Traction.wheelRpmPortId))
                {
                    c.WheelRpm = Array.FindIndex(c.Readouts, p => p.id == c.Traction.wheelRpmPortId);
                }
                foreach (var engine in flow.OrderedSimComps.OfType<ReciprocatingSteamEngine>())
                {
                    c.Cranks.Add(new Crank { Engine = engine });
                    foreach (var port in new[] { engine.crankRotationReadOut, engine.chuffEventReadOut, engine.cylindersInletValveOpen })
                    {
                        c.Worked.Add(Array.IndexOf(c.Readouts, port));
                    }
                }
                if (c.Readouts.Length > 0)
                {
                    c.Slip = new Slip { Car = id, Slipping = car.SimController.wheelslipController, Sliding = car.adhesionController };
                    foreach (var controller in new object[] { c.Slip.Slipping, c.Slip.Sliding })
                    {
                        if (controller != null)
                        {
                            Slips[controller] = c.Slip;
                            c.Unhook.Add(() => Slips.Remove(controller));
                        }
                    }
                }
            }
            var brakes = car.brakeSystem;
            if (brakes != null)
            {
                int index = c.Entries.Count;
                Add(c, "handbrake", () => brakes.handbrakePosition, v =>
                {
                    if (Math.Abs(brakes.handbrakePosition - v) > 1e-4f)
                    {
                        brakes.SetHandbrakePosition(v);
                    }
                });
                Action<(float value, bool forced)> handler = e => Raise(id, index, e.value);
                brakes.HandbrakePositionChanged += handler;
                c.Unhook.Add(() => brakes.HandbrakePositionChanged -= handler);

                // The bleed's short pull (ReleaseBrakeCylinderPressure) is an event, not a value:
                // it travels as a count of pulls, and each new one is pulled again where the car
                // is simulated, whose brake does the releasing.
                int bleed = c.Entries.Count;
                int pulls = 0;
                bool pulling = false;
                Add(c, "bleed", () => pulls, v =>
                {
                    int n = (int)v;
                    if (n > pulls)
                    {
                        pulls = n;
                        pulling = true;
                        try
                        {
                            brakes.ReleaseBrakeCylinderPressure();
                        }
                        finally
                        {
                            pulling = false;
                        }
                    }
                    else
                    {
                        pulls = n;
                    }
                });
                c.Entries[bleed].Restore = v => pulls = (int)v;
                Action onPull = () =>
                {
                    if (!pulling)
                    {
                        Raise(id, bleed, ++pulls);
                    }
                };
                brakes.BrakeCylinderReleased += onPull;
                c.Unhook.Add(() => brakes.BrakeCylinderReleased -= onPull);
            }
            foreach (var coupler in new[] { car.frontCoupler, car.rearCoupler })
            {
                if (coupler == null || coupler.hoseAndCock == null)
                {
                    continue;
                }
                int cock = c.Entries.Count;
                Add(c, (coupler.isFrontCoupler ? "front" : "rear") + " cock", () => coupler.IsCockOpen ? 1 : 0, v =>
                {
                    if (coupler.IsCockOpen != v > 0.5f)
                    {
                        coupler.IsCockOpen = v > 0.5f;
                    }
                });
                var hoseAndCock = coupler.hoseAndCock;
                Action<bool> onCock = open => Raise(id, cock, open ? 1 : 0);
                hoseAndCock.CockChanged += onCock;
                c.Unhook.Add(() => hoseAndCock.CockChanged -= onCock);

                int hose = c.Entries.Count;
                Add(c, (coupler.isFrontCoupler ? "front" : "rear") + " hose", () => coupler.GetAirHoseConnectedTo() != null ? 1 : 0, v => SetHose(coupler, v > 0.5f));
                Coupler.HoseConnectionChangedDelegate onHose = (connected, isFront, playAudio) => Raise(id, hose, connected ? 1 : 0);
                coupler.HoseConnectionChanged += onHose;
                c.Unhook.Add(() => coupler.HoseConnectionChanged -= onHose);
            }
            var mu = car.muModule;
            if (mu != null)
            {
                foreach (var (cable, coupler) in new[] { (mu.FrontCable, car.frontCoupler), (mu.RearCable, car.rearCoupler) })
                {
                    if (cable == null)
                    {
                        continue;
                    }
                    int index = c.Entries.Count;
                    Add(c, (cable == mu.FrontCable ? "front" : "rear") + " MU", () => cable.IsConnected ? 1 : 0, v => SetCable(cable, coupler, v > 0.5f, keepLevers: restoring || !world.IsSimulated(id)));
                    Action<bool, bool> handler = (connected, playAudio) => Raise(id, index, connected ? 1 : 0);
                    cable.ConnectionChanged += handler;
                    c.Unhook.Add(() => cable.ConnectionChanged -= handler);
                }
            }
            c.Layout = Hash(c.Entries.Select(e => e.Name).Append("|").Concat(c.Readouts.Select(p => p.id)));
            cars[id] = c;
            return c;
        }

        private static void Add(CarControls c, string name, Func<float> get, Action<float> set) => c.Entries.Add(new Entry { Name = name, Get = get, Set = set });

        /// <summary>Joins or parts an air hose: to the coupled car's, else to the coupler in reach.</summary>
        private static void SetHose(Coupler coupler, bool connected)
        {
            var now = coupler.GetAirHoseConnectedTo();
            if (!connected)
            {
                if (now != null)
                {
                    coupler.DisconnectAirHose(true);
                }
                return;
            }
            if (now != null)
            {
                return;
            }
            var other = coupler.coupledTo ?? coupler.GetFirstCouplerInRange();
            if (other != null)
            {
                coupler.ConnectAirHose(other, true);
            }
            else
            {
                Main.Log.Warn($"{coupler.train?.ID}: no coupler in reach to join the air hose to");
            }
        }

        /// <summary>A horn or whistle sounds above this.</summary>
        private const float SoundingFrom = 0.01f;

        /// <summary>
        /// Plugs or unplugs a multiple-unit cable, to the coupled loco's cable on the facing end.
        /// Joining one puts both locos' levers to rest. <paramref name="keepLevers"/>: the cable was
        /// joined long ago and only this game had not heard; its levers are as their owner has them.
        /// </summary>
        private static void SetCable(DV.MultipleUnit.MultipleUnitCable cable, Coupler coupler, bool connected, bool keepLevers)
        {
            if (!connected)
            {
                if (cable.IsConnected)
                {
                    cable.Disconnect(true);
                }
                return;
            }
            var other = coupler?.coupledTo;
            var otherModule = other?.train != null ? other.train.muModule : null;
            if (cable.IsConnected || otherModule == null)
            {
                return;
            }
            var otherCable = other.isFrontCoupler ? otherModule.FrontCable : otherModule.RearCable;
            if (otherCable != null && !otherCable.IsConnected)
            {
                // This loco's last: joined now, each lever moves the other's, and the other loco's
                // values may still be old ones.
                var levers = keepLevers ? Levers(otherCable).Concat(Levers(cable)).Select(p => (port: p, value: p.Value)).ToList() : null;
                cable.Connect(otherCable, true);
                if (levers != null)
                {
                    foreach (var (port, value) in levers)
                    {
                        port.ExternalValueUpdate(value);
                    }
                }
            }
        }

        /// <summary>The ports <see cref="DV.MultipleUnit.MultipleUnitCable.Connect"/> writes on a loco.</summary>
        private static IEnumerable<Port> Levers(DV.MultipleUnit.MultipleUnitCable cable)
        {
            var sim = cable.muModule?.train?.SimController;
            var overrider = sim?.controlsOverrider;
            if (overrider == null || sim.simFlow == null)
            {
                yield break;
            }
            foreach (var control in new DV.Simulation.Controllers.OverridableBaseControl[]
            {
                overrider.Throttle, overrider.DynamicBrake, overrider.Reverser, overrider.Sander,
                overrider.HeadlightsFront, overrider.HeadlightsRear, overrider.Brake, overrider.IndependentBrake,
            })
            {
                if (control != null && !string.IsNullOrEmpty(control.portId) && sim.simFlow.TryGetPort(control.portId, out var port))
                {
                    yield return port;
                }
            }
        }

        private void Detach(uint id, CarControls c)
        {
            foreach (var unhook in c.Unhook)
            {
                unhook();
            }
            cars.Remove(id);
        }

        /// <summary>Hooks every networked car's controls (call after cars are registered), so a change on any of them is heard.</summary>
        public void Refresh()
        {
            foreach (var kv in world.Cars.ToList())
            {
                Get(kv.Key);
            }
            foreach (var id in cars.Keys.Where(id => !world.TryGetCar(id, out _)).ToList())
            {
                Detach(id, cars[id]);
            }
        }

        public void Clear()
        {
            foreach (var kv in cars.ToList())
            {
                Detach(kv.Key, kv.Value);
            }
        }

        /// <summary>
        /// The input ports the car's own machinery writes, not a player: they are its owner's to
        /// tell, like any readout. As controls each went out reliably to everyone as often as it
        /// changed, which for the wheels' speed is always, and a follower's own copy of the machinery
        /// (its compressor, a door under water) sent the owner input nobody had made.
        /// </summary>
        private static HashSet<string> Fed(TrainCar car)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            void Feeds(params string[] ports)
            {
                foreach (var portId in ports ?? Array.Empty<string>())
                {
                    if (!string.IsNullOrEmpty(portId))
                    {
                        ids.Add(portId);
                    }
                }
            }
            var sim = car.SimController;
            if (sim.tractionPortsFeeder != null)
            {
                Feeds(sim.tractionPortsFeeder.forwardSpeedPortId, sim.tractionPortsFeeder.wheelRpmPortId, sim.tractionPortsFeeder.wheelSpeedKmhPortId);
            }
            if (sim.compressor != null)
            {
                Feeds(sim.compressor.activationSignalExtInPortId, sim.compressor.compressorHealthStatePortId, sim.compressor.mainResPressureNormalizedPortId);
            }
            foreach (var slugs in car.GetComponentsInChildren<LocoSim.DVExtensions.Slugs.SlugsPowerProviderModule>(true))
            {
                Feeds(slugs.slugsEffectiveResistancePortId, slugs.slugsTotalAmpsPortId);
            }
            foreach (var slug in car.GetComponentsInChildren<LocoSim.DVExtensions.Slugs.SlugModule>(true))
            {
                Feeds(slug.appliedVoltagePortId);
            }
            foreach (var water in car.GetComponentsInChildren<DV.Simulation.Ports.WaterDetectorPortFeeder>(true))
            {
                Feeds(water.statePortId);
            }
            foreach (var damager in car.GetComponentsInChildren<DV.Simulation.Controllers.EnvironmentDamager>(true))
            {
                Feeds(damager.damagerPortId);
            }
            foreach (var boiler in car.GetComponentsInChildren<DV.Simulation.Controllers.BoilerSimController>(true))
            {
                Feeds(boiler.anglePortId);
            }
            if (sim.broadcastPortController != null)
            {
                Feeds((sim.broadcastPortController.consumers ?? Array.Empty<DV.Simulation.Controllers.BroadcastPortValueConsumer>())
                    .Where(b => b != null).Select(b => b.consumerPortId).ToArray());
            }
            var damage = car.GetComponent<DV.Damage.DamageController>();
            if (damage != null)
            {
                foreach (var list in new[] { damage.bodyHealthStateExternalInPortIds, damage.mechanicalPTHealthStateExternalInPortIds, damage.electricalPTHealthStateExternalInPortIds,
                    damage.mechanicalPTOffExternalInPortIds, damage.electricalPTOffExternalInPortIds })
                {
                    Feeds(list);
                }
            }
            return ids;
        }

        private static IEnumerable<Port> EnvironmentDamage(TrainCar car, SimulationFlow flow)
        {
            var ids = new HashSet<string>(car.GetComponentsInChildren<DV.Simulation.Controllers.EnvironmentDamager>(true)
                .Select(d => d.damagerPortId).Where(p => !string.IsNullOrEmpty(p)), StringComparer.Ordinal);
            return flow.AllPorts.Where(p => p.type == PortType.EXTERNAL_IN && ids.Contains(p.id)).OrderBy(p => p.id, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Input ports that take an amount or a request and go back to 0 (<see cref="IControlWorld.IsImpulse"/>).</summary>
        internal static HashSet<Port> ImpulsePorts(TrainCar car, SimulationFlow flow)
        {
            var ports = new HashSet<Port>();
            foreach (var comp in flow.OrderedSimComps)
            {
                switch (comp)
                {
                    case ResourceContainer container:
                        ports.Add(container.refillExtIn);
                        ports.Add(container.consumeExtIn);
                        break;
                    case Firebox firebox:
                        ports.Add(firebox.coalControlExtIn);
                        ports.Add(firebox.ignitionExtIn);
                        ports.Add(firebox.extinguishExtIn);
                        break;
                    case Boiler boiler:
                        ports.Add(boiler.waterChangeRequestedExtIn);
                        break;
                    case ManualOilingPoints points:
                        ports.Add(points.specialRequestExtIn);
                        break;
                }
            }
            var overrider = car.SimController.portsOverrider;
            if (overrider != null)
            {
                foreach (var port in flow.AllPorts.Where(p => p.id == overrider.lubricatorSpecialRequestPortId))
                {
                    ports.Add(port);
                }
            }
            ports.Remove(null);
            return ports;
        }

        private void Raise(uint id, int index, float value)
        {
            if (GuestCars.WorldEnding || world.Restoring || restoring || HandcarBar.Quiet || applying && setting == (id, index))
            {
                // Ending: the world's teardown parts hoses and closes cocks; nobody did that.
                // Setting: the session sets this very control.
                // Restoring: a car taken over gets its state, which the old owner had.
                return;
            }
            if (applying && !world.IsSimulated(id))
            {
                // The owner's value, or what it sets off here as it did there. On a car simulated
                // here, what a crew member's input sets off (a cable to the next loco) is news.
                return;
            }
            // Another machine's couple or uncouple applied here moves a followed car's hoses and
            // cocks as the game (or a coupler mod) does; its owner did the same, so no input.
            if (world.ApplyingTopology && !world.IsSimulated(id))
            {
                return;
            }
            // A followed car being rerailed here sets its own handbrake, as the game's rerail
            // does; its owner's rerail does the same, so this is not a player's input.
            if (world.TryGetCar(id, out var car) && car.IsTeleporting && !world.IsSimulated(id))
            {
                return;
            }
            LocalControl?.Invoke(id, index, value);
        }

        public int ControlCount(uint car) => Get(car)?.Count ?? 0;

        public uint Layout(uint car) => Get(car)?.Layout ?? 0;

        public void Relist(uint car)
        {
            if (cars.TryGetValue(car, out var c))
            {
                Detach(car, c);
            }
        }

        public string LayoutText(uint car)
        {
            var c = Get(car);
            return c == null ? "unknown" : $"{c.Car.ID} {c.Car.carLivery?.id}: {c.Entries.Count} controls [{string.Join(", ", c.Entries.Select(e => e.Name))}], {c.Readouts.Length} readouts [{string.Join(", ", c.Readouts.Select(p => p.id))}]";
        }

        private static uint Hash(IEnumerable<string> names)
        {
            uint h = 2166136261;
            foreach (var name in names)
            {
                foreach (char ch in name)
                {
                    h = (h ^ ch) * 16777619;
                }
                h = (h ^ '\n') * 16777619;
            }
            // 0 means "not known yet".
            return h == 0 ? 1 : h;
        }

        public float Control(uint car, int index)
        {
            var c = Get(car);
            return c != null && index < c.Entries.Count ? c.Entries[index].Get() : 0;
        }

        public void RestoreControl(uint car, int index, float value)
        {
            bool outer = restoring;
            restoring = true;
            try
            {
                ApplyControl(car, index, value);
            }
            finally
            {
                restoring = outer;
            }
        }

        public void ApplyControl(uint car, int index, float value)
        {
            var c = Get(car);
            if (c == null || index >= c.Entries.Count)
            {
                return;
            }
            var (outer, before) = (applying, setting);
            applying = true;
            setting = (car, index);
            try
            {
                var entry = c.Entries[index];
                (restoring && entry.Restore != null ? entry.Restore : entry.Set)(value);
            }
            finally
            {
                (applying, setting) = (outer, before);
            }
        }

        public string[] Names(uint car) => Get(car)?.Entries.Select(e => e.Name).ToArray() ?? Array.Empty<string>();

        public bool IsDriveControl(uint car, int index) => !CableJoining.Now && (Get(car)?.Drive.Contains(index) ?? false);

        public bool IsImpulse(uint car, int index) => Get(car)?.Impulses.Contains(index) ?? false;

        public bool IsMomentary(uint car, int index) => Get(car)?.Momentary.ContainsKey(index) ?? false;

        public float Rest(uint car, int index) => Get(car) is CarControls c && c.Momentary.TryGetValue(index, out float rest) ? rest : 0;

        /// <summary>The game runs each car's simulation once a frame, after the physics steps that apply controls.</summary>
        public long SimulationStep(uint car) => UnityEngine.Time.frameCount;

        /// <summary>
        /// Each frame, what a followed car's simulation would do and the owner's readouts cannot
        /// carry in time: a steam engine's crank turns and beats, and requests are taken (the next
        /// shovelful of the same size is a change again).
        /// </summary>
        public void Frame(float dt)
        {
            if (!SessionMenu.Live || !DV.TimeUtil.IsFlowing)
            {
                return;
            }
            applying = true;
            try
            {
                foreach (var kv in cars)
                {
                    var c = kv.Value;
                    if (c.Cranks.Count == 0 && c.ImpulsePorts.Count == 0 || c.Car == null || world.IsSimulated(kv.Key))
                    {
                        continue;
                    }
                    foreach (var port in c.ImpulsePorts)
                    {
                        if (port.Value != 0)
                        {
                            port.Value = 0;
                        }
                    }
                    foreach (var crank in c.Cranks)
                    {
                        Turn(crank, dt * c.Car.SimController.simTimeMultiplier);
                    }
                }
            }
            finally
            {
                applying = false;
            }
        }

        private static void Turn(Crank crank, float dt)
        {
            var engine = crank.Engine;
            // The engine's own crank: the rods go on from where they stand when it changes hands.
            ref float rotation = ref CrankRotation(engine);
            int beat = Core.Replication.SteamCrank.Turn(ref rotation, engine.crankRpm.Value, dt, engine.numCylinders * 2);
            engine.crankRotationReadOut.Value = rotation;
            engine.cylindersInletValveOpen.Value = Core.Replication.SteamCrank.OpenInlets(rotation, engine.numCylinders, engine.reverserControl.Value, engine.minCutoff, engine.maxCutoff);
            if (beat >= 0)
            {
                engine.chuffEventReadOut.Value = beat;
            }
        }

        internal bool HasDrivingControls(uint car) => Get(car)?.Drive.Count > 0;

        public float[] ReadReadouts(uint car)
        {
            var c = Get(car);
            if (c == null || c.Readouts.Length == 0)
            {
                return null;
            }
            int ports = c.Readouts.Length;
            var values = new float[ports + Slip.Count];
            for (int i = 0; i < ports; i++)
            {
                values[i] = c.Readouts[i].Value;
            }
            if (c.Slip.Slipping != null)
            {
                values[ports] = c.Slip.Slipping.wheelslip;
                values[ports + 1] = c.Slip.Slipping.OrientedMaxWheelslipRpm;
            }
            if (c.Slip.Sliding != null)
            {
                values[ports + 2] = c.Slip.Sliding.wheelSlide;
            }
            return values;
        }

        public void ApplyReadouts(uint car, float[] values)
        {
            var c = Get(car);
            if (c == null || c.Readouts.Length == 0 || values.Length != c.Readouts.Length + Slip.Count)
            {
                return;
            }
            int ports = c.Readouts.Length;
            applying = true;
            try
            {
                for (int i = 0; i < ports; i++)
                {
                    if (!float.IsNaN(values[i]) && !c.Worked.Contains(i))
                    {
                        c.Readouts[i].Value = values[i];
                    }
                }
                if (c.WheelRpm >= 0 && !float.IsNaN(values[c.WheelRpm]) && !float.IsInfinity(values[c.WheelRpm]))
                {
                    c.Traction.wheelRpm = values[c.WheelRpm];
                }
                c.Slip.Wheelslip = values[ports];
                c.Slip.MaxRpm = values[ports + 1];
                c.Slip.Slide = values[ports + 2];
                c.Slip.Known = true;
            }
            finally
            {
                applying = false;
            }
        }
    }
}

namespace DvMp
{
    [HarmonyLib.HarmonyPatch(typeof(CabItemObiRope), "FixedUpdate")]
    internal static class FollowerRopeSwing
    {
        private static readonly HarmonyLib.AccessTools.FieldRef<CabItemObiRope, bool> Initialized =
            HarmonyLib.AccessTools.FieldRefAccess<CabItemObiRope, bool>("initialized");
        private static readonly HarmonyLib.AccessTools.FieldRef<CabItemRigidbody, bool> Paused =
            HarmonyLib.AccessTools.FieldRefAccess<CabItemRigidbody, bool>("assumeIsPaused");
        private static readonly HarmonyLib.AccessTools.FieldRef<CabItemRigidbody, UnityEngine.Vector3> Previous =
            HarmonyLib.AccessTools.FieldRefAccess<CabItemRigidbody, UnityEngine.Vector3>("prevAppliedVelocity");

        private static bool Prefix(CabItemObiRope __instance)
        {
            var world = Runner.Instance?.World;
            var body = __instance.ReceiveForcesFrom;
            if (!SessionMenu.Live || world == null || body == null || !Initialized(__instance) || Paused(__instance) || !__instance.receiveForces
                || !world.TryGetFollowerVelocity(body.GetComponent<TrainCar>(), out var velocity))
            {
                return true;
            }
            var previous = Previous(__instance);
            var force = new UnityEngine.Vector4(velocity.x - previous.x, velocity.y - previous.y, velocity.z - previous.z, 0f) * __instance.forceMultiplier;
            __instance.ApplyForce(force);
            Previous(__instance) = velocity;
            return false;
        }
    }

    // Only the keyboard tick's force is intentional. Cab motion calls the same ApplyForce.
    // Hook the call after the game has checked the bound axis, focus and player reach.
    [HarmonyLib.HarmonyPatch(typeof(DV.KeyboardInput.ObiRopeKeyboardInput), "Tick")]
    internal static class WhistleKeyboard
    {
        private sealed class Pull
        {
            internal float FixedTime;
            internal float Strength;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DV.Simulation.Controllers.WhistleRopeController, Pull> Pulls =
            new System.Runtime.CompilerServices.ConditionalWeakTable<DV.Simulation.Controllers.WhistleRopeController, Pull>();

        private static IEnumerable<HarmonyLib.CodeInstruction> Transpiler(IEnumerable<HarmonyLib.CodeInstruction> code) =>
            HarmonyLib.Transpilers.MethodReplacer(code,
                HarmonyLib.AccessTools.Method(typeof(CabItemObiRope), nameof(CabItemObiRope.ApplyForce)),
                HarmonyLib.AccessTools.Method(typeof(WhistleKeyboard), nameof(ApplyPull)));

        internal static void ApplyPull(CabItemObiRope rope, UnityEngine.Vector4 force)
        {
            rope.ApplyForce(force);
            if (SessionMenu.Live)
            {
                var whistle = rope.GetComponentInParent<DV.Simulation.Controllers.WhistleRopeController>();
                var keyboard = rope.GetComponent<DV.KeyboardInput.ObiRopeKeyboardInput>();
                if (whistle != null && keyboard != null && keyboard.forceVector.sqrMagnitude > 0f)
                {
                    // Tick scales forceVector by the bound axis (possibly inverted). Keep analog
                    // strength even when rope physics produces little tension on this machine.
                    var pull = Pulls.GetValue(whistle, _ => new Pull());
                    pull.FixedTime = UnityEngine.Time.fixedTime;
                    pull.Strength = UnityEngine.Mathf.Clamp01(force.magnitude / keyboard.forceVector.magnitude);
                }
            }
        }

        // Several render frames can share one physics tick.
        internal static float Strength(DV.Simulation.Controllers.WhistleRopeController whistle) =>
            Pulls.TryGetValue(whistle, out var pull) && pull.FixedTime == UnityEngine.Time.fixedTime ? pull.Strength : 0f;
    }

    [HarmonyLib.HarmonyPatch(typeof(DV.Simulation.Controllers.WhistleRopeController), "Update")]
    internal static class WhistleRopeIdle
    {
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, float> Smoothed =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, float>("smoothedValue");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, float> SmoothedVelocity =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, float>("smoothedValueVelocity");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, DV.HUD.InteriorControlsManager> Icm =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, DV.HUD.InteriorControlsManager>("icm");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, DV.CabControls.ControlImplBase> Lever =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, DV.CabControls.ControlImplBase>("whistleDummyLever");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, bool> Initialized =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, bool>("initialized");
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DV.Simulation.Controllers.WhistleRopeController, ObiRopeGrabArea[]> Areas =
            new System.Runtime.CompilerServices.ConditionalWeakTable<DV.Simulation.Controllers.WhistleRopeController, ObiRopeGrabArea[]>();

        /// <summary>Whether this player holds the rope (VR or not).</summary>
        internal static bool HandOnRope(DV.Simulation.Controllers.WhistleRopeController rope)
        {
            var areas = Areas.GetValue(rope, r => r.GetComponentsInChildren<ObiRopeGrabArea>(true));
            foreach (var area in areas)
            {
                if (area != null && area.isActiveAndEnabled && area.grabCollider != null && area.grabCollider.gameObject.activeInHierarchy)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool Prefix(DV.Simulation.Controllers.WhistleRopeController __instance)
        {
            if (!SessionMenu.Live || !Initialized(__instance) || !DV.TimeUtil.IsFlowing)
            {
                return true;
            }
            var icm = Icm(__instance);
            if (icm != null && icm.IsControlScrolledRecently(DV.HUD.InteriorControlsManager.ControlType.Horn)
                || HandOnRope(__instance))
            {
                return true;
            }
            // Without a hand on the rope, ignore tension from cab motion.
            float target = WhistleKeyboard.Strength(__instance);
            if (target == 0f && Smoothed(__instance) == 0f)
            {
                return false;
            }
            // Ease into a keyboard pull or back down after release.
            float velocity = SmoothedVelocity(__instance);
            float value = UnityEngine.Mathf.SmoothDamp(Smoothed(__instance), target, ref velocity, 0.1f);
            if (target == 0f && value < 0.01f)
            {
                value = velocity = 0f;
            }
            Smoothed(__instance) = value;
            SmoothedVelocity(__instance) = velocity;
            // As the game's: only a lever still up eases down (scrolled back to 0, it stays there).
            var lever = Lever(__instance);
            if (lever != null && (target > 0f || lever.Value > 0f))
            {
                lever.SetValue(value);
            }
            else
            {
                Smoothed(__instance) = 0f;
                SmoothedVelocity(__instance) = 0f;
            }
            return false;
        }
    }

    /// <summary>
    /// A steam cab's whistle rope, unloaded (the player walks away from the cab), puts its lever
    /// to 0. In a session that is an input like any other, and while another player holds the
    /// whistle it cut theirs short. The lever is let go only if this player was pulling it.
    /// </summary>
    [HarmonyLib.HarmonyPatch(typeof(DV.Simulation.Controllers.WhistleRopeController), "OnDisable")]
    internal static class WhistleRopeUnload
    {
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, float> Smoothed =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, float>("smoothedValue");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Simulation.Controllers.WhistleRopeController, float> SmoothedVelocity =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Simulation.Controllers.WhistleRopeController, float>("smoothedValueVelocity");

        private static bool Prefix(DV.Simulation.Controllers.WhistleRopeController __instance)
        {
            if (!SessionMenu.Live || Smoothed(__instance) >= 0.01f)
            {
                return true;
            }
            Smoothed(__instance) = 0f;
            SmoothedVelocity(__instance) = 0f;
            return false;
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(DV.Damage.DamageController), "Update")]
    internal static class FollowerDamage
    {
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Damage.DamageController, TrainCar> Train =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Damage.DamageController, TrainCar>("train");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Damage.DamageController, List<Port>> BodyPorts =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Damage.DamageController, List<Port>>("bodyHealthStateExternalInPorts");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Damage.DamageController, List<Port>> MechanicalPorts =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Damage.DamageController, List<Port>>("mechanicalPTHealthStateExternalInPorts");
        private static readonly HarmonyLib.AccessTools.FieldRef<DV.Damage.DamageController, List<Port>> ElectricalPorts =
            HarmonyLib.AccessTools.FieldRefAccess<DV.Damage.DamageController, List<Port>>("electricalPTHealthStateExternalInPorts");

        internal static int Skipped;

        private static bool Prefix(DV.Damage.DamageController __instance)
        {
            if (!SessionMenu.Live || !DV.TimeUtil.IsFlowing)
            {
                return true;
            }
            var world = Runner.Instance?.World;
            var car = Train(__instance);
            if (world == null || car == null || !world.TryGetId(car, out var id) || world.IsSimulated(id))
            {
                return true;
            }
            Skipped++;
            Show(BodyPorts(__instance), __instance.bodyDamage?.HealthPercentage);
            Show(MechanicalPorts(__instance), __instance.mechanicalPT?.HealthPercentage);
            Show(ElectricalPorts(__instance), __instance.electricalPT?.HealthPercentage);
            return false;
        }

        private static void Show(List<Port> ports, float? health)
        {
            if (ports == null || !health.HasValue)
            {
                return;
            }
            foreach (var port in ports)
            {
                port.ExternalValueUpdate(health.Value);
            }
        }
    }
}
