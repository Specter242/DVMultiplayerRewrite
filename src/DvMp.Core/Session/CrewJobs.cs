using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>Voluntary crew membership. Never takes a job, moves paperwork or pays a wage.</summary>
    public sealed class CrewJobs
    {
        private const string Key = "DvMp.crew.jobs.v1";
        private const string InviteKey = "DvMp.crew.invite.v1";
        private const string Catalog = "DvMp.crew.active.v1";
        private static readonly ConditionalWeakTable<byte[], IReadOnlyList<(uint token, string job)>> decoded =
            new ConditionalWeakTable<byte[], IReadOnlyList<(uint, string)>>();
        private readonly HostSession host;
        public JobLeads Leads { get; }
        private readonly uint[] members = new uint[HostSession.MaxPlayers];
        private bool dirty;
        private double publishAt;
        private Dictionary<(uint chain, string job), uint> tokens = new Dictionary<(uint, string), uint>();
        private uint sequence;
        private readonly Dictionary<uint, byte[]> sheets = new();
        private uint[] order = Array.Empty<uint>();

        public void SetSheet(uint chain, string job, JobSheet sheet)
        {
            if (!tokens.TryGetValue((chain, job), out uint token)) return;
            var bytes = sheet?.Encode(token) ?? Array.Empty<byte>();
            if (sheets.TryGetValue(token, out var old) && old.SequenceEqual(bytes)) return;
            sheets[token] = bytes;
            host.SetWorldModState(JobSheet.Key(Array.IndexOf(order, token)), bytes);
        }

        internal CrewJobs(HostSession host)
        {
            this.host = host;
            Leads = new JobLeads(host, this);
            host.ModServer.Register(Key, (id, data) =>
            {
                if (data.Length != 4 || !host.Players.ContainsKey(id)) return;
                uint token = new NetReader(data).UInt();
                if (token == members[id] || (token != 0 && !tokens.ContainsValue(token))) return;
                Leads.Leave(id, members[id]);
                members[id] = token;
                dirty = true;
            });
            var nextInvite = new double[HostSession.MaxPlayers];
            var warnAt = new double[HostSession.MaxPlayers];
            host.ModServer.Register(InviteKey, (sender, data) =>
            {
                if (data.Length != 4 || !host.Players.ContainsKey(sender)) return;
                uint token = new NetReader(data).UInt();
                bool changed = !Includes(sender, token);
                if (changed || host.HostTime < nextInvite[sender])
                {
                    if (host.HostTime >= warnAt[sender])
                    {
                        warnAt[sender] = host.HostTime + 1;
                        host.SendModToPlayer(sender, InviteKey, new[] { (byte)(changed ? 2 : 1) });
                    }
                    return;
                }
                nextInvite[sender] = host.HostTime + 10;
                var relay = new byte[5];
                relay[0] = sender;
                Buffer.BlockCopy(data, 0, relay, 1, 4);
                host.SendModToAll(InviteKey, relay);
            });
            host.PlayerLeaving += player =>
            {
                nextInvite[player.Id] = warnAt[player.Id] = 0;
                if (!dirty && members[player.Id] == 0) return;
                members[player.Id] = 0;
                Publish();
            };
        }

        public void SetActive(IEnumerable<(uint chain, string job)> active)
        {
            var current = new Dictionary<(uint chain, string job), uint>();
            foreach (var entry in active)
            {
                // Bound a single snapshot well below the mod payload limit, including UTF-8.
                if (current.Count == 128) break;
                if (string.IsNullOrWhiteSpace(entry.job) || entry.job.Length > 96 || current.ContainsKey(entry)) continue;
                if (!tokens.TryGetValue(entry, out uint token))
                {
                    if (++sequence == 0) sequence++;
                    token = sequence;
                }
                current.Add(entry, token);
            }
            if (current.Count == tokens.Count && current.Keys.All(tokens.ContainsKey)) return;
            tokens = current;
            for (int i = 0; i < members.Length; i++)
                if (members[i] != 0 && !tokens.ContainsValue(members[i])) members[i] = 0;
            var writer = new NetWriter();
            var sorted = tokens.OrderBy(p => p.Key.job, StringComparer.Ordinal).ThenBy(p => p.Value).ToArray();
            foreach (var pair in sorted)
            {
                writer.UInt(pair.Value);
                writer.String(pair.Key.job);
            }
            host.SetWorldModState(Catalog, writer.ToArray());
            Leads.Sync(tokens);
            // Reuse bounded catalog slots, with the token inside each sheet to reject stale reads.
            var previous = order;
            order = sorted.Select(p => p.Value).ToArray();
            foreach (uint retired in previous.Except(order)) sheets.Remove(retired);
            for (int i = 0; i < Math.Max(order.Length, previous.Length); i++)
            {
                if (i < order.Length && i < previous.Length && order[i] == previous[i]) continue;
                if (i < order.Length && sheets.TryGetValue(order[i], out var data))
                    host.SetWorldModState(JobSheet.Key(i), data);
                else if (i < previous.Length) host.SetWorldModState(JobSheet.Key(i), Array.Empty<byte>());
            }
            Publish();
        }

        internal void Tick()
        {
            Leads.Tick();
            // Coalesce rapid selections without dropping the last valid command.
            if (dirty && host.HostTime >= publishAt) Publish();
        }

        private void Publish()
        {
            dirty = false;
            publishAt = host.HostTime + 0.1;
            // A single player's change should not resend the whole catalog.
            var writer = new NetWriter();
            foreach (uint member in members) writer.UInt(member);
            host.SetWorldModState(Key, writer.ToArray());
        }

        internal bool Includes(byte id, uint token) => token != 0 && members[id] == token;

        // The job is fixed when the sender selects the invitation. Joining is always voluntary.
        public static bool Invite(LocalReplica local, uint token)
        {
            if (token == 0 || Selected(local, local.PlayerId) != token) return false;
            var writer = new NetWriter();
            writer.UInt(token);
            local.SendModToServer(InviteKey, writer.ToArray());
            return true;
        }

        public static void ListenInvites(LocalReplica local, Action<byte, uint> receive, Action<string> refused = null)
        {
            local.ModClient.Register(InviteKey, (source, data) =>
            {
                if (source != HostSession.HostId) return;
                if (data.Length == 1 && (data[0] == 1 || data[0] == 2))
                {
                    refused?.Invoke(data[0] == 1 ? "Wait 10 seconds between invitations." : "Crew changed. Invitation not sent.");
                    return;
                }
                if (data.Length != 5 || data[0] >= HostSession.MaxPlayers) return;
                uint token = new NetReader(data, 1, 4).UInt();
                if (List(local).Any(job => job.token == token)) receive(data[0], token);
            });
        }

        public static void Join(LocalReplica local, uint token)
        {
            var writer = new NetWriter();
            writer.UInt(token);
            local.SendModToServer(Key, writer.ToArray());
        }

        public static IReadOnlyList<(uint token, string job)> List(LocalReplica local)
        {
            if (local == null || !local.Mods.TryGetWorld(Catalog, out var data) || data.Length == 0)
                return Array.Empty<(uint, string)>();
            return decoded.GetValue(data, Decode);
        }

        private static IReadOnlyList<(uint token, string job)> Decode(byte[] data)
        {
            var reader = new NetReader(data);
            var jobs = new List<(uint, string)>();
            try
            {
                while (reader.Remaining > 0) jobs.Add((reader.UInt(), reader.String()));
            }
            catch (MalformedMessageException) { return Array.Empty<(uint, string)>(); }
            return jobs.AsReadOnly();
        }

        public static uint Selected(LocalReplica local, byte player)
        {
            if (local == null || player >= HostSession.MaxPlayers || !local.Mods.TryGetWorld(Key, out var data) ||
                data.Length < HostSession.MaxPlayers * 4) return 0;
            return new NetReader(data, player * 4, 4).UInt();
        }

        public static string Assignment(LocalReplica local, byte player)
        {
            uint token = Selected(local, player);
            if (token == 0) return null;
            var jobs = List(local);
            for (int i = 0; i < jobs.Count; i++)
                if (jobs[i].token == token) return jobs[i].job;
            return null;
        }
    }
}
