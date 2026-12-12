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
    // notices/launcher.json. The home page has a NEWS tab on its right edge that opens the news page: the chosen post large
    // (its picture behind, title, subtitle, text and at most one button to our own sites or a page of this launcher), the
    // others as cards below. A post not seen yet opens the page by itself, once, when no other question is open; its id is
    // written to config\notices_seen.txt as it is shown, and the tab carries a dot while a post is still unseen.
    public partial class LauncherForm
    {
        List<Notice> _news = new();
        HashSet<string> _newsSeen = new();
        readonly Dictionary<string, Image> _newsImages = new();   // (by id; a post without one is drawn without a picture)
        Notice? _newsPending;
        int _newsSel;
        bool _newsOpen;
        double _newsOpenAt, _newsSelAt;

        string NoticesSeenFile => GameFolder.ConfigFile(_repo, Notices.SeenFile);
        Notice? NewsPost => _newsSel >= 0 && _newsSel < _news.Count ? _news[_newsSel] : null;
        bool NewsUnseen => _news.Any(n => !_newsSeen.Contains(n.Id));

        async Task NoticesInitAsync()
        {
            string? json = await Notices.Fetch(_httpClient, CancellationToken.None);
            if (json == null || IsDisposed) return;
            var all = Notices.Parse(json);
            var now = DateTime.UtcNow;
            _newsSeen = Notices.Seen(NoticesSeenFile);
            _news = Notices.Current(all, now);
            _newsPending = Notices.Next(all, _newsSeen, now);
            Invalidate();   // (the tab; MaybeShowBootPrompts opens the page at the next paint with no other question open)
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
        }

        // (from MaybeShowBootPrompts, the other questions first)
        bool TryShowNotice()
        {
            if (_newsPending == null || _newsOpen) return false;
            if (_newsSeen.Contains(_newsPending.Id)) { _newsPending = null; return false; }   // (already opened from the tab)
            int i = _news.IndexOf(_newsPending);
            _newsPending = null;
            if (i < 0) return false;
            OpenNews(i);
            PlayPopup();
            return true;
        }

        void OpenNews(int i)
        {
            if (_news.Count == 0) return;
            if (!_newsOpen) _newsOpenAt = Now;   // (the fade-in, each time it opens)
            _newsOpen = true;
            SelectNews(i);
        }

        void SelectNews(int i)
        {
            if (_news.Count == 0) return;
            i = Math.Clamp(i, 0, _news.Count - 1);
            if (i != _newsSel || _newsSelAt == 0) _newsSelAt = Now;
            _newsSel = i;
            string id = _news[i].Id;
            if (_newsSeen.Add(id)) Notices.MarkSeen(NoticesSeenFile, id);   // (before it is drawn: closing the launcher now does not show it again)
            Invalidate();
        }

        // The post's button: a page of this launcher it names (Notices.Pages) when it has it, else its link.
        bool NoticeOpensPage => NewsPost != null && NewsPost.Page == "ranked" && CompetitiveOn;
        bool NoticeHasButton => NewsPost != null && (NoticeOpensPage || NewsPost.Url.Length > 0);

        void CloseNews(bool open)
        {
            bool page = NoticeOpensPage;
            string url = NewsPost?.Url ?? "";
            _newsOpen = false;
            if (open && page) ShowRankedCard();   // (LauncherForm.Arena.cs: the Play page, RANKED · SSBU ARENA)
            else if (open && url.Length > 0) OpenUrl(url);   // (already checked: https, one of our sites)
            Invalidate();
        }

        // Esc = close; Left / Right = the post before / after; Enter = the post's button when it has one, else close. The keys
        // go nowhere else while the page shows.
        bool NoticeKey(KeyEventArgs e)
        {
            if (!_newsOpen) return false;
            if (e.KeyCode == Keys.Escape) CloseNews(false);
            else if (e.KeyCode == Keys.Left) SelectNews(_newsSel - 1);
            else if (e.KeyCode == Keys.Right) SelectNews(_newsSel + 1);
            else if (e.KeyCode == Keys.Enter) CloseNews(NoticeHasButton);
            return true;
        }

        bool ActivateNoticeHit(string id)
        {
            if (id == "news:tab") { OpenNews(_news.FindIndex(n => !_newsSeen.Contains(n.Id)) is int u && u >= 0 ? u : 0); return true; }
            if (!id.StartsWith("news:")) return false;
            if (id == "news:close") CloseNews(false);
            else if (id == "news:open") CloseNews(true);
            else if (id.StartsWith("news:card:") && int.TryParse(id.AsSpan(10), out int i)) SelectNews(i);
            return true;   // (news:block, and anything else of the page: nothing behind it)
        }

        // ---------------------------------------------------------------------------
        // The NEWS tab: the home page's right edge, as tall as its word, a dot while a post is unseen
        void PaintNewsTab(Graphics g, int W, int H)
        {
            if (_news.Count == 0) return;
            float s = _s, t = (float)(Now - _heroAt);
            float w = 34 * s, h = 132 * s, x = W - w, y = H / 2f - h / 2;
            var st = PushFade(g, Up(t, 1.4f), 0);
            float hv = Hov("news:tab", _hover == "news:tab");
            float cut = 12 * s;
            using (var p = new GraphicsPath())
            {
                p.AddPolygon(new[] { new PointF(x + cut, y), new PointF(x + w + 1, y), new PointF(x + w + 1, y + h), new PointF(x + cut, y + h), new PointF(x, y + h - cut), new PointF(x, y + cut) });
                using (var b = new SolidBrush(A(Theme.Mix(Color.FromArgb(220, Theme.Bg2), Color.FromArgb(235, Theme.Accent2), hv * 0.85f)))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Mix(Theme.Line, Theme.Accent, hv)), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            var vs = g.Save();
            g.TranslateTransform(x + w / 2, y + h / 2);
            g.RotateTransform(90);
            Theme.Label(g, "NEWS", FD(19 * s), A(Theme.Text), -h / 2, -10 * s, 20 * s, 19 * s * 0.08f, StringAlignment.Center, h);
            g.Restore(vs);
            if (NewsUnseen)
            {
                float d = 8 * s, pulse = 0.6f + 0.4f * (float)Math.Abs(Math.Sin(Now * 3));
                using var b = new SolidBrush(A(Color.FromArgb((int)(255 * pulse), Theme.Accent)));
                g.FillEllipse(b, x + w / 2 - d / 2 + 2 * s, y + 10 * s, d, d);
            }
            AddHit("news:tab", x, y, w, h);
            PopFade(g, st);
        }

        // ---------------------------------------------------------------------------
        // The news page, over everything (as the questions are)
        void PaintNoticePrompt(Graphics g, int W, int H)
        {
            var post = NewsPost;
            if (post == null) return;
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _newsOpenAt) / 0.35f));
            float pe = Theme.Ease(Clamp01((float)(Now - _newsSelAt) / 0.45f));   // (a post just chosen fades in)
            using (var b = new SolidBrush(Color.FromArgb((int)(255 * e), Theme.Bg))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("news:block", 0, 0, W, H);
            var st = PushFade(g, e, 0);

            // the picture: the right part of the page, faded into the page on its left and at the bottom
            if (_newsImages.TryGetValue(post.Id, out var img))
            {
                float ix = W * 0.34f, iw = W - ix, ih = H;
                float scale = Math.Max(iw / img.Width, ih / img.Height);
                float dw = img.Width * scale, dh = img.Height * scale;
                var cs = g.Save();
                g.SetClip(new RectangleF(ix, 0, iw, ih));
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = e * pe * 0.9f });
                    float dx = ix + (iw - dw) / 2 + 24 * s * (1 - pe), dy = (ih - dh) / 2;
                    g.DrawImage(img, new[] { new PointF(dx, dy), new PointF(dx + dw, dy), new PointF(dx, dy + dh) },
                        new RectangleF(0, 0, img.Width, img.Height), GraphicsUnit.Pixel, ia);
                }
                g.Restore(cs);
                using (var lg = new LinearGradientBrush(new RectangleF(ix - 1, 0, iw * 0.4f + 2, H), Color.FromArgb((int)(255 * e), Theme.Bg), Color.FromArgb(0, Theme.Bg), 0f))
                    g.FillRectangle(lg, ix, 0, iw * 0.4f, H);
                if (_news.Count > 1)   // (behind the cards)
                using (var lg = new LinearGradientBrush(new RectangleF(0, H * 0.55f - 1, W, H * 0.45f + 2), Color.FromArgb(0, Theme.Bg), Color.FromArgb((int)(235 * e), Theme.Bg), 90f))
                    g.FillRectangle(lg, ix, H * 0.55f, iw, H * 0.45f);
            }

            // the post, left
            float left = 104 * s, tw = Math.Min(620 * s, W * 0.5f);
            var ps = g.Save();
            g.TranslateTransform(-18 * s * (1 - pe), 0);
            float a0 = _alpha;
            _alpha = a0 * pe;
            float y = 104 * s;
            Theme.Label(g, "NEWS  ·  FROM THE OPENSMASH TEAM", FM(12 * s), A(Theme.Accent), left, y, 18 * s, 12 * s * 0.16f);
            y += 34 * s;
            // (the post's own words: drawn as they are, not looked up for a translation)
            Font titleF = FD(54 * s);
            string title = post.Title.ToUpperInvariant();
            if (title.Length > 0)
            {
                // (word-wrapped by hand, two lines at most: the second one ends in … when the rest does not fit)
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
            float cardsTop = _news.Count > 1 ? 548 * s : H;
            float btnTop = Math.Min(cardsTop - 46 * s - 40 * s, 480 * s);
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
            _alpha = a0;
            g.Restore(ps);
            if (NoticeHasButton)
            {
                float by = Math.Min(y + 28 * s, btnTop), bh = 46 * s;
                string label = post.Button.ToUpperInvariant() + (NoticeOpensPage ? "" : "  ↗");   // (the arrow: a web page)
                float bw = Math.Min(tw, Theme.TextWidth(g, label, FM(13 * s), 13 * s * 0.1f, localize: false) + 72 * s);
                Theme.ButtonAnimated(g, label, left, by, bw, bh, s, true, Hov("news:open", _hover == "news:open"), true, 13 * s, _alpha * pe, press: Press("news:open"));
                AddHit("news:open", left, by, bw, bh);
            }

            // the posts, as cards (only with more than one)
            if (_news.Count > 1)
            {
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
            }

            // CLOSE
            {
                float bw = 130 * s, bh = 38 * s, bx = left, by = H - bh - 22 * s;
                Theme.ButtonAnimated(g, "CLOSE", bx, by, bw, bh, s, false, Hov("news:close", _hover == "news:close"), true, 12 * s, _alpha, press: Press("news:close"));
                AddHit("news:close", bx, by, bw, bh);
            }
            PopFade(g, st);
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
            if (!_newsSeen.Contains(n.Id))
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
