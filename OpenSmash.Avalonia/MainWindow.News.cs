using Avalonia.Controls;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Visuals;

namespace OpenSmash;

// The News page's posts (OpenSmash.Core/Notices.cs): the ones kept from last time (NewsKept.cs), then, once at start, what is newer
// in the repository's notices/launcher.json, and each post's picture. Painted by Visuals/NewsArtwork.cs, and written for the game's own news (NewsExport.cs), whose button may
// ask for a page of this launcher.
public sealed partial class MainWindow
{
    bool _newsAsked, _newsReady;
    string _newsFolder = "";
    readonly Dictionary<string, string> _newsImageOf = new();   // (each post's picture, by its bytes)
    DispatcherTimer? _newsPageTimer;

    NewsKept? _newsKept;
    bool _newsLacks;   // (something of it did not come: asked for again by itself, MainWindow.Connection.cs)
    int _newsPictureTries;   // (a picture that is not there at all is not asked for all day)
    string _newsShown = "";   // (the file whose posts are shown)

    /// <param name="quiet">asked again by itself: the page goes on showing what it shows until there is an answer</param>
    async Task NewsRefresh(bool quiet = false)
    {
        NewsPageWatch();
        if (_newsAsked) { if (_newsReady) await NewsExportWrite(); return; }   // (another project: its game gets them too)
        _newsAsked = true;
        // the last answer first: the page opens with it, whatever the connection is like
        if (_newsKept == null)
        {
            string? folder = _project?.PathIn("build", "cache", "news");
            var kept = _newsKept = await Task.Run(() => NewsKept.Open(folder, Notices.Source));
            if (_closed) return;
            if (kept.Json != "" && NewsPosts(kept.Json) is { Count: > 0 } last) { _newsShown = kept.Json; Surface.SetNews(last, pictures: true); await NewsPictures(kept, last, ask: false); }
        }
        if (!quiet && _newsShown == "") Surface.SetNewsAnswer(ClassicSurface.NewsAnswer.Loading);
        var news = _newsKept;
        var answer = await Notices.AskFile(Http, news.Mark, CancellationToken.None);
        if (_closed) return;
        if (answer == null)
        {   // (asked again by itself, with the next project, or from the page: "newsagain")
            _newsAsked = false; _newsLacks = true;
            if (_newsShown == "") Surface.SetNewsAnswer(ClassicSurface.NewsAnswer.Failed);
            else await NewsExportWrite();
            return;
        }
        if (!answer.Same) await Task.Run(() => news.Keep(answer.Bytes, answer.Mark));
        var posts = NewsPosts(news.Json);
        // (the same news a day later: a post's time may have come, or be over)
        if (_newsShown != news.Json || !posts.Select(n => n.Id).SequenceEqual(Surface.NewsForGame().Select(n => n.Id))) { _newsShown = news.Json; Surface.SetNews(posts, pictures: true); }
        bool all = await NewsPictures(news, posts, ask: true, again: !answer.Same);
        if (_closed) return;
        _newsReady = all; _newsAsked = all; _newsLacks = !all && ++_newsPictureTries < 5; _newsFolder = "";   // (the game's posts too, where something is new: NewsExport.Kept)
        await NewsExportWrite();
    }

    static List<Notice> NewsPosts(string json) => Notices.Current(Notices.Parse(json), DateTime.UtcNow);

    // The posts' pictures: the ones kept, or (ask) GitHub's where none is kept, the news have changed, or it is a day old. True: every
    // one is there.
    async Task<bool> NewsPictures(NewsKept news, List<Notice> posts, bool ask, bool again = false)
    {
        bool all = true;
        foreach (var post in posts.Where(n => n.Image.Length > 0))
        {
            byte[]? png = await Task.Run(() => news.Picture(post.Image));
            if (ask && (png == null || again || !news.Fresh(post.Image)))
            {
                var got = await Notices.AskImage(Http, post.Image, png == null ? "" : news.MarkOf(post.Image), CancellationToken.None);
                if (_closed) return false;
                if (got == null) all = false;
                else
                {
                    if (!got.Same) png = got.Bytes;
                    await Task.Run(() => news.KeepPicture(post.Image, got.Bytes, got.Mark));
                }
            }
            if (png == null && !ask) continue;   // (it is on its way)
            string digest = png == null ? "" : NewsExport.Digest(png);
            if (digest != "" && _newsImageOf.TryGetValue(post.Id, out string? shown) && shown == digest && Surface.HasNewsImage(post.Id)) continue;
            _newsImageOf[post.Id] = digest;
            var picture = await Task.Run(() => ClassicSurface.ReadNewsImage(png));
            if (_closed) return false;
            Surface.ShowNewsImage(post.Id, picture);
        }
        return all;
    }

    // The posts for the game, build/work/news, the first NewsExport.MaxCards each drawn as its card at the largest monitor's
    // size (the game may go full screen on any of them). A failed fetch leaves the last files, or writes
    // the posts that were kept.
    async Task NewsExportWrite()
    {
        if (_project == null) return;
        string folder = NewsExport.Folder(_project.PathIn("build"));
        if (folder == _newsFolder) return;
        _newsFolder = folder;
        var posts = Surface.NewsForGame();
        var (w, h) = Screens.All.Select(m => NewsExport.CardSize(m.Bounds.Width, m.Bounds.Height)).DefaultIfEmpty((W: 1920, H: 1080)).MaxBy(c => c.H);
        // (the cards take the window's thread a twentieth of a second and more each: only drawn when something in them is new)
        string made = NewsMade(posts, w, h);
        var drawn = OperatingSystem.IsMacOS() ? [] : posts.Take(NewsExport.MaxCards).Select(n => n.Id).ToArray();
        if (await Task.Run(() => NewsExport.Kept(folder, made, drawn)) || _closed) return;
        var cards = new Dictionary<string, NewsExport.Card>();
        // (macOS: the words only. Its game draws no card yet, runtime/gpu_menu.c news_card, and shows them in its own letters)
        if (!OperatingSystem.IsMacOS())
        {
            for (int i = 0; i < Math.Min(posts.Count, NewsExport.MaxCards); i++)
            {
                cards[posts[i].Id] = Surface.NewsCard(posts, i, w, h);
                await Task.Delay(30);   // (a frame between two cards: they are drawn on the window's thread)
                if (_closed) return;
            }
        }
        await Task.Run(() => { if (NewsExport.Write(folder, posts, cards)) NewsExport.Keep(folder, made); });
    }

    // Everything the cards are made from: the posts, their pictures, the size, the language and this build of the launcher.
    string NewsMade(IEnumerable<Notice> posts, int w, int h)
    {
        var parts = new List<string> { typeof(MainWindow).Module.ModuleVersionId.ToString(), OpenSmash.Launcher.UiLocale.Language, $"{w}x{h}" };
        foreach (var n in posts) parts.AddRange([n.Id, n.Title, n.Subtitle, n.Text, n.Button, n.Url, n.Page, _newsImageOf.GetValueOrDefault(n.Id, "")]);
        return NewsExport.Digest(System.Text.Encoding.UTF8.GetBytes(string.Join('\0', parts)));
    }

    // The game's news button for a launcher page (runtime/gpu_news.c news_open_page): a file, looked for twice a second.
    void NewsPageWatch()
    {
        if (_newsPageTimer != null) return;
        _newsPageTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _newsPageTimer.Tick += (_, _) => NewsPageRequest();
        _newsPageTimer.Start();
        Closed += (_, _) => _newsPageTimer.Stop();
    }

    internal void NewsPageRequest()
    {
        if (_project == null || _closed) return;
        if (NewsExport.TakePageRequest(NewsExport.Folder(_project.PathIn("build")), DateTime.UtcNow) is not { } page) return;
        // (hidden while the game runs: back now, over it; the game goes on)
        if (!IsVisible) { Surface.BackInSight(); Show(); }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true; Topmost = false;
        ComeToFront(true); Surface.Focus();   // (the player pressed the game's button for it)
        Surface.InFrontOfGame(); Surface.OpenNewsPage(page);
    }
}
