using System;
using System.Globalization;
using DvMp.Core.Net;
using DvMp.Transport.LiteNet;

namespace DvMp
{
    /// <summary>Where a guest connects: a direct address and UDP port, or a host's Steam ID.</summary>
    public sealed class Endpoint
    {
        /// <summary>The lowest individual-account Steam ID (universe 1, type 1, instance 1).</summary>
        private const ulong FirstSteamId = 76561197960265729UL;

        private readonly Func<ITransport> connect;

        private Endpoint(string label, bool overSteam, Func<ITransport> connect, string address = null)
        {
            Label = label;
            Address = address ?? label;
            OverSteam = overSteam;
            this.connect = connect;
        }

        public string Label { get; }

        /// <summary>What <see cref="Parse"/> takes back: the Steam ID, or the address and port.</summary>
        public string Address { get; }

        public bool OverSteam { get; }

        public ITransport Connect() => connect();

        public static Endpoint Direct(string address, int port) => new Endpoint($"{address}:{port}", false, () => LiteNetTransport.ConnectTo(address, port));

        internal static Endpoint Custom(string label, Func<ITransport> connect) => new Endpoint(label, false, connect);

        public static Endpoint Steam(ulong hostId) => new Endpoint($"Steam {hostId}", true, () => SteamTransport.ConnectTo(hostId),
            hostId.ToString(CultureInfo.InvariantCulture));

        /// <summary>
        /// What a player typed: a Steam ID (17 digits, as Steam shows it), or an address with an
        /// optional port (7777 by default). Null when it is neither.
        /// </summary>
        public static Endpoint Parse(string text)
        {
            text = text?.Trim() ?? "";
            if (ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id >= FirstSteamId)
            {
                return Steam(id);
            }
            int colon = text.LastIndexOf(':');
            string address = colon < 0 ? text : text.Substring(0, colon);
            int port = 7777;
            if (address.Length == 0 || (colon >= 0 && !int.TryParse(text.Substring(colon + 1), out port)) || port <= 0 || port > 65535)
            {
                return null;
            }
            return Direct(address, port);
        }
    }
}
