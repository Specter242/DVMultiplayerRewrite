using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public sealed partial class PlayerInfo
    {
        internal readonly RequestLedger Ledger = new RequestLedger();

        private double requestSecond = double.NaN;
        private int requestsThisSecond;

        /// <summary>Counts a request; false when this player sent more than the limit this second.</summary>
        internal bool AllowRequest(double now, int perSecond)
        {
            double second = Math.Floor(now);
            if (second != requestSecond)
            {
                requestSecond = second;
                requestsThisSecond = 0;
            }
            return ++requestsThisSecond <= perSecond;
        }

        internal int RequestsThisSecond => requestsThisSecond;
    }

    public sealed partial class HostSession
    {
        private readonly Dictionary<RequestKind, Func<PlayerInfo, NetReader, RequestResult>> handlers = new Dictionary<RequestKind, Func<PlayerInfo, NetReader, RequestResult>>();

        public int MaxRequestsPerSecond { get; set; } = 20;

        /// <summary>A player sending this many times the request limit in a second is disconnected.</summary>
        public const int FloodFactor = 10;

        public void RegisterRequest(RequestKind kind, Func<PlayerInfo, NetReader, RequestResult> handler) => handlers[kind] = handler;

        private void OnRequest(PlayerInfo player, Request m)
        {
            bool known = player.Ledger.TryGet(m.Id, out var answer);
            if (!player.AllowRequest(now, MaxRequestsPerSecond))
            {
                if (player.RequestsThisSecond > MaxRequestsPerSecond * FloodFactor)
                {
                    if (player.RequestsThisSecond == MaxRequestsPerSecond * FloodFactor + 1)
                    {
                        log.Warn($"player {player.Id}: more than {MaxRequestsPerSecond * FloodFactor} requests in a second; disconnected");
                        player.Kicked = true;
                        transport.Disconnect(player.Peer, "too many requests");
                    }
                    return;
                }
                if (!known)
                {
                    answer = new Response { Id = m.Id, Ok = false, Reason = "too many requests; slow down", Result = Array.Empty<byte>() };
                    if (!player.Ledger.IsStale(m.Id))
                    {
                        player.Ledger.Add(answer);
                    }
                }
                // A known ID gets its recorded answer again, without a log line.
            }
            else if (known)
            {
                log.Info($"request {m.Id} from {player.Id} seen before; same answer ({(answer.Ok ? "accepted" : "refused")})");
            }
            else if (player.Ledger.IsStale(m.Id))
            {
                // Answered long ago and forgotten: refuse rather than act a second time.
                log.Warn($"request {m.Id} from {player.Id} is older than its last {RequestLedger.Capacity} answers; refused unseen");
                answer = new Response { Id = m.Id, Ok = false, Reason = "this request is too old", Result = Array.Empty<byte>() };
            }
            else
            {
                RequestResult result;
                if (player.Id != HostId && Policy.Denial(m.Kind) is string denial)
                {
                    result = RequestResult.Refuse(denial);
                }
                else if (!handlers.TryGetValue(m.Kind, out var handler))
                {
                    result = RequestResult.Refuse($"the host does not handle {m.Kind} requests");
                }
                else
                {
                    try
                    {
                        result = handler(player, new NetReader(m.Args));
                    }
                    catch (Exception e)
                    {
                        log.Warn($"request {m.Kind} {m.Id} from {player.Id}: {e.GetType().Name}: {e.Message}");
                        result = RequestResult.Refuse($"the host could not do it ({e.GetType().Name})");
                    }
                }
                answer = new Response { Id = m.Id, Ok = result.Ok, Reason = result.Reason ?? "", Result = result.Result };
                player.Ledger.Add(answer);
            }
            SendTo(player.Id, Channel.Reliable, Bytes(answer.Write));
        }
    }
}
