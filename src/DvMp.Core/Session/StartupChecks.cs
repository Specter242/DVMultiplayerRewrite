using System.Collections.Generic;

namespace DvMp.Core.Session
{
    /// <summary>New patches are required unless the caller explicitly marks them optional.</summary>
    public sealed class StartupChecks
    {
        private readonly List<string> required = new List<string>();
        private bool complete;

        public bool HasRequiredFailures => required.Count > 0;

        public void Failed(string patch, bool optional = false)
        {
            if (!optional)
            {
                required.Add(patch);
            }
        }

        public void Complete() => complete = true;

        public string BlockReason(string version)
        {
            if (HasRequiredFailures)
            {
                return $"Multiplayer disabled for Derail Valley {version}. Required patches failed: "
                    + string.Join(", ", required) + ". Check the mod log and install a compatible build.";
            }
            return complete ? null : "Multiplayer has not finished loading. Check the mod log if this persists.";
        }
    }
}
