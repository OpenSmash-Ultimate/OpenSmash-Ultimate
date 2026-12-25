// SPDX-License-Identifier: GPL-3.0-or-later
// The PC's region (its language, how it writes numbers and dates) and the launcher's files, logs, addresses and comparisons.
//
// .NET writes and compares as the PC's region does unless it is told otherwise in every single place: a day in a log is the
// year 1405 in Iran, 1448 in Saudi Arabia and 2569 in Thailand, 0.5 is "0,5" in Germany, "installing" is not the same word
// as "Installing" to a Turkish PC, and "a.b".IndexOf(".") is 0 on a Thai one. So the launcher works the same way everywhere
// (Settle, the first thing it does), and only what a player reads is written as the region does (Own).
using System.Globalization;

namespace OpenSmash.Core
{
    public static class Region
    {
        static CultureInfo own;

        /// <summary>the PC's own region: for numbers that are shown and lists that are sorted for the player</summary>
        public static CultureInfo Own => own ?? CultureInfo.CurrentCulture;

        /// <summary>from here on everything that does not ask for Own is written, read and compared the same on every PC.
        /// The language of the menus stays the PC's (CurrentUICulture).</summary>
        public static void Settle()
        {
            if (CultureInfo.CurrentCulture.Name != "") own = CultureInfo.CurrentCulture;   // (settled already otherwise)
            CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        }
    }
}
