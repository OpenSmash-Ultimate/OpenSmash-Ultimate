// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena's latest release (the hand-off contract, section 1), for the Ranked card's Install and Update:
// - GitHub's API: GET https://api.github.com/repos/SSBUArena/ssbu-arena/releases/latest. When it does not answer (its limit is
//   60 requests an hour per address, easily reached at a tournament): github.com/<repo>/releases/latest, which redirects to
//   .../releases/tag/<tag>; the assets are then at .../releases/download/<tag>/<name>. SSBU Arena's own launcher does the same.
// - the assets read: arena-release.json ({"version", "commit", "launcher": {"file", "sha256"}, ...}) and SHA256SUMS
//   ("<sha256>  <name>" lines). SSBU-Arena.exe is downloaded only by DownloadExeAsync: to a temporary name, its SHA-256
//   compared with the SHA256SUMS line (arena-release.json's launcher.sha256 for a release without SHA256SUMS; the API's asset
//   digest, when there, must agree too). Only a match is renamed to SSBU-Arena.exe; anything else is deleted, never run.
// - on macOS and Linux "the exe" is an archive instead, the one arena-release.json's "cli" names for this system
//   ("cli": {"macos": {"file", "sha256"}, "linux": {...}}): checked the same way, unpacked, and its tools/arena_cli/arena.py is what
//   is run. A release that names none for this system: NotHere.
// - read at most once an hour (10 minutes after a failure): the answer is kept in <cache>\release.json, and an older copy is
//   still used when GitHub does not answer.
// Tests: OPENSMASH_ARENA_RELEASE_DIR=<folder> reads arena-release.json, SHA256SUMS and SSBU-Arena.exe from a folder;
// OPENSMASH_ARENA_REPO, OPENSMASH_ARENA_API and OPENSMASH_ARENA_WEB replace the repository and GitHub's two addresses.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core.Arena
{
    public sealed class ArenaRelease
    {
        public string Tag, Page, Commit;
        public SemVer Version;
        /// <summary>SSBU-Arena.exe's download address (macOS, Linux: the archive's)</summary>
        public string ExeUrl;
        /// <summary>the name of that file, as SHA256SUMS and GitHub have it</summary>
        public string File = ArenaReleases.ExeName;
        /// <summary>the release has nothing for this system</summary>
        public bool NotHere;
        /// <summary>the exe's SHA-256 from SHA256SUMS, from arena-release.json (launcher.sha256) and from GitHub's API (the asset's
        /// digest); lower-case hex, null when that source does not have it</summary>
        public string SumsSha256, ManifestSha256, Digest;
        /// <summary>(arena-release.json "required" / "min_protocol", when a release has them) the update is needed to play</summary>
        public bool Required;
        public int MinProtocol;
        /// <summary>when GitHub was asked (UTC)</summary>
        public DateTime CheckedUtc;
        /// <summary>the copy kept in the cache, not asked of GitHub now</summary>
        public bool FromCache;

        /// <summary>the SHA-256 the download must have: SHA256SUMS', else arena-release.json's</summary>
        public string ExpectedSha256 => SumsSha256 ?? ManifestSha256;
    }

    public static class ArenaReleases
    {
        public const string ManifestName = "arena-release.json", SumsName = "SHA256SUMS", ExeName = "SSBU-Arena.exe";
        public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1), AfterFailure = TimeSpan.FromMinutes(10);
        static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(20);

        /// <summary>this system as arena-release.json names it; null: Windows</summary>
        public static string SystemName => OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : null;

        static string Env(string n) { string v = Environment.GetEnvironmentVariable(n); return string.IsNullOrWhiteSpace(v) ? null : v.Trim(); }
        public static string Repo => Env("OPENSMASH_ARENA_REPO") ?? "SSBUArena/ssbu-arena";
        static string Api => (Env("OPENSMASH_ARENA_API") ?? "https://api.github.com").TrimEnd('/');
        static string Web => (Env("OPENSMASH_ARENA_WEB") ?? "https://github.com").TrimEnd('/');

        static string CacheFile(string cacheDir) => Path.Combine(cacheDir, "release.json");
        static string FailFile(string cacheDir) => Path.Combine(cacheDir, "release_failed.txt");

        /// <summary>the latest release: the cached one when it was read less than an hour ago (unless force), else asked of
        /// GitHub (API, then github.com's page). Null: the repository has no release with arena-release.json. Throws when
        /// GitHub does not answer; Cached(cacheDir) then still has the last answer, if any.</summary>
        /// <param name="system">whose download: null = Windows, "macos", "linux"</param>
        public static async Task<ArenaRelease> LatestAsync(string cacheDir, bool force = false, Action<string> log = null, HttpClient http = null, CancellationToken cancel = default, string system = null)
        {
            http ??= Releases.Http;
            var cached = Cached(cacheDir);
            var now = DateTime.UtcNow;
            if (!force && cached != null && now - cached.CheckedUtc < CheckEvery && now >= cached.CheckedUtc) return cached;
            if (!force && LastFailure(cacheDir) is (DateTime at, string why) && now - at < AfterFailure && now >= at)
                throw new HttpRequestException("GitHub did not answer a moment ago (" + why + "): not asked again yet");
            ArenaRelease r;
            string local = Env("OPENSMASH_ARENA_RELEASE_DIR");
            try
            {
                if (local != null) r = FromFolder(local, system);
                else
                {
                    try { r = await FromApiAsync(http, cancel, system); }
                    catch (Exception e) when (!cancel.IsCancellationRequested && (e is HttpRequestException || e is TaskCanceledException || e is JsonException || e is InvalidDataException))
                    {
                        log?.Invoke("SSBU Arena release: GitHub's API did not answer (" + e.Message + "): asking github.com's releases/latest page");
                        r = await FromPageAsync(http, cancel, system);
                    }
                }
            }
            catch (Exception e) when (!cancel.IsCancellationRequested && (e is HttpRequestException || e is TaskCanceledException || e is JsonException || e is InvalidDataException || e is IOException))
            {
                Remember(FailFile(cacheDir), now.ToString("o") + " " + e.Message.Replace('\n', ' '));
                throw;
            }
            if (r != null)
            {
                r.CheckedUtc = now;
                Save(cacheDir, r);
            }
            try { File.Delete(FailFile(cacheDir)); } catch { }
            log?.Invoke("SSBU Arena release: " + (r == null ? "none with " + ManifestName : r.Tag + " (" + r.Version + ")"));
            return r;
        }

        static (DateTime, string)? LastFailure(string cacheDir)
        {
            try
            {
                string f = FailFile(cacheDir);
                if (!File.Exists(f)) return null;
                string s = File.ReadAllText(f).Trim();
                int sp = s.IndexOf(' ');
                if (sp > 0 && DateTime.TryParse(s.Substring(0, sp), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
                    return (at.ToUniversalTime(), s.Substring(sp + 1));
            }
            catch { }
            return null;
        }

        static void Remember(string file, string text)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllText(file, text + "\n"); } catch { }
        }

        static async Task<byte[]> GetAsync(HttpClient http, string url, CancellationToken cancel, string accept = null)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsFile) return await File.ReadAllBytesAsync(u.LocalPath, cancel);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(AskTimeout);
            using var rq = new HttpRequestMessage(HttpMethod.Get, url);
            if (accept != null) rq.Headers.Accept.ParseAdd(accept);
            using var rs = await http.SendAsync(rq, cts.Token);
            rs.EnsureSuccessStatusCode();
            return await rs.Content.ReadAsByteArrayAsync(cts.Token);
        }

        static async Task<ArenaRelease> FromApiAsync(HttpClient http, CancellationToken cancel, string system)
        {
            using var d = JsonDocument.Parse(await GetAsync(http, Api + "/repos/" + Repo + "/releases/latest", cancel, "application/vnd.github+json"));
            var root = d.RootElement;
            var urls = new Dictionary<string, string>(StringComparer.Ordinal);
            var digests = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                string name = Str(a, "name"), url = Str(a, "browser_download_url"), digest = Str(a, "digest");
                if (name == null || url == null) continue;
                urls[name] = url;
                if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) digests[name] = digest.Substring(7).ToLowerInvariant();
            }
            if (!urls.TryGetValue(ManifestName, out var info)) return null;      // (a release without it: none for OpenSmash)
            var r = ParseManifest(Encoding.UTF8.GetString(await GetAsync(http, info, cancel)), name => urls.TryGetValue(name, out var u) ? u : null, system);
            r.Tag = Str(root, "tag_name");
            r.Page = Str(root, "html_url");
            if (urls.TryGetValue(SumsName, out var sums)) r.SumsSha256 = Sum(ParseSums(Encoding.UTF8.GetString(await GetAsync(http, sums, cancel))), r.File);
            r.Digest = digests.TryGetValue(r.File, out var dg) ? dg : null;
            return r;
        }

        /// <summary>github.com/&lt;repo&gt;/releases/latest: its redirect names the tag (to .../releases when there is none: null)</summary>
        static async Task<ArenaRelease> FromPageAsync(HttpClient http, CancellationToken cancel, string system)
        {
            string page = Web + "/" + Repo + "/releases/latest";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(AskTimeout);
            using var rq = new HttpRequestMessage(HttpMethod.Head, page);
            using var rs = await http.SendAsync(rq, cts.Token);
            rs.EnsureSuccessStatusCode();
            var to = rs.RequestMessage?.RequestUri ?? new Uri(page);
            var m = System.Text.RegularExpressions.Regex.Match(to.AbsolutePath, "/releases/tag/([^/]+)/?$");
            if (!m.Success)
            {
                if (to.AbsolutePath.TrimEnd('/').EndsWith("/releases", StringComparison.Ordinal)) return null;
                throw new HttpRequestException("github.com's releases/latest did not lead to a release (" + to.AbsolutePath + ")");
            }
            string tag = Uri.UnescapeDataString(m.Groups[1].Value);
            string dl = Web + "/" + Repo + "/releases/download/" + Uri.EscapeDataString(tag) + "/";
            byte[] info;
            try { info = await GetAsync(http, dl + ManifestName, cancel); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
            var r = ParseManifest(Encoding.UTF8.GetString(info), name => dl + Uri.EscapeDataString(name), system);
            r.Tag = tag;
            r.Page = Web + "/" + Repo + "/releases/tag/" + Uri.EscapeDataString(tag);
            try { r.SumsSha256 = Sum(ParseSums(Encoding.UTF8.GetString(await GetAsync(http, dl + SumsName, cancel))), r.File); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }      // (a release from before SHA256SUMS)
            return r;
        }

        static ArenaRelease FromFolder(string dir, string system)
        {
            var r = ParseManifest(File.ReadAllText(Path.Combine(dir, ManifestName)), name => new Uri(Path.GetFullPath(Path.Combine(dir, name))).AbsoluteUri, system);
            r.Tag = "v" + r.Version;
            r.Page = dir;
            string sums = Path.Combine(dir, SumsName);
            if (File.Exists(sums)) r.SumsSha256 = Sum(ParseSums(File.ReadAllText(sums)), r.File);
            return r;
        }

        /// <summary>arena-release.json; url(name) is a listed file's download address</summary>
        public static ArenaRelease ParseManifest(string json, Func<string, string> url, string system = null)
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException(ManifestName + " is not an object");
            if (!SemVer.TryParse(Str(root, "version"), out var v)) throw new InvalidDataException(ManifestName + " has no version");
            var r = new ArenaRelease { Version = v, Commit = Str(root, "commit")?.ToLowerInvariant() };
            string file = system == null ? ExeName : null;
            if (root.TryGetProperty(system == null ? "launcher" : "cli", out var all) && all.ValueKind == JsonValueKind.Object
                && (system == null ? all : all.TryGetProperty(system, out var own) ? own : default) is { ValueKind: JsonValueKind.Object } l)
            {
                string f = Str(l, "file");
                if (f != null && f.IndexOfAny(new[] { '/', '\\', ':' }) < 0 && !f.Contains("..")) file = f;
                r.ManifestSha256 = Hex(Str(l, "sha256"));
            }
            r.NotHere = file == null;
            r.File = file ?? ExeName;
            r.ExeUrl = file == null ? null : url(file);
            r.Required = root.TryGetProperty("required", out var q) && q.ValueKind == JsonValueKind.True;
            r.MinProtocol = root.TryGetProperty("min_protocol", out var mp) && mp.ValueKind == JsonValueKind.Number && mp.TryGetInt32(out int n) ? n : 0;
            return r;
        }

        /// <summary>SHA256SUMS ("&lt;sha256&gt;  &lt;name&gt;", or "&lt;sha256&gt; *&lt;name&gt;"): name -> lower-case hex</summary>
        public static Dictionary<string, string> ParseSums(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim();
                int sp = line.IndexOf(' ');
                if (sp != 64) continue;
                string sha = Hex(line.Substring(0, 64)), name = line.Substring(sp).Trim().TrimStart('*');
                if (sha != null && name.Length > 0) d[name] = sha;
            }
            return d;
        }

        static string Sum(Dictionary<string, string> sums, string name) => sums.TryGetValue(name, out var s) ? s : null;

        static string Hex(string s) => s != null && s.Length == 64 && s.All(Uri.IsHexDigit) ? s.ToLowerInvariant() : null;

        static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // ---- the cache: <cacheDir>\release.json
        public static ArenaRelease Cached(string cacheDir)
        {
            try
            {
                string f = CacheFile(cacheDir);
                if (!File.Exists(f)) return null;
                using var d = JsonDocument.Parse(File.ReadAllText(f));
                var e = d.RootElement;
                if (!SemVer.TryParse(Str(e, "version"), out var v)) return null;
                return new ArenaRelease
                {
                    Tag = Str(e, "tag"), Page = Str(e, "page"), Commit = Str(e, "commit"), Version = v, ExeUrl = Str(e, "exe_url"),
                    SumsSha256 = Hex(Str(e, "sums_sha256")), ManifestSha256 = Hex(Str(e, "manifest_sha256")), Digest = Hex(Str(e, "digest")),
                    File = Str(e, "file") ?? ExeName, NotHere = e.TryGetProperty("not_here", out var nh) && nh.ValueKind == JsonValueKind.True,
                    Required = e.TryGetProperty("required", out var q) && q.ValueKind == JsonValueKind.True,
                    MinProtocol = e.TryGetProperty("min_protocol", out var mp) && mp.TryGetInt32(out int n) ? n : 0,
                    CheckedUtc = DateTime.TryParse(Str(e, "checked"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at.ToUniversalTime() : DateTime.MinValue,
                    FromCache = true,
                };
            }
            catch { return null; }
        }

        static void Save(string cacheDir, ArenaRelease r)
        {
            try
            {
                Directory.CreateDirectory(cacheDir);
                var o = new Dictionary<string, object>
                {
                    ["checked"] = r.CheckedUtc.ToString("o"), ["tag"] = r.Tag, ["page"] = r.Page, ["version"] = r.Version.ToString(), ["commit"] = r.Commit,
                    ["exe_url"] = r.ExeUrl, ["sums_sha256"] = r.SumsSha256, ["manifest_sha256"] = r.ManifestSha256, ["digest"] = r.Digest,
                    ["required"] = r.Required, ["min_protocol"] = r.MinProtocol,
                    ["file"] = r.File, ["not_here"] = r.NotHere,
                };
                string f = CacheFile(cacheDir);
                File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(o));
                File.Move(f + ".tmp", f, true);
            }
            catch { }
        }

        // ---- the download

        /// <summary>null when bytes are the release's SSBU-Arena.exe, else why not (each SHA-256 the release has must agree)</summary>
        public static string Mismatch(ArenaRelease r, byte[] bytes)
        {
            string want = r?.ExpectedSha256;
            if (want == null) return "the release lists no SHA-256 for " + r?.File;
            string have = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            foreach (var (what, sha) in new[] { (SumsName, r.SumsSha256), (ManifestName, r.ManifestSha256), ("GitHub's digest", r.Digest) })
                if (sha != null && sha != have) return "it does not match its SHA-256 in " + what;
            return null;
        }

        /// <summary>a file's bytes (https, or a local file: OPENSMASH_ARENA_RELEASE_DIR's), with its progress 0..1</summary>
        static async Task<byte[]> GetFileAsync(HttpClient http, string url, IProgress<double> progress, CancellationToken cancel)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsFile) return await File.ReadAllBytesAsync(u.LocalPath, cancel);
            using var rq = new HttpRequestMessage(HttpMethod.Get, url);
            return await Releases.ReadAsync(http, rq, cancel, progress);
        }

        /// <summary>the release's SSBU-Arena.exe in &lt;cacheDir&gt;\exe\&lt;tag&gt;\ (kept and used again while its SHA-256 matches),
        /// downloaded to a temporary name and checked first. Throws InvalidDataException ("download damaged") when it does not
        /// match: that file is deleted, never run.</summary>
        public static async Task<string> DownloadExeAsync(ArenaRelease r, string cacheDir, IProgress<double> progress = null, HttpClient http = null, CancellationToken cancel = default)
        {
            if (r?.ExeUrl == null) throw new InvalidDataException("the release has no " + (r?.File ?? ExeName));
            string tag = new string((r.Tag ?? "v" + r.Version).Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_').ToArray());
            string all = Path.Combine(cacheDir, "exe"), dir = Path.Combine(all, tag), exe = Path.Combine(dir, r.File), tmp = exe + ".download";
            Directory.CreateDirectory(dir);
            try { if (File.Exists(exe) && Mismatch(r, await File.ReadAllBytesAsync(exe, cancel)) == null) return exe; } catch (IOException) { }
            byte[] b = await GetFileAsync(http ?? Releases.Http, r.ExeUrl, progress, cancel);
            await File.WriteAllBytesAsync(tmp, b, cancel);
            string bad = Mismatch(r, b);
            if (bad != null)
            {
                try { File.Delete(tmp); } catch { }
                throw new InvalidDataException("SSBU Arena's download is damaged (" + bad + "): try again");
            }
            InstallFiles.Move(tmp, exe, null, cancel, true);   // (an antivirus reading it: tried again)
            foreach (string old in Directory.GetDirectories(all).Where(x => !string.Equals(x, dir, StringComparison.OrdinalIgnoreCase)))
                try { Directory.Delete(old, true); } catch { }      // (an older release's copy; one still running stays)
            return exe;
        }

        /// <summary>(macOS, Linux) the archive DownloadExeAsync gave, unpacked beside itself, and the program in it: made anew at every
        /// install and update (seconds), so that nothing changed meanwhile is ever run. Throws InvalidDataException when it is not in it.</summary>
        public static string Unpack(string archive, CancellationToken cancel = default)
        {
            string dir = Path.Combine(Path.GetDirectoryName(archive), "src");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            using (var f = File.OpenRead(archive))
            using (var z = new System.IO.Compression.GZipStream(f, System.IO.Compression.CompressionMode.Decompress))
            using (var tar = new System.Formats.Tar.TarReader(z))
                while (tar.GetNextEntry() is { } e)
                {
                    cancel.ThrowIfCancellationRequested();
                    string to = Path.GetFullPath(Path.Combine(dir, e.Name));
                    if (to != dir && !to.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !to.TrimEnd('/', '\\').Equals(dir, StringComparison.Ordinal))
                        throw new InvalidDataException("SSBU Arena's archive has a file outside its folder: " + e.Name);
                    if (e.EntryType is System.Formats.Tar.TarEntryType.Directory) { Directory.CreateDirectory(to); continue; }
                    if (e.EntryType is not (System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.V7RegularFile)) continue;   // (never a link)
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    e.ExtractToFile(to, true);
                }
            string cli = Path.Combine(dir, "tools", "arena_cli", "arena.py");
            return File.Exists(cli) ? cli : throw new InvalidDataException("SSBU Arena's archive has no tools/arena_cli/arena.py");
        }
    }
}
