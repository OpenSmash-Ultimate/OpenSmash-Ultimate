// Notices from the team (OpenSmash.Core/Notices.cs, LauncherForm.Notices.cs): what the file may say, which links are kept,
// shown once, inside their dates; the file the repository ships parses. No network: a local file stands for GitHub.
using System.Reflection;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Launcher;

static partial class Tests
{
    // The posts written for the game (OpenSmash.Core/NewsExport.cs, read by runtime/gpu_news.c): the text's format, the
    // cards' header, size and buttons, old cards removed, a link elsewhere never written.
    static void NewsExportChecks(string root)
    {
        string folder = Path.Combine(root, "work", "news");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        var a = new Notice { Id = "first-post", Title = "Ranked\tis here", Subtitle = "It’s — new…", Text = "Line one\nC:\\path", Url = "https://ssbuarena.com/", Button = "Open" };
        var b = new Notice { Id = "second", Text = "Only words", Url = "https://example.com/", Button = "Go", Page = "ranked" };
        var hits = new[] { new NewsExport.Hit("act", 156, 606.4f, 300, 69, 16.6f), new NewsExport.Hit("close", 156, 990, 193.5f, 55.5f, 13.333f) };
        var strip = new[] { new NewsExport.Pic("label.close", 8, 1088, 80, 30), new NewsExport.Pic("other", 1, 2, 3, 4), new NewsExport.Pic("word.news", 96, 1088, 120, 50) };
        var card = new NewsExport.Card(8, 8, new byte[8 * 8 * 4], hits, 1080, strip);
        Check(NewsExport.CardSize(2560, 1440) == (2560, 1440) && NewsExport.CardSize(1920, 1200) == (1920, 1080) && NewsExport.CardSize(3440, 1440) == (2560, 1440)
              && NewsExport.CardSize(7680, 4320) == (3840, 2160) && NewsExport.CardSize(800, 600) == (1280, 720), "news export: the card's size for a monitor");
        string text = NewsExport.Text(new[] { a, b }, n => n.Id == "first-post" ? card : null);
        Check(text == "id\tfirst-post\ntitle\tRanked is here\nsubtitle\tIt's - new...\ntext\tLine one\\nC:\\\\path\n"
                     + "url\thttps://ssbuarena.com/\nbutton\tOpen\nimage\tfirst-post.rgba\nview\t1080\nhit\tact 156 606.4 300 69 16.6\nhit\tclose 156 990 193.5 55.5 13.33\npic\tlabel.close 8 1088 80 30\npic\tword.news 96 1088 120 50\nid\tsecond\ntext\tOnly words\npage\tranked\nbutton\tGo\n",
              "news export: the text's lines, escapes and ASCII punctuation; a link elsewhere left out, the launcher page kept; the card's buttons and its strip's pictures (only names the game knows)");
        Check(!NewsExport.Text(new[] { new Notice { Id = "x", Text = "t", Page = "settings", Button = "Go" } }, _ => null).Contains("page"),
              "news export: a page the launcher does not know is not written (and no button)");
        Check(NewsExport.FromBgra(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 99, 99, 99, 99, 9, 10, 11, 12, 13, 14, 15, 16, 99, 99, 99, 99 }, 2, 2, 12)
                  .SequenceEqual(new byte[] { 3, 2, 1, 4, 7, 6, 5, 8, 11, 10, 9, 12, 15, 14, 13, 16 }), "news export: BGRA rows (with padding) to RGBA");
        var px = new byte[8 * 8 * 4];
        px[0] = 200;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "gone.rgba"), new byte[] { 1 });
        var pictures = new Dictionary<string, NewsExport.Card> { ["first-post"] = new(8, 8, px, hits, 8), ["second"] = new(8, 8, new byte[3], hits, 8) };
        Check(NewsExport.Write(folder, new[] { a, b }, pictures), "news export: written");
        byte[] file = File.ReadAllBytes(Path.Combine(folder, "first-post.rgba"));
        Check(file.Length == 8 + 256 && BitConverter.ToUInt32(file, 0) == 8 && BitConverter.ToUInt32(file, 4) == 8 && file[8] == 200,
              "news export: the picture's header (little-endian width, height) and pixels");
        Check(!File.Exists(Path.Combine(folder, "gone.rgba")) && !File.Exists(Path.Combine(folder, "second.rgba")),
              "news export: an old picture removed, one of the wrong size not written");
        string written = File.ReadAllText(Path.Combine(folder, "news.txt"));
        Check(written.Contains("image\tfirst-post.rgba\nview\t8\nhit\tact ") && !written.Contains("second.rgba") && File.ReadAllBytes(Path.Combine(folder, "news.txt"))[0] == (byte)'i',
              "news export: news.txt names only the pictures written, no byte order mark");
        Check(NewsExport.Write(folder, new List<Notice>(), new Dictionary<string, NewsExport.Card>()) && File.ReadAllText(Path.Combine(folder, "news.txt")) == ""
              && Directory.GetFiles(folder, "*.rgba").Length == 0, "news export: no posts, an empty list and no pictures");

        // the game's request for a launcher page (runtime/gpu_news.c news_open_page): taken once, only a known page, not an old one
        string req = Path.Combine(folder, NewsExport.PageRequestFile);
        Check(NewsExport.TakePageRequest(folder, DateTime.UtcNow) == null, "news page request: none");
        File.WriteAllText(req, "ranked\n");
        Check(NewsExport.TakePageRequest(folder, DateTime.UtcNow) == "ranked" && !File.Exists(req), "news page request: taken and removed");
        File.WriteAllText(req, "settings\n");
        Check(NewsExport.TakePageRequest(folder, DateTime.UtcNow) == null && !File.Exists(req), "news page request: an unknown page dropped");
        File.WriteAllText(req, "ranked\n");
        Check(NewsExport.TakePageRequest(folder, DateTime.UtcNow.AddMinutes(5)) == null && !File.Exists(req), "news page request: an old one dropped");
    }

    static void NoticeChecks(string root)
    {
        Directory.CreateDirectory(root);
        // the links: https to our sites only
        Check(Notices.SafeLink("https://ssbuarena.com/download") == "https://ssbuarena.com/download", "link: ssbuarena.com");
        Check(Notices.SafeLink("https://account.opensmashultimate.com/launcher") != "", "link: a subdomain of opensmashultimate.com");
        Check(Notices.SafeLink("https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases") != "", "link: our GitHub organization");
        Check(Notices.SafeLink("https://discord.gg/pkgyYGf3YB") != "", "link: the Discord invite");
        foreach (var bad in new[] { "http://ssbuarena.com/", "https://ssbuarena.com.evil.example/", "https://evilssbuarena.com/", "https://github.com/someone/repo",
                                    "https://user@ssbuarena.com/", "https://ssbuarena.com:8443/", "javascript:alert(1)", "file:///C:/Windows/notepad.exe",
                                    "https://discord.gg/other", "ssbuarena.com", "" })
            Check(Notices.SafeLink(bad) == "", "link refused: " + (bad.Length > 0 ? bad : "(empty)"));

        // the file
        string json = """
        {"schema": 1, "notices": [
          {"id": "ranked-on-arena", "title": "Ranked is on SSBU Arena", "text": "Line one\nLine two\u202E\u0007", "button": "Open SSBU Arena", "url": "https://ssbuarena.com/"},
          {"id": "elsewhere", "title": "x", "text": "a link elsewhere drops the notice", "url": "https://example.com/"},
          {"id": "Bad Id!", "text": "an id that is not a slug"},
          {"id": "no-text", "title": "only a title"},
          {"id": "ranked-on-arena", "text": "the same id twice: the first wins"},
          {"id": "later", "text": "not yet", "from": "2099-01-01T00:00:00Z"},
          {"id": "over", "text": "already over", "until": "2000-01-01T00:00:00Z"},
          {"id": "plain", "text": "no link", "button": "ignored without a url"},
          {"id": "long", "title": "TTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTT", "text": "x"}
        ]}
        """;
        var all = Notices.Parse(json);
        Check(string.Join(",", all.Select(n => n.Id)) == "ranked-on-arena,later,over,plain,long", "notices kept: " + string.Join(",", all.Select(n => n.Id)));
        var first = all[0];
        Check(first.Text == "Line one\nLine two" && first.Url == "https://ssbuarena.com/" && first.Button == "Open SSBU Arena", "text cleaned of control characters, line break kept; link and button");
        Check(all.Single(n => n.Id == "plain").Button == "" && !all.Single(n => n.Id == "plain").HasLink, "no url: no button");
        Check(all.Single(n => n.Id == "long").Title.Length == Notices.MaxTitle, "title capped");
        var pages = Notices.Parse("{\"schema\":1,\"notices\":[{\"id\":\"a\",\"text\":\"t\",\"page\":\"ranked\"},{\"id\":\"b\",\"text\":\"t\",\"page\":\"format-disk\"}]}");
        Check(pages[0].Page == "ranked" && pages[0].HasLink && pages[0].Button == "Open", "page: a launcher page of the list, a button for it");
        Check(pages[1].Page == "" && !pages[1].HasLink, "page: one not in the list is ignored (the notice stays, OK only)");
        // the news page's fields: a subtitle, and a picture next to the file (a plain PNG name under images/, nothing else)
        var pics = Notices.Parse("""
        {"schema": 1, "notices": [
          {"id": "p1", "title": "T", "subtitle": "Sub\u0007title", "text": "t", "image": "images/ranked-on-arena.png"},
          {"id": "p2", "text": "t", "image": "images/../launcher.png"},
          {"id": "p3", "text": "t", "image": "images/a.jpg"},
          {"id": "p4", "text": "t", "image": "https://example.com/a.png"},
          {"id": "p5", "text": "t", "image": "launcher.png"},
          {"id": "p6", "text": "t", "image": "images/sub/a.png"}
        ]}
        """);
        Check(pics.Count == 6 && pics[0].Subtitle == "Subtitle" && pics[0].Image == "images/ranked-on-arena.png", "subtitle cleaned; a picture under images/ kept");
        Check(pics.Skip(1).All(n => n.Image == ""), "a picture elsewhere, of another kind or in a folder: no picture, the notice kept");
        Check(Notices.ImageSource("images/a.png", "https://raw.githubusercontent.com/x/y/main/notices/launcher.json") == "https://raw.githubusercontent.com/x/y/main/notices/images/a.png", "picture: next to the file on GitHub");
        Check(Notices.ImageSource("images/../a.png", "https://raw.githubusercontent.com/x/y/main/notices/launcher.json") == "", "picture: a name that climbs out is refused");
        Check(Notices.ImageSource("images/a.png", "http://example.com/notices/launcher.json") == "", "picture: not over plain http");
        Check(Notices.Parse("{\"schema\": 2, \"notices\": [{\"id\": \"a\", \"text\": \"b\"}]}").Count == 0, "another schema: nothing");
        Check(Notices.Parse("not json").Count == 0 && Notices.Parse("").Count == 0 && Notices.Parse("[]").Count == 0, "not the file: nothing");
        Check(Notices.Parse("{\"schema\":1,\"notices\":[{\"id\":\"a\",\"text\":\"" + new string('x', Notices.MaxBytes) + "\"}]}").Count == 0, "too big: nothing");

        // once, inside its dates
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        string seenFile = Path.Combine(root, "config", "notices_seen.txt");
        Check(Notices.Next(all, Notices.Seen(seenFile), now)?.Id == "ranked-on-arena", "the first notice not seen");
        Notices.MarkSeen(seenFile, "ranked-on-arena");
        Notices.MarkSeen(seenFile, "ranked-on-arena");
        Check(File.ReadAllLines(seenFile).Count(l => l == "ranked-on-arena") == 1, "seen: written once");
        Check(Notices.Next(all, Notices.Seen(seenFile), now)?.Id == "plain", "then the next one inside its dates (not 'later', not 'over')");
        Check(Notices.Next(all, Notices.Seen(seenFile), new DateTime(2099, 6, 1, 0, 0, 0, DateTimeKind.Utc))?.Id == "later", "'later' once its date came");
        Notices.MarkSeen(seenFile, "plain"); Notices.MarkSeen(seenFile, "long"); Notices.MarkSeen(seenFile, "later");
        Check(Notices.Next(all, Notices.Seen(seenFile), now) == null, "all seen: none");
        Check(string.Join(",", Notices.Current(all, now).Select(n => n.Id)) == "ranked-on-arena,plain,long", "the news page: every notice inside its dates, seen or not, in the file's order");

        // the source: a local file for tests; only https otherwise; the repository's file parses (and is empty: nothing shown)
        string local = Path.Combine(root, "launcher.json");
        File.WriteAllText(local, json);
        using (var http = new System.Net.Http.HttpClient(new Refuse()))
        {
            Check(Notices.Fetch(http, CancellationToken.None, local).GetAwaiter().GetResult() == json, "a local file read as the source");
            Directory.CreateDirectory(Path.Combine(root, "images"));
            byte[] Png(int w, int h) { var b = new byte[64]; new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }.CopyTo(b, 0);
                b[16] = (byte)(w >> 24); b[17] = (byte)(w >> 16); b[18] = (byte)(w >> 8); b[19] = (byte)w; b[20] = (byte)(h >> 24); b[21] = (byte)(h >> 16); b[22] = (byte)(h >> 8); b[23] = (byte)h; return b; }
            File.WriteAllBytes(Path.Combine(root, "images", "pic.png"), Png(960, 540));
            File.WriteAllBytes(Path.Combine(root, "images", "huge.png"), Png(30000, 30000));
            File.WriteAllBytes(Path.Combine(root, "images", "notpng.png"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(root, "images", "big.png"), new byte[Notices.MaxImageBytes + 1]);
            Check(Notices.FetchImage(http, "images/pic.png", CancellationToken.None, local).GetAwaiter().GetResult()?.Length == 64, "picture: read next to a local file");
            Check(Notices.FetchImage(http, "images/huge.png", CancellationToken.None, local).GetAwaiter().GetResult() == null, "picture: a header bigger than MaxImageSide, not decoded");
            Check(Notices.FetchImage(http, "images/notpng.png", CancellationToken.None, local).GetAwaiter().GetResult() == null, "picture: not a PNG, refused");
            Check(Notices.FetchImage(http, "images/big.png", CancellationToken.None, local).GetAwaiter().GetResult() == null, "picture: too big, not read");
            Check(Notices.FetchImage(http, "images/a.png", CancellationToken.None, "https://raw.githubusercontent.com/x/y/main/notices/launcher.json").GetAwaiter().GetResult() == null, "picture: no network, nothing, no exception");
            Check(Notices.Fetch(http, CancellationToken.None, "http://example.com/notices.json").GetAwaiter().GetResult() == null, "plain http: not asked");
            Check(Notices.Fetch(http, CancellationToken.None, "https://raw.githubusercontent.com/x/y/main/notices/launcher.json").GetAwaiter().GetResult() == null, "no network: nothing, no exception");
        }
        var serve = new Serve(); serve.Pages["/OpenSmash-Ultimate/OpenSmash-Ultimate/main/notices/launcher.json"] = json;
        using (var http = new System.Net.Http.HttpClient(serve))
            Check(Notices.Fetch(http, CancellationToken.None).GetAwaiter().GetResult() == json, "the default source: the repository's main branch on GitHub");
        string shipped = "";
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && shipped == ""; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "notices", "launcher.json"))) shipped = Path.Combine(d.FullName, "notices", "launcher.json");
        Check(shipped != "", "notices/launcher.json is in the repository");
        if (shipped != "")
        {
            string text = File.ReadAllText(shipped);
            var posts = Notices.Parse(text);
            int raw = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("notices").GetArrayLength();
            Check(text.Contains("\"schema\": 1") && posts.Count == raw, "notices/launcher.json: the shipped file parses, every notice kept");
            foreach (var n in posts)
            {
                string pic = Notices.ImageSource(n.Image, shipped);
                Check(n.Image.Length == 0 || (File.Exists(pic) && new FileInfo(pic).Length <= Notices.MaxImageBytes), $"notices/launcher.json: {n.Id}'s picture is in the repository, small enough");
                Check(n.Title.Length > 0, $"notices/launcher.json: {n.Id} has a title");
            }
        }
    }

    // (by hand: LAUNCHER_TEST_RENDER=<folder> draws made-up news: the NEWS page into notice.png, the home page with NEWS
    // in its header into notice-tab.png; with LAUNCHER_TEST_NOTICE=<a notices file>, its news page into notice-file.png (and its
    // pictures, read next to the file), as a draft looks before it goes online)
    static void NoticeRender(string repo, string outDir, string? file = null)
    {
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(outDir);
        using var form = new LauncherForm(repo, repo, Path.Combine(repo, "build"), preview: true);
        var type = typeof(LauncherForm);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var news = Notices.Parse(file != null ? File.ReadAllText(file) : """
        {"schema": 1, "notices": [{"id": "test-notice", "title": "A test notice", "subtitle": "With a subtitle",
          "text": "This is a made-up notice for the screenshot.\nIt has two paragraphs, and one link to one of our sites.",
          "button": "Open the site", "url": "https://opensmashultimate.com/"},
          {"id": "second", "title": "An older post", "text": "Another post, as a card."},
          {"id": "third", "title": "Older still", "text": "A third card."}]}
        """);
        type.GetField("_news", flags)!.SetValue(form, news);
        if (file != null)
        {
            var images = (Dictionary<string, System.Drawing.Image>)type.GetField("_newsImages", flags)!.GetValue(form)!;
            using var http = new System.Net.Http.HttpClient(new Refuse());
            foreach (var n in news.Where(n => n.Image.Length > 0))
            {
                byte[]? bytes = Notices.FetchImage(http, n.Image, CancellationToken.None, file).GetAwaiter().GetResult();
                Check(bytes != null, $"notice file: {n.Id}'s picture read");
                if (bytes != null) images[n.Id] = new System.Drawing.Bitmap(new MemoryStream(bytes));
            }
        }
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new System.Drawing.Point(-20000, -20000);
        form.ClientSize = new System.Drawing.Size(1280, 720);
        form.Show(); Application.DoEvents();
        type.GetField("_viewAt", flags)!.SetValue(form, -10d);
        type.GetField("_shownAt", flags)!.SetValue(form, 0d);
        type.GetField("_heroAt", flags)!.SetValue(form, -10d);
        using (var warm = new System.Drawing.Bitmap(1280, 720)) form.DrawToBitmap(warm, new System.Drawing.Rectangle(0, 0, 1280, 720));
        List<string> Hits() => ((System.Collections.IList)type.GetField("_hits", flags)!.GetValue(form)!).Cast<object>()
            .Select(h => (string)(h.GetType().GetField("Id")?.GetValue(h) ?? h.GetType().GetProperty("Id")!.GetValue(h)!)).ToList();
        string View() => (string)type.GetField("_view", flags)!.GetValue(form)!;
        if (file == null)
        {
            Thread.Sleep(1200); Application.DoEvents();
            type.GetField("_heroAt", flags)!.SetValue(form, -10d);   // (OnShown may have come in just now: the entrance done)
            using (var warm = new System.Drawing.Bitmap(1280, 720)) form.DrawToBitmap(warm, new System.Drawing.Rectangle(0, 0, 1280, 720));
            Check(Hits().Contains("nav:news"), "news: the header has NEWS");
            Check((bool)type.GetProperty("NewsUnseen", flags)!.GetValue(form)!, "news: an unseen post (the dot on NEWS)");
            using (var bmp = new System.Drawing.Bitmap(1280, 720))
            {
                form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, 1280, 720));
                bmp.Save(Path.Combine(outDir, "notice-tab.png"));
            }
            // (the keys a pad sends: PageDown steps right through the header's pages, to NEWS last)
            var key = type.GetMethod("OnKeyDown", flags, new[] { typeof(KeyEventArgs) })!;
            for (int i = 0; i < 6; i++) key.Invoke(form, new object[] { new KeyEventArgs(Keys.PageDown) });
            Check(View() == "news", "news: PageDown (a pad's right shoulder) reaches NEWS");
        }
        else type.GetMethod("GoView", flags)!.Invoke(form, new object[] { "news", true });
        Check(View() == "news", "news: the NEWS page shows");
        using (var warm = new System.Drawing.Bitmap(1280, 720)) form.DrawToBitmap(warm, new System.Drawing.Rectangle(0, 0, 1280, 720));
        type.GetField("_viewAt", flags)!.SetValue(form, -10d);
        type.GetField("_newsSelAt", flags)!.SetValue(form, -10d);
        Thread.Sleep(300); Application.DoEvents();
        using (var bmp = new System.Drawing.Bitmap(1280, 720))
        {
            form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, 1280, 720));
            bmp.Save(Path.Combine(outDir, file != null ? "notice-file.png" : "notice.png"));
        }
        if (file != null) { form.Close(); return; }
        var hits = Hits();
        Check(hits.Contains("news:open") && hits.Contains("news:card:2") && !hits.Contains("nav:back"), "news: the link and the cards drawn, no BACK");
        Check((bool)type.GetProperty("NewsUnseen", flags)!.GetValue(form)!, "news: the other posts still unseen");
        var keyDown = type.GetMethod("OnKeyDown", flags, new[] { typeof(KeyEventArgs) })!;
        keyDown.Invoke(form, new object[] { new KeyEventArgs(Keys.Right) });
        Check((int)type.GetField("_newsSel", flags)!.GetValue(form)! == 1, "news: Right chooses the next post");
        type.GetMethod("ActivateHit", flags)!.Invoke(form, new object[] { "news:card:2" });
        Check((int)type.GetField("_newsSel", flags)!.GetValue(form)! == 2, "news: a card chooses its post");
        Check(!(bool)type.GetProperty("NewsUnseen", flags)!.GetValue(form)!, "news: all seen, the dot gone");
        keyDown.Invoke(form, new object[] { new KeyEventArgs(Keys.Escape) });
        Check(View() != "news", "news: Esc goes back");
        form.Close();
    }
}
