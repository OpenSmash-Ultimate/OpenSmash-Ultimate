// The player's account, the lobby's numbers and the leaderboards, as MainWindow.Discord.cs and MainWindow.Account.cs fill them
// in; the Play page shows who is online, the Profile page (ProfileArtwork.cs) the rest. OPENSMASH_MASTERY_UI=0: GSP in place of mastery points.
using System.Drawing;
using System.Globalization;
using OpenSmash.Launcher;
using SkiaSharp;
namespace OpenSmash.Visuals;

public sealed class CommunityView
{
    public bool Enabled, HasApp, Busy, Shown, Asked, Down;
    public string Error = "";
    public DiscordToken? Account;
    // (v0.5.0) the account (MainWindow.Account.cs): with a service in the build it replaces the Discord token above
    public bool AccountMode, AccountPage;
    // (the session kept from last time: being taken up again; or kept, but the accounts server could not be reached)
    public bool Resuming, Unreachable;
    public OpenSmash.Core.Profile? Me;
    public string? BoardId;   // the account's row on the leaderboard, as the lobby's /gsp/me gave it
    public bool SignedIn => AccountMode ? Me != null : Account != null;
    public string? ShownName => AccountMode ? Me?.Display : Account?.Shown;
    public byte[]? Avatar;
    public int Rank, Ranked;
    public Dictionary<int, int> FighterRanks = new();
    public List<FighterGsp> Records = new();
    public LobbyStatus? Lobby;
    public List<BoardRow> Top = new();
    public BoardRow? Mine;
    // (mastery: OpenSmash.Core.Mastery) the account's points summed over the regions, and the home's "SSBU Arena ·
    // Competitive" card with the top mastery in place of the GSP leaderboard. null with *Asked: no lobby has them yet.
    public OpenSmash.Core.MasteryMe? Mastery;
    public bool MasteryAsked, TopMasteryAsked;
    public List<OpenSmash.Core.MasteryRow>? TopMastery;
    // the Profile page's Ranked board (ProfileArtwork.cs): SSBU Arena's ranked top 10 for a region (an index of
    // OpenSmash.Core.RankedBoard.Regions), filled by MainWindow.Discord.cs; null with RankedAsked: no answer yet
    public List<OpenSmash.Core.RankedRow>? RankedRows;
    public OpenSmash.Core.RankedRow? RankedMine;   // (the player's own row over every region, wherever it is)
    public bool RankedAsked, RankedFailed;
    public List<OpenSmash.Core.RankedMatch>? Matches;   // (the player's last ranked matches; null with MatchesAsked: no answer)
    public bool MatchesAsked;
    public OpenSmash.Core.RankedMe? MyRank;   // (this season's rating, tier and placement matches, asked for with the matches: RankCard.cs)
    public int RankedRegion;
    // the mastery board of one fighter (null: every fighter, TopMastery); its rows null with FighterAsked: no answer yet
    public string? BoardFighter;
    public List<OpenSmash.Core.MasteryRow>? FighterRows;
    public bool FighterAsked;
    // a fighter's stock icon (PNG bytes, OpenSmash.Core.Fighters) once downloaded; null meanwhile or without one
    public Func<string, byte[]?>? IconBytes;
    public int Icons;   // (goes up when one has come: what was drawn without it is drawn again)

    /// <summary>what helps when the accounts server gave no answer; another sentence when it is this PC's date (OpenSmash.Core PcDate.cs)</summary>
    public string NoAnswer(string otherwise) => DateWrong() ? OpenSmash.Core.PcDate.Advice : otherwise;
    public Func<bool> DateWrong = () => false;
    public bool NoInternet;    // (it is this computer that has no connection, not the lobby: Internet.cs)
    public bool BoardAsked;    // (the leaderboard has come: it is asked for with Profile only)

    // One answer of CommunityFeed.Fetch: a lobby that answers nothing is offline, the last numbers kept.
    public void Apply(LobbyStatus? status, string? board, string accountHash)
    {
        Asked = true;
        Down = status == null;
        if (status != null) Lobby = status;
        if (board != null && CommunityFeed.ParseBoard(board) is { } parsed)
        {
            BoardAsked = true;
            Top = parsed.Top;
            Ranked = parsed.Ranked;
            Mine = CommunityFeed.Mine(board, accountHash);
        }
    }

    public bool Up => Lobby != null && !Down;
}

public sealed partial class ClassicSurface
{
    public CommunityView Community { get; } = new();
    byte[]? _avatarBytes;
    Bitmap? _avatar;

    Bitmap? AvatarImage()
    {
        if (!ReferenceEquals(_avatarBytes, Community.Avatar))
        {
            _avatar?.Dispose(); _avatar = null; _avatarBytes = Community.Avatar;
            if (_avatarBytes != null && Bitmap.Read(_avatarBytes) is { } decoded) _avatar = new Bitmap(decoded);
        }
        return _avatar;
    }

    // The player's picture in a disc; without one, the name's first letter on the accent, or a figure when signed out.
    void PaintAvatar(Graphics g, float x, float y, float a, Color? disc = null)
    {
        var c = Community;
        using var clip = new GraphicsPath();
        clip.AddEllipse(new RectangleF(x, y, a, a));
        if (c.SignedIn && AvatarImage() is { } img)
        {
            var gs = g.Save(); g.SetClip(clip, CombineMode.Intersect); g.DrawImage(img, new RectangleF(x, y, a, a), _alpha); g.Restore(gs);
            return;
        }
        string name = c.SignedIn ? c.ShownName ?? "" : "";
        using (var b = new SolidBrush(A(name != "" ? disc ?? ArtworkTheme.Accent : ArtworkTheme.Fade(ArtworkTheme.Text, 0.16f)))) g.FillPath(b, clip);
        if (name != "") { ArtworkTheme.Label(g, FirstLetter(name), FB(a * .5f, true), A(disc == null ? OnAccent : ArtworkTheme.Text), x, y, a, 0, StringAlignment.Center, a); return; }
        using var ink = new SolidBrush(A(ArtworkTheme.Text));
        g.FillEllipse(ink, x + a * .36f, y + a * .2f, a * .28f, a * .28f);
        using var body = new GraphicsPath();
        body.AddArc(x + a * .24f, y + a * .56f, a * .52f, a * .5f, 180, 180); body.CloseFigure();
        g.FillPath(ink, body);
    }

    // a name's first letter for its disc; of an emoji made of several only the first
    static string FirstLetter(string name) => name.EnumerateRunes().First().ToString().ToUpperInvariant();

    /// <summary>text in at most two lines of width max (broken at a space; the second line is fitted only when even two
    /// lines are not enough), so a short sentence or name wraps instead of losing its end</summary>
    List<string> Wrap2(Graphics g, string text, Font f, float max)
    {
        if (ArtworkTheme.TextWidth(g, text, f, 0, false) <= max) return new List<string> { text };
        int cut = -1;
        for (int i = text.IndexOf(' '); i > 0; i = text.IndexOf(' ', i + 1))
        {
            if (ArtworkTheme.TextWidth(g, text[..i], f, 0, false) > max) break;
            cut = i;
        }
        if (cut < 0) return new List<string> { Fit(g, text, f, max) };
        return new List<string> { text[..cut], Fit(g, text[(cut + 1)..].TrimStart(), f, max) };
    }

    string Fit(Graphics g, string text, Font f, float max)
    {
        if (ArtworkTheme.TextWidth(g, text, f, 0, false) <= max) return text;
        while (text.Length > 1 && ArtworkTheme.TextWidth(g, text + "…", f, 0, false) > max) text = text[..^1];
        return text.TrimEnd() + "…";
    }
}
