// SPDX-License-Identifier: GPL-3.0-or-later
// The time for "how long ago" and "not before" while the launcher is open. The PC's clock can be set back meanwhile: by the
// player, or by the system some seconds after it started (a PC with Windows and Linux begins hours ahead). With it alone, what
// is asked for every minute was not asked for again until those hours were over. A clock set forward (and a PC that slept) counts
// as time gone by. For the date itself (logs, files, tickets, news): DateTime.UtcNow.
using System;

namespace OpenSmash.Core
{
    public static class SteadyClock
    {
        static readonly object Gate = new object();
        static TimeSpan lost;
        static DateTime last;
        /// <summary>the PC's clock (tests put their own here)</summary>
        public static Func<DateTime> Pc = () => DateTime.UtcNow;

        public static DateTime UtcNow
        {
            get
            {
                lock (Gate)
                {
                    DateTime now = Pc() + lost;
                    if (now < last) { lost += last - now; now = last; }
                    return last = now;
                }
            }
        }
    }
}
