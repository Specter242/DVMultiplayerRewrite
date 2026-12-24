using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>Transient proposal. A change in membership ends it, so it never needs a join snapshot.</summary>
    public sealed class TimeVote
    {
        internal const string Key = "DvMp.timevote.v1";
        public uint Token { get; internal set; }
        public byte Requester { get; internal set; }
        public double Seconds { get; internal set; }
        public TimeSkipKind Kind { get; internal set; }
        public long RequestedAt { get; internal set; }
        public double Deadline { get; internal set; }
        internal readonly HashSet<byte> Approvals = new HashSet<byte>();
        public string Duration
        {
            get
            {
                var time = TimeSpan.FromSeconds(Math.Ceiling(Seconds));
                return $"{(int)time.TotalHours}h {time.Minutes}m {time.Seconds}s";
            }
        }
        public int Yes => Approvals.Count;
        public int Total { get; internal set; }
        public bool Approved(byte player) => Approvals.Contains(player);

        public static TimeVote Read(LocalReplica local) => local?.PendingVote;

        public static void Cast(LocalReplica local, uint token, bool approve)
        {
            var w = new NetWriter(5);
            w.UInt(token);
            w.Bool(approve);
            local.SendModToServer(Key, w.ToArray());
        }

        internal static void Listen(LocalReplica local, Action<string> notify)
        {
            local.ModClient.Register(Key, (sender, data) =>
            {
                if (sender != HostSession.HostId) return;
                var r = new NetReader(data);
                uint token = r.UInt();
                if (token == 0)
                {
                    if (local.PendingVote == null) return;
                    local.PendingVote = null;
                    string reason = r.String();
                    if (!string.IsNullOrEmpty(reason)) notify(reason);
                    return;
                }
                var vote = new TimeVote
                {
                    Token = token, Requester = r.Byte(), Seconds = r.Double(), Kind = (TimeSkipKind)r.Byte(),
                    RequestedAt = (long)r.ULong(), Deadline = r.Double(), Total = r.Byte()
                };
                while (r.Remaining > 0) vote.Approvals.Add(r.Byte());
                bool first = local.PendingVote?.Token != token;
                local.PendingVote = vote;
                if (first) notify(vote.Requester == local.PlayerId ? "Time vote started. Everyone must agree."
                    : $"Player #{vote.Requester} wants to skip {vote.Duration}. Vote in Pause → Session.");
            });
        }
    }

    public sealed partial class HostSession
    {
        private TimeVote proposal;
        private uint lastVote;
        private readonly Dictionary<byte, double> nextProposal = new Dictionary<byte, double>();

        private RequestResult Propose(byte player, double seconds, TimeSkipKind kind)
        {
            if (proposal != null) return RequestResult.Refuse("a time vote is already in progress");
            if (nextProposal.TryGetValue(player, out double next) && now < next)
                return RequestResult.Refuse("wait a few seconds before proposing another skip");
            if (++lastVote == 0) lastVote++;
            proposal = new TimeVote
            {
                Token = lastVote, Requester = player, Seconds = seconds, Kind = kind,
                RequestedAt = GameClock.Now, Deadline = now + 30, Total = byId.Count
            };
            proposal.Approvals.Add(player);
            PublishVote();
            // Acknowledges the proposal. Only TimeSet signals a change to game time.
            return RequestResult.Accept(new byte[] { 1 });
        }

        private void PublishVote()
        {
            var w = new NetWriter();
            w.UInt(proposal.Token);
            w.Byte(proposal.Requester);
            w.Double(proposal.Seconds);
            w.Byte((byte)proposal.Kind);
            w.ULong((ulong)proposal.RequestedAt);
            w.Double(proposal.Deadline);
            w.Byte((byte)proposal.Total);
            foreach (byte player in proposal.Approvals) w.Byte(player);
            SendModToAll(TimeVote.Key, w.ToArray());
        }

        private void EndVote(string reason)
        {
            if (proposal == null) return;
            if (byId.ContainsKey(proposal.Requester)) nextProposal[proposal.Requester] = now + 5;
            proposal = null;
            var w = new NetWriter();
            w.UInt(0);
            w.String(reason);
            SendModToAll(TimeVote.Key, w.ToArray());
        }

        private void CheckVote()
        {
            if (proposal == null) return;
            if (now >= proposal.Deadline) EndVote("Time vote expired.");
            else if (GameClock == null || TimeSkip == TimeSkipPolicy.HostOnly || !Policy.RequireTimeVote ||
                (proposal.Kind == TimeSkipKind.FastTravel && !FastTravelSkipsTime))
                EndVote("Time vote canceled. Host settings changed.");
        }

        private void OnVote(byte player, byte[] data)
        {
            CheckVote();
            if (proposal == null || !byId.ContainsKey(player) || proposal.Approved(player) ||
                data.Length != 5 || data[4] > 1) return;
            var r = new NetReader(data);
            if (r.UInt() != proposal.Token) return;
            if (!r.Bool())
            {
                EndVote("Time skip declined.");
                return;
            }
            proposal.Approvals.Add(player);
            if (proposal.Yes < proposal.Total)
            {
                PublishVote();
                return;
            }
            var vote = proposal;
            // Deliver TimeSet first so the requester can match the bed cooldown to the proposal.
            string outcome = "The host could not apply the time skip.";
            try
            {
                var result = ApplySkip(vote.Requester, vote.Seconds);
                outcome = result.Ok ? "" : "Time skip refused: " + result.Reason;
            }
            finally { EndVote(outcome); }
        }
    }
}
