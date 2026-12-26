// SPDX-License-Identifier: GPL-3.0-or-later
// A PC whose date is wrong (an empty battery on its board, a second system that keeps another time zone) refuses every secure
// connection, because each certificate is over or not begun by its clock. The player read that the internet was to blame.
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class PcDate
    {
        /// <summary>what the player reads in place of "Check your internet connection"</summary>
        public const string Advice = "Check your PC's date and time.";

        // .NET names what is wrong with the chain, "... errors in the certificate chain: NotTimeValid": enum names, the same in every
        // language, on every system. A name that does not fit is said in another sentence, without the list.
        static readonly Regex Chain = new(@"errors in the certificate chain: ([A-Za-z]+(?:, [A-Za-z]+)*)", RegexOptions.CultureInvariant);

        /// <summary>a secure connection failed for its dates alone: a certificate that nobody vouches for as well (a router's own page,
        /// a filter in the network) does not count. Python's words count too: OpenSSL looks at the dates once all else is right.</summary>
        public static bool Wrong(string said)
        {
            said ??= "";
            if (Chain.Match(said) is { Success: true } m)
            {
                string[] all = m.Groups[1].Value.Split(", ");
                return all.Contains("NotTimeValid") && all.All(s => s is "NotTimeValid" or "CtlNotTimeValid");   // (Ctl: Windows' own list of roots, dated too)
            }
            return Regex.IsMatch(said, "certificate verify failed: certificate (has expired|is not yet valid)", RegexOptions.CultureInvariant);
        }

        public static bool Wrong(Exception why)
        {
            for (; why != null; why = why.InnerException) if (Wrong(why.Message)) return true;
            return false;
        }
    }
}
