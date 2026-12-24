namespace DvMp.Core.Session
{
    /// <summary>One explicit retry of a previously joined game. Never persisted or scheduled automatically.</summary>
    public sealed class ReconnectOffer
    {
        public string Address { get; }
        public string Name { get; }
        private readonly string playerKey;
        private bool consumed;

        private ReconnectOffer(string address, string name, string playerKey)
        {
            Address = address;
            Name = name;
            this.playerKey = playerKey;
        }

        public static ReconnectOffer AfterDisconnect(string address, string name, string playerKey, bool wasJoined, ClientState state)
        {
            // A kick arrives as Refused, including when its only delivery is the disconnect reason.
            if (!wasJoined || state != ClientState.Disconnected || string.IsNullOrEmpty(address) || string.IsNullOrEmpty(playerKey))
            {
                return null;
            }
            return new ReconnectOffer(address, name, playerKey);
        }

        public bool CanOffer(string currentKey) => !consumed && playerKey == currentKey;

        public bool Consume(bool accepted, string currentKey)
        {
            bool retry = accepted && CanOffer(currentKey);
            consumed = true;
            return retry;
        }
    }
}
