using System;

namespace DvMp.Core.Session
{
    /// <summary>Try the recorded car, the recorded world position, then a fresh host-relative place.
    /// Invalid saved coordinates must never reach game transforms or the joining player's decoder.</summary>
    public static class JoinPlace
    {
        // Generous clearance for long vehicles. A world position mistaken for an offset
        // must not put a returning rider hundreds of meters from the train.
        private const double MaxRiderOffset = 64;

        public static PlayerState Choose(PlayerState rider, PlayerState onFoot, Func<PlayerState> besideHost,
            Func<PlayerState, bool> validInWorld)
        {
            bool Valid(PlayerState s) => s != null &&
                Math.Abs(s.Position.X) < PlayerState.MaxCoordinate &&
                Math.Abs(s.Position.Y) < PlayerState.MaxCoordinate &&
                Math.Abs(s.Position.Z) < PlayerState.MaxCoordinate &&
                Math.Abs(s.Yaw) < PlayerState.MaxCoordinate &&
                Math.Abs(s.Pitch) < PlayerState.MaxCoordinate && validInWorld(s);

            if (rider != null && Math.Abs(rider.Position.X) <= MaxRiderOffset &&
                Math.Abs(rider.Position.Y) <= MaxRiderOffset && Math.Abs(rider.Position.Z) <= MaxRiderOffset &&
                Valid(rider)) return rider;
            if (Valid(onFoot)) return onFoot;
            var fallback = besideHost();
            return Valid(fallback) ? fallback : null;
        }
    }
}
