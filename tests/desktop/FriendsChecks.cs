// The FRIENDS page (Visuals/FriendsArtwork.cs) with a made-up friends server: nothing of it while friends are off, the
// states, what each button sends. The client's own rules are tests/core/FriendsChecks.cs's.
using System.Net;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;

static class FriendsChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Asked = [];   // (the actions: "remove m")
        public string List = "";
        public HttpStatusCode Code = HttpStatusCode.OK;
        int rev;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            string what = request.RequestUri!.AbsolutePath["/friends/".Length..];
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancel));
            if (what != "sync") Asked.Add(what + " " + body.RootElement.GetProperty("to").GetString());
            return new HttpResponseMessage(Code) { Content = new StringContent("{\"rev\": \"" + ++rev + "\", \"next\": 30, \"me\": \"Player#0001\", " + List + "}") };
        }
    }

    public static void Run(string root, string? screenshotDir)
    {
        const string some = "\"friends\": [{\"id\": \"k\", \"name\": \"Kestrel#0412\", \"state\": \"arena\"}, {\"id\": \"m\", \"name\": \"Mossy#2210\", \"state\": \"match\"}, {\"id\": \"t\", \"name\": \"Tobin#0093\", \"state\": \"offline\"}]," +
            "\"requests\": [{\"id\": \"p\", \"name\": \"Pike#8080\"}], \"sent\": [{\"id\": \"o\", \"name\": \"Oriel#3302\"}], \"blocked\": [{\"id\": \"s\", \"name\": \"Sable#1999\"}]";
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show(); window.Width = 1280; window.Height = 720;
        var surface = window.Surface; surface.FrozenTime = 10; surface.Navigate("play");
        var type = typeof(OpenSmash.Visuals.ClassicSurface); const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var hits = (List<(string Id, System.Drawing.RectangleF R)>)type.GetField("_hits", flags)!.GetValue(surface)!;
        var box = (TextBox)type.GetField("_friendsBox", flags)!.GetValue(surface)!;
        List<string> Paint(string? picture = null)
        {
            Dispatcher.UIThread.RunJobs(); surface.FrozenTime += 10; surface.InvalidateVisual();
            using (window.CaptureRenderedFrame()) { }
            Dispatcher.UIThread.RunJobs(); surface.InvalidateVisual();
            using var frame = window.CaptureRenderedFrame();
            if (screenshotDir != null && picture != null) frame!.Save(Path.Combine(screenshotDir, picture));
            return hits.Select(h => h.Id).ToList();
        }
        void Hit(string id) { surface.Activate(id); Dispatcher.UIThread.RunJobs(); }

        surface.FriendsInit(null, root);
        Check(!Paint().Contains("nav:friends"), "friends off: not in the header");

        string? me = null;
        var server = new Server { List = some };
        var client = new FriendsClient("https://friends.example", () => me!, () => Task.FromResult("ticket"), server);
        void Ask() { client.Clock = () => client.NextAt; client.TickAsync().GetAwaiter().GetResult(); client.Clock = () => DateTime.UtcNow; surface.FriendsInit(null, root, client); }
        surface.FriendsInit(null, root, client);
        Check(Paint().Contains("nav:friends"), "friends on: in the header");
        Hit("nav:friends");
        var now = Paint("friends-signed-out.png");
        Check(surface.CurrentView == "friends" && now.Contains("community:signin") && !box.IsVisible && !now.Any(h => h.StartsWith("friends:")), "signed out: SIGN IN and nothing else");

        me = "u1"; Ask(); Hit("nav:friends");
        now = Paint("friends-list.png");
        Check(now.Where(h => h.StartsWith("friends:row:")).SequenceEqual(["friends:row:k", "friends:row:m", "friends:row:t"]) && box.IsVisible, "the friends, online first");
        Check(now.Contains("friends:accept:p") && now.Contains("friends:decline:p") && !now.Contains("friends:accept:o") && !now.Contains("friends:add"), "a request to answer; no name typed: no ADD");
        surface.Focus(); window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); Paint();
        string Hover() => (string)type.GetField("_hover", flags)!.GetValue(surface)!;
        string first = Hover(); window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); Paint();
        Check(first.StartsWith("friends:") && Hover().StartsWith("friends:") && Hover() != first, "the arrows go from one to the next: " + first + ", " + Hover());
        Hit("friends:row:m"); Paint("friends-selected.png");
        Hit("friends:remove:m"); Paint("friends-remove.png");
        Check(surface.HasPrompt && !box.IsVisible && server.Asked.Count == 0, "remove asks first");
        Hit("modal:no"); Check(!surface.HasPrompt && server.Asked.Count == 0, "CANCEL: nothing sent");
        Hit("friends:remove:m"); Hit("modal:yes"); Hit("friends:block:p"); Hit("modal:yes"); Hit("friends:accept:p"); Hit("friends:decline:p");
        box.Text = "Tamsin#0093"; Check(Paint("friends-add.png").Contains("friends:add"), "a full name: ADD"); Hit("friends:add");
        Check(box.Text is null or "", "added: the box emptied");
        Hit("friends:blocked"); now = Paint("friends-blocked.png");
        Check(surface.CurrentView == "friends_blocked" && now.Contains("friends:unblock:s"), "the blocked players' page"); Hit("friends:unblock:s");
        Check(server.Asked.SequenceEqual(["remove m", "block p", "accept p", "decline p", "add Tamsin#0093", "unblock s"]), "each button's request: " + string.Join(", ", server.Asked));
        surface.Focus(); window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Check(surface.CurrentView == "friends", "Esc: back to the friends");

        server.List = "\"friends\": []"; Ask();
        Check(!Paint("friends-empty.png").Any(h => h.StartsWith("friends:row:")), "no friends yet");
        server.List = some; Ask(); server.Code = HttpStatusCode.ServiceUnavailable; Ask(); Hit("friends:row:k");
        now = Paint("friends-down.png");
        Check(now.Contains("friends:row:k") && !now.Contains("friends:remove:k") && !now.Contains("friends:accept:p"), "not answering: the last list, nothing to press");
        Hit("nav:settings"); Check(!box.IsVisible, "another page: the box is gone");
        Hit("nav:friends"); surface.FriendsInit(null, root);
        Check(surface.CurrentView == "play", "a project without friends: the page is left");
        window.Close();
    }
}
