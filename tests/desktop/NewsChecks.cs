using System.Reflection;
using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;

// The News page (Visuals/NewsArtwork.cs) with made-up posts: the unread mark, what counts as read, the post's button.
static class NewsChecks
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string root, string? screenshotDir)
    {
        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show(); window.Width = 1440; window.Height = 810;
        var surface = window.Surface; surface.FrozenTime = 10;
        var hits = (List<(string Id, System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(surface)!;
        bool Unseen() => (bool)typeof(OpenSmash.Visuals.ClassicSurface).GetProperty("NewsUnseen", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(surface)!;
        void Frame(string name)
        {
            surface.FrozenTime += 5; surface.InvalidateVisual();
            using var frame = window.CaptureRenderedFrame();
            if (screenshotDir != null) frame!.Save(Path.Combine(screenshotDir, name + ".png"));
        }
        surface.Activate("nav:news"); Frame("news-empty");
        Check(surface.CurrentView == "news" && !hits.Any(h => h.Id.StartsWith("news:")), "News without posts opens and says so");
        surface.Navigate("play");
        surface.SetNews(
        [
            new Notice { Id = "test-one", Title = "Ranked season two starts today", Subtitle = "New season", Text = "Ratings were reset for everyone.\n\nYour old rank stays on your profile.", Button = "Open Play", Page = "ranked", Url = "https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate" },
            new Notice { Id = "test-two", Title = "Version 0.6.0 is out", Text = "A second made-up post." },
        ]);
        Check(Unseen(), "new posts are marked unread");
        surface.Activate("nav:news"); Frame("news");
        string read = Path.Combine(root, "config", Notices.ReadFile);
        Check(hits.Any(h => h.Id == "news:0") && hits.Any(h => h.Id == "news:1") && !hits.Any(h => h.Id == "news:open") && Notices.Seen(read).Count == 0, "News shows every post and marks none read by itself");
        surface.Activate("news:0"); Frame("news-post");
        Check(hits.Any(h => h.Id == "news:open") && hits.Any(h => h.Id == "nav:back") && Notices.Seen(read).SetEquals(["test-one"]) && Unseen(), "an opened post shows its button and only that one is read");
        surface.Activate("nav:back"); Frame("news-back");
        Check(surface.CurrentView == "news" && hits.Any(h => h.Id == "news:1") && !hits.Any(h => h.Id == "news:open"), "Back goes from a post to the list");
        surface.Activate("news:0"); Frame("news-post");
        string? asked = null; void Asked(string id) => asked = id;
        surface.ArenaSupported = false; surface.ActionRequested += Asked; surface.Activate("news:open"); surface.ActionRequested -= Asked;
        Check(asked == "newslink" && surface.NewsLink.StartsWith("https://github.com/"), "a post's button opens its link where its page is not available");
        surface.ArenaSupported = true; surface.Activate("news:open");
        Check(surface.CurrentView == "play", "a post about ranked opens the Play page where SSBU Arena is available");
        surface.ArenaSupported = OpenSmash.Core.ArenaEdition.Here;
        surface.Activate("nav:news"); surface.Activate("news:1"); Frame("news-second");
        Check(hits.Any(h => h.Id == "news:ok") && !hits.Any(h => h.Id == "news:open"), "a post without a link has only OK");
        Check(Notices.Seen(read).SetEquals(["test-one", "test-two"]) && !Unseen(), "with every post opened nothing is marked unread");
        // the arrows and Enter alone: OK is selected first, Left goes to the post's own button
        void Key(Avalonia.Input.PhysicalKey key) => window.KeyPressQwerty(key, Avalonia.Input.RawInputModifiers.None);
        surface.ArenaSupported = false; asked = null; surface.ActionRequested += Asked;
        surface.Activate("nav:back"); Key(Avalonia.Input.PhysicalKey.ArrowLeft); Key(Avalonia.Input.PhysicalKey.Enter); Frame("news-keys");
        Key(Avalonia.Input.PhysicalKey.ArrowLeft); Frame("news-keys-link"); Key(Avalonia.Input.PhysicalKey.Enter); Frame("news-keys-link");
        Check(asked == "newslink" && hits.Any(h => h.Id == "news:open"), "Left and Enter use the post's button");
        Key(Avalonia.Input.PhysicalKey.ArrowRight); Key(Avalonia.Input.PhysicalKey.Enter); Frame("news-keys-ok");
        Check(surface.CurrentView == "news" && hits.Any(h => h.Id == "news:1") && !hits.Any(h => h.Id == "news:ok"), "Right and Enter on OK go back to the wall");
        // the pointer moves the same selection, and leaves it where it was
        void Point(string id) { var r = hits.First(h => h.Id == id).R; window.MouseMove(new Avalonia.Point(r.X + r.Width / 2, r.Y + r.Height / 2)); Frame("news-pointer"); }
        Point("news:1"); window.MouseMove(new Avalonia.Point(700, 790)); Frame("news-pointer");
        Key(Avalonia.Input.PhysicalKey.ArrowLeft); Key(Avalonia.Input.PhysicalKey.Enter); Frame("news-pointer"); asked = null;
        Check(surface.NewsLink.StartsWith("https://github.com/"), "the arrows go on from the card the pointer left");
        Point("news:open"); window.MouseMove(new Avalonia.Point(700, 790)); Frame("news-pointer"); Key(Avalonia.Input.PhysicalKey.Enter);
        Check(asked == "newslink", "Enter uses the button the pointer left");
        surface.Activate("news:ok");
        // before the posts are there, and when they can't be fetched
        surface.SetNews([]); surface.SetNewsAnswer(OpenSmash.Visuals.ClassicSurface.NewsAnswer.Loading); Frame("news-loading");
        Check(!hits.Any(h => h.Id.StartsWith("news:")), "nothing to press while the posts load");
        surface.SetNewsAnswer(OpenSmash.Visuals.ClassicSurface.NewsAnswer.Failed); Frame("news-failed"); asked = null;
        Key(Avalonia.Input.PhysicalKey.Enter);
        Check(asked == "newsagain" && hits.Any(h => h.Id == "news:again"), "a failed fetch can be tried again");
        surface.SetNews([new Notice { Id = "test-one", Title = "A post with a picture", Text = "Made-up text.", Image = "images/test.png" }], pictures: true); Frame("news-picture-loading");
        surface.SetNewsImage("test-one", null); Frame("news-picture-missing");
        surface.ActionRequested -= Asked; surface.ArenaSupported = OpenSmash.Core.ArenaEdition.Here;
        // more posts than fit: the list scrolls to the one the arrows reach
        surface.SetNews(Enumerable.Range(0, 11).Select(i => new Notice { Id = "many-" + i, Title = i % 3 == 0 ? $"OpenSmash 0.{9 - i / 3}.0 is out" : i % 3 == 1 ? "Ranked 1v1 is on SSBU Arena" : "A made-up post with a title too long for its card", Subtitle = "Made-up line " + i, Text = "Made-up text.", Page = i % 3 == 1 ? "ranked" : "" }).ToList());
        surface.Activate("nav:news"); Frame("news-many");
        for (int i = 0; i < 3; i++) window.KeyPressQwerty(Avalonia.Input.PhysicalKey.ArrowDown, Avalonia.Input.RawInputModifiers.None);
        Frame("news-many-end");
        var last = hits.FirstOrDefault(h => h.Id == "news:9" || h.Id == "news:10").R;
        Check(last.Height > 100 && last.Bottom < 810, "the arrows bring the last posts into view");
        // an opened post turns to its neighbours, by the arrows, the pointer and the wheel; the ends have no way on
        surface.Activate("news:0"); Frame("news-turn-first");
        Check(!hits.Any(h => h.Id == "news:before") && hits.Any(h => h.Id == "news:after"), "the first post turns only onwards");
        Key(Avalonia.Input.PhysicalKey.ArrowUp); Key(Avalonia.Input.PhysicalKey.ArrowDown); Frame("news-turn");
        Check(hits.Any(h => h.Id == "news:before") && Notices.Seen(read).IsSupersetOf(["many-0", "many-1"]) && !Notices.Seen(read).Contains("many-2"), "Down turns to the next post, which is read then");
        var after = hits.First(h => h.Id == "news:after").R; window.MouseMove(new Avalonia.Point(after.X + 9, after.Y + 9)); window.MouseDown(new Avalonia.Point(after.X + 9, after.Y + 9), Avalonia.Input.MouseButton.Left); window.MouseUp(new Avalonia.Point(after.X + 9, after.Y + 9), Avalonia.Input.MouseButton.Left); Frame("news-turn");
        window.MouseWheel(new Avalonia.Point(700, 400), new Avalonia.Vector(0, -1)); window.MouseWheel(new Avalonia.Point(700, 400), new Avalonia.Vector(0, -1)); Frame("news-turn");
        Check(Notices.Seen(read).Contains("many-3") && !Notices.Seen(read).Contains("many-4"), "the pointer and the wheel turn one post each");
        for (int i = 0; i < 20; i++) Key(Avalonia.Input.PhysicalKey.ArrowDown);
        Frame("news-turn-last"); Check(!hits.Any(h => h.Id == "news:after") && hits.Any(h => h.Id == "news:ok"), "the last post turns only back");
        Key(Avalonia.Input.PhysicalKey.Enter); Frame("news-turn-back");
        Check(hits.Any(h => h.Id == "news:10"), "OK goes back to the wall at the post turned to");
        surface.SetNews([]);
        surface.Navigate("settings");
        GameCards(window, root, screenshotDir);
        window.Close();
        File.Delete(read); File.Delete(Path.Combine(root, "config", Notices.SeenFile));
    }

    // The posts for the game (Visuals/NewsCardArtwork.cs): what is written, where the card's buttons and pictures are, and the
    // game's request for a page.
    static void GameCards(MainWindow window, string root, string? screenshotDir)
    {
        var surface = window.Surface;
        surface.SetNews(
        [
            new Notice { Id = "game-one", Title = "Ranked season two starts today", Subtitle = "New season", Text = "Ratings were reset for everyone.\n\nYour old rank stays on your profile.", Button = "Open Play", Page = "ranked", Url = "https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate" },
            new Notice { Id = "game-long", Title = "A made-up post with a title long enough that it needs a second line", Subtitle = "As long as a post may be", Text = string.Concat(Enumerable.Repeat("Made-up words to fill it. ", 24)).Trim(), Button = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW", Url = "https://ssbuarena.com/" },
            new Notice { Id = "game-plain", Title = "Version 0.6.0 is out", Text = "A post without a picture or a button." },
        ]);
        using (var art = new SkiaSharp.SKBitmap(1920, 1080))
        {
            art.Erase(new SkiaSharp.SKColor(40, 90, 160));
            using (var canvas = new SkiaSharp.SKCanvas(art)) using (var paint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White }) canvas.DrawCircle(960, 540, 300, paint);
            byte[] png = art.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
            surface.SetNewsImage("game-one", png); surface.SetNewsImage("game-long", png);
        }
        surface.ArenaSupported = false;
        Check(surface.NewsForGame() is [{ Page: "", Url.Length: > 0, Button: "Open Play" }, ..], "game news: a page this system does not have is left out, the link stays");
        surface.ArenaSupported = true;
        var posts = surface.NewsForGame();
        Check(posts[0].Page == "ranked", "game news: the page is kept where SSBU Arena is available");
        var cards = new Dictionary<string, NewsExport.Card>();
        foreach (var (w, h) in new[] { (1280, 720), (1920, 1080), (3840, 2160) })
            for (int i = 0; i < posts.Count; i++)
            {
                var c = surface.NewsCard(posts, i, w, h);
                cards[posts[i].Id] = c;
                string what = $"game news: {posts[i].Id} at {w}x{h}: ";
                string[] buttons = i switch { 0 => ["act", "close", "fwd"], 1 => ["act", "close", "back", "fwd"], _ => ["close", "back"] };
                Check(c.W == w && c.View == h && c.H <= h + NewsExport.MaxStrip && c.Rgba.Length == w * c.H * 4 && NewsExport.Rgba(c.W, c.H, c.Rgba).Length == c.Rgba.Length + 8, what + "the size the game takes");
                Check(c.Hits.Select(x => x.Name).SequenceEqual(buttons) && c.Hits.All(x => x.Cut == 0 && x.X >= 0 && x.X + x.W <= w && x.Y + x.H <= h), what + "its buttons, straight and on the card");
                Check(c.Hits.All(a => c.Hits.All(b => a == b || a.X + a.W <= b.X || b.X + b.W <= a.X || a.Y + a.H <= b.Y || b.Y + b.H <= a.Y)), what + "no button over another");
                Check(buttons.All(b => c.Pictures!.Any(p => p.Name == "label." + b)) && c.Pictures!.Any(p => p.Name == "page") && c.Pictures!.All(p => p.Y >= h && p.Y + p.H <= c.H && p.X + p.W <= w), what + "their words in the strip");
                var next = c.Hits.Where(x => x.Name != "act").MaxBy(x => x.X)!;   // (the page number's place, right of the last button)
                int dark = (((int)(next.Y + next.H / 2) * w) + (int)(next.X + next.W + 8)) * 4;
                Check(c.Rgba[dark] < 60, what + "dark behind the page number, which the game writes in light grey");
                bool opaque = true, drawn = true;
                for (int at = 3; at < w * h * 4; at += 4) opaque &= c.Rgba[at] == 255;
                foreach (var p in c.Pictures!)
                {
                    bool any = false;
                    for (int y = p.Y; y < p.Y + p.H; y++) for (int x = p.X; x < p.X + p.W; x++) any |= c.Rgba[(y * w + x) * 4] == 255 && c.Rgba[(y * w + x) * 4 + 3] == 255;
                    drawn &= any;
                }
                Check(opaque && drawn, what + "opaque, and each small picture has white letters");
                if (screenshotDir != null && h == 1080) SaveCard(c, Path.Combine(screenshotDir, "game-" + posts[i].Id + ".png"));
            }
        string folder = NewsExport.Folder(Path.Combine(root, "build"));
        try
        {
            Check(NewsExport.Write(folder, posts, cards) && File.ReadAllText(Path.Combine(folder, NewsExport.TextFile)).Contains("hit\tact ") && Directory.GetFiles(folder, "*.rgba").Length == 3, "game news: written");
            string[] ids = [.. cards.Keys]; bool before = NewsExport.Kept(folder, "a", ids); NewsExport.Keep(folder, "a");
            Check(!before && NewsExport.Kept(folder, "a", ids) && !NewsExport.Kept(folder, "b", ids) && !NewsExport.Kept(folder, "a", [.. ids, "another"]), "game news: not drawn again while nothing in it is new");
            File.AppendAllText(Path.Combine(folder, NewsExport.TextFile), "\n");
            Check(!NewsExport.Kept(folder, "a", ids), "game news: drawn again after the other launcher wrote its own");
            string request = Path.Combine(folder, NewsExport.PageRequestFile);
            File.WriteAllText(request, "ranked\n");
            window.Hide(); window.NewsPageRequest();
            Check(window.IsVisible && surface.CurrentView == "play" && !File.Exists(request), "game news: its button brings the launcher back on Ranked");
        }
        finally { Directory.Delete(folder, true); surface.ArenaSupported = OpenSmash.Core.ArenaEdition.Here; }
    }

    // A card as the game puts it together, nothing chosen: the buttons (runtime/gpu_menu.c news_buttons) with their words.
    static void SaveCard(NewsExport.Card c, string file)
    {
        using var bmp = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(c.W, c.H, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(c.Rgba, 0, bmp.GetPixels(), c.Rgba.Length);
        using var all = SkiaSharp.SKImage.FromBitmap(bmp);
        using var view = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(c.W, c.View));
        var canvas = view.Canvas;
        canvas.DrawImage(all, 0, 0);
        float u = c.View / 1080f;
        void Pic(string name, float x, float middle)
        {
            if (c.Pictures!.FirstOrDefault(p => p.Name == name) is { } p)
                canvas.DrawImage(all, new SkiaSharp.SKRect(p.X, p.Y, p.X + p.W, p.Y + p.H), new SkiaSharp.SKRect(x, middle - p.H / 2f, x + p.W, middle + p.H / 2f));
        }
        float right = 0, foot = 0;
        foreach (var h in c.Hits)
        {
            using var rim = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(150, 150, 150) };
            using var fill = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(9, 9, 9) };
            canvas.DrawRect(h.X, h.Y, h.W, h.H, rim);
            canvas.DrawRect(h.X + 3 * u, h.Y + 3 * u, h.W - 6 * u, h.H - 6 * u, fill);
            Pic("label." + h.Name, h.X + 20 * u - 3, h.Y + h.H / 2);
            if (h.Name != "act") { right = Math.Max(right, h.X + h.W); foot = h.Y + h.H / 2; }
        }
        Pic("page", right + 21 * u - 3, foot);
        using var image = view.Snapshot();
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(file, data.ToArray());
    }
}
