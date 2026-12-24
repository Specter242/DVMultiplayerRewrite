using DV.Utils;
using DV.WeatherSystem;
using DvMp.Core.Net;
using DvMp.Core.Session;
using UnityEngine;

namespace DvMp
{
    public static class GameWeather
    {
        public const string Key = "DvMp.weather";

        private static LocalReplica local;
        private static HostSession host;
        private static float nextSend;
        private static float sent = -1;
        private static float? hosts;

        public static void Attach(LocalReplica session, HostSession hostSession)
        {
            if (local != null)
            {
                local.Mods.WorldChanged -= OnWorld;
            }
            local = session;
            host = hostSession;
            sent = -1;
            hosts = null;
            local.Mods.WorldChanged += OnWorld;
        }

        private static void OnWorld(string key)
        {
            if (key == Key && local.Mods.TryGetWorld(Key, out var value) && value.Length >= 4)
            {
                float wet = new NetReader(value).Float();
                hosts = float.IsNaN(wet) ? (float?)null : Mathf.Clamp01(wet);
            }
        }

        /// <summary>Every frame: the host sends, a joined guest applies.</summary>
        public static void Tick(Runner runner)
        {
            if (runner == null || runner.Host == null && runner.Client == null)
            {
                return;
            }
            var driver = SingletonBehaviour<WeatherDriver>.Instance;
            if (driver == null)
            {
                return;
            }
            if (runner.Host != null && runner.Host == host)
            {
                if (Time.realtimeSinceStartup < nextSend)
                {
                    return;
                }
                nextSend = Time.realtimeSinceStartup + 1;
                float wet = driver.WetnessValue.RealValue;
                if (Mathf.Abs(wet - sent) < 0.002f)
                {
                    return;
                }
                sent = wet;
                var w = new NetWriter(4);
                w.Float(wet);
                host.SetWorldModState(Key, w.ToArray());
            }
            else if (runner.Client != null && runner.Client.State == ClientState.Joined && hosts.HasValue)
            {
                driver.WetnessValue.RealValue = hosts.Value;
            }
        }
    }
}
