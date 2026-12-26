// SPDX-License-Identifier: GPL-3.0-or-later
// The lobby ticket for the game: written to a file only this user can read (SSBU_ONLINE_TICKET_FILE: runtime/net_relay.c
// reads it again at most every 5 s), and renewed at half its life while the game runs (SSBU Arena 0.2.37's online pass).
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class OnlinePass : IDisposable
    {
        public readonly string File;
        readonly Account account;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        public Action<string> Log = _ => { };

        public OnlinePass(Account account, string root)
        {
            this.account = account;
            File = Path.Combine(root, "build", "cache", "online_pass.txt");
        }

        /// <summary>"&lt;id&gt;|&lt;name&gt;|&lt;expiry&gt;[|&lt;issued&gt;].&lt;mac&gt;": its expiry (unix seconds), 0 when not one</summary>
        public static long Expiry(string ticket)
        {
            if (string.IsNullOrEmpty(ticket)) return 0;
            int dot = ticket.LastIndexOf('.');
            var p = (dot > 0 ? ticket.Substring(0, dot) : ticket).Split('|');
            return p.Length >= 3 && long.TryParse(p[2], out long e) ? e : 0;
        }

        /// <summary>"&lt;id&gt;|&lt;name&gt;|&lt;expiry&gt;|&lt;issued&gt;[|...].&lt;mac&gt;": when it was issued (unix seconds), 0 when it
        /// does not say (a ticket before 20261031)</summary>
        public static long Issued(string ticket)
        {
            if (string.IsNullOrEmpty(ticket)) return 0;
            int dot = ticket.LastIndexOf('.');
            var p = (dot > 0 ? ticket.Substring(0, dot) : ticket).Split('|');
            return p.Length >= 4 && long.TryParse(p[3], out long i) ? i : 0;
        }

        /// <summary>a fresh ticket in the file; false when there is none now: signed out (the file removed), or the server cannot
        /// be reached (the last ticket stays while it is good)</summary>
        public async Task<bool> WriteAsync()
        {
            try
            {
                if (!account.SignedIn) { if (!account.HasSession || !Good()) Remove(); return false; }
                string t = await account.LobbyTicketAsync();
                Directory.CreateDirectory(Path.GetDirectoryName(File));
                string tmp = File + ".tmp";
                using (System.IO.File.Create(tmp)) { }
                if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                System.IO.File.WriteAllText(tmp, t);
                System.IO.File.Move(tmp, File, true);
                written = t;
                return true;
            }
            catch (Exception e) { Log("online pass not renewed: " + e.Message); return false; }
        }

        bool Good()
        {
            try { return Expiry(System.IO.File.ReadAllText(File).Trim()) > DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        public void Remove() { try { System.IO.File.Delete(File); } catch { } }

        /// <summary>the launcher's --online-pass, with no window: for a game started without the launcher (macOS's Play
        /// SSBU app and .command files, the web launcher), the session this launcher keeps for root resumed and a fresh
        /// ticket written, unless the one there has more than margin seconds left. 0: a good ticket in the file;
        /// 2: not signed in (or no accounts service in this build); 1: the accounts server could not give one.</summary>
        public static async Task<int> WriteForStartAsync(string root, Action<string> say, long margin = 600)
        {
            if (LobbyBoard.StoredTicket(root, margin) != null) { say("online pass: the one there is still good"); return 0; }
            var account = new Account(root);
            if (!account.Service.Configured) { say("online pass: no accounts service in this build"); return 2; }
            string error = "";
            if (!await account.ResumeAsync(e => error = e) || !account.SignedIn)
            {
                say(error != "" ? "online pass: the accounts server could not be reached: " + error
                                : "online pass: not signed in (sign in in the OpenSmash launcher)");
                return error != "" ? 1 : 2;
            }
            var pass = new OnlinePass(account, root) { Log = say };
            if (!await pass.WriteAsync()) return 1;
            say("online pass: written for " + account.Me.Display);
            return 0;
        }

        string written;   // (the ticket this program was given and wrote last)

        /// <summary>seconds until half of what is left of a ticket is over, at least 30; 0 when it is over or none. just: the service
        /// gave it a moment ago, so when it looks over (or not even issued) it is this PC's clock that is wrong, and the ticket's
        /// own times say how long it is good. (Without that a PC some hours ahead asked for a new one every minute, and one that
        /// is behind kept a ticket until it was over.)</summary>
        public static long HalfLeft(string ticket, long nowUnix, bool just)
        {
            long exp = Expiry(ticket), issued = Issued(ticket);
            if (just && issued > 0 && exp > issued && (nowUnix >= exp || nowUnix < issued - 60)) return Math.Max((exp - issued) / 2, 30);
            return exp > nowUnix ? Math.Max((exp - nowUnix) / 2, 30) : 0;
        }

        /// <summary>how often WaitAsync looks at the clock (tests: more often)</summary>
        public static TimeSpan Look = TimeSpan.FromMinutes(1);

        /// <summary>a wait by the clock, in short steps: one of an hour stands still while the PC sleeps, and the ticket was over when it
        /// woke, for up to another hour</summary>
        public static async Task WaitAsync(TimeSpan time, CancellationToken cancel)
        {
            var until = SteadyClock.UtcNow + time;
            for (TimeSpan left; (left = until - SteadyClock.UtcNow) > TimeSpan.Zero;) await Task.Delay(left < Look ? left : Look, cancel);
        }

        /// <summary>renews the ticket at half its life until Dispose (the game exited); one that could not be had is asked for
        /// again after a minute, then after twice as long each time, up to 10 minutes</summary>
        public void KeepFresh()
        {
            var token = stop.Token;
            Task.Run(async () =>
            {
                int failed = 0;
                while (!token.IsCancellationRequested)
                {
                    string t = null;
                    try { t = System.IO.File.ReadAllText(File).Trim(); } catch { }
                    long wait = HalfLeft(t, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), failed == 0 && t != null && t == written);
                    if (wait == 0) wait = Math.Min(60 << Math.Min(failed, 4), 600);
                    try { await WaitAsync(TimeSpan.FromSeconds(Math.Min(wait, 3600)), token); } catch (OperationCanceledException) { return; }
                    failed = await WriteAsync() ? 0 : failed + 1;   /* (half of what was left has gone by) */
                }
            }, token);
        }

        public void Dispose() { stop.Cancel(); }
    }
}
