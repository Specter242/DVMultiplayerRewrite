using System;
using System.Globalization;
using System.Text;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>Single-line messages to the current session. The host stamps the sender and keeps no history.</summary>
    public static class SessionChat
    {
        public const int MaxLength = 96;
        internal const string Key = "DvMp.chat.v1";
        internal const string CrewKey = "DvMp.chat.crew.v1";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static void Install(HostSession host)
        {
            var next = new double[HostSession.MaxPlayers];
            host.ModServer.Register(Key, (sender, data) =>
            {
                if (!host.Players.ContainsKey(sender) || host.HostTime < next[sender] || Decode(data, 0) == null)
                    return;

                next[sender] = host.HostTime + 1;
                var relay = new byte[data.Length + 1];
                relay[0] = sender;
                Buffer.BlockCopy(data, 0, relay, 1, data.Length);
                host.SendModToAll(Key, relay);
            });
            var changedNotice = new double[HostSession.MaxPlayers];
            var rateNotice = new double[HostSession.MaxPlayers];
            host.ModServer.Register(CrewKey, (sender, data) =>
            {
                if (!host.Players.ContainsKey(sender) || data.Length <= 4) return;
                uint token = new NetReader(data).UInt();
                bool changed = !host.CrewJobs.Includes(sender, token);
                if (changed || host.HostTime < next[sender])
                {
                    // A one-byte reply to the sender only. Never resend a rejected draft.
                    var nextNotice = changed ? changedNotice : rateNotice;
                    if (host.HostTime >= nextNotice[sender])
                    {
                        nextNotice[sender] = changed ? host.HostTime + 1 : next[sender];
                        host.SendModToPlayer(sender, CrewKey, new[] { (byte)(changed ? 1 : 2) });
                    }
                    return;
                }
                if (Decode(data, 4) == null) return;
                next[sender] = host.HostTime + 1;
                var relay = new byte[data.Length + 1];
                relay[0] = sender;
                Buffer.BlockCopy(data, 0, relay, 1, data.Length);
                foreach (byte id in host.Players.Keys)
                    if (host.CrewJobs.Includes(id, token))
                        host.SendModToPlayer(id, CrewKey, relay);
            });
            host.PlayerLeaving += player => next[player.Id] = changedNotice[player.Id] = rateNotice[player.Id] = 0;
        }

        /// <summary>True when submitted. Only the host echo confirms delivery after rate limiting.</summary>
        public static bool Send(LocalReplica local, string message)
        {
            if (!Valid(message))
                return false;
            local.SendModToServer(Key, Utf8.GetBytes(message));
            return true;
        }

        // The destination is fixed when the composer opens. A changed assignment never
        // redirects a draft to another crew or the session-wide channel.
        public static bool SendCrew(LocalReplica local, uint token, string message)
        {
            if (token == 0 || token != CrewJobs.Selected(local, local.PlayerId) || !Valid(message)) return false;
            var bytes = Utf8.GetBytes(message);
            var writer = new NetWriter(4 + bytes.Length);
            writer.UInt(token);
            writer.Bytes(bytes, 0, bytes.Length);
            local.SendModToServer(CrewKey, writer.ToArray());
            return true;
        }

        public static void ListenCrew(LocalReplica local, Action<byte, uint, string> receive, Action<string> rejected = null)
        {
            local.ModClient.Register(CrewKey, (source, data) =>
            {
                if (source != HostSession.HostId) return;
                if (data.Length == 1 && (data[0] == 1 || data[0] == 2))
                {
                    rejected?.Invoke(data[0] == 1 ? "Crew changed. Message not sent." :
                        "Message not sent. Wait one second between messages.");
                    return;
                }
                if (data.Length <= 5 || data[0] >= HostSession.MaxPlayers) return;
                uint token = new NetReader(data, 1, 4).UInt();
                if (token != 0 && Decode(data, 5) is string message) receive(data[0], token, message);
            });
        }

        public static void Listen(LocalReplica local, Action<byte, string> receive)
        {
            local.ModClient.Register(Key, (source, data) =>
            {
                if (source == HostSession.HostId && data.Length > 1 && data[0] < HostSession.MaxPlayers &&
                    Decode(data, 1) is string message)
                    receive(data[0], message);
            });
        }

        private static string Decode(byte[] data, int offset)
        {
            // A UTF-16 code unit needs at most three UTF-8 bytes, even for a surrogate pair.
            int count = data.Length - offset;
            if (count <= 0 || count > MaxLength * 3)
                return null;
            try
            {
                var message = Utf8.GetString(data, offset, count);
                return Valid(message) ? message : null;
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        private static bool Valid(string message)
        {
            if (message == null || message.Length > MaxLength || string.IsNullOrWhiteSpace(message))
                return false;

            int marks = 0;
            for (int i = 0; i < message.Length; i++)
            {
                if (!Allowed(message, i, ref marks))
                    return false;
                if (char.IsSurrogatePair(message, i))
                    i++;
            }
            return true;
        }

        /// <summary>Keep the safe parts of a roster label, truncating only between Unicode scalars.</summary>
        public static string Label(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            const int limit = 18;
            var result = new StringBuilder(limit);
            int marks = 0;
            for (int i = 0; i < value.Length && result.Length < limit;)
            {
                int width = char.IsSurrogatePair(value, i) ? 2 : 1;
                if (Allowed(value, i, ref marks))
                {
                    if (result.Length + width > limit) break;
                    result.Append(value, i, width);
                }
                i += width;
            }
            return result.ToString();
        }

        private static bool Allowed(string message, int i, ref int marks)
        {
            // TextMeshPro can expand backslash escapes after validation.
            if (message[i] == '<' || message[i] == '>' || message[i] == '\\')
                return false;
            switch (CharUnicodeInfo.GetUnicodeCategory(message, i))
            {
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.SpacingCombiningMark:
                case UnicodeCategory.EnclosingMark:
                    return ++marks <= 3;
                case UnicodeCategory.Control:
                case UnicodeCategory.Format: // Includes bidirectional overrides and isolates.
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.Surrogate: // Unpaired.
                    return false;
                default:
                    marks = 0;
                    return true;
            }
        }
    }
}
