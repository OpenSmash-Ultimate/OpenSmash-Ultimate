// SPDX-License-Identifier: GPL-3.0-or-later
// The news for the game (runtime/gpu_news.c reads it, runtime/gpu_menu.c shows it over the game: the start popup at the main menu): the launcher's current posts (Notices.Current) written into build\work\news\ after it fetched them, so the game
// reads files and asks no server.
//   news.txt   UTF-8, one "key<TAB>value" line a field, an "id" line starts a post; keys id, title, subtitle, text, button,
//              url, page (a launcher page the game's button asks the launcher for: Notices.Pages), image. In values a line break is written "\n" and a backslash "\\"; tabs become blanks.
//   <id>.rgba  a post's card: the post as the game shows it, full screen (LauncherForm.Notices.cs NewsCard: its words,
//              picture and buttons over the page's background, opaque), 16:9 at the monitor's size (CardSize), so the
//              game shows it pixel for pixel; MaxCardW x MaxCardH at most. Its width and height as
//              little-endian u32, then width * height * 4 bytes RGBA (straight alpha). The first MaxCards posts have one.
//              "hit" lines in news.txt (name x y w h cut, in the card's pixels; names act, close, back, fwd) say where its
//              buttons go: slanted, their top edge `cut` to the right of the bottom one. The card has no buttons: the game
//              draws them (and animates the chosen one). The card is "view" pixels high; under it, a strip (MaxStrip at
//              most) of small pictures the game lays over its own drawing, white on clear (the game colours them) unless
//              said: "pic" lines (name x y w h, in the picture's pixels; Pics has the names): each button's words and
//              its second line, the page number, the NEWS tab's word (white with a dark edge) and the pad buttons' letters.
// The game's letters are ASCII and a few others: common typographic punctuation is written as its ASCII look (Plain).
// Only what the launcher already checked is written: the link only when SafeLink keeps it, the page only when it is one
// of Notices.Pages. The game's button asks for the page when there is one (LauncherForm.Notices.cs NewsPageRequest), else
// opens the link. No current posts: an empty news.txt (the game then shows none). A failed
// fetch writes nothing, leaving the last files.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenSmash.Core
{
    public static class NewsExport
    {
        public const int MaxCardW = 3840, MaxCardH = 2160, MaxStrip = 512, MaxCards = 3;

        /// <summary>a card's size for a monitor of w x h pixels: the largest 16:9 that fits it, 1280 x 720 to MaxCardW x MaxCardH</summary>
        public static (int W, int H) CardSize(int w, int h)
        {
            int ch = Math.Min(h, w * 9 / 16);
            ch = Math.Clamp(ch, 720, MaxCardH);
            return (ch * 16 / 9, ch);
        }
        public const string TextFile = "news.txt";

        /// <summary>a button drawn on a card: act (the post's), close, back, fwd (the post before / after)</summary>
        public record Hit(string Name, float X, float Y, float W, float H, float Cut);
        /// <summary>a small picture in the strip under the card (x, y, w, h in the picture's pixels): one of Pics</summary>
        public record Pic(string Name, int X, int Y, int W, int H);
        /// <summary>the strip's pictures: label.NAME / sub.NAME a button's words and second line (NAME a Hit's), page the
        /// "1 / 2", word.news the tab's NEWS, letter.Y / letter.X (the tab's pad button) and letter.A (the chosen button's)</summary>
        public static readonly string[] Pics = { "label.act", "label.back", "label.fwd", "label.close", "sub.act", "sub.back", "sub.fwd", "sub.close",
                                                 "page", "word.news", "letter.Y", "letter.X", "letter.A" };
        /// <summary>a post's card: CardW x CardH RGBA, where its buttons are and its strip's pictures</summary>
        /// (H: the picture's height: View, then the strip)
        public record Card(int W, int H, byte[] Rgba, IReadOnlyList<Hit> Hits, int View, IReadOnlyList<Pic>? Pictures = null);

        /// <summary>build\work\news of a build folder</summary>
        public static string Folder(string buildDir) => Path.Combine(buildDir, "work", "news");

        /// <summary>typographic punctuation as the game's font has it (ASCII); the rest as it is</summary>
        public static string Plain(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\u2018': case '\u2019': case '\u201A': case '\u2032': sb.Append('\''); break;
                    case '\u201C': case '\u201D': case '\u201E': case '\u2033': sb.Append('"'); break;
                    case '\u2013': case '\u2014': case '\u2012': case '\u2212': sb.Append('-'); break;
                    case '\u2026': sb.Append("..."); break;
                    case '\u00B7': case '\u2022': sb.Append('-'); break;
                    case '\u00A0': case '\u2009': case '\u202F': sb.Append(' '); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        static string Escape(string s) =>
            Plain(s).Replace("\\", "\\\\").Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\\n").Replace("\t", " ");

        /// <summary>the game's request for a launcher page (its news button: runtime/gpu_news.c news_open_page), in Folder</summary>
        public const string PageRequestFile = "open_page.txt";

        /// <summary>The page the game asked for (one of Notices.Pages), taken: the file is removed whatever it held. Null when
        /// there is none, it is not a page we know, or it is older than a minute (a request no launcher took at the time is
        /// not acted on at a later start).</summary>
        public static string? TakePageRequest(string folder, DateTime nowUtc)
        {
            string file = Path.Combine(folder, PageRequestFile);
            try
            {
                if (!File.Exists(file)) return null;
                DateTime at = File.GetLastWriteTimeUtc(file);
                string page = File.ReadAllText(file).Trim();
                File.Delete(file);
                if ((nowUtc - at).Duration() > TimeSpan.FromMinutes(1)) return null;   // (or from a clock that was ahead)
                return Array.IndexOf(Notices.Pages, page) >= 0 ? page : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>the picture's file name for a post (its id is a plain slug: Notices' IdPattern)</summary>
        public static string ImageFile(string id) => id + ".rgba";

        /// <summary>news.txt's text for these posts; card gives the card written for a post (null: none)</summary>
        public static string Text(IEnumerable<Notice> posts, Func<Notice, Card?> card)
        {
            var sb = new StringBuilder();
            foreach (var n in posts)
            {
                sb.Append("id\t").Append(n.Id).Append('\n');
                if (n.Title.Length > 0) sb.Append("title\t").Append(Escape(n.Title)).Append('\n');
                if (n.Subtitle.Length > 0) sb.Append("subtitle\t").Append(Escape(n.Subtitle)).Append('\n');
                sb.Append("text\t").Append(Escape(n.Text)).Append('\n');
                string url = Notices.SafeLink(n.Url);
                string page = Array.IndexOf(Notices.Pages, n.Page) >= 0 ? n.Page : "";
                if (url.Length > 0) sb.Append("url\t").Append(url).Append('\n');
                if (page.Length > 0) sb.Append("page\t").Append(page).Append('\n');
                if ((url.Length > 0 || page.Length > 0) && n.Button.Length > 0) sb.Append("button\t").Append(Escape(n.Button)).Append('\n');
                if (card(n) is Card c)
                {
                    sb.Append("image\t").Append(ImageFile(n.Id)).Append('\n');
                    sb.Append("view\t").Append(c.View).Append('\n');
                    foreach (var h in c.Hits)
                        sb.Append(FormattableString.Invariant($"hit\t{h.Name} {h.X:0.##} {h.Y:0.##} {h.W:0.##} {h.H:0.##} {h.Cut:0.##}")).Append('\n');
                    foreach (var q in c.Pictures ?? Array.Empty<Pic>())
                        if (Array.IndexOf(Pics, q.Name) >= 0)
                            sb.Append(FormattableString.Invariant($"pic\t{q.Name} {q.X} {q.Y} {q.W} {q.H}")).Append('\n');
                }
            }
            return sb.ToString();
        }

        /// <summary>a picture file's bytes: w x h, then the pixels (RGBA, w * h * 4 bytes)</summary>
        public static byte[] Rgba(int w, int h, byte[] rgba)
        {
            if (w < 1 || h < 1 || w > MaxCardW || h > MaxCardH + MaxStrip || rgba == null || rgba.Length != w * h * 4)
                throw new ArgumentException("a picture of the wrong size");
            var b = new byte[8 + rgba.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0, 4), (uint)w);
            BitConverter.TryWriteBytes(b.AsSpan(4, 4), (uint)h);
            if (!BitConverter.IsLittleEndian) { Array.Reverse(b, 0, 4); Array.Reverse(b, 4, 4); }
            Buffer.BlockCopy(rgba, 0, b, 8, rgba.Length);
            return b;
        }

        /// <summary>RGBA from a 32-bit BGRA bitmap's rows (System.Drawing's Format32bppArgb, stride bytes a row)</summary>
        public static byte[] FromBgra(byte[] bgra, int w, int h, int stride)
        {
            var o = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * stride + x * 4, j = (y * w + x) * 4;
                    o[j] = bgra[i + 2]; o[j + 1] = bgra[i + 1]; o[j + 2] = bgra[i]; o[j + 3] = bgra[i + 3];
                }
            return o;
        }

        /// <summary>what the files in the folder were made from: one line for that, one for news.txt as it was written, since the
        /// other launcher writes the same files in its own look</summary>
        public const string MadeFile = "made.txt";
        /// <summary>whether the folder already has the posts and cards made from the same things (Keep)</summary>
        public static bool Kept(string folder, string made, IEnumerable<string> cardIds)
        {
            try
            {
                string file = Path.Combine(folder, MadeFile);
                return File.Exists(file) && File.ReadAllText(file) == Made(folder, made) && cardIds.All(id => File.Exists(Path.Combine(folder, ImageFile(id))));
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        /// <summary>notes what the files just written were made from</summary>
        public static void Keep(string folder, string made)
        {
            try { File.WriteAllText(Path.Combine(folder, MadeFile), Made(folder, made)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        static string Made(string folder, string made) => made + "\n" + Digest(File.ReadAllBytes(Path.Combine(folder, TextFile)));
        /// <summary>a short name for these bytes</summary>
        public static string Digest(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

        /// <summary>Writes the posts and their cards (by id) into the folder: each file through a temporary one, news.txt
        /// last; cards of posts no longer there are removed. False when the folder cannot be written.</summary>
        public static bool Write(string folder, IList<Notice> posts, IDictionary<string, Card> cards)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var written = new Dictionary<string, Card>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in posts)
                {
                    if (!cards.TryGetValue(n.Id, out var p)) continue;
                    byte[] bytes;
                    try { bytes = Rgba(p.W, p.H, p.Rgba); }
                    catch (ArgumentException) { continue; }
                    string file = Path.Combine(folder, ImageFile(n.Id));
                    File.WriteAllBytes(file + ".tmp", bytes);
                    File.Move(file + ".tmp", file, true);
                    written[ImageFile(n.Id)] = p;
                }
                foreach (string old in Directory.GetFiles(folder, "*.rgba"))
                    if (!written.ContainsKey(Path.GetFileName(old)))
                        try { File.Delete(old); } catch (IOException) { }
                string text = Path.Combine(folder, TextFile);
                File.WriteAllText(text + ".tmp", Text(posts, n => written.TryGetValue(ImageFile(n.Id), out var c) ? c : null), new UTF8Encoding(false));
                File.Move(text + ".tmp", text, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
