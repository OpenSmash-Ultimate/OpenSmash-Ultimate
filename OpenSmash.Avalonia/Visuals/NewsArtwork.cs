// The News page: posts from the OpenSmash team (OpenSmash.Core/Notices.cs, fetched once at start by MainWindow.News.cs), laid
// out as the game's own News: a black top with an envelope and a yellow line under it, a wall of pictures with their titles,
// and a page for the opened post with its picture on the left, its text on the right, and OK beside the post's own button if it
// has one; the arrows under the picture turn to the post before or after. While the posts are on their way the wall shows blank cards. A post without a picture gets a white mark on a plain
// colour (its version in large figures, or what it is about). A post is read (config/news_read.txt, shared with the game) once
// it is opened; until then it wears a "New" tag, and News in the header a dot.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Core;
using SkiaSharp;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    List<Notice> _news = [];
    HashSet<string> _newsRead = [], _newsSeen = [];
    readonly Dictionary<string, Bitmap> _newsImages = [];
    int _newsSel;
    double _newsSelAt;

    Notice? NewsPost => _newsSel >= 0 && _newsSel < _news.Count ? _news[_newsSel] : null;
    bool NewsUnseen => _news.Any(n => !_newsRead.Contains(n.Id));

    /// <summary>what the page shows while there are no posts: nothing yet, a failed fetch, or that there are none</summary>
    public enum NewsAnswer { Here, Loading, Failed }
    NewsAnswer _newsAnswer;
    readonly HashSet<string> _newsAwaited = [];   // (posts whose picture is on its way)
    readonly Dictionary<string, double> _newsImageAt = [];

    public void SetNewsAnswer(NewsAnswer answer)
    {
        if (_newsAnswer == answer) return;
        _newsAnswer = answer; _newsAt = Now;
        InvalidateVisual();
    }

    /// <param name="pictures">their pictures follow: SetNewsImage is called for each post that names one</param>
    public void SetNews(List<Notice> posts, bool pictures = false)
    {
        if (_newsAnswer == NewsAnswer.Loading && _view == "news" && posts.Count > 0) _newsCameAt = Now;   // (the blank cards turn into them)
        string open = _newsOpen && _view == "news" ? NewsPost?.Id ?? "" : "";
        _news = posts; _newsAnswer = NewsAnswer.Here;
        _newsAwaited.Clear();
        if (pictures) _newsAwaited.UnionWith(posts.Where(n => n.Image.Length > 0 && !_newsImages.ContainsKey(n.Id)).Select(n => n.Id));
        NewsReadReload();
        if (open != "" && posts.FindIndex(n => n.Id == open) is >= 0 and var at) _newsSel = at;   // (it is being read: it stays)
        else if (_view == "news") NewsEnter();
        InvalidateVisual();
    }

    /// <summary>a post's picture (a PNG of a checked size: Notices.FetchImage), or null when it could not be fetched</summary>
    public void SetNewsImage(string id, byte[]? png) => ShowNewsImage(id, ReadNewsImage(png));
    internal bool HasNewsImage(string id) => _newsImages.ContainsKey(id);
    internal void ShowNewsImage(string id, Bitmap? picture)
    {
        if (_newsAwaited.Remove(id)) _newsImageAt[id] = Now;
        InvalidateVisual();
        if (picture == null) return;
        if (_newsImages.Remove(id, out var old)) old.Dispose();
        _newsImages[id] = picture;
    }
    /// <summary>reads one and cuts it (NewsCut), on any thread: a large picture takes longer than a frame</summary>
    internal static Bitmap? ReadNewsImage(byte[]? png)
    {
        if (png == null) return null;
        using var whole = Bitmap.Read(png); if (whole == null) return null;
        var cut = NewsCut(whole); const float Wide = 1920;
        float w = whole.Width * cut.Width, h = whole.Height * cut.Height, k = Math.Min(1, Wide / w);
        var shown = new Bitmap(Math.Max(1, (int)(w * k)), Math.Max(1, (int)(h * k)));
        using (var canvas = new SKCanvas(shown.Native)) using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High })
            canvas.DrawBitmap(whole, SKRect.Create(whole.Width * cut.X, whole.Height * cut.Y, w, h), SKRect.Create(shown.Width, shown.Height), paint);
        return shown;
    }

    // The part of a picture to show: all of it, or less where a plain background leaves its subject off to one side (the
    // pictures are made for the game's card, whose text covers the other side).
    static RectangleF NewsCut(SKBitmap picture)
    {
        const int W = 96, H = 54; const float Least = .62f;
        var all = new RectangleF(0, 0, 1, 1);
        using var small = picture.Resize(new SKImageInfo(W, H), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (small == null) return all;
        SKColor At(int x, int y) => small.GetPixel(x, y);
        static int Apart(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
        var ground = At(0, 0);
        for (int x = 0; x < W; x++) if (Apart(At(x, 0), ground) > 60 || Apart(At(x, H - 1), ground) > 60) return all;
        for (int y = 0; y < H; y++) if (Apart(At(0, y), ground) > 60 || Apart(At(W - 1, y), ground) > 60) return all;
        int l = W, r = 0, t = H, b = 0;
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) if (Apart(At(x, y), ground) > 170) { l = Math.Min(l, x); r = Math.Max(r, x + 1); t = Math.Min(t, y); b = Math.Max(b, y + 1); }
        if (r <= l) return all;
        float cx = (l + r) / 2f / W, cy = (t + b) / 2f / H, size = Math.Clamp(2 * Math.Min(cx, 1 - cx), Least, 1);
        if (size < (r - l) * 1.12f / W || size < (b - t) * 1.12f / H) return all;
        return new(Math.Clamp(cx - size / 2, 0, 1 - size), Math.Clamp(cy - size / 2, 0, 1 - size), size, size);
    }

    /// <summary>which posts were read, from the files again: the game's own news writes them too</summary>
    public void NewsReadReload()
    {
        if (Project == null) return;
        _newsRead = Notices.Seen(Project.ConfigFile(Notices.ReadFile));
        _newsSeen = Notices.Seen(Project.ConfigFile(Notices.SeenFile));
        InvalidateVisual();
    }

    // ---- the wall and the opened post ----
    static readonly Color NewsYellow = Color.FromArgb(255, 255, 241, 0), NewsOrange = Color.FromArgb(255, 255, 146, 22);
    const float NewsBand = 56, NewsRule = 6, NewsGap = 10, NewsMove = .15f;
    bool _newsOpen, _newsOk;   // (_newsOk: OK is the selected one of an opened post's two buttons)
    double _newsOpenAt = -9, _newsAt = -9, _newsCameAt = -9, _newsButtonAt = -9;
    float _newsScroll, _newsScrollShown;
    double _newsScrollAt;
    string _newsHover = "";

    // the first post not read yet, else the one last looked at
    void NewsEnter()
    {
        _newsOpen = false; _newsOpenAt = -9; _newsHover = _hover; _newsAt = Now;
        if (_newsAnswer == NewsAnswer.Failed) ActionRequested?.Invoke("newsagain");   // (coming back asks again)
        int unread = _news.FindIndex(n => !_newsRead.Contains(n.Id));
        SelectNews(unread >= 0 ? unread : _newsSel);
        _newsScrollShown = _newsScroll;
    }

    void SelectNews(int i)
    {
        if (_news.Count == 0) return;
        _newsSel = Math.Clamp(i, 0, _news.Count - 1);
        _newsSelAt = Now;
        NewsShowSelected();
        InvalidateVisual();
    }

    void OpenNewsPost(int i)
    {
        if (_news.Count == 0) return;
        if (!_newsOpen) _newsJustRead.Clear();
        if (i != _newsSel) SelectNews(i); else NewsShowSelected();
        _newsOpen = true; _newsOk = true; _newsOpenAt = _newsButtonAt = Now; _newsHover = _hover;
        InvalidateVisual();
        string id = _news[_newsSel].Id;
        if (Project != null && _newsSeen.Add(id)) Notices.MarkSeen(Project.ConfigFile(Notices.SeenFile), id);
        if (Project != null && _newsRead.Add(id)) { Notices.MarkRead(Project.ConfigFile(Notices.ReadFile), id); _newsJustRead.Add(id); }
    }

    // From an opened post straight to the one before or after it, in the wall's order.
    double _newsTurnAt = -9; int _newsTurnFrom, _newsTurnWay;
    void TurnNewsPost(int way)
    {
        int from = _newsSel, to = from + way;
        if (to < 0 || to >= _news.Count) { Bump(way < 0 ? Key.Up : Key.Down); return; }
        double opened = _newsOpenAt;
        OpenNewsPost(to);
        _newsOpenAt = opened; _newsScrollShown = _newsScroll;   // (the page stays open; the wall behind it goes along)
        (_newsTurnAt, _newsTurnFrom, _newsTurnWay) = (Now, from, way);
    }

    // (posts read since the wall was last left: back on it, their "New" tags are seen to go)
    readonly HashSet<string> _newsJustRead = []; double _newsBackAt = -9;
    const float TagStays = .22f, TagGoes = .2f;

    /// <summary>from an opened post back to the wall; false when none is open</summary>
    bool NewsBack()
    {
        if (!_newsOpen) return false;
        _newsOpen = false; _newsOpenAt = _newsBackAt = Now; _newsHover = _hover;
        InvalidateVisual();
        return true;
    }

    // The post's button: the page of this launcher it names when there is one here, else its link.
    bool NewsPageHere(string? page) => page == "ranked" && RankedShown;
    bool NewsOpensPage => NewsPageHere(NewsPost?.Page);
    bool NewsHasButton => NewsPost is { Button.Length: > 0 } && (NewsOpensPage || NewsPost.Url.Length > 0);

    bool ActivateNews(string id)
    {
        if (id == "nav:back" && _view == "news") return NewsBack();
        if (!id.StartsWith("news:")) return false;
        if (id == "news:again") ActionRequested?.Invoke("newsagain");
        else if (id == "news:ok") NewsBack();
        else if (id is "news:before" or "news:after") TurnNewsPost(id == "news:after" ? 1 : -1);
        else if (id == "news:open")
        {
            if (NewsOpensPage) OpenNewsPage(NewsPost!.Page);
            else if (NewsHasButton) ActionRequested?.Invoke("newslink");
        }
        else if (int.TryParse(id.AsSpan(5), out int i)) OpenNewsPost(i);
        return true;
    }
    /// <summary>a post's page (Notices.Pages), from the News page or the game's news: Ranked's menu under Play</summary>
    internal void OpenNewsPage(string page)
    {
        if (!NewsPageHere(page) || IsInstaller || HasPrompt) return;
        OpenPlayPage(); _keys = true; _hover = ""; OpenPlayMenu("arena");
    }
    /// <summary>the shown post's link (https, one of the project's own sites: Notices.SafeLink)</summary>
    public string NewsLink => Notices.SafeLink(NewsPost?.Url ?? "");

    bool HandleNewsKey(Key key)
    {
        if (_newsOpen)
        {
            if (key is Key.Left or Key.Right) { if (NewsHasButton && _newsOk != (key == Key.Right)) SelectNewsButton(key == Key.Right); else Bump(key); }   // (Feel.cs)
            else if (key is Key.Up or Key.Down) TurnNewsPost(key == Key.Down ? 1 : -1);
            else if (key == Key.Enter) Activate(_newsOk ? "news:ok" : "news:open");
            else if (key == Key.Back) NewsBack();
            else return false;
            return true;
        }
        if (_newsAnswer == NewsAnswer.Failed && key == Key.Enter) { Activate("news:again"); return true; }
        int cols = NewsColumns, at = _newsSel;
        if (key == Key.Left) at = at % cols > 0 ? at - 1 : at;   // (they stay in their row)
        else if (key == Key.Right) at = at % cols < cols - 1 ? at + 1 : at;
        else if (key == Key.Up) at = at >= cols ? at - cols : at;
        else if (key == Key.Down) at = at + cols < _news.Count ? at + cols : at / cols < (_news.Count - 1) / cols ? _news.Count - 1 : at;
        else if (key == Key.Enter) { Activate("news:" + at); return true; }
        else return false;
        if (WayBack("news:" + _newsSel, key, _ => true) is { } back && int.TryParse(back.AsSpan(5), out int came) && came < _news.Count) at = came;   // (from the last post of a short row back up)
        if (at != _newsSel) _lastMove = ("news:" + _newsSel, "news:" + at, key);
        if (at != _newsSel && at >= 0 && at < _news.Count) SelectNews(at); else Bump(key);
        return true;
    }

    void SelectNewsButton(bool ok)
    {
        if (_newsOk == ok) return;
        _newsOk = ok; _newsButtonAt = Now;
        InvalidateVisual();
    }

    double _newsStrokeAt = -9; bool _newsStroked;   // (a trackpad: one stroke, however long it runs on, is one post)
    void NewsWheel(double dy)
    {
        if (_newsOpen && dy != Math.Truncate(dy))
        {
            if (Now - _newsStrokeAt > .3) _newsStroked = false;
            _newsStrokeAt = Now; if (_newsStroked || (dy = WheelWhole(dy)) == 0) return;
            _newsStroked = true;
        }
        if (!_newsOpen) _newsScroll = Math.Clamp(_newsScroll - (float)dy * 60, 0, NewsScrollMax);
        else if (Math.Abs(dy) >= .5 && Now - _newsTurnAt > .25 && _newsSel - Math.Sign(dy) is var to && to >= 0 && to < _news.Count) TurnNewsPost(-Math.Sign(dy));   // (one turn of a fast wheel is one post)
    }

    // ---- where things are ----
    float NewsTop => HeaderH + NewsBand + NewsRule;
    // (three pictures side by side, as in the game; two larger ones when there are no more than two posts)
    int NewsColumns => Math.Clamp((int)((ClientSize.Width / _s - 2 * Gutter + NewsGap) / (250 + NewsGap)), 1, _news.Count <= 2 ? 2 : 3);
    (float W, float Picture, float H) NewsCardSize
    {
        get
        {
            int cols = NewsColumns;
            float cw = ClientSize.Width / _s - 2 * Gutter, w = (cw - (cols - 1) * NewsGap) / cols, picture = w * 9 / 16;
            return (w, picture, picture + (w < 320 ? 64 : cols == 3 ? 46 : 54));   // (narrow cards: titles in two lines)
        }
    }
    float NewsRoom => ClientSize.Height / _s - StatusH - NewsTop;
    // (a single row that leaves room stands in the middle of it)
    float NewsFirst => _news.Count > NewsColumns ? 18 : Math.Max(18, (NewsRoom - NewsCardSize.H) / 2);
    float NewsScrollMax => _news.Count == 0 ? 0 : Math.Max(0, 18 + ((_news.Count - 1) / NewsColumns + 1) * (NewsCardSize.H + NewsGap) - NewsGap + 18 - NewsRoom);
    RectangleF NewsCardPlace(int i)
    {
        float s = _s; var (w, _, h) = NewsCardSize; int cols = NewsColumns;
        return new((Gutter + i % cols * (w + NewsGap)) * s, (NewsTop + NewsFirst + i / cols * (h + NewsGap) - _newsScrollShown) * s, w * s, h * s);
    }
    void NewsShowSelected()
    {
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        float h = NewsCardSize.H, y = _newsSel / NewsColumns * (h + NewsGap);
        _newsScroll = Math.Clamp(Math.Clamp(_newsScroll, y + h + 36 - NewsRoom, Math.Max(y, y + h + 36 - NewsRoom)), 0, NewsScrollMax);
    }

    // ---- painting ----
    // (a post's own words are drawn as they are, never looked up for a translation; a letter the heavy face lacks: all in bold)
    // A heavy line's letters, spaced as the launcher's names are (Lettering.cs); null where the face lacks one of them.
    readonly Dictionary<string, (GraphicsPath Path, float W)> _newsNames = [];
    (GraphicsPath Path, float W)? NewsName(string text)
    {
        if (!FH(100).FontFamily.Face.ContainsGlyphs(text)) return null;
        string key = OpenSmash.Launcher.UiLocale.Language + text;
        if (_newsNames.TryGetValue(key, out var known)) return known;
        if (_newsNames.Count > 300) { foreach (var old in _newsNames.Values) old.Path.Dispose(); _newsNames.Clear(); }
        // (a little more between words than in the short names of the menus: these are read as sentences, and small. Two upright
        // stems, as in "1v1 is", need more than two round letters to look as far apart)
        const float Words = 11, Stems = 9, Tight = 2.2f; var f = FH(100); var path = new GraphicsPath(); var (at, w) = Spaced(text); int from = 0; float more = 0; string last = "";
        foreach (var (c, x) in at)
        {
            int i = text.IndexOf(c, from, StringComparison.Ordinal);
            if (i > from && last != "") more += Words + Stems * Math.Max(0, 1 - (LetterOf(last).Right[10..24].Average() + LetterOf(c).Left[10..24].Average()) / 5);
            if (last != "") more -= Tight;   // (sentences sit a little closer than the menus' names)
            from = i + c.Length; last = c;
            path.AddString(c, f.FontFamily, (int)f.Style, 100, new PointF(x + more, 0), ArtworkTheme.Typo);
        }
        return _newsNames[key] = (path, w + more);
    }
    float NewsNameWidth(Graphics g, string text, float px) => NewsName(text)?.W * px / 100 ?? ArtworkTheme.TextWidth(g, text, FB(px, true), 0, false);
    void DrawNewsName(Graphics g, string text, float px, Color ink, float x, float y, float h, float middle = 0)
    {
        if (NewsName(text) is not { } name) { DrawNewsLine(g, text, FB(px, true), ink, x, y, h, middle); return; }
        float k = px / 100; var (cap, top) = ArtworkTheme.Caps(FH(100));
        if (middle > 0) x += (middle - name.W * k) / 2;
        var st = g.Save();
        g.TranslateTransform(x, y + (h - cap * k) / 2 - top * k); g.ScaleTransform(k, k);
        using (var b = new SolidBrush(ink)) g.FillPath(b, name.Path);
        g.Restore(st);
    }
    string NewsNameFit(Graphics g, string text, float px, float max)
    {   // (with three full stops: the heavy face draws "…" at half height)
        if (NewsNameWidth(g, text, px) <= max) return text;
        string whole = text;
        while (text.Length > 1 && NewsNameWidth(g, text + "...", px) > max) text = text[..^1];
        return NewsCutShort(text, whole);
    }
    // (cut between two words where that loses little)
    static string NewsCutShort(string text, string whole)
    {
        if (text.Length < whole.Length && whole[text.Length] != ' ' && text.LastIndexOf(' ') is var at && at > text.Length * .7f) text = text[..at];
        return text.TrimEnd(' ', ',', ':', ';', '.') + "...";
    }
    string NewsFit(Graphics g, string text, Font f, float max)
    {
        if (ArtworkTheme.TextWidth(g, text, f, 0, false) <= max) return text;
        string whole = text;
        while (text.Length > 1 && ArtworkTheme.TextWidth(g, text + "...", f, 0, false) > max) text = text[..^1];
        return NewsCutShort(text, whole);
    }
    void DrawNewsLine(Graphics g, string text, Font f, Color ink, float x, float y, float h, float middle = 0)
    {
        var (cap, top) = ArtworkTheme.Caps(f);
        if (middle > 0) x += (middle - ArtworkTheme.TextWidth(g, text, f, 0, false)) / 2;
        using var b = new SolidBrush(ink);
        g.DrawString(text, f, b, x, y + (h - cap) / 2 - top, ArtworkTheme.Typo);
    }

    void PaintNews(Graphics g, int W, int H)
    {
        float s = _s, bottom = H - StatusH * s;
        // the wall follows the wheel and the arrows quickly, not at once
        float dt = (float)Math.Clamp(Now - _newsScrollAt, 0, 1); _newsScrollAt = Now;
        _newsScroll = Math.Clamp(_newsScroll, 0, NewsScrollMax);
        _newsScrollShown += (_newsScroll - _newsScrollShown) * (1 - MathF.Exp(-dt * 32));
        if (Math.Abs(_newsScroll - _newsScrollShown) < .3f) _newsScrollShown = _newsScroll;

        float move = Clamp01((float)(Now - _newsOpenAt) / NewsMove), open = 1 - (1 - move) * (1 - move); if (!_newsOpen) open = 1 - open;   // (quick at first, slower as it arrives: both ways)
        if (open * 1.5f < 1 || !_newsOpen) PaintNewsWall(g, W, bottom, !_newsOpen);   // (from there on the post's page covers it)
        if (NewsPost is { } post && open > 0) PaintNewsPost(g, post, W, bottom, open);
        _alpha = 1;
        _soundAt = _newsOpen ? "post:" + _newsSel + _newsOk : "wall:" + _newsSel;   // (MenuSounds.cs)
    }

    void PaintNewsWall(Graphics g, int W, float bottom, bool live)
    {
        float s = _s, top = NewsTop * s;
        using (var b = new SolidBrush(Color.FromArgb(255, 235, 235, 235))) g.FillRectangle(b, 0, HeaderH * s, W, bottom - HeaderH * s);
        if (_news.Count == 0 && _newsAnswer == NewsAnswer.Loading)
        {
            _help = UiLocaleText("Loading...");
            PaintNewsBlank(g, W, ArtworkTheme.Ease(Clamp01((float)(Now - Math.Max(_viewAt, _newsAt) - .1) / .15f)));   // (not in the first moment: a quick answer doesn't flicker)
        }
        else if (_news.Count == 0) PaintNoNews(g, W, top, bottom);
        else
        {
            if (live && _hover != _newsHover) { _newsHover = _hover; if (_hover.StartsWith("news:") && int.TryParse(_hover.AsSpan(5), out int under) && under != _newsSel && under < _news.Count) (_newsSel, _newsSelAt) = (under, Now); }   // (while painting: no InvalidateVisual here, Avalonia refuses it)
            if (Now - _newsCameAt < .15) PaintNewsBlank(g, W, 1 - ArtworkTheme.Ease((float)(Now - _newsCameAt) / .15f));
            var st = g.Save();
            g.SetClip(new RectangleF(0, top, W, bottom - top));
            for (int i = 0; i < _news.Count; i++) if (i != _newsSel) PaintNewsCard(g, i, top, bottom, live);
            PaintNewsCard(g, _newsSel, top, bottom, live);   // (last: its frame lies over its neighbours)
            g.Restore(st);
            if (NewsScrollMax > 0) PaintNewsBar(g, W, top, bottom);
            if (live && NewsPost is { } post) _help = post.Subtitle != "" ? post.Subtitle : post.Text.Split('\n')[0];
        }
        PaintNewsBand(g, W);
        if (live) NewsPrepare(W, bottom);
    }

    // How far down the wall is: a slim bar in the right margin.
    void PaintNewsBar(Graphics g, int W, float top, float bottom)
    {
        float s = _s, w = 5 * s, x = W - Math.Min(Gutter / 2, 28) * s - w / 2, y = top + 18 * s, h = bottom - top - 36 * s, room = NewsRoom, part = h * room / (room + NewsScrollMax);
        _alpha = Clamp01((float)(Now - Math.Max(_viewAt, _newsAt)) / .15f);
        using (var p = ArtworkTheme.RoundRect(x, y, w, h, w / 2)) using (var b = new SolidBrush(A(Color.FromArgb(255, 214, 215, 216)))) g.FillPath(b, p);
        using (var p = ArtworkTheme.RoundRect(x, y + (h - part) * _newsScrollShown / NewsScrollMax, w, part, w / 2)) using (var b = new SolidBrush(A(Color.FromArgb(255, 96, 98, 100)))) g.FillPath(b, p);
        _alpha = 1;
    }

    // The black top: the envelope and the page's name in yellow, dots growing towards the right, a yellow line below.
    void PaintNewsBand(Graphics g, int W)
    {
        float s = _s, y = HeaderH * s - 1, h = NewsBand * s + 1;
        g.DrawImage(Drawn("news:band", W, h, (to, w, h) =>
        {
            using (var b = new SolidBrush(Color.Black)) to.FillRectangle(b, 0, 0, w, h);
            NewsDots(to, w, h, Color.FromArgb(255, 74, 74, 74), 13.5f * s, (x, _) => (x / w - .52f) / .44f);
        }), new RectangleF(0, y, W, h), _alpha);
        using (var b = new SolidBrush(A(NewsYellow))) g.FillRectangle(b, 0, y + h, W, NewsRule * s);
        for (int i = 0; i < 5; i++) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .11f - .02f * i)))) g.FillRectangle(b, 0, y + h + (NewsRule + i) * s, W, s);
        float cy = y + h / 2, u = 46 * s / 48, x = Gutter * s, px = 29 * s;
        DrawMark(g, "news", (a, b) => new(x + a * u, cy + (b - 24) * u), NewsYellow);
        PaintName(g, "News", x + 62 * s + NameWidth("News", px) / 2, cy, px, NewsYellow, 0, Color.Transparent);
    }

    // Dots in staggered rows; `size` from 0 (none) to 1 (they touch and run together).
    void NewsDots(Graphics g, float w, float h, Color c, float step, Func<float, float, float> size)
    {
        using var p = new GraphicsPath();
        float row = step / 2; bool any = false;
        for (int j = 0; j * row < h + step; j++)
            for (float x = j % 2 * step / 2; x < w + step; x += step)
            {
                float r = Clamp01(size(x, j * row)) * step * .46f;
                if (r < .5f) continue;
                p.AddEllipse(new RectangleF(x - r, j * row - r, 2 * r, 2 * r)); any = true;
            }
        if (any) using (var b = new SolidBrush(c)) g.FillPath(b, p);
    }

    void PaintNewsCard(Graphics g, int i, float top, float bottom, bool live)
    {
        float s = _s; var r = NewsCardPlace(i); var post = _news[i]; bool on = i == _newsSel;
        if (r.Bottom < top - 12 * s || r.Y > bottom + 12 * s) return;
        bool came = _newsCameAt == _newsAt; float late = came ? 0 : .02f + Math.Min(5, i - (int)(_newsScrollShown / (NewsCardSize.H + NewsGap)) * NewsColumns) * .022f;
        float there = ArtworkTheme.Ease(Clamp01((float)(Now - Math.Max(_viewAt, _newsAt) - late) / .15f));
        if (there <= 0) return;   // (its picture is first drawn when it comes in: not all of them in the page's first frame)
        var st = PushFade(g, there, came ? 0 : 20 * s);
        float since = (float)(Now - _newsSelAt), ph = NewsCardSize.Picture * s, edge = MathF.Ceiling(4 * s);
        r = new(MathF.Round(r.X), MathF.Round(r.Y), MathF.Round(r.Width), MathF.Round(r.Height));
        if (on) Pressable(g, live ? "news:" + i : "", Corners(r, 8 * s), Card); else Card();
        PopFade(g, st);
        var seen = RectangleF.Intersect(r, new RectangleF(0, top, ClientSize.Width, bottom - top));
        if (live && seen.Height > 1) AddHit("news:" + i, seen.X, seen.Y, seen.Width, seen.Height);

        void Card()
        {
            if (on)
            {   // (the frame closes in on it)
                float o = (8 + 10 * (1 - ArtworkTheme.Ease(Clamp01(since / .07f)))) * s;
                using var b = new SolidBrush(A(NewsFrame)); g.FillRectangle(b, r.X - o, r.Y - o, r.Width + 2 * o, r.Height + 2 * o);
            }
            // the whole card is one picture, moved and faded as such
            bool blank = _newsAwaited.Contains(post.Id), unread = !_newsRead.Contains(post.Id);
            string look = $"news:card:{OpenSmash.Launcher.UiLocale.Language}:{post.Id}:{post.Title}:{blank}:{unread}:{_newsImages.GetValueOrDefault(post.Id)?.GetHashCode()}";
            var card = Drawn(look, r.Width + 2 * edge, r.Height + 2 * edge, (to, _, _) => DrawNewsCard(to, post, new(edge, edge, r.Width, r.Height), ph, unread));
            g.DrawImage(card, new RectangleF(r.X - edge, r.Y - edge, card.Width, card.Height), _alpha);
            if (on && Lively && !blank && !_newsImages.ContainsKey(post.Id))
            {   // (only the selected one's mark moves)
                PaintNewsOwn(g, post, new(r.X, r.Y, r.Width, MathF.Ceiling(ph)), true, since + .1f);
                if (unread) PaintNewsTag(g, r.Right - 12 * s, r.Y + 12 * s, r.Width < 320 * s ? .8f : 1);
            }
            if (on && Lively) RunTitle();
            if (Lively && _newsJustRead.Contains(post.Id) && (float)(Now - _newsBackAt) - TagStays is var gone && gone < TagGoes)
            {   // (it swells a little and shrinks to nothing)
                float p = Clamp01(gone / TagGoes), k = p < .3f ? 1 + .15f * p / .3f : 1.15f * (1 - (p - .3f) / .7f) * (1 + (p - .3f) * .4f);
                if (k > .03f)
                {
                    float z = r.Width < 320 * s ? .8f : 1, tx = r.Right - 12 * s - NewsTagWidth(z) / 2, ty = r.Y + 12 * s + 12.5f * s * z;
                    var small = g.Save(); g.TranslateTransform(tx, ty); g.ScaleTransform(k, k);
                    PaintNewsTag(g, NewsTagWidth(z) / 2, -12.5f * s * z, z);
                    g.Restore(small);
                }
            }
            if (blank) NewsShine(g, new(r.X, r.Y, r.Width, ph));
            else if (_newsImageAt.TryGetValue(post.Id, out double shown) && Now - shown < .15) using (var b = new SolidBrush(A(ArtworkTheme.Fade(NewsGrey, 1 - (float)(Now - shown) / .15f)))) g.FillRectangle(b, r.X, r.Y, r.Width, ph);
            if (on)
            {
                float k = 5 * s;
                using (var pen = new Pen(A(Color.Black), k)) g.DrawRectangle(pen, r.X + k / 2, r.Y + k / 2, r.Width - k, r.Height - k);
                if (since < .2f && Lively)
                {   // (a white stripe crosses its picture, thinner as it goes: white over all of it would turn a dark picture grey)
                    float at = since / .2f; at = 1 - (1 - at) * (1 - at); float lean = ph * .3f, wide = r.Width * .3f * (1 - at), x = r.X - lean + (r.Width + 2 * lean) * at;
                    var clip = g.Save(); g.SetClip(new RectangleF(r.X + k, r.Y + k, r.Width - 2 * k, ph - k), CombineMode.Intersect);
                    using (var b = new SolidBrush(A(Color.White))) g.FillPolygon(b, [new(x + lean - wide, r.Y), new(x + lean, r.Y), new(x - lean, r.Y + ph), new(x - lean - wide, r.Y + ph)]);
                    g.Restore(clip);
                }
            }
        }

        // A selected card's title that was cut runs past once it has been looked at for a moment, and again after a pause.
        void RunTitle()
        {
            var (px, room, narrow) = NewsTitleSize(r.Width); if (narrow) return;
            float wide = NewsNameWidth(g, post.Title, px); if (wide <= room) return;
            float gap = 70 * s, lap = wide + gap, speed = 95 * s, still = 1.1f, t = (since - still) % (lap / speed + still);
            if (since < still) return;
            float at = Math.Min(Math.Max(t, 0) * speed, lap), x = r.X + (r.Width - room) / 2, y = r.Y + ph + 5 * s, h = r.Height - ph - 10 * s, soft = 18 * s;
            var clip = g.Save(); g.SetClip(new RectangleF(x - soft, y, room + 2 * soft, h), CombineMode.Intersect);
            using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, x - soft, y, room + 2 * soft, h);
            foreach (float from in new[] { x - at, x - at + lap }) if (from < x + room + soft) DrawNewsName(g, post.Title, px, A(Color.FromArgb(255, 12, 12, 12)), from, r.Y + ph, r.Height - ph);
            for (int k = 0; k < 6; k++) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .3f))))
            {   // (its ends are soft)
                float w = soft * (6 - k) / 6;
                g.FillRectangle(b, x - soft, y, w, h); g.FillRectangle(b, x + room + soft - w, y, w, h);
            }
            g.Restore(clip);
        }
    }
    (float Px, float Room, bool Narrow) NewsTitleSize(float cardW) { bool narrow = cardW < 320 * _s; return ((NewsColumns == 3 || narrow ? 17 : 20) * _s, cardW - (narrow ? 32 : 48) * _s, narrow); }
    static (float X, float Y)[] Corners(RectangleF r, float off) => [(r.X - off, r.Y - off), (r.Right + off, r.Y - off), (r.Right + off, r.Bottom + off), (r.X - off, r.Bottom + off)];
    // (it breathes as the yellow frames of the other pages do: Feel.cs)
    Color NewsFrame => ArtworkTheme.Mix(NewsOrange, Color.White, .4f * Breath);
    void DrawNewsCard(Graphics g, Notice post, RectangleF r, float ph, bool unread)
    {
        float s = _s;
        for (int k = 3; k > 0; k--) using (var b = new SolidBrush(ArtworkTheme.Fade(Color.Black, .07f))) g.FillRectangle(b, r.X - k * .6f * s, r.Y + .5f * s, r.Width + k * 1.2f * s, r.Height + k * .9f * s);
        using (var b = new SolidBrush(Color.White)) g.FillRectangle(b, r.X, r.Y, r.Width, r.Height);
        if (NewsPicture(post, r.Width, ph) is { } picture) g.DrawImage(picture, new RectangleF(r.X, r.Y, r.Width, MathF.Ceiling(ph)));
        else PaintNewsOwn(g, post, new(r.X, r.Y, r.Width, MathF.Ceiling(ph)), false);
        if (unread) PaintNewsTag(g, r.Right - 12 * s, r.Y + 12 * s, r.Width < 320 * s ? .8f : 1);
        var (px, room, narrow) = NewsTitleSize(r.Width); float lh = 24 * s;
        var title = narrow ? NewsLines(post.Title, t => NewsNameWidth(g, t, px), room) : [post.Title];
        if (title.Count > 2) title = [title[0], string.Join(' ', title.Skip(1))];
        float ty = r.Y + ph + (r.Height - ph - title.Count * lh) / 2;
        foreach (string line in title) { DrawNewsName(g, NewsNameFit(g, line, px, room), px, Color.FromArgb(255, 12, 12, 12), r.X, ty, lh, r.Width); ty += lh; }
    }

    // ---- on its way ----
    static readonly Color NewsGrey = Color.FromArgb(255, 216, 217, 219);
    Bitmap NewsBlankPicture(float w, float h) => Drawn("news:blank", w, h, (g, w, h) =>
    {
        using (var b = new SolidBrush(NewsGrey)) g.FillRectangle(b, 0, 0, w, h);
        float u = h * .42f / 48;
        DrawMark(g, "news", (a, b) => new(w / 2 + (a - 24) * u, h / 2 + (b - 24) * u), Color.FromArgb(255, 234, 235, 236));
    });
    // a slanted light that passes over, once a second and a bit
    void NewsShine(Graphics g, RectangleF r)
    {
        if (_calm) return; KeepsMoving(); float at = (float)(Now % 1.2 / .8), half = r.Height * .22f, lean = r.Height * .3f;
        if (at > 1) return;
        float x = r.X - half - lean + (r.Width + 2 * (half + lean)) * at;
        var st = g.Save(); g.SetClip(r, CombineMode.Intersect);
        for (int i = 0; i < 3; i++)
        {
            float d = half * (1 - i * .3f);
            using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .2f)));
            g.FillPolygon(b, [new(x - d + lean, r.Y), new(x + d + lean, r.Y), new(x + d - lean, r.Bottom), new(x - d - lean, r.Bottom)]);
        }
        g.Restore(st);
    }
    // The wall before the posts are there: blank cards where they will stand.
    void PaintNewsBlank(Graphics g, int W, float there)
    {
        if (there <= 0) return;
        float s = _s, ph = NewsCardSize.Picture * s;
        for (int i = 0; i < NewsColumns; i++)
        {
            var r = NewsCardPlace(i);
            _alpha = there;
            using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, r.X, r.Y, r.Width, r.Height);
            g.DrawImage(NewsBlankPicture(r.Width, ph), new RectangleF(r.X, r.Y, MathF.Ceiling(r.Width), MathF.Ceiling(ph)), _alpha);
            using (var p = ArtworkTheme.RoundRect(r.X + r.Width * .24f, (r.Y + ph + r.Bottom) / 2 - 7 * s, r.Width * .52f, 14 * s, 7 * s)) using (var b = new SolidBrush(A(Color.FromArgb(255, 228, 229, 230)))) g.FillPath(b, p);
            NewsShine(g, r);
        }
        _alpha = 1;
    }

    // The tag of a post not read yet, its top right corner at (right, y).
    float NewsTagWidth(float size) => NameWidth(UiLocaleText("New").ToUpperInvariant(), 15 * _s * size) + 26 * _s * size;
    void PaintNewsTag(Graphics g, float right, float y, float size)
    {
        string text = UiLocaleText("New").ToUpperInvariant();
        float s = _s * size, px = 15 * s, h = 25 * s, w = NewsTagWidth(size);
        using (var p = ArtworkTheme.RoundRect(right - w, y, w, h, h / 2)) using (var b = new SolidBrush(A(Color.FromArgb(255, 246, 222, 88)))) g.FillPath(b, p);
        PaintName(g, text, right - w / 2, y + h / 2, px, Color.FromArgb(255, 120, 82, 8), 0, Color.Transparent);
    }

    // ---- a post's picture ----
    // Its own, filling the place; null where it has none.
    Bitmap? NewsPicture(Notice post, float w, float h)
    {
        if (_newsAwaited.Contains(post.Id)) return NewsBlankPicture(w, h);
        if (!_newsImages.TryGetValue(post.Id, out var img)) return null;
        return Drawn("news:image:" + post.Id + img.GetHashCode(), w, h, (g, w, h) =>
        {
            float k = Math.Max(w / img.Width, h / img.Height), iw = img.Width * k, ih = img.Height * k;
            if (ih > h * 1.04f && NewsPlainSides(img))
            {   // (a low window: all of it, its plain sides drawn out to the edges)
                k = h / img.Height; iw = img.Width * k; float x = (w - iw) / 2;
                g.DrawImage(img, new RectangleF(x, 0, iw, h));
                for (int y = 0; y < (int)h; y++)
                    foreach (var (from, to, at) in new[] { (0f, x + 1, 2), (x + iw - 1, w, img.Width - 3) })
                    {
                        var c = img.Native.GetPixel(at, Math.Clamp((int)(y / k), 0, img.Height - 1));
                        using var b = new SolidBrush(Color.FromArgb(255, c.Red, c.Green, c.Blue)); g.FillRectangle(b, from, y, to - from, 1);
                    }
                return;
            }
            g.DrawImage(img, new RectangleF((w - iw) / 2, (h - ih) / 2, iw, ih));
        });
    }

    // Whether a picture's left and right edges are each nearly one colour.
    static bool NewsPlainSides(Bitmap img)
    {
        foreach (int x in new[] { 2, img.Width - 3 })
        {
            var first = img.Native.GetPixel(x, 0);
            for (int i = 1; i < 32; i++)
            {
                var c = img.Native.GetPixel(x, (img.Height - 1) * i / 31);
                if (Math.Abs(c.Red - first.Red) + Math.Abs(c.Green - first.Green) + Math.Abs(c.Blue - first.Blue) > 60) return false;
            }
        }
        return true;
    }

    // A post without one gets a white mark on a plain colour, by what it is about: a version's number, or one of the marks the
    // launcher has for the thing it names.
    static readonly System.Text.RegularExpressions.Regex VersionNumber = new(@"\b\d+(\.\d+){1,3}\b");
    static (string Word, string Mark, Color Ground)[] NewsMarks =>   // (not a stored list: the colours of SmashLook.cs may be set later than this)
    [
        ("hdr", "hdr", HdrGreen), ("preset", "presets", ModdedBlue), ("mod", "mods", ModdedBlue), ("ranked", "arena", PlayRed), ("arena", "arena", PlayRed),
        ("controller", "pad", Slate), ("room", "room", Color.FromArgb(255, 118, 66, 178)), ("discord", "room", Color.FromArgb(255, 88, 101, 242)), ("community", "room", Color.FromArgb(255, 118, 66, 178)),
    ];
    (Color Ground, string Mark, string Version) NewsOwn(Notice post)
    {
        if (post.Page == "ranked") return (PlayRed, "arena", "");
        if (VersionNumber.Match(post.Title) is { Success: true } number) return (Color.FromArgb(255, 22, 23, 25), "", number.Value);
        foreach (var (word, mark, ground) in NewsMarks) if (System.Text.RegularExpressions.Regex.IsMatch(post.Title, $@"\b{word}s?\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return (ground, mark, "");
        return (Color.FromArgb(255, 0, 134, 148), "vanilla", "");   // (none of the places' colours)
    }
    // Drawn straight on the window at any size. A living one lands `since` seconds after it was chosen and then floats a little (Feel.cs).
    void PaintNewsOwn(Graphics g, Notice post, RectangleF r, bool living, float since = 9)
    {
        var (ground, mark, version) = NewsOwn(post);
        using (var b = new SolidBrush(A(ground))) g.FillRectangle(b, r);
        float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, size = r.Height * .6f;
        if (mark != "")
        {
            if (living) { LivingMark(g, mark, cx, cy, size, Color.White, since); return; }
            var box = MarkBox(mark); float z = size / 48;
            DrawMark(g, mark, (x, y) => new(cx + (x - box.X - box.Width / 2) * z, cy + (y - box.Y - box.Height / 2) * z), Color.White);
            return;
        }
        bool moves = living && Lively; float t = moves ? (float)(Now % 1000) : 0, k = moves ? .9f + .1f * Land(since / .28f) : 1;
        var st = g.Save();
        g.TranslateTransform(cx, cy + size * .02f * Life * MathF.Sin(t * MathF.Tau / 3.6f)); g.ScaleTransform(k, k);
        PaintVersion(g, version, r.Width, r.Height);
        g.Restore(st);
    }
    // "Ver. 0.6.0" in large white letters over a slanted line, its middle at 0, 0.
    void PaintVersion(Graphics g, string number, float w, float h)
    {
        // (the two parts closer together than a space sets them)
        const string word = "Ver."; float Wide(float at) => NameWidth(word, at) + at * .2f + NameWidth(number, at);
        float px = h * .44f * Math.Min(1, w * .8f / Wide(h * .44f)), tw = Wide(px), cy = -px * .1f, vw = NameWidth(word, px), nw = NameWidth(number, px);
        PaintName(g, word, -tw / 2 + vw / 2, cy, px, Color.White, 0, Color.Transparent);
        PaintName(g, number, tw / 2 - nw / 2, cy, px, Color.White, 0, Color.Transparent);
        float y = cy + px * .5f, l = -tw / 2 - h * .02f, r = tw / 2 + h * .02f, thick = h * .022f;
        using var white = new SolidBrush(A(Color.White));
        g.FillPolygon(white, [new(l + thick, y), new(r + thick, y), new(r - thick * .4f, y + thick), new(l - thick * .4f, y + thick)]);
    }

    // No posts: there are none, or they could not be fetched, which has a button to try again.
    void PaintNoNews(Graphics g, int W, float top, float bottom)
    {
        bool failed = _newsAnswer == NewsAnswer.Failed;
        float s = _s, cx = W / 2f, cy = (top + bottom) / 2 - (failed ? 48 : 12) * s, u = 128 * s / 48; string text = failed ? "Couldn't load the news" : "No news right now";
        var st = PushFade(g, ArtworkTheme.Ease(Clamp01((float)(Now - Math.Max(_viewAt, _newsAt) - .02f) / .15f)), 20 * s);
        DrawMark(g, "news", (a, b) => new(cx + (a - 24) * u, cy - 40 * s + (b - 24) * u), Color.FromArgb(255, 190, 192, 194));
        float px = 30 * s; px *= Math.Min(1, (W - 48 * s) / NameWidth(text, px));
        PaintName(g, text, cx, cy + 50 * s, px, Color.FromArgb(255, 40, 42, 44), 0, Color.Transparent);
        if (failed) PaintNewsButton(g, "news:again", UiLocaleText("Retry"), cx - 120 * s, cy + 100 * s, 240 * s, 58 * s, true, Math.Max(_viewAt, _newsAt), true);
        _help = UiLocaleText(failed ? "Check your internet connection." : "Updates from the OpenSmash team show up here.");
        PopFade(g, st);
    }

    static List<string> NewsLines(string text, Func<string, float> wide, float w)
    {
        var lines = new List<string>(); string line = "";
        foreach (string word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = line == "" ? word : line + " " + word;
            if (line != "" && wide(next) > w) { lines.Add(line); next = word; }
            while (next.Length > 1 && wide(next) > w)
            {   // (a word, or a line without spaces, longer than the column)
                int n = 1, over = next.Length; while (over - n > 1) if (wide(next[..((n + over) / 2)]) > w) over = (n + over) / 2; else n = (n + over) / 2;   // (halved each time: letter by letter, a post in Japanese stood still for seconds)
                lines.Add(next[..n]); next = next[n..];
            }
            line = next;
        }
        if (line != "") lines.Add(line);
        // (no short word alone on the last line: the one before it comes down too)
        if (lines.Count > 1 && !lines[^1].Contains(' ') && lines[^2].LastIndexOf(' ') is > 0 and var cut && wide(lines[^2][(cut + 1)..] + " " + lines[^1]) <= w)
        { lines[^1] = lines[^2][(cut + 1)..] + " " + lines[^1]; lines[^2] = lines[^2][..cut]; }
        return lines;
    }

    // A post's text at the largest size that fits a height: smaller letters first, then no room between its paragraphs.
    (List<List<string>> Parts, float Px, float Line, float Between, float High) NewsText(Graphics g, string text, float px, float w, float room)
    {
        // (kept for as long as the same post is shown in the same place: fitting it measures every word, too much for each frame)
        var asked = (text, px, w, room);
        if (_newsFitted is { } known && known.Asked == asked) return known.Fit;
        var fit = NewsTextFit(g, text, px, w, room);
        _newsFitted = (asked, fit);
        return fit;
    }
    ((string, float, float, float) Asked, (List<List<string>> Parts, float Px, float Line, float Between, float High) Fit)? _newsFitted;
    (List<List<string>> Parts, float Px, float Line, float Between, float High) NewsTextFit(Graphics g, string text, float px, float w, float room)
    {
        float s = px / 24, loose = .4f;
        while (true)
        {
            var f = FB(px); float line = px * 1.55f, between = line * loose;
            var parts = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => NewsLines(p, l => ArtworkTheme.TextWidth(g, l, f, 0, false), w)).Where(p => p.Count > 0).ToList();
            float high = parts.Sum(p => p.Count) * line + Math.Max(0, parts.Count - 1) * between;
            if (high <= room || px <= 14 * s) return (parts, px, line, between, high);
            if (px <= 17 * s && loose > 0) loose = 0; else px -= s;
        }
    }
    // (what does not fit above `foot` is cut, and says so)
    void DrawNewsText(Graphics g, (List<List<string>> Parts, float Px, float Line, float Between, float High) text, float x, float y, float w, float foot)
    {
        var f = FB(text.Px); bool full = false; y -= (text.Line - text.Px) / 2; foot += text.Px * .2f;
        for (int p = 0; p < text.Parts.Count && !full; p++, y += text.Between)
            for (int i = 0; i < text.Parts[p].Count && !full; i++, y += text.Line)
            {
                var part = text.Parts[p]; bool last = i == part.Count - 1;
                full = y + 2 * text.Line > foot && !(last && p == text.Parts.Count - 1);
                DrawNewsLine(g, full ? NewsFit(g, part[i] + " " + (last ? "..." : part[i + 1]), f, w) : part[i], f, A(Color.FromArgb(255, 20, 20, 20)), x, y, text.Line);
            }
    }

    // An opened post's page: white with dots in its lower right corner, under a black striped top headH high.
    void PaintNewsSheet(Graphics g, float w, float h, float headH, float s)
    {
        using (var b = new SolidBrush(Color.White)) g.FillRectangle(b, 0, 0, w, h);
        NewsDots(g, w, h, Color.FromArgb(255, 244, 244, 244), 17 * s, (x, y) => 1.25f - MathF.Sqrt((w - x) * (w - x) + (h - y) * (h - y) * 1.7f) / (h * .95f));
        PaintNewsStripes(g, 0, w, headH, s);
        for (int i = 0; i < 4; i++) using (var b = new SolidBrush(Color.FromArgb(34 - 8 * i, 0, 0, 0))) g.FillRectangle(b, 0, headH + i * s, w, s);
    }
    void PaintNewsStripes(Graphics g, float y, float w, float h, float s)
    {
        var st = g.Save(); g.SetClip(new RectangleF(0, y, w, h));
        using (var b = new SolidBrush(Color.FromArgb(255, 24, 24, 24))) g.FillRectangle(b, 0, y, w, h);
        using (var pen = new Pen(Color.FromArgb(255, 38, 38, 38), 3.6f * s)) for (float at = -h; at < w; at += 9 * s) g.DrawLine(pen, at, y + h + 1, at + h * .7f, y - 1);
        g.Restore(st);
    }

    // The opened post's background and top, and how large its picture is there.
    Bitmap NewsSheet(float w, float h, float headH) => Drawn("news:page", w, h, (to, w, h) => PaintNewsSheet(to, w, h, headH, _s));
    const float NewsHead = 96;
    (bool Wide, float W, float H) NewsPostPicture(int W)
    {
        float cw = W - 2 * Gutter * _s; bool wide = cw >= 760 * _s; if (!wide) return (false, cw, cw * 9 / 16);
        // (on a very wide screen its height is what there is room for: over the count of the posts)
        float w = Math.Min(cw * .515f, Math.Max(200 * _s, ClientSize.Height - (HeaderH + NewsHead + 36 + StatusH + 28 + 58 + 22) * _s) * 16 / 9);
        return (true, w, w * 9 / 16);
    }
    // Both are drawn while the wall stands still, one a frame, so that opening the selected post starts without a wait.
    void NewsPrepare(int W, float bottom)
    {
        if (NewsPost is not { } post || Now - Math.Max(Math.Max(_viewAt, _newsAt), _newsSelAt) is var still && still < .3) return;
        float s = _s;
        NewsSheet(W, bottom - HeaderH * s + 1, NewsHead * s);
        if (still > .33) { var (_, w, h) = NewsPostPicture(W); NewsPicture(post, w, h); }
    }

    // An opened post. `open` runs from 0 (its card on the wall) to 1: the picture flies from the card to its place here.
    void PaintNewsPost(Graphics g, Notice post, int W, float bottom, float open)
    {
        float s = _s, x = Gutter * s, cw = W - 2 * x, y = HeaderH * s - 1, headH = NewsHead * s, top = y + headH + 36 * s;
        bool live = open >= 1; var (wide, pw, ph) = NewsPostPicture(W);
        bool leaving = !_newsOpen;
        if (open < .15f && !leaving) { Picture(); return; }   // (the top changes at once, both ways: two titles never lie over each other)
        var under = g.Save(); if (leaving) g.SetClip(new RectangleF(0, NewsTop * s, W, bottom - NewsTop * s), CombineMode.Intersect);
        _alpha = Math.Min(1, open * 1.5f);
        var page = NewsSheet(W, bottom - y, headH);
        float tall = leaving ? (bottom - NewsTop * s) / (1 - headH / (bottom - y)) : bottom - y;   // (on the way back what lies under its top reaches up to the wall's, which is lower)
        g.DrawImage(page, new RectangleF(0, bottom - tall, W, tall), _alpha);
        _alpha = 1;
        if (!live && !leaving) { var st = g.Save(); g.SetClip(new RectangleF(0, y, W, headH)); g.DrawImage(page, new RectangleF(0, y, W, bottom - y)); g.Restore(st); }

        // the top: the way back, the yellow bar, the title and the line under it
        float bx = Math.Max(x - 52 * s, 6 * s), size = 40 * s, tx = Math.Max(x, bx + size + 12 * s), hv = ArtworkTheme.Ease(Hov("nav:back", _hover == "nav:back"));
        if (hv > 0) using (var p = ArtworkTheme.RoundRect(bx, y + headH / 2 - size / 2, size, size, 4 * s)) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .2f * hv)))) g.FillPath(b, p);
        if (live) { PaintBackArrow(g, bx + size / 2, y + headH / 2); AddHit("nav:back", bx, y + headH / 2 - size / 2, size, size); }
        using (var b = new SolidBrush(A(NewsYellow))) g.FillRectangle(b, tx, y + 14 * s, 8 * s, headH - 28 * s);
        float hx = tx + 24 * s, hw = W - x - hx - (wide || _news.Count < 2 ? 0 : 164 * s), tpx = 32 * s, tw = NewsNameWidth(g, post.Title, tpx);
        if (tw > hw) tpx = Math.Max(tpx * hw / tw, 20 * s);
        List<string> title = NewsNameWidth(g, post.Title, tpx) > hw + 1 ? NewsLines(post.Title, l => NewsNameWidth(g, l, tpx), hw) : [post.Title];
        if (title.Count > 1)
        {   // (a narrow window: two lines in the second one's place, which the wall showed below)
            DrawNewsName(g, title[0], tpx, A(Color.White), hx, y + 18 * s, 30 * s);
            DrawNewsName(g, NewsNameFit(g, string.Join(' ', title.Skip(1)), tpx, hw), tpx, A(Color.White), hx, y + 48 * s, 30 * s);
        }
        else
        {
            bool sub = post.Subtitle != "";
            DrawNewsName(g, title[0], tpx, A(Color.White), hx, y + (sub ? 16 : 30) * s, 36 * s);
            if (sub) DrawNewsLine(g, NewsFit(g, post.Subtitle, FB(20 * s), hw), FB(20 * s), A(Color.FromArgb(255, 176, 176, 176)), hx, y + 54 * s, 26 * s);
        }

        // the text's place, then the picture's
        float bh = 58 * s, foot = bottom - 28 * s - bh - 22 * s, gap = 40 * s;
        float textX = wide ? x + pw + gap : x, textW = wide ? cw - pw - gap : cw;
        var text = NewsText(g, post.Text, 24 * s, textW, foot - top - (wide ? 0 : Math.Min(ph, 120 * s) + 22 * s)); float high = text.High;
        if (!wide && top + ph + 22 * s + high > foot) ph = Math.Max(120 * s, foot - top - 22 * s - high);
        // (the words come once the wall is out of sight: they never lie over its cards)
        float turn = Lively ? ArtworkTheme.Ease(Clamp01((float)(Now - _newsTurnAt) / .2f)) : 1, words = Clamp01((open - .55f) / .4f);
        _alpha = words * turn;
        DrawNewsText(g, text, textX, (wide ? top : top + ph + 22 * s) + _newsTurnWay * 26 * s * (1 - turn), textW, foot);
        Picture();

        // OK, and the post's own button to its left: the two fill the text's column
        _alpha = words;
        if (live && _hover != _newsHover) { _newsHover = _hover; if (_hover is "news:ok" or "news:open" && _newsOk != (_hover == "news:ok")) (_newsOk, _newsButtonAt) = (!_newsOk, Now); }
        float by = bottom - 28 * s - bh, split = 22 * s, left = wide ? textX : x, bw = (W - x - left - split) / 2;
        // (alike, unless the post's own words need more)
        float own = !NewsHasButton ? bw : Within(NewsNameWidth(g, post.Button, 28 * s) + 48 * s, bw, Math.Max(bw, 2 * bw - 150 * s)); bw = 2 * bw - own;
        if (NewsHasButton) PaintNewsButton(g, "news:open", post.Button, left, by, own, bh, !_newsOk, _newsButtonAt, live);
        PaintNewsButton(g, "news:ok", UiLocaleText("OK"), W - x - bw, by, bw, bh, _newsOk || !NewsHasButton, _newsButtonAt, live);
        if (_news.Count > 1) { if (wide) PaintNewsTurner(g, x + pw / 2, by + bh / 2, 0, words, live); else PaintNewsTurner(g, W - x + 12 * s, y + headH / 2, 1, words, live); }
        _help = _newsOk || !NewsHasButton ? UiLocaleText("Back to all news.") : NewsOpensPage ? UiLocaleText("Opens Ranked.") : UiLocaleText("Opens in your browser.");
        _alpha = 1; g.Restore(under);
        // (the pictures of the posts beside it, one a frame while nothing moves: turning to them starts without a wait)
        if (live && Now - Math.Max(_newsOpenAt, _newsTurnAt) is var still && still > .35) NewsPicture(_news[Math.Clamp(_newsSel + (still < .4 ? 1 : -1), 0, _news.Count - 1)], pw, ph);

        void Picture()
        {
            var from = NewsCardPlace(_newsSel); float fh = NewsCardSize.Picture * s;
            float L(float a, float b) => a + (b - a) * open;
            var place = live ? new RectangleF(x, top, MathF.Ceiling(pw), MathF.Ceiling(ph)) : new RectangleF(L(from.X, x), L(from.Y, top), L(from.Width, pw), L(fh, ph));
            _alpha = 1;
            using (var b = new SolidBrush(ArtworkTheme.Fade(Color.Black, .16f))) g.FillRectangle(b, place.X - s, place.Y - .5f * s, place.Width + 2.5f * s, place.Height + 3 * s);
            g.Moving = !live;
            float pushed = Lively && live ? ArtworkTheme.Ease(Clamp01((float)(Now - _newsTurnAt) / .2f)) : 1;
            if (pushed < 1 && _newsTurnFrom < _news.Count)
            {   // (the next picture pushes the last one out)
                var clip = g.Save(); g.SetClip(place, CombineMode.Intersect); g.Moving = true;
                One(_news[_newsTurnFrom], new(place.X, place.Y - _newsTurnWay * place.Height * pushed, place.Width, place.Height));
                One(post, new(place.X, place.Y + _newsTurnWay * place.Height * (1 - pushed), place.Width, place.Height));
                g.Restore(clip);
            }
            else One(post, place);
            g.Moving = false;
            void One(Notice n, RectangleF at) { if (NewsPicture(n, pw, ph) is { } picture) g.DrawImage(picture, at); else PaintNewsOwn(g, n, at, true); }
            if (Lively && (!_newsRead.Contains(post.Id) || _newsJustRead.Contains(post.Id)) && open < 1)
            {   // (its tag stays on it on the way, fading as it leaves the wall and back as it returns)
                _alpha = 1 - open; PaintNewsTag(g, place.Right - 12 * s, place.Y + 12 * s, from.Width < 320 * s ? .8f : 1); _alpha = 1;
            }
            if (_newsAwaited.Contains(post.Id)) NewsShine(g, place);
            else if (_newsImageAt.TryGetValue(post.Id, out double came) && Now - came < .15) using (var b = new SolidBrush(ArtworkTheme.Fade(NewsGrey, 1 - (float)(Now - came) / .15f))) g.FillRectangle(b, place);
        }
    }

    // Which post of how many this is, between two arrows to the ones beside it: about cx, or left of it where `end` is 1 (white on
    // the page's black top).
    void PaintNewsTurner(Graphics g, float cx, float cy, float end, float there, bool live)
    {
        float s = _s, px = 22 * s, size = 44 * s; string count = $"{_newsSel + 1} / {_news.Count}"; bool dark = end > 0;
        float mid = NameWidth($"{_news.Count} / {_news.Count}", px) + 28 * s, w = mid + 2 * size, x = cx - w / 2 - end * w / 2;
        _alpha = there;
        PaintName(g, count, x + w / 2, cy, px, A(dark ? Color.White : Color.FromArgb(255, 60, 62, 64)), 0, Color.Transparent);
        Arrow("news:before", x, -1); Arrow("news:after", x + size + mid, 1);
        _alpha = 1;

        void Arrow(string id, float at, int way)
        {
            bool can = _newsSel + way >= 0 && _newsSel + way < _news.Count; float mx = at + size / 2, a = 9 * s;
            float hv = can ? ArtworkTheme.Ease(Hov(id, _hover == id)) : 0, go = _newsTurnWay == way && Lively ? Clamp01((float)(Now - _newsTurnAt) / .2f) : 1, y = cy + way * 5 * s * MathF.Sin(MathF.PI * go);
            if (_bumpY == way) y += Nudge.Y * .6f;
            y += way * (3 * hv + (Down(id) ? 4 : 0)) * s;   // (it leans its way under the pointer, further while it is held down: as the way back does)
            if (hv > 0) using (var p = ArtworkTheme.RoundRect(at, cy - size / 2, size, size, 4 * s)) using (var b = new SolidBrush(A(ArtworkTheme.Fade(dark ? Color.White : Color.Black, (dark ? .2f : .09f) * hv)))) g.FillPath(b, p);
            using (var b = new SolidBrush(A(can ? dark ? NewsYellow : Color.FromArgb(255, 60, 62, 64) : dark ? Color.FromArgb(255, 78, 78, 78) : Color.FromArgb(255, 212, 213, 214)))) g.FillPolygon(b, [new(mx - a * 1.15f, y - way * a * .6f), new(mx + a * 1.15f, y - way * a * .6f), new(mx, y + way * a * .75f)]);
            if (live && can) AddHit(id, at, cy - size / 2, size, size);
        }
    }

    // A button as in the game's notices: the selected one orange in an orange and black frame, white letters with a black
    // outline; the other one flat grey with dark letters (the game's are pale there, and hard to read).
    static readonly Color NewsButtonInk = Color.FromArgb(255, 58, 60, 56);
    void PaintNewsButton(Graphics g, string id, string text, float x, float y, float w, float h, bool on, double since, bool live)
    {
        float s = _s, px = 28 * s, tw = NewsNameWidth(g, text, px), room = w - 48 * s;
        if (tw > room) px *= room / tw;
        if (on && live) Pressable(g, id, Corners(new(x, y, w, h), 6 * s), Button); else Button();
        if (live) { Says(id, text); AddHit(id, x, y, w, h); }

        void Button()
        {
            if (on)
            {
                float o = 6 * s, k = 4 * s, wide = 10 * s * (1 - ArtworkTheme.Ease(Clamp01((float)(Now - since) / .07f)));
                void Box(float d, Color c) { using var b = new SolidBrush(A(c)); g.FillRectangle(b, x - d, y - d, w + 2 * d, h + 2 * d); }
                Box(o + wide, NewsFrame); Box(0, Color.Black); Box(-k, Color.FromArgb(255, 232, 112, 0));
            }
            else using (var b = new SolidBrush(A(Color.FromArgb(255, 176, 177, 168)))) g.FillRectangle(b, x, y, w, h);
            if (NewsName(text) is { } name)
            {
                float k = px / 100; var (cap, top) = ArtworkTheme.Caps(FH(100));
                var st = g.Save();
                g.TranslateTransform(x + (w - name.W * k) / 2, y + h / 2 - (top + cap / 2) * k); g.ScaleTransform(k, k);
                InkName(g, name.Path, 100, on ? Color.White : NewsButtonInk, on ? 1 : 0, Color.Transparent);
                g.Restore(st);
            }
            else DrawNewsLine(g, text, FB(px, true), A(on ? Color.White : NewsButtonInk), x, y, h, w);
        }
    }
}
