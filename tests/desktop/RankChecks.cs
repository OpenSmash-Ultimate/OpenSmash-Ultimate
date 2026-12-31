using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
using Spot = System.Drawing.RectangleF;

/// <summary>Ranked's page once SSBU Arena is installed (Visuals/RankCard.cs): Play as large as Vanilla's, the player's rank beside
/// it in every state, wide and narrow, in every language. --ranked runs only these; its pictures go to the folder named after it.</summary>
static class RankChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }

    static string Fighter(string name, int rating, int wins, int losses, bool placed, string tier, string family, int division, string color, string region = "eu") =>
        $"{{\"fighter\":\"{name}\",\"key\":\"{name}\",\"rating\":{rating}.4,\"games\":{wins + losses},\"wins\":{wins},\"losses\":{losses},\"placed\":{(placed ? "true" : "false")},\"tier\":\"{tier}\",\"tier_family\":\"{family}\",\"tier_division\":{(division == 0 ? "null" : division)},\"tier_color\":\"{color}\",\"region\":\"{region}\"}}";
    static string Answer(params string[] fighters) => "{\"season\":{\"id\":1,\"name\":\"Season 1\"},\"placement_games\":5,\"ranked_fighters\":[" + string.Join(",", fighters) + "],\"recent\":[]}";
    static readonly string Joker = Fighter("jack", 1874, 41, 23, true, "Diamond 2", "Diamond", 2, "#65C7FF"), Fox = Fighter("fox", 1612, 18, 14, true, "Platinum 1", "Platinum", 1, "#5FD3C7"),
        Steve = Fighter("pickel", 1204, 2, 1, false, "Unranked", "Unranked", 0, "#8C9AAD"), Roy = Fighter("roy", 1100, 0, 1, false, "Unranked", "Unranked", 0, "#8C9AAD"), Top = Fighter("snake", 2431, 208, 61, true, "Elite", "Elite", 0, "#FF5A6A");

    public static void Run(string root, string? screenshotDir)
    {
        // what the service answers
        var me = RankedBoard.ParseMe(Answer(Joker, Fox, Steve))!;
        Check(me.Season == "Season 1" && me.Placements == 5 && me.Fighters.Count == 3 && me.Best is { Fighter: "jack", Placed: true, Tier: "Diamond 2", TierDivision: 2, Wins: 41, Losses: 23, Games: 64 }, "my rank: the season, the fighters and the first one of them");
        Check(RankedBoard.ParseMe(Answer(Roy, Steve))!.Best!.Fighter == "pickel" && RankedBoard.ParseMe(Answer())!.Best == null, "my rank: without a tier the fighter furthest in its placement matches; none played, none");
        Check(RankedBoard.ParseMe(Answer(Top))!.Best is { Tier: "Grandmaster", TierFamily: "Grandmaster" }, "my rank: the highest tier is Grandmaster");
        Check(new[] { "", "[]", "null", "{}", "{\"ranked_fighters\":3}", "<html>" }.All(t => RankedBoard.ParseMe(t) == null), "my rank: an answer without it is no answer");
        var odd = RankedBoard.ParseMe("{\"season\":7,\"placement_games\":-3,\"ranked_fighters\":[4,{},{\"fighter\":\"fox\",\"rating\":\"x\",\"games\":-9,\"tier_color\":\"red\",\"tier_division\":99,\"region\":\"??\"}]}")!;
        Check(odd.Placements == 5 && odd.Fighters is [{ Fighter: "fox", Games: 0, TierColor: null, TierDivision: null, Region: "" }] && odd.Best == null, "my rank: odd values are left out");

        string? shots = screenshotDir == null ? null : Directory.CreateDirectory(Path.Combine(screenshotDir, "ranked")).FullName;
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show(); window.Width = 1440; window.Height = 810;
        var s = window.Surface; s.FrozenTime = 10; s.ArenaSupported = s.HdrSupported = true; var c = s.Community; c.Enabled = c.AccountMode = true; c.RankedAsked = c.TopMasteryAsked = c.MasteryAsked = true;
        var http = Environment.GetEnvironmentVariable("RANK_ICONS") == "1" ? new HttpClient() : null;   // (the real pictures of the fighters, for a picture of the page)
        c.IconBytes = k => http != null ? Fighters.Icon(http, k, () => { c.Icons++; }) : ProfileChecks.StandIn(k);
        var hits = (List<(string Id, Spot R)>)typeof(ClassicSurface).GetField("_hits", Any)!.GetValue(s)!;
        string Read() => (string)typeof(ClassicSurface).GetMethod("RankCardRead", Any)!.Invoke(s, null)!;
        var states = ArenaChecks.States();
        void Frame(string name)
        {
            for (int i = 0; i < 2; i++) { s.FrozenTime += 5; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using var f = window.CaptureRenderedFrame(); if (i == 1 && shots != null) f!.Save(Path.Combine(shots, name + ".png")); }
        }
        void Is(string? answer, bool signedIn = true, bool asked = true, bool unreachable = false, bool resuming = false)
        {
            c.Me = signedIn ? new Profile { Username = "Player", Tag = "0007" } : null; c.MyRank = answer == null ? null : RankedBoard.ParseMe(answer); c.MatchesAsked = asked; c.Unreachable = unreachable; c.Resuming = resuming;
            c.RankedMine = signedIn && c.MyRank?.Best is { Placed: true } best ? RankedBoard.Parse($"[{{\"rank\":128,\"region_rank\":37,\"region\":\"eu\",\"username\":\"Player\",\"tag\":7,\"rating\":{(int)best.Rating},\"wins\":1,\"losses\":0,\"placed\":true,\"tier\":\"{best.Tier}\",\"tier_color\":\"{best.TierColor}\",\"fighters\":[]}}]")!.FirstOrDefault() : null;
        }
        (string Name, Action Set, string Says)[] all =
        [
            ("placed", () => Is(Answer(Joker, Fox, Steve)), "Diamond 2"), ("grandmaster", () => Is(Answer(Top)), "Grandmaster"), ("placing", () => Is(Answer(Steve, Roy)), "3 of 5"), ("no-matches", () => Is(Answer()), "No ranked matches yet"),
            ("signed-out", () => Is(null, signedIn: false), "Sign in to get your rank"), ("signing-in", () => Is(null, signedIn: false, resuming: true), "Signing in"), ("loading", () => Is(null, asked: false), "Loading"),
            ("no-answer", () => Is(null), "Can't load your rank"), ("offline", () => Is(null, signedIn: false, unreachable: true), "Can't load your rank"),
        ];
        void Open(string state) { s.Navigate("play"); s.OpenPlayMenu("arena"); s.Arena.State = states[state]; s.Arena.PlayBusy = state == "playing"; }
        Spot Of(string id) => hits.Where(h => h.Id == id).Select(h => h.R).FirstOrDefault();
        void Fits(string where)
        {
            var tiles = hits.Where(h => h.Id == "play:arena" || h.Id.StartsWith("play:arena:") || h.Id.StartsWith("arena:")).GroupBy(h => h.Id).Select(g => (Id: g.Key, R: g.First().R)).ToArray(); var problems = new List<string>();
            var card = ((float X, float Y)[]?)typeof(ClassicSurface).GetField("_rankCardAt", Any)!.GetValue(s); Check(card != null, where + ": the rank is shown");
            float l = card!.Min(p => p.X), t = card!.Min(p => p.Y), r = card!.Max(p => p.X), b = card!.Max(p => p.Y);
            if (l < 0 || t < 0 || r > window.Width || b > window.Height) problems.Add("the card leaves the window");
            foreach (var (id, at) in tiles) { if (at.Bottom > window.Height + 1 || at.Right > window.Width + 1) problems.Add(id + " leaves the window"); if (at.Right > l + 24 && at.X < r && at.Bottom > t + 2 && at.Y < b - 2) problems.Add($"{id} under the card ({at} / {l},{t},{r},{b})"); }
            if (tiles.Length < 2 && !s.Arena.PlayBusy) problems.Add("no buttons"); if (problems.Count > 0) throw new InvalidOperationException(where + ": " + string.Join("; ", problems));
        }

        foreach (var (name, set, says) in all) { set(); Open("ready"); Frame("wide-" + name); Fits(name); Check(Read().Contains(says), $"Ranked, {name}: \"{Read()}\""); }
        // Play is the page's largest button, as on Vanilla's
        all[0].Set(); s.OpenPlayMenu("vanilla"); Frame("vanilla"); var play = Of("play:vanilla"); if (play.Width == 0) play = hits.First(h => h.Id.StartsWith("play:vanilla")).R;
        Open("ready"); Frame("wide-placed"); var mine = Of("arena:play") is { Width: > 0 } a ? a : Of("play:arena");
        Check(Math.Abs(mine.Width - play.Width) < 3 && Math.Abs(mine.Height - play.Height) < 3 && Math.Abs(mine.X - play.X) < 3 && Math.Abs(mine.Y - play.Y) < 3, $"Ranked's Play is as large as Vanilla's and in its place ({mine} / {play})");
        foreach (string state in new[] { "update-available", "playing", "error-update", "error-sign-in" }) { Open(state); Frame("wide-" + state); Fits(state); }
        // the board doesn't know the player yet, and an answer without a season's name: neither is made up
        all[0].Set(); c.RankedMine = null; Open("ready"); Frame("wide-no-place"); Check(!Read().Contains('#') && !Read().Contains("Place"), "no place on the board: none is shown: " + Read());
        Is(Answer(Joker).Replace("Season 1", "Launch")); Open("ready"); Frame("wide-launch"); Check(Read().StartsWith("Launch"), "the season has the name the service gives it: " + Read());
        Is("{\"season\":null,\"ranked_fighters\":[" + Joker + "]}"); Open("ready"); Frame("wide-no-season"); Check(!Read().Contains("Season") && !Read().Contains("Launch"), "no season in the answer: none is named: " + Read());
        Open("not-installed"); Frame("wide-not-installed"); Check(typeof(ClassicSurface).GetField("_rankCardAt", Any)!.GetValue(s) == null, "not installed: the page is the install's, without a rank");

        int frames = 0;
        foreach (string language in new[] { "en", "de", "es", "fr", "ja", "ko", "zh-CN" })
        {
            UiLocale.Select(language);
            foreach (var (w, h) in new[] { (1280, 720), (1920, 1080), (900, 560), (1040, 700), (1720, 720) })
            {
                window.Width = w; window.Height = h;
                foreach (var (name, set, _) in all) { set(); Open("ready"); Frame($"{language}-{w}x{h}-{name}"); Fits($"{language} {w}x{h} {name}"); frames++; }
            }
        }
        UiLocale.Select("en"); window.Close(); Check(frames == 7 * 5 * all.Length, $"{frames} pictures: the rank and the buttons are apart and inside the window at every size and in every language");
    }
}
