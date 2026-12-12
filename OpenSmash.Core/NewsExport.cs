// SPDX-License-Identifier: GPL-3.0-or-later
// The news for the game (runtime/gpu_news.c reads it, runtime/gpu_menu.c shows it over the game: the start popup at the main menu): the launcher's current posts (Notices.Current) written into build\work\news\ after it fetched them, so the game
// reads files and asks no server.
//   news.txt   UTF-8, one "key<TAB>value" line a field, an "id" line starts a post; keys id, title, subtitle, text, button,
//              url, page (a launcher page the game's button asks the launcher for: Notices.Pages), image. In values a line break is written "\n" and a backslash "\\"; tabs become blanks.
//   <id>.rgba  a post's picture: its width and height as little-endian u32, then width * height * 4 bytes RGBA,
//              MaxW x MaxH at most (scaled down by the launcher to fit, its proportions kept).
// The game's letters are ASCII and a few others: common typographic punctuation is written as its ASCII look (Plain).
// Only what the launcher already checked is written: the link only when SafeLink keeps it, the page only when it is one
// of Notices.Pages. The game's button asks for the page when there is one (LauncherForm.Notices.cs NewsPageRequest), else
// opens the link. No current posts: an empty news.txt (the game then shows none). A failed
// fetch writes nothing, leaving the last files.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OpenSmash.Core
{
    public static class NewsExport
    {
        public const int MaxW = 960, MaxH = 540;
        public const string TextFile = "news.txt";

        /// <summary>build\work\news of a build folder</summary>
        public static string Folder(string buildDir) => Path.Combine(buildDir, "work", "news");

        /// <summary>the size a w x h picture is written at: itself when it fits MaxW x MaxH, else scaled down to fit</summary>
        public static (int W, int H) Fit(int w, int h)
        {
            if (w <= 0 || h <= 0) return (0, 0);
            if (w <= MaxW && h <= MaxH) return (Math.Max(8, w), Math.Max(8, h));   // (the game takes 8 px and up)
            double k = Math.Min((double)MaxW / w, (double)MaxH / h);
            return (Math.Max(8, (int)Math.Round(w * k)), Math.Max(8, (int)Math.Round(h * k)));
        }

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
                if (nowUtc - at > TimeSpan.FromMinutes(1)) return null;
                return Array.IndexOf(Notices.Pages, page) >= 0 ? page : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>the picture's file name for a post (its id is a plain slug: Notices' IdPattern)</summary>
        public static string ImageFile(string id) => id + ".rgba";

        /// <summary>news.txt's text for these posts; hasImage says which have a picture written</summary>
        public static string Text(IEnumerable<Notice> posts, Func<Notice, bool> hasImage)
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
                if (hasImage(n)) sb.Append("image\t").Append(ImageFile(n.Id)).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>a picture file's bytes: w x h, then the pixels (RGBA, w * h * 4 bytes)</summary>
        public static byte[] Rgba(int w, int h, byte[] rgba)
        {
            if (w < 1 || h < 1 || w > MaxW || h > MaxH || rgba == null || rgba.Length != w * h * 4)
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

        /// <summary>Writes the posts and their pictures (by id: w, h, RGBA) into the folder: each file through a temporary
        /// one, news.txt last; pictures of posts no longer there are removed. False when the folder cannot be written.</summary>
        public static bool Write(string folder, IList<Notice> posts, IDictionary<string, (int W, int H, byte[] Rgba)> pictures)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in posts)
                {
                    if (!pictures.TryGetValue(n.Id, out var p)) continue;
                    byte[] bytes;
                    try { bytes = Rgba(p.W, p.H, p.Rgba); }
                    catch (ArgumentException) { continue; }
                    string file = Path.Combine(folder, ImageFile(n.Id));
                    File.WriteAllBytes(file + ".tmp", bytes);
                    File.Move(file + ".tmp", file, true);
                    written.Add(ImageFile(n.Id));
                }
                foreach (string old in Directory.GetFiles(folder, "*.rgba"))
                    if (!written.Contains(Path.GetFileName(old)))
                        try { File.Delete(old); } catch (IOException) { }
                string text = Path.Combine(folder, TextFile);
                File.WriteAllText(text + ".tmp", Text(posts, n => written.Contains(ImageFile(n.Id))), new UTF8Encoding(false));
                File.Move(text + ".tmp", text, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
