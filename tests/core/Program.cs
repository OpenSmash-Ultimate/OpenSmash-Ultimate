// SPDX-License-Identifier: GPL-3.0-or-later
// Checks of OpenSmash.Core (no network, no game): dotnet run --project tests/core. Exit code 0 when all pass.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;

static class Program
{
    static int failed, passed;

    // (0.6.0) a tiny HTTP server for the release check: path -> (status, location, body)
    internal static (System.Net.Sockets.TcpListener, string) Serve(Func<string, (int, string, string)> answer)
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() =>
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var rd = new StreamReader(s, Encoding.ASCII);
                        string first = rd.ReadLine() ?? "";
                        while (!string.IsNullOrEmpty(rd.ReadLine())) { }
                        string path = first.Split(' ').Length > 1 ? first.Split(' ')[1] : "/";
                        var (code, loc, body) = answer(path);
                        byte[] b = Encoding.UTF8.GetBytes(body ?? "");
                        string head = "HTTP/1.1 " + code + " X\r\nContent-Length: " + b.Length + "\r\nConnection: close\r\n" + (loc != null ? "Location: " + loc + "\r\n" : "") + "\r\n";
                        s.Write(Encoding.ASCII.GetBytes(head)); s.Write(b); s.Flush();
                    }
                });
            }
        });
        return (l, "http://127.0.0.1:" + ((IPEndPoint)l.LocalEndpoint).Port);
    }

    // an expired session asked for by several at once (Play's ticket, the Profile page's boards): each refresh token is used once
    static async Task OneRenewal()
    {
        string root = Directory.CreateTempSubdirectory("opensmash-renewal-").FullName;
        int renewals = 0;
        var (listener, at) = Serve(path =>
        {
            if (!path.StartsWith("/auth/v1/token")) return (200, null, "[{\"username\":\"Tester\",\"tag\":1}]");
            int n = Interlocked.Increment(ref renewals); Thread.Sleep(150);
            // (the first answer, the start's, is already over: expires_in less the minute kept back)
            return (200, null, "{\"access_token\":\"a" + n + "\",\"refresh_token\":\"r" + n + "\",\"expires_in\":" + (n == 1 ? 0 : 3600) + ",\"user\":{\"id\":\"u\"}}");
        });
        try
        {
            var account = new Account(root, new AccountService { Url = at, Key = "k" });
            typeof(Account).GetMethod("SaveRefresh", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(account, new object[] { "r0" });
            Check(await account.ResumeAsync(), "a kept session is taken up again");
            string[] got = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(account.AccessTokenAsync)));
            Check(renewals == 2 && got.All(a => a == "a2"), "an expired session is renewed once for all who ask at the same time (" + (renewals - 1) + ")");
        }
        finally { listener.Stop(); Directory.Delete(root, true); }
    }

    static async Task GitHubFallbackChecks(byte[] exe)
    {
        string commit = new string('c', 40), repo = Releases.Repo;
        string man = "{\"schema\":1,\"version\":\"0.6.0\",\"commit\":\"" + commit + "\",\"channel\":\"stable\",\"game_build\":\"recompile\",\"game_build_minutes\":10," +
                     "\"launcher\":{\"" + Releases.Platform + "\":{\"file\":\"OpenSmash.exe\",\"sha256\":\"" + Releases.Sha256(exe) + "\"}}}";
        var parsed = Releases.ParseManifest(man, n => n);
        Check(parsed.GameBuild == "recompile" && parsed.GameBuildMinutes == 10, "game_build and its minutes read");
        var plain = Releases.ParseManifest(man.Replace("\"game_build\":\"recompile\",\"game_build_minutes\":10,", "\"game_build\":\"rebuild\","), n => n);
        Check(plain.GameBuild == null && plain.GameBuildMinutes == 0, "game_build: an unknown kind or none at all is not said");
        Check(Releases.TagOfRedirect("https://github.com/" + repo + "/releases/tag/v0.6.0") == "v0.6.0", "the tag of releases/latest's redirect");
        Check(Releases.TagOfRedirect("https://github.com/" + repo + "/releases") == null && Releases.TagOfRedirect(null) == null, "no release: no tag");
        Check(Releases.TagOfRedirect("https://github.com/" + repo + "/releases/tag/v0.6.0%2F..%2Fx") == null, "a tag with a path in it is refused");

        int pageHits = 0; bool noRelease = false;
        var (web, webBase) = Serve(path =>
        {
            if (path == "/" + repo + "/releases/latest") { pageHits++; return (302, noRelease ? "/" + repo + "/releases" : "/" + repo + "/releases/tag/v0.6.0", ""); }
            if (path == "/" + repo + "/releases/download/v0.6.0/" + Releases.ManifestName) return (200, null, man);
            return (404, null, "");
        });
        var (api, apiBase) = Serve(path => (403, null, "{\"message\":\"API rate limit exceeded\"}"));
        int oldRetry = Releases.PageRetryMs;
        Releases.PageRetryMs = 10;
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", apiBase);
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", webBase);
            var r = await Releases.LatestAsync("stable");
            Check(r != null && r.Tag == "v0.6.0" && r.Commit == commit && r.GameBuild == "recompile", "API at its limit (403): the release through github.com's page");
            Check(r != null && r.Launcher[Releases.Platform].Url == webBase + "/" + repo + "/releases/download/v0.6.0/OpenSmash.exe", "the page's release: files from its download address");
            Check(Releases.LastCheckError == null, "the page answered: no error");
            r = await Releases.LatestAsync("testing");
            Check(r != null && r.Tag == "v0.6.0", "testing channel: the page's latest release too");
            noRelease = true;
            Check(await Releases.LatestAsync("stable") == null, "the page says no release: none");
            noRelease = false;
            web.Stop();
            string why = ""; HttpStatusCode? code = null;
            try { await Releases.LatestAsync("stable"); } catch (HttpRequestException e) { why = e.Message; code = e.StatusCode; }
            Check(why.Contains("HTTP 403 (the request limit)") && Releases.LastCheckError != null, "neither answers: it throws, and says why (" + why + ")");
            Check(code == HttpStatusCode.Forbidden, "neither answers: the API's refusal goes with it (" + code + ")");
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", apiBase); Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", webBase);
            code = null; try { await Releases.LatestAsync("stable"); } catch (HttpRequestException e) { code = e.StatusCode; }
            Check(code == HttpStatusCode.Forbidden, "the API out of reach, the page refuses: the page's refusal goes with it (" + code + ")");
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", webBase);
            why = ""; try { await Releases.LatestAsync("stable"); } catch (HttpRequestException e) { why = e.Message; code = e.StatusCode; }
            Check(why != "" && code == null, "no connection to either: no answer goes with it (" + why + "; " + code + ")");
        }
        finally
        {
            Releases.PageRetryMs = oldRetry;
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", null);
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", null);
            try { web.Stop(); } catch { }
            api.Stop();
        }
    }

    // ---- (0.6.4) pre-releases: a made-up GitHub with everything the real one lists
    static async Task PreReleaseChecks()
    {
        string repo = Releases.Repo, old = new string('3', 40), rc1 = new string('4', 40), rc2 = new string('5', 40);
        string Man(string v, string c) => "{\"schema\":1,\"version\":\"" + v + "\",\"commit\":\"" + c + "\",\"channel\":\"" + (v.Contains('-') ? "testing" : "stable") +
            "\",\"launcher\":{\"" + Releases.Platform + "\":{\"file\":\"OpenSmash.exe\",\"sha256\":\"" + new string('0', 64) + "\"}}}";
        // (what is out: tag -> version, commit; the newest published first, as GitHub lists them)
        var osopt = new[] { ("test-os-opt.2", "0.6.4-osopt.2", new string('8', 40)), ("test-os-opt.1", "0.6.4-osopt.1", new string('9', 40)) };
        var now = new List<(string Tag, string V, string C)>(); string draft = null; bool apiDown = false, webDown = false; string webBase = "", latest = "v0.6.3";
        void Out(params (string, string, string)[] r) { now = r.ToList(); }
        var (web, wb) = Serve(path =>
        {
            if (webDown) return (503, null, "");
            if (path == "/" + repo + "/releases/latest") return (302, "/" + repo + "/releases/tag/" + latest, "");
            foreach (var r in now)
                if (r.V != "" && path == "/" + repo + "/releases/download/" + r.Tag + "/" + Releases.ManifestName) return (200, null, Man(r.V, r.C));
            return (404, null, "");
        });
        webBase = wb;
        string Rel(string tag, string v, bool isDraft = false) => "{\"tag_name\":\"" + tag + "\",\"draft\":" + (isDraft ? "true" : "false") + ",\"prerelease\":" + (v.Contains('-') || v == "" ? "true" : "false") + ",\"html_url\":\"x\",\"assets\":[" +
            (v == "" ? "{\"name\":\"ssbu_glslang.dll\",\"browser_download_url\":\"" + webBase + "/x\"}" : "{\"name\":\"" + Releases.ManifestName + "\",\"browser_download_url\":\"" + webBase + "/" + repo + "/releases/download/" + tag + "/" + Releases.ManifestName + "\"}") + "]}";
        var (api, ab) = Serve(path =>
        {
            if (apiDown) return (403, null, "{\"message\":\"API rate limit exceeded\"}");
            if (path == "/repos/" + repo + "/releases/latest") { var r = now.First(x => x.Tag == latest); return (200, null, Rel(r.Tag, r.V)); }
            if (path.StartsWith("/repos/" + repo + "/releases?")) return (200, null, "[" + string.Join(",", (draft != null ? new[] { Rel(draft, "0.6.4-rc.9", true) } : Array.Empty<string>()).Concat(now.Select(r => Rel(r.Tag, r.V)))) + "]");
            return (404, null, "{}");
        });
        string root = Path.Combine(Path.GetTempPath(), "os-core-pre-" + Guid.NewGuid().ToString("N"));
        int oldRetry = Releases.PageRetryMs; Releases.PageRetryMs = 10;
        void Files(string commit, string channel)
        {
            Directory.CreateDirectory(Path.Combine(root, "tools"));
            File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), commit + " 2026-12-23\n");
            if (Directory.Exists(Path.Combine(root, "config"))) Directory.Delete(Path.Combine(root, "config"), true);
            if (channel != null) Updater.SetChannel(root, channel);
        }
        // (what the launcher of version v does in the folder: the release it finds, and whether launcher and game are updated)
        async Task<string> Does(string v)
        {
            Updater.TestCurrent = SemVer.Parse(v);
            var r = await Releases.LatestAsync(Updater.Channel(root));
            return (r?.Version?.ToString() ?? "none") + (Updater.LauncherOutdated(r) ? " launcher" : "") + (Updater.GameOutdated(r, root) ? " game" : "");
        }
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", ab);
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", wb);
            var beta = new[] { ("v0.6.4-rc.2", "0.6.4-rc.2", rc2), osopt[0], osopt[1], ("v0.6.3", "0.6.3", old), ("launcher-main", "", ""), ("glslang-16.6.0-e620c0da86a8", "", ""), ("linux-kit-test1", "", "") };
            Out(beta); draft = "v0.6.4-rc.1";
            string got;
            foreach (string channel in new[] { null, "stable", "testing" })
            {
                Files(old, channel);
                Check((got = await Does("0.6.4-rc.2")) == "0.6.4-rc.2 game", "rc.2's launcher in a v0.6.3 folder (file: " + (channel ?? "none") + "): the game goes to rc.2 (" + got + ")");
                Files(rc2, channel);
                Check((got = await Does("0.6.4-rc.2")) == "0.6.4-rc.2", "rc.2 complete (file: " + (channel ?? "none") + "): nothing to do (" + got + ")");
            }
            Files(old, null);
            Check((got = await Does("0.6.3")) == "0.6.3", "0.6.3 on stable: offered nothing (" + got + ")");
            Files(old, "testing");
            Check((got = await Does("0.6.3")) == "0.6.4-rc.2 launcher game", "0.6.3 that chose testing: rc.2, not a test build, not the draft (" + got + ")");
            // GitHub's API at its limit: github.com's pages; nothing older
            apiDown = true;
            foreach (string channel in new[] { null, "testing" })
            {
                Files(rc2, channel);
                Check((got = await Does("0.6.4-rc.2")) == "0.6.4-rc.2", "API at its limit, rc.2 complete: nothing to do (" + got + ")");
                Files(old, channel);
                Check((got = await Does("0.6.4-rc.2")) == "0.6.4-rc.2 game", "API at its limit, rc.2's launcher in a v0.6.3 folder: still rc.2 (" + got + ")");
            }
            Files(old, null);
            Check((got = await Does("0.6.3")) == "0.6.3", "API at its limit, 0.6.3 on stable: offered nothing (" + got + ")");
            // rc.2 taken back: never back to v0.6.3
            foreach (bool down in new[] { false, true })
                foreach (string channel in new[] { null, "testing" })
                {
                    apiDown = down; Out(osopt[0], osopt[1], ("v0.6.3", "0.6.3", old)); Files(rc2, channel);
                    got = await Does("0.6.4-rc.2");
                    Check(!got.Contains("game") && !got.Contains("launcher"), "rc.2 taken back (API " + (down ? "down" : "up") + ", file " + (channel ?? "none") + "): the copy stays as it is (" + got + ")");
                }
            apiDown = webDown = true;
            string why = ""; try { await Releases.LatestAsync("prerelease"); } catch (HttpRequestException e) { why = e.Message; }
            Check(why.Contains("GitHub did not answer"), "nothing answers: it throws, no older version (" + why + ")");
            apiDown = webDown = false;
            // rc.3, then the final version, then the next version's pre-release
            Out(new[] { ("v0.6.4-rc.3", "0.6.4-rc.3", rc1) }.Concat(beta).ToArray()); Files(rc2, null);
            Check((got = await Does("0.6.4-rc.2")) == "0.6.4-rc.3 launcher game", "rc.3 out: offered to rc.2 (" + got + ")");
            string fin = new string('6', 40), next = new string('7', 40);
            Out(new[] { ("v0.6.4", "0.6.4", fin) }.Concat(beta).ToArray()); latest = "v0.6.4"; Files(rc2, null);
            Check((got = await Does("0.6.4-rc.2")) == "0.6.4 launcher game", "0.6.4 out: offered to rc.2 (" + got + ")");
            Out(new[] { ("v0.6.5-rc.1", "0.6.5-rc.1", next), ("v0.6.4", "0.6.4", fin) }.Concat(beta).ToArray());
            Check((got = await Does("0.6.4-rc.2")) == "0.6.4 launcher game", "0.6.5-rc.1 out too: rc.2 goes to 0.6.4 (" + got + ")");
            Files(fin, null);
            Check((got = await Does("0.6.4")) == "0.6.4" && Updater.Channel(root) == "stable", "the tester's 0.6.4 is on stable: 0.6.5-rc.1 is not offered (" + got + ")");
            Files(fin, "testing");
            Check((got = await Does("0.6.4")) == "0.6.5-rc.1 launcher game", "who chose testing gets 0.6.5-rc.1 (" + got + ")");
            // versions
            Check(!Updater.IsPreRelease(SemVer.Parse("0.0.0-dev")) && Updater.Channel(null, SemVer.Parse("0.0.0-dev")) == "stable", "a local build is no pre-release");
            foreach (var (v, label) in new[] { ("0.6.4-rc.5", "TEST VERSION 0.6.4-rc.5"), ("0.6.4", null), ("0.0.0-dev", null) })
            {
                Updater.TestCurrent = SemVer.Parse(v);
                Check(Updater.TestLabel == label && Updater.WindowTitle("OpenSmash") == (label == null ? "OpenSmash" : "OpenSmash - " + label), v + ": " + (label ?? "no test label"));
            }
            var v063 = SemVer.Parse("0.6.3"); var vrc2 = SemVer.Parse("0.6.4-rc.2");
            Check(StaleGame.Check(vrc2, null, null, old, null, rc2)?.Reason == "sources_other", "rc.2's launcher, v0.6.3's files, GitHub not known: said");
            Check(StaleGame.Check(vrc2, vrc2, rc2, old, null, rc2)?.Reason == "sources_behind", "... with the release known: said as before");
            Check(StaleGame.Check(vrc2, v063, old, old, null, rc2) != null, "... with only v0.6.3 known: said");
            Check(StaleGame.Check(vrc2, null, null, rc2, null, rc2) == null, "rc.2's launcher and files: nothing said");
            Check(StaleGame.Check(v063, null, null, rc2, null, old) == null, "a final version's launcher: as before");
        }
        finally
        {
            Updater.TestCurrent = null; Releases.PageRetryMs = oldRetry;
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", null);
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", null);
            web.Stop(); api.Stop();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    static void Check(bool ok, string what)
    {
        if (ok) passed++; else { failed++; Console.WriteLine("FAIL " + what); }
    }

    // ---- why the game is built again, read back from tools/skyline.py's words (BuildReason.cs)
    static void BuildReasonChecks()
    {
        string commit = "build/ssbu.exe is commit aaaaaaaaaa, the sources are at bbbbbbbbbb";
        Check(BuildReason.ChangedFile("runtime/host.c changed since the game was built") == "runtime/host.c", "build reason: a changed file");
        Check(BuildReason.ChangedFile("runtime/host.c is newer than it") == "runtime/host.c", "build reason: by date");
        Check(BuildReason.ChangedFile("tools/recomp.py is newer than the game") == "tools/recomp.py", "build reason: by date, the link");
        Check(BuildReason.ChangedFile(commit + " (tools/cc.py changed)") == "tools/cc.py", "build reason: by commit");
        Check(BuildReason.ChangedFile(commit) == "" && BuildReason.ChangedFile(null) == "", "build reason: no file named");
        Check(BuildReason.ChangedFile("dump/skyline/patches.txt is newer than the game") == "", "build reason: a mod's patch is not the game's code");
        Check(BuildReason.OfUpdate("a\r\nthe game needs a build: runtime/host.c changed since the game was built\r\nb") == "runtime/host.c changed since the game was built",
              "build reason: what an update built for");
        Check(BuildReason.OfUpdate("    nothing that goes into the game changed: no build") == "", "build reason: an update that built nothing");
        Check(BuildReason.OfUpdate("something else") == null && BuildReason.OfUpdate(null) == null, "build reason: not said");
    }

    // ---- the commit the build says it was built from (BuildCommit.cs, tools/build_commit.py), on a made-up build
    static void BuildCommitChecks()
    {
        string root = Path.Combine(Path.GetTempPath(), "os-core-build-commit-" + Guid.NewGuid().ToString("N"));
        string a = new string('a', 40), b = new string('b', 40);
        byte[] Made(string value, int pad) => Encoding.ASCII.GetBytes("MZ" + new string('x', pad) + "SSBU-BUILD-COMMIT:" + value + " tail");
        void Lines(string path, params string[] lines) => File.WriteAllLines(path, lines);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "tools"));
            Directory.CreateDirectory(Path.Combine(root, "build"));
            Lines(Path.Combine(root, "tools", "source_version.txt"), a + " 2026-11-28");
            Check(BuildCommit.Read(root) == null && !BuildCommit.Behind(root, a), "build commit: no program, nothing behind");
            File.WriteAllBytes(BuildCommit.Program(root), Encoding.ASCII.GetBytes("MZ a build of before v0.5.5"));
            Check(BuildCommit.Read(root) == null, "build commit: a program without the marker says none");
            Check(BuildCommit.Behind(root, a) == OperatingSystem.IsWindows(), "build commit: a build of before v0.5.5 is behind (Windows)");
            Check(BuildCommit.Reported(root) == a, "build commit: a report names the sources' then");
            File.WriteAllBytes(BuildCommit.Program(root), Made(new string('?', 40), 5 << 20));   // (past the first 4 MB read)
            Check(BuildCommit.Read(root) == "", "build commit: the marker never written, found through the file");
            Check(!BuildCommit.Behind(root, a), "build commit: never written is not behind (the dates decide)");
            File.WriteAllBytes(BuildCommit.Program(root), Made(b, 100));
            Check(BuildCommit.Read(root) == b, "build commit: read through the file");
            Lines(BuildCommit.RecordFile(root), "# x", "commit " + b, "exe_at " + (2 + 100 + 18));
            Check(BuildCommit.Read(root, scan: false) == b, "build commit: read where the record says");
            Check(BuildCommit.Reported(root) == b, "build commit: a report names the build's");
            Check(BuildCommit.Behind(root, a) == OperatingSystem.IsWindows(), "build commit: another commit than the sources' is behind");
            Check(VersionInfo.Line(root).Contains("BUILD bbbbbbb"), "build commit: shown when it is not the sources': " + VersionInfo.Line(root));
            File.AppendAllLines(BuildCommit.RecordFile(root), new[] { "current " + new string('c', 40) + " " + a });
            Check(!BuildCommit.Behind(root, a), "build commit: current for the sources (an update of the launcher only)");
            Lines(BuildCommit.RecordFile(root), "exe_at 7");   // (wrong: looked for)
            Check(BuildCommit.Read(root) == b && BuildCommit.Read(root, scan: false) == null, "build commit: a wrong record is not trusted");
            File.WriteAllBytes(BuildCommit.Program(root), Made(a, 100));
            Check(!BuildCommit.Behind(root, a) && !VersionInfo.Line(root).Contains("BUILD"), "build commit: the sources' commit");
            Environment.SetEnvironmentVariable(BuildCommit.Variable, "0");
            File.WriteAllBytes(BuildCommit.Program(root), Made(b, 100));
            Lines(BuildCommit.RecordFile(root), "exe_at 120");
            Check(!BuildCommit.Behind(root, a) && BuildCommit.Reported(root) == a && !VersionInfo.Line(root).Contains("BUILD"),
                  "build commit: SSBU_BUILD_COMMIT_CHECK=0, the sources' as before");
        }
        finally
        {
            Environment.SetEnvironmentVariable(BuildCommit.Variable, null);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ---- (0.6.2) Smart App Control, and the first start's moves (InstallGuards.cs)
    static void InstallGuardChecks()
    {
        int sac = unchecked((int)0xC0E90002);
        Check(SmartAppControl.BlockedExit(sac) && !SmartAppControl.BlockedExit(unchecked((int)0xC0000005)) && !SmartAppControl.BlockedExit(null), "sac: the exit code");
        Check(ExitCodeReport.Describe(sac, true) == "exit code 0xC0E90002 (STATUS_SYSTEM_INTEGRITY_POLICY_VIOLATION)" && ExitCodeReport.Abnormal(sac, true), "sac: named and reported");
        Check(ExitCodeReport.Text(sac, true, false, null).Contains("Smart App Control"), "sac: the report says what it is");
        Check(SmartAppControl.Blocked(new System.ComponentModel.Win32Exception(4551)) && !SmartAppControl.Blocked(new System.ComponentModel.Win32Exception(5)), "sac: Win32Exception 4551");
        Check(SmartAppControl.Blocked(new InvalidOperationException("x", new IOException("An Application Control policy has blocked this file."))), "sac: the message, inside");
        Check(SmartAppControl.Mentions("PermissionError: [WinError 4551] An Application Control policy has blocked this file: 'clang-cl.exe'") && !SmartAppControl.Mentions("error 455") && !SmartAppControl.Mentions(null), "sac: in a log");
        Check(SmartAppControl.On(1) && !SmartAppControl.On(0) && !SmartAppControl.On(2) && !SmartAppControl.On(null), "sac: on is 1 only");
        // (0.6.5) an antivirus: Windows' 225 and 226, the file it was about
        Check(Antivirus.Blocked(new System.ComponentModel.Win32Exception(225)) && Antivirus.Blocked(new InvalidOperationException("x", new IOException("y", unchecked((int)0x800700E1)))) && !Antivirus.Blocked(new System.ComponentModel.Win32Exception(5)), "antivirus: 225 and 0x800700E1");
        string[] av = { "the prebuilt runtime of v0.6.4 could not be put in place ([WinError 225] De bewerking is niet voltooid): the runtime is compiled here", "OSError: [WinError 225] De bewerking" };
        Check(av.All(Antivirus.Mentions) && !Antivirus.Mentions("[WinError 2250] x") && !Antivirus.Mentions("perhaps an antivirus. Try again.") && !Antivirus.Mentions(null), "antivirus: in a log");
        Check(Antivirus.File(av) == @"build\ssbu.exe" && Antivirus.File(av[1..]) == Antivirus.SomeFile, "antivirus: the release's program, or a file");
        Check(Antivirus.File(new[] { av[0], @"ERROR: An antivirus blocked deps\llvm\bin\clang-cl.exe (Windows error 225: a virus or unwanted software). Look", "ERROR: An antivirus blocked a file of OpenSmash (the message above names it)." }) == @"deps\llvm\bin\clang-cl.exe", "antivirus: the file named");
        int? state = SmartAppControl.State();
        Check(!OperatingSystem.IsWindows() || state == null || state is 0 or 1 or 2, "sac: the registry read (" + state + ")");

        string root = Path.Combine(Path.GetTempPath(), "os-core-moves-" + Guid.NewGuid().ToString("N"));
        int attempts = InstallFiles.Attempts, wait = InstallFiles.FirstWaitMs;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "x", "a", "b"));
            File.WriteAllText(Path.Combine(root, "x", "a", "b", "f.txt"), "one");
            File.WriteAllText(Path.Combine(root, "x", "a", "g.txt"), "two");
            Check(InstallFiles.Move(Path.Combine(root, "x", "a"), Path.Combine(root, "a")) == "moved" && File.ReadAllText(Path.Combine(root, "a", "b", "f.txt")) == "one", "move: a folder");
            InstallFiles.Attempts = 3; InstallFiles.FirstWaitMs = 10;
            if (OperatingSystem.IsWindows())
            {
                // a file in the folder held open without delete sharing (an antivirus scanning it): the move is refused, the copy works
                Directory.CreateDirectory(Path.Combine(root, "y", "c"));
                File.WriteAllText(Path.Combine(root, "y", "c", "held.txt"), "held");
                string how;
                using (new FileStream(Path.Combine(root, "y", "c", "held.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
                    how = InstallFiles.Move(Path.Combine(root, "y", "c"), Path.Combine(root, "c"));
                Check(how == "copied" && File.ReadAllText(Path.Combine(root, "c", "held.txt")) == "held", "move: refused, then copied (" + how + ")");
                // a file held for a moment: moved on a later try
                File.WriteAllText(Path.Combine(root, "late.txt"), "late");
                var holder = new FileStream(Path.Combine(root, "late.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
                InstallFiles.Attempts = 10; InstallFiles.FirstWaitMs = 100;
                var free = Task.Run(async () => { await Task.Delay(150); holder.Dispose(); });
                how = InstallFiles.Move(Path.Combine(root, "late.txt"), Path.Combine(root, "late2.txt"));
                free.Wait();
                Check(how.StartsWith("moved after") && File.Exists(Path.Combine(root, "late2.txt")), "move: tried again (" + how + ")");
                // over a file that is there (a plugin, SSBU Arena's program), only when asked
                File.WriteAllText(Path.Combine(root, "newer.txt"), "newer");
                using (new FileStream(Path.Combine(root, "newer.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    InstallFiles.Attempts = 2; InstallFiles.FirstWaitMs = 10;
                    bool kept = false; try { InstallFiles.Move(Path.Combine(root, "newer.txt"), Path.Combine(root, "late2.txt")); } catch (IOException) { kept = true; }
                    Check(kept && File.ReadAllText(Path.Combine(root, "late2.txt")) == "late", "move: a file there stays");
                    how = InstallFiles.Move(Path.Combine(root, "newer.txt"), Path.Combine(root, "late2.txt"), overwrite: true);
                }
                Check(how == "copied" && File.ReadAllText(Path.Combine(root, "late2.txt")) == "newer", "move: over it when asked (" + how + ")");
            }
            // (0.6.4) the launcher's own swap (Updater.SwapAsync): the new one in, the old one beside it
            string me = Path.Combine(root, "OpenSmash.exe");
            void Ready() { foreach (var end in new[] { ".old", ".next" }) File.Delete(me + end); File.WriteAllText(me, "old launcher"); File.WriteAllText(me + ".new", "new launcher"); }
            string There() => File.Exists(me) ? File.ReadAllText(me) : "none";
            InstallFiles.Attempts = 10; InstallFiles.FirstWaitMs = 250;
            Ready(); Updater.SwapAsync(me).GetAwaiter().GetResult();
            Check(There() == "new launcher" && File.ReadAllText(me + ".old") == "old launcher" && !File.Exists(me + ".new") && !File.Exists(me + ".next"), "launcher swap: nobody has it open");
            // another error is said at once: nothing to put in its place
            Ready(); File.Delete(me + ".new"); InstallFiles.FirstWaitMs = 60000; Exception stopped = null;
            var at = Updater.SwapAsync(me); bool soon = Task.WaitAny(new[] { at }, 20000) == 0;
            Check(soon && at.Exception?.InnerException is FileNotFoundException && There() == "old launcher", $"launcher swap: another error is not tried again ({at.Exception?.InnerException?.GetType().Name}), the old one is there");
            var watch = new System.Diagnostics.Stopwatch();
            if (OperatingSystem.IsWindows())
                foreach (string which in new[] { "", ".new", ".old" })   // (which one another program reads, letting nobody rename it)
                {
                    FileStream Hold() { if (which == ".old") File.WriteAllText(me + which, "older launcher"); return new FileStream(me + which, FileMode.Open, FileAccess.Read, FileShare.Read); }
                    // for a second: it waits, the old one is there all the while, and then the new one is
                    Ready(); var held = Hold(); InstallFiles.Attempts = 10; InstallFiles.FirstWaitMs = 250;
                    var swap = Updater.SwapAsync(me); bool always = true;
                    for (watch.Restart(); watch.ElapsedMilliseconds < 1000; Thread.Sleep(5)) always &= File.Exists(me) && !swap.IsCompleted;
                    held.Dispose(); swap.GetAwaiter().GetResult();
                    Check(always && There() == "new launcher" && File.ReadAllText(me + ".old") == "old launcher", $"launcher swap: OpenSmash.exe{which} held for a second, the old one there meanwhile, then the new one");
                    // all the time: the old one stays, and the error is said
                    Ready(); InstallFiles.Attempts = 4; InstallFiles.FirstWaitMs = 20; stopped = null;
                    using (Hold())
                        try { Updater.SwapAsync(me).GetAwaiter().GetResult(); } catch (Exception e) { stopped = e; }
                    Check(stopped is IOException { HResult: unchecked((int)0x80070020) } && There() == "old launcher", $"launcher swap: OpenSmash.exe{which} held all the time, the old one stays ({stopped?.Message})");
                }
            if (OperatingSystem.IsWindows())
            {   // the launcher closed while it waits: the old one whole, and nothing done afterwards
                Ready(); InstallFiles.Attempts = 10; InstallFiles.FirstWaitMs = 100;
                using var closed = new CancellationTokenSource();
                Task swap;
                using (new FileStream(me, FileMode.Open, FileAccess.Read, FileShare.Read)) { swap = Updater.SwapAsync(me, closed.Token); closed.Cancel(); }
                bool ended = false; try { swap.GetAwaiter().GetResult(); } catch (OperationCanceledException) { ended = true; }
                Check(ended && There() == "old launcher" && !File.Exists(me + ".old"), "launcher swap: stopped while it waits, the old one is whole");
            }
            Check(InstallFiles.CannotWrite(Path.Combine(root, "new", "deeper")) == null && !Directory.Exists(Path.Combine(root, "new")), "writable: a new folder, nothing left behind");
            Check(Directory.GetFiles(root).All(f => !Path.GetFileName(f).StartsWith(".opensmash-write-test")), "writable: the test file removed");
            if (OperatingSystem.IsWindows())
            {
                // C:\ as Windows has it: folders can be made in it, files cannot
                string Dir(string name, string denied)
                {
                    string at = Path.Combine(root, name); Directory.CreateDirectory(at);
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls", "\"" + at + "\" /deny *S-1-1-0:(" + denied + ")") { UseShellExecute = false, RedirectStandardOutput = true });
                    p.StandardOutput.ReadToEnd(); p.WaitForExit(); return at;
                }
                string drive = Dir("drive", "WD"), closed = Path.GetDirectoryName(Dir(Path.Combine("closed", "OpenSmash"), "WD")), open = Path.Combine(root, "open"), full = Path.Combine(root, "full");
                bool files = true; try { File.WriteAllText(Path.Combine(drive, "x"), "x"); } catch (UnauthorizedAccessException) { files = false; }
                Check(!files && InstallFiles.CannotWrite(Path.Combine(drive, "OpenSmash")) == null && !Directory.EnumerateFileSystemEntries(drive).Any(), "writable: a new folder where only folders can be made, nothing left behind");
                Check(InstallFiles.CannotWrite(drive) != null && InstallFiles.CannotWrite(Path.Combine(closed, "OpenSmash")) != null, "writable: refused where files cannot be made");
                long? Free(string at) => at == full ? 1 : 100_000_000_000;
                Check(InstallFiles.OtherPlace(closed, 12, Free, new[] { closed, "", full, open }) == open, "another place: the first that can be written to and has room");
                Check(InstallFiles.OtherPlace(closed, 12, Free, new[] { closed, full }) == full && InstallFiles.OtherPlace(closed, 12, Free, new[] { closed }) == null, "another place: without room better than none, and none");
                Directory.CreateDirectory(Path.Combine(open, "OpenSmash")); File.WriteAllText(Path.Combine(open, "OpenSmash", "mine.txt"), "x");
                Check(InstallFiles.OtherPlace(closed, 12, Free, new[] { open }) == null, "another place: not one with other files in it");
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                Check(InstallFiles.Protected(Path.Combine(pf, "OpenSmash")) && !InstallFiles.Protected(root), "writable: Program Files is protected");
                string said = InstallFiles.CannotWrite(Path.Combine(pf, "OpenSmash-test-" + Guid.NewGuid().ToString("N")));
                // (not administrator: refused with the sentence; an elevated test run can write there)
                Check(said == null || (said.Contains("Program Files") && said.Contains("Choose a folder of your own")), "writable: Program Files refused plainly: " + said);
            }
        }
        finally
        {
            InstallFiles.Attempts = attempts; InstallFiles.FirstWaitMs = wait;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ---- a crash without a report: one made from the game's exit code (ExitCodeReport.cs, CrashReport.Pending)
    static void ExitCodeChecks()
    {
        Check(ExitCodeReport.On(null) && ExitCodeReport.On("1") && !ExitCodeReport.On("0") && !ExitCodeReport.On(" OFF "), "exit report: on unless 0/off");
        foreach (uint c in new uint[] { 0xC0000409, 0xC0000374, 0xC0000005, 0xC00000FD, 0xE06D7363, 0x80000003, 0x40000015, 0xC0000420, 0xC0000602 })
            Check(ExitCodeReport.Abnormal(unchecked((int)c), true), "exit report: a crash code is reported: " + c.ToString("X8"));
        foreach (int c in new[] { 0, 1, 2, 3, 4, 99, -1, unchecked((int)0xC000013A), 0x40010004 })
            Check(!ExitCodeReport.Abnormal(c, true), "exit report: a normal quit or an end from outside is not: " + c);
        Check(ExitCodeReport.Abnormal(5, true) && ExitCodeReport.Abnormal(6, true) && ExitCodeReport.Abnormal(5, false), "exit report: the runtime's own crash exits (no report file came)");
        Check(ExitCodeReport.Abnormal(139, false) && ExitCodeReport.Abnormal(134, false) && ExitCodeReport.Abnormal(135, false) && !ExitCodeReport.Abnormal(137, false)
              && !ExitCodeReport.Abnormal(143, false) && !ExitCodeReport.Abnormal(0, false) && !ExitCodeReport.Abnormal(1, false) && !ExitCodeReport.Abnormal(138, false),
              "exit report: Linux's crash signals, not SIGKILL/SIGTERM");
        Check(ExitCodeReport.Abnormal(138, false, true) && !ExitCodeReport.Abnormal(135, false, true), "exit report: macOS's SIGBUS is 10");
        Check(ExitCodeReport.Describe(unchecked((int)0xC0000409), true) == "exit code 0xC0000409 (STATUS_STACK_BUFFER_OVERRUN)", "exit report: " + ExitCodeReport.Describe(unchecked((int)0xC0000409), true));
        Check(ExitCodeReport.Describe(unchecked((int)0xC0000374), true) == "exit code 0xC0000374 (STATUS_HEAP_CORRUPTION)", "exit report: heap corruption named");
        Check(ExitCodeReport.Describe(unchecked((int)0xC1234567), true) == "exit code 0xC1234567", "exit report: an unknown code by its number");
        Check(ExitCodeReport.Describe(139, false) == "exit code 139 (signal 11 SIGSEGV)", "exit report: " + ExitCodeReport.Describe(139, false));
        string root = Path.Combine(Path.GetTempPath(), "os-core-exit-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "build"));
            Directory.CreateDirectory(Path.Combine(root, "reports"));
            string log = Path.Combine(root, "build", "play.log");
            var sb = new StringBuilder("[gpu] Vulkan device: Made Up GPU 9000\n");
            for (int i = 0; sb.Length < 64 * 1024; i++) sb.Append("[rb] made-up line ").Append(i).Append('\n');
            sb.Append("[rb] the last made-up line before the end\n");
            File.WriteAllText(log, sb.ToString());
            DateTime started = DateTime.UtcNow.AddSeconds(-5);
            int ff = unchecked((int)0xC0000409);
            var p = CrashReport.Pending(root, started, ff, true, false, null);
            Check(p != null && p.Value.Kind == "crash" && p.Value.File == null && p.Value.ExitCode == ff, "exit report: a fast fail with no report file is sent as a crash");
            Check(CrashReport.Pending(root, started, ff, true, false, "0") == null, "exit report: OPENSMASH_EXIT_REPORT=0, nothing as before");
            Check(CrashReport.Pending(root, started, 0, true, false, null) == null && CrashReport.Pending(root, started, null, true, false, null) == null
                  && CrashReport.Pending(root, started, -1, true, false, null) == null, "exit report: a normal quit, an unknown code, the launcher's kill: nothing");
            string text = CrashReport.Clean(ExitCodeReport.Text(ff, true, false, log), root);
            Check(CrashReport.Title(text, "crash") == "exit code 0xC0000409 (STATUS_STACK_BUFFER_OVERRUN)", "exit report: its title: " + CrashReport.Title(text, "crash"));
            Check(text.Contains("fast fail") && text.EndsWith("[rb] the last made-up line before the end\n") && Encoding.UTF8.GetByteCount(text) < ExitCodeReport.TailBytes + 1024
                  && text.Contains("\n[rb] made-up line ") && !text.Contains("Made Up GPU"), "exit report: the meaning and play.log's last lines, whole, within the cap");
            Check(ExitCodeReport.Text(ff, true, false, Path.Combine(root, "none.log")).Contains("(no play.log)"), "exit report: no log");
            // a report the game wrote comes first: the exit code is not used then
            string crash = Path.Combine(root, "reports", "crash_20261128_120000.txt");
            File.WriteAllText(crash, "\n*** host exception 0xc0000005 during nnMain: reading address 0x20 (made up)\n");
            p = CrashReport.Pending(root, started, 5, true, false, null);
            Check(p != null && p.Value.File == crash && p.Value.Kind == "crash" && p.Value.ExitCode == null, "exit report: the game's own report is sent, not the exit code's");
            File.SetLastWriteTimeUtc(crash, started.AddMinutes(-10));
            Check(CrashReport.Pending(root, started, 5, true, false, null)?.File == null, "exit report: an older report does not count: code 5 with none in this run");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---- "Verify game files" (FileCheck.cs) on a made-up install: whole, then each kind of damage and its repair
    static void FileChecks()
    {
        string root = Path.Combine(Path.GetTempPath(), "os-core-check-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(Path.GetTempPath(), "os-core-game-" + Guid.NewGuid().ToString("N"));
        void Put(string rel, string text = "data") { string f = Path.Combine(root, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)); File.WriteAllText(f, text); }
        try
        {
            Directory.CreateDirectory(outside);
            string xci = Path.Combine(outside, "game.xci");
            File.WriteAllText(xci, "the game's own file");
            Check(FileCheck.Check(root).Any(p => p.Repair == FileRepair.Setup), "file check: an empty folder is sent to the set-up");
            Put("dump/build_folders.txt", "game=" + outside + "\nkeys=k\n");
            foreach (string n in new[] { "main", "main.npdm", "rtld", "sdk", "subsdk0" }) Put("dump/exefs/" + n);
            Put("dump/nro/lua2cpp_mario.nro", "a fighter's module");
            Put("dump/fonts/a.bfttf");
            Put("dump/modules/romfs_patch.bin", "patch data");
            Put("dump/modules/romfs.layers", "layers");
            Put("dump/modules/arcropolis.reloc.bin");
            Put("dump/modules/romfs.cfg", "layered\n" + Path.Combine(root, "dump", "modules", "romfs.layers") + "\n" + xci + "\n" + Path.Combine(root, "dump", "modules", "romfs_patch.bin") + "\n");
            Put("dump/skyline/plugins.txt", "arcropolis\n");
            Put("dump/shadercache/prepared.json", "{\"state\": \"ready\"}\n");
            Put("build/ssbu.exe", "MZ");
            Put("build/ssbu_glslang.dll", "MZ");
            var bad = FileCheck.Check(root);
            Check(bad.Count == 0, "file check: a whole install has no problem: " + FileCheck.Report(bad));
            Check(!FileCheck.HasList(root) && FileCheck.WriteList(root) == 11 && FileCheck.HasList(root), "file check: the list of the installer's files");
            Check(FileCheck.Check(root).Count == 0 && FileCheck.Report(FileCheck.Check(root)).StartsWith("The install is whole"), "file check: whole against its list");
            string before = File.ReadAllText(FileCheck.ListPath(root));
            // a file gone
            File.Delete(Path.Combine(root, "dump", "nro", "lua2cpp_mario.nro"));
            bad = FileCheck.Check(root);
            Check(bad.Count == 2 && bad.All(p => p.Repair == FileRepair.Build) && bad.Any(p => p.Path == "dump/nro/lua2cpp_mario.nro" && !p.Remove), "file check: a fighter's file gone: " + FileCheck.Report(bad));
            Check(FileCheck.Repairs(bad).SequenceEqual(new[] { FileRepair.Build }) && FileCheck.RemoveBroken(root, bad) == 0, "file check: the build step repairs it, nothing to remove");
            Put("dump/nro/lua2cpp_mario.nro", "a fighter's module");
            Check(FileCheck.Check(root).Count == 0, "file check: made again with the same size: whole");
            // (0.6.2, BFDDE6B5) modules bases.txt lists without their file: each said, the build step repairs them
            Put("dump/nro/bases.txt", "lua2cpp_mario 7200000000 7200100000 aa\nlua2cpp_bayonetta 7200100000 7200200000 bb\nsmashline_x 7200200000 7200300000 cc\n");
            bad = FileCheck.Check(root);
            Check(bad.Count == 2 && bad.All(p => p.Repair == FileRepair.Build) && bad.Any(p => p.Area == "Fighters" && p.Path == "dump/nro/lua2cpp_bayonetta.nro")
                  && bad.Any(p => p.Area == "Plugins" && p.Path == "dump/nro/smashline_x.nro") && FileCheck.RemoveBroken(root, bad) == 0, "file check: listed modules without their file: " + FileCheck.Report(bad));
            File.Delete(Path.Combine(root, "dump", "nro", "bases.txt"));
            Check(OpenSmash.Core.Arena.ArenaHandoff.WithFullLogPaths("exit code 1; the last line of build\\bootstrap.log: x. See build\\bootstrap.log.", @"D:\Arena")
                  == @"exit code 1; the last line of D:\Arena\build\bootstrap.log: x. See D:\Arena\build\bootstrap.log." || !OperatingSystem.IsWindows(), "arena: its log paths made absolute");
            Check(OpenSmash.Core.Arena.ArenaHandoff.WithFullLogPaths("see C:\\A\\build\\x.log", @"D:\Arena") == "see C:\\A\\build\\x.log", "arena: an absolute log path stays");
            // a file cut short without being newer than the list: broken, removed before the repair
            string patch = Path.Combine(root, "dump", "modules", "romfs_patch.bin");
            File.WriteAllText(patch, "cut");
            File.SetLastWriteTimeUtc(patch, File.GetLastWriteTimeUtc(FileCheck.ListPath(root)).AddMinutes(-5));
            bad = FileCheck.Check(root);
            Check(bad.Count == 1 && bad[0].Remove && bad[0].Area == "Game data" && bad[0].Repair == FileRepair.Build, "file check: a file of another size: " + FileCheck.Report(bad));
            Check(FileCheck.RemoveBroken(root, bad) == 1 && !File.Exists(patch), "file check: the broken file is removed for the repair");
            Check(FileCheck.Check(root).Count(p => p.Path == "dump/modules/romfs_patch.bin") == 1, "file check: then it is missing, said once");
            // made again by a build (newer than the list, another size): not a problem
            File.WriteAllText(patch, "patch data of a newer build");
            File.SetLastWriteTimeUtc(patch, DateTime.UtcNow.AddMinutes(5));
            Check(FileCheck.Check(root).Count == 0, "file check: a file a later build made again is not a problem");
            // an empty file
            File.WriteAllText(Path.Combine(root, "dump", "fonts", "a.bfttf"), "");
            bad = FileCheck.Check(root);
            Check(bad.Count == 1 && bad[0].Area == "Fonts" && bad[0].Remove, "file check: an empty file: " + FileCheck.Report(bad));
            Put("dump/fonts/a.bfttf");
            // the game's own file moved (data read in place): the set-up, and nothing of the player's is ever removed
            File.Move(xci, xci + ".moved");
            bad = FileCheck.Check(root);
            Check(bad.Count == 1 && bad[0].Repair == FileRepair.Setup && !bad[0].Remove && FileCheck.RemoveBroken(root, bad) == 0, "file check: the game's own file moved: " + FileCheck.Report(bad));
            File.Move(xci + ".moved", xci);
            var fake = new[] { new FileProblem { Area = "x", What = "y", Path = Path.GetRelativePath(root, xci), Repair = FileRepair.Build, Remove = true } };
            Check(FileCheck.RemoveBroken(root, fake) == 0 && File.Exists(xci), "file check: a file outside dump is never removed");
            // blocks an update left unconfirmed: no problem of the check's, told once for each list
            string open = "dump/modules/romfs.unverified.txt";
            Check(UnconfirmedFiles.Count(root) == 0 && !UnconfirmedFiles.SayNow(root) && UnconfirmedFiles.Count(null) == 0 && !UnconfirmedFiles.SayNow(null), "unconfirmed files: none without a list");
            Put(open, "# 16 KB blocks ...\n# 0 blocks, 0 inside files the game loads\n");
            Check(UnconfirmedFiles.Count(root) == 0 && !UnconfirmedFiles.SayNow(root), "unconfirmed files: a list of none");
            Put(open, "# 16 KB blocks ...\n# 2 blocks, 1 inside files the game loads\n613780 0x257650000\n  loaded file data.arc+0x100\n9 0x24000\n  listed no file: padding between files\n");
            Check(UnconfirmedFiles.Count(root) == 2 && FileCheck.Check(root).Count == 0, "unconfirmed files: counted by their lines, and the install is whole");
            Check(UnconfirmedFiles.SayNow(root) && !UnconfirmedFiles.SayNow(root) && UnconfirmedFiles.Count(root) == 2, "unconfirmed files: told once");
            Put(open, "613780 0x257650000\n");
            Check(UnconfirmedFiles.SayNow(root) && !UnconfirmedFiles.SayNow(root), "unconfirmed files: another list is told again");
            File.Delete(Path.Combine(root, open));
            Check(!UnconfirmedFiles.SayNow(root), "unconfirmed files: gone once the data is confirmed");
            // the build, a plugin, the shaders
            File.Delete(Path.Combine(root, "build", "ssbu.exe"));
            bad = FileCheck.Check(root);
            Check(bad.Count == 1 && bad[0].Area == "Build" && bad[0].Repair == FileRepair.Build, "file check: no game program built: " + FileCheck.Report(bad));
            Put("build/ssbu.exe", "MZ");
            File.Delete(Path.Combine(root, "dump", "modules", "arcropolis.reloc.bin"));
            File.Delete(Path.Combine(root, "dump", "shadercache", "prepared.json"));
            bad = FileCheck.Check(root);
            Check(bad.Any(p => p.Repair == FileRepair.Plugins) && bad.Any(p => p.Repair == FileRepair.Shaders), "file check: a plugin not built in, shaders not prepared: " + FileCheck.Report(bad));
            Check(FileCheck.Repairs(bad).SequenceEqual(new[] { FileRepair.Build, FileRepair.Plugins, FileRepair.Shaders }), "file check: the repairs in their order");
            Check(File.ReadAllText(FileCheck.ListPath(root)) == before, "file check: a check writes nothing");
            // a repair's files with the game folder gone: said too
            Directory.Move(outside, outside + "x");
            bad = FileCheck.Check(root);
            Check(bad.Any(p => p.Area == "Set-up" && p.Repair == FileRepair.Setup), "file check: the game folder gone: the repair needs the set-up");
            Directory.Move(outside + "x", outside);
            string was = Environment.GetEnvironmentVariable("OPENSMASH_FILE_CHECK");
            Environment.SetEnvironmentVariable("OPENSMASH_FILE_CHECK", "0");
            Check(!FileCheck.Shown, "file check: OPENSMASH_FILE_CHECK=0 hides the button");
            Environment.SetEnvironmentVariable("OPENSMASH_FILE_CHECK", was);
            Check(FileCheck.Shown || was == "0", "file check: shown by default");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
            try { Directory.Delete(outside, true); } catch (IOException) { }
        }
    }

    // ---- the server region (ServerRegion.cs): the table, the choice, Auto's pick with made-up answer times (no network)
    static async Task Regions(string dir)
    {
        string was = Environment.GetEnvironmentVariable("SSBU_OFFICIAL_LOBBY");
        Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", null);
        var asker = ServerRegion.Asker;
        try
        {
            ServerRegion eu = ServerRegion.ById("eu"), na = ServerRegion.ById("na-east");
            const string naLobby = "na.lobby.opensmashultimate.com:39421";
            Check(ServerRegion.All.Length == 3 && ServerRegion.All[0] == eu && eu.Lobby == OfficialLobby.Default && eu.Label == "EU", "the first region: EU, the official lobby's default");
            Check(na != null && na.Lobby == naLobby && na.Label == "NA East" && na.Host == "na.lobby.opensmashultimate.com" && na.Port == 39421, "NA East and its lobby");
            Check(ServerRegion.All.All(r => OfficialLobby.Valid(r.Lobby) && !System.Net.IPAddress.TryParse(r.Host, out _) && r.Host.Any(char.IsLetter)), "every region's lobby is a name, never an address in numbers");
            Check(ServerRegion.ById("NA-East") == na && ServerRegion.ById(" eu ") == eu && ServerRegion.ById("auto") == null && ServerRegion.ById("na") == null && ServerRegion.ById(null) == null, "a region by its id");
            Check(ServerRegion.OfLobby(naLobby) == na && ServerRegion.OfLobby("NA.lobby.opensmashultimate.com") == na && ServerRegion.OfLobby(OfficialLobby.Host) == eu && ServerRegion.OfLobby("na.lobby.opensmashultimate.com:1") == null
                  && ServerRegion.OfLobby("") == null && ServerRegion.OfLobby("na.lobby.opensmashultimate.com.evil.example:39421") == null, "a region by its lobby");
            // the median of a few answers, and the pick
            Check(ServerRegion.Median(new[] { 30, 10, 20 }) == 20 && ServerRegion.Median(new[] { 40, 10 }) == 25 && ServerRegion.Median(new[] { -1, 12, -1 }) == 12
                  && ServerRegion.Median(new int[0]) == -1 && ServerRegion.Median(new[] { -1, -1 }) == -1, "the median of the answers that came");
            Check(ServerRegion.Pick(new[] { 20, 90 }) == eu && ServerRegion.Pick(new[] { 90, 20 }) == na, "Auto: the lowest time");
            Check(ServerRegion.Pick(new[] { -1, 140 }) == na && ServerRegion.Pick(new[] { 35, -1 }) == eu, "Auto: the only one that answers");
            var sa = ServerRegion.ById("sa");
            Check(sa != null && sa.Lobby == "sa.lobby.opensmashultimate.com:39421" && sa.Label == "South America" && ServerRegion.Pick(new[] { 210, 130, 15 }, eu) == sa
                  && ServerRegion.Pick(new[] { 25, 120, -1 }, sa) == eu && ServerRegion.Pick(new[] { -1, -1, -1 }, sa) == null, "South America: picked when closest, never when it does not answer");
            Check(ServerRegion.Pick(new[] { -1, -1 }) == null && ServerRegion.Pick(new int[0]) == null, "Auto: none answers, no pick");
            Check(ServerRegion.Pick(new[] { 40, 40 }) == eu, "Auto: the same time, the first region");
            Check(ServerRegion.Pick(new[] { 52, 60 }, na) == na && ServerRegion.Pick(new[] { 60, 52 }, eu) == eu, "Auto: the last pick stays when the other is only a little sooner");
            Check(ServerRegion.Pick(new[] { 20, 90 }, na) == eu && ServerRegion.Pick(new[] { 50, 60 }, na) == eu, "Auto: the last pick gives way to one clearly sooner");
            Check(ServerRegion.Pick(new[] { 20, -1 }, na) == eu, "Auto: a last pick that does not answer gives way");
            Check(ServerRegion.ParseKept("na-east 31 1700000000") == (na, 31) && ServerRegion.ParseKept("eu") == (eu, -1) && ServerRegion.ParseKept("mars 5 1").Region == null
                  && ServerRegion.ParseKept("").Region == null && ServerRegion.ParseKept("eu -4 1") == (eu, -1) && ServerRegion.ParseKept(null).Region == null, "Auto's kept pick, read");

            // an install: no file is Auto, and Auto with nothing measured is the first region
            string root = Path.Combine(dir, "regions");
            Directory.CreateDirectory(Path.Combine(root, "config"));
            string setting = Path.Combine(root, "config", "server_region.txt"), kept = Path.Combine(root, "config", "server_region_auto.txt");
            Check(ServerRegion.Setting(root) == "auto" && ServerRegion.Setting(null) == "auto" && ServerRegion.Current(root) == eu && OfficialLobby.Current(root) == OfficialLobby.Default, "no file: Auto, and Europe until something is measured");
            Check(ServerRegion.Shown(root) == "Auto" && ServerRegion.AutoPick(root).Region == null, "Auto, not measured: shown as Auto");
            // Auto measured with made-up times: North America sooner
            int asked = 0;
            ServerRegion.Asker = (r, n) => { System.Threading.Interlocked.Increment(ref asked); return r == na ? new[] { 21, 25, 23 } : r == eu ? new[] { 95, 90, 99 } : new int[0]; };   // (South America: no answer)
            var got = await ServerRegion.Measure(root);
            Check(got == (na, 23) && asked == 3, "Auto measured: NA East, the median of its answers");
            Check(File.ReadAllText(kept).StartsWith("na-east 23 ") && ServerRegion.Kept(root) == (na, 23), "Auto's pick kept for the game (config/server_region_auto.txt)");
            Check(OfficialLobby.Current(root) == naLobby && ServerRegion.Current(root) == na && ServerRegion.Shown(root) == "Auto (NA East, 23 ms)", "Auto: the lobby is the pick's, shown with its ping");
            Check(OfficialLobby.Page("/status.json", root) == "http://" + naLobby + "/status.json", "the players online and the leaderboard are that region's");
            Check(OfficialLobby.All(root).SequenceEqual(new[] { naLobby, OfficialLobby.Default, "sa.lobby.opensmashultimate.com:39421" }), "every official lobby, the one played on first");
            // a little sooner in Europe now: it stays; clearly sooner: it moves
            ServerRegion.Asker = (r, n) => r == na ? new[] { 60 } : new[] { 55 };
            Check(await ServerRegion.Measure(root) == (na, 60), "measured again, Europe a little sooner: the pick stays");
            ServerRegion.Asker = (r, n) => r == na ? new[] { 120, 130 } : new[] { 30, 34 };
            Check(await ServerRegion.Measure(root) == (eu, 32) && OfficialLobby.Current(root) == OfficialLobby.Default, "measured again, Europe clearly sooner: Europe");
            // no lobby answers: the pick kept before stays, nothing is written over it
            ServerRegion.Asker = (r, n) => new int[0];
            Check(await ServerRegion.Measure(root) == ((ServerRegion)null, -1) && ServerRegion.Kept(root) == (eu, 32), "no lobby answers: the pick kept before stays");
            ServerRegion.Asker = (r, n) => r == eu ? throw new InvalidOperationException("no network") : new[] { 140 };
            Check(await ServerRegion.Measure(root) == (na, 140), "a region that cannot be asked counts as no answer");
            // a lobby that never answers is not waited for past the limit
            ServerRegion.Asker = (r, n) => { if (r == eu) System.Threading.Thread.Sleep(3000); return new[] { 50 }; };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int[] ms = await ServerRegion.MeasureAll(200);
            Check(ms.SequenceEqual(new[] { -1, 50, 50 }) && clock.ElapsedMilliseconds < 2000, "a slow lobby is not waited for: " + clock.ElapsedMilliseconds + " ms");
            // nothing kept and no install: this process remembers what it measured
            string none = Path.Combine(dir, "no-install");
            ServerRegion.Asker = (r, n) => r == na ? new[] { 20 } : new[] { 90 };
            Check(await ServerRegion.Measure(none) == (na, 20) && !Directory.Exists(none) && OfficialLobby.Current(none) == naLobby, "no install folder: the pick is remembered, no folder made");

            // the region chosen: that one, whatever Auto measured
            ServerRegion.SetSetting(root, "eu");
            Check(File.ReadAllText(setting).Trim() == "eu" && ServerRegion.Setting(root) == "eu" && OfficialLobby.Current(root) == OfficialLobby.Default && ServerRegion.Shown(root) == "EU", "EU chosen");
            File.WriteAllText(setting, "# the server region\nNA-East   # mine\n");
            Check(ServerRegion.Setting(root) == "na-east" && OfficialLobby.Current(root) == naLobby && ServerRegion.Shown(root) == "NA East", "NA East chosen (as the game reads the file)");
            ServerRegion.SetSetting(root, "auto");
            Check(File.ReadAllText(setting).Replace("\r", "") == "# the server region\nauto\n" && ServerRegion.Setting(root) == "auto", "back to Auto: the file's comment kept");
            ServerRegion.SetSetting(root, "moon");
            Check(ServerRegion.Setting(root) == "auto", "a region that is none is Auto");
            File.WriteAllText(setting, "moon\n");
            Check(ServerRegion.Setting(root) == "auto" && ServerRegion.Current(root) == na, "a file that names no region: Auto (the kept pick)");

            // an override is that server: no regions, nothing of Auto
            File.WriteAllText(setting, "na-east\n");
            File.WriteAllText(Path.Combine(root, "config", "official_lobby.txt"), "lobby.example:1\n");
            Check(OfficialLobby.Override(root) == "lobby.example:1" && OfficialLobby.Current(root) == "lobby.example:1" && ServerRegion.Current(root) == null && ServerRegion.Shown(root) == "lobby.example:1", "the release's lobby wins over the region chosen");
            Check(OfficialLobby.All(root).SequenceEqual(new[] { "lobby.example:1" }), "an override: that server alone");
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", naLobby);
            Check(OfficialLobby.Current(root) == naLobby && ServerRegion.Current(root) == null, "SSBU_OFFICIAL_LOBBY first, a region's lobby too: that server, no Auto");
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", null);
            File.Delete(Path.Combine(root, "config", "official_lobby.txt"));
            Check(OfficialLobby.Override(root) == null && OfficialLobby.Override() == null && OfficialLobby.Current(root) == naLobby, "no override: the regions decide");
            // any region's lobby in online_server.txt means the official lobby
            Check(OfficialLobby.Means(naLobby) && OfficialLobby.Means("na.lobby.opensmashultimate.com") && !OfficialLobby.Means("na.lobby.opensmashultimate.com.evil.example:39421"), "a region's lobby means the official lobby");
        }
        finally
        {
            ServerRegion.Asker = asker;
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", was);
        }
    }

    static async Task<int> Main(string[] args)
    {
        if (ArenaChecks.Fake(args) is int fakeArena) return fakeArena;   // (this program standing in for SSBU-Arena.exe: ArenaChecks.cs)
        if (GameLogChecks.Fake(args) is int fakeGame) return fakeGame;   // (this program standing in for the game: GameLogChecks.cs)
        GameLogChecks.Run(Check);   // (0.6.4: play.log on a slow disk, GameLogChecks.cs)
        if (args.Length == 2 && args[0] == "--replay") { ReplayChecks.Small(args[1]); return 0; }   // (writes the match arena/replay5.ssbv is made from)
        await SetupReportChecks.Run(Check);   // (v0.5.5: SetupReportChecks.cs)
        await BetaChecks.Run(Check);   // (0.6.4: a pre-release's own data, BetaChecks.cs)
        await ArenaChecks.Run(Check);   // (SSBU Arena for the Ranked card: ArenaChecks.cs)
        ReplayChecks.Run(Check);   // (the matches SSBU Arena recorded: ReplayChecks.cs)
        ModelChecks.Run(Check);   // (their models: ModelChecks.cs)
        LaunchPresetChecks.Run(Check);   // (the player's own mods around a preset: LaunchPresetChecks.cs)
        StoppedModJobChecks.Run(Check);   // ("Close anyway" while a mod installs: StoppedModJobChecks.cs)
        // ---- versions
        Check(SemVer.Parse("0.5.0") > SemVer.Parse("0.5.0-rc.2"), "release newer than its rc");
        Check(SemVer.Parse("0.5.0-rc.10") > SemVer.Parse("0.5.0-rc.2"), "numeric pre-release parts");
        Check(SemVer.Parse("v0.5.0") > SemVer.Parse("0.3.0-alpha.3"), "0.5.0 newer than the alphas");
        Check(SemVer.Parse("0.5.1") > SemVer.Parse("0.5.0"), "patch");
        Check(SemVer.Parse("0.5.0.0").ToString() == "0.5.0", "assembly version form");
        Check(!SemVer.TryParse("main", out _), "a branch is no version");
        Check(Updater.Current.ToString() == "0.5.0-test", "Current from the informational version: " + Updater.Current);
        {   // the versions the launchers and the game's Esc menu show (VersionInfo)
            string vr = Path.Combine(Path.GetTempPath(), "os-core-version-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(vr, "tools"));
            Check(VersionInfo.Line(vr) == "LAUNCHER 0.5.0-test", "versions unknown: left out: " + VersionInfo.Line(vr));
            File.WriteAllText(Path.Combine(vr, "tools", "source_version.txt"), "$Format:%H %cs$\n");
            Directory.CreateDirectory(Path.Combine(vr, ".git", "refs", "heads"));
            File.WriteAllText(Path.Combine(vr, ".git", "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(vr, ".git", "refs", "heads", "main"), "ABCDEF0123456789abcdef0123456789abcdef01\n");
            Check(VersionInfo.Source(vr) == "abcdef0 (git, main)", "a git checkout's branch head: " + VersionInfo.Source(vr));
            File.WriteAllText(Path.Combine(vr, "tools", "source_version.txt"), "f3a7466e0123456789abcdef0123456789abcdef 2026-11-24\n");
            File.WriteAllText(Path.Combine(vr, "version.txt"), "13.0.5\n# game version\n");
            Check(VersionInfo.Line(vr) == "LAUNCHER 0.5.0-test   ·   RECOMP f3a7466 2026-11-24   ·   GAME 13.0.5", "versions: " + VersionInfo.Line(vr));
            Directory.Delete(vr, true);
        }

        // ---- a release in a folder (OPENSMASH_RELEASE_DIR)
        string dir = Path.Combine(Path.GetTempPath(), "opensmash-core-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            byte[] exe = Encoding.ASCII.GetBytes("not really a launcher");
            File.WriteAllBytes(Path.Combine(dir, "OpenSmash.exe"), exe);
            string commit = new string('a', 40);
            string manifest = "{\"schema\":1,\"version\":\"0.5.0\",\"commit\":\"" + commit + "\",\"channel\":\"stable\",\"lobby\":\"lobby.example:1\",\"min_client_level\":1," +
                              "\"launcher\":{\"" + Releases.Platform + "\":{\"file\":\"OpenSmash.exe\",\"sha256\":\"" + Releases.Sha256(exe) + "\"}," +
                              "\"evil\":{\"file\":\"../x.exe\",\"sha256\":\"00\"}}}";
            File.WriteAllText(Path.Combine(dir, Releases.ManifestName), manifest);
            Environment.SetEnvironmentVariable("OPENSMASH_RELEASE_DIR", dir);
            var r = await Releases.LatestAsync("stable");
            Check(r != null && r.Version.ToString() == "0.5.0" && r.Commit == commit && r.Lobby == "lobby.example:1" && r.MinClientLevel == 1, "manifest read");
            Check(r != null && !r.Launcher.ContainsKey("evil"), "a file with a path is not listed");
            Check(Updater.LauncherOutdated(r), "0.5.0 is newer than 0.5.0-test");
            byte[] got = await Releases.DownloadCheckedAsync(r.Launcher[Releases.Platform]);
            Check(got.SequenceEqual(exe), "checked download");
            r.Launcher[Releases.Platform].Sha256 = new string('0', 64);
            bool refused = false;
            try { await Releases.DownloadCheckedAsync(r.Launcher[Releases.Platform]); } catch (InvalidDataException) { refused = true; }
            Check(refused, "a wrong SHA-256 is refused");
            Environment.SetEnvironmentVariable("OPENSMASH_RELEASE_DIR", null);

            // ---- (0.6.0) game_build, and github.com's releases/latest page when the API does not answer
            await GitHubFallbackChecks(exe);
            await PreReleaseChecks();

            // ---- installed commit, channel, game outdated
            string root = Path.Combine(dir, "install");
            Directory.CreateDirectory(Path.Combine(root, "tools"));
            File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), commit + " 2026-11-16\n");
            Check(Updater.InstalledCommit(root) == commit, "installed commit");
            Check(!Updater.GameOutdated(r, root), "same commit: up to date");
            File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), new string('b', 40) + "\n");
            Check(Updater.GameOutdated(r, root), "another commit: outdated");
            // (0.6.0) never back to an older version (the release 0.5.0)
            Check(!Updater.GameOutdated(r, root, SemVer.Parse("0.6.0")) && Updater.NewerThanRelease(r, root, SemVer.Parse("0.6.0")),
                  "a launcher newer than the release: no update back to it");
            Check(Updater.GameOutdated(r, root, SemVer.Parse("0.5.0")) && !Updater.NewerThanRelease(r, root, SemVer.Parse("0.5.0")),
                  "the release's own version on another commit: outdated, as before");
            Check(Updater.GameOutdated(r, root, SemVer.Parse("0.4.9")), "an older launcher: outdated");
            Check(!Updater.NewerThanRelease(r, root, new SemVer()), "a local build (0.0.0): goes by the commit");
            Updater.SetChannel(root, "testing");
            Check(Updater.GameOutdated(r, root, SemVer.Parse("0.6.0")), "testing channel: by the commit, as before");
            Updater.SetChannel(root, "stable");
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Check(!Updater.GameOutdated(r, root), "a git checkout is never changed");
            Check(Updater.Channel(root, SemVer.Parse("0.6.3")) == "stable", "stable by default");
            Updater.SetChannel(root, "testing");
            Check(Updater.Channel(root) == "testing", "testing kept");
            Updater.WriteLobby(r, root);
            Check(File.ReadAllText(Path.Combine(root, "config", "official_lobby.txt")).Trim() == "lobby.example:1", "official lobby written");
            // ---- the official lobby: a DNS name, the release's or the variable's when there is one
            string was = Environment.GetEnvironmentVariable("SSBU_OFFICIAL_LOBBY");
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", null);
            Check(OfficialLobby.Default == "eu.lobby.opensmashultimate.com:39421" && OfficialLobby.Default == OfficialLobby.Host + ":" + OfficialLobby.Port, "official lobby: its name and port");
            Check(!System.Net.IPAddress.TryParse(OfficialLobby.Host, out _) && OfficialLobby.Host.Any(char.IsLetter), "official lobby: a name, never an address in numbers");
            Check(OfficialLobby.Current() == OfficialLobby.Default && OfficialLobby.Current(Path.Combine(dir, "none")) == OfficialLobby.Default, "no install, no file: the built-in name");
            Check(OfficialLobby.Current(root) == "lobby.example:1", "the release's lobby (config/official_lobby.txt)");
            Check(OfficialLobby.Page("/status.json", root) == "http://lobby.example:1/status.json" && OfficialLobby.Page("/leaderboard.json") == "http://eu.lobby.opensmashultimate.com:39421/leaderboard.json", "the lobby's read-only pages");
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", "other.example:39421");
            Check(OfficialLobby.Current(root) == "other.example:39421", "SSBU_OFFICIAL_LOBBY first");
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", "http://x/ y");
            Check(OfficialLobby.Current(root) == "lobby.example:1", "a variable that is not host:port is not used");
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", was);
            foreach (string bad in new[] { "", "host", "host:0", "host:70000", "host:39421/x", "user@host:1", "a b:1", ":39421", "host:39421:2x" })
                Check(!OfficialLobby.Valid(bad), "not a lobby: '" + bad + "'");
            foreach (string h in new[] { "auto", "na", "eu", "AUTO", OfficialLobby.Default, OfficialLobby.Host, "opensmash-lobby.duckdns.org:39421", "smash.recomps.wtf:39421", "smash.recomps.wtf" })
                Check(OfficialLobby.Means(h), "means the official lobby: " + h);
            foreach (string h in new[] { "", "off", "lan", "my.host:39420", "eu.lobby.opensmashultimate.com.evil.example:39421" })
                Check(!OfficialLobby.Means(h), "does not mean the official lobby: '" + h + "'");
            Check(OfficialLobby.Means("lobby.example:1", root) && !OfficialLobby.Means("lobby.example:1"), "the install's own official lobby means it");
            await Regions(dir);

            // ---- unpacking a source archive
            string unpack = Path.Combine(dir, "unpack");
            Updater.Unpack(Zip(("top/tools/a.txt", "a"), ("top/b.txt", "b")), unpack);
            Check(File.ReadAllText(Path.Combine(unpack, "tools", "a.txt")) == "a" && File.Exists(Path.Combine(unpack, "b.txt")), "archive unpacked without its top folder");
            bool unsafeRefused = false;
            try { Updater.Unpack(Zip(("top/../../evil.txt", "x")), unpack); } catch (InvalidDataException) { unsafeRefused = true; }
            Check(unsafeRefused && !File.Exists(Path.Combine(dir, "evil.txt")), "zip-slip refused");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        // ---- sign-in
        string ch = Account.Challenge("dBjftJeZ4CVP-mJ92K9pX6ZBoE48s6RA5i7Bvy9Xs4A");
        Check(ch == "71DBvQQZsrGoFaRh-1d6l-Zc6xECrtY4zrnhY0seOVU" && ch.Length == 43, "PKCE S256: base64url of SHA-256, no padding (" + ch + ")");
        var cb = Account.Callback.Parse("GET /callback/abc?code=xyz HTTP/1.1", "abc");
        Check(cb.Code == "xyz" && cb.RefreshToken == null, "PKCE callback");
        cb = Account.Callback.Parse("GET /callback?state=abc&refresh_token=r%2B1 HTTP/1.1", "abc");
        Check(cb.RefreshToken == "r+1" && cb.Code == null, "sign-in page callback");
        Check(Account.Callback.Parse("GET /callback/zzz?code=xyz HTTP/1.1", "abc").Code == null, "wrong state ignored");
        Check(Account.Callback.Parse("GET /callback?state=abc&code=xyz HTTP/1.1", "abc").Code == null, "a code needs the path state");
        Check(Account.Callback.Parse("GET /favicon.ico HTTP/1.1", "abc").Code == null, "stray request ignored");
        Check(Account.Callback.Parse("GET /callback/abc?error=access_denied&error_description=The+user+said+no HTTP/1.1", "abc").Error == "The user said no", "error shown");
        await OneRenewal();
        var svc = AccountService.Load(null);
        Check(svc.Configured, "the repository's build has the accounts service (every launcher built from source can sign in)");
        // the sign-in page: OpenSmash's accounts site by default, whose /launcher page answers /callback?state=..&refresh_token=..
        if (!svc.Configured && Environment.GetEnvironmentVariable("OPENSMASH_SIGNIN_PAGE") == null)      // (the repository build: a release may name its own pages)
        {
            Check(svc.SignInPage == "https://account.opensmashultimate.com/launcher" && AccountService.DefaultSignInPage == svc.SignInPage, "default sign-in page: the accounts site (" + svc.SignInPage + ")");
            Check(svc.AccountPage == "https://account.opensmashultimate.com/account", "default account page");
            string sroot = Path.Combine(Path.GetTempPath(), "opensmash-svc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(sroot, "config"));
            string sfile = Path.Combine(sroot, "config", "account_service.json");
            try
            {
                File.WriteAllText(sfile, "{\"sign_in_page\":\"direct\"}");
                Check(AccountService.Load(sroot).SignInPage == null, "\"direct\": no sign-in page, Discord straight from Supabase (PKCE)");
                File.WriteAllText(sfile, "{\"url\":\"https://example.supabase.co\",\"publishable_key\":\"k\"}");
                var own = AccountService.Load(sroot);
                Check(own.Configured && own.SignInPage == null && own.AccountPage == null, "a service of one's own has no accounts site unless it names one");
                File.WriteAllText(sfile, "{\"url\":\"https://example.supabase.co\",\"publishable_key\":\"k\",\"sign_in_page\":\"https://example.org/launcher\"}");
                Check(AccountService.Load(sroot).SignInPage == "https://example.org/launcher", "a service's own sign-in page");
                File.WriteAllText(sfile, "{\"sign_in_page\":\"http://example.org/launcher\"}");
                Check(AccountService.Load(sroot).SignInPage == AccountService.DefaultSignInPage, "a sign-in page must be https: an http one is not used");
                File.WriteAllText(sfile, "{\"sign_in_page\":\"http://127.0.0.1:3012/launcher\"}");
                Check(AccountService.Load(sroot).SignInPage == "http://127.0.0.1:3012/launcher", "a sign-in page on this PC (tests)");
            }
            finally { try { Directory.Delete(sroot, true); } catch { } }
        }

        // ---- online pass, reports
        Check(OnlinePass.Expiry("00000000-0000-4000-8000-000000000001|Alice|1800000000." + new string('f', 64)) == 1800000000, "ticket expiry");
        Check(OnlinePass.Expiry("u|n|1800000000|1700000000." + new string('f', 64)) == 1800000000, "ticket v2 expiry");
        Check(OnlinePass.Expiry("garbage") == 0, "not a ticket");
        Check(OnlinePass.Expiry("u|n|1800000000|1700000000|d=1001." + new string('f', 64)) == 1800000000, "ticket with a Discord id: expiry");

        // ---- the leaderboard by the lobby ticket (LobbyBoard.cs; tools/nex/board.py's /gsp/me)
        var bme = LobbyBoard.ParseMe("{\"id\":\"abc\",\"rank\":3,\"ranked\":9,\"name\":\"Ann\",\"fighters\":[{\"fighter\":1,\"gsp\":900,\"rank\":4}," +
                                     "{\"fighter\":43,\"gsp\":1500,\"rank\":2},{\"fighter\":\"x\",\"gsp\":1}],\"where\":null}");
        Check(bme != null && bme.Id == "abc" && bme.Rank == 3 && bme.Ranked == 9 && bme.Name == "Ann" && bme.Fighters.Count == 2 &&
              bme.Fighters[0].Fighter == 43 && bme.Fighters[0].Rank == 2, "board: /gsp/me read, highest GSP first");
        Check(LobbyBoard.ParseMe("[1]") == null && LobbyBoard.ParseMe("not json") == null, "board: not an answer");
        var other = LobbyBoard.ParseMe("{\"id\":\"zzz\",\"rank\":1,\"fighters\":[{\"fighter\":1,\"gsp\":1200,\"rank\":1},{\"fighter\":7,\"gsp\":100}]}");
        var merged = LobbyBoard.Merge(new[] { bme, null, other });
        Check(merged.Id == "abc" && merged.Rank == 3 && merged.Fighters.Count == 3 && merged.Fighters[0].Fighter == 43 &&
              merged.Fighters.First(f => f.Fighter == 1).Gsp == 1200 && merged.Fighters.First(f => f.Fighter == 1).Rank == 1,
              "board: lobbies merged, the first one's row and place, each fighter's best");
        Check(await LobbyBoard.MeAsync(new System.Net.Http.HttpClient(), new[] { "127.0.0.1:1" }, "", default) == null, "board: no ticket, nothing asked");
        Check(bme.Shown && LobbyBoard.ParseMe("{\"id\":\"a\",\"show\":false,\"fighters\":[]}")!.Shown == false &&
              LobbyBoard.Merge(new[] { LobbyBoard.ParseMe("{\"show\":false}") }).Shown == false, "board: the shown choice read (none said: shown)");
        {
            // (the show/hide choice: POST /gsp/profile with the ticket header only, a name to show, "" to hide)
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int lport = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var seen = new List<string>();
            var serve = Task.Run(async () =>
            {
                for (int i = 0; i < 2; i++)
                {
                    using var c = await listener.AcceptTcpClientAsync();
                    using var st = c.GetStream();
                    var buf = new byte[8192]; int n = 0, got;
                    string text = "";
                    while ((got = await st.ReadAsync(buf.AsMemory(n, buf.Length - n))) > 0)
                    {
                        n += got; text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
                        int he = text.IndexOf("\r\n\r\n");
                        var m = System.Text.RegularExpressions.Regex.Match(text, @"Content-Length: (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (he >= 0 && m.Success && n >= he + 4 + int.Parse(m.Groups[1].Value)) break;
                    }
                    lock (seen) seen.Add(text);
                    byte[] ok = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}");
                    await st.WriteAsync(ok);
                }
            });
            using var hc = new System.Net.Http.HttpClient();
            int took = await LobbyBoard.SetShownAsync(hc, new[] { "127.0.0.1:" + lport }, "u|n|1800000000." + new string('f', 64), false, default);
            int took2 = await LobbyBoard.SetShownAsync(hc, new[] { "127.0.0.1:" + lport }, "u|n|1800000000." + new string('f', 64), true, default);
            await serve; listener.Stop();
            Check(took == 1 && took2 == 1 && seen.Count == 2 && seen[0].StartsWith("POST /gsp/profile ") &&
                  seen[0].Contains("X-OpenSmash-Ticket: u|n|1800000000.") && seen[0].Contains("\"name\":\"\"") &&
                  !seen[0].Contains("X-OpenSmash-Player") && !seen[1].Contains("\"name\":\"\""),
                  "board: show/hide sent with the ticket alone (\"\" hides, a name shows)");
            Check(await LobbyBoard.SetShownAsync(hc, new[] { "127.0.0.1:1" }, "", true, default) == 0, "board: no ticket, no show/hide sent");
        }
        // ---- mastery points (Mastery.cs; the lobby's /mastery/me and /mastery.json): regions summed, the largest veteran
        {
            var eu = Mastery.ParseMe("{\"region\":\"eu\",\"total\":2300,\"fighters\":[{\"fighter\":\"mario\",\"points\":300,\"veteran\":1000,\"games\":4,\"wins\":3}," +
                                     "{\"fighter\":\"ui_chara_pzenigame\",\"points\":1000,\"veteran\":0,\"games\":9,\"wins\":2},{\"fighter\":\"bad key!\",\"points\":5},{\"fighter\":7}]}");
            var na = Mastery.ParseMe("{\"region\":\"na-east\",\"fighters\":[{\"fighter\":\"mario\",\"points\":200,\"veteran\":1000,\"games\":2,\"wins\":1}," +
                                     "{\"fighter\":\"miigunner\",\"points\":50,\"veteran\":0,\"games\":1,\"wins\":0}]}");
            Check(eu != null && eu.Fighters.Count == 2 && eu.Fighters[0].Fighter == "mario" && eu.Fighters[0].Total == 1300 &&
                  eu.Fighters[1].Fighter == "pzenigame", "mastery: /mastery/me read (bad keys skipped, ui_chara_ cut)");
            var sum = Mastery.Merge(new[] { eu, null, na });
            var mario = sum.Fighters.First(f => f.Fighter == "mario");
            Check(sum.Regions == 2 && mario.Points == 500 && mario.Veteran == 1000 && mario.Total == 1500 && mario.Games == 6 && mario.Wins == 4 &&
                  sum.Fighters[0].Fighter == "mario" && sum.Total == 1500 + 1000 + 50, "mastery: regions summed, veteran the largest (not summed)");
            Check(Mastery.ParseMe("{\"region\":\"eu\"}") == null && Mastery.ParseMe("[]") == null && Mastery.ParseMe("<html>") == null, "mastery: not an answer");
            Check(Mastery.FighterName("pzenigame") == "Squirtle" && Mastery.FighterName("miiswordsman") == "Mii Swordfighter" &&
                  Mastery.FighterName("newcomer_x") == "Newcomer x", "mastery: fighter keys' names");
            var b1 = Mastery.ParseBoard("{\"region\":\"eu\",\"total\":[{\"id\":\"a1\",\"name\":\"Ann\",\"points\":900,\"veteran\":1000},{\"id\":\"b2\",\"name\":\"\",\"points\":1500,\"veteran\":0}]}");
            var b2 = Mastery.ParseBoard("{\"region\":\"na-east\",\"total\":[{\"id\":\"b2\",\"points\":700,\"veteran\":1000},{\"id\":\"\",\"points\":9}]}");
            var top = Mastery.MergeBoard(new[] { b1, null, b2 }, 5);
            Check(top.Count == 2 && top[0].Id == "b2" && top[0].Total == 3200 && top[1].Total == 1900 && Mastery.Who(top[0]) == "Player" && Mastery.Who(top[1]) == "Ann",
                  "mastery: top lists merged by id");
            Check(await Mastery.MeAsync(new System.Net.Http.HttpClient(), new[] { "127.0.0.1:1" }, "", default) == null, "mastery: no ticket, nothing asked");

            // two lobbies answer, an older one says 404: summed, the ticket header sent
            var lobbyAnswers = new Dictionary<string, string>
            {
                ["A /mastery/me"] = "{\"region\":\"eu\",\"fighters\":[{\"fighter\":\"fox\",\"points\":120,\"veteran\":1000,\"games\":1,\"wins\":1}]}",
                ["B /mastery/me"] = "{\"region\":\"na-east\",\"fighters\":[{\"fighter\":\"fox\",\"points\":80,\"veteran\":1000,\"games\":1,\"wins\":0}]}",
                ["A /mastery.json"] = "{\"total\":[{\"id\":\"x\",\"name\":\"Xia\",\"points\":5,\"veteran\":0}]}",
            };
            var seenM = new List<string>();
            async Task<(System.Net.Sockets.TcpListener L, int Port, Task Run)> Lobby(string tag, int requests)
            {
                var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                l.Start();
                int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
                var run = Task.Run(async () =>
                {
                    for (int i = 0; i < requests; i++)
                    {
                        using var cl = await l.AcceptTcpClientAsync();
                        using var st = cl.GetStream();
                        var buf = new byte[8192]; int n = 0, got; string text = "";
                        while ((got = await st.ReadAsync(buf.AsMemory(n, buf.Length - n))) > 0) { n += got; text = System.Text.Encoding.UTF8.GetString(buf, 0, n); if (text.Contains("\r\n\r\n")) break; }
                        lock (seenM) seenM.Add(tag + " " + text);
                        string path = text.Split(' ').ElementAtOrDefault(1) ?? "";
                        byte[] body = lobbyAnswers.TryGetValue(tag + " " + path, out var ans) ? System.Text.Encoding.UTF8.GetBytes(ans) : System.Text.Encoding.UTF8.GetBytes("{\"error\":\"not found\"}");
                        string status = ans != null ? "200 OK" : "404 Not Found";
                        await st.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                        await st.WriteAsync(body);
                    }
                });
                await Task.Yield();
                return (l, port, run);
            }
            var la = await Lobby("A", 2); var lb = await Lobby("B", 2); var lc = await Lobby("C", 2);
            using var mh = new System.Net.Http.HttpClient();
            string[] three = { "127.0.0.1:" + la.Port, "127.0.0.1:" + lb.Port, "127.0.0.1:" + lc.Port };
            var mm = await Mastery.MeAsync(mh, three, "u|n|1800000000." + new string('f', 64), default);
            var mt = await Mastery.BoardAsync(mh, three, default, 5);
            await Task.WhenAll(la.Run, lb.Run, lc.Run); la.L.Stop(); lb.L.Stop(); lc.L.Stop();
            Check(mm != null && mm.Regions == 2 && mm.Fighters.Count == 1 && mm.Fighters[0].Total == 1200 && mm.Games == 2 && mm.Wins == 1,
                  "mastery: /mastery/me of two lobbies summed, the older one's 404 ignored");
            Check(seenM.Where(t => t.Contains("GET /mastery/me ")).All(t => t.Contains("X-OpenSmash-Ticket: u|n|1800000000.")) &&
                  seenM.Where(t => t.Contains("GET /mastery.json ")).All(t => !t.Contains("X-OpenSmash-Ticket")), "mastery: the ticket on /mastery/me only");
            Check(mt != null && mt.Count == 1 && mt[0].Name == "Xia", "mastery: the top list from the lobby that has one");
            var none = await Lobby("C", 1);
            Check(await Mastery.MeAsync(mh, new[] { "127.0.0.1:" + none.Port }, "t|n|1800000000." + new string('f', 64), default) == null, "mastery: only older lobbies: null (not available)");
            await none.Run; none.L.Stop();

            // ---- the accounts service is the source (my_opensmash_mastery, my_opensmash_mastery_rank, opensmash_mastery_board);
            // the lobbies are the fallback when it fails. Against tools/dev/fake_accounts.py (no real service).
            var sm = Mastery.ParseServiceMe("[{\"fighter\":\"mario\",\"points\":300,\"veteran\":1000,\"total\":1450,\"games\":4,\"wins\":3,\"points_opensmash\":300,\"points_arena\":150}," +
                                            "{\"fighter\":\"bad key!\",\"points\":5},{\"fighter\":\"ike\",\"points\":0,\"veteran\":0,\"total\":0,\"games\":0}]");
            Check(sm != null && sm.FromService && sm.Fighters.Count == 1 && sm.Fighters[0].Total == 1450 && sm.Total == 1450,
                  "mastery service: my_opensmash_mastery read (its own total kept, bad keys and empty rows skipped)");
            Check(Mastery.ParseServiceMe("{\"error\":1}") == null && Mastery.ParseServiceMe("[]")?.Fighters.Count == 0, "mastery service: not an answer / no points yet");
            var sr = Mastery.ParseServiceRank("[{\"pos\":12,\"id\":\"x\",\"total\":900,\"total_count\":340,\"main_fighter\":\"fox\"}]");
            Check(sr != null && sr.Pos == 12 && sr.TotalCount == 340 && Mastery.Place(sr) == "#12" && Mastery.ParseServiceRank("[]") == null &&
                  Mastery.ParseServiceRank("[{\"pos\":null}]") == null && Mastery.Place(null) == "", "mastery service: the place (none without points)");
            var sb = Mastery.ParseServiceBoard("[{\"pos\":1,\"id\":\"a\",\"name\":\"Ann\",\"tag\":7,\"total\":5200,\"main_fighter\":\"fox\"},{\"pos\":2,\"id\":\"b\",\"name\":null,\"total\":3100},{\"id\":\"\",\"total\":9}]");
            Check(sb != null && sb.Count == 2 && sb[0].Total == 5200 && sb[0].Tag == "0007" && sb[0].MainFighter == "fox" && sb[1].Name == "Anonymous" && Mastery.Who(sb[1]) == "Anonymous",
                  "mastery service: the board read (a hidden name is Anonymous)");

            string repoDir = AppContext.BaseDirectory;
            while (repoDir != null && !File.Exists(Path.Combine(repoDir, "tools", "dev", "fake_accounts.py"))) repoDir = Path.GetDirectoryName(repoDir.TrimEnd(Path.DirectorySeparatorChar));
            if (repoDir == null) throw new Exception("tools/dev/fake_accounts.py not found");
            async Task<(System.Diagnostics.Process P, AccountService S)> FakeService(params string[] extra)
            {
                var l0 = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l0.Start(); int port = ((System.Net.IPEndPoint)l0.LocalEndpoint).Port; l0.Stop();
                var info = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (var a in new[] { "-I", Path.Combine(repoDir, "tools", "dev", "fake_accounts.py"), "--port", port.ToString(), "--name", "Tester" }.Concat(extra)) info.ArgumentList.Add(a);
                var p = System.Diagnostics.Process.Start(info)!;
                string first = await p.StandardOutput.ReadLineAsync() ?? "";
                if (!first.Contains("fake accounts service on")) throw new Exception("fake_accounts.py did not start: " + await p.StandardError.ReadToEndAsync());
                _ = p.StandardOutput.ReadToEndAsync(); _ = p.StandardError.ReadToEndAsync();
                return (p, new AccountService { Url = "http://127.0.0.1:" + port, Key = "test-key" });
            }
            async Task<Account> SignedIn(AccountService service, string dir)
            {
                var acc = new Account(dir, service)
                {
                    OpenBrowser = url => _ = Task.Run(async () =>
                    {
                        using var b = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(20) };
                        try { using var _r = await b.GetAsync(url); } catch (System.Net.Http.HttpRequestException) { } catch (TaskCanceledException) { }
                    }),
                };
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                await acc.SignInWithBrowserAsync(cts.Token);
                return acc;
            }
            string accDir = Path.Combine(Path.GetTempPath(), "os-core-mastery-" + Guid.NewGuid().ToString("N"));
            var (fake, svcOk) = await FakeService();
            var (fake404, svc404) = await FakeService("--no-mastery");
            try
            {
                var anon = new Account(accDir, svcOk);
                Check(await Mastery.ServiceMeAsync(anon) == null, "mastery service: signed out, my points not asked");
                var board = await Mastery.ServiceBoardAsync(anon, 5);
                Check(board != null && board.Count == 4 && board[0].Name == "Ann" && board[0].Pos == 1 && board[1].Name == "Anonymous" && board[2].Name == "Tester" && board[2].Total == 1420,
                      "mastery service: the board read with the publishable key alone (anyone)");
                Check((await Mastery.ServiceBoardAsync(anon, 2))?.Count == 2, "mastery service: p_limit sent");
                var acc = await SignedIn(svcOk, Path.Combine(accDir, "a"));
                var mine = await Mastery.ServiceMeAsync(acc);
                Check(mine != null && mine.FromService && mine.Total == 1420 && mine.Fighters[0].Fighter == "mario" && mine.Rank?.Pos == 3 && mine.Rank.TotalCount == 4,
                      "mastery service: my points and my place, signed in");
                // the lobbies are not asked when the service answers
                var unused = await Mastery.MineAsync(acc, mh, new[] { "127.0.0.1:1" }, "u|n|1800000000." + new string('f', 64), default);
                Check(unused != null && unused.FromService && unused.Total == 1420, "mastery: the service first (the lobbies not needed)");

                // a service without the functions (404): the lobbies with the ticket, as before
                var acc404 = await SignedIn(svc404, Path.Combine(accDir, "b"));
                Check(await Mastery.ServiceMeAsync(acc404) == null && await Mastery.ServiceBoardAsync(acc404, 5) == null, "mastery service: 404 (not applied yet) is no answer");
                var fa = await Lobby("A", 2);
                string[] one = { "127.0.0.1:" + fa.Port };
                var fbMe = await Mastery.MineAsync(acc404, mh, one, "u|n|1800000000." + new string('f', 64), default);
                var fbTop = await Mastery.TopAsync(acc404, mh, one, default, 5);
                await fa.Run; fa.L.Stop();
                Check(fbMe != null && !fbMe.FromService && fbMe.Total == 1120 && fbMe.Rank == null && fbTop?.Count == 1 && fbTop[0].Name == "Xia",
                      "mastery: the service failing, the lobbies' /mastery/me and /mastery.json are the fallback");
                // no service at all (a build without one): the lobbies
                var fb = await Lobby("A", 1);
                var noSvc = await Mastery.TopAsync(null, mh, new[] { "127.0.0.1:" + fb.Port }, default, 5);
                await fb.Run; fb.L.Stop();
                Check(noSvc?.Count == 1, "mastery: no accounts service, the lobbies' top list");
            }
            finally
            {
                try { fake.Kill(true); } catch (InvalidOperationException) { }
                try { fake404.Kill(true); } catch (InvalidOperationException) { }
                try { Directory.Delete(accDir, true); } catch { }
            }
        }
        // ---- fighters by any spelling and their icons (Fighters); SSBU Arena's ranked board (RankedBoard)
        {
            Check(Fighters.Key("Joker") == "jack" && Fighters.Key("jack") == "jack" && Fighters.Key("ui_chara_jack") == "jack" && Fighters.Key("Pyra / Mythra") == "element"
                  && Fighters.Key("R.O.B.") == "robot" && Fighters.Key("Mr. Game & Watch") == "gamewatch" && Fighters.Key("PT") == "ptrainer" && Fighters.Key("ics") == "ice_climber"
                  && Fighters.Key("Pokémon Trainer") == "ptrainer" && Fighters.Key("nobody here") == null, "fighters: any spelling to the game key");
            Check(Fighters.IconUrl("Joker") == "https://www.ssbuarena.com/fighters/jack/1.png" && Fighters.IconUrl("element") == "https://www.ssbuarena.com/fighters/eflame/1.png"
                  && Fighters.IconUrl("popo") == "https://www.ssbuarena.com/fighters/ice_climber/1.png" && Fighters.IconUrl("Ridley") != null && Fighters.IconUrl("nobody") == null,
                  "fighters: SSBU Arena's icon folders");
            Check(Fighters.Name("jack") == "Joker" && Fighters.Name("Pyra / Mythra") == Mastery.FighterName("element") && Fighters.Name("??") == "??", "fighters: names");
            var rb = RankedBoard.Parse("[{\"rank\":1,\"username\":\"Vex\",\"tag\":7,\"rating\":2586.18,\"games\":11,\"wins\":9,\"losses\":2,\"placed\":true,\"tier\":\"Grandmaster\"," +
                                       "\"tier_family\":\"Grandmaster\",\"tier_division\":null,\"tier_color\":\"#ff5a6a\",\"region\":\"eu\",\"region_rank\":1,\"total\":2," +
                                       "\"fighters\":[{\"fighter\":\"Joker\",\"games\":9,\"wins\":7},{\"fighter\":\"Fox\",\"games\":1},{\"fighter\":\"Ike\"},{\"fighter\":\"Wolf\"}]}," +
                                       "{\"rank\":2,\"username\":\"\",\"rating\":\"1500.5\"},{\"rank\":3,\"username\":\"Ann\",\"rating\":\"1499.4\",\"tier_color\":\"red\",\"tier_division\":2}]");
            Check(rb != null && rb.Count == 2 && rb[0].Shown == "Vex#0007" && RankedBoard.RatingShown(rb[0]) == "2,586" && rb[0].TierColor == "#FF5A6A" && rb[0].Fighters.Count == 3
                  && rb[0].Fighters[0].Fighter == "Joker" && rb[0].Region == "eu" && rb[1].Rating > 1499 && rb[1].TierColor == null && rb[1].TierDivision == 2,
                  "ranked board: rows read (no name skipped, 3 fighters at most, colours checked, numeric ratings)");
            Check(RankedBoard.Parse("{\"message\":\"x\"}") == null && RankedBoard.Parse("[]")?.Count == 0, "ranked board: an error is no answer, an empty board is one");
            Check(await RankedBoard.TopAsync(null, null) == null, "ranked board: no accounts service, no answer");
            // (behind the name: a number today, letters later, in "tag" or in a "code" of its own)
            string Code(string fields) => RankedBoard.Parse("[{\"username\":\"Ann\",\"placed\":true" + fields + "}]")[0].Shown;
            var codes = new[] { (",\"tag\":7", "Ann#0007"), (",\"tag\":1234", "Ann#1234"), (",\"tag\":123456", "Ann#123456"), (",\"tag\":\"7\"", "Ann#0007"), (",\"tag\":\"48K1\"", "Ann#48K1"), (",\"tag\":\"48k1\"", "Ann#48K1"),
                (",\"tag\":7,\"code\":\"48K1\"", "Ann#48K1"), (",\"tag\":7,\"code\":null", "Ann#0007"), (",\"tag\":7,\"code\":\"4 K!\"", "Ann#0007"), (",\"tag\":\"ABCDEFGHI\"", "Ann#0000"), (",\"tag\":\"\u00c95\"", "Ann#0000"),
                (",\"tag\":-5", "Ann#0000"), (",\"tag\":1.5", "Ann#0000"), (",\"tag\":{}", "Ann#0000"), (",\"tag\":\"\\ud83d\"", "Ann#0000"), (",\"tag\":null", "Ann#0000"), ("", "Ann#0000") };
            var wrong = codes.Where(c => Code(c.Item1) != c.Item2).Select(c => c.Item1 + " gives " + Code(c.Item1)).ToArray();
            Check(wrong.Length == 0, "the code behind a name: a number as ever, letters in capitals, \"code\" before \"tag\", nonsense and nothing are 0000 " + string.Join("; ", wrong));
            var lettered = RankedBoard.Parse("[{\"username\":\"Ann\",\"tag\":\"48K1\",\"placed\":true},{\"username\":\"Ann\",\"tag\":7,\"placed\":true}]");
            Check(RankedBoard.Player(lettered, "ann", "48k1") == lettered[0] && RankedBoard.Player(lettered, "Ann", "0007") == lettered[1] && RankedBoard.Player(lettered, "Ann", "48K2") == null && RankedBoard.Player(lettered, "Ann", null) == null
                  && Mastery.ParseServiceBoard("[{\"id\":\"a\",\"name\":\"Ann\",\"tag\":\"48K1\"}]")[0].Tag == "48K1", "the code behind a name: found on the board by it, letters too");
            var last = RankedBoard.ParseMatches("{\"username\":\"Vex\",\"recent\":[{\"match\":\"a\",\"at\":\"2026-12-28T20:15:00+01:00\",\"fighter\":\"Joker\",\"opponent\":\"Ann\",\"opponent_fighter\":\"Fox\"," +
                                                "\"won\":true,\"rating_before\":\"1100.0\",\"rating_after\":1112.34,\"rating_delta\":12.34,\"counted\":true},{\"fighter\":\"Ike\",\"before\":1112,\"after\":1100,\"won\":false}," +
                                                "{\"fighter\":\"Ike\",\"rating_before\":1100,\"rating_after\":1100,\"counted\":false},7]}");
            Check(last != null && last.Count == 3 && last[0].Won && last[0].Opponent == "Ann" && last[0].OpponentFighter == "Fox" && last[0].At == new DateTime(2026, 12, 28, 19, 15, 0, DateTimeKind.Utc) && last[0].Rating == 1112.34
                  && string.Join(" ", last.Select(RankedBoard.DeltaShown)) == "+12.3 \u221212.0 \u2013" && !last[1].Won && last[1].At == null && last[1].Rating == 1100, "ranked matches: rows read, both spellings of the ratings, one that did not count");
            Check(RankedBoard.ParseMatches("{\"recent\":[" + string.Join(",", Enumerable.Repeat("{\"won\":true}", 14)) + "]}")?.Count == 10 && RankedBoard.ParseMatches("null")?.Count == 0 && RankedBoard.ParseMatches("{\"recent\":null}")?.Count == 0
                  && RankedBoard.ParseMatches("{\"message\":\"x\"}") == null && RankedBoard.ParseMatches("[]") == null && RankedBoard.ParseMatches("<html>") == null && await RankedBoard.MatchesAsync(null) == null,
                  "ranked matches: at most 10, none is an answer, an error is not");
            Check(RankedBoard.Player(rb, "vex", "7") == rb[0] && RankedBoard.Player(rb, "Vex", "0008") == null && RankedBoard.Player(rb, "Ann", "0000") == null && RankedBoard.Player(null, "Vex", "0007") == null
                  && await RankedBoard.PlayerAsync(null, "Vex", "0007") == null, "ranked board: a player's own row by name and number, once placed");
        }
        // ---- the fighter icons kept on disk (Fighters.Icon): a made-up PNG from a fake address, the requests counted
        {
            string iconRoot = Path.Combine(Path.GetTempPath(), "os-core-icons-" + Guid.NewGuid().ToString("N"));
            string settingsWas = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR"), cacheWas = Environment.GetEnvironmentVariable(Fighters.CacheVariable);
            string packWas = Environment.GetEnvironmentVariable(Fighters.PackVariable);
            var fake = new FakeIcons();
            using var http = new HttpClient(fake);
            try
            {
                Environment.SetEnvironmentVariable(Fighters.PackVariable, "0");   // (0.5.4's one PNG per fighter; the pack: IconPackChecks.cs)
                Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", iconRoot);
                Environment.SetEnvironmentVariable(Fighters.CacheVariable, null);
                string kept = Path.Combine(iconRoot, "fighter-icons", "jack.png");
                Check(Fighters.IconCacheDir() == Path.Combine(iconRoot, "fighter-icons"), "fighter icons: kept in the OpenSmash folder (OPENSMASH_SETTINGS_DIR moves it)");
                Fighters.ForgetIcons();
                byte[] got = await IconOf(http, "Joker");
                Check(got != null && got.SequenceEqual(FakeIcons.Png) && fake.Calls == 1 && File.Exists(kept) && File.ReadAllBytes(kept).SequenceEqual(got)
                      && Directory.GetFiles(Path.GetDirectoryName(kept)).Length == 1, "fighter icons: downloaded once, kept on disk (no temporary file left)");
                Fighters.ForgetIcons();   // (the launcher started again)
                got = await IconOf(http, "jack");
                Check(got != null && got.SequenceEqual(FakeIcons.Png) && fake.Calls == 1, "fighter icons: the kept one is used, nothing asked");
                File.SetLastWriteTimeUtc(kept, DateTime.UtcNow - Fighters.CacheAge - TimeSpan.FromDays(1));
                Fighters.ForgetIcons();
                got = await IconOf(http, "jack");
                Check(got != null && fake.Calls == 2 && DateTime.UtcNow - File.GetLastWriteTimeUtc(kept) < TimeSpan.FromHours(1), "fighter icons: one older than 30 days is downloaded again");
                File.WriteAllText(kept, "<html>not a png</html>");
                Fighters.ForgetIcons();
                got = await IconOf(http, "jack");
                Check(got != null && got.SequenceEqual(FakeIcons.Png) && fake.Calls == 3 && File.ReadAllBytes(kept).SequenceEqual(FakeIcons.Png), "fighter icons: a damaged file is downloaded again");
                // OPENSMASH_ICON_CACHE=0: the memory alone, nothing written
                string offRoot = iconRoot + "-off";
                Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", offRoot);
                Environment.SetEnvironmentVariable(Fighters.CacheVariable, "0");
                Fighters.ForgetIcons();
                got = await IconOf(http, "Fox");
                Check(got != null && fake.Calls == 4 && Fighters.IconCacheDir() == null && !Directory.Exists(offRoot), "fighter icons: OPENSMASH_ICON_CACHE=0 writes nothing");
                Fighters.ForgetIcons();
                got = await IconOf(http, "Fox");
                Check(got != null && fake.Calls == 5, "fighter icons: OPENSMASH_ICON_CACHE=0 downloads at each start, as before");
                // a folder that cannot be made (under a file): the icon all the same
                Environment.SetEnvironmentVariable(Fighters.CacheVariable, null);
                string blocker = Path.Combine(iconRoot, "a-file");
                File.WriteAllText(blocker, "x");
                Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", Path.Combine(blocker, "sub"));
                Fighters.ForgetIcons();
                got = await IconOf(http, "Wolf");
                Check(got != null && got.SequenceEqual(FakeIcons.Png) && fake.Calls == 6, "fighter icons: a folder that cannot be written, the icon from the memory");
                // a failed download: nothing kept, none shown
                Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", iconRoot);
                fake.Status = HttpStatusCode.NotFound;
                Fighters.ForgetIcons();
                got = await IconOf(http, "Ike", 3000);
                Check(got == null && fake.Calls == 7 && !File.Exists(Path.Combine(iconRoot, "fighter-icons", "ike.png")), "fighter icons: a failed download is not kept");
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", settingsWas);
                Environment.SetEnvironmentVariable(Fighters.CacheVariable, cacheWas);
                Environment.SetEnvironmentVariable(Fighters.PackVariable, packWas);
                Fighters.ForgetIcons();
                try { Directory.Delete(iconRoot, true); } catch { }
                try { Directory.Delete(iconRoot + "-off", true); } catch { }
            }
        }
        await IconPackChecks.Run(Check);   // (v0.5.5: the fighter icons from one zip, IconPackChecks.cs)
        // ---- the Online rules (OnlineSettings): the same in every launcher
        {
            var v = new Dictionary<string, string> { ["lobby"] = "auto", ["code"] = "old", ["server"] = "my.host:1", ["direct"] = "on" };
            var och = OnlineSettings.Normalize(v);
            Check(v["code"] == "" && v["server"] == "" && v["direct"] == "off" && och.Count == 3, "online: the official lobby resets code, server and direct connections");
            och = OnlineSettings.Choose(v, "custom");
            Check(v["lobby"] == "custom" && v["direct"] == "on" && v["code"] == "" && och.Contains("lobby") && och.Contains("direct"), "online: a server of one's own, direct connections back on");
            v["code"] = "abc"; v["server"] = "my.host:39420";
            OnlineSettings.Choose(v, "private");
            Check(v["code"] == "abc" && v["server"] == "" && v["direct"] == "off", "online: the private lobby keeps its code, no server of one's own, relay only");
            OnlineSettings.Choose(v, "auto");
            Check(v["code"] == "" && v["server"] == "", "online: back to the official lobby, the code reset");
            OnlineSettings.Choose(v, "offline");
            Check(v["direct"] == "off", "online: offline leaves direct connections as they were");
            v["code"] = "friends";
            OnlineSettings.Choose(v, "host", "private");
            Check(v["code"] == "", "online: hosting does not take the private code as its room name");
            Check(OnlineSettings.Shown("region", "auto") && OnlineSettings.Shown("region", "private") && !OnlineSettings.Shown("region", "auto", true) && !OnlineSettings.Shown("region", "custom")
                  && !OnlineSettings.Shown("code", "auto") && OnlineSettings.Shown("code", "private") && !OnlineSettings.Shown("direct", "auto") && !OnlineSettings.Shown("direct", "private")
                  && OnlineSettings.Shown("direct", "lan") && OnlineSettings.Shown("server", "custom") && !OnlineSettings.Shown("name", "offline")
                  && !OnlineSettings.Shown("net_ping", "offline") && !OnlineSettings.Shown("online_delay", "offline") && OnlineSettings.Shown("online_delay", "lan"), "online: the rows each choice shows");
            Check(OnlineSettings.Missing("private", "", "") == "code" && OnlineSettings.Missing("custom", "", "") == "server" && OnlineSettings.Missing("custom", "", "host") == "server"
                  && OnlineSettings.Missing("custom", "", "my.host:39420") == null && OnlineSettings.Missing("auto", "", "") == null, "online: what a choice still needs");
            string reg = Path.Combine(Path.GetTempPath(), "os-core-online-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(reg, "config"));
                Check(OnlineSettings.RegionShown(reg) == "eu", "online: no region and nothing measured: Europe");
                ServerRegion.SetSetting(reg, "na-east");
                Check(OnlineSettings.RegionShown(reg) == "na-east" && OfficialLobby.Current(reg) == "na.lobby.opensmashultimate.com:39421", "online: North America East chosen, its lobby played on");
                string sf = Path.Combine(reg, "config", "online_server.txt");
                Check(OnlineSettings.EnsureLine(sf) && File.ReadAllText(sf).Trim() == "auto" && !OnlineSettings.EnsureLine(sf), "online: no lobby line, the official lobby, once");
            }
            finally { try { Directory.Delete(reg, true); } catch { } }
        }
        // ---- SSBU Arena's launcher, from the install_path.txt it writes (ArenaEdition)
        {
            string ar = Path.Combine(Path.GetTempPath(), "os-core-arena-" + Guid.NewGuid().ToString("N"));
            try
            {
                string file = Path.Combine(ar, "SSBU Arena", "install_path.txt"), game = Path.Combine(ar, "Arena Game");
                Check(ArenaEdition.Find(file, true) == null, "arena: no file, not found");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!); Directory.CreateDirectory(game);
                File.WriteAllText(file, game + "\r\n");
                Check(ArenaEdition.Find(file, true) == null, "arena: the folder without SSBU-Arena.exe, not found");
                File.WriteAllText(Path.Combine(game, "SSBU-Arena.exe"), "");
                Check(ArenaEdition.Find(file, true) == Path.GetFullPath(Path.Combine(game, "SSBU-Arena.exe")), "arena: found by install_path.txt");
                Check(ArenaEdition.Find(file, false) == null, "arena: not on Linux or macOS (link only)");
                File.WriteAllText(file, "relative\\path\r\n");
                Check(ArenaEdition.Find(file, true) == null, "arena: a relative path is not used");
            }
            finally { try { Directory.Delete(ar, true); } catch { } }
        }
        string tkroot = Path.Combine(Path.GetTempPath(), "os-core-ticket-" + Guid.NewGuid().ToString("N"));
        try
        {
            Check(LobbyBoard.StoredTicket(tkroot) == null, "board: no stored ticket");
            Directory.CreateDirectory(Path.Combine(tkroot, "build", "cache"));
            File.WriteAllText(Path.Combine(tkroot, "build", "cache", "online_pass.txt"), "u|n|1800000000." + new string('f', 64) + "\n");
            Check(LobbyBoard.StoredTicket(tkroot, 60, 1700000000) == "u|n|1800000000." + new string('f', 64), "board: the stored ticket, still fresh");
            Check(LobbyBoard.StoredTicket(tkroot, 60, 1799999990) == null, "board: a stored ticket about to expire is not used");
        }
        finally { try { Directory.Delete(tkroot, true); } catch { } }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dirty = "at " + home + "\\x.txt by " + Environment.UserName + " from 93.184.216.34 room 10.13.0.5 mail a.b@example.com pass " +
                       "00000000-0000-4000-8000-000000000001|Alice|1800000000." + new string('f', 64) + " at C:\\Games\\OpenSmash\\build";
        string clean = CrashReport.Clean(dirty, "C:\\Games\\OpenSmash");
        Check(!clean.Contains(home) && !clean.Contains("93.184.216.34") && clean.Contains("10.13.0.5") && !clean.Contains("example.com") &&
              clean.Contains("<pass>") && clean.Contains("<install>\\build"), "report cleaned: " + clean);
        Check(CrashReport.CleanOn("192", "window 1920x1080, 192 fps") == "window 1920x1080, 192 fps", "report cleaned: a PC's name of digits only is no name to hide");
        Check(CrashReport.CleanOn("ALICE-PC2", "on alice-pc2, window 1920x1080") == "on <pc>, window 1920x1080", "report cleaned: any other PC's name is hidden");

        // ---- a report longer than what is sent: its start (with "Why:") and its end, a line saying what was left out
        string rroot = Path.Combine(Path.GetTempPath(), "os-core-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rroot);
        try
        {
            string small = Path.Combine(rroot, "rollback_small.txt");
            File.WriteAllText(small, "Rollback netplay report (made up)\nWhy: a made-up reason\n\n00:00:00.000 [rb] one line\n");
            Check(CrashReport.HeadAndTail(small, CrashReport.MaxReport, CrashReport.ReportHead) == File.ReadAllText(small), "report: a short one is sent whole");
            Check(CrashReport.Title(File.ReadAllText(small), "rollback") == "a made-up reason", "report: a rollback report's title is its Why");
            Check(CrashReport.Title("\n*** host exception 0xc0000005 during play: reading address 0 (made up)\nmore\n", "crash")
                  == "*** host exception 0xc0000005 during play: reading address 0 (made up)", "report: a crash report's title is its first line");
            Check(CrashReport.Title("", "freeze") == "freeze", "report: an empty one is called by its kind");

            string big = Path.Combine(rroot, "rollback_big.txt");
            var sb = new StringBuilder("Rollback netplay report (made up)\nWhy: the made-up reason at the start\n\n");
            for (int i = 0; i < 20000; i++) sb.Append("00:00:00.000 [rb] made-up line ").Append(i).Append(" é\n");
            sb.Append("the last line\n");
            File.WriteAllText(big, sb.ToString());
            long length = new FileInfo(big).Length;
            string sent = CrashReport.HeadAndTail(big, CrashReport.MaxReport, CrashReport.ReportHead);
            int bytes = Encoding.UTF8.GetByteCount(sent);
            var omitted = System.Text.RegularExpressions.Regex.Match(sent, @"\n\.\.\. (\d+) bytes omitted \.\.\.\n\n");
            Check(length > CrashReport.MaxReport && bytes <= CrashReport.MaxReport && bytes > CrashReport.MaxReport - 200, "report: a long one fills the limit, not more (" + bytes + ")");
            Check(sent.StartsWith("Rollback netplay report (made up)\nWhy: the made-up reason at the start\n") && sent.EndsWith("the last line\n"), "report: a long one's start and end");
            Check(omitted.Success && long.Parse(omitted.Groups[1].Value) + bytes - Encoding.UTF8.GetByteCount(omitted.Value) == length, "report: what was left out, in bytes");
            Check(!sent.Contains('�') && sent.Split('\n').Where(l => l.StartsWith("00:")).All(l => l.EndsWith(" é")), "report: whole lines only on both sides of the cut");
            Check(CrashReport.Title(sent, "rollback") == "the made-up reason at the start", "report: a long rollback report's title is still its Why");

            string oneLine = Path.Combine(rroot, "crash_one_line.txt");
            File.WriteAllText(oneLine, new string('x', CrashReport.MaxReport * 2));
            sent = CrashReport.HeadAndTail(oneLine, CrashReport.MaxReport, CrashReport.ReportHead);
            Check(Encoding.UTF8.GetByteCount(sent) <= CrashReport.MaxReport && sent.StartsWith(new string('x', 1000)) && sent.Contains(" bytes omitted ..."), "report: no line ends at all, still within the limit");

            // the rollback fights' own lines are kept out of the part left out (a pre-release's log: 23/12, two of three fights were in it)
            foreach (string eol in new[] { "\n", "\r\n" })
                foreach (int fights in new[] { 0, 3, 400 })
                {
                    string cutLog = Path.Combine(rroot, "play_fights.log");
                    var c = new StringBuilder("[boot] first line" + eol);
                    var wanted = new List<string>();
                    for (int i = 0; i < 60000; i++)
                    {
                        c.Append("[skyline] made-up line é ").Append(i).Append(eol);
                        if (fights == 0 || i % (60000 / fights) != 0) continue;
                        foreach (string l in new[] { $"[rb] fight start: fight {i}, 0 frames", $"[rb] long wait 1: 751 ms at logic frame {i} for player 2: 46 messages came meanwhile", $"[rb] net pace, fight frame {i} (logic 5): 60.0 frames/s",
                                         $"[rb] net info (information only): the game's global generator is apart from player 2's at logic frame {i}", $"[rb]   global generator (information only): {i} frames compared",
                                         $"[rb]   script generator 1 (information only): {i} frames compared" })
                        { c.Append(l).Append(eol); wanted.Add(l); }
                        c.Append("[rb] net compare, fight frame ").Append(i).Append(eol);
                    }
                    c.Append("the last line" + eol);
                    File.WriteAllText(cutLog, c.ToString());
                    string whole = c.ToString(), got = CrashReport.HeadAndTail(cutLog, CrashReport.MaxReport, 1000, CrashReport.FightLines);
                    int size = Encoding.UTF8.GetByteCount(got);
                    var lines = got.Replace("\r", "").Split('\n');
                    string name = $"cut log, {fights} fights, {(eol.Length == 1 ? "LF" : "CRLF")}: ";
                    Check(size <= CrashReport.MaxReport && size > CrashReport.MaxReport - 400 && got.StartsWith("[boot] first line") && got.EndsWith("the last line" + eol), name + "within the limit and full (" + size + ")");
                    Check(wanted.All(w => lines.Count(l => l == w) <= 1) && (fights > 3 || wanted.All(w => lines.Contains(w))), name + "each fight's lines once");
                    var have = wanted.Skip(6).Select(w => lines.Contains(w)).ToList();   // (the first fight is in the log's start, sent anyway)
                    Check(have.SkipWhile(h => !h).All(h => h), name + "when there are too many, the newest stay, without a gap");
                    Check(fights > 0 || got == CrashReport.HeadAndTail(cutLog, CrashReport.MaxReport, 1000), name + "none: as before");
                    var om = System.Text.RegularExpressions.Regex.Match(got, @"\n\.\.\. (\d+) bytes omitted \.\.\.\n\n");
                    int marks = om.Length + (fights > 0 ? "\n... of the part left out, the lines above were kept ...\n\n".Length : 0);
                    Check(om.Success && long.Parse(om.Groups[1].Value) + size - marks == new FileInfo(cutLog).Length, name + "what was left out, in bytes");
                }
        }
        finally { try { Directory.Delete(rroot, true); } catch { } }

        // ---- a crash in a plugin (CrashBlame.cs): the report's first line (runtime/host.c crash_blame), the mod it came from
        string broot = Path.Combine(Path.GetTempPath(), "os-core-blame-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(broot, "dump", "skyline"));
        try
        {
            File.WriteAllText(Path.Combine(broot, "dump", "skyline", "plugins.json"),
                "{\"A1\": {\"module\": \"smashline\", \"mod\": \"(standard) libsmashline_plugin.nro\", \"file\": \"x\"},\n" +
                " \"B2\": {\"module\": \"made_up_moveset\", \"mod\": \"Made-up Moveset (1.0)\", \"file\": \"y\"},\n" +
                " \"C3\": {\"module\": \"made_up_menu\", \"mod\": \"Made-up Menu\", \"file\": \"z\"}}");
            string own = "\n*** host exception 0xc0000005 during nnMain: reading address 0 - in plugin made_up_moveset (made_up_moveset+0x12e04)\nmemory at the address:\n";
            string called = "\n*** host exception 0xc0000005 during nnMain: reading address 0 - in code called from plugin made_up_menu_ (made_up_menu_+0x5b8)\n";
            string std = "\n*** host exception 0xc0000005 during nnMain: reading address 0 - in plugin smashline (smashline+0x3faf0)\n";
            string none = "\n*** host exception 0xc0000005 during nnMain: reading address 0x20\nguest backtrace (innermost first):\n  smashline+0x147a8\n";
            Check(CrashBlame.Plugin(own) is { Module: "made_up_moveset", Own: true }, "crash blame: the plugin of the first line");
            Check(CrashBlame.Plugin(called) is { Module: "made_up_menu_", Own: false }, "crash blame: code called from a plugin");
            Check(CrashBlame.Plugin(none) == null && CrashBlame.Plugin("") == null && CrashBlame.Plugin("Why: in plugin x (x+0x1)") == null, "crash blame: none named, a plugin further down not taken");
            Check(CrashBlame.ModOf(broot, "made_up_moveset") is { Mod: "Made-up Moveset (1.0)", Standard: false }, "crash blame: the mod of a plugin");
            Check(CrashBlame.ModOf(broot, "made_up_menu_") is { Mod: "Made-up Menu", Standard: false }, "crash blame: a plugin's second copy (a trailing _)");
            Check(CrashBlame.ModOf(broot, "smashline") is { Standard: true } && CrashBlame.ModOf(broot, "unknown") == null && CrashBlame.ModOf(rroot + "-gone", "smashline") == null, "crash blame: a standard plugin, an unknown one, no record");
            var h = CrashBlame.HintFor(broot, own);
            Check(h.Mod == "Made-up Moveset (1.0)" && h.Text.Contains("\"Made-up Moveset (1.0)\"") && h.Text.Contains("turn that mod off"), "crash blame: the suggestion names the mod: " + h.Text);
            h = CrashBlame.HintFor(broot, std);
            Check(h.Mod == null && h.Text != null && !h.Text.Contains("turn that mod off"), "crash blame: a standard plugin - no mod to turn off");
            Check(CrashBlame.HintFor(broot, none) == (null, null), "crash blame: nothing named, nothing said");
            // (a mod further down a crash's backtrace: named as a maybe, and only within the innermost six lines)
            string frames = "memory at the address:\n" + new string('0', 5000) + "\nguest backtrace (innermost first):\n  main+0x10\n  smashline+0x147a8\n  ", quiet = "\n*** host exception 0xc0000005 during nnMain: reading address 0x20\n" + frames;
            h = CrashBlame.HintFor(broot, quiet + "sdk+0x5\n  made_up_menu_+0x5b8\n  made_up_moveset+0x1c4\n");
            Check(h.Mod == "Made-up Menu" && h.Text == "The game crashed. The mod \"Made-up Menu\" may be the cause. If it happens again, turn that mod off in Mods.", "crash blame: the first mod of the backtrace is named with care: " + h.Text);
            Check(CrashBlame.HintFor(broot, std + frames + "made_up_moveset+0x1c4\n").Mod == "Made-up Moveset (1.0)", "crash blame: also when the first line names a standard plugin");
            Check(CrashBlame.HintFor(broot, quiet + "sdk+0x5\n") == (null, null) && CrashBlame.HintFor(broot, std + frames + "sdk+0x5\n") == CrashBlame.HintFor(broot, std), "crash blame: standard plugins alone are not named");
            Check(CrashBlame.HintFor(broot, quiet.Replace("  smashline+0x147a8\n", "") + "sdk+0x5\n") == (null, null), "crash blame: a backtrace without plugins says nothing, as before");
            Check(CrashBlame.HintFor(broot, quiet + "a+0x1\n  b+0x1\n  c+0x1\n  d+0x1\n  made_up_menu+0x1\n") == (null, null) && CrashBlame.HintFor(broot, quiet + "a+0x1\nregisters:\n  made_up_menu+0x1\n") == (null, null), "crash blame: not a seventh line, nor what follows the backtrace");
            Check(CrashBlame.HintFor(broot, own + frames + "made_up_menu+0x1\n") == CrashBlame.HintFor(broot, own), "crash blame: the first line's mod comes first");
            string old1304 = own.Replace("(made_up_moveset+0x12e04)", "(made_up_moveset+0x12e04), built for game 13.0.4");
            Check(CrashBlame.Plugin(old1304) is { Module: "made_up_moveset", Own: true } && CrashBlame.OldGame(old1304) && !CrashBlame.OldGame(own), "crash blame: a plugin built for 13.0.4 (SSBU_PLUGIN_VERSION_WARN)");
            h = CrashBlame.HintFor(broot, old1304);
            Check(h.Mod == "Made-up Moveset (1.0)" && h.Text.Contains("made for game version 13.0.4"), "crash blame: the suggestion says the plugin's game version: " + h.Text);
            Check(!CrashBlame.HintFor(broot, own).Text.Contains("13.0.4"), "crash blame: no version said when the line has none");
            Check(CrashBlame.HintOn(null) && CrashBlame.HintOn("1") && !CrashBlame.HintOn("0") && !CrashBlame.HintOn("Off"), "crash blame: OPENSMASH_CRASH_MOD_HINT");
            // (a known crash with a plugin loaded, runtime/crash_blame.h known_crash: The CSK Collection's, a standard
            // plugin - the mod offered is the one that adds characters through it, csk.json)
            string known = "\n*** host exception 0xc0000005 during nnMain: reading address 0x20 - with plugin the_csk_collection (a known crash with it loaded: main+0x35c2890)\n";
            string knownCopy = known.Replace("plugin the_csk_collection (", "plugin the_csk_collection_ (");
            Check(CrashBlame.Plugin(known) is { Module: "the_csk_collection", Own: false, Known: true } && CrashBlame.Plugin(own) is { Known: false }, "crash blame: a known crash's plugin");
            h = CrashBlame.HintFor(broot, known);
            Check(h.Mod == null && h.Text != null && h.Text.Contains("the_csk_collection") && h.Text.Contains("new characters"), "crash blame: a known crash, no record of who uses the plugin: " + h.Text);
            File.WriteAllText(Path.Combine(broot, "dump", "skyline", "plugins.json"),
                "{\"A1\": {\"module\": \"smashline\", \"mod\": \"(standard) libsmashline_plugin.nro\", \"file\": \"x\"},\n" +
                " \"B2\": {\"module\": \"made_up_moveset\", \"mod\": \"Made-up Moveset (1.0)\", \"file\": \"y\"},\n" +
                " \"C3\": {\"module\": \"made_up_menu\", \"mod\": \"Made-up Menu\", \"file\": \"z\"},\n" +
                " \"D4\": {\"module\": \"the_csk_collection\", \"mod\": \"(standard) libthe_csk_collection.nro\", \"file\": \"w\"},\n" +
                " \"E5\": {\"module\": \"made_up_fighter\", \"mod\": \"Made-up Fighter\", \"file\": \"v\"}}");
            string cskJson = Path.Combine(broot, "dump", "skyline", "csk.json");
            File.WriteAllText(cskJson, "[{\"kind\": \"ui_chara_db\", \"plugin\": \"made_up_fighter\", \"ui_chara_id\": \"0x1\"},\n" +
                                       " {\"kind\": \"ui_layout_db\", \"plugin\": \"made_up_fighter\", \"ui_layout_id\": \"0x2\"}]");
            Check(CrashBlame.CskUsers(broot).SequenceEqual(new[] { "Made-up Fighter" }), "crash blame: the mods that add characters through the CSK Collection");
            h = CrashBlame.HintFor(broot, known);
            Check(h.Mod == "Made-up Fighter" && h.Text.Contains("\"Made-up Fighter\"") && h.Text.Contains("turn that mod off"), "crash blame: a known crash offers the one mod that uses the plugin: " + h.Text);
            Check(CrashBlame.HintFor(broot, knownCopy).Mod == "Made-up Fighter", "crash blame: a known crash with a copy of the plugin (a trailing _)");
            File.WriteAllText(cskJson, "[{\"plugin\": \"made_up_fighter\"}, {\"plugin\": \"made_up_moveset\"}, {\"plugin\": \"smashline\"}]");
            h = CrashBlame.HintFor(broot, known);
            Check(h.Mod == null && h.Text.Contains("\"Made-up Fighter\"") && h.Text.Contains("\"Made-up Moveset (1.0)\""), "crash blame: a known crash, several mods use the plugin: named, none offered: " + h.Text);
            File.WriteAllText(cskJson, "not json");
            Check(CrashBlame.CskUsers(broot).Count == 0, "crash blame: a broken csk.json");
            Directory.CreateDirectory(Path.Combine(broot, "reports"));
            File.WriteAllText(Path.Combine(broot, "reports", "crash_20990101_000000.txt"), own);
            Check(CrashBlame.Hint(broot, DateTime.UtcNow.AddMinutes(-1)).Mod == "Made-up Moveset (1.0)", "crash blame: the newest crash report after a game");
            File.WriteAllText(Path.Combine(broot, "reports", "crash_20990101_000000.txt"), quiet + "made_up_menu+0x1\n" + new string('1', 9000));
            Check(CrashBlame.Hint(broot, DateTime.UtcNow.AddMinutes(-1)).Mod == "Made-up Menu", "crash blame: a backtrace after the first 4096 bytes is read");
            Check(CrashBlame.Hint(broot, DateTime.UtcNow.AddMinutes(1)).Text == null, "crash blame: a report from before the game is not taken");
            // (a game that stopped itself: the plugin that ended it, or that called what nothing has; rc.4 and rc.5's reports, 26/12)
            File.WriteAllText(Path.Combine(broot, "dump", "skyline", "plugins.json"),
                "{\"A1\": {\"module\": \"arcropolis\", \"mod\": \"(standard) libarcropolis.nro\", \"file\": \"x\"},\n" +
                " \"B2\": {\"module\": \"made_up_moveset\", \"mod\": \"Made-up Moveset (1.0)\", \"file\": \"y\"},\n" +
                " \"C3\": {\"module\": \"hdr\", \"mod\": \"hdr\", \"file\": \"z\"}}");
            string calls = "\nguest backtrace (innermost first):\n  ", missing = "\n*** stopped during nnMain: call to replace_acmd_script, which no module defines and has no native implementation" + calls;
            h = CrashBlame.HintFor(broot, missing + "made_up_moveset+0x234\n  made_up_moveset+0x1c4\n  main+0x374f910\n");
            Check(h.Mod == "Made-up Moveset (1.0)" && h.Text.Contains("turn that mod off"), "crash blame: a mod that calls what nothing here has: " + h.Text);
            h = CrashBlame.HintFor(broot, "\n*** stopped during nnMain: guest trap at made_up_moveset+0x51e90: exception-generating instruction" + calls + "arcropolis+0x1\n");
            Check(h.Mod == "Made-up Moveset (1.0)", "crash blame: a mod's plugin that ended itself");
            h = CrashBlame.HintFor(broot, "\n*** stopped during nnMain: guest trap at hdr+0x351e90: exception-generating instruction" + calls + "hdr+0x351ac4\n");
            Check(h.Mod == null && h.Text == "The game crashed in the plugin hdr.", "crash blame: HDR's own plugin: said, no mod to turn off");
            Check(CrashBlame.HintFor(broot, own.Replace("made_up_moveset", "hdr")) is { Mod: null, Text: not null } hdrs && !hdrs.Text.Contains("turn that mod off"), "crash blame: a crash in HDR's plugin offers no switch either");
            Check(CrashBlame.HintFor(broot, missing + "main+0x374f910\n  made_up_moveset+0x1c4\n") == (null, null)
                && CrashBlame.HintFor(broot, "\n*** stopped during nnMain: guest trap at main+0x10: exception-generating instruction" + calls + "made_up_moveset+0x1\n") == (null, null)
                && CrashBlame.HintFor(broot, "\n*** stopped during nnMain: out of memory" + calls + "made_up_moveset+0x1\n") == (null, null), "crash blame: the game's own stops name no plugin");
            File.WriteAllText(Path.Combine(broot, "reports", "stopped_20990101_000001.txt"), missing + "made_up_moveset+0x234\n");
            File.SetLastWriteTimeUtc(Path.Combine(broot, "reports", "stopped_20990101_000001.txt"), DateTime.UtcNow.AddSeconds(5));
            File.Delete(Path.Combine(broot, "reports", "crash_20990101_000000.txt"));
            Check(CrashBlame.Hint(broot, DateTime.UtcNow.AddMinutes(-1)).Mod == "Made-up Moveset (1.0)", "crash blame: the report of a stop is read after a game too");
        }
        finally { try { Directory.Delete(broot, true); } catch { } }

        // ---- the session's performance summary
        string perf = "{\"schema\":1,\"clean_exit\":true,\"session_s\":300,\"frames\":18000,\"ft_p50\":16.62,\"ft_p99\":21.5,\"stutters\":3," +
                      "\"hist\":{\"<8\":0,\"<12\":1,\">=100\":2},\"rb_rollbacks\":120,\"path\":\"C:/Users/someone\",\"name\":\"someone\"}";
        var pp = PerfReport.Payload(perf, new Dictionary<string, object> { ["cpu"] = "Test CPU", ["ram_gb"] = 16.0 }, "[vulkan] drawing with Test GPU(TM) 5 (Vulkan 1.4.357, driver 621.47, 0x9b4bc000), float controls: 3 frames in flight\nrenderer: vulkan\n", "0.5.0", "abc");
        Check(pp != null && (double)pp["frames"] == 18000 && (string)pp["cpu"] == "Test CPU" && (string)pp["gpu"] == "Test GPU(TM) 5" && (string)pp["gpu_driver"] == "621.47" && !pp.ContainsKey("gpu_from") && (string)pp["renderer"] == "vulkan" &&
              (bool)pp["crashed"] == false && !pp.ContainsKey("path") && !pp.ContainsKey("name") && ((Dictionary<string, long>)pp["hist"])[">=100"] == 2, "performance summary payload");
        Check(!System.Text.Json.JsonSerializer.Serialize(pp).Contains("someone"), "performance summary: unknown fields dropped");
        Check(PerfReport.Payload(perf.Replace("\"session_s\":300", "\"session_s\":20"), null, null, "0.5.0", "abc") == null, "performance summary: short sessions are not sent");
        Check(!pp.ContainsKey("settings"), "performance summary: no online match, no word of mods");
        var pm = PerfReport.Payload(perf.Insert(1, "\"mods_online\":{\"same\":3,\"different\":1,\"near\":0,\"someone\":7},\"desync_mods\":3,"), null, null, "0.6.6", "abc");
        Check(System.Text.Json.JsonSerializer.Serialize(pm["settings"]) == "{\"mods_online\":{\"same\":3,\"different\":1},\"desync_mods\":\"different\"}", "performance summary: the matches by the two games' mods, counts and its own words alone");
        Check(!PerfReport.Payload(perf.Insert(1, "\"mods_online\":\"x\",\"desync_mods\":9,"), null, null, "0.6.6", "abc").ContainsKey("settings"), "performance summary: nonsense about mods dropped");
        Check(PerfReport.Payload("not json", null, null, "0.5.0", "abc") == null, "performance summary: not a summary");
        // the card is the one the game drew with, not the first of the PC's list (a processor's own graphics beside a card: a tester's rows, 23/12)
        var two = new Dictionary<string, object> { ["gpus"] = "AMD Radeon(TM) Graphics; NVIDIA GeForce RTX 3060 Ti", ["gpu_from"] = "list" };
        Check(!PerfReport.Payload(perf, two, "no such line", "0.5.0", "abc").ContainsKey("gpu"), "performance summary: two cards and no word of which: none named");
        const string d3d = "[gfx] drawing with AMD Radeon RX 6800 XT (vendor 0x1002, driver 32.0.21042.62, feature level 11.1, concurrent creates yes, command lists yes)";
        Check(PerfReport.Drawn(new StringReader("[vulkan] drawing with NVIDIA GeForce RTX 3060 Ti (Vulkan 1.4.357, driver 621.47, 0x9b4bc000)\n[boot] x\n")) == ("NVIDIA GeForce RTX 3060 Ti", "621.47") &&
              PerfReport.Drawn(new StringReader("[vulkan] drawing with A (B) C (Vulkan 1.1.0, driver 2.0.353, 0x1)\n" + d3d + "\n")) == ("AMD Radeon RX 6800 XT", "32.0.21042.62") && PerfReport.Drawn(new StringReader("[status] vulkan (X): 5 frames")) == null,
              "the card the game drew with: its log's last such line");
        var pc = PerfReport.Pc();
        if (OperatingSystem.IsWindows()) Console.WriteLine("this PC's cards: " + pc.GetValueOrDefault("gpus") + ", driver " + pc.GetValueOrDefault("gpu_driver"));
        Check(!pc.ContainsKey("gpus") || (string)pc["gpu_from"] == "list" && pc.ContainsKey("gpu") == !((string)pc["gpus"]).Contains("; "), "this PC's cards: one is named only where there is one");
        Check(pc.ContainsKey("cpu_threads") && !System.Text.Json.JsonSerializer.Serialize(pc).Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase), "this PC's kind has no user name");
        string troot = Path.Combine(Path.GetTempPath(), "os-core-perf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(troot);
        Check(PerfReport.Enabled(troot), "performance summaries: on by default");
        PerfReport.SetEnabled(troot, false);
        Check(!PerfReport.Enabled(troot), "performance summaries: off in the settings");
        Directory.Delete(troot, true);

        // "Save disk space" (DiskSpace.cs): config\save_disk.txt, on by default since 0.6.4 (tools/save_disk.py's rule);
        // tools/build_game.py reads the same file
        string droot = Path.Combine(Path.GetTempPath(), "os-core-disk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(droot);
        Check(DiskSpace.Saving(droot) && !File.Exists(Path.Combine(droot, "config", "save_disk.txt")), "save disk space: on by default in a new install (no file, nothing written)");
        Directory.CreateDirectory(Path.Combine(droot, "dump", "modules"));
        File.WriteAllText(Path.Combine(droot, "dump", "modules", "romfs.cfg"), "layered\n");
        Check(DiskSpace.Saving(droot) && !File.Exists(Path.Combine(droot, "config", "save_disk.txt")),
              "save disk space: on in an older install with a data copy (romfs.cfg, no romfs.crypt) too, nothing written");
        {   // the row's text: only a copy a set-up made in dump\modules is called one
            string mods = Path.Combine(droot, "dump", "modules"), cfg = Path.Combine(mods, "romfs.cfg"), crypt = Path.Combine(mods, "romfs.crypt");
            string own = Path.Combine(droot, "my games", "game.nca"), copy = Path.Combine(mods, "program-01006a800016e000.nca");
            bool Copy() => DiskSpace.About(droot).Contains("its own copy of 14 GB");
            File.WriteAllText(copy, "x");
            File.WriteAllText(cfg, "layered\n" + Path.Combine(mods, "romfs.layers") + "\n" + copy + "\n" + Path.Combine(mods, "romfs_patch.bin") + "\n");
            Check(Copy(), "save disk space: the row says so when the data is read from the copy in dump");
            File.WriteAllText(crypt, own + "\t0\t16\t0\t" + new string('0', 32) + "\t" + new string('0', 16) + "\n");
            Check(Copy(), "save disk space: and with a romfs.crypt left from an earlier set-up, whose file is not read");
            File.WriteAllText(cfg, own + "\n0\n");
            Check(!Copy(), "save disk space: not when the game's own file is read in place");
            File.Delete(crypt);
            Check(!Copy(), "save disk space: nor when that file is not encrypted (no romfs.crypt)");
            File.WriteAllText(cfg, Path.Combine(droot, "my games", "romfs.bin") + "\n0\n");
            Check(!Copy(), "save disk space: nor for a romfs.bin of the player's");
            File.Delete(cfg); File.Delete(copy);
            Check(!Copy(), "save disk space: nor before a set-up");
            File.WriteAllText(cfg, "layered\n");
        }
        File.WriteAllText(Path.Combine(droot, "dump", "modules", "romfs.crypt"), "x\n");
        Check(DiskSpace.Saving(droot), "save disk space: data read in place already: on");
        Directory.Delete(Path.Combine(droot, "dump"), true);
        DiskSpace.SetSaving(droot, true);
        Check(DiskSpace.Saving(droot) && File.ReadAllText(Path.Combine(droot, "config", "save_disk.txt")) == "on\n", "save disk space: on is written to config\\save_disk.txt");
        DiskSpace.SetSaving(droot, false);
        Check(!DiskSpace.Saving(droot) && File.ReadAllText(Path.Combine(droot, "config", "save_disk.txt")) == "off\n", "save disk space: off again");
        File.WriteAllText(Path.Combine(droot, "config", "save_disk.txt"), "ON \r\n");
        Check(DiskSpace.Saving(droot), "save disk space: read whatever the case and line ending");
        Check(DiskSpace.DataInPlace == "SSBU_DATA_IN_PLACE" && DiskSpace.Trim == "SSBU_TRIM" && DiskSpace.TrimWhat == "c,nsp,map,img", "save disk space: the build's own switches");
        // (the installer's own figures, tests/test_installer.py Get-SetupNeedGb: the window and the setup ask for the same)
        Check(DiskSpace.SetupNeedGb(true, false) == 8 && DiskSpace.SetupNeedGb(true, true) == 11 && DiskSpace.SetupNeedGb(false, false) == 11
              && DiskSpace.SetupNeedGb(false, true) == 18 && DiskSpace.CopyNeedGb == 45, "save disk space: the free space a setup asks for");
        Check(DiskSpace.SlowFormat("exFAT") == "exFAT" && DiskSpace.SlowFormat("FAT32") == "FAT32" && DiskSpace.SlowFormat("NTFS") == "" && DiskSpace.SlowFormat("ReFS") == "" && DiskSpace.SlowForMany(@"\\nowhere\x") == "",
              "a drive that is slow with the shaders' many files: exFAT and FAT32");
        Check(!DiskSpace.Compresses(@"\\nowhere\x"), "save disk space: a drive that cannot be asked counts as one that does not compress");
        Directory.CreateDirectory(Path.Combine(droot, "build", "occ"));
        File.WriteAllText(Path.Combine(droot, "build", "occ", "blocked.txt"), "x");
        Check(DiskSpace.SlowCompiler(droot), "save disk space: our compiler blocked at the last build: the space for the slower one");
        OwnCopyChecks.Run(droot, Check);   // (OwnCopyChecks.cs)
        CopyCleanupChecks.Run(droot, Check);   // (CopyCleanupChecks.cs)
        DownloadChecks.Run("a release file", async (url, c) =>
        {
            byte[] b = null;
            await Downloads.Tried(async () => b = await Releases.GetAsync(url, c), c);
            return b;
        }, Check).GetAwaiter().GetResult();   // (DownloadChecks.cs)
        Directory.Delete(droot, true);

        // the game file the data is read from in place, moved (GameSource.cs): found missing, a wrong file refused, the
        // right one relinked (the cfgs, romfs.crypt and build_folders.txt pointed at it), Verify's Relink repair
        {
            string groot = Path.Combine(Path.GetTempPath(), "os-core-src-" + Guid.NewGuid().ToString("N"));
            string inst = Path.Combine(groot, "inst"), games = Path.Combine(groot, "games"), moved = Path.Combine(groot, "moved");
            string mods = Path.Combine(inst, "dump", "modules");
            Directory.CreateDirectory(mods); Directory.CreateDirectory(games); Directory.CreateDirectory(moved);
            string xci = Path.Combine(games, "Game.xci");
            var srcRnd = new Random(7);
            var key = new byte[16]; var ctr = new byte[8]; srcRnd.NextBytes(key); srcRnd.NextBytes(ctr);
            var data = new byte[8192]; srcRnd.NextBytes(data);
            long nca = 1024, image = 4096;
            // (the RomFS header's first 8 bytes, 0x50, encrypted as runtime/hle_fs.c reads them: AES-128-CTR)
            var iv = new byte[16]; Array.Copy(ctr, iv, 8);
            ulong block = (ulong)(image - nca) >> 4;
            for (int i = 0; i < 8; i++) iv[8 + i] = (byte)(block >> (56 - 8 * i));
            using (var aes = System.Security.Cryptography.Aes.Create())
            {
                aes.Key = key;
                var ks = aes.EncryptEcb(iv, System.Security.Cryptography.PaddingMode.None);
                var plain = new byte[16]; BitConverter.GetBytes(0x50UL).CopyTo(plain, 0);
                for (int i = 0; i < 16; i++) data[image + i] = (byte)(plain[i] ^ ks[i]);
            }
            File.WriteAllBytes(xci, data);
            File.WriteAllText(Path.Combine(mods, "romfs.cfg"), "layered\n" + Path.Combine(mods, "romfs.layers") + "\n" + xci + "\n" + Path.Combine(mods, "romfs_patch.bin") + "\n");
            File.WriteAllText(Path.Combine(mods, "romfs_base.cfg"), xci + "\n" + image + "\n");
            File.WriteAllText(Path.Combine(mods, "romfs.crypt"), xci + "\t" + nca + "\t8192\t" + nca + "\t" + Convert.ToHexString(key).ToLowerInvariant() + "\t" + Convert.ToHexString(ctr).ToLowerInvariant() + "\n");
            File.WriteAllText(Path.Combine(mods, "romfs.layers"), "x");
            File.WriteAllText(Path.Combine(mods, "romfs_patch.bin"), "x");
            File.WriteAllText(Path.Combine(inst, "dump", "build_folders.txt"), "game=" + games + "\nkeys=k\n");
            Check(GameSource.Sources(inst).Count == 1 && GameSource.Missing(inst).Count == 0, "game source: the game file read in place, there");
            Check(!FileCheck.Check(inst).Any(p => p.Repair == FileRepair.Relink), "game source: no relink while it is there");
            string to = Path.Combine(moved, "Renamed.xci");
            File.Move(xci, to);
            Check(GameSource.Missing(inst).SequenceEqual(new[] { xci }), "game source: moved, found missing");
            var gone = FileCheck.Check(inst).Where(p => p.Repair == FileRepair.Relink).ToList();
            Check(gone.Count == 1 && gone[0].Path == xci && FileCheck.Repairs(FileCheck.Check(inst)).First() == FileRepair.Relink, "file check: the moved game file is a Relink repair, first: " + FileCheck.Report(FileCheck.Check(inst)));
            string otherXci = Path.Combine(moved, "Other.xci"), small = Path.Combine(moved, "Small.xci");
            var junk = new byte[8192]; srcRnd.NextBytes(junk); File.WriteAllBytes(otherXci, junk);
            File.WriteAllBytes(small, new byte[100]);
            Check(GameSource.Fits(inst, xci, otherXci).Contains("same game data"), "game source: another file of the same size is refused: " + GameSource.Fits(inst, xci, otherXci));
            Check(GameSource.Fits(inst, xci, small).Contains("smaller"), "game source: a file cut short is refused");
            Check(GameSource.Fits(inst, xci, Path.Combine(mods, "romfs.layers")) != "", "game source: one of the install's own files is refused");
            Check(GameSource.Fits(inst, xci, to) == "", "game source: the moved file fits: " + GameSource.Fits(inst, xci, to));
            // (what the game would take for its data: each cfg's image, by the lines romfs.crypt has of the file the cfg names (one place by the game's
            // rule: either slash, either case), one decryption for each line; a file that is not there is refused)
            string Place(string p) => p.Replace('/', '\\').ToLowerInvariant();
            bool Reads(string cfg)
            {
                if (!File.Exists(Path.Combine(mods, cfg))) return true;
                var l = File.ReadAllLines(Path.Combine(mods, cfg));
                string named = l[0] == "layered" ? l[2] : l[0];
                if (!File.Exists(named)) return true;
                var head = File.ReadAllBytes(named).AsSpan((int)image, 16).ToArray();
                foreach (var c in File.ReadAllLines(Path.Combine(mods, "romfs.crypt")).Select(x => x.Split('\t')).Where(x => Place(x[0]) == Place(named)))
                {
                    using var aes = System.Security.Cryptography.Aes.Create();
                    aes.Key = Convert.FromHexString(c[4]);
                    var at = new byte[16]; Convert.FromHexString(c[5]).CopyTo(at, 0);
                    ulong b = (ulong)(image - long.Parse(c[3])) >> 4;
                    for (int i = 0; i < 8; i++) at[8 + i] = (byte)(b >> (56 - 8 * i));
                    var ks = aes.EncryptEcb(at, System.Security.Cryptography.PaddingMode.None);
                    for (int i = 0; i < 16; i++) head[i] ^= ks[i];   // (twice, were there two lines: wrong again)
                }
                return BitConverter.ToUInt64(head, 0) == 0x50;
            }
            bool AllRead() => new[] { "romfs.cfg", "romfs_base.cfg", "romfs_vanilla.cfg" }.All(Reads);
            // (cut short at each of its writes: the file is asked for again, and the next time, from yet another place, ends the work)
            var untouched = Directory.GetFiles(mods).ToDictionary(f => f, File.ReadAllBytes);
            string vanilla = Path.Combine(mods, "romfs_vanilla.cfg"), to2 = Path.Combine(moved, "Again.xci"), builds = Path.Combine(inst, "dump", "build_folders.txt"), buildsWas = File.ReadAllText(builds);
            var cfgs = new[] { "romfs.cfg", "romfs_base.cfg", "romfs_vanilla.cfg" };
            foreach (string cut in new[] { "romfs.crypt", "romfs_base.cfg", "romfs_vanilla.cfg", "romfs.cfg" })
            {
                bool CutShort()
                {
                    foreach (var f in untouched) File.WriteAllBytes(f.Key, f.Value);
                    File.WriteAllText(vanilla, xci + "\n" + image + "\n");
                    File.WriteAllText(builds, buildsWas);
                    Directory.CreateDirectory(Path.Combine(mods, cut + ".tmp"));   // (its write fails)
                    try { GameSource.Relink(inst, xci, to); return false; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
                    finally { Directory.Delete(Path.Combine(mods, cut + ".tmp")); }
                }
                Check(CutShort() && File.ReadAllLines(Path.Combine(mods, "romfs.cfg"))[2] == xci && GameSource.Missing(inst).SequenceEqual(new[] { xci }), "game source: cut short at " + cut + ": asked for again");
                Check(AllRead(), "game source: cut short at " + cut + ": no encrypted byte taken for the game's data");
                if (cut == "romfs_vanilla.cfg")
                {   // (the first place still there, the next pick another copy: both names are read right, none decrypted twice or not at all)
                    File.Copy(to, to2);
                    GameSource.Relink(inst, xci, to2);
                    Check(AllRead() && GameSource.Missing(inst).Count == 0 && File.ReadAllLines(Path.Combine(mods, "romfs_base.cfg"))[0] == to
                          && File.ReadAllLines(Path.Combine(mods, "romfs.crypt")).Length == 2, "game source: two copies of the game file, each with its lines");
                    File.Delete(to2);
                    foreach (var f in untouched) File.WriteAllBytes(f.Key, f.Value);
                    File.WriteAllText(vanilla, xci + "\n" + image + "\n");
                    File.WriteAllText(builds, buildsWas);
                    Check(!File.Exists(xci) && GameSource.Missing(inst).SequenceEqual(new[] { xci }), "game source: back to the start of the case");
                    GameSource.Relink(inst, xci, to);   // (whole, then the old lines put back: the last write, which takes them out, had failed)
                    File.AppendAllText(Path.Combine(mods, "romfs.crypt"), File.ReadAllText(Path.Combine(mods, "romfs.crypt")).Replace(to + "\t", xci + "\t"));
                    Check(AllRead() && GameSource.Missing(inst).Count == 0 && GameSource.Sources(inst).SequenceEqual(new[] { to }), "game source: the old lines left behind harm nothing");
                    foreach (var f in untouched) File.WriteAllBytes(f.Key, f.Value);
                    File.WriteAllText(vanilla, xci + "\n" + image + "\n");
                    File.WriteAllText(builds, buildsWas);
                }
                // (the same place picked again, and once more: every line there once)
                CutShort();
                foreach (string again in new[] { "again", "once more" })
                {
                    GameSource.Relink(inst, xci, to);
                    Check(AllRead() && GameSource.Missing(inst).Count == 0 && File.ReadAllLines(Path.Combine(mods, "romfs.crypt")).Length == 1
                          && !cfgs.Any(n => File.ReadAllText(Path.Combine(mods, n)).Contains(xci)), "game source: cut short at " + cut + ": the same place " + again);
                }
                CutShort();
                File.Move(to, to2);
                Check(GameSource.Fits(inst, xci, to2) == "" && GameSource.Fits(inst, xci, otherXci).Contains("same game data"), "game source: cut short at " + cut + ": the file still told from another");
                GameSource.Relink(inst, xci, to2);
                Check(GameSource.Missing(inst).Count == 0 && GameSource.Sources(inst).SequenceEqual(new[] { to2 })
                      && new[] { "romfs.cfg", "romfs_base.cfg", "romfs_vanilla.cfg", "romfs.crypt" }.All(n => { string s = File.ReadAllText(Path.Combine(mods, n)); return s.Contains(to2) && !s.Contains(xci) && !s.Contains(to + "\n") && !s.Contains(to + "\t"); })
                      && File.ReadAllLines(Path.Combine(mods, "romfs.crypt")).Length == 1 && AllRead(), "game source: cut short at " + cut + ": ended by the next");
                File.Move(to2, to);
                foreach (string f in Directory.GetFiles(mods)) File.Delete(f);
                foreach (var f in untouched) File.WriteAllBytes(f.Key, f.Value);
                File.WriteAllText(builds, buildsWas);
            }
            bool refused = false;
            try { GameSource.Relink(inst, otherXci, to); } catch (IOException) { refused = true; }
            Check(refused && untouched.All(f => File.ReadAllBytes(f.Key).SequenceEqual(f.Value)), "game source: a file the install does not read is not moved, and nothing is written");
            // (one place written another way, with other slashes and other case, is one place to the game: never two lines for it)
            foreach (string spelt in new[] { to.Replace('\\', '/'), to.ToUpperInvariant(), to.ToLowerInvariant().Replace('\\', '/') })
            {
                string crypt = Path.Combine(mods, "romfs.crypt"), first = File.ReadAllText(crypt);
                File.AppendAllText(crypt, first.Replace(xci + "\t", spelt + "\t"));   // (left there by a move that was cut short)
                GameSource.Relink(inst, xci, to);
                Check(AllRead() && File.ReadAllLines(crypt).Length == 1 && File.ReadAllText(crypt).StartsWith(to + "\t"), "game source: the new place there already, written " + spelt);
                File.WriteAllText(crypt, first.Replace(xci + "\t", spelt + "\t"));
                Check(GameSource.Sources(inst).SequenceEqual(File.ReadAllLines(Path.Combine(mods, "romfs.cfg")).Skip(2).Take(1)), "game source: named as romfs.cfg has it, the name the game opens");
                GameSource.Relink(inst, to, spelt);
                Check(AllRead() && File.ReadAllLines(crypt).Length == 1 && GameSource.Sources(inst).SequenceEqual(new[] { Path.GetFullPath(spelt) }), "game source: moved to the same place, written " + spelt);
                foreach (var f in untouched) File.WriteAllBytes(f.Key, f.Value);
                File.WriteAllText(builds, buildsWas);
            }
            GameSource.Relink(inst, xci, to);
            Check(GameSource.Missing(inst).Count == 0 && File.ReadAllText(Path.Combine(mods, "romfs.crypt")).StartsWith(to + "\t" + nca + "\t")
                  && File.ReadAllLines(Path.Combine(mods, "romfs_base.cfg")).SequenceEqual(new[] { to, image.ToString() })
                  && File.ReadAllLines(Path.Combine(mods, "romfs.cfg"))[2] == to
                  && File.ReadAllText(Path.Combine(inst, "dump", "build_folders.txt")).StartsWith("game=" + moved + "\n")
                  && File.Exists(Path.Combine(mods, "romfs.crypt.before-relink")), "game source: relinked, every line pointed at the new place");
            Check(!FileCheck.Check(inst).Any(p => p.Area == "Game data"), "file check: the game data whole again after the relink");
            // (an update read in place: its samples in romfs.crypt, one over the edge of the encrypted bytes, one of an unencrypted file)
            {
                string crypt = Path.Combine(mods, "romfs.crypt"), before = File.ReadAllText(crypt), cfgFile = Path.Combine(mods, "romfs.cfg"), cfgBefore = File.ReadAllText(cfgFile);
                byte[] Plain(int at, int n)
                {
                    var piece = data[at..(at + n)];
                    using var aes = System.Security.Cryptography.Aes.Create();
                    aes.Key = key;
                    for (int i = 0; i < n; i++)
                    {
                        if (at + i < nca) continue;
                        var one = new byte[16]; Array.Copy(ctr, one, 8);
                        ulong nr = (ulong)(at + i - nca) >> 4;
                        for (int j = 0; j < 8; j++) one[8 + j] = (byte)(nr >> (56 - 8 * j));
                        piece[i] ^= aes.EncryptEcb(one, System.Security.Cryptography.PaddingMode.None)[(at + i - nca) & 15];
                    }
                    return piece;
                }
                uint Crc(byte[] b) { uint c = 0xFFFFFFFF; foreach (byte x in b) { c ^= x; for (int i = 0; i < 8; i++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1; } return ~c; }
                Check(Crc(System.Text.Encoding.ASCII.GetBytes("123456789")) == 0xCBF43926, "game source: the test's CRC-32 is zlib's");
                string Line(string file, int at, byte[] b) => file + "\t=\t" + at + "\t" + b.Length + "\t" + Crc(b).ToString("x8") + "\n";
                File.WriteAllText(crypt, before + Line(to, 1000, Plain(1000, 300)) + Line(to, 5003, Plain(5003, 1001)));
                string again = Path.Combine(moved, "Again.xci"), changed = Path.Combine(moved, "Changed.xci");
                File.Copy(to, again);
                var odd = (byte[])data.Clone(); odd[5500] ^= 1; File.WriteAllBytes(changed, odd);
                Check(GameSource.Fits(inst, to, again) == "", "game source: the same file fits by its samples: " + GameSource.Fits(inst, to, again));
                Check(GameSource.Fits(inst, to, changed).Contains("same game data"), "game source: one byte of a sample changed is another file");
                string bare = Path.Combine(moved, "Update.nsp");
                File.WriteAllBytes(bare, data);
                File.WriteAllText(crypt, before + Line(bare, 100, data[100..400]));
                File.WriteAllText(cfgFile, cfgBefore.Replace(Path.Combine(mods, "romfs_patch.bin"), bare));
                Check(GameSource.Sources(inst).SequenceEqual(new[] { to, bare }), "game source: an unencrypted file read in place is known by its samples");
                string bareTo = Path.Combine(moved, "Update moved.nsp");
                File.Move(bare, bareTo);
                Check(GameSource.Missing(inst).SequenceEqual(new[] { bare }) && GameSource.Fits(inst, bare, bareTo) == "" && GameSource.Fits(inst, bare, otherXci) != "", "game source: and found missing, its own file taken, another refused");
                GameSource.Relink(inst, bare, bareTo);
                Check(GameSource.Missing(inst).Count == 0 && GameSource.Sources(inst).SequenceEqual(new[] { to, bareTo }), "game source: and relinked");
                // (romfs.crypt with its first line, how many lines there are and their sum without the names: written anew at each step, the samples moved too)
                string Whole(params string[] ls) => "#romfs.crypt\t" + ls.Length + "\t" + Crc(System.Text.Encoding.UTF8.GetBytes(string.Concat(ls.Select(l => l.Substring(l.IndexOf('\t') + 1) + "\n")))).ToString("x8") + "\n" + string.Concat(ls.Select(l => l + "\n"));
                bool Sound() { var ls = File.ReadAllLines(crypt); return File.ReadAllText(crypt) == Whole(ls.Skip(1).ToArray()); }
                string[] Own(string file) => new[] { before.TrimEnd('\n').Replace(to + "\t", file + "\t"), Line(file, 1000, Plain(1000, 300)).TrimEnd('\n'), Line(file, 5003, Plain(5003, 1001)).TrimEnd('\n') };
                string gonePath = Path.Combine(moved, "Gone.xci"), baseCfg = Path.Combine(mods, "romfs_base.cfg"), baseBefore = File.ReadAllText(baseCfg);
                Check(Whole("a\tb") == "#romfs.crypt\t1\t" + Crc(new[] { (byte)'b', (byte)'\n' }).ToString("x8") + "\na\tb\n", "game source: the first line as tools/nca.py writes it");
                foreach (string cut in new[] { "romfs.crypt", "romfs_base.cfg", "romfs.cfg", "" })
                {
                    File.WriteAllText(crypt, Whole(Own(gonePath)));
                    File.WriteAllText(cfgFile, cfgBefore.Replace(to, gonePath)); File.WriteAllText(baseCfg, baseBefore.Replace(to, gonePath));
                    Check(GameSource.Fits(inst, gonePath, to) == "" && GameSource.Fits(inst, gonePath, changed) != "", "game source: with a first line, told from another");
                    if (cut != "") Directory.CreateDirectory(Path.Combine(mods, cut + ".tmp"));
                    try { GameSource.Relink(inst, gonePath, to); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    if (cut != "") Directory.Delete(Path.Combine(mods, cut + ".tmp"));
                    var now = File.ReadAllLines(crypt).Skip(1).ToArray();
                    Check(Sound() && now.SequenceEqual(cut == "romfs.crypt" ? Own(gonePath) : cut == "" ? Own(to) : Own(gonePath).Concat(Own(to))), "game source: with a first line, cut short at '" + cut + "': right, with the samples");
                    if (cut != "") Check(GameSource.Missing(inst).SequenceEqual(new[] { gonePath }) && GameSource.Fits(inst, gonePath, changed).Contains("same game data"), "game source: with a first line, cut short at " + cut + ": asked for again, another file refused");
                    GameSource.Relink(inst, gonePath, to); GameSource.Relink(inst, gonePath, to);
                    Check(Sound() && File.ReadAllLines(crypt).Skip(1).SequenceEqual(Own(to)) && GameSource.Missing(inst).Count == 0, "game source: with a first line, cut short at '" + cut + "': ended by the next, and once more");
                }
                // (the new place has lines of a file that had that name: they go; when a cfg reads it now, only those about the same bytes)
                string stale = to + "\t=\t10\t20\t00000000", near = to + "\t0\t512\t0\t" + new string('0', 32) + "\t" + new string('0', 16);
                File.WriteAllText(crypt, Whole(Own(gonePath).Append(stale).Append(near).ToArray()));
                File.WriteAllText(cfgFile, cfgBefore.Replace(to, gonePath)); File.WriteAllText(baseCfg, baseBefore.Replace(to, gonePath));
                GameSource.Relink(inst, gonePath, to);
                Check(Sound() && File.ReadAllLines(crypt).Skip(1).SequenceEqual(Own(to)), "game source: lines of a file that had the name before go");
                string part = to + "\t4096\t4112\t1024\t" + new string('1', 32) + "\t" + new string('0', 16);
                File.WriteAllText(crypt, Whole(Own(gonePath).Append(near).Append(part).ToArray()));
                File.WriteAllText(cfgFile, cfgBefore.Replace(to, gonePath)); File.WriteAllText(baseCfg, "x\n0\n" + to + "\n");
                GameSource.Relink(inst, gonePath, to);
                Check(Sound() && File.ReadAllLines(crypt).Skip(1).SequenceEqual(new[] { near }.Concat(Own(to))), "game source: the other data of one package keeps its lines");
                // (a damaged one is not made to look whole)
                string torn = Whole(Own(gonePath)); torn = torn.Substring(0, torn.Length - 30);
                File.WriteAllText(crypt, torn); File.WriteAllText(cfgFile, cfgBefore.Replace(to, gonePath));
                bool threw2 = false;
                try { GameSource.Relink(inst, gonePath, to); } catch (IOException) { threw2 = true; }
                Check(threw2 && File.ReadAllText(crypt) == torn && File.ReadAllText(cfgFile).Contains(gonePath), "game source: a damaged romfs.crypt is refused, nothing written");
                File.WriteAllText(baseCfg, baseBefore);
                File.WriteAllText(crypt, before); File.WriteAllText(cfgFile, cfgBefore);
            }
            // (the install's folder moved, its game read from the plain copy of an .nsz in dump/nsz: found there without asking; a player's never)
            {
                string crypt = Path.Combine(mods, "romfs.crypt"), nszDir = Path.Combine(inst, "dump", "nsz"), away = Path.Combine(groot, "before the move", "dump", "nsz", "Game.nsp"), here = Path.Combine(nszDir, "Game.nsp");
                var files = new[] { crypt, Path.Combine(mods, "romfs_base.cfg"), Path.Combine(mods, "romfs.cfg"), Path.Combine(inst, "dump", "build_folders.txt") }.ToDictionary(f => f, File.ReadAllText);
                void Name(string file) { foreach (var f in files) File.WriteAllText(f.Key, f.Value.Replace(to, file)); }
                Directory.CreateDirectory(nszDir);
                Name(away);
                Check(GameSource.FollowFolder(inst).Count == 0 && GameSource.Missing(inst).SequenceEqual(new[] { away }), "game source: the plain copy did not come along: asked for");
                File.WriteAllBytes(here, junk);
                Check(GameSource.FollowFolder(inst).Count == 0 && GameSource.Missing(inst).Count == 1, "game source: a plain copy with other data is not taken");
                File.WriteAllBytes(here, data);
                Check(GameSource.FollowFolder(inst).SequenceEqual(new[] { here }) && GameSource.Missing(inst).Count == 0 && File.ReadAllLines(Path.Combine(mods, "romfs.cfg"))[2] == here
                      && File.ReadAllLines(Path.Combine(mods, "romfs_base.cfg"))[0] == here && File.ReadAllText(crypt).Contains(here + "\t") && !File.ReadAllText(crypt).Contains(away),
                      "game source: the folder moved: the plain copy of an .nsz is found in it, every line pointed at it");
                Check(GameSource.FollowFolder(inst).Count == 0 && GameSource.Fits(inst, here, here).Contains("one of the install's own"), "game source: once; and the player still cannot pick a file of ours");
                Check(DiskSpace.Facts(inst).Contains("game file nsz,"), "storage facts: our plain copy is an .nsz's: " + DiskSpace.Facts(inst));
                string players = Path.Combine(groot, "nsz", "Game.nsp");
                Name(players);
                Check(GameSource.FollowFolder(inst).Count == 0 && GameSource.Missing(inst).SequenceEqual(new[] { players }), "game source: a player's own file is asked for, whatever its folder is called");
                foreach (var f in files) File.WriteAllText(f.Key, f.Value);
                Directory.Delete(nszDir, true);
                DiskSpace.SetSaving(inst, false);
                Check(DiskSpace.Facts(inst) == "save_disk off, game file " + Path.GetExtension(to)[1..].ToLowerInvariant() + ", 14 GB copy no", "storage facts: " + DiskSpace.Facts(inst));
                // (read from our decrypted copy: the biggest game file of the player's folder)
                string copyFile = Path.Combine(mods, "base-01006a800016e000.nca");
                File.WriteAllText(copyFile, "x");
                foreach (string cfg in new[] { "romfs_base.cfg", "romfs.cfg" }) { string f = Path.Combine(mods, cfg); File.WriteAllText(f, File.ReadAllText(f).Replace(to, copyFile)); }
                string kinds = Path.Combine(groot, "kinds"); Directory.CreateDirectory(kinds);
                File.WriteAllText(Path.Combine(kinds, "u.nsp"), "x"); File.WriteAllText(Path.Combine(kinds, "Secret Name.NSZ"), "xxx"); File.WriteAllText(Path.Combine(kinds, "movie.mkv"), "xxxxxx");
                File.WriteAllText(Path.Combine(inst, "dump", "build_folders.txt"), "game=" + kinds + "\n");
                DiskSpace.SetSaving(inst, true);
                Check(DiskSpace.Facts(inst) == "save_disk on, game file nsz, 14 GB copy yes", "storage facts: with the copy: " + DiskSpace.Facts(inst));
                Directory.Delete(kinds, true);
                Check(DiskSpace.Facts(inst) == "save_disk on, game file not known, 14 GB copy yes" && DiskSpace.Facts(Path.Combine(groot, "none")).EndsWith("game file not known, 14 GB copy no"), "storage facts: nothing to look at");
                File.Delete(copyFile); File.Delete(Path.Combine(inst, "config", DiskSpace.SettingFile));
                foreach (var f in files) File.WriteAllText(f.Key, f.Value);
            }
            // (the set-up run again from another file: the file of before keeps its line in romfs.crypt, nothing reads it)
            File.AppendAllText(Path.Combine(mods, "romfs.crypt"), xci + "\t" + nca + "\t8192\t" + nca + "\t" + new string('0', 32) + "\t" + new string('0', 16) + "\n");
            Check(GameSource.Sources(inst).SequenceEqual(new[] { to }) && GameSource.Missing(inst).Count == 0, "game source: a file only an earlier set-up read is not asked for");
            Directory.Delete(groot, true);
        }

        // Prepare Shaders' Direct3D 11 part, only once the game drew with it here (ShaderParts.cs, tools/shader_aot.py dxbc_skip)
        {
            string sroot = Path.Combine(Path.GetTempPath(), "os-core-sp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(sroot, "build")); Directory.CreateDirectory(Path.Combine(sroot, "dump", "shadercache"));
            Check(!ShaderParts.Direct3D11Drawn(sroot), "shader parts: nothing drawn yet: Vulkan's alone");
            File.WriteAllText(Path.Combine(sroot, "build", "play.log"), "[gfx] Vulkan ready\n");
            File.WriteAllText(Path.Combine(sroot, "build", "play.prev.log"), "[gfx] Direct3D 11 ready\n");
            Check(!ShaderParts.Direct3D11Drawn(sroot), "shader parts: the newest log drew with Vulkan");
            File.WriteAllText(Path.Combine(sroot, "build", "play.log"), "x\n[gfx] Direct3D 11 ready\n");
            Check(ShaderParts.Direct3D11Drawn(sroot), "shader parts: the last game fell back to Direct3D 11");
            File.Delete(Path.Combine(sroot, "build", "play.log")); File.Delete(Path.Combine(sroot, "build", "play.prev.log"));
            File.WriteAllText(Path.Combine(sroot, "dump", "shadercache", "vulkan_auto_trial2.txt"), "strikes 1\n");
            Check(!ShaderParts.Direct3D11Drawn(sroot), "shader parts: one strike: still Vulkan");
            File.WriteAllText(Path.Combine(sroot, "dump", "shadercache", "vulkan_auto_trial2.txt"), "strikes 2\n");
            Check(ShaderParts.Direct3D11Drawn(sroot), "shader parts: auto gave Vulkan up");
            string oldCount = Path.Combine(sroot, "dump", "shadercache", "vulkan_auto_trial.txt"), newCount = Path.Combine(sroot, "dump", "shadercache", "vulkan_auto_trial2.txt"), log = Path.Combine(sroot, "build", "play.log");
            const string byCount = "[gfx] renderer = auto: the Vulkan renderer stopped before showing its first 600 frames the last 2 times (x): Direct3D 11. Direct3D 11 draws\n[gfx] Direct3D 11 ready\n";
            File.WriteAllText(log, byCount); File.WriteAllText(oldCount, "strikes 2\n");
            Check(ShaderParts.Direct3D11Drawn(sroot), "shader parts: Vulkan given up by the count of today");
            File.Delete(newCount);
            Check(!ShaderParts.Direct3D11Drawn(sroot), "shader parts: given up by an earlier version's count: the next game tries Vulkan");
            File.WriteAllText(log, "[gfx] Direct3D 11 ready\n");
            Check(ShaderParts.Direct3D11Drawn(sroot), "shader parts: Direct3D 11 for another reason: as before");
            Directory.Delete(sroot, true);
        }

        // the players online of a region (OnlineCount.cs): the accounts service's lobby_status row, fresh rows only
        var at = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        Check(OnlineCount.Path("na-east") == "/rest/v1/lobby_status?select=players,rooms,updated_at&product=eq.opensmash&region=eq.na-east&limit=1", "online count: the region's row of this product is asked");
        Check(OnlineCount.Parse("[{\"players\":12,\"rooms\":3,\"updated_at\":\"2026-11-17T11:58:30.123456+00:00\"}]", at) == (12, 3), "online count: a fresh row's players and rooms");
        Check(OnlineCount.Parse("[{\"players\":0,\"rooms\":0,\"updated_at\":\"2026-11-17T12:00:20+00:00\"}]", at) == (0, 0), "online count: nobody online is a count too (and a clock a little behind)");
        Check(OnlineCount.Parse("[{\"players\":12,\"rooms\":3,\"updated_at\":\"2026-11-17T11:44:59+00:00\"}]", at) == null, "online count: a row older than 15 minutes is unknown");
        Check(OnlineCount.Parse("[{\"players\":12,\"rooms\":3,\"updated_at\":\"2026-11-17T13:58:30+02:00\"}]", at) == (12, 3), "online count: the time in another zone");
        Check(OnlineCount.Parse("[]", at) == null, "online count: no row for the region (the older single row only): none, the lobby's own page is shown");
        Check(OnlineCount.Parse("{\"message\":\"column lobby_status.region does not exist\"}", at) == null && OnlineCount.Parse("<html>", at) == null
              && OnlineCount.Parse("[{\"players\":\"many\",\"updated_at\":\"2026-11-17T12:00:00Z\"}]", at) == null && OnlineCount.Parse("[{\"players\":5}]", at) == null, "online count: anything else is none");
        Check(OnlineCount.Parse("[{\"players\":-4,\"updated_at\":\"2026-11-17T12:00:00Z\"}]", at) == (0, 0), "online count: never below zero, rooms optional");
        Environment.SetEnvironmentVariable("OPENSMASH_ONLINE_COUNT", "lobby");
        bool lobbyOnly = !OnlineCount.Wanted;
        Environment.SetEnvironmentVariable("OPENSMASH_ONLINE_COUNT", null);
        Check(lobbyOnly && OnlineCount.Wanted, "online count: OPENSMASH_ONLINE_COUNT=lobby asks the lobby's own page only");
        Check(Array.TrueForAll(ServerRegion.All, r => r.Id == "eu" || r.Id == "na-east" || r.Id == "sa"), "online count: the regions' ids are the table's");

        // how often the accounts service is asked for the home page's numbers (CommunityPoll.cs): 5 minutes by default
        Check(CommunityPoll.Parse(null) == TimeSpan.FromMinutes(5) && CommunityPoll.Parse("") == TimeSpan.FromMinutes(5)
              && CommunityPoll.Parse("soon") == TimeSpan.FromMinutes(5) && CommunityPoll.Parse("0") == TimeSpan.FromMinutes(5), "community poll: 300 s unless set");
        Check(CommunityPoll.Parse("60") == TimeSpan.FromSeconds(60) && CommunityPoll.Parse(" 120 ") == TimeSpan.FromSeconds(120), "community poll: OPENSMASH_COMMUNITY_POLL_S=60 is the old pace");
        Check(CommunityPoll.Parse("5") == TimeSpan.FromSeconds(30) && CommunityPoll.Parse("99999") == TimeSpan.FromHours(1), "community poll: kept within 30 s..1 h");
        string pollWas = Environment.GetEnvironmentVariable(CommunityPoll.Variable);
        Environment.SetEnvironmentVariable(CommunityPoll.Variable, "90");
        var poll90 = CommunityPoll.Interval;
        Environment.SetEnvironmentVariable(CommunityPoll.Variable, null);
        var pollDefault = CommunityPoll.Interval;
        Environment.SetEnvironmentVariable(CommunityPoll.Variable, pollWas);
        Check(poll90 == TimeSpan.FromSeconds(90) && pollDefault == TimeSpan.FromSeconds(300), "community poll: read from OPENSMASH_COMMUNITY_POLL_S");
        var five = TimeSpan.FromMinutes(5);
        Check(CommunityPoll.Next(five, 0) == five && CommunityPoll.Next(five, 1) == five + TimeSpan.FromSeconds(30)
              && CommunityPoll.Next(five, 0.5) == five + TimeSpan.FromSeconds(15), "community poll: a random 0..30 s on top");
        Check(CommunityPoll.Next(TimeSpan.FromSeconds(60), 1) == TimeSpan.FromSeconds(60), "community poll: no random wait at the old pace");
        bool jitterOk = true;
        for (int i = 0; i < 200; i++) { var n = CommunityPoll.Next(); if (n < pollDefault || n > pollDefault + CommunityPoll.MaxJitter) jitterOk = false; }
        Check(jitterOk, "community poll: the next wait within the interval and 30 s more");
        var t0 = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        Check(CommunityPoll.Due(DateTime.MinValue, t0, five) && !CommunityPoll.Due(t0, t0.AddSeconds(299), five) && CommunityPoll.Due(t0, t0.AddSeconds(300), five),
              "community poll: shown again, asked only when the last answer is 5 minutes old (or there is none)");
        Check(!CommunityPoll.Fresh(DateTime.MinValue, t0, five) && CommunityPoll.Fresh(t0, t0.AddSeconds(200), five) && !CommunityPoll.Fresh(t0, t0.AddSeconds(296), five),
              "community poll: a page opened again within 5 minutes shows the last answer");

        // the top mastery asked at most every 30 minutes (CommunityPoll.BoardInterval): the service keeps that board an hour
        Check(CommunityPoll.ParseBoard(null) == TimeSpan.FromMinutes(30) && CommunityPoll.ParseBoard("soon") == TimeSpan.FromMinutes(30)
              && CommunityPoll.ParseBoard("-5") == TimeSpan.FromMinutes(30), "board poll: 1800 s unless set");
        Check(CommunityPoll.ParseBoard("0") == TimeSpan.Zero && CommunityPoll.ParseBoard("60") == TimeSpan.FromMinutes(5)
              && CommunityPoll.ParseBoard("99999") == TimeSpan.FromHours(1) && CommunityPoll.ParseBoard(" 900 ") == TimeSpan.FromMinutes(15),
              "board poll: OPENSMASH_BOARD_POLL_S=0 is the old way (every poll), else kept within 5 min..1 h");
        var half = TimeSpan.FromMinutes(30);
        Check(CommunityPoll.BoardDue(DateTime.MinValue, t0, half) && !CommunityPoll.BoardDue(t0, t0.AddMinutes(5), half)
              && !CommunityPoll.BoardDue(t0, t0.AddMinutes(25), half) && CommunityPoll.BoardDue(t0, t0.AddSeconds(1797), half)
              && CommunityPoll.BoardDue(t0, t0.AddMinutes(31), half), "board poll: asked first, then at the poll that lands on 30 minutes");
        Check(CommunityPoll.BoardDue(t0, t0.AddSeconds(1), TimeSpan.Zero), "board poll: 0 = asked at every poll, as before");
        // (polls every 300..330 s, as CommunityPoll.Next waits: how many board asks in 6 hours of a shown launcher)
        int asks = 0, polls = 0; var boardAt = DateTime.MinValue; var pollAt = t0; var rnd = new Random(7);
        while (pollAt < t0.AddHours(6)) { polls++; if (CommunityPoll.BoardDue(boardAt, pollAt, half)) { asks++; boardAt = pollAt; } pollAt += CommunityPoll.Next(five, rnd.NextDouble()); }
        Check(polls >= 65 && asks <= 13 && asks >= 10, "board poll: about 2 asks an hour instead of 12 (" + asks + " of " + polls + ")");

        // a lobby ticket given again within 10 minutes, this account's, in the first half of its life (Account.Reusable)
        Check(Account.ParseTicketReuse(null) == TimeSpan.FromMinutes(10) && Account.ParseTicketReuse("x") == TimeSpan.FromMinutes(10)
              && Account.ParseTicketReuse("0") == TimeSpan.Zero && Account.ParseTicketReuse("99999") == TimeSpan.FromHours(1), "ticket reuse: 600 s unless set, 0 = never");
        const string uid = "00000000-0000-4000-8000-000000000001";
        long issuedAt = new DateTimeOffset(t0).ToUnixTimeSeconds();
        string tk = uid + "|Alice|" + (issuedAt + 28800) + "|" + issuedAt + "|d=1001." + new string('f', 64);
        var ten = TimeSpan.FromMinutes(10);
        Check(OnlinePass.Issued(tk) == issuedAt && OnlinePass.Issued(uid + "|Alice|1800000000." + new string('f', 64)) == 0 && OnlinePass.Issued("garbage") == 0, "ticket issued time");
        Check(Account.Reusable(tk, uid, t0, t0.AddMinutes(3), ten), "ticket reuse: the one got 3 minutes ago is given again");
        Check(!Account.Reusable(tk, uid, t0, t0.AddMinutes(10), ten) && !Account.Reusable(tk, uid, t0, t0.AddMinutes(3), TimeSpan.Zero),
              "ticket reuse: not after 10 minutes, never with OPENSMASH_TICKET_REUSE_S=0");
        Check(!Account.Reusable(tk, "00000000-0000-4000-8000-000000000002", t0, t0.AddMinutes(1), ten) && !Account.Reusable(tk, null, t0, t0.AddMinutes(1), ten),
              "ticket reuse: never another account's");
        Check(!Account.Reusable(tk, uid, t0.AddHours(4), t0.AddHours(4).AddMinutes(1), ten), "ticket reuse: never one past half its life (the game's renewal gets a new one)");
        Check(!Account.Reusable(uid + "|Alice|" + (issuedAt + 28800) + "." + new string('f', 64), uid, t0, t0.AddMinutes(1), ten), "ticket reuse: never a ticket without its issued time");
        Check(!Account.Reusable(tk, uid, t0, t0.AddMinutes(-1), ten), "ticket reuse: not when the clock went back");

        // play.log sent at most 256 KB, its start and its end (CrashReport.LogPart)
        Check(CrashReport.ParseLogLimit(null) == 256 * 1024 && CrashReport.ParseLogLimit("x") == 256 * 1024 && CrashReport.ParseLogLimit("0") == 0
              && CrashReport.ParseLogLimit("off") == 0 && CrashReport.ParseLogLimit("8") == 64 * 1024 && CrashReport.ParseLogLimit("4096") == CrashReport.MaxLog,
              "crash log: 256 KB unless set, 0/off = the old last 1 MB");
        string logDir = Path.Combine(Path.GetTempPath(), "os_crashlog_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logDir);
        try
        {
            string bigLog = Path.Combine(logDir, "play.log");
            var sb = new StringBuilder("[gpu] Vulkan device: Made Up GPU 9000\n");
            for (int i = 0; sb.Length < 2 * 1024 * 1024; i++) sb.Append("[frame] line ").Append(i).Append(" of a long session\n");
            sb.Append("[end] the last line\n");
            File.WriteAllText(bigLog, sb.ToString());
            string part = CrashReport.LogPart(bigLog, CrashReport.ParseLogLimit(null));
            int partBytes = Encoding.UTF8.GetByteCount(part);
            Check(partBytes <= 256 * 1024 && partBytes > 250 * 1024 && part.StartsWith("[gpu] Vulkan device: Made Up GPU 9000\n") && part.EndsWith("[end] the last line\n")
                  && part.Contains(" bytes omitted ..."), "crash log: a 2 MB log sent as its start and end, 256 KB (" + partBytes + ")");
            string old = CrashReport.LogPart(bigLog, 0);
            Check(old == CrashReport.Tail(bigLog, CrashReport.MaxLog) && Encoding.UTF8.GetByteCount(old) == CrashReport.MaxLog, "crash log: 0 = its last 1 MB, as before");
            string smallLog = Path.Combine(logDir, "small.log");
            File.WriteAllText(smallLog, "[gpu] x\nshort\n");
            Check(CrashReport.LogPart(smallLog, 256 * 1024) == "[gpu] x\nshort\n", "crash log: a short one sent whole");
            // a desync's own record, in the middle of a long log: sent first, within the same limit, in every kind of log sent
            foreach (string eol in new[] { "\n", "\r\n" })
            {
                string[] record = { "[desync] fight 2: the first difference at fight frame 811 (made up)", "20:01:02.345 [desync] mods: DIFFERENT; made up é" };
                string filler = string.Concat(Enumerable.Range(0, 30000).Select(i => "[frame] line " + i + " of a long session, no [desync] here" + eol));
                string log = Path.Combine(logDir, "desync.log");
                File.WriteAllText(log, "[boot] first" + eol + filler + string.Concat(record.Select(l => l + eol)) + filler + "[end] last" + eol);
                string want = "=== the first fights out of sync (from the whole log) ===\n" + string.Join("\n", record) + "\n=== the log ===\n";
                Check(CrashReport.DesyncPart(log) == want, "desync record: its lines alone, with or without a time before them");
                foreach (int limit in new[] { 64 * 1024, 256 * 1024, 0 })
                {
                    string got = CrashReport.LogPart(log, limit);
                    int most = limit > 0 ? limit : CrashReport.MaxLog;
                    Check(got.StartsWith(want) && got.EndsWith("[end] last" + eol) && Encoding.UTF8.GetByteCount(got) <= most && Encoding.UTF8.GetByteCount(got) > most - 200, "desync record: first in a cut log, the limit kept (" + limit + ")");
                }
                File.WriteAllText(log, string.Concat(Enumerable.Range(0, 500).Select(i => "[desync] made-up line " + i.ToString("0000") + eol)));
                string many = CrashReport.DesyncPart(log);
                Check(many.Contains("line 0000\n") && !many.Contains("line 0499") && Encoding.UTF8.GetByteCount(many) <= CrashReport.MaxDesync + 100, "desync record: too many lines, the first ones");
            }
        }
        finally { try { Directory.Delete(logDir, true); } catch { } }

        ExitCodeChecks();
        InstallGuardChecks();
        FileChecks();
        BuildCommitChecks();
        BuildReasonChecks();
        CompleteSaveChecks.Run(Check);   // (0.6.0: the complete save, CompleteSaveChecks.cs)
        ShaderGateChecks.Run(Check);   // (0.6.4: Play is shut until the shaders are prepared, ShaderGateChecks.cs)
        ShaderContractChecks.Run(Check);
        HdrQueueChecks.Run(Check);   // (0.6.0: the HDR card's Quickplay line, HdrQueueChecks.cs)
        WindowsPathChecks.Run(Check);   // (a PATH without Windows' own folders, WindowsPathChecks.cs)
        IniFileChecks.Run(Check);   // (the settings files' writer both launchers share, IniFileChecks.cs)
        await FriendsChecks.Run(Check);   // (docs/FRIENDS.md: the friends server's client, FriendsChecks.cs)

        // (OPENSMASH_RESUME_AFTER_SWAP) a launcher started by the one it replaced in the middle of an Update goes on with it,
        // the boot prompt on or off (stale_game 75F96337: "Don't show this again" left the sources at the old release)
        Check(Updater.ResumeUpdate(true, true, false, ""), "resume after swap: on with the prompt off");
        Check(Updater.ResumeUpdate(false, true, true, "") && Updater.ResumeUpdate(false, false, true, ""), "resume after swap: the prompt on, as before");
        Check(!Updater.ResumeUpdate(false, true, false, ""), "resume after swap: no swap, prompt off: nothing");
        Check(!Updater.ResumeUpdate(true, false, false, ""), "resume after swap: not a release copy: nothing");
        Check(!Updater.ResumeUpdate(true, true, false, "0"), "resume after swap: 0 = the prompt decides, as before");
        // (OPENSMASH_BUILD_STOPS_SHADERS) the launcher's game build stops its own Prepare Shaders first
        Check(Updater.BuildStopsShaders("") && Updater.BuildStopsShaders("1"), "build stops shaders: on by default");
        Check(!Updater.BuildStopsShaders("0") && !Updater.BuildStopsShaders(" 0 "), "build stops shaders: 0 = not, as before");

        // ---- Host / Join: a code copied out of a chat (made-up letters, no one's address)
        Check(PrivatePlay.CleanCode(" abcde-\r\n\x00A0fgh\x200Bjk") == "ABCDE-FGHJK", "room code: spaces, line breaks and invisible characters dropped");
        Check(PrivatePlay.CleanCode(null) == "", "room code: nothing pasted");
        Check(PrivatePlay.FindCode("join me: 3z000-03f43, hurry") == "3Z000-03F43" && PrivatePlay.FindCode("3Z000\u201303F43") == "3Z000-03F43", "room code: found in a chat message, a long dash too");
        Check(PrivatePlay.FindCode(" 3z00003f43\n") == "3Z000-03F43" && PrivatePlay.FindCode("3Z000 03F\u200B43") == "3Z000-03F43", "room code: without its dash, or with a space for it");
        Check(PrivatePlay.FindCode("offer 12345 it") == null && PrivatePlay.FindCode("ZZZZZ-ZZZZZ") == null && PrivatePlay.FindCode(null) == null, "room code: two words, a code of no address and nothing are none");
        Check(ModListCode.Find("my mods: OSMODS1:eJyr_-x\u200BYZ\nthanks") == "OSMODS1:eJyr_-xYZ", "mod list code: found in a chat line, invisible characters dropped, ends at the line end");
        Check(ModListCode.Find("hello") == null && ModListCode.Find(null) == null && ModListCode.Find("OSMODS1: x") == null, "mod list code: none in the text");

        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>a fighter's icon as a launcher gets it: asked, and asked again once `changed` says it is there</summary>
    static async Task<byte[]> IconOf(HttpClient http, string fighter, int waitMs = 10000)
    {
        var there = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] b = Fighters.Icon(http, fighter, () => there.TrySetResult(true));
        if (b != null) return b;
        await Task.WhenAny(there.Task, Task.Delay(waitMs));
        return Fighters.Icon(http, fighter);
    }

    /// <summary>ssbuarena.com's icons without the network: the same made-up PNG for every address, the requests counted</summary>
    sealed class FakeIcons : HttpMessageHandler
    {
        public static readonly byte[] Png = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        public int Calls;
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new ByteArrayContent(Png) });
        }
    }

    static byte[] Zip(params (string name, string text)[] files)
    {
        using var m = new MemoryStream();
        using (var z = new ZipArchive(m, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files)
                using (var s = z.CreateEntry(name).Open()) s.Write(Encoding.UTF8.GetBytes(text));
        return m.ToArray();
    }
}
