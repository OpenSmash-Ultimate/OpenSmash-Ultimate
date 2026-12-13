// SPDX-License-Identifier: GPL-3.0-or-later
// Notices: short messages from the OpenSmash team, the launcher's news, without a new release. The launcher lists them on
// its news page (the NEWS tab of the home page) and opens that page by itself, once, on the first one not seen yet.
// They are read from one JSON file of the repository's main branch (NoticesFile, notices/launcher.json), served by GitHub as
// plain text: changing a notice is a commit to main, reviewed as any other. The launcher asks for it once per start.
//   {"schema": 1,
//    "notices": [{"id": "ranked-on-arena", "title": "...", "subtitle": "...", "text": "...", "image": "images/ranked-on-arena.png",
//                 "button": "Open SSBU Arena", "url": "https://ssbuarena.com/", "page": "ranked",
//                 "from": "2026-12-10T00:00:00Z", "until": "2027-03-01T00:00:00Z"}]}
// Only text and one button are taken from it, nothing that runs: the title and the text are drawn as plain text (control
// characters taken out, lengths capped), and the link is kept only when it is https to one of AllowedLinks's sites (this
// list is in the launcher, the file cannot widen it). "page" names a page of the launcher from a fixed list (Pages); the
// button opens it, else the link. A notice with a link elsewhere, an id that is not a short slug, or no text, is dropped
// whole. "from"/"until" (optional, UTC) bound when it may be shown. "image" (optional) is a PNG next to the file, under
// notices/images/ (ImagePattern: a plain name, no folder above), read from the same place as the file (ImageSource) and
// drawn as a picture only (MaxImageBytes, MaxImageSide); a name that breaks the rule leaves the notice without a picture.
// Each notice opens the news page once: its id goes into config\notices_seen.txt when it is shown, and it does not open the
// page again (a new message needs a new id); it stays on the news page while inside its dates. One a start, the first one
// not seen yet, in the file's order; the news page lists them in that order too (newest first, by the file's convention).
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
        public string Id = "", Title = "", Subtitle = "", Text = "", Button = "", Url = "", Page = "", Image = "";
        public DateTime? From, Until;
        /// <summary>a button besides OK: a page of the launcher (Notices.Pages) or a link to one of our sites</summary>
        public bool HasLink => Url.Length > 0 || Page.Length > 0;
    }

    public static class Notices
    {
        public const string Variable = "OPENSMASH_NOTICES_URL";
        public const string NoticesFile = "notices/launcher.json";
        public const string SeenFile = "notices_seen.txt";
        /// <summary>the posts the player opened on purpose (NEWS here, Y on the game's main menu: runtime/gpu_news.c), not just
        /// shown by themselves (this page opening once, the game's start popup): the red lights stay until then</summary>
        public const string ReadFile = "news_read.txt";
        public const int MaxTitle = 80, MaxSubtitle = 80, MaxText = 600, MaxButton = 32, MaxNotices = 20, MaxBytes = 64 * 1024;
        public const int MaxImageBytes = 512 * 1024, MaxImageSide = 2048;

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
        static readonly Regex ImagePattern = new Regex("^images/[a-z0-9][a-z0-9_-]{0,63}\\.png$");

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
                        Subtitle = Clean(Str(e, "subtitle"), MaxSubtitle, false),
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
                    string image = Str(e, "image");
                    if (ImagePattern.IsMatch(image)) n.Image = image;   // (any other name: no picture, the notice kept)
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
        public static void MarkSeen(string file, string id) => Add(file, id, "# launcher notices already shown (OpenSmash.Core/Notices.cs): one id a line\n");

        /// <summary>the id written as read (ReadFile; Seen reads that file too)</summary>
        public static void MarkRead(string file, string id) => Add(file, id, "# news posts the player opened (OpenSmash.Core/Notices.cs ReadFile): one id a line\n");

        static void Add(string file, string id, string head)
        {
            try
            {
                if (Seen(file).Contains(id)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)));
                if (!File.Exists(file)) File.WriteAllText(file, head);
                File.AppendAllText(file, id + "\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static bool Live(Notice n, DateTime nowUtc) => (n.From == null || nowUtc >= n.From) && (n.Until == null || nowUtc < n.Until);

        /// <summary>the notice to show now: the first one not seen, inside its dates; null when none</summary>
        public static Notice Next(IEnumerable<Notice> notices, ISet<string> seen, DateTime nowUtc) =>
            notices.FirstOrDefault(n => !seen.Contains(n.Id) && Live(n, nowUtc));

        /// <summary>the news page's posts: the notices inside their dates, in the file's order</summary>
        public static List<Notice> Current(IEnumerable<Notice> notices, DateTime nowUtc) => notices.Where(n => Live(n, nowUtc)).ToList();

        /// <summary>where a notice's picture is read: next to the notices file (Source), a local path when that is a file;
        /// "" for a name ImagePattern refuses</summary>
        public static string ImageSource(string image, string source = null)
        {
            source ??= Source;
            if (!ImagePattern.IsMatch(image ?? "")) return "";
            if (File.Exists(source)) return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source)), image.Replace('/', Path.DirectorySeparatorChar));
            return Uri.TryCreate(source, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? new Uri(u, image).AbsoluteUri : "";
        }

        /// <summary>true when the bytes are a PNG whose header says MaxImageSide or less each way (read before decoding: a
        /// small file can declare a huge picture); anything else (another format, a broken header) is refused</summary>
        public static bool PngFits(byte[] b)
        {
            if (b == null || b.Length < 24) return false;
            byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            for (int i = 0; i < 8; i++) if (b[i] != sig[i]) return false;
            if (b[12] != (byte)'I' || b[13] != (byte)'H' || b[14] != (byte)'D' || b[15] != (byte)'R') return false;
            long w = (long)b[16] << 24 | (long)b[17] << 16 | (long)b[18] << 8 | b[19];
            long h = (long)b[20] << 24 | (long)b[21] << 16 | (long)b[22] << 8 | b[23];
            return w >= 8 && h >= 8 && w <= MaxImageSide && h <= MaxImageSide;
        }

        /// <summary>a notice's picture as bytes (MaxImageBytes at most, a PNG that PngFits), null when it cannot be read or is
        /// anything else; the caller decodes it and drops it when that fails</summary>
        public static async Task<byte[]> FetchImage(HttpClient http, string image, CancellationToken cancel, string source = null)
        {
            string from = ImageSource(image, source);
            if (from.Length == 0) return null;
            try
            {
                if (!from.StartsWith("https://", StringComparison.Ordinal))
                {
                    var info = new FileInfo(from);
                    if (!info.Exists || info.Length > MaxImageBytes) return null;
                    byte[] file = await File.ReadAllBytesAsync(from, cancel).ConfigureAwait(false);
                    return PngFits(file) ? file : null;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var r = await http.GetAsync(from, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!r.IsSuccessStatusCode || r.Content.Headers.ContentLength > MaxImageBytes) return null;
                byte[] body = await r.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                return body.Length <= MaxImageBytes && PngFits(body) ? body : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException
                                      or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return null; }
        }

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
