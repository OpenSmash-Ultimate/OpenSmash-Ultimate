// SPDX-License-Identifier: GPL-3.0-or-later
// PLAY for the Ranked card (the hand-off contract, docs/ARENA.md sections 3.2, 3.6, 6 and 7):
//   arena.PlayAsync(new ArenaAccount(account))                     // online (ranked): Starting -> Playing -> Ready
//   arena.PlayAsync(new ArenaAccount(account), new ArenaPlayOptions { Offline = true })
// - protocol 2 (SSBU Arena 0.2.81+): SSBU-Arena.exe --play --ticket-stdin, no window of SSBU Arena: its progress lines are
//   Starting (check, relink, shaders, ticket, launch), game_started is Playing, game_exited / crash_report / done end it.
//   A problem that needs the player is an error line with a code (50-56) and the action that fixes it (State.Offer,
//   State.ErrorAction). 56 no_pass: one more try by itself with a fresh ticket.
// - protocol 1 (SSBU Arena 0.2.80): --play-ranked --ticket-stdin, SSBU Arena's window presses PLAY by itself; it stays open
//   (in the notification area) after the game, and this object keeps its pass fresh until it ends.
// The online pass: a lobby ticket of its own for SSBU Arena (lobby_ticket with OpenSmash's session, never the ticket
// OpenSmash's own game uses: the lobby takes one game per ticket), written on SSBU Arena's standard input, then a new one at
// half the life of the last (as OnlinePass does for OpenSmash's game) while SSBU Arena runs. Before the ticket (protocol 2):
// {"cmd":"mastery"} with my_opensmash_mastery() and {"cmd":"avatar"} with profiles.avatar, read with OpenSmash's session.
// After the game: SSBU Arena's crash report (cleaned files in its build\crash_reports) uploaded with OpenSmash's session
// (bucket "crashes", crash_report_add, product "arena"), when the player has crash reports on.
// Never a ticket, token or password on a command line or in a log: tickets only on the pipe, logs say only their expiry.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core.Arena
{
    /// <summary>what PlayAsync needs of the player's account (ArenaAccount: OpenSmash's own sign-in; tests: a made-up one)</summary>
    public interface IArenaAccount
    {
        bool SignedIn { get; }
        /// <summary>a NEW lobby ticket for SSBU Arena: never one OpenSmash's own game was given (the lobby takes one game per ticket)</summary>
        Task<string> NewTicketAsync(CancellationToken cancel);
        /// <summary>the mastery lines for SSBU Arena's game ("&lt;fighter key&gt; &lt;total&gt;"), or null (none / not read)</summary>
        Task<IReadOnlyList<string>> MasteryLinesAsync(CancellationToken cancel);
        /// <summary>the account's profile icon (a fighter key or icon_&lt;n&gt;), or null</summary>
        Task<string> AvatarAsync(CancellationToken cancel);
        /// <summary>uploads a crash report SSBU Arena prepared; true when sent (log says why not)</summary>
        Task<bool> UploadCrashAsync(ArenaCrashReport report, Action<string> log, CancellationToken cancel);
    }

    public sealed class ArenaPlayOptions
    {
        /// <summary>no Arena server: local matches, training (protocol 2: --play --offline; no ticket needed)</summary>
        public bool Offline;
        /// <summary>53 arena_menu: start anyway on Smash's original menu (--allow-original-menu)</summary>
        public bool AllowOriginalMenu;
        /// <summary>(protocol 2) send the mastery points and the profile icon before the game starts</summary>
        public bool SendMastery = true, SendAvatar = true;
        /// <summary>upload SSBU Arena's crash report after a crash (still only when the player has crash reports on)</summary>
        public bool UploadCrash = true;
    }

    /// <summary>when the next ticket is asked for (the same rule as OnlinePass.KeepFresh): at half of what is left of the last
    /// one, at least 30 s, at most an hour; a ticket without an expiry (or expired): in a minute</summary>
    public static class ArenaTickets
    {
        public static TimeSpan RenewIn(string ticket, long nowUnix)
        {
            long wait = OnlinePass.HalfLeft(ticket, nowUnix, just: true);   // (one just given, always)
            return TimeSpan.FromSeconds(wait == 0 ? 60 : Math.Min(wait, 3600));
        }

        /// <summary>a ticket's expiry as a time for the log ("HH:mm"); never the ticket</summary>
        public static string ExpiryShown(string ticket)
        {
            long e = OnlinePass.Expiry(ticket);
            return e > 0 ? DateTimeOffset.FromUnixTimeSeconds(e).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "?";
        }

        /// <summary>the lines written on SSBU Arena's standard input (protocol 2: JSON commands; protocol 1: the bare ticket)</summary>
        public static string TicketLine(string ticket, int protocol) =>
            protocol >= 2 ? JsonSerializer.Serialize(new Dictionary<string, string> { ["cmd"] = "ticket", ["t"] = ticket }) : ticket;

        public static string MasteryLine(IEnumerable<string> lines) =>
            JsonSerializer.Serialize(new Dictionary<string, object> { ["cmd"] = "mastery", ["lines"] = lines.ToArray() });

        public static string AvatarLine(string name) =>
            JsonSerializer.Serialize(new Dictionary<string, string> { ["cmd"] = "avatar", ["name"] = name });
    }

    /// <summary>IArenaAccount with OpenSmash's own sign-in (OpenSmash.Core.Account): the same accounts service as SSBU Arena</summary>
    public sealed class ArenaAccount : IArenaAccount
    {
        readonly Account account;
        static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        static readonly Regex FighterKey = new Regex("^[a-z0-9_]{1,23}$"), AvatarName = new Regex("^(icon_[0-9]{1,4}|[a-z0-9_]{1,32})$");

        public ArenaAccount(Account account) { this.account = account; }

        public bool SignedIn => account != null && account.SignedIn;

        public async Task<string> NewTicketAsync(CancellationToken cancel)
        {
            // (not Account.LobbyTicketAsync: it may give again the ticket OpenSmash's own game got a moment ago)
            string t = JsonSerializer.Deserialize<string>(await account.RestAsync("POST", "/rest/v1/rpc/lobby_ticket", "{}"));
            if (string.IsNullOrWhiteSpace(t) || OnlinePass.Expiry(t) <= 0) throw new AccountException("the accounts server gave no lobby ticket");
            return t.Trim();
        }

        public async Task<IReadOnlyList<string>> MasteryLinesAsync(CancellationToken cancel) => MasteryLines(await Mastery.ServiceMeAsync(account));

        /// <summary>my_opensmash_mastery() as SSBU Arena's mastery.txt lines: "&lt;fighter key&gt; &lt;total&gt;" (its launcher's own
        /// format, Mastery.cs of SSBU Arena); null when there is no answer</summary>
        public static IReadOnlyList<string> MasteryLines(MasteryMe me) =>
            me?.Fighters.Where(f => FighterKey.IsMatch(f.Fighter)).Take(2000)
                .Select(f => f.Fighter + " " + Math.Min(Math.Max(0, f.Total), uint.MaxValue).ToString(CultureInfo.InvariantCulture)).ToList();

        public async Task<string> AvatarAsync(CancellationToken cancel)
        {
            if (!SignedIn) return null;
            return ParseAvatar(await account.RestAsync("GET", "/rest/v1/profiles?select=avatar&id=eq." + Uri.EscapeDataString(account.Me.Id), null));
        }

        /// <summary>profiles?select=avatar's answer: the icon's name when it is one SSBU Arena takes, else null</summary>
        public static string ParseAvatar(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                var r = d.RootElement.ValueKind == JsonValueKind.Array ? (d.RootElement.GetArrayLength() > 0 ? d.RootElement[0] : default) : d.RootElement;
                if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("avatar", out var a) || a.ValueKind != JsonValueKind.String) return null;
                string n = a.GetString().Trim();
                return AvatarName.IsMatch(n) ? n : null;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>the storage names of a report of this account (the bucket's rule: r/&lt;own id&gt;/...)</summary>
        public static (string Crash, string Log) StorageNames(string accountId, ArenaCrashReport r, bool hasLog)
        {
            string stamp = r.Stamp != null && Regex.IsMatch(r.Stamp, "^[0-9-]{8,20}$") ? r.Stamp : DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string folder = "r/" + accountId + "/" + stamp + "-arena";
            return (folder + "-crash.txt", hasLog ? folder + "-game.log" : null);
        }

        /// <summary>crash_report_add's arguments for a report of SSBU Arena (as SSBU Arena's own launcher sends them, product "arena")</summary>
        public static Dictionary<string, object> CrashArgs(ArenaCrashReport r, string crashPath, string logPath) => new Dictionary<string, object>
        {
            ["p_product"] = string.IsNullOrEmpty(r.Product) ? "arena" : r.Product, ["p_version"] = r.Version, ["p_commit"] = r.Commit,
            ["p_exception"] = r.Exception ?? r.Kind, ["p_stack"] = r.Stack, ["p_gpu"] = r.Gpu, ["p_windows"] = r.Windows,
            ["p_log_path"] = logPath, ["p_crash_path"] = crashPath,
        };

        public async Task<bool> UploadCrashAsync(ArenaCrashReport r, Action<string> log, CancellationToken cancel)
        {
            log ??= _ => { };
            if (r == null || !r.Send) { log("SSBU Arena crash report: off in the settings, not sent"); return false; }
            if (!SignedIn) { log("SSBU Arena crash report: not signed in, not sent"); return false; }
            try
            {
                if (r.CrashFile == null || !File.Exists(r.CrashFile)) { log("SSBU Arena crash report: its file is not there, not sent"); return false; }
                string installDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(r.CrashFile)));     // (<install>\build\crash_reports\x)
                string crash = CrashReport.Clean(CrashReport.HeadAndTail(r.CrashFile, CrashReport.MaxReport, CrashReport.ReportHead), installDir);
                string logText = r.LogFile != null && File.Exists(r.LogFile)
                    ? CrashReport.Clean(CrashReport.LogPart(r.LogFile, CrashReport.ParseLogLimit(Environment.GetEnvironmentVariable(CrashReport.LogVariable))), installDir) : null;
                var (crashPath, logPath) = StorageNames(account.Me.Id, r, logText != null);
                if (Environment.GetEnvironmentVariable("OPENSMASH_CRASH_TEST") == "1") { log("SSBU Arena crash report (test): " + crashPath + ", not sent"); return false; }
                await PutAsync(crashPath, crash, cancel);
                if (logPath != null) await PutAsync(logPath, logText, cancel);
                await account.RestAsync("POST", "/rest/v1/rpc/crash_report_add", JsonSerializer.Serialize(CrashArgs(r, crashPath, logPath)));
                log("SSBU Arena crash report sent: " + r.Exception);
                return true;
            }
            catch (Exception e) when (!(e is OperationCanceledException) || !cancel.IsCancellationRequested) { log("SSBU Arena crash report not sent: " + e.Message); return false; }
        }

        async Task PutAsync(string name, string text, CancellationToken cancel)
        {
            using var rq = new HttpRequestMessage(HttpMethod.Post, account.Service.Url + "/storage/v1/object/crashes/" + name)
            { Content = new StringContent(text, Encoding.UTF8, "text/plain") };
            rq.Headers.Add("apikey", account.Service.Key);
            rq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await account.AccessTokenAsync());
            rq.Headers.UserAgent.ParseAdd("OpenSmash-Launcher/" + Updater.Current);
            using var rs = await http.SendAsync(rq, cancel);
            if (!rs.IsSuccessStatusCode) throw new AccountException("the report upload was refused (" + (int)rs.StatusCode + ")", (int)rs.StatusCode);
        }
    }

    public sealed partial class ArenaHandoff
    {
        Task<ArenaState> playing;
        Process playProc;
        bool playCancelled, playUp;      // (playUp: this play's game was there)
        CancellationTokenSource playStop = new CancellationTokenSource();      // (what Cancel ends while there is no process yet)

        /// <summary>a play runs (from Starting until SSBU Arena's process ended)</summary>
        public bool PlayBusy { get { lock (gate) return playing != null; } }

        /// <summary>PLAY: SSBU Arena's game on its menu (the Ranked tile there is online ranked). The task ends when SSBU Arena's
        /// process ends (protocol 2: after the game; protocol 1: when its window is closed) with the final state. During a setup:
        /// nothing (the state as it is); during a play: the same task.</summary>
        public Task<ArenaState> PlayAsync(IArenaAccount account, ArenaPlayOptions options = null)
        {
            lock (gate)
            {
                if (disposed) return Task.FromResult(state);
                if (playing != null) return playing;
                if (running != null || proc != null) return Task.FromResult(state);
                playCancelled = playUp = false; playStop = new CancellationTokenSource();
                var o = options ?? new ArenaPlayOptions();
                playing = Task.Run(async () =>
                {
                    try { return await PlayRunAsync(account, o); }
                    catch (Exception e) { Say("SSBU Arena: play failed: " + e); return Fail(ArenaCodes.Internal, e.GetType().Name + ": " + e.Message); }
                    finally { lock (gate) { playing = null; playProc = null; } }
                });
                return playing;
            }
        }

        async Task<ArenaState> PlayRunAsync(IArenaAccount account, ArenaPlayOptions o)
        {
            if (!Here) { Set(ArenaCard.FromInstall(null, null, null, null, false)); return State; }
            var s = State;
            if (s.Exe == null || s.Kind == ArenaStateKind.Checking || s.Kind == ArenaStateKind.Error)
            {
                var look = await LookAsync(false, false, default);
                look.Play = s.Play;
                Set(look);
                s = look;
            }
            if (!s.Installed || s.Exe == null) return Fail(ArenaCodes.NotInstalled, "SSBU Arena is not installed: Install it first");
            if (!s.Ready) return Fail(ArenaCodes.NotInstalled, "SSBU Arena's install is not finished: Install resumes it");
            int protocol = s.Has("play") ? 2 : 1;
            string mode = protocol >= 2 ? "play" : "play-ranked";
            bool online = !o.Offline;
            if (online && (account == null || !account.SignedIn))
            {
                var e = ArenaCard.Failed(ArenaCard.BeginPlay(s, mode, true), ArenaCodes.NoPass, "Sign in to OpenSmash to play SSBU Arena online (or play offline)");
                e.Offer = ArenaOffer.SignIn; e.Operation = "play"; e.Progress = null;
                Set(e);
                return e;
            }
            Set(ArenaCard.BeginPlay(s, mode, online));
            // (protocol 2) the mastery points and the profile icon: read once, sent before the ticket at every try
            IReadOnlyList<string> mastery = null;
            string avatar = null;
            if (protocol >= 2 && account != null && account.SignedIn)
            {
                // (mastery only online: SSBU Arena writes mastery.txt only for an online play, OsPlay.cs; the avatar goes to the save both ways)
                Task<IReadOnlyList<string>> mt = online && o.SendMastery ? Quiet(() => account.MasteryLinesAsync(default), "mastery") : Task.FromResult<IReadOnlyList<string>>(null);
                Task<string> at = o.SendAvatar ? Quiet(() => account.AvatarAsync(default), "avatar") : Task.FromResult<string>(null);
                // (they are extras: a start waits for them a moment, not the minute that a connection with no answer takes)
                try { await Task.WhenAny(Task.WhenAll(mt, at), Task.Delay(online ? ExtrasWait : OfflineExtrasWait, playStop.Token)).WaitAsync(playStop.Token); }
                catch (OperationCanceledException) when (playCancelled) { }     // (the first try below ends it)
                if (mt.IsCompletedSuccessfully) mastery = mt.Result;
                if (at.IsCompletedSuccessfully) avatar = at.Result;
            }
            for (int attempt = 1; ; attempt++)
            {
                var (end, retry) = await PlayOnceAsync(account, o, s.Exe, protocol, online, mastery, avatar, attempt);
                if (!retry) return end;
                Say("SSBU Arena: play: the online pass was refused (no_pass): once more with a fresh one");
                Set(ArenaCard.BeginPlay(State, mode, online));
            }
        }

        /// <summary>how long a start waits for the mastery points and the profile icon, which it can go without</summary>
        static readonly TimeSpan ExtrasWait = TimeSpan.FromSeconds(6), OfflineExtrasWait = TimeSpan.FromSeconds(1.5);

        async Task<T> Quiet<T>(Func<Task<T>> f, string what) where T : class
        {
            try { return await f(); }
            catch (Exception e) { Say("SSBU Arena: play: " + what + " not read (" + e.Message + "): not sent"); return null; }
        }

        /// <summary>the arguments of a play (never a ticket: it goes on standard input)</summary>
        public static List<string> PlayArgs(int protocol, bool online, bool allowOriginalMenu, bool pipe)
        {
            var a = new List<string>();
            if (protocol >= 2)
            {
                a.Add("--play");
                if (pipe) a.Add("--ticket-stdin");
                if (!online) a.Add("--offline");
                if (allowOriginalMenu) a.Add("--allow-original-menu");
            }
            else
            {
                a.Add("--play-ranked");
                if (pipe) a.Add("--ticket-stdin");
            }
            return a;
        }

        /// <summary>one run of SSBU-Arena.exe --play / --play-ranked; retry: a 56 no_pass on the first try (a fresh ticket helps)</summary>
        async Task<(ArenaState, bool)> PlayOnceAsync(IArenaAccount account, ArenaPlayOptions o, string exe, int protocol, bool online,
                                                     IReadOnlyList<string> mastery, string avatar, int attempt)
        {
            string ticket = null;
            if (playCancelled) return await PlayEndAsync(account, o, null, 0, attempt, online);
            if (online)
            {
                Set(Starting("ticket", "Getting your online pass"));
                try { ticket = await account.NewTicketAsync(playStop.Token).WaitAsync(playStop.Token); }
                catch (OperationCanceledException) when (playCancelled) { return await PlayEndAsync(account, o, null, 0, attempt, online); }
                catch (Exception e)
                {
                    Say("SSBU Arena: play: no online pass from the accounts server: " + e.Message);
                    var f = Fail(ArenaCodes.NoPass, "The accounts server did not give an online pass (" + e.Message + "): try again, or play offline");
                    return (f, false);
                }
                Say("SSBU Arena: play: an online pass of its own for SSBU Arena (expires " + ArenaTickets.ExpiryShown(ticket) + ")");
            }
            bool pipe = ticket != null || (protocol >= 2 && avatar != null);
            var args = PlayArgs(protocol, online, o.AllowOriginalMenu, pipe);
            var psi = ArenaInstall.StartInfo(exe, args, opt.Environment);
            psi.RedirectStandardInput = pipe;
            if (pipe) psi.StandardInputEncoding = new UTF8Encoding(false);
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is IOException)
            {
                return (Fail(ArenaCodes.LaunchFailed, "SSBU-Arena.exe did not start (" + e.Message + "): an antivirus may hold it"), false);
            }
            bool late;
            lock (gate) { playProc = p; late = playCancelled; }
            if (late) try { p.Kill(true); } catch (Exception e) { Say("SSBU Arena: cancel: " + e.Message); }     // (Cancel came as it started)
            Say("SSBU Arena: " + exe + " " + string.Join(" ", args) + " (pid " + p.Id + ")");
            var gone = new CancellationTokenSource();
            var writeGate = new object();
            bool Write(string line)
            {
                lock (writeGate)
                    try { p.StandardInput.WriteLine(line); p.StandardInput.Flush(); return true; }
                    catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { return false; }
            }
            Task renew = Task.CompletedTask;
            if (pipe)
            {
                if (protocol >= 2 && mastery != null && Write(ArenaTickets.MasteryLine(mastery))) Say("SSBU Arena: play: mastery points sent (" + mastery.Count + " fighter(s))");
                if (protocol >= 2 && avatar != null && Write(ArenaTickets.AvatarLine(avatar))) Say("SSBU Arena: play: profile icon sent (" + avatar + ")");
                if (ticket != null) Write(ArenaTickets.TicketLine(ticket, protocol));
                if (ticket != null) renew = RenewAsync(account, ticket, protocol, Write, gone.Token);
            }
            ArenaLine last = null;
            using (p)
            using (var watch = WatchShaders(p, () => playCancelled))      // (an SSBU Arena that prepares its shaders before the game, 0.2.92 always)
            {
                try
                {
                    p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Say("SSBU Arena (stderr): " + e.Data); };
                    p.BeginErrorReadLine();
                    string raw;
                    while ((raw = await p.StandardOutput.ReadLineAsync()) != null)
                    {
                        var l = ArenaLine.Parse(raw);
                        if (l == null) { if (raw.Trim() != "") Say("SSBU Arena: " + raw); continue; }
                        watch.Heard();
                        Raise(Line, l);
                        if (l.Ev != "progress") Say("SSBU Arena: " + l.Raw);
                        if (l.Ev == "done" || l.Ev == "error") last = l;
                        if (playCancelled) continue;
                        var n = ArenaCard.ApplyPlay(State, l);
                        if (l.Ev == "done" || l.Ev == "error") continue;      // (settled below, after the process ended)
                        if (n.Kind == ArenaStateKind.Playing) lock (gate) playUp = true;
                        Set(n);
                    }
                    await p.WaitForExitAsync();
                }
                finally
                {
                    gone.Cancel();
                    try { await renew; } catch { }
                    try { if (pipe) p.StandardInput.Close(); } catch { }
                }
                int code = -1;
                try { code = p.ExitCode; } catch { }
                lock (gate) playProc = null;
                return await PlayEndAsync(account, o, last, code, attempt, online);
            }
        }

        ArenaState Starting(string phase, string title)
        {
            var n = State.Copy();
            n.Kind = ArenaStateKind.Starting;
            n.Progress = new ArenaProgress { Phase = phase, Title = title, Indeterminate = true };
            return n;
        }

        /// <summary>a new ticket at half the life of the last one, written on the pipe, until SSBU Arena's process ended</summary>
        async Task RenewAsync(IArenaAccount account, string ticket, int protocol, Func<string, bool> write, CancellationToken gone)
        {
            string have = ticket;
            while (!gone.IsCancellationRequested)
            {
                try { await OnlinePass.WaitAsync(opt.RenewEvery ?? ArenaTickets.RenewIn(have, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), gone); }
                catch (OperationCanceledException) { return; }
                string t;
                try { t = await account.NewTicketAsync(gone); }
                catch (OperationCanceledException) { return; }
                catch (Exception e) { Say("SSBU Arena: online pass not renewed (" + e.Message + "): again in a minute"); have = null; continue; }
                if (!write(ArenaTickets.TicketLine(t, protocol))) return;      // (SSBU Arena ended)
                have = t;
                Say("SSBU Arena: online pass renewed on the pipe (expires " + ArenaTickets.ExpiryShown(t) + ")");
                var n = State.Copy();
                n.Play = (n.Play ?? new ArenaPlayInfo()).Copy();
                n.Play.TicketsSent++;
                Set(n);
            }
        }

        async Task<(ArenaState, bool)> PlayEndAsync(IArenaAccount account, ArenaPlayOptions o, ArenaLine last, int exitCode, int attempt, bool online)
        {
            if (playCancelled)
            {
                var c = await LookAsync(false, false, default);
                c.Play = State.Play; c.Cancelled = true;
                Set(c);
                Say("SSBU Arena: play cancelled: " + c);
                return (c, false);
            }
            if (last?.Ev == "error")
            {
                var e = ArenaCard.ApplyPlay(State, last);
                if (online && last.Code == ArenaCodes.NoPass && attempt == 1) return (e, true);
                Set(e);
                Say("SSBU Arena: play ended with an error: " + e);
                return (e, false);
            }
            var end = last?.Ev == "done" ? ArenaCard.ApplyPlay(State, last) : State;
            var play = (end.Play ?? new ArenaPlayInfo()).Copy();
            if (play.Crash != null && play.Crash.Send && o.UploadCrash && account != null)
                play.CrashSent = await account.UploadCrashAsync(play.Crash, Say, default);
            else if (play.Crash != null) Say("SSBU Arena: crash report: " + (play.Crash.Send ? "upload off for this play" : "crash reports are off: nothing to upload"));
            var look = await LookAsync(false, false, default);
            look.Play = play;
            look.Result = last?.Ev == "done" ? last.Result : null;
            if (last == null && play.Mode == "play" && exitCode != 0)
            {
                Set(look);
                return (Fail(exitCode > 0 ? exitCode : ArenaCodes.Internal, "SSBU Arena's play stopped without saying why (exit code " + exitCode + ")" +
                             (look.InstallDir != null ? ": its log is " + LogPath(look.InstallDir, "os_play.log") : "")), false);
            }
            look.Operation = "play";
            Set(look);
            Say("SSBU Arena: play ended: " + (last?.Result ?? "exit code " + exitCode) + ": " + play);
            return (look, false);
        }

        /// <summary>(Cancel during Starting) the play's whole process tree ended, before the game is there</summary>
        bool CancelPlay()
        {
            Process p;
            lock (gate)
            {
                if (playing == null || playUp && state.Kind != ArenaStateKind.Starting) return false;
                playCancelled = true;
                p = playProc;
            }
            playStop.Cancel();
            if (p == null) { Say("SSBU Arena: play cancelled before SSBU-Arena.exe started"); return true; }
            Say("SSBU Arena: play cancelled while starting (pid " + SafeId(p) + ")");
            Task.Run(() => { try { p.Kill(true); } catch (Exception e) { Say("SSBU Arena: cancel: " + e.Message); } });
            return true;
        }
    }
}
