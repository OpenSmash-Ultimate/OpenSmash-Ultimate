using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // The news (OpenSmash.Core/Notices.cs): posts from the OpenSmash team, read once at start from the repository's
    // notices/launcher.json, shown on the NEWS page of the header (HOME / MODS / COMPETITIVE / SETTINGS / NEWS): the chosen
    // post large (its picture behind, title, subtitle, text and at most one button to our own sites or a page of this
    // launcher), the others as cards below. NEWS in the header carries a red dot while a post is not read yet; a post's id is
    // written to config\notices_seen.txt and config\news_read.txt as it is shown here (the page is only ever opened by the
    // player). The game's start popup writes only the first, Y on the game's main menu both (runtime/gpu_news.c).
    public partial class LauncherForm
    {
        List<Notice> _news = new();
        HashSet<string> _newsSeen = new();
        HashSet<string> _newsRead = new();   // (the red dots)
        readonly Dictionary<string, Image> _newsImages = new();   // (by id; a post without one is drawn without a picture)
        int _newsSel;
        double _newsSelAt;

        string NoticesSeenFile => GameFolder.ConfigFile(_repo, Notices.SeenFile);
        string NewsReadFile => GameFolder.ConfigFile(_repo, Notices.ReadFile);
        Notice? NewsPost => _newsSel >= 0 && _newsSel < _news.Count ? _news[_newsSel] : null;
        bool NewsUnseen => _news.Any(n => !_newsRead.Contains(n.Id));

        // (back in front, after the game: Y there may have read some)
        void NewsReadReload()
        {
            if (_news.Count == 0) return;
            var read = Notices.Seen(NewsReadFile);
            if (read.SetEquals(_newsRead)) return;
            _newsRead = read;
            Invalidate();
        }

        async Task NoticesInitAsync()
        {
            string? json = await Notices.Fetch(_httpClient, CancellationToken.None);
            if (json == null || IsDisposed) return;
            var all = Notices.Parse(json);
            _newsSeen = Notices.Seen(NoticesSeenFile);
            _newsRead = Notices.Seen(NewsReadFile);
            _news = Notices.Current(all, DateTime.UtcNow);
            if (_view == "news") NewsEnter();
            Invalidate();   // (the dot on NEWS in the header)
            foreach (var n in _news.Where(n => n.Image.Length > 0).ToList())
            {
                byte[]? bytes = await Notices.FetchImage(_httpClient, n.Image, CancellationToken.None);   // (a PNG of a checked size only)
                if (IsDisposed) return;
                if (bytes == null) continue;
                try
                {
                    using var ms = new MemoryStream(bytes);
                    using var img = Image.FromStream(ms, false, true);
                    if (img.Width > Notices.MaxImageSide || img.Height > Notices.MaxImageSide || img.Width < 8 || img.Height < 8) continue;
                    _newsImages[n.Id] = new Bitmap(img);   // (a copy: the stream goes)
                }
                catch (Exception e) when (e is ArgumentException or OutOfMemoryException or ExternalException) { }
                if (IsDisposed) return;
                Invalidate();
            }
            NewsExportWrite();
        }

        // The posts for the game (OpenSmash.Core/NewsExport.cs): build\work\news\, each of the first NewsExport.MaxCards drawn
        // as its full-screen card (NewsCard). Only after a fetch that worked (a failed one leaves the last files); no posts:
        // an empty list.
        void NewsExportWrite()
        {
            var posts = _news.ToList();
            var cards = new Dictionary<string, NewsExport.Card>();
            for (int i = 0; i < Math.Min(posts.Count, NewsExport.MaxCards); i++)
            {
                try
                {
                    var hits = new List<NewsExport.Hit>();
                    var pics = new List<NewsExport.Pic>();
                    using var bmp = NewsCard(posts[i], i, posts.Count, hits, pics, out int view);
                    int w = bmp.Width, h = bmp.Height;
                    var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, bmp.PixelFormat);
                    try
                    {
                        var bgra = new byte[data.Stride * h];
                        Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                        cards[posts[i].Id] = new NewsExport.Card(w, h, NewsExport.FromBgra(bgra, w, h, data.Stride), hits, view, pics);
                    }
                    finally { bmp.UnlockBits(data); }
                }
                catch (Exception e) when (e is ArgumentException or OutOfMemoryException or ExternalException) { }
            }
            string folder = NewsExport.Folder(GameFolder.BuildDir(_repo));
            Task.Run(() => NewsExport.Write(folder, posts, cards));
        }

        // A post as the game shows it over the game (runtime/gpu_menu.c news_draw): the NEWS page's look at
        // the monitor's size (NewsExport.CardSize: the game shows it pixel for pixel), the page's background (opaque: the game does not show through), the post's picture on the right
        // faded into it, its words left, its button's place under them, CLOSE's bottom left (with several posts: PREVIOUS's
        // and NEXT's beside it). The card has no buttons: the game draws them (runtime/gpu_menu.c news_buttons, animated), at
        // the places hits gets; their words, the page number, the NEWS tab's word and the pad buttons' letters go in the
        // strip under the card (NewsStripPictures, NewsStripPack), as pics says.
        Bitmap NewsCard(Notice post, int index, int count, List<NewsExport.Hit> hits, List<NewsExport.Pic> pics, out int view)
        {
            // (the largest monitor's: the game may go full screen on any of them, and a smaller one scales it down)
            var (W, H) = Screen.AllScreens.Select(m => NewsExport.CardSize(m.Bounds.Width, m.Bounds.Height)).MaxBy(c => c.H);
            float s = H / 720f, left = 104 * s;
            bool page = Array.IndexOf(Notices.Pages, post.Page) >= 0, link = Notices.SafeLink(post.Url).Length > 0;
            var small = NewsStripPictures(post, page, page || link, index, count, H / 1080f);
            int strip = NewsStripPack(small, W, H, pics);
            view = H;
            var bmp = new Bitmap(W, H + strip, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Theme.Bg);   // (opaque to the edge pixels: the strip under it cleared without smoothing)
            g.CompositingMode = CompositingMode.SourceCopy;
            g.SmoothingMode = SmoothingMode.None;
            using (var clear = new SolidBrush(Color.Transparent)) g.FillRectangle(clear, 0, H + 4, W, strip - 4);   // (4 rows of background first: the card's bottom edge is sampled with them)
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_newsImages.TryGetValue(post.Id, out var img))
            {
                float ix = W * 0.34f;
                // (composited over the background in float with a small fixed dither: GDI+ quantizes twice and shows bands)
                int pw = Math.Max(1, (int)(W - ix)), px0 = (int)ix;
                using var pic = NewsScaledBitmap(img, pw, H);
                var pd = pic.LockBits(new Rectangle(0, 0, pw, H), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var cd = bmp.LockBits(new Rectangle(0, 0, W, H), System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    var prow = new byte[pw * 4];
                    var crow = new byte[W * 4];
                    for (int py = 0; py < H; py++)
                    {
                        Marshal.Copy(pd.Scan0 + py * pd.Stride, prow, 0, prow.Length);
                        Marshal.Copy(cd.Scan0 + py * cd.Stride, crow, 0, crow.Length);
                        for (int x = 0; x < pw && px0 + x < W; x++)
                        {
                            float a = prow[x * 4 + 3] / 255f * Theme.Ease(Clamp01(x / (pw * 0.4f))) * 0.9f;
                            int o = (px0 + x) * 4;
                            // BGRA: blue 0, green 1, red 2 (the card's own pixel is the cleared background)
                            crow[o]     = DitherByte(crow[o]     * (1 - a) + prow[x * 4]     * a, px0 + x, py, 0);
                            crow[o + 1] = DitherByte(crow[o + 1] * (1 - a) + prow[x * 4 + 1] * a, px0 + x, py, 1);
                            crow[o + 2] = DitherByte(crow[o + 2] * (1 - a) + prow[x * 4 + 2] * a, px0 + x, py, 2);
                            crow[o + 3] = 255;
                        }
                        Marshal.Copy(crow, 0, cd.Scan0 + py * cd.Stride, crow.Length);
                    }
                }
                finally { pic.UnlockBits(pd); bmp.UnlockBits(cd); }
            }

            Theme.Label(g, "NEWS", FM(13 * s), Theme.Accent, left, 104 * s, 16 * s, 13 * s * 0.2f);
            float tw = 620 * s, y = 128 * s;
            Font titleF = FD(54 * s);
            string title = post.Title.ToUpperInvariant();
            if (title.Length > 0)
            {
                var lines = new List<string>();
                string line = "";
                foreach (string word in title.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    string tryLine = line.Length == 0 ? word : line + " " + word;
                    if (line.Length > 0 && g.MeasureString(tryLine, titleF).Width > tw && lines.Count < 1) { lines.Add(line); line = word; }
                    else line = tryLine;
                }
                lines.Add(line);
                foreach (string l in lines)
                {
                    Theme.DrawText(g, l, titleF, Theme.Text, left - 3 * s, y, tw, 62 * s, localize: false);
                    y += 62 * s;
                }
                y += 8 * s;
            }
            if (post.Subtitle.Length > 0)
            {
                Theme.DrawText(g, post.Subtitle.ToUpperInvariant(), FM(17 * s, true), Theme.Text, left, y, tw, 26 * s, localize: false);
                y += 26 * s + 14 * s;
            }
            float btnTop = 480 * s, textW = 560 * s;
            float textH = Math.Max(0, btnTop - 24 * s - y);
            if (textH > 20 * s)
            {
                Font body = FB(15 * s);
                textH = Math.Min(textH, g.MeasureString(post.Text, body, (int)textW).Height + 4 * s);
                using var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit };
                using var b = new SolidBrush(Theme.Muted);
                g.DrawString(post.Text, body, b, new RectangleF(left, y, textW, textH), sf);
                y += textH;
            }

            // the post's button (as NewsExport.Text writes it: a link we keep or one of Notices.Pages): its place, as wide as
            // its words, the chosen one's A picture and the icon on its right need
            if (page || link)
            {
                float by = Math.Min(y + 28 * s, btnTop), bh = 46 * s;
                float words = small.TryGetValue("label.act", out var lb) ? lb.Width : 0;
                float bw = Math.Min(tw, words + 64 * s);   // (96 units: the words' margins, the slant and the icon)
                hits.Add(new NewsExport.Hit("act", left, by, bw, bh, Math.Min(12 * s, bh * 0.24f)));
            }

            // the foot: CLOSE's place; with several posts PREVIOUS's and NEXT's (their places kept when one is not there)
            float fy = 660 * s, fh = 37 * s, fx = left;
            void Ghost(string name, float w)
            {
                hits.Add(new NewsExport.Hit(name, fx, fy, w, fh, Math.Min(12 * s, fh * 0.24f)));
                fx += w + 14 * s;
            }
            Ghost("close", 129 * s);
            if (count > 1)
            {
                fx += 14 * s;
                if (index > 0) Ghost("back", 150 * s); else fx += 150 * s + 14 * s;
                if (index < count - 1) Ghost("fwd", 116 * s); else fx += 116 * s + 14 * s;
            }

            // the strip under the card: the small pictures where NewsStripPack placed them (copied: their clear pixels too)
            g.CompositingMode = CompositingMode.SourceCopy;
            foreach (var q in pics)
                if (small.TryGetValue(q.Name, out var pic))
                    g.DrawImage(pic, new Rectangle(q.X, q.Y, q.W, q.H), 0, 0, q.W, q.H, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            foreach (var pic in small.Values) pic.Dispose();
            return bmp;
        }

        // The strip's small pictures (NewsExport.Pics), each cropped to its letters (a little clear round them): the sizes of the
        // game's news (runtime/gpu_menu.c news_buttons, news_tab_top, pad_letter) in 1080p units times k (the card's pixels a
        // unit). White on clear, the game colours them; the tab's NEWS white with a dark edge.
        static Dictionary<string, Bitmap> NewsStripPictures(Notice post, bool page, bool button, int index, int count, float k)
        {
            var o = new Dictionary<string, Bitmap>();
            void Add(string name, string text, string family, FontStyle style, float em, float edge = 0)
            {
                var pic = NewsInk(text, family, style, em * k, edge * k);
                if (pic != null) o[name] = pic;
            }
            const string Semi = "Segoe UI Semibold", Black = "Segoe UI Black";
            if (button)
                Add("label.act", NewsExport.Plain(post.Button.Length > 0 ? post.Button : "Open").ToUpperInvariant(), Semi, FontStyle.Regular, 26);
            Add("label.close", "CLOSE", Semi, FontStyle.Regular, 24);
            if (count > 1)
            {
                if (index > 0) Add("label.back", "PREVIOUS", Semi, FontStyle.Regular, 24);
                if (index < count - 1) Add("label.fwd", "NEXT", Semi, FontStyle.Regular, 24);
                Add("page", $"{index + 1} / {count}", Semi, FontStyle.Regular, 24);
            }
            Add("word.news", "NEWS", Black, FontStyle.Regular, 32 * 1.35f, 5 * 1.35f);
            Add("letter.Y", "Y", Black, FontStyle.Regular, 16 * 1.35f * 1.15f);
            Add("letter.X", "X", Black, FontStyle.Regular, 16 * 1.35f * 1.15f);
            Add("letter.A", "A", Black, FontStyle.Regular, 13 * 1.15f);
            return o;
        }

        // text's letters (em pixels high) on clear, cropped to them with 3 pixels round; edge: a dark rim that wide (round
        // corners) under the white. Null when the font is not there and no other draws it.
        static Bitmap? NewsInk(string text, string family, FontStyle style, float em, float edge)
        {
            FontFamily fam;
            try { fam = new FontFamily(family); }
            catch (ArgumentException) { fam = FontFamily.GenericSansSerif; style |= FontStyle.Bold; }
            using (fam)
            using (var path = new GraphicsPath())
            {
                path.AddString(text, fam, (int)style, em, new PointF(0, 0), StringFormat.GenericTypographic);
                var b = path.GetBounds();
                if (b.Width <= 0 || b.Height <= 0) return null;
                float pad = 3 + edge / 2;
                int w = (int)Math.Ceiling(b.Width + 2 * pad), h = (int)Math.Ceiling(b.Height + 2 * pad);
                var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(bmp);
                var rim = Color.FromArgb(17, 17, 17);
                g.Clear(Color.FromArgb(0, edge > 0 ? rim : Color.White));   // (clear in the colour at its edge: the game's smoothing blends no dark fringe in)
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TranslateTransform(pad - b.X, pad - b.Y);
                if (edge > 0)
                    using (var pen = new Pen(rim, edge) { LineJoin = LineJoin.Round })
                        g.DrawPath(pen, path);
                g.FillPath(Brushes.White, path);
                return bmp;
            }
        }

        // The small pictures placed in rows under the card (8 pixels apart, the card's last rows 8 above them); pics gets
        // where each went. Returns the strip's height (at most NewsExport.MaxStrip: what does not fit is left out).
        static int NewsStripPack(Dictionary<string, Bitmap> small, int W, int H, List<NewsExport.Pic> pics)
        {
            int x = 8, y = H + 8, row = 0, bottom = H;
            foreach (string name in NewsExport.Pics)
            {
                if (!small.TryGetValue(name, out var pic)) continue;
                if (x + pic.Width + 8 > W) { x = 8; y += row + 8; row = 0; }
                if (pic.Width + 16 > W || y + pic.Height + 8 > H + NewsExport.MaxStrip) continue;
                pics.Add(new NewsExport.Pic(name, x, y, pic.Width, pic.Height));
                x += pic.Width + 8;
                row = Math.Max(row, pic.Height);
                bottom = Math.Max(bottom, y + pic.Height + 8);
            }
            return Math.Max(16, bottom - H);
        }

        // ---- the game's news button: a page of this launcher (NewsExport.TakePageRequest, runtime/gpu_news.c news_open_page)
        System.Windows.Forms.Timer? _newsPageTimer;
        double _rankedFlashAt = -100;   // (Now when a news post (game or NEWS page) opened the RANKED card: it flashes, LauncherForm.Arena.cs)
        bool _shownForNews;             // shown over the game by its request: stays open when the game closes

        /// <summary>looked for twice a second from the first tick (a launcher the game started: its request then)</summary>
        void NewsPageWatchStart()
        {
            _newsPageTimer = new System.Windows.Forms.Timer { Interval = 500 };
            _newsPageTimer.Tick += (_, _) => NewsPageRequest();
            _newsPageTimer.Start();
        }

        void NewsPageRequest()
        {
            if (IsDisposed) return;
            string? page = NewsExport.TakePageRequest(NewsExport.Folder(GameFolder.BuildDir(_repo)), DateTime.UtcNow);
            if (page != "ranked") return;
            Updater.Log(_repo, "news: the game asked for the RANKED card" + (_waitingForGame ? " (over the game)" : ""));
            if (_waitingForGame) _shownForNews = true;   // (hidden while the game runs: back now, the game goes on)
            ShowInTaskbar = true;
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            TopMost = true;   // (in front of the game's window: the game allowed it, AllowSetForegroundWindow)
            TopMost = false;
            Activate();
            if (!CompetitiveOn) return;
            ShowRankedCard();
            _rankedFlashAt = Now;
        }

        // (GoView("news")) the first post not read yet, else the newest
        void NewsEnter()
        {
            int u = _news.FindIndex(n => !_newsRead.Contains(n.Id));
            _newsSelAt = 0;
            SelectNews(u >= 0 ? u : 0);
        }

        void SelectNews(int i)
        {
            if (_news.Count == 0) return;
            i = Math.Clamp(i, 0, _news.Count - 1);
            if (i != _newsSel || _newsSelAt == 0) _newsSelAt = Now;
            _newsSel = i;
            string id = _news[i].Id;
            if (_newsSeen.Add(id)) Notices.MarkSeen(NoticesSeenFile, id);
            if (_newsRead.Add(id)) Notices.MarkRead(NewsReadFile, id);   // (as it is shown: the dot goes)
            Invalidate();
        }

        // The post's button: a page of this launcher it names (Notices.Pages) when it has it, else its link.
        bool NoticeOpensPage => NewsPost != null && NewsPost.Page == "ranked" && CompetitiveOn;
        bool NoticeHasButton => NewsPost != null && (NoticeOpensPage || NewsPost.Url.Length > 0);

        void OpenNewsButton()
        {
            if (!NoticeHasButton) return;
            if (NoticeOpensPage) { ShowRankedCard(); _rankedFlashAt = Now; }   // (LauncherForm.Arena.cs: the Play page, RANKED · SSBU ARENA; it flashes as from the game)
            else OpenUrl(NewsPost!.Url);   // (already checked: https, one of our sites)
        }

        // (the NEWS page) Left / Right = the post before / after; Enter = the post's button; Esc = back.
        void NewsKey(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left) SelectNews(_newsSel - 1);
            else if (e.KeyCode == Keys.Right) SelectNews(_newsSel + 1);
            else if (e.KeyCode == Keys.Enter) OpenNewsButton();
            else if (e.KeyCode == Keys.Escape) GoBack();
        }

        bool ActivateNoticeHit(string id)
        {
            if (!id.StartsWith("news:")) return false;
            if (id == "news:open") OpenNewsButton();
            else if (id.StartsWith("news:card:") && int.TryParse(id.AsSpan(10), out int i)) SelectNews(i);
            return true;
        }

        // ---------------------------------------------------------------------------
        // The NEWS page: the chosen post large (its picture on the right, faded into the page), the others as cards below
        void PaintNews(Graphics g, int W, int H)
        {
            float s = _s, t = (float)(Now - _viewAt), x = Gutter * s;
            float e = Up(t, 0, 0.35f);
            float pe = Theme.Ease(Clamp01((float)(Now - _newsSelAt) / 0.45f));   // (a post just chosen fades in)
            float top = HeaderH * s + Math.Max(1, s), bottom = H - StatusH * s;
            var post = NewsPost;

            // the picture: the right part of the page, between the header and the status strip, its own alpha faded out
            // toward its left edge (and its bottom, behind the cards) so the page's background shows through
            if (post != null && _newsImages.TryGetValue(post.Id, out var img))
            {
                float ix = W * 0.34f, ih = bottom - top;
                var faded = NewsFaded(post.Id, img, (int)(W - ix), (int)ih, _news.Count > 1);
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = _alpha * e * pe * 0.9f });
                float dx = ix + 24 * s * (1 - pe);
                var cs = g.Save();
                g.SetClip(new RectangleF(ix, top, W - ix, ih));
                g.DrawImage(faded, new Rectangle((int)dx, (int)top, faded.Width, faded.Height), 0, 0, faded.Width, faded.Height, GraphicsUnit.Pixel, ia);
                g.Restore(cs);
            }

            // BACK and the eyebrow, where the other pages have theirs
            float left = x;
            {
                var st = PushFade(g, e, 24 * s);
                float ey = 86 * s, eh = 16 * s, k = 2 * s * 0.577f;
                float bw = 96 * s, bh = 32 * s, by = (HeaderH + 6) * s;
                Theme.ButtonAnimated(g, "BACK", x, by, bw, bh, s, primary: false, Hov("nav:back", _hover == "nav:back"), true, 12 * s, _alpha, press: Press("nav:back"));
                AddHit("nav:back", x, by, bw, bh);
                float ex = x + bw + 18 * s;
                using (var b = new SolidBrush(A(Theme.Accent)))
                    g.FillPolygon(b, new[] { new PointF(ex + k, ey + eh / 2 - s), new PointF(ex + 34 * s + k, ey + eh / 2 - s), new PointF(ex + 34 * s, ey + eh / 2 + s), new PointF(ex, ey + eh / 2 + s) });
                Theme.Label(g, SectionEyebrow("02 / NEWS"), FM(13 * s), A(Theme.Accent), ex + 46 * s, ey, eh, 13 * s * 0.2f);
                PopFade(g, st);
            }

            if (post == null)
            {
                var st = PushFade(g, e, 16 * s);
                Theme.Label(g, "NO NEWS RIGHT NOW", FD(40 * s), A(Theme.Text), left, 150 * s, 50 * s, 0.4f * s);
                Theme.DrawText(g, "Posts from the OpenSmash team show here: new features, events and where to play.", FB(15 * s), A(Theme.Muted), left, 210 * s, Math.Min(620 * s, W * 0.5f), 24 * s);
                PopFade(g, st);
                return;
            }

            // the post, left
            float tw = Math.Min(620 * s, W * 0.5f);
            var ps = g.Save();
            g.TranslateTransform(-18 * s * (1 - pe), 0);
            float a0 = _alpha;
            _alpha = a0 * e * pe;
            float y = 128 * s;
            // (the post's own words: drawn as they are, not looked up for a translation)
            Font titleF = FD(54 * s);
            string title = post.Title.ToUpperInvariant();
            if (title.Length > 0)
            {
                // (word-wrapped by hand, two lines at most)
                var lines = new List<string>();
                string line = "";
                foreach (string word in title.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    string tryLine = line.Length == 0 ? word : line + " " + word;
                    if (line.Length > 0 && g.MeasureString(tryLine, titleF).Width > tw && lines.Count < 1) { lines.Add(line); line = word; }
                    else line = tryLine;
                }
                lines.Add(line);
                float lh = 62 * s;
                foreach (string l in lines)
                {
                    Theme.DrawText(g, l, titleF, A(Theme.Text), left - 3 * s, y, tw, lh, localize: false);
                    y += lh;
                }
                y += 8 * s;
            }
            if (post.Subtitle.Length > 0)
            {
                Theme.DrawText(g, post.Subtitle.ToUpperInvariant(), FM(17 * s, true), A(Theme.Text), left, y, tw, 26 * s, localize: false);
                y += 26 * s + 14 * s;
            }
            float cardsTop = _news.Count > 1 ? bottom - 104 * s - 28 * s : bottom;
            float btnTop = Math.Min(cardsTop - 46 * s - 28 * s, 480 * s);
            float textH = Math.Max(0, btnTop - 24 * s - y);
            if (textH > 20 * s)
            {
                Font body = FB(15 * s);
                textH = Math.Min(textH, g.MeasureString(post.Text, body, (int)Math.Min(tw, 560 * s)).Height + 4 * s);
                using var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit };
                using var b = new SolidBrush(A(Theme.Muted));
                g.DrawString(post.Text, body, b, new RectangleF(left, y, Math.Min(tw, 560 * s), textH), sf);
                y += textH;
            }
            float pa = _alpha;
            _alpha = a0;
            g.Restore(ps);
            if (NoticeHasButton)
            {
                float by = Math.Min(y + 28 * s, btnTop), bh = 46 * s;
                string label = post.Button.ToUpperInvariant() + (NoticeOpensPage ? "" : "  ↗");   // (the arrow: a web page)
                float bw = Math.Min(tw, Theme.TextWidth(g, label, FM(13 * s), 13 * s * 0.1f, localize: false) + 72 * s);
                // (the button looks chosen: Enter / the pad's confirm presses it)
                Theme.ButtonAnimated(g, label, left, by, bw, bh, s, true, Hov("news:open", _hover == "news:open" || (_keys && _hover == "")), true, 13 * s, pa, press: Press("news:open"));
                AddHit("news:open", left, by, bw, bh);
            }

            // the posts, as cards (only with more than one)
            if (_news.Count > 1)
            {
                var st = PushFade(g, e, 16 * s);
                float cw = 184 * s, ch = 104 * s, gap = 16 * s, cy = cardsTop;
                int fit = Math.Max(1, (int)((W - left - 64 * s + gap) / (cw + gap)));
                int first = Math.Clamp(_newsSel - fit / 2, 0, Math.Max(0, _news.Count - fit));
                for (int i = first; i < Math.Min(_news.Count, first + fit); i++)
                {
                    float cx = left + (i - first) * (cw + gap);
                    string id = $"news:card:{i}";
                    bool sel = i == _newsSel;
                    float hv = Hov(id, sel || _hover == id);
                    PaintNewsCard(g, _news[i], cx, cy - 4 * s * hv, cw, ch, sel, hv);
                    AddHit(id, cx, cy, cw, ch);
                }
                if (first > 0) DrawChevron(g, left - 26 * s, cy + ch / 2, -1);
                if (first + fit < _news.Count) DrawChevron(g, left + fit * (cw + gap) - gap + 14 * s, cy + ch / 2, 1);
                PopFade(g, st);
            }
        }

        Bitmap? _newsFaded;
        string _newsFadedKey = "";

        // The post's picture, cover-scaled to w x h, its alpha ramped from 0 at the left to full at 40 % of the width (and
        // down to 8 % over the bottom 45 % when cards sit there). Made again only when the post or the size changes.
        Bitmap NewsFaded(string id, Image img, int w, int h, bool cards)
        {
            w = Math.Max(1, w); h = Math.Max(1, h);
            string key = $"{id}:{w}x{h}:{cards}";
            if (_newsFaded != null && _newsFadedKey == key) return _newsFaded;
            var bmp = NewsFadedBitmap(img, w, h, cards);
            _newsFaded?.Dispose();
            _newsFaded = bmp;
            _newsFadedKey = key;
            return bmp;
        }

        // A fixed (same every run) triangular dither of about +-1 level, from a hash of the pixel: rounds a float channel to a byte without bands.
        static byte DitherByte(float v, int x, int y, int ch)
        {
            uint h = (uint)x * 73856093u ^ (uint)y * 19349663u ^ (uint)ch * 83492791u;
            h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15;
            float n1 = (h & 0xFFFF) / 65536f, n2 = (h >> 16) / 65536f;
            return (byte)Math.Clamp((int)Math.Floor(v + n1 + n2 - 0.5f), 0, 255);   // (the floor of v + triangular noise in (-0.5, 1.5): mean v)
        }

        // The post's picture, cover-scaled to w x h (its own alpha kept).
        Bitmap NewsScaledBitmap(Image img, int w, int h)
        {
            w = Math.Max(1, w); h = Math.Max(1, h);
            var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            float scale = Math.Max((float)w / img.Width, (float)h / img.Height);
            float dw = img.Width * scale, dh = img.Height * scale;
            g.DrawImage(img, (w - dw) / 2, (h - dh) / 2, dw, dh);
            return bmp;
        }

        // (NewsFaded, made each time: the caller owns it)
        Bitmap NewsFadedBitmap(Image img, int w, int h, bool cards)
        {
            w = Math.Max(1, w); h = Math.Max(1, h);
            var bmp = NewsScaledBitmap(img, w, h);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadWrite, bmp.PixelFormat);
            try
            {
                var row = new byte[w * 4];
                var colA = new float[w];
                for (int x = 0; x < w; x++) colA[x] = Theme.Ease(Clamp01(x / (w * 0.4f)));
                for (int y = 0; y < h; y++)
                {
                    float rowA = cards ? 1 - 0.92f * Theme.Ease(Clamp01((y - h * 0.55f) / (h * 0.45f))) : 1;
                    IntPtr line = data.Scan0 + y * data.Stride;
                    Marshal.Copy(line, row, 0, row.Length);
                    for (int x = 0; x < w; x++) row[x * 4 + 3] = DitherByte(row[x * 4 + 3] * colA[x] * rowA, x, y, 3);
                    Marshal.Copy(row, 0, line, row.Length);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        void PaintNewsCard(Graphics g, Notice n, float x, float y, float w, float h, bool sel, float hv)
        {
            float s = _s;
            using var p = Theme.CutCorners(x, y, w, h, 10 * s);
            using (var b = new SolidBrush(A(Theme.Bg3))) g.FillPath(b, p);
            var cs = g.Save();
            g.SetClip(p, CombineMode.Intersect);
            if (_newsImages.TryGetValue(n.Id, out var img))
            {
                float scale = Math.Max(w / img.Width, h / img.Height);
                float dw = img.Width * scale, dh = img.Height * scale;
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = _alpha * (sel ? 1f : 0.55f + 0.35f * hv) });
                float dx = x + (w - dw) / 2, dy = y + (h - dh) / 2;
                g.DrawImage(img, new[] { new PointF(dx, dy), new PointF(dx + dw, dy), new PointF(dx, dy + dh) },
                    new RectangleF(0, 0, img.Width, img.Height), GraphicsUnit.Pixel, ia);
            }
            // the title over a dark band at the bottom, so it reads on any picture
            using (var lg = new LinearGradientBrush(new RectangleF(x, y + h * 0.4f - 1, w, h * 0.6f + 2), Color.FromArgb(0, Theme.Bg), A(Color.FromArgb(230, Theme.Bg)), 90f))
                g.FillRectangle(lg, x, y + h * 0.4f, w, h * 0.6f);
            Theme.DrawText(g, n.Title.ToUpperInvariant(), FM(11 * s, true), A(sel ? Theme.Text : Theme.Muted), x + 10 * s, y + h - 26 * s, w - 20 * s, 18 * s, localize: false);
            if (!_newsRead.Contains(n.Id))
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillEllipse(b, x + w - 16 * s, y + 8 * s, 8 * s, 8 * s);
            g.Restore(cs);
            using (var pen = new Pen(A(sel ? Theme.Accent : Theme.Mix(Theme.Line, Theme.Text, hv * 0.5f)), Math.Max(1, (sel ? 2.5f : 1f) * s))) g.DrawPath(pen, p);
        }

        void DrawChevron(Graphics g, float x, float cy, int dir)
        {
            float u = 9 * _s;
            using var pen = new Pen(A(Theme.Muted), 2.2f * _s) { LineJoin = LineJoin.Miter };
            g.DrawLines(pen, new[] { new PointF(x - dir * u / 2, cy - u), new PointF(x + dir * u / 2, cy), new PointF(x - dir * u / 2, cy + u) });
        }
    }
}
