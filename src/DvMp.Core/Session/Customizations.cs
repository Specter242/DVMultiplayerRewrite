using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public interface ICustomizationWorld
    {
        /// <summary>Every customization with anything in it: key, serialized data.</summary>
        IEnumerable<(string key, string data)> All();

        /// <summary>Makes the customization hold <paramref name="data"/>; false if there is none by that key here (yet).</summary>
        bool Apply(string key, string data);

        /// <summary>This player changed a customization (drilled or filled a hole): key, its data now.</summary>
        event Action<string, string> LocalChanged;
    }

    /// <summary>A customization's data, from the host to every player.</summary>
    public sealed class CustomizationState
    {
        public const int MaxKey = 128;
        public const int MaxData = 256 * 1024;

        public string Key;
        public string Data;

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Customization);
            WriteArgs(w);
        }

        /// <summary>The fields alone: the message's body, and a <see cref="RequestKind.Customize"/> request's args.</summary>
        public void WriteArgs(NetWriter w)
        {
            w.String(Key);
            w.String(Data);
        }

        public static CustomizationState Read(NetReader r)
        {
            var m = new CustomizationState { Key = r.String(), Data = r.String() };
            if (string.IsNullOrEmpty(m.Key) || m.Key.Length > MaxKey || m.Data == null || m.Data.Length > MaxData)
            {
                throw new MalformedMessageException("customization");
            }
            return m;
        }
    }

    /// <summary>
    /// A player's side: its own changes go to the host (a guest's as requests); the host's go into
    /// its world. One that names a customization not here yet (a car still spawning) waits.
    /// </summary>
    public sealed class CustomizationReplica
    {
        /// <summary>How long a customization for a key not here waits before it is dropped (s).</summary>
        public const double PendingSeconds = 30;

        private readonly RequestClient requests;
        private readonly ILog log;
        private readonly Func<bool> isGuest;
        private readonly Dictionary<string, (string data, double since)> pending = new Dictionary<string, (string, double)>();
        private ICustomizationWorld world;
        private double now;

        public CustomizationReplica(RequestClient requests, ILog log, Func<bool> isGuest)
        {
            this.requests = requests;
            this.log = log;
            this.isGuest = isGuest;
        }

        public int Pending => pending.Count;

        public ICustomizationWorld World
        {
            get => world;
            set
            {
                if (world != null)
                {
                    world.LocalChanged -= OnLocalChanged;
                }
                world = value;
                if (world != null)
                {
                    world.LocalChanged += OnLocalChanged;
                }
            }
        }

        private void OnLocalChanged(string key, string data)
        {
            if (!isGuest() || string.IsNullOrEmpty(key) || data == null || key.Length > CustomizationState.MaxKey || data.Length > CustomizationState.MaxData)
            {
                return;
            }
            pending.Remove(key);
            var w = new NetWriter();
            new CustomizationState { Key = key, Data = data }.WriteArgs(w);
            requests.Send(RequestKind.Customize, w.ToArray(), r =>
            {
                if (!r.Ok)
                {
                    log.Warn($"the host refused the change to customization {key}: {r.Reason}");
                }
            });
        }

        internal void OnState(CustomizationState m)
        {
            if (!isGuest() || world == null)
            {
                return;
            }
            if (world.Apply(m.Key, m.Data))
            {
                pending.Remove(m.Key);
            }
            else
            {
                pending[m.Key] = (m.Data, now);
            }
        }

        /// <summary>Retries the waiting ones; those waiting too long are dropped.</summary>
        internal void Tick(double time)
        {
            now = time;
            if (pending.Count == 0 || world == null)
            {
                return;
            }
            foreach (var kv in new List<KeyValuePair<string, (string data, double since)>>(pending))
            {
                if (world.Apply(kv.Key, kv.Value.data))
                {
                    pending.Remove(kv.Key);
                }
                else if (time - kv.Value.since > PendingSeconds)
                {
                    pending.Remove(kv.Key);
                    log.Warn($"customization {kv.Key}: nothing by that key here after {PendingSeconds:0} s");
                }
            }
        }

        internal void Clear() => pending.Clear();
    }
}
