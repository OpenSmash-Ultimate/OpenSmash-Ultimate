// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena for the Ranked card (OpenSmash.Core/Arena), without the network or SSBU Arena:
// - the lines of real runs of SSBU-Arena.exe 0.2.80 (tests/core/arena/*.jsonl: a new install cancelled after 150 s, the same
//   install resumed to the end, an error, --os-status, an update that found nothing to do; recorded 03/12/2026 through
//   ArenaHandoff, the folders replaced with D:\Games\...) read into the card's states;
// - the exit codes and what the card offers for each (the hand-off contract's 5.2);
// - the latest release from GitHub's API, from github.com's page when the API does not answer, the hour's cache, SHA256SUMS
//   and the download's SHA-256 checks (a made-up GitHub);
// - (Windows) ArenaHandoff with this program standing in for SSBU-Arena.exe (OPENSMASH_ARENA_FAKE: it prints a recording):
//   Install to Ready, an error, Cancel ending the whole process tree, a setup of an earlier launcher taken over; an install older than the
//   release is updated by the release's launcher.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;
using OpenSmash.Core.Arena;

static class ArenaChecks
{
    const string FakeVariable = "OPENSMASH_ARENA_FAKE", FakeDelay = "OPENSMASH_ARENA_FAKE_DELAY_MS", FakeStatus = "OPENSMASH_ARENA_FAKE_STATUS";
    const string RecordedInstall = @"D:\\Games\\SSBU Arena";      // (as it is written in the recordings' JSON)

    static string Recordings => Path.Combine(AppContext.BaseDirectory, "arena");
    static List<ArenaLine> Read(string name) =>
        File.ReadAllLines(Path.Combine(Recordings, name)).Select(ArenaLine.Parse).Where(l => l != null).ToList();

    public static async Task Run(Action<bool, string> check)
    {
        Lines(check);
        Codes(check);
        States(check);
        await ReleaseChecks(check);
        if (OperatingSystem.IsWindows()) { await Processes(check); await OlderInstall(check); }
        check(new ArenaHandoff(Path.GetTempPath(), new ArenaOptions { Here = false }).RefreshAsync().Result.Kind == ArenaStateKind.NotSupported, "arena: a system without it: said, nothing looked for");
        check(ArenaEdition.Here == (OperatingSystem.IsWindows() || ArenaEdition.OnMacAndLinux), "arena: macOS and Linux by the one switch");
        await Cli(check);
        await ArenaPlayChecks.Run(check);
    }

    // ---- the lines
    static void Lines(Action<bool, string> check)
    {
        foreach (string f in new[] { "setup.jsonl", "setup_first_part.jsonl", "error.jsonl", "status.jsonl", "update_up_to_date.jsonl" })
        {
            var raw = File.ReadAllLines(Path.Combine(Recordings, f));
            check(raw.Length > 0 && !raw.Any(x => x.Contains("\\\\Users\\\\") || x.Contains("AppData")), "arena recordings: no personal folder in " + f);
            check(raw.Where(x => x.StartsWith("{")).All(x => ArenaLine.Parse(x) is { V: 1 } l && l.Ev != null && x.All(c => c < 0x7f)), "arena recordings: every line protocol v1, ASCII: " + f);
        }
        check(ArenaLine.Parse("") == null && ArenaLine.Parse("Compiling...") == null && ArenaLine.Parse("{broken") == null && ArenaLine.Parse("{\"v\":1}") == null,
              "arena line: not JSON or no ev, not a line");
        var l = ArenaLine.Parse("{\"v\":1,\"ev\":\"progress\",\"phase\":\"build\",\"percent\":47.2,\"eta_s\":null,\"detail\":\"812/2216\",\"new_key\":{\"x\":[1]}}");
        check(l.Phase == "build" && l.Percent == 47.2 && l.EtaSeconds == null && l.Detail == "812/2216", "arena line: progress, an unknown key ignored");
        l = ArenaLine.Parse("{\"v\":2,\"ev\":\"status\",\"installed\":true,\"ready\":true,\"version\":\"0.2.81\",\"protocol\":2,\"commands\":[\"play\",\"settings-get\"],\"exe\":\"D:\\\\G\\u00e9mes\\\\SSBU-Arena.exe\"}");
        check(l.V == 2 && l.Protocol == 2 && l.Commands.SequenceEqual(new[] { "play", "settings-get" }) && l.Exe == "D:\\G\u00e9mes\\SSBU-Arena.exe", "arena line: a v2 status, \\u escapes");
    }

    static void Codes(Action<bool, string> check)
    {
        var want = new Dictionary<int, (string, ArenaOffer)>
        {
            [0] = ("ok", ArenaOffer.Play), [2] = ("bad_arguments", ArenaOffer.None), [3] = ("busy", ArenaOffer.CloseArena), [4] = ("game_running", ArenaOffer.CloseGame),
            [10] = ("opensmash_not_found", ArenaOffer.FinishOpenSmashSetup), [11] = ("game_files_invalid", ArenaOffer.RepairOpenSmashFiles),
            [12] = ("game_version_unsupported", ArenaOffer.None), [13] = ("disk_space", ArenaOffer.FreeSpace), [14] = ("install_dir_invalid", ArenaOffer.OtherFolder),
            [15] = ("opensmash_data_damaged", ArenaOffer.RepairOpenSmashFiles),
            [20] = ("download_failed", ArenaOffer.RetryLater), [21] = ("tools_failed", ArenaOffer.Retry), [30] = ("install_failed", ArenaOffer.Retry),
            [31] = ("build_failed", ArenaOffer.Retry), [40] = ("not_installed", ArenaOffer.Install), [41] = ("launch_failed", ArenaOffer.Retry),
            [60] = ("not_supported", ArenaOffer.Hide), [70] = ("internal_error", ArenaOffer.Retry),
            // protocol 2 (--play)
            [50] = ("online_settings", ArenaOffer.OpenSettings), [51] = ("game_files", ArenaOffer.RepairFiles), [52] = ("codecs", ArenaOffer.InstallCodecs),
            [53] = ("arena_menu", ArenaOffer.RepairFiles), [54] = ("game_code", ArenaOffer.RepairCode), [55] = ("shared_data", ArenaOffer.Setup),
            [56] = ("no_pass", ArenaOffer.NewTicket),
            [58] = ("benchmark_required", ArenaOffer.RunBenchmark),
        };
        check(ArenaCodes.All.OrderBy(c => c).SequenceEqual(want.Keys.OrderBy(c => c)), "arena codes: the contract's 26 (18 of v1 with 0.2.81's 15, 50-56 & 58 of v2)");
        foreach (var (c, (name, offer)) in want)
            check(ArenaCodes.Name(c) == name && ArenaCodes.Offer(c) == offer, "arena codes: " + c + " " + name + " " + offer);
        // --uninstall's lists (0.2.81): what goes, what is kept, what is left in place; a new setup forgets them
        var un = ArenaCard.Apply(ArenaCard.Begin(new ArenaState(), "uninstall"), ArenaLine.Parse(@"{""v"":2,""ev"":""done"",""ok"":true,""code"":0,""result"":""removed"",""removed"":[""D:\\Games\\SSBU Arena""],""kept"":[""D:\\Games\\SSBU Arena\\build\\saves""],""left"":[""D:\\Games\\SSBU Arena\\OpenSmash""]}"));
        var dr = ArenaCard.Apply(ArenaCard.Begin(new ArenaState(), "uninstall"), ArenaLine.Parse(@"{""v"":2,""ev"":""done"",""ok"":true,""code"":0,""result"":""dry_run"",""remove"":[""D:\\A"",""D:\\B""],""kept"":[]}"));
        check(un.Removed.SequenceEqual(new[] { @"D:\Games\SSBU Arena" }) && un.Kept.SequenceEqual(new[] { @"D:\Games\SSBU Arena\build\saves" })
              && un.Left.SequenceEqual(new[] { @"D:\Games\SSBU Arena\OpenSmash" }) && dr.Removed.Length == 2 && dr.Kept.Length == 0 && dr.Left == null
              && ArenaCard.Begin(un, "install").Kept == null, "arena uninstall: the removed / kept / left lists (dry run: remove)");
        check(ArenaCodes.Name(57) == "internal_error" && ArenaCodes.Offer(57) == ArenaOffer.Retry, "arena codes: a later code: Retry");
        check(ArenaCodes.OfferFor(41, "repair-files") == ArenaOffer.RepairFiles && ArenaCodes.OfferFor(70, "settings") == ArenaOffer.OpenSettings
              && ArenaCodes.OfferFor(56, "ticket") == ArenaOffer.NewTicket && ArenaCodes.OfferFor(55, "setup") == ArenaOffer.Setup
              && ArenaCodes.OfferFor(15, "opensmash_files") == ArenaOffer.RepairOpenSmashFiles && ArenaCodes.OfferFor(41, "opensmash_files") == ArenaOffer.RepairOpenSmashFiles
              && ArenaCodes.OfferFor(41, null) == ArenaOffer.Retry && ArenaCodes.OfferFor(13, "something-new") == ArenaOffer.FreeSpace, "arena codes: the error's action decides the offer");
    }

    static ArenaRelease Rel(string v, bool required = false, int minProtocol = 0) =>
        new ArenaRelease { Version = SemVer.Parse(v), Tag = "v" + v, Required = required, MinProtocol = minProtocol };

    // ---- the card's states, from the recordings
    static void States(Action<bool, string> check)
    {
        var status = Read("status.jsonl").Single(x => x.Ev == "status");
        check(status.Installed == true && status.Ready == true && status.Version == "0.2.80" && status.GameVersion == "13.0.5" && status.Exe.StartsWith("D:\\Games\\SSBU Arena"),
              "arena status: the recorded --os-status");
        var s = ArenaCard.FromInstall(status, SemVer.Parse("0.2.80"), status.Exe, Rel("0.2.80"));
        check(s.Kind == ArenaStateKind.Ready && s.Version.ToString() == "0.2.80" && s.Protocol == 1 && s.InstallDir == "D:\\Games\\SSBU Arena", "arena state: installed, built, latest: Ready (" + s + ")");
        s = ArenaCard.FromInstall(status, SemVer.Parse("0.2.80"), status.Exe, Rel("0.2.81"));
        check(s.Kind == ArenaStateKind.UpdateAvailable && !s.UpdateRequired && s.LatestVersion.ToString() == "0.2.81", "arena state: a newer release: Update available (" + s + ")");
        check(ArenaCard.FromInstall(status, null, status.Exe, Rel("0.2.81", required: true)).UpdateRequired
              && ArenaCard.FromInstall(status, null, status.Exe, Rel("0.2.81", minProtocol: 2)).UpdateRequired, "arena state: a release that says so: Update required");
        check(ArenaCard.FromInstall(status, null, status.Exe, null).Kind == ArenaStateKind.Ready, "arena state: the release not known: Ready all the same");
        GameLeftBehind(check, status);
        var notReady = ArenaLine.Parse(status.Raw.Replace("\"ready\":true", "\"ready\":false"));
        check(ArenaCard.FromInstall(notReady, null, status.Exe, Rel("0.2.81")).Kind == ArenaStateKind.Incomplete, "arena state: installed, not built: Incomplete (Install resumes)");
        check(ArenaCard.FromInstall(null, null, null, Rel("0.2.80")).Kind == ArenaStateKind.NotInstalled, "arena state: nothing found: Not installed");
        string oldDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Old");   // (a path of this system: D:\Old has no folder in it off Windows)
        var old = ArenaCard.FromInstall(null, SemVer.Parse("0.2.79"), System.IO.Path.Combine(oldDir, "SSBU-Arena.exe"), Rel("0.2.80"));
        check(old.Kind == ArenaStateKind.UpdateAvailable && old.UpdateRequired && old.Installed && old.InstallDir == oldDir, "arena state: an install older than the hand-off: Update required");
        check(ArenaCard.FromInstall(status, null, null, null, windows: false).Kind == ArenaStateKind.NotSupported, "arena state: not Windows");

        // a new install from the release's exe, cancelled after 150 s: two starts (the exe copied itself into the install folder)
        var (fp, fpStarts, fpBack) = Feed(ArenaCard.Begin(ArenaCard.FromInstall(null, null, null, Rel("0.2.80")), "install"), Read("setup_first_part.jsonl"));
        check(fpStarts == 2 && fpBack == 0 && fp.Kind == ArenaStateKind.Installing && fp.Progress.Phase == "build",
              "arena setup: two starts, the bar never back after each, still building when cancelled (" + fpStarts + ", " + fpBack + ", " + fp + ")");
        // the same install resumed by its own exe, line by line to the end
        var lines = Read("setup.jsonl");
        var (st, starts, backwards) = Feed(ArenaCard.Begin(ArenaCard.FromInstall(null, null, null, Rel("0.2.80")), "install"), lines);
        check(starts == 1 && backwards == 0, "arena setup: resumed, one start, the bar never back (" + starts + ", " + backwards + ")");
        check(lines.Any(l => l.Phase == "build" && l.EtaSeconds > 0 && l.Detail != null), "arena setup: the build's progress has an estimate and a count");
        var done = lines.Last();
        check(done.Ev == "done" && done.Ok == true && done.Code == 0 && st.Kind == ArenaStateKind.Ready && st.Result == done.Result && st.Installed && st.Ready
              && st.InstallDir == "D:\\Games\\SSBU Arena" && st.GameVersion == "13.0.5" && st.Progress.Percent == 100, "arena setup: done: Ready (" + st + ")");
        var info = lines.First(l => l.Ev == "info" && l.InstallDir != null);
        check(ArenaCard.Apply(ArenaCard.Begin(new ArenaState(), "install"), info).InstallDir == info.InstallDir, "arena setup: the install folder known from its info line");

        var up = Read("update_up_to_date.jsonl");
        var su = ArenaCard.Begin(ArenaCard.FromInstall(status, null, status.Exe, Rel("0.2.80")), "update");
        foreach (var l in up) su = ArenaCard.Apply(su, l);
        check(up.Last().Result == "up_to_date" && su.Kind == ArenaStateKind.Ready && su.Result == "up_to_date", "arena update: nothing to do: up_to_date, Ready (" + su + ")");

        var err = Read("error.jsonl");
        var se = ArenaCard.Begin(ArenaCard.FromInstall(null, null, null, null), "install");
        foreach (var l in err) se = ArenaCard.Apply(se, l);
        check(se.Kind == ArenaStateKind.Error && se.ErrorCode == 10 && se.ErrorName == "opensmash_not_found" && se.Offer == ArenaOffer.FinishOpenSmashSetup
              && se.Message.Contains("not an OpenSmash Ultimate install"), "arena error: the recorded one: " + se);
        var disk = ArenaCard.Apply(se, ArenaLine.Parse("{\"v\":1,\"ev\":\"error\",\"ok\":false,\"code\":13,\"error\":\"disk_space\",\"msg\":\"4.1 GB free on D:\\\\\",\"need_gb\":9,\"free_gb\":4.1,\"drive\":\"D:\\\\\"}"));
        check(disk.Offer == ArenaOffer.FreeSpace && disk.NeedGb == 9 && disk.FreeGb == 4.1 && disk.Drive == "D:\\", "arena error: disk space, how much and where");
        check(ArenaCard.Apply(se, ArenaLine.Parse("{\"v\":1,\"ev\":\"error\",\"ok\":false,\"code\":60,\"error\":\"not_supported\",\"msg\":\"Wine\"}")).Kind == ArenaStateKind.NotSupported,
              "arena error: Wine: not supported (the card hides)");
        var again = ArenaCard.Begin(se, "install");
        check(again.Kind == ArenaStateKind.Installing && again.ErrorCode == null && again.Message == null && !again.Cancelled, "arena: Retry starts clean");
        check(ArenaCard.Apply(st, ArenaLine.Parse("{\"v\":1,\"ev\":\"something_new\"}")) == st, "arena: an unknown ev changes nothing");
    }

    // An update of SSBU Arena replaces its launcher first, then its game. One that stopped in between left the new version's number on the
    // old game: the card said Ready, the lobby refused the game (error 2618-0201), and nothing offered the update again.
    static void GameLeftBehind(Action<bool, string> check, ArenaLine status)
    {
        string published = new string('c', 40);
        ArenaRelease Latest(string v, string commit) { var r = Rel(v); r.Commit = commit; return r; }
        ArenaState Look(string raw, ArenaRelease r) => ArenaCard.FromInstall(ArenaLine.Parse(raw), null, status.Exe, r);
        string pending = status.Raw.Replace("\"update_pending\":false", "\"update_pending\":true"), noCommit = status.Raw.Replace("\"commit\":\"" + status.Commit + "\",", "");
        check(status.Commit.Length == 40 && pending != status.Raw && noCommit != status.Raw && ArenaLine.Parse(noCommit).Commit == null, "arena behind: the samples are what they say");

        var s = Look(status.Raw, Latest("0.2.80", published));
        check(s.Kind == ArenaStateKind.UpdateAvailable && s.GameBehind && !s.UpdateRequired, "arena behind: the latest launcher over another commit's game: Update (" + s + ")");
        var b = ArenaText.Buttons(s, new ArenaButtonInputs { CanPlay = true, SignedIn = true, AccountMode = true });
        check(b[0].Id == "arena:update" && b[0].On && b.Any(x => x.Id == "arena:play" && x.On), "arena behind: Update first, Play stays (a local build of SSBU Arena is not locked out)");
        s = Look(pending, Latest("0.2.80", status.Commit));
        check(s.Kind == ArenaStateKind.UpdateAvailable && s.GameBehind, "arena behind: an update that did not end, the commit already the new one: Update (" + s + ")");

        check(Look(status.Raw, Latest("0.2.80", status.Commit.ToUpperInvariant())) is { Kind: ArenaStateKind.Ready, GameBehind: false }, "arena behind: a good install: Ready");
        check(Look(status.Raw, Latest("0.2.79", published)).Kind == ArenaStateKind.Ready && Look(pending, Latest("0.2.79", published)).Kind == ArenaStateKind.Ready,
              "arena behind: an install newer than the published one: Ready");
        check(Look(noCommit, Latest("0.2.80", published)).Kind == ArenaStateKind.Ready && Look(status.Raw, Latest("0.2.80", null)).Kind == ArenaStateKind.Ready
              && Look(status.Raw.Replace(status.Commit, "b5fd7f0"), Latest("0.2.80", published)).Kind == ArenaStateKind.Ready, "arena behind: no commit, or not a whole one, on either side: Ready");
        check(Look(pending, null).Kind == ArenaStateKind.Ready, "arena behind: the release not known: Ready, as before");
        check(Look(status.Raw, Latest("0.2.81", published)) is { Kind: ArenaStateKind.UpdateAvailable, GameBehind: false }, "arena behind: a newer release is an ordinary update");
        check(Look(pending.Replace("\"ready\":true", "\"ready\":false"), Latest("0.2.80", published)) is { Kind: ArenaStateKind.Incomplete, GameBehind: false }, "arena behind: not built: Resume install, as before");

        // the update's own last line: nothing kept of the commit from before it
        s = ArenaCard.Apply(ArenaCard.Begin(Look(pending, Latest("0.2.80", published)), "update"), ArenaLine.Parse("{\"v\":1,\"ev\":\"done\",\"ok\":true,\"code\":0,\"result\":\"updated\",\"version\":\"0.2.80\"}"));
        check(s is { Kind: ArenaStateKind.Ready, GameBehind: false, Result: "updated" }, "arena behind: updated: Ready (" + s + ")");
    }

    /// <summary>a setup's lines into the state: the last state, the starts, how often the bar went back after a start</summary>
    static (ArenaState, int, int) Feed(ArenaState st, List<ArenaLine> lines)
    {
        int starts = 0, backwards = 0;
        double pct = 0;
        foreach (var l in lines)
        {
            if (l.Ev == "start") { starts++; pct = 0; }
            st = ArenaCard.Apply(st, l);
            if (l.Ev == "progress")
            {
                if (st.Kind != ArenaStateKind.Installing || st.Progress == null) return (st, starts, 1000);
                if (st.Progress.Percent + 0.001 < pct) backwards++;
                pct = st.Progress.Percent;
            }
        }
        return (st, starts, backwards);
    }

    // ---- the release: a made-up GitHub
    sealed class FakeGitHub : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public bool ApiDown, PageDown;
        public byte[] Exe = Encoding.ASCII.GetBytes("MZ a made-up SSBU-Arena.exe");
        public string SumsExe;                       // null: the right one
        public bool NoSums;
        string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
        public string Manifest => "{\"version\":\"0.2.80\",\"commit\":\"" + new string('b', 40) + "\",\"launcher\":{\"file\":\"SSBU-Arena.exe\",\"sha256\":\"" + Sha(Exe) + "\"},\"runtime\":{\"file\":\"r.zip\",\"sha256\":\"" + new string('0', 64) + "\"}}";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage rq, CancellationToken cancel)
        {
            string u = rq.RequestUri.AbsoluteUri;
            lock (Calls) Calls.Add(rq.Method + " " + u);
            HttpResponseMessage R(HttpStatusCode c, string body = "", byte[] bytes = null) =>
                new HttpResponseMessage(c) { Content = bytes != null ? new ByteArrayContent(bytes) : new StringContent(body), RequestMessage = rq };
            const string dl = "https://github.example/SSBUArena/ssbu-arena/releases/download/v0.2.80/";
            if (u == "https://api.example/repos/SSBUArena/ssbu-arena/releases/latest")
            {
                if (ApiDown) return Task.FromResult(R(HttpStatusCode.Forbidden, "{\"message\":\"API rate limit exceeded\"}"));
                string assets = string.Join(",", new[] { "arena-release.json", "SSBU-Arena.exe", "ssbu-runtime-x.zip" }.Concat(NoSums ? new string[0] : new[] { "SHA256SUMS" })
                    .Select(n => "{\"name\":\"" + n + "\",\"browser_download_url\":\"" + dl + n + "\"" + (n == "SSBU-Arena.exe" ? ",\"digest\":\"sha256:" + Sha(Exe) + "\"" : "") + "}"));
                return Task.FromResult(R(HttpStatusCode.OK, "{\"tag_name\":\"v0.2.80\",\"html_url\":\"https://github.example/SSBUArena/ssbu-arena/releases/tag/v0.2.80\",\"assets\":[" + assets + "]}"));
            }
            if (u == "https://github.example/SSBUArena/ssbu-arena/releases/latest")
            {
                if (PageDown) return Task.FromResult(R(HttpStatusCode.ServiceUnavailable));
                var r = R(HttpStatusCode.OK);
                r.RequestMessage = new HttpRequestMessage(rq.Method, "https://github.example/SSBUArena/ssbu-arena/releases/tag/v0.2.80");     // (where the redirect led)
                return Task.FromResult(r);
            }
            if (u == dl + "arena-release.json") return Task.FromResult(R(HttpStatusCode.OK, Manifest));
            if (u == dl + "SHA256SUMS")
                return Task.FromResult(NoSums ? R(HttpStatusCode.NotFound) : R(HttpStatusCode.OK, (SumsExe ?? Sha(Exe)) + "  SSBU-Arena.exe\n" + new string('0', 64) + "  ssbu-runtime-x.zip\n"));
            if (u == dl + "SSBU-Arena.exe") return Task.FromResult(R(HttpStatusCode.OK, null, Exe));
            return Task.FromResult(R(HttpStatusCode.NotFound));
        }
    }

    static async Task ReleaseChecks(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "os-core-arena-rel-" + Guid.NewGuid().ToString("N"));
        var vars = new[] { "OPENSMASH_ARENA_API", "OPENSMASH_ARENA_WEB", "OPENSMASH_ARENA_REPO", "OPENSMASH_ARENA_RELEASE_DIR" };
        var was = vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_API", "https://api.example");
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_WEB", "https://github.example");
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_REPO", null);
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", null);
            var gh = new FakeGitHub();
            using var http = new HttpClient(gh);

            var sums = ArenaReleases.ParseSums("86648ba2829829fb8da78383b9084fd163a0f6bb5eead906e674a5fdfce224dd  SHA256SUMS\r\n" +
                                               "B5316A4A3DA26B1A9ACA7CD6055BE0B6C49620B21928272D45EFA9166D6DEA33 *SSBU-Arena.exe\nnot a line\n\n");
            check(sums.Count == 2 && sums["SSBU-Arena.exe"] == "b5316a4a3da26b1a9aca7cd6055be0b6c49620b21928272d45efa9166d6dea33", "arena release: SHA256SUMS read (case, binary mark)");

            var r = await ArenaReleases.LatestAsync(dir, false, null, http);
            check(r != null && r.Tag == "v0.2.80" && r.Version.ToString() == "0.2.80" && r.Commit == new string('b', 40) && !r.FromCache && r.ExeUrl.EndsWith("/v0.2.80/SSBU-Arena.exe")
                  && r.SumsSha256 != null && r.SumsSha256 == r.ManifestSha256 && r.Digest == r.SumsSha256, "arena release: from GitHub's API, three equal SHA-256");
            check(gh.Calls.Count(c => c.Contains("api.example")) == 1, "arena release: one API request");
            int n = gh.Calls.Count;
            var again = await ArenaReleases.LatestAsync(dir, false, null, http);
            check(gh.Calls.Count == n && again.FromCache && again.Version.ToString() == "0.2.80" && again.SumsSha256 == r.SumsSha256, "arena release: within the hour, the cache (no request)");
            await ArenaReleases.LatestAsync(dir, true, null, http);
            check(gh.Calls.Count > n, "arena release: forced, asked again");

            gh.ApiDown = true; gh.Calls.Clear();
            var p = await ArenaReleases.LatestAsync(dir, true, null, http);
            check(p != null && p.Tag == "v0.2.80" && p.ExeUrl == "https://github.example/SSBUArena/ssbu-arena/releases/download/v0.2.80/SSBU-Arena.exe" && p.SumsSha256 == r.SumsSha256 && p.Digest == null
                  && gh.Calls.Any(c => c.StartsWith("HEAD https://github.example/SSBUArena/ssbu-arena/releases/latest")), "arena release: the API's limit: github.com's page");
            gh.PageDown = true;
            bool threw = false;
            try { await ArenaReleases.LatestAsync(dir, true, null, http); } catch (HttpRequestException) { threw = true; }
            check(threw && ArenaReleases.Cached(dir)?.Version.ToString() == "0.2.80", "arena release: GitHub down: an error, the last answer kept");
            gh.Calls.Clear();
            threw = false;
            try { await ArenaReleases.LatestAsync(Path.Combine(dir, "none"), true, null, http); } catch (HttpRequestException) { threw = true; }
            int asked = gh.Calls.Count;
            threw = false;
            try { await ArenaReleases.LatestAsync(Path.Combine(dir, "none"), false, null, http); } catch (HttpRequestException e) { threw = e.Message.Contains("not asked again"); }
            check(threw && gh.Calls.Count == asked, "arena release: after a failure, not asked again for a while");
            gh.ApiDown = gh.PageDown = false;

            // the download
            string exe = await ArenaReleases.DownloadExeAsync(r, dir, null, http);
            check(File.Exists(exe) && Path.GetFileName(exe) == "SSBU-Arena.exe" && File.ReadAllBytes(exe).SequenceEqual(gh.Exe) && !File.Exists(exe + ".download"), "arena download: checked, then named SSBU-Arena.exe");
            gh.Calls.Clear();
            check(await ArenaReleases.DownloadExeAsync(r, dir, null, http) == exe && gh.Calls.Count == 0, "arena download: the good copy used again");
            File.WriteAllText(exe, "changed");
            gh.Exe = Encoding.ASCII.GetBytes("MZ something else");
            threw = false;
            try { await ArenaReleases.DownloadExeAsync(r, dir, null, http); } catch (InvalidDataException e) { threw = e.Message.Contains("damaged"); }
            check(threw && !File.Exists(exe + ".download"), "arena download: not the release's bytes: refused and deleted");
            var bad = new ArenaRelease { Version = r.Version, ExeUrl = r.ExeUrl, SumsSha256 = Convert.ToHexString(SHA256.HashData(gh.Exe)).ToLowerInvariant(), ManifestSha256 = r.ManifestSha256 };
            check(ArenaReleases.Mismatch(bad, gh.Exe)?.Contains(ArenaReleases.ManifestName) == true, "arena download: SHA256SUMS and arena-release.json must agree");
            check(ArenaReleases.Mismatch(new ArenaRelease(), gh.Exe) != null, "arena download: no SHA-256 listed: never used");
            var noSums = new ArenaRelease { ManifestSha256 = bad.SumsSha256 };
            check(ArenaReleases.Mismatch(noSums, gh.Exe) == null, "arena download: a release before SHA256SUMS: arena-release.json's");
            gh.NoSums = true;
            var ns = await ArenaReleases.LatestAsync(Path.Combine(dir, "c3"), true, null, http);
            check(ns.SumsSha256 == null && ns.ManifestSha256 != null && ns.ExpectedSha256 == ns.ManifestSha256
                  && File.Exists(await ArenaReleases.DownloadExeAsync(ns, Path.Combine(dir, "c3"), null, http)), "arena release: no SHA256SUMS asset: checked with arena-release.json");
            gh.NoSums = false;
            gh.SumsExe = new string('e', 64);
            var ws = await ArenaReleases.LatestAsync(Path.Combine(dir, "c4"), true, null, http);
            threw = false;
            try { await ArenaReleases.DownloadExeAsync(ws, Path.Combine(dir, "c4"), null, http); } catch (InvalidDataException e) { threw = e.Message.Contains("damaged"); }
            check(threw && !Directory.EnumerateFiles(Path.Combine(dir, "c4"), "SSBU-Arena.exe*", SearchOption.AllDirectories).Any(), "arena download: SHA256SUMS says otherwise: nothing kept");
            gh.SumsExe = null;

            var m = ArenaReleases.ParseManifest("{\"version\":\"0.2.81\",\"commit\":\"" + new string('C', 40) + "\",\"launcher\":{\"file\":\"..\\\\x.exe\",\"sha256\":\"zz\"},\"required\":true,\"min_protocol\":2,\"later\":1}", x => "u/" + x);
            check(m.Version.ToString() == "0.2.81" && m.Commit == new string('c', 40) && m.ExeUrl == "u/SSBU-Arena.exe" && m.ManifestSha256 == null && m.Required && m.MinProtocol == 2,
                  "arena release: arena-release.json (a path in the file name not used, required, min_protocol)");

            // a folder in place of GitHub
            string local = Path.Combine(dir, "local");
            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, "arena-release.json"), gh.Manifest);
            File.WriteAllBytes(Path.Combine(local, "SSBU-Arena.exe"), gh.Exe);
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", local);
            var lr = await ArenaReleases.LatestAsync(Path.Combine(dir, "c2"), true, null, http);
            check(lr.Version.ToString() == "0.2.80" && lr.SumsSha256 == null && await ArenaReleases.DownloadExeAsync(lr, Path.Combine(dir, "c2"), null, http) is string le && File.Exists(le),
                  "arena release: OPENSMASH_ARENA_RELEASE_DIR");
        }
        finally
        {
            foreach (var kv in was) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---- ArenaHandoff with this program in place of SSBU-Arena.exe

    /// <summary>OPENSMASH_ARENA_FAKE=&lt;recording&gt;: this program answers as SSBU-Arena.exe (null: not asked to)</summary>
    public static int? Fake(string[] args)
    {
        string rec = Environment.GetEnvironmentVariable(FakeVariable);
        if (string.IsNullOrEmpty(rec)) return null;
        if (args.Contains("--arena-fake-child"))
        {   // (the hidden game of macOS does not end when it is asked: seen 29/12/2026, only SIGKILL did)
            using var stays = OperatingSystem.IsWindows() ? null : System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => c.Cancel = true);
            Thread.Sleep(120000);
            return 0;
        }
        int at = Array.IndexOf(args, "--install-dir");      // (a downloaded launcher works in the install's folder)
        string here = at >= 0 ? args[at + 1] : Path.GetDirectoryName(Environment.ProcessPath);
        // (the recordings are of Windows: the program's own path is written as this system's, SSBU Arena's on macOS and Linux is <install folder>/SSBU-Arena)
        string Here(string line) => line.Replace(RecordedInstall + @"\\SSBU-Arena.exe", JsonEncodedText.Encode(Path.Combine(here, FakeName)).ToString())
                                        .Replace(RecordedInstall, JsonEncodedText.Encode(here).ToString());
        if (args.Contains("--os-status"))
        {
            string st = Environment.GetEnvironmentVariable(FakeStatus);
            if (st == "none") { Console.WriteLine("{\"v\":1,\"ev\":\"status\",\"installed\":false,\"ready\":false,\"version\":\"0.2.80\"}"); return 40; }
            string line = File.ReadAllLines(Path.Combine(Path.GetDirectoryName(rec), st == "v2" ? "status_v2.jsonl" : "status.jsonl")).First(x => x.StartsWith("{"));
            if (Environment.GetEnvironmentVariable(ArenaPlayChecks.ShadersFile) is { Length: > 0 } sf && File.Exists(sf)) line = "{\"shaders_state\":\"" + File.ReadAllText(sf).Trim() + "\"," + line.Substring(1);
            Console.WriteLine(Here(line).Replace("\"ready\":true", "\"ready\":" + (st == "not_ready" ? "false" : "true")).Replace("\"update_pending\":false", "\"update_pending\":" + (st == "behind" ? "true" : "false")));
            return 0;
        }
        if (ArenaPlayChecks.Fake(args, Path.GetDirectoryName(rec), Here) is int v2) return v2;      // (--play, --settings-*, --action, --uninstall)
        if (!args.Contains("--setup-from-opensmash")) return 2;
        int i = Array.IndexOf(args, "--status-file");
        string status = i >= 0 ? args[i + 1] : null;
        int delay = int.TryParse(Environment.GetEnvironmentVariable(FakeDelay), out int d) ? d : 5;
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--arena-fake-child") { UseShellExecute = false, CreateNoWindow = true });
        Console.WriteLine("{\"v\":1,\"ev\":\"info\",\"msg\":\"a child\",\"child_pid\":" + child.Id + "}");
        string last = null;
        foreach (string raw in File.ReadAllLines(rec).Where(x => x.StartsWith("{")))
        {
            last = Here(raw);
            Console.WriteLine(last);
            Console.Out.Flush();
            if (status != null)
                try { File.WriteAllText(status + ".tmp", last + "\n"); File.Move(status + ".tmp", status, true); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }      // (being read this moment: SSBU Arena skips it too)
            Thread.Sleep(delay);
        }
        try { child.Kill(); } catch { }
        var end = ArenaLine.Parse(last);
        return end?.Ev == "done" ? 0 : end?.Code ?? 70;
    }

    public static bool Gone(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.HasExited; } catch (ArgumentException) { return true; }
    }

    static async Task<bool> Until(Func<bool> ok, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (ok()) return true; await Task.Delay(50); }
        return ok();
    }

    static async Task Processes(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "os-core-arena-run-" + Guid.NewGuid().ToString("N"));
        string os = Path.Combine(dir, "OpenSmash Ultimate"), fake = Path.Combine(dir, "SSBU Arena"), cache = Path.Combine(dir, "cache"), ip = Path.Combine(dir, "install_path.txt");
        var vars = new[] { FakeVariable, FakeDelay, FakeStatus, "OPENSMASH_ARENA_RELEASE_DIR" };
        var was = vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        try
        {
            Directory.CreateDirectory(os);
            // this program's folder, its launcher named SSBU-Arena.exe: the "install" (it answers --os-status from the recording)
            Directory.CreateDirectory(fake);
            foreach (string f in Directory.GetFiles(AppContext.BaseDirectory))
                File.Copy(f, Path.Combine(fake, Path.GetFileName(f) == Path.GetFileName(Environment.ProcessPath) ? "SSBU-Arena.exe" : Path.GetFileName(f)));
            Directory.CreateDirectory(Path.Combine(fake, "arena"));
            foreach (string f in Directory.GetFiles(Recordings)) File.Copy(f, Path.Combine(fake, "arena", Path.GetFileName(f)));
            File.WriteAllText(ip, fake + "\r\n");
            var opt = new ArenaOptions { CacheDir = cache, InstallPathFile = ip, Windows = true, Environment = new Dictionary<string, string>() };
            void Env(string rec, string status = "ready", int delay = 5)
            {
                opt.Environment[FakeVariable] = Path.Combine(fake, "arena", rec);
                opt.Environment[FakeStatus] = status;
                opt.Environment[FakeDelay] = delay.ToString();
            }

            string none = Path.Combine(dir, "no release");      // (a release that cannot be read; GitHub is never asked here)
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", none);
            Env("setup.jsonl", "ready");
            var a = new ArenaHandoff(os, opt);
            var seen = new List<ArenaState>();
            var progress = new List<ArenaProgress>();
            a.StateChanged += (_, s) => { lock (seen) seen.Add(s); };
            a.Progress += (_, p) => { lock (progress) progress.Add(p); };
            var s0 = await a.RefreshAsync(checkRelease: false);
            check(s0.Kind == ArenaStateKind.Ready && s0.Exe.EndsWith("SSBU-Arena.exe") && s0.Version.ToString() == "0.2.80" && s0.HintDir != null, "arena run: found by install_path.txt, --os-status: Ready (" + s0 + ")");

            var end = await a.UpdateAsync();
            check(end.Kind == ArenaStateKind.Ready && end.Result == Read("setup.jsonl").Last().Result && end.Operation == "update", "arena run: a whole setup to Ready (" + end + ")");
            check(seen.Any(x => x.Kind == ArenaStateKind.Installing && x.Operation == "update") && progress.Count > 10 && progress.Any(x => x.Phase == "build"), "arena run: Installing, its progress");
            check(!a.Busy && !File.Exists(Path.Combine(cache, "setup.pid")), "arena run: nothing left running, no pid file");
            check(File.ReadAllText(Path.Combine(cache, "install_dir.txt")).Trim() == fake, "arena run: the install folder remembered");

            // an error, then Retry
            Env("error.jsonl");
            end = await a.InstallAsync();
            check(end.Kind == ArenaStateKind.Error && end.ErrorCode == 10 && end.Offer == ArenaOffer.FinishOpenSmashSetup, "arena run: the recorded error (" + end + ")");
            Env("update_up_to_date.jsonl");
            end = await a.UpdateAsync();
            check(end.Kind == ArenaStateKind.Ready && end.Result == "up_to_date" && end.ErrorCode == null, "arena run: Retry, up to date (" + end + ")");

            // the game left behind by an update that stopped: Update is offered; one that fails says why, one that changes nothing ends too
            string local = Path.Combine(dir, "release");
            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, "arena-release.json"), "{\"version\":\"0.2.80\",\"commit\":\"" + new string('c', 40) + "\",\"launcher\":{\"file\":\"SSBU-Arena.exe\",\"sha256\":\"" + new string('a', 64) + "\"}}");
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", local);
            Env("error.jsonl", "behind");
            var behind = await a.RefreshAsync(forceRelease: true);
            check(behind.Kind == ArenaStateKind.UpdateAvailable && behind.GameBehind, "arena run: the game left behind: Update (" + behind + ")");
            int setups = 0;
            a.Line += (_, l) => { if (l.Msg == "a child") setups++; };
            end = await a.UpdateAsync();
            check(end.Kind == ArenaStateKind.Error && end.ErrorCode == 10 && ArenaText.Buttons(end, new ArenaButtonInputs()).Any(x => x.Id == "arena:retry" && x.On), "arena run: its update fails: what is missing, and Retry (" + end + ")");
            Env("update_up_to_date.jsonl", "behind");
            end = await a.UpdateAsync();
            await Task.Delay(1500);
            check(end.Kind == ArenaStateKind.UpdateAvailable && end.GameBehind && !a.Busy && setups == 2 && a.State.Kind == ArenaStateKind.UpdateAvailable,
                  "arena run: still behind after its update: offered again, never started by itself (" + setups + " setups, " + a.State + ")");
            Env("update_up_to_date.jsonl", "ready");
            File.WriteAllText(Path.Combine(local, "arena-release.json"), File.ReadAllText(Path.Combine(local, "arena-release.json")).Replace(new string('c', 40), end.Commit));
            await a.RefreshAsync(forceRelease: true);
            end = await a.UpdateAsync();
            check(end.Kind == ArenaStateKind.Ready && !end.GameBehind, "arena run: brought along: Ready (" + end + ")");
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", none);
            File.Delete(Path.Combine(cache, "release.json"));

            // Cancel: the whole tree ends, the install is looked at again
            Env("setup.jsonl", "not_ready", 300);
            int child = 0;
            a.Line += (_, l) => { if (l.Msg == "a child") child = int.Parse(Regex(l.Raw, "\"child_pid\":(\\d+)")); };
            var t = a.InstallAsync();
            check(await Until(() => a.State.Kind == ArenaStateKind.Installing && a.State.Progress?.Phase == "download" && child != 0), "arena cancel: running");
            check(a.InstallAsync() == t, "arena cancel: a second Install is the same run");
            int pid = int.Parse(File.ReadAllText(Path.Combine(cache, "setup.pid")).Split(' ')[0]);
            a.Cancel();
            end = await t;
            check(end.Kind == ArenaStateKind.Incomplete && end.Cancelled && !a.Busy, "arena cancel: Incomplete, cancelled (" + end + ")");
            check(await Until(() => Gone(pid) && Gone(child)), "arena cancel: the setup and its child ended");

            // a setup of an earlier launcher, taken over by a new one
            Env("setup.jsonl", "ready", 60);
            var first = new ArenaHandoff(os, opt);
            var ft = first.InstallAsync();
            check(await Until(() => first.State.Kind == ArenaStateKind.Installing && File.Exists(Path.Combine(cache, "setup.pid")) && File.Exists(Path.Combine(cache, "setup_status.json"))),
                  "arena take-over: the first launcher's setup runs");
            first.Dispose();      // (the launcher closed: the setup goes on)
            var second = new ArenaHandoff(os, opt);
            var s2 = await second.RefreshAsync(checkRelease: false);
            check(s2.Kind == ArenaStateKind.Installing && second.Busy, "arena take-over: the new launcher follows it (" + s2 + ")");
            var progressed = await Until(() => second.State.Progress?.Percent > 20, 30000);
            check(progressed, "arena take-over: its progress read from the status file (" + second.State + ")");
            second.Cancel();
            check(await Until(() => !second.Busy, 15000) && second.State.Cancelled, "arena take-over: Cancel ends it (" + second.State + ")");
            try { await ft; } catch { }
        }
        finally
        {
            foreach (var kv in was) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            for (int i = 0; i < 20; i++) { try { Directory.Delete(dir, true); break; } catch { Thread.Sleep(250); } }
        }
    }

    /// <summary>a copy of an exe with another file version (the text Windows shows in its properties; not longer than the one it has)</summary>
    static void WithVersion(string from, string to, string version)
    {
        byte[] b = File.ReadAllBytes(from), key = Encoding.Unicode.GetBytes("FileVersion\0");
        int at = b.AsSpan().IndexOf(key) + key.Length;
        while (b[at] == 0) at += 2;      // (padding to 4 bytes)
        int end = at;
        while (b[end] != 0) end += 2;
        byte[] v = Encoding.Unicode.GetBytes(version);
        if (at < key.Length || v.Length > end - at) throw new InvalidDataException("no room for the version " + version);
        Array.Clear(b, at, end - at);
        v.CopyTo(b, at);
        File.WriteAllBytes(to, b);
    }

    // ---- (Windows) an install older than the release: 0.2.93's launcher refuses game data read in place, so the release's own runs the setup
    static async Task OlderInstall(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "os-core-arena-older-" + Guid.NewGuid().ToString("N"));
        string os = Path.Combine(dir, "OpenSmash Ultimate"), fake = Path.Combine(dir, "SSBU Arena"), cache = Path.Combine(dir, "cache"), rel = Path.Combine(dir, "release"), ip = Path.Combine(dir, "install_path.txt");
        string exe = Path.Combine(fake, "SSBU-Arena.exe"), asked = Path.Combine(rel, "arena-release.json"), downloads = Path.Combine(cache, "exe", "v0.2.95"), was = Environment.GetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR");
        try
        {
            foreach (string d in new[] { os, rel, downloads, Path.Combine(fake, "arena") }) Directory.CreateDirectory(d);
            foreach (string f in Directory.GetFiles(AppContext.BaseDirectory).Where(f => Path.GetFileName(f) != Path.GetFileName(Environment.ProcessPath)))
                foreach (string d in new[] { fake, downloads }) File.Copy(f, Path.Combine(d, Path.GetFileName(f)));      // (what this program needs beside it, to stand in for a downloaded launcher too)
            foreach (string f in Directory.GetFiles(Recordings)) File.Copy(f, Path.Combine(fake, "arena", Path.GetFileName(f)));
            File.WriteAllText(ip, fake + "\r\n");
            WithVersion(Environment.ProcessPath, Path.Combine(rel, "SSBU-Arena.exe"), "0.2.95");
            string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(rel, "SSBU-Arena.exe")))).ToLowerInvariant();
            void Release(string s) => File.WriteAllText(asked, "{\"version\":\"0.2.95\",\"commit\":\"" + new string('c', 40) + "\",\"launcher\":{\"file\":\"SSBU-Arena.exe\",\"sha256\":\"" + s + "\"}}");
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", rel);
            var env = new Dictionary<string, string> { [FakeVariable] = Path.Combine(fake, "arena", "setup.jsonl"), [FakeStatus] = "v2", [FakeDelay] = "1" };
            var logs = new List<string>();
            var a = new ArenaHandoff(os, new ArenaOptions { CacheDir = cache, InstallPathFile = ip, Windows = true, Environment = env }) { Log = s => { lock (logs) logs.Add(s); } };
            string Ran() { lock (logs) { string l = logs.LastOrDefault(x => x.Contains("--setup-from-opensmash") && x.Contains("(pid ")) ?? ""; logs.Clear(); return l; } }
            bool Theirs(string ran) => ran.Contains(downloads) && ran.Contains("--install-dir") && ran.Contains(fake);
            bool Own(string ran) => ran.Contains(exe) && !ran.Contains(downloads) && !ran.Contains("--install-dir");

            Release(sha);
            string run;
            foreach (string old in new[] { "0.2.92", "0.2.93" })
            {
                WithVersion(Environment.ProcessPath, exe, old);
                check(ArenaInstall.FileVersion(exe).ToString() == old, "arena older: the made-up install is " + old);
                var ok = await a.UpdateAsync();
                run = Ran();
                check(Theirs(run) && ok.Result != null && ok.InstallDir == fake && File.ReadAllText(Path.Combine(cache, "install_dir.txt")).Trim() == fake, "arena older: " + old + " is updated by the release's launcher, where the install is (" + ok + "; " + run + ")");
            }
            // an update that was stopped: with the older launcher still there, and with the new one there already
            env[FakeStatus] = "not_ready";
            var end = await a.InstallAsync();
            run = Ran();
            check(Theirs(run) && end.InstallDir == fake, "arena older: a stopped update goes on by the release's launcher, in the same folder (" + run + ")");
            WithVersion(Environment.ProcessPath, exe, "0.2.95");
            end = await a.InstallAsync();
            run = Ran();
            check(Own(run) && end.InstallDir == fake, "arena older: the new launcher already in the install: its own goes on (" + run + ")");
            env[FakeStatus] = "v2";
            foreach (string same in new[] { "0.2.95", "0.2.96" })
            {
                WithVersion(Environment.ProcessPath, exe, same);
                await a.UpdateAsync();
                run = Ran();
                check(Own(run), "arena older: " + same + " under the release 0.2.95: its own launcher (" + run + ")");
            }

            // a damaged download is never run: Retry, and the game that is there plays on offline
            WithVersion(Environment.ProcessPath, exe, "0.2.93");
            Release(new string('b', 64));
            end = await a.UpdateAsync();
            var buttons = ArenaText.Buttons(end, new ArenaButtonInputs { CanPlay = true });
            check(end.Kind == ArenaStateKind.Error && end.ErrorName == "download_failed" && Ran() == "" && end.InstallDir == fake && buttons.Any(b => b.Id == "arena:retry" && b.On) && buttons.Any(b => b.Id == "arena:offline" && b.On),
                  "arena older: a damaged download: Retry and Play offline (" + end + ")");
            Release(sha);
            await a.UpdateAsync();
            check(Theirs(Ran()), "arena older: Retry after it: the release's launcher");

            // nothing readable: the installed launcher, as before; a release still known from before counts
            File.Delete(asked);
            await a.UpdateAsync();
            check(Theirs(Ran()), "arena older: no answer, the release known from before: its launcher");
            File.Delete(Path.Combine(cache, "release.json"));
            await a.UpdateAsync();
            run = Ran();
            check(Own(run), "arena older: no answer and nothing known: the installed launcher (" + run + ")");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", was);
            for (int i = 0; i < 20; i++) { try { Directory.Delete(dir, true); break; } catch { Thread.Sleep(250); } }
        }
    }

    /// <summary>the program's name in the made-up install, one that this system starts</summary>
    public static string FakeName => OperatingSystem.IsWindows() ? "SSBU-Arena.exe" : "SSBU-Arena";

    // ---- macOS and Linux: the archive of the release, its program run with OpenSmash's Python (this program stands in for both)
    static async Task Cli(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "os-core-arena-cli-" + Guid.NewGuid().ToString("N"));
        string os = Path.Combine(dir, "OpenSmash Ultimate"), fake = Path.Combine(dir, "SSBU Arena"), cache = Path.Combine(dir, "cache"), rel = Path.Combine(dir, "release");
        string system = ArenaReleases.SystemName ?? "linux", was = Environment.GetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR");
        const string commit = "b5fd7f0210e27816f921e1aef21a78e5fbe233d3";   // (status_v2.jsonl's, 0.2.80)
        try
        {
            foreach (string d in new[] { os, fake, rel, Path.Combine(fake, "arena") }) Directory.CreateDirectory(d);
            foreach (string f in Directory.GetFiles(AppContext.BaseDirectory))
                File.Copy(f, Path.Combine(fake, Path.GetFileName(f) == Path.GetFileName(Environment.ProcessPath) ? FakeName : Path.GetFileName(f)));
            if (OperatingSystem.IsWindows()) File.Copy(Environment.ProcessPath, Path.Combine(fake, "SSBU-Arena"));   // (its name on macOS and Linux)
            foreach (string f in Directory.GetFiles(Recordings)) File.Copy(f, Path.Combine(fake, "arena", Path.GetFileName(f)));

            void Archive(string name, params string[] files)
            {
                using var f = File.Create(Path.Combine(rel, name));
                using var z = new System.IO.Compression.GZipStream(f, System.IO.Compression.CompressionMode.Compress);
                using var tar = new System.Formats.Tar.TarWriter(z);
                foreach (string n in files)
                    tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, n) { DataStream = new MemoryStream(Encoding.ASCII.GetBytes(n)) });
            }
            void Release(string version, string systems, string sha = null)
            {
                sha ??= Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(rel, "src.tar.gz")))).ToLowerInvariant();
                File.WriteAllText(Path.Combine(rel, "arena-release.json"), "{\"version\":\"" + version + "\",\"commit\":\"" + commit + "\",\"launcher\":{\"file\":\"SSBU-Arena.exe\",\"sha256\":\"" + new string('a', 64)
                    + "\"}" + (systems == null ? "" : ",\"cli\":{" + string.Join(",", systems.Split(',').Select(x => "\"" + x + "\":{\"file\":\"src.tar.gz\",\"sha256\":\"" + sha + "\"}")) + "}") + "}");
            }
            Archive("src.tar.gz", "tools/arena_cli/arena.py", "scripts/setup.py");
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", rel);
            var env = new Dictionary<string, string> { [FakeVariable] = Path.Combine(fake, "arena", "setup.jsonl"), [FakeStatus] = "v2", [FakeDelay] = "1" };
            var logs = new List<string>();
            var a = new ArenaHandoff(os, new ArenaOptions
            {
                CacheDir = cache, InstallPathFile = Path.Combine(dir, "install_path.txt"), Windows = false, Here = true, Environment = env, Python = Path.Combine(fake, FakeName),
            }) { Log = s => { lock (logs) logs.Add(s); } };
            string Ran() { lock (logs) { string l = logs.LastOrDefault(x => x.Contains("--setup-from-opensmash") && x.Contains("(pid ")) ?? ""; logs.Clear(); return l; } }

            foreach (string none in new[] { null, system == "linux" ? "macos" : "linux" })
            {
                Release("0.2.80", none);
                var no = await a.RefreshAsync(forceRelease: true);
                check(no.Kind == ArenaStateKind.NotSupported && no.Latest.NotHere && ArenaText.Buttons(no, new ArenaButtonInputs { CanInstall = true }).Count == 0,
                      "arena cli: a release with nothing for this system: not there yet, no button (" + no + ")");
            }
            Release("0.2.80", "macos,linux", new string('b', 64));
            var s0 = await a.RefreshAsync(forceRelease: true);
            check(s0.Kind == ArenaStateKind.NotInstalled && s0.HintDrive != null && s0.HintFreeGb > 0, "arena cli: not installed, its drive's free space (" + s0 + ")");
            var end = await a.InstallAsync();
            check(end.Kind == ArenaStateKind.Error && end.ErrorName == "download_failed" && Ran() == "" && !File.Exists(Path.Combine(cache, "exe", "v0.2.80", "src.tar.gz")), "arena cli: a damaged archive is never run (" + end + ")");

            Release("0.2.80", "macos,linux");
            await a.RefreshAsync(forceRelease: true);
            end = await a.InstallAsync();
            string ran = Ran();
            check(end.Kind == ArenaStateKind.Ready && (end.InstallDir == fake || OperatingSystem.IsMacOS() && end.InstallDir == "/private" + fake)      // (macOS: /var is a link to /private/var)
                  && File.Exists(end.Exe), "arena cli: installed (" + end + ")");
            check(ran.Contains(Path.Combine("v0.2.80", "src", "tools", "arena_cli", "arena.py")) && ran.Contains(os) && !ran.Contains("--install-dir"), "arena cli: by the archive's own program (" + ran + ")");
            check(ArenaText.Buttons(new ArenaState { Kind = ArenaStateKind.Error }, new ArenaButtonInputs()).All(b => b.Id is not ("arena:logs" or "arena:logfolder")), "arena cli: no page to open, no button for it");
            {
                string home = Path.Combine(Path.GetTempPath(), "arena_logs_" + Guid.NewGuid().ToString("N")), logDir = OperatingSystem.IsWindows() ? Path.Combine(home, "build", "logs") : Path.Combine(home, "logs");
                bool none = ArenaHandoff.LogsFolder(home) == null && ArenaHandoff.LogsFolder(null) == null;
                Directory.CreateDirectory(home); bool whole = ArenaHandoff.LogsFolder(home) == home;
                Directory.CreateDirectory(logDir); check(none && whole && ArenaHandoff.LogsFolder(home) == logDir, "arena logs: their folder, the install's before there is one, none without an install");
                Directory.Delete(home, true);
            }

            end = await a.InstallAsync();
            ran = Ran();
            check(end.Kind == ArenaStateKind.Ready && !ran.Contains("arena.py") && ran.Contains("SSBU-Arena "), "arena cli: the same version again: by the install's own program (" + ran + ")");
            Release("0.2.81", "macos,linux");
            end = await a.RefreshAsync(forceRelease: true);
            check(end.Kind == ArenaStateKind.UpdateAvailable, "arena cli: a newer release: Update (" + end + ")");
            await a.UpdateAsync();
            ran = Ran();
            check(ran.Contains(Path.Combine("v0.2.81", "src")) && ran.Contains("--install-dir") && ran.Contains(fake), "arena cli: the update by the new archive, where the install is (" + ran + ")");
            Release("0.2.82", system == "linux" ? "macos" : "linux");
            end = await a.RefreshAsync(forceRelease: true);
            check(end.Kind == ArenaStateKind.Ready, "arena cli: a newer release without this system: the install plays on (" + end + ")");

            Archive("bad.tar.gz", "../out.txt", "tools/arena_cli/arena.py");
            bool refused = false;
            try { ArenaReleases.Unpack(Path.Combine(rel, "bad.tar.gz")); } catch (InvalidDataException) { refused = true; }
            check(refused && !File.Exists(Path.Combine(rel, "out.txt")), "arena cli: an archive with a file outside its folder is refused");
            check(ArenaHandoff.WithFullLogPaths("it stopped (see logs/os_setup.log)", fake) == "it stopped (see " + Path.Combine(fake, "logs/os_setup.log".Replace('/', Path.DirectorySeparatorChar)) + ")", "arena cli: its log's full path");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_RELEASE_DIR", was);
            for (int i = 0; i < 20; i++) { try { Directory.Delete(dir, true); break; } catch { Thread.Sleep(250); } }
        }
    }

    static string Regex(string s, string pattern) => System.Text.RegularExpressions.Regex.Match(s, pattern).Groups[1].Value;
}
