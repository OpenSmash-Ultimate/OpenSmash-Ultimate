// SPDX-License-Identifier: GPL-3.0-or-later
// OpenSmash releases: the launcher is the only download, and it follows a release channel instead of the main branch.
// Every release (tools/release/make_release.py, .github/workflows/release.yml) carries the asset opensmash-release.json:
//   {"schema": 1, "version": "0.5.0", "commit": "<40 hex>", "channel": "stable",
//    "launcher": {"windows-x64": {"file": "OpenSmash.exe", "sha256": "..."}},
//    "runtime": {"windows-avx2": {"file": "opensmash-runtime-windows-avx2.zip", "sha256": "..."}, ...},
//    "lobby": "<official lobby host:port>", "min_client_level": 1,
//    "source": {"file": "opensmash-source.zip", "sha256": "..."},           (0.6.4 on: the project's files at that commit, what a
//                                                                            first install downloads; without it none is made)
//    "icons": {"file": "opensmash-fighter-icons.zip", "sha256": "..."}}     (0.5.5 on: the fighter icons, Fighters.cs)
// Channels: "stable" = GitHub's latest release (never a pre-release); "testing" = the newest release, pre-releases too.
// "prerelease" (0.6.4) = what a pre-release's launcher follows by itself: its own version's pre-releases and every final one.
// A developer's git checkout follows its own branch and is never changed (the installer's own updater does that).
//    "game_build": "recompile", "game_build_minutes": 10      (0.6.0 on, optional: what the game's update from the release
//                                                            before does - "none", "runtime" or "recompile" - and how long a
//                                                            recompile takes on a 6-core PC; the start screen says it at once)
// Tests: OPENSMASH_RELEASE_DIR=<folder> reads opensmash-release.json and its files from a folder instead of GitHub.
// (0.6.0, as SSBU Arena #480) when GitHub's API does not answer (its limit of 60 requests an hour per address, its own trouble)
// the latest release is asked of github.com's releases/latest page, whose redirect names the tag; opensmash-release.json is then
// read from that release's download address. Tested with OPENSMASH_GITHUB_API=<base> and OPENSMASH_GITHUB_WEB=<base> (e.g.
// http://127.0.0.1:9: nothing answers) in place of https://api.github.com / https://github.com.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class ReleaseFile
    {
        public string File, Sha256, Url;
    }

    public sealed class Release
    {
        public string Tag, Page, Commit, Channel, Lobby;
        public SemVer Version;
        public bool PreRelease;
        public int MinClientLevel;
        /// <summary>(0.6.0, optional) "none", "runtime" or "recompile": what the game's update from the release before does; null = not said</summary>
        public string GameBuild;
        /// <summary>(0.6.0, optional) minutes a recompile takes on a 6-core PC; 0 = not said</summary>
        public int GameBuildMinutes;
        public Dictionary<string, ReleaseFile> Launcher = new Dictionary<string, ReleaseFile>();   // by platform: "windows-x64"...
        public Dictionary<string, ReleaseFile> Runtime = new Dictionary<string, ReleaseFile>();    // by platform and ISA
        /// <summary>the fighter icons' zip (0.5.5 on: Fighters.cs), or null</summary>
        public ReleaseFile Icons;
        /// <summary>the project's files at the release's commit (0.6.4 on), or null: what a first install downloads, checked</summary>
        public ReleaseFile Source;
        /// <summary>the source archive of the release's commit (the first install and the game's updates)</summary>
        public string SourceZipUrl => "https://codeload.github.com/" + Releases.Repo + "/zip/" + Commit;
    }

    public static class Releases
    {
        public const string ManifestName = "opensmash-release.json";
        /// <summary>the repository of the releases (OPENSMASH_REPO: a fork's, for tests)</summary>
        public static string Repo => Env("OPENSMASH_REPO") ?? "OpenSmash-Ultimate/OpenSmash-Ultimate";
        public static readonly string[] Channels = { "stable", "testing" };

        static string Env(string n) { string v = Environment.GetEnvironmentVariable(n); return string.IsNullOrWhiteSpace(v) ? null : v.Trim(); }

        static readonly Lazy<HttpClient> client = new Lazy<HttpClient>(() =>
        {
            var c = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("opensmash-launcher/" + Updater.Current);
            return c;
        });
        internal static HttpClient Http => client.Value;

        /// <summary>A connection that says nothing for this long is given up: the client's own limit ends where the answer's body
        /// begins, and a download whose network dropped then waited for ever.</summary>
        public static TimeSpan Silence = TimeSpan.FromSeconds(60);

        /// <summary>the bytes at url: https, or a local file (OPENSMASH_RELEASE_DIR's)</summary>
        public static async Task<byte[]> GetAsync(string url, CancellationToken cancel = default, string accept = null, IProgress<double> progress = null)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsFile) return await File.ReadAllBytesAsync(u.LocalPath, cancel);
            using var rq = new HttpRequestMessage(HttpMethod.Get, url);
            if (accept != null) rq.Headers.Accept.ParseAdd(accept);
            return await ReadAsync(Http, rq, cancel, progress);
        }

        internal static async Task<byte[]> ReadAsync(HttpClient http, HttpRequestMessage rq, CancellationToken cancel, IProgress<double> progress)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel); quiet.CancelAfter(Silence);
            try
            {
                using var rs = await Downloads.Within(c => http.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead, c), quiet.Token);
                rs.EnsureSuccessStatusCode();
                long total = rs.Content.Headers.ContentLength ?? -1;
                using var s = await rs.Content.ReadAsStreamAsync(quiet.Token);
                using var m = new MemoryStream();
                var buf = new byte[1 << 16];
                int n;
                while ((n = await Downloads.Within(c => s.ReadAsync(buf, c).AsTask(), quiet.Token)) > 0)
                {
                    m.Write(buf, 0, n); quiet.CancelAfter(Silence);
                    if (total > 0) progress?.Report((double)m.Length / total);
                }
                return m.ToArray();
            }
            catch (OperationCanceledException e) when (!cancel.IsCancellationRequested) { throw new HttpRequestException("Check your internet connection, then try again.", e); }
        }

        public static string Sha256(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

        /// <summary>a release file, checked against its SHA-256 (throws when it does not match: never used then)</summary>
        public static async Task<byte[]> DownloadCheckedAsync(ReleaseFile f, CancellationToken cancel = default, IProgress<double> progress = null)
        {
            if (f?.Url == null || string.IsNullOrEmpty(f.Sha256)) throw new InvalidDataException("the release does not list this file");
            byte[] b = null;
            await Downloads.Tried(async () => b = await GetAsync(f.Url, cancel, null, progress), cancel);
            if (!string.Equals(Sha256(b), f.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(f.File + ": the download does not match its SHA-256, not used");
            return b;
        }

        /// <summary>the newest release of a channel, or null (no release with a manifest yet). Throws when GitHub cannot be reached.</summary>
        public static async Task<Release> LatestAsync(string channel, CancellationToken cancel = default)
        {
            channel = channel == "testing" || channel == "prerelease" ? channel : "stable";
            string local = Env("OPENSMASH_RELEASE_DIR");
            if (local != null)
            {
                var r = ParseManifest(await File.ReadAllTextAsync(Path.Combine(local, ManifestName), cancel),
                                      name => new Uri(Path.GetFullPath(Path.Combine(local, name))).AbsoluteUri);
                r.Tag ??= "v" + r.Version; r.Page = local;
                return r;
            }
            LastCheckError = null;
            string apiWhy;
            System.Net.HttpStatusCode? refused = null;   // (what GitHub answered with, the API first: a refusal, such as 403, is no missing connection)
            try
            {
                using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                apiCts.CancelAfter(TimeSpan.FromSeconds(ApiTimeoutSeconds));
                return await FromApiAsync(channel, apiCts.Token);
            }
            catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }   // (no release yet)
            catch (Exception e) when (!cancel.IsCancellationRequested && e is not InvalidDataException) { apiWhy = Why(e); refused = (e as HttpRequestException)?.StatusCode; }
            // (0.6.0) the API did not answer: github.com's releases/latest page, and once more after a moment (the newest
            // stable release; the testing channel takes it too)
            string webWhy = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try { return await FromPagesAsync(channel, cancel); }
                catch (Exception e) when (!cancel.IsCancellationRequested && e is not InvalidDataException) { webWhy = Why(e); refused ??= (e as HttpRequestException)?.StatusCode; }
                if (attempt == 1) await Task.Delay(PageRetryMs, cancel);
            }
            LastCheckError = apiWhy == webWhy ? "GitHub did not answer: " + apiWhy : "GitHub did not answer (API: " + apiWhy + "; github.com: " + webWhy + ")";
            throw new HttpRequestException(LastCheckError, null, refused);
        }

        /// <summary>(0.6.0) why the last LatestAsync found nothing (GitHub did not answer), for the log and the player; null = it answered</summary>
        public static string LastCheckError;
        public static int ApiTimeoutSeconds = 12, PageRetryMs = 2000;   // (tests: shorter)
        static string ApiBase => (Env("OPENSMASH_GITHUB_API") ?? "https://api.github.com").TrimEnd('/');
        static string WebBase => (Env("OPENSMASH_GITHUB_WEB") ?? "https://github.com").TrimEnd('/');

        static string Why(Exception e)
        {
            if (e is HttpRequestException h && h.StatusCode is { } code)
                return "HTTP " + (int)code + ((int)code == 403 || (int)code == 429 ? " (the request limit)" : "");
            if (e is TaskCanceledException || e is OperationCanceledException) return "no answer in time";
            return e.GetBaseException().Message;
        }

        static async Task<Release> FromApiAsync(string channel, CancellationToken cancel)
        {
            string api = ApiBase + "/repos/" + Repo;
            if (channel == "stable") return await FromGitHubAsync(await GetJsonAsync(api + "/releases/latest", cancel), cancel);
            using var list = await GetJsonAsync(api + "/releases?per_page=15", cancel);
            Release best = null;
            foreach (var rel in list.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
                Release r;
                try { r = await FromGitHubAsync(JsonDocument.Parse(rel.GetRawText()), cancel); } catch (Exception) { continue; }
                if (r != null && Offered(r.Version, channel, Updater.Current) && (best == null || r.Version > best.Version)) best = r;
            }
            return best;
        }

        /// <summary>(0.6.4) whether commit is that of a release newer than version, of any channel; null: GitHub's list could not be read</summary>
        public static async Task<bool?> NewerThanAsync(SemVer version, string commit, CancellationToken cancel)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(ApiTimeoutSeconds));
            bool? newer = false;
            try
            {
                using var list = await GetJsonAsync(ApiBase + "/repos/" + Repo + "/releases?per_page=15", limit.Token).ConfigureAwait(false);
                foreach (var rel in list.RootElement.EnumerateArray())
                {
                    if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
                    if (!SemVer.TryParse(rel.GetProperty("tag_name").GetString(), out var v) || !(v > version)) continue;
                    try { if ((await FromGitHubAsync(JsonDocument.Parse(rel.GetRawText()), limit.Token).ConfigureAwait(false))?.Commit == commit) return true; }
                    catch (Exception) { newer = null; }   // (one that is newer and does not say its commit)
                }
                return newer;
            }
            catch (Exception) { return null; }
        }

        /// <summary>(0.6.4) whether a release's version is for a copy on channel with the launcher current: "testing" every one;
        /// "prerelease" the final versions and the pre-releases of current's own version (0.6.4-rc.2: 0.6.4-rc.3 and 0.6.4, not
        /// 0.6.5-rc.1: nobody is a tester of the next version without having chosen it); "stable" the final ones</summary>
        public static bool Offered(SemVer v, string channel, SemVer current) =>
            v != null && (!v.IsPreRelease || channel == "testing"
                          || (channel == "prerelease" && current != null && v.Major == current.Major && v.Minor == current.Minor && v.Patch == current.Patch));

        /// <summary>(0.6.4) without the API: github.com's latest release and, for a pre-release's launcher, its own release (its
        /// address is known from its version): the newer of the two. So the API's limit never makes a tester's copy older.</summary>
        static async Task<Release> FromPagesAsync(string channel, CancellationToken cancel)
        {
            var latest = await FromPageAsync(cancel);
            if (channel == "stable" || !Updater.IsPreRelease(Updater.Current)) return latest;
            var own = await OwnAsync(cancel);
            return own != null && (latest == null || own.Version > latest.Version) ? own : latest;
        }

        /// <summary>(0.6.4) this launcher's own release, read from github.com without the API; null when it is not published
        /// (any more). Throws when GitHub cannot be reached.</summary>
        public static Task<Release> OwnAsync(CancellationToken cancel = default) => ByTagAsync("v" + Updater.Current, cancel);

        static readonly Lazy<HttpClient> noRedirect = new Lazy<HttpClient>(() =>
        {
            var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("opensmash-launcher/" + Updater.Current);
            return c;
        });

        /// <summary>the tag github.com's releases/latest redirects to ("…/releases/tag/v0.6.0"), or null (no release: "…/releases")</summary>
        public static string TagOfRedirect(string location)
        {
            if (string.IsNullOrEmpty(location)) return null;
            int k = location.IndexOf("/releases/tag/", StringComparison.Ordinal);
            if (k < 0) return null;
            string tag = Uri.UnescapeDataString(location.Substring(k + "/releases/tag/".Length).Split('?', '#')[0].TrimEnd('/'));
            return tag.Length > 0 && tag.Length < 100 && tag.All(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' || c == '+') ? tag : null;
        }

        /// <summary>(0.6.0) the latest release through github.com's pages, not the API</summary>
        static async Task<Release> FromPageAsync(CancellationToken cancel)
        {
            string web = WebBase + "/" + Repo;
            using var rq = new HttpRequestMessage(HttpMethod.Get, web + "/releases/latest");
            using var rs = await noRedirect.Value.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead, cancel);
            int code = (int)rs.StatusCode;
            if (code == 404) return null;
            if (code < 300 || code >= 400) throw new HttpRequestException("github.com answered " + code, null, rs.StatusCode);
            string location = rs.Headers.Location == null ? null
                : (rs.Headers.Location.IsAbsoluteUri ? rs.Headers.Location.AbsoluteUri : new Uri(new Uri(web + "/"), rs.Headers.Location).AbsoluteUri);
            string tag = TagOfRedirect(location);
            if (tag == null) return null;      // (no release yet)
            return await ByTagAsync(tag, cancel);
        }

        /// <summary>the release of a tag, through github.com's download address; null: no such release, or one without a manifest</summary>
        public static async Task<Release> ByTagAsync(string tag, CancellationToken cancel = default)
        {
            string web = WebBase + "/" + Repo;
            string dl = web + "/releases/download/" + Uri.EscapeDataString(tag) + "/";
            byte[] json;
            try { json = await GetAsync(dl + ManifestName, cancel); }
            catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }   // (a release without the manifest)
            var r = ParseManifest(System.Text.Encoding.UTF8.GetString(json), name => dl + Uri.EscapeDataString(name));
            r.Tag = tag;
            r.Page = web + "/releases/tag/" + Uri.EscapeDataString(tag);
            return r;
        }

        static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancel) =>
            JsonDocument.Parse(await GetAsync(url, cancel, "application/vnd.github+json"));

        static async Task<Release> FromGitHubAsync(JsonDocument rel, CancellationToken cancel)
        {
            using (rel)
            {
                var root = rel.RootElement;
                var assets = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var a in root.GetProperty("assets").EnumerateArray())
                    assets[a.GetProperty("name").GetString()] = a.GetProperty("browser_download_url").GetString();
                if (!assets.TryGetValue(ManifestName, out var info)) return null;      // (an older release, or another kind: the runtime's, EOS's)
                var r = ParseManifest(System.Text.Encoding.UTF8.GetString(await GetAsync(info, cancel)), name => assets.TryGetValue(name, out var u) ? u : null);
                r.Tag = root.GetProperty("tag_name").GetString();
                r.Page = root.TryGetProperty("html_url", out var h) ? h.GetString() : null;
                r.PreRelease = root.TryGetProperty("prerelease", out var p) && p.GetBoolean();
                return r;
            }
        }

        /// <summary>opensmash-release.json; url(name) gives a listed file's download address</summary>
        public static Release ParseManifest(string json, Func<string, string> url)
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            if (root.TryGetProperty("schema", out var schema) && schema.GetInt32() > 1)
                throw new InvalidDataException("this release needs a newer launcher (manifest schema " + schema.GetInt32() + ")");
            string commit = Str(root, "commit");
            if (commit == null || commit.Length != 40 || !commit.All(Uri.IsHexDigit)) throw new InvalidDataException("the release manifest has no commit");
            var r = new Release
            {
                Version = SemVer.Parse(Str(root, "version")),
                Commit = commit.ToLowerInvariant(),
                Channel = Str(root, "channel") ?? "stable",
                Lobby = Str(root, "lobby"),
                MinClientLevel = root.TryGetProperty("min_client_level", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 0,
                GameBuild = Str(root, "game_build") is { } gb && (gb == "none" || gb == "runtime" || gb == "recompile") ? gb : null,
                GameBuildMinutes = root.TryGetProperty("game_build_minutes", out var gm) && gm.ValueKind == JsonValueKind.Number && gm.TryGetInt32(out int gmi) && gmi > 0 && gmi < 1000 ? gmi : 0,
            };
            Files(root, "launcher", r.Launcher, url);
            Files(root, "runtime", r.Runtime, url);
            if (root.TryGetProperty("icons", out var icons) && icons.ValueKind == JsonValueKind.Object) r.Icons = File1(icons, url);
            if (root.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object) r.Source = File1(source, url);
            return r;
        }

        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static void Files(JsonElement root, string name, Dictionary<string, ReleaseFile> into, Func<string, string> url)
        {
            if (!root.TryGetProperty(name, out var set) || set.ValueKind != JsonValueKind.Object) return;
            foreach (var p in set.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object && File1(p.Value, url) is { } f) into[p.Name] = f;
        }

        /// <summary>one listed file {"file", "sha256"}, or null (a name with a path in it, no SHA-256)</summary>
        static ReleaseFile File1(JsonElement e, Func<string, string> url)
        {
            string file = Str(e, "file"), sha = Str(e, "sha256");
            if (file == null || sha == null || file.Contains('/') || file.Contains('\\') || file.Contains("..")) return null;
            return new ReleaseFile { File = file, Sha256 = sha.ToLowerInvariant(), Url = url(file) };
        }

        /// <summary>this launcher's platform key in the manifest</summary>
        public static string Platform =>
            (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux") + "-" +
            System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
    }
}
