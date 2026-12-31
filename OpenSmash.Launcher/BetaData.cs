// SPDX-License-Identifier: GPL-3.0-or-later
// A pre-release's own data in this launcher (OpenSmash.Core BetaReport.cs: a stable version does nothing of it): the message at
// its first start, and what waits in the queue sent.
using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    static class BetaData
    {
        /// <summary>the player told once what a pre-release sends and where to turn it off. True: told now.</summary>
        public static bool Tell(string repo, IWin32Window? owner = null)
        {
            try
            {
                string? text = BetaReport.Notice(say: UiLocale.Text);
                if (text == null) return false;
                if (owner == null) UiLocale.Message(text, "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else UiLocale.Message(owner, text, "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Information);
                BetaReport.SetTold();
                return true;
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { Updater.Log(repo, "test data: " + e.Message); return false; }
        }

        /// <summary>at the launcher's start: told, or - told before - what waits sent in the background (told just now: from the next
        /// start or game on, so that whoever turns it off has sent nothing)</summary>
        public static void AtStart(string repo, IWin32Window owner)
        {
            if (BetaReport.Active && !Tell(repo, owner)) _ = Task.Run(() => BetaReport.AtStartAsync(repo, s => Updater.Log(repo, s)));
        }
    }
}
