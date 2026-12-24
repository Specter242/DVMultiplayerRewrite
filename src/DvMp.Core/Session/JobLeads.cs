using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    // Session responsibility only. A transfer never takes, completes or reprints a job.
    public sealed class JobLeads
    {
        public sealed class State
        {
            public byte Owner { get; internal set; }
            public uint Revision { get; internal set; }
            public bool Offered { get; internal set; }
            internal double Deadline;
            internal string Job;
        }

        private const string Key = "DvMp.job.leads.v1";
        private readonly HostSession host;
        private readonly CrewJobs crew;
        private readonly Dictionary<uint, State> states = new();
        private readonly double[] next = new double[HostSession.MaxPlayers];
        private static readonly ConditionalWeakTable<byte[], Dictionary<uint, State>> cache = new();
        private uint revision;
        public Func<byte, string, bool> CanAccept { get; set; }
        public Func<string, bool> IsActive { get; set; }
        public event Action<string, byte> Transferred;

        internal JobLeads(HostSession host, CrewJobs crew)
        {
            this.host = host;
            this.crew = crew;
            host.ModServer.Register(Key, Handle);
            host.PlayerLeaving += player =>
            {
                next[player.Id] = 0;
                bool changed = false;
                foreach (var pair in states)
                {
                    var state = pair.Value;
                    if (state.Owner != player.Id) continue;
                    Update(state, HostSession.HostId, false);
                    Transferred?.Invoke(state.Job, state.Owner);
                    var message = new NetWriter();
                    message.Byte(2);
                    message.UInt(pair.Key);
                    host.SendModToPlayer(HostSession.HostId, Key, message.ToArray());
                    changed = true;
                }
                if (changed) Publish();
            };
        }

        private void Update(State state, byte owner, bool offer)
        {
            if (++revision == 0) revision++;
            state.Revision = revision;
            state.Owner = owner;
            state.Offered = offer;
            state.Deadline = offer ? host.HostTime + 30 : 0;
        }

        internal void Sync(Dictionary<(uint chain, string job), uint> active)
        {
            foreach (uint old in states.Keys.Except(active.Values).ToArray()) states.Remove(old);
            foreach (var entry in active)
            {
                if (states.ContainsKey(entry.Value)) continue;
                var state = new State { Job = entry.Key.job };
                Update(state, HostSession.HostId, false);
                states.Add(entry.Value, state);
            }
            Publish();
        }

        public void SetTaker(string job, byte player)
        {
            if (!host.Players.ContainsKey(player)) return;
            var state = states.Values.FirstOrDefault(s => s.Job == job);
            if (state == null || state.Owner == player) return;
            Update(state, player, false);
            Publish();
        }

        internal void Leave(byte player, uint token)
        {
            if (states.TryGetValue(token, out var state) && state.Owner == player && state.Offered)
            {
                Update(state, player, false);
                Publish();
            }
        }

        internal void Tick()
        {
            bool changed = false;
            foreach (var pair in states)
            {
                var state = pair.Value;
                if (!state.Offered || (host.HostTime < state.Deadline && crew.Includes(state.Owner, pair.Key))) continue;
                Update(state, state.Owner, false);
                changed = true;
            }
            if (changed) Publish();
        }

        private void Handle(byte player, byte[] data)
        {
            if (data.Length != 8 || !host.Players.ContainsKey(player) || host.HostTime < next[player]) return;
            var reader = new NetReader(data);
            uint token = reader.UInt(), expected = reader.UInt();
            if (!states.TryGetValue(token, out var state) || state.Revision != expected ||
                !crew.Includes(player, token) || IsActive?.Invoke(state.Job) == false) return;
            if (state.Owner == player)
            {
                Update(state, player, !state.Offered);
            }
            else
            {
                if (!state.Offered || host.HostTime >= state.Deadline || !crew.Includes(state.Owner, token)) return;
                if (CanAccept?.Invoke(player, state.Job) == false)
                {
                    next[player] = host.HostTime + 1;
                    host.SendModToPlayer(player, Key, new byte[] { 1 });
                    return;
                }
                Update(state, player, false);
                Transferred?.Invoke(state.Job, player);
            }
            next[player] = host.HostTime + 0.25;
            Publish();
            var notice = new NetWriter();
            notice.UInt(token);
            notice.UInt(state.Revision);
            var bytes = notice.ToArray();
            foreach (byte id in host.Players.Keys)
                if (crew.Includes(id, token)) host.SendModToPlayer(id, Key, bytes);
        }

        private void Publish()
        {
            var writer = new NetWriter();
            foreach (var pair in states)
            {
                writer.UInt(pair.Key);
                writer.UInt(pair.Value.Revision);
                writer.Byte(pair.Value.Owner);
                writer.Bool(pair.Value.Offered);
            }
            host.SetWorldModState(Key, writer.ToArray());
        }

        private static Dictionary<uint, State> Decode(byte[] data)
        {
            var result = new Dictionary<uint, State>();
            if (data.Length % 10 != 0 || data.Length > 1280) return result;
            var reader = new NetReader(data);
            while (reader.Remaining > 0)
            {
                uint token = reader.UInt(), version = reader.UInt();
                byte owner = reader.Byte(), offered = reader.Byte();
                if (owner >= HostSession.MaxPlayers || offered > 1 || token == 0 || version == 0 || result.ContainsKey(token))
                    return new Dictionary<uint, State>();
                result.Add(token, new State { Owner = owner, Revision = version, Offered = offered == 1 });
            }
            return result;
        }

        public static State Read(LocalReplica local, uint token)
        {
            if (token == 0 || local == null || !local.Mods.TryGetWorld(Key, out var data)) return null;
            return cache.GetValue(data, Decode).TryGetValue(token, out var state) ? state : null;
        }

        public static void Act(LocalReplica local, uint token, uint revision)
        {
            var writer = new NetWriter();
            writer.UInt(token);
            writer.UInt(revision);
            local.SendModToServer(Key, writer.ToArray());
        }

        public static void Listen(LocalReplica local, Action<string> notify)
        {
            local.ModClient.Register(Key, (source, data) =>
            {
                if (source != HostSession.HostId) return;
                if (data.Length == 1 && data[0] == 1)
                    notify("Job limit reached. Finish a job before taking the lead.");
                if (local.PlayerId == HostSession.HostId && data.Length == 5 && data[0] == 2)
                {
                    uint inherited = new NetReader(data, 1, 4).UInt();
                    string name = CrewJobs.List(local).FirstOrDefault(j => j.token == inherited).job;
                    if (name != null) notify($"You took over {SessionChat.Label(name)} after its lead disconnected.");
                    return;
                }
                if (data.Length != 8) return;
                var reader = new NetReader(data);
                uint token = reader.UInt();
                var state = Read(local, token);
                if (state == null || state.Revision != reader.UInt()) return;
                string job = SessionChat.Label(CrewJobs.List(local).FirstOrDefault(j => j.token == token).job);
                if (job.Length == 0) return;
                notify(state.Offered ? $"{job}  ·  #{state.Owner} offers the lead for 30 seconds. Open the job sheet." :
                    $"{job}  ·  Lead #{state.Owner}");
            });
        }
    }
}
