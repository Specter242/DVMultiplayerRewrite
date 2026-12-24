using System;

namespace DvMp.Core.Session
{
    // Stable wire values. Calls describe intent and never operate equipment or grant control.
    public enum CrewCallout : byte
    {
        Stop = 0,
        BrakeCheck = 1,
        Couple = 2,
        SwitchSet = 3,
        ReadyToDepart = 4,
        RequestAuthority = 5,
        Acknowledge = 6,
        OneCar = 7,
        TwoCars = 8,
        FiveCars = 9,
        Ping = 10, // Selector only. MapPings uses its own host-validated channel.
        Invite = 11, // Selector only. CrewJobs checks the selected membership.
    }

    /// <summary>Session-wide radio calls. Only the host identifies the sender. No calls are replayed on join.</summary>
    public static class CrewCallouts
    {
        internal const string Key = "DvMp.callout.v1";

        public static string Label(CrewCallout call) => call switch
        {
            CrewCallout.Invite => "Invite to job",
            CrewCallout.Ping => "Mark my location",
            CrewCallout.Stop => "Stop!",
            CrewCallout.BrakeCheck => "Check brakes",
            CrewCallout.Couple => "Couple up",
            CrewCallout.SwitchSet => "Switch set",
            CrewCallout.ReadyToDepart => "Ready to depart",
            CrewCallout.RequestAuthority => "Request authority",
            CrewCallout.Acknowledge => "Acknowledged",
            CrewCallout.OneCar => "One car",
            CrewCallout.TwoCars => "Two cars",
            CrewCallout.FiveCars => "Five cars",
            _ => throw new ArgumentOutOfRangeException(nameof(call))
        };

        internal static void Install(HostSession host)
        {
            // A distance call must never keep that player from immediately calling Stop.
            var nextCall = new double[HostSession.MaxPlayers];
            var nextStop = new double[HostSession.MaxPlayers];
            host.ModServer.Register(Key, (sender, data) =>
            {
                if (data.Length != 1 || data[0] > (byte)CrewCallout.FiveCars || !host.Players.ContainsKey(sender))
                    return;

                var next = data[0] == (byte)CrewCallout.Stop ? nextStop : nextCall;
                if (host.HostTime < next[sender])
                    return;
                next[sender] = host.HostTime + 1;
                host.SendModToAll(Key, new[] { sender, data[0] });
            });
            host.PlayerLeaving += player => nextCall[player.Id] = nextStop[player.Id] = 0;
        }

        public static void Send(LocalReplica local, CrewCallout call)
        {
            if (call == CrewCallout.Ping) MapPings.Send(local);
            else local.SendModToServer(Key, new[] { (byte)call });
        }

        public static void Listen(LocalReplica local, Action<byte, CrewCallout> receive)
        {
            local.ModClient.Register(Key, (source, data) =>
            {
                // Other players can use directed and broadcast mod routes. Only trust host envelopes.
                if (source == HostSession.HostId && data.Length == 2 &&
                    data[0] < HostSession.MaxPlayers && data[1] <= (byte)CrewCallout.FiveCars)
                    receive(data[0], (CrewCallout)data[1]);
            });
        }
    }
}
