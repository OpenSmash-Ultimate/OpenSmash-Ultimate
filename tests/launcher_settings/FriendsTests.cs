// The FRIENDS page (LauncherForm.Friends.cs) with a made-up friends server: nothing of it while friends are off; the
// states; what each button sends; the question before remove and block; the arrows; a long list. The client's own rules are
// tests/core/FriendsChecks.cs's. LAUNCHER_TEST_RENDER=<folder>: a picture of each state too.
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Launcher;

static partial class Tests
{
    sealed class FriendsServer : HttpMessageHandler
    {
        public readonly List<string> Asked = new();   // (the actions: "remove a1")
        public string List = "", Refusal = "";
        public HttpStatusCode Code = HttpStatusCode.OK;
        int rev;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken cancel)
        {
            string what = r.RequestUri!.AbsolutePath["/friends/".Length..];
            using var body = System.Text.Json.JsonDocument.Parse(await r.Content!.ReadAsStringAsync(cancel));
            if (what != "sync")
            {
                Asked.Add(what + " " + body.RootElement.GetProperty("to").GetString());
                if (Refusal != "") return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"error\": \"" + Refusal + "\"}") };
            }
            return new HttpResponseMessage(Code) { Content = new StringContent("{\"rev\": \"" + ++rev + "\", \"next\": 30, \"me\": \"Player#0001\", " + List + "}") };
        }
    }

    static void FriendsChecks(string repo, string? render)
    {
        Directory.CreateDirectory(repo);
        if (render != null) Directory.CreateDirectory(render);
        const string some = "\"friends\": [{\"id\": \"k\", \"name\": \"Kestrel#0412\", \"state\": \"arena\"}, {\"id\": \"m\", \"name\": \"Mossy#2210\", \"state\": \"match\"}," +
            "{\"id\": \"j\", \"name\": \"Juno#7731\", \"state\": \"launcher\"}, {\"id\": \"t\", \"name\": \"Tobin#0093\", \"state\": \"offline\"}, {\"id\": \"w\", \"name\": \"Wren#5150\", \"state\": \"offline\"}]," +
            "\"requests\": [{\"id\": \"p\", \"name\": \"Pike#8080\"}], \"sent\": [{\"id\": \"o\", \"name\": \"Oriel#3302\"}], \"blocked\": [{\"id\": \"s\", \"name\": \"Sable#1999\"}]";
        const string none = "\"friends\": [], \"requests\": [], \"sent\": [], \"blocked\": []";
        var type = typeof(LauncherForm);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var form = new LauncherForm(repo, repo, Path.Combine(repo, "build"), preview: true);
        object? Get(string f) => type.GetField(f, flags)!.GetValue(form);
        void Set(string f, object? v) => type.GetField(f, flags)!.SetValue(form, v);
        object? Call(string m, params object[] a) => type.GetMethod(m, flags)!.Invoke(form, a);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new System.Drawing.Point(-20000, -20000);
        form.ClientSize = new System.Drawing.Size(1280, 720);
        form.Show(); Application.DoEvents();
        List<string> Paint(string? picture = null)
        {
            using var bmp = new System.Drawing.Bitmap(1280, 720);
            var all = new System.Drawing.Rectangle(0, 0, 1280, 720);
            form.DrawToBitmap(bmp, all);
            Set("_viewAt", -10d); Set("_shownAt", 0d); Set("_friendsAskAt", -10d);   // (the entrances done)
            if (picture != null && render != null) Thread.Sleep(900);   // (the header's own fade)
            form.DrawToBitmap(bmp, all);
            if (picture != null && render != null) bmp.Save(Path.Combine(render, picture));
            return ((System.Collections.IList)Get("_hits")!).Cast<object>().Select(h => (string)(h.GetType().GetField("Id")?.GetValue(h) ?? h.GetType().GetProperty("Id")!.GetValue(h)!)).ToList();
        }
        void Hit(string id) { Call("ActivateHit", id); Application.DoEvents(); }

        // off: no page, no timer, no box, also when asked for by its keys
        Environment.SetEnvironmentVariable(FriendsClient.UrlVariable, null);
        Call("FriendsInit", (object?)null!);
        Check(Get("_friends") == null && Get("_friendsBox") == null, "friends off: no client, no box");
        var off = Paint();
        Check(off.Contains("nav:settings") && !off.Contains("nav:friends"), "friends off: not in the header");

        // on, signed out
        string? me = null;
        var server = new FriendsServer { List = some };
        var client = new FriendsClient("https://friends.example", () => me, () => Task.FromResult("ticket"), server);
        void Ask() { client.Clock = () => client.NextAt; client.TickAsync().GetAwaiter().GetResult(); client.Clock = () => DateTime.UtcNow; }
        Call("FriendsInit", client);
        var box = (TextBox)Get("_friendsBox")!;
        Check(Paint().Contains("nav:friends"), "friends on: in the header");
        Hit("nav:friends");
        var hits = Paint("friends-signed-out.png");
        Check((string)Get("_view")! == "friends" && hits.Contains("discord:signin") && !box.Visible && !hits.Any(h => h.StartsWith("friends:")), "signed out: SIGN IN and nothing else");

        // the list
        me = "u1";
        Paint("friends-loading.png");
        Ask();
        hits = Paint("friends-list.png");
        Check(hits.Where(h => h.StartsWith("friends:row:")).SequenceEqual(new[] { "friends:row:j", "friends:row:k", "friends:row:m", "friends:row:t", "friends:row:w" }), "the friends, online first");
        Check(hits.Contains("friends:accept:p") && hits.Contains("friends:decline:p") && hits.Contains("friends:block:p") && !hits.Contains("friends:accept:o"), "a request to answer, one sent only shown");
        Check(box.Visible && !hits.Contains("friends:add") && !hits.Contains("friends:remove:m"), "no name typed: no ADD; no friend picked: no REMOVE");
        Check((bool)type.GetProperty("FriendsWaiting", flags)!.GetValue(form)!, "a request waiting: the header's dot");

        // remove: asked first
        Hit("friends:row:m");
        hits = Paint("friends-selected.png");
        Check(hits.Contains("friends:remove:m") && hits.Contains("friends:block:m"), "a friend picked: REMOVE and BLOCK");
        Hit("friends:remove:m");
        hits = Paint("friends-remove.png");
        Check(hits.Where(h => h is not ("close" or "min")).SequenceEqual(new[] { "friends:no", "friends:yes" }) && !box.Visible && server.Asked.Count == 0, "remove asks first, only its buttons there");
        Hit("friends:no");
        Check(Paint().Contains("friends:row:m") && server.Asked.Count == 0, "CANCEL: nothing sent");
        Hit("friends:remove:m"); Hit("friends:yes");
        Hit("friends:block:p"); Paint("friends-block.png"); Hit("friends:yes");
        Hit("friends:accept:p"); Hit("friends:decline:p");
        Check(server.Asked.SequenceEqual(new[] { "remove m", "block p", "accept p", "decline p" }), "each button's request: " + string.Join(", ", server.Asked));

        // add
        box.Text = "Tamsin";
        Check(!Paint().Contains("friends:add"), "a name without its number: no ADD");
        box.Text = "Tamsin#0093";
        server.Refusal = "No player has that name";
        Check(Paint().Contains("friends:add"), "a full name: ADD");
        Hit("friends:add");
        Paint("friends-refused.png");
        Check(client.Line == "No player has that name" && box.Text == "Tamsin#0093", "refused: the server's line, the name kept");
        server.Refusal = ""; server.List = some + ", \"note\": \"Request sent to Tamsin\", \"note_id\": 1";
        Hit("friends:add");
        Paint("friends-sent.png");
        Check(client.Line == "Request sent to Tamsin" && box.Text == "" && server.Asked[^1] == "add Tamsin#0093", "sent: the server's line, the box emptied");

        // the blocked players
        Check(Paint().Contains("friends:blocked"), "somebody blocked: the link");
        Hit("friends:blocked");
        hits = Paint("friends-blocked.png");
        Check((string)Get("_view")! == "friends_blocked" && hits.Contains("friends:unblock:s"), "the blocked players' page");
        Hit("friends:unblock:s");
        Check(server.Asked[^1] == "unblock s", "UNBLOCK");
        Call("FriendsKey", new KeyEventArgs(Keys.Escape));
        Check((string)Get("_view")! == "friends", "Esc: back to the friends");

        // the arrows and Enter reach the list's buttons
        Paint();
        Set("_keys", true); Set("_playFocus", "friends:row:k"); Set("_hover", "");
        Paint();
        Call("FriendsKey", new KeyEventArgs(Keys.Enter));
        Paint();
        Call("FriendsKey", new KeyEventArgs(Keys.Right));
        Check((string)Get("_playFocus")! == "friends:remove:k", "Enter picks a friend, Right goes to REMOVE");
        Call("FriendsKey", new KeyEventArgs(Keys.Enter));
        Paint();
        Check((string)Get("_playFocus")! == "friends:no", "the question starts on CANCEL");
        Call("FriendsKey", new KeyEventArgs(Keys.Escape));
        Check(Get("_friendsAsk") == null && (string)Get("_view")! == "friends", "Esc closes the question only");
        Hit("friends:row:k");

        // many: the list scrolls with the keys, the requests say how many more
        server.List = "\"friends\": [" + string.Join(", ", Enumerable.Range(0, 40).Select(i => $"{{\"id\": \"f{i}\", \"name\": \"Friend{i:00}#{i:0000}\", \"state\": \"{(i < 30 ? "menus" : "offline")}\"}}")) +
            "], \"requests\": [" + string.Join(", ", Enumerable.Range(0, 9).Select(i => $"{{\"id\": \"r{i}\", \"name\": \"A long name of 32 characters, {i:00}#{i:0000}\"}}")) + "]";
        Ask();
        hits = Paint("friends-many.png");
        Check(!hits.Contains("friends:row:f39") && !hits.Contains("friends:accept:r8"), "a long list: what fits");
        Set("_playFocus", "friends:row:f0");
        for (int i = 0; i < 39; i++) { Paint(); Call("FriendsKey", new KeyEventArgs(Keys.Down)); }
        Check((string)Get("_playFocus")! == "friends:row:f39", "Down goes through all of it (" + Get("_playFocus") + ")");
        Set("_keys", false);

        // nobody, no answer, the ticket not taken
        server.List = none;
        Ask();
        hits = Paint("friends-empty.png");
        Check(!hits.Any(h => h.StartsWith("friends:row:")) && hits.Contains("friends:copy") && !(bool)type.GetProperty("FriendsWaiting", flags)!.GetValue(form)!, "no friends yet: the own name to copy");
        server.List = some;
        Ask();
        server.Code = HttpStatusCode.ServiceUnavailable;
        Ask();
        Hit("friends:row:k");
        hits = Paint("friends-down.png");
        Check(hits.Contains("friends:row:k") && !hits.Contains("friends:remove:k") && !hits.Contains("friends:accept:p"), "not answering: the last list, nothing to press");
        server.Code = HttpStatusCode.Unauthorized;
        Ask();
        Check(!Paint("friends-401.png").Contains("friends:remove:k"), "the ticket not taken: the same");
        Hit("nav:settings");
        Check(!box.Visible, "another page: the box is gone");
        if (render != null)
            foreach (var code in new[] { "de", "fr", "es", "ja", "ko", "zh-CN" })
            {
                UiLocale.Select(code); server.Code = HttpStatusCode.OK; Ask();
                Hit("nav:friends"); Hit("friends:row:k"); Paint("friends-" + code + ".png"); Hit("friends:row:k");
            }
        UiLocale.Select("en");
    }
}
