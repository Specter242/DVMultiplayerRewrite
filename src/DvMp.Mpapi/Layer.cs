using System;
using System.Collections.Generic;
using System.Reflection;
using DvMp.Core.Mpapi;
using DvMp.Core.Session;
using MPAPI.Interfaces;
using UnityEngine;

namespace DvMp.Mpapi
{
    public static class Layer
    {
        private static Session session;

        /// <summary>Registers the API on <c>MPAPI.MultiplayerAPI</c> and starts following DvMp's sessions. Once.</summary>
        public static void Start(IMpapiHost host)
        {
            if (session != null)
            {
                return;
            }
            var registrar = new Registrar(host.Log);
            session = new Session(host, registrar);
            registrar.RegisterApi(session.Api);
            var go = new GameObject("DvMp.Mpapi");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Pump>().Session = session;
            host.Log.Info($"MPAPI layer started: Multiplayer's API {MpapiGate.ApiVersion} over DvMp {host.Version}");
        }
    }

    /// <summary>Runs the layer once a frame.</summary>
    internal sealed class Pump : MonoBehaviour
    {
        public Session Session;

        private void Update()
        {
            try
            {
                Session?.Update();
            }
            catch (Exception e)
            {
                Session?.Notes.Throttled("update", $"MPAPI layer: {e}");
            }
        }
    }

    /// <summary>
    /// <c>MPAPI.MultiplayerAPI</c>'s registration methods, internal to the upstream assembly
    /// (visible to Multiplayer only), called by reflection so its source stays unchanged. A mod's
    /// <c>ServerStarted</c>/<c>ClientStarted</c> handler that throws stops the handlers after it,
    /// as under Multiplayer; the throw is logged.
    /// </summary>
    internal sealed class Registrar
    {
        private readonly ILog log;
        private readonly MethodInfo registerApi, registerServer, registerClient, clearServer, clearClient;

        public Registrar(ILog log)
        {
            this.log = log;
            var t = typeof(MPAPI.MultiplayerAPI);
            registerApi = Find(t, "RegisterAPI", typeof(IMultiplayerAPI));
            registerServer = Find(t, "RegisterServer", typeof(IServer));
            registerClient = Find(t, "RegisterClient", typeof(IClient));
            clearServer = Find(t, "ClearServer");
            clearClient = Find(t, "ClearClient");
        }

        private static MethodInfo Find(Type t, string name, params Type[] args) =>
            t.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, args, null)
            ?? throw new MissingMethodException(t.FullName, name);

        public void RegisterApi(IMultiplayerAPI api) => Call(registerApi, "RegisterAPI", api);

        public void RegisterServer(IServer server) => Call(registerServer, "ServerStarted", server);

        public void RegisterClient(IClient client) => Call(registerClient, "ClientStarted", client);

        public void ClearServer() => Call(clearServer, "ServerStopped");

        public void ClearClient() => Call(clearClient, "ClientStopped");

        private void Call(MethodInfo m, string what, params object[] args)
        {
            try
            {
                m.Invoke(null, args);
            }
            catch (TargetInvocationException e)
            {
                log.Warn($"MPAPI: a mod's {what} handler threw (handlers after it did not run): {e.InnerException}");
            }
        }
    }

    /// <summary>Log lines said once, and repeated failures counted rather than flooding the log.</summary>
    internal sealed class Notes
    {
        private readonly ILog log;
        private readonly HashSet<string> said = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);

        public Notes(ILog log)
        {
            this.log = log;
        }

        public void Info(string text) => log.Info("MPAPI: " + text);

        /// <summary>Logs <paramref name="text"/> the first time <paramref name="key"/> comes up.</summary>
        public void Once(string key, string text)
        {
            if (said.Add(key))
            {
                log.Info("MPAPI: " + text);
            }
        }

        /// <summary>A failure: logged the first time and every 100th after, with the count.</summary>
        public void Throttled(string key, string text)
        {
            counts.TryGetValue(key, out int n);
            counts[key] = ++n;
            if (n == 1 || n % 100 == 0)
            {
                log.Warn($"MPAPI: {text}{(n > 1 ? $" ({n} times)" : "")}");
            }
        }
    }
}
