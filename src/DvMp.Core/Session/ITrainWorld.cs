using System;
using System.Collections.Generic;
using DvMp.Core.Ownership;
using DvMp.Core.Replication;

namespace DvMp.Core.Session
{
    /// <summary>
    /// What the session needs from the game (or from a test simulation). All positions are absolute.
    /// Implementations raise <see cref="LocalTopology"/> when a coupling changes in their own
    /// simulation (a player's chain, the radio, a script), never while applying a remote change.
    /// </summary>
    public interface ITrainWorld
    {
        /// <summary>The game's trainsets as this machine sees them, networked cars only. The list and its views may be reused by the next call.</summary>
        IReadOnlyList<TrainsetView> GetTrainsets();

        bool HasCar(uint car);

        /// <summary>Every coupling between two networked cars, each pair once.</summary>
        IReadOnlyList<(CouplerRef a, CouplerRef b)> GetCouplings();

        /// <summary>The car's state; with <paramref name="handoff"/>, including its full simulation state.</summary>
        CarState Capture(uint car, bool handoff);

        /// <summary>Simulated: dynamic bodies and a ticking simulation. Not simulated: kinematic follower.</summary>
        void SetSimulated(uint car, bool simulated);

        /// <summary>Places a car from a handoff state, velocities and simulation state included.</summary>
        void ApplyHandoff(CarState state);

        /// <summary>Moves a follower to an interpolated state.</summary>
        void ApplyFollower(CarState state);

        /// <summary>The car as a spawn message describes it (livery, game ID and GUID, current state).</summary>
        SpawnedCar Describe(uint car);

        /// <summary>
        /// Networks a car the host listed: this machine's own copy of it (same GUID, loaded from
        /// the host's save) if it has one, else a new car.
        /// </summary>
        void Spawn(SpawnedCar car);

        /// <summary>Removes a networked car the host's world no longer has.</summary>
        void Delete(uint car);

        /// <summary>Removes every car here that the host did not list (the join's complete list); returns how many.</summary>
        int DeleteUnregistered();

        /// <summary>Whether a simulated car moves now (cheap; decides whether its snapshot goes out).</summary>
        bool IsMoving(uint car);

        /// <summary>Couples in this machine's simulation; both cars must be simulated here.</summary>
        bool TryCouple(CouplerRef a, bool viaChain, out CouplerRef b);

        bool TryUncouple(CouplerRef a, bool viaChain, out CouplerRef b);

        /// <summary>Applies a coupling change made elsewhere, without physics consequences.</summary>
        void ApplyTopology(TopologyAction action, CouplerRef a, CouplerRef b);

        event Action<TopologyAction, CouplerRef, CouplerRef> LocalTopology;

        /// <summary>Sets a car's cargo as the host's world has it (the game's cargo type value, 0 none).</summary>
        void ApplyCargo(uint car, int cargo, float amount);

        /// <summary>A networked car's cargo changed in this machine's world (raised on every machine; only the host's count).</summary>
        event Action<uint, int, float> LocalCargo;
    }

    public interface ILog
    {
        void Info(string message);

        void Warn(string message);
    }

    public sealed class NullLog : ILog
    {
        public void Info(string message)
        {
        }

        public void Warn(string message)
        {
        }
    }
}
