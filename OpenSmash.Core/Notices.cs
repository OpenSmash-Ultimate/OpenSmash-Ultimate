// SPDX-License-Identifier: GPL-3.0-or-later
// Notices: short messages from the OpenSmash team that the launcher shows once, at start, without a new release.
// They are read from one JSON file of the repository's main branch (NoticesFile, notices/launcher.json), served by GitHub as
// plain text: changing a notice is a commit to main, reviewed as any other. The launcher asks for it once per start.
//   {"schema": 1,
//    "notices": [{"id": "ranked-on-arena", "title": "...", "text": "...",
//                 "button": "Open SSBU Arena", "url": "https://ssbuarena.com/", "page": "ranked",
//                 "from": "2026-12-10T00:00:00Z", "until": "2027-03-01T00:00:00Z"}]}
// Only text and one button are taken from it, nothing that runs: the title and the text are drawn as plain text (control
// characters taken out, lengths capped), and the link is kept only when it is https to one of AllowedLinks's sites (this
// list is in the launcher, the file cannot widen it). "page" names a page of the launcher from a fixed list (Pages); the
// button opens it, else the link. A notice with a link elsewhere, an id that is not a short slug, or no text, is dropped
// whole. "from"/"until" (optional, UTC) bound when it may be shown.
// Each notice is shown once: its id goes into config\notices_seen.txt when it is shown, and it never comes back (a new
// message needs a new id). One notice a start, the first one not seen yet, in the file's order.
// Tests: OPENSMASH_NOTICES_URL=<https URL or a local file> reads the notices from there instead.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class Notice
    {
        public string Id = "", Title = "", Text = "", Button = "", Url = "", Page = "";
        public DateTime? From, Until;
        /// <summary>a button besides OK: a page of the launcher (Notices.Pages) or a link to one of our sites</summary>
        public bool HasLink => Url.Length > 0 || Page.Length > 0;
    }

    public static class Notices
    {
        public const string Variable = "OPENSMASH_NOTICES_URL";
        public const string NoticesFile = "notices/launcher.json";
        public const string SeenFile = "notices_seen.txt";
        public const int MaxTitle = 80, MaxText = 600, MaxButton = 32, MaxNotices = 20, MaxBytes = 64 * 1024;

        /// <summary>where the notices are read: the repository's main branch (OPENSMASH_REPO's for a fork), or OPENSMASH_NOTICES_URL</summary>
        public static string Source
        {
            get
            {
                string v = Environment.GetEnvironmentVariable(Variable);
                return string.IsNullOrWhiteSpace(v) ? $"https://raw.githubusercontent.com/{Releases.Repo}/main/{NoticesFile}" : v.Trim();
            }
        }

        // The sites a notice may link to: ours. https only; a host given as ".name" takes its subdomains too; a path, when
        // given, must start the link's path.
        static readonly (string Host, string Path)[] AllowedLinks =
        {
            ("opensmashultimate.com", ""), (".opensmashultimate.com", ""),
            ("ssbuarena.com", ""), (".ssbuarena.com", ""),
            ("github.com", "/OpenSmash-Ultimate/"), ("github.com", "/SSBUArena/"),
            ("denkishi.github.io", "/opensmash-site/"),
            ("discord.gg", "/pkgyYGf3YB"),
        };

        /// <summary>the link as it may be opened (https, one of our sites, no user name or odd port), else ""</summary>
        public static string SafeLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 300) return "";
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return "";
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || u.UserInfo.Length > 0) return "";
            string host = u.IdnHost.ToLowerInvariant();
            foreach (var (h, p) in AllowedLinks)
            {
                bool hostOk = h.StartsWith(".") ? host.EndsWith(h, StringComparison.Ordinal) && host.Length > h.Length : host == h;
                if (hostOk && (p.Length == 0 || u.AbsolutePath.StartsWith(p, StringComparison.Ordinal))) return u.AbsoluteUri;
            }
            return "";
        }

        /// <summary>text as it is drawn: control characters out (a line break kept), blanks trimmed, at most `max` characters</summary>
        public static string Clean(string text, int max, bool lines)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder();
            foreach (char c in text.Replace("\r\n", "\n"))
            {
                if (c == '\n') sb.Append(lines ? '\n' : ' ');
                else if (c == '\t') sb.Append(' ');
                else if (char.IsControl(c) || (c >= '‪' && c <= '‮') || (c >= '⁦' && c <= '⁩')) { }   // (and the direction overrides)
                else sb.Append(c);
            }
            string s = Regex.Replace(sb.ToString(), "\n{3,}", "\n\n").Trim();
            return s.Length > max ? s.Substring(0, max - 1).TrimEnd() + "…" : s;
        }

        /// <summary>the launcher pages a notice's button may open ("page"), a fixed list: "ranked" = the Play page's RANKED ·
        /// SSBU ARENA card</summary>
        public static readonly string[] Pages = { "ranked" };

        static readonly Regex IdPattern = new Regex("^[a-z0-9][a-z0-9._-]{0,63}$");

        static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        static DateTime? Time(JsonElement e, string name)
        {
            string s = Str(e, name);
            return s.Length > 0 && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTime?)null;
        }

        /// <summary>the notices of the file, the ones that break a rule left out; empty when the text is not the file</summary>
        public static List<Notice> Parse(string json)
        {
            var list = new List<Notice>();
            if (string.IsNullOrEmpty(json) || json.Length > MaxBytes) return list;
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out int version) || version != 1) return list;
                if (!root.TryGetProperty("notices", out var all) || all.ValueKind != JsonValueKind.Array) return list;
                var ids = new HashSet<string>();
                foreach (var e in all.EnumerateArray())
                {
                    if (list.Count >= MaxNotices) break;
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    var n = new Notice
                    {
                        Id = Str(e, "id"),
                        Title = Clean(Str(e, "title"), MaxTitle, false),
                        Text = Clean(Str(e, "text"), MaxText, true),
                        From = Time(e, "from"),
                        Until = Time(e, "until"),
                    };
                    if (!IdPattern.IsMatch(n.Id) || !ids.Add(n.Id) || n.Text.Length == 0) continue;
                    string url = Str(e, "url");
                    if (url.Length > 0)
                    {
                        n.Url = SafeLink(url);
                        if (n.Url.Length == 0) continue;   // (a link to anywhere else: the whole notice is dropped)
                    }
                    string page = Str(e, "page");
                    if (Pages.Contains(page)) n.Page = page;   // (a page this launcher does not know: no button for it, the link if any)
                    if (n.HasLink)
                    {
                        n.Button = Clean(Str(e, "button"), MaxButton, false);
                        if (n.Button.Length == 0) n.Button = "Open";
                    }
                    list.Add(n);
                }
            }
            catch (JsonException) { }
            return list;
        }

        /// <summary>the ids already shown here (config\notices_seen.txt: one a line)</summary>
        public static HashSet<string> Seen(string file)
        {
            var seen = new HashSet<string>();
            try
            {
                if (File.Exists(file))
                    foreach (string line in File.ReadAllLines(file))
                        if (line.Trim().Length > 0 && !line.TrimStart().StartsWith("#")) seen.Add(line.Trim());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return seen;
        }

        /// <summary>the id written as shown (before it is drawn: a launcher closed while it shows does not show it again)</summary>
        public static void MarkSeen(string file, string id)
        {
            try
            {
                if (Seen(file).Contains(id)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)));
                if (!File.Exists(file)) File.WriteAllText(file, "# launcher notices already shown (OpenSmash.Core/Notices.cs): one id a line\n");
                File.AppendAllText(file, id + "\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>the notice to show now: the first one not seen, inside its dates; null when none</summary>
        public static Notice Next(IEnumerable<Notice> notices, ISet<string> seen, DateTime nowUtc) =>
            notices.FirstOrDefault(n => !seen.Contains(n.Id) && (n.From == null || nowUtc >= n.From) && (n.Until == null || nowUtc < n.Until));

        /// <summary>the notices file's text from Source (https, or a local file for tests), null when it cannot be read: no
        /// network, GitHub down, too big, or a source that is neither</summary>
        public static async Task<string> Fetch(HttpClient http, CancellationToken cancel, string source = null)
        {
            source ??= Source;
            try
            {
                if (File.Exists(source))
                {
                    var info = new FileInfo(source);
                    return info.Length <= MaxBytes ? await File.ReadAllTextAsync(source, cancel).ConfigureAwait(false) : null;
                }
                if (!Uri.TryCreate(source, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var r = await http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!r.IsSuccessStatusCode || r.Content.Headers.ContentLength > MaxBytes) return null;
                byte[] body = await r.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                return body.Length <= MaxBytes ? Encoding.UTF8.GetString(body) : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException
                                      or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return null; }
        }
    }
}
