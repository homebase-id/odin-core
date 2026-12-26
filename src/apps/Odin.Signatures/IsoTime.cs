using System;
using System.Globalization;
using Odin.Core.Time;

namespace Odin.Signatures
{
    /// <summary>
    /// A time as the format writes it: ISO 8601 text in UTC, to the second, in the one spelling
    /// 2026-12-26T14:16:54Z. The text is part of what is signed, so a time is held to the whole second and no
    /// other spelling is read: another implementation hashes the text as it stands.
    /// </summary>
    internal static class IsoTime
    {
        /// <summary>For a message that says how a time is written.</summary>
        public const string Example = "2026-12-26T14:16:54Z";

        private const string Spelling = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";
        private const int SpellingLength = 20;
        private const long MillisecondsInASecond = 1000;

        // What four digits of a year can say: 0001-01-01T00:00:00Z to 9999-12-31T23:59:59Z
        private static readonly long First = new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        private static readonly long Last = new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        /// <summary>
        /// The time cut to the whole second it is in. A time the spelling cannot say is left as it is: it is
        /// refused when the envelope or the signature is checked (see <see cref="CanWrite"/>).
        /// </summary>
        public static UnixTimeUtc ToTheSecond(UnixTimeUtc time)
        {
            var milliseconds = time.milliseconds;
            if (milliseconds < First || milliseconds >= Last + MillisecondsInASecond)
                return time;

            var intoTheSecond = milliseconds % MillisecondsInASecond;
            if (intoTheSecond < 0)
                intoTheSecond += MillisecondsInASecond; // before 1970: the second it is in, not the one after
            return new UnixTimeUtc(milliseconds - intoTheSecond);
        }

        /// <summary>Whether the spelling can say the time: it is in the years 0001 to 9999.</summary>
        public static bool CanWrite(UnixTimeUtc time)
        {
            return time.milliseconds >= First && time.milliseconds <= Last;
        }

        /// <summary>The time in the one spelling. The time is one <see cref="CanWrite"/> allows, to the whole second.</summary>
        public static string Write(UnixTimeUtc time)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(time.milliseconds).UtcDateTime.ToString(Spelling, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Reads a time written in the one spelling. Anything else is not read: another spelling of the same
        /// time (a fraction, an offset, a small t or z), or a time that does not exist (the 30th of February,
        /// hour 24, second 60).
        /// </summary>
        public static bool TryRead(string text, out UnixTimeUtc time)
        {
            time = default;
            if (text == null || text.Length != SpellingLength)
                return false;

            if (!DateTime.TryParseExact(text, Spelling, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var read))
                return false;

            var candidate = new UnixTimeUtc(new DateTimeOffset(read, TimeSpan.Zero).ToUnixTimeMilliseconds());

            // Written again it has to be the very text that was read: that is what "one spelling" means
            if (!string.Equals(Write(candidate), text, StringComparison.Ordinal))
                return false;

            time = candidate;
            return true;
        }
    }
}
