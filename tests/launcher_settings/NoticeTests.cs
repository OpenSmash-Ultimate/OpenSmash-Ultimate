// Notices from the team (OpenSmash.Core/Notices.cs, LauncherForm.Notices.cs): what the file may say, which links are kept,
// shown once, inside their dates; the file the repository ships parses. No network: a local file stands for GitHub.
using System.Reflection;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Launcher;

static partial class Tests
{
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

        // the source: a local file for tests; only https otherwise; the repository's file parses (and is empty: nothing shown)
        string local = Path.Combine(root, "launcher.json");
        File.WriteAllText(local, json);
        using (var http = new System.Net.Http.HttpClient(new Refuse()))
        {
            Check(Notices.Fetch(http, CancellationToken.None, local).GetAwaiter().GetResult() == json, "a local file read as the source");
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
            Check(Notices.Parse(File.ReadAllText(shipped)).Count == 0 && File.ReadAllText(shipped).Contains("\"schema\": 1"), "notices/launcher.json: the shipped file parses, no notice yet");
    }

    // (by hand: LAUNCHER_TEST_RENDER=<folder> draws a made-up notice over the home page into notice.png; with
    // LAUNCHER_TEST_NOTICE=<a notices file>, its first notice into notice-file.png, as a draft looks before it goes online)
    static void NoticeRender(string repo, string outDir, string? file = null)
    {
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(outDir);
        using var form = new LauncherForm(repo, repo, Path.Combine(repo, "build"), preview: true);
        var type = typeof(LauncherForm);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var notice = Notices.Parse(file != null ? File.ReadAllText(file) : """
        {"schema": 1, "notices": [{"id": "test-notice", "title": "A test notice",
          "text": "This is a made-up notice for the screenshot.\nIt has two paragraphs, and one link to one of our sites.",
          "button": "Open the site", "url": "https://opensmashultimate.com/"}]}
        """)[0];
        type.GetField("_notice", flags)!.SetValue(form, notice);
        type.GetField("_noticePrompt", flags)!.SetValue(form, true);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new System.Drawing.Point(-20000, -20000);
        form.ClientSize = new System.Drawing.Size(1280, 720);
        form.Show(); Application.DoEvents();
        type.GetField("_viewAt", flags)!.SetValue(form, -10d);
        type.GetField("_shownAt", flags)!.SetValue(form, 0d);
        type.GetField("_heroAt", flags)!.SetValue(form, -10d);
        using (var warm = new System.Drawing.Bitmap(1280, 720)) form.DrawToBitmap(warm, new System.Drawing.Rectangle(0, 0, 1280, 720));
        type.GetField("_noticePromptAt", flags)!.SetValue(form, -10d);
        Thread.Sleep(1200); Application.DoEvents();
        using (var bmp = new System.Drawing.Bitmap(1280, 720))
        {
            form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, 1280, 720));
            bmp.Save(Path.Combine(outDir, file != null ? "notice-file.png" : "notice.png"));
        }
        if (file != null) { form.Close(); return; }
        var hits = ((System.Collections.IList)type.GetField("_hits", flags)!.GetValue(form)!).Cast<object>()
            .Select(h => (string)(h.GetType().GetField("Id")?.GetValue(h) ?? h.GetType().GetProperty("Id")!.GetValue(h)!)).ToList();
        Check(hits.Contains("notice:ok") && hits.Contains("notice:open") && hits.Contains("notice:block"), "notice: OK, the link and the block drawn");
        type.GetMethod("ActivateHit", flags)!.Invoke(form, new object[] { "notice:ok" });
        Check(!(bool)type.GetField("_noticePrompt", flags)!.GetValue(form)!, "notice: OK closes it");
        form.Close();
    }
}
