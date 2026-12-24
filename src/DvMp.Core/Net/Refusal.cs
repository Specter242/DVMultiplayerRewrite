using System;
using System.Text;

namespace DvMp.Core.Net
{
    /// <summary>
    /// A refusal's reason, carried in the disconnect itself as well as in the Refuse message: a
    /// transport may close before the message is delivered (direct IP), so the guest reads the
    /// reason from whichever arrives.
    /// </summary>
    public static class Refusal
    {
        public const string Marker = "[refused] ";

        /// <summary>LiteNetLib sends disconnect data in one packet: keep it well under the MTU.</summary>
        public const int MaxBytes = 900;

        public static string Wrap(string reason) => Fit(Marker + (reason ?? ""), MaxBytes);

        /// <summary>The text cut to at most <paramref name="maxBytes"/> UTF-8 bytes on a character boundary.</summary>
        public static string Fit(string text, int maxBytes)
        {
            text = text ?? "";
            if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            {
                return text;
            }
            // Cut on a character boundary (a surrogate pair is one character), then say it was cut.
            // ASCII: Steam carries a close's text as ANSI.
            const string cut = " ...";
            int budget = maxBytes - Encoding.UTF8.GetByteCount(cut);
            int bytes = 0;
            int end = 0;
            while (end < text.Length)
            {
                int width = char.IsHighSurrogate(text[end]) && end + 1 < text.Length && char.IsLowSurrogate(text[end + 1]) ? 2 : 1;
                int n = Encoding.UTF8.GetByteCount(text.ToCharArray(end, width));
                if (bytes + n > budget)
                {
                    break;
                }
                bytes += n;
                end += width;
            }
            return text.Substring(0, end) + cut;
        }

        /// <summary>The reason, when a disconnect's text carries a refusal (after any transport prefix).</summary>
        public static bool TryRead(string disconnect, out string reason)
        {
            int at = disconnect?.IndexOf(Marker, StringComparison.Ordinal) ?? -1;
            reason = at < 0 ? null : disconnect.Substring(at + Marker.Length);
            return at >= 0;
        }
    }
}
