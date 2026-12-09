using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // A notice from the OpenSmash team (OpenSmash.Core/Notices.cs): read once at start from the repository's
    // notices/launcher.json, shown once over the home page when no other question is open, as plain text with at most one
    // link to our own sites. Its id is written to config\notices_seen.txt as it is shown: it never comes back.
    public partial class LauncherForm
    {
        Notice? _noticePending, _notice;
        bool _noticePrompt, _paintedNoticePrompt;
        double _noticePromptAt;

        string NoticesSeenFile => GameFolder.ConfigFile(_repo, Notices.SeenFile);

        async Task NoticesInitAsync()
        {
            string? json = await Notices.Fetch(_httpClient, CancellationToken.None);
            if (json == null || IsDisposed) return;
            var next = Notices.Next(Notices.Parse(json), Notices.Seen(NoticesSeenFile), DateTime.UtcNow);
            if (next == null) return;
            _noticePending = next;
            Invalidate();   // (MaybeShowBootPrompts shows it at the next paint with no other question open)
        }

        // (from MaybeShowBootPrompts, the other questions first)
        bool TryShowNotice()
        {
            if (_noticePending == null || _noticePrompt) return false;
            _notice = _noticePending;
            _noticePending = null;
            Notices.MarkSeen(NoticesSeenFile, _notice.Id);
            _noticePrompt = true;
            PlayPopup();
            Invalidate();
            return true;
        }

        // The notice's button: a page of this launcher it names (Notices.Pages) when it has it, else its link.
        bool NoticeOpensPage => _notice != null && _notice.Page == "ranked" && CompetitiveOn;
        bool NoticeHasButton => _notice != null && (NoticeOpensPage || _notice.Url.Length > 0);

        void CloseNotice(bool open)
        {
            bool page = NoticeOpensPage;
            string url = _notice?.Url ?? "";
            _noticePrompt = false;
            if (open && page) ShowRankedCard();   // (LauncherForm.Arena.cs: the Play page, RANKED · SSBU ARENA)
            else if (open && url.Length > 0) OpenUrl(url);   // (already checked: https, one of our sites)
            Invalidate();
        }

        // Enter = the button when there is one, else OK; Esc = OK. The keys go nowhere else while it shows.
        bool NoticeKey(KeyEventArgs e)
        {
            if (!_noticePrompt) return false;
            if (e.KeyCode == Keys.Escape) CloseNotice(false);
            else if (e.KeyCode == Keys.Enter) CloseNotice(NoticeHasButton);
            return true;
        }

        bool ActivateNoticeHit(string id)
        {
            switch (id)
            {
                case "notice:ok": CloseNotice(false); return true;
                case "notice:open": CloseNotice(true); return true;
                case "notice:block": return true;
                default: return false;
            }
        }

        void PaintNoticePrompt(Graphics g, int W, int H)
        {
            if (_notice == null) return;
            if (_noticePrompt != _paintedNoticePrompt) { _paintedNoticePrompt = _noticePrompt; _noticePromptAt = Now; }
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _noticePromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("notice:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            float mw = 700 * s, pad = 32 * s, textW = mw - pad * 2;
            Font body = FB(14.5f * s);
            // (the card as tall as its text: the text is the notice's, up to 600 characters)
            float textH = Math.Min(260 * s, g.MeasureString(_notice.Text, body, (int)textW).Height + 4 * s);
            float mh = 34 * s + 30 * s + 22 * s + 14 * s + textH + 26 * s + 46 * s + 28 * s;
            float mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float y = my + 26 * s;
            Theme.Label(g, "FROM THE OPENSMASH TEAM", FM(12 * s), A(Theme.Accent), mx + pad, y, 18 * s, 12 * s * 0.16f);
            y += 26 * s;
            if (_notice.Title.Length > 0)   // (the notice's own words: drawn as they are, not looked up for a translation)
                Theme.DrawText(g, _notice.Title.ToUpperInvariant(), FD(30 * s), A(Theme.Text), mx + pad, y, textW, 34 * s, localize: false);
            y += 34 * s + 14 * s;
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit })
            using (var b = new SolidBrush(A(Theme.Muted)))
                g.DrawString(_notice.Text, body, b, new RectangleF(mx + pad, y, textW, textH), sf);
            y += textH + 10 * s;
            Theme.DrawText(g, "You will not see this message again.", FB(12 * s), A(Theme.Dim), mx + pad, y, textW, 18 * s);
            float bh = 46 * s, by = my + mh - bh - 28 * s, gap = 12 * s;
            float wOk = 120 * s, xOk = mx + mw - pad - wOk;
            bool link = NoticeHasButton;
            Theme.ButtonAnimated(g, "OK", xOk, by, wOk, bh, s, !link, Hov("notice:ok", _hover == "notice:ok"), true, 13 * s, _alpha, press: Press("notice:ok"));
            AddHit("notice:ok", xOk, by, wOk, bh);
            if (link)
            {
                string label = _notice.Button.ToUpperInvariant() + (NoticeOpensPage ? "" : "  ↗");   // (the arrow: a web page)
                float wOpen = Math.Min(mw - pad * 2 - wOk - gap, Theme.TextWidth(g, label, FM(13 * s), 13 * s * 0.1f, localize: false) + 64 * s);
                float xOpen = xOk - gap - wOpen;
                Theme.ButtonAnimated(g, label, xOpen, by, wOpen, bh, s, true, Hov("notice:open", _hover == "notice:open"), true, 13 * s, _alpha, press: Press("notice:open"));
                AddHit("notice:open", xOpen, by, wOpen, bh);
            }
            PopFade(g, st);
        }
    }
}
