// The Play page's Ranked panel and its menu: SSBU Arena, the ranked 1v1 game of the same account, installed, updated and started from here
// (MainWindow.Arena.cs runs it through OpenSmash.Core.Arena.ArenaHandoff). One line says where it stands; the choices are the
// state's (ArenaText.Buttons, the same as the Windows launcher's). SSBU Arena has no Linux or macOS build yet: there the
// panel only says so (PlayArtwork.cs, NotHere).
using System.Drawing;
using System.Globalization;
using Avalonia.Input;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

/// <summary>what the pages show of SSBU Arena, as MainWindow.Arena.cs fills it in</summary>
public sealed class ArenaView
{
    public ArenaState State = new();
    /// <summary>what the last action did or why it did not start, in place of the state's line (already translated)</summary>
    public string Note = "";
    /// <summary>a play of SSBU Arena runs, from Starting until its process ended</summary>
    public bool PlayBusy;
}

public sealed partial class ClassicSurface
{
    internal bool ArenaSupported = OpenSmash.Core.ArenaEdition.Here;   // (macOS and Linux: ArenaEdition.OnMacAndLinux)
    public ArenaView Arena { get; } = new();

    /// <summary>the Ranked panel is on the Play page and SSBU Arena runs on this system</summary>
    bool RankedShown => CompetitiveOn && ArenaSupported;

    /// <summary>why SSBU Arena cannot start now ("": it can)</summary>
    internal string ArenaBlocked => GameRunning ? "Close OpenSmash's game to play SSBU Arena." : Busy ? "OpenSmash is busy: wait for it to finish." : "";

    // The state's buttons as this launcher shows them. The main one is "play:arena" whatever it does, so the keyboard keeps
    // its place in the menu when the state changes.
    const string RankedMain = "play:arena";
    List<(string Id, string Label, bool Primary, bool On)> RankedButtons()
    {
        var buttons = ArenaText.Buttons(Arena.State, new ArenaButtonInputs
        {
            CanPlay = ArenaBlocked == "" && !Arena.PlayBusy, CanInstall = !_updateApplying, CanVerify = !Busy, PlayBusy = Arena.PlayBusy,
            AccountMode = Community.AccountMode, SignedIn = Community.SignedIn, SignInBusy = Community.Busy,
        });
        for (int i = 0; i < buttons.Count; i++)
        {
            if (buttons[i].Id == "arena:verify") buttons[i] = buttons[i] with { Label = "Open setup" };   // (this launcher checks OpenSmash's files on its setup page)
            else if (buttons[i].Id == "arena:signin") buttons[i] = buttons[i] with { Label = "Sign in" };   // (what for is said below the tiles)
            else if (buttons[i].Id == "arena:play" && Community.AccountMode && !Community.SignedIn) buttons[i] = ("arena:signin", "Sign in", false, !Community.Busy);   // (beside an update: the way to play, not a Play that can't be pressed)
        }
        if (DiskTooSmall(Arena.State)) buttons.Add(("arena:folder", "Choose a folder", false, !_updateApplying));
        return buttons;
    }

    // SSBU Arena isn't there and would not fit on the drive that it goes to by itself.
    static bool DiskTooSmall(ArenaState s) => s.Kind == ArenaStateKind.NotInstalled && s.HintDrive != null && s.HintFreeGb is double free && free < ArenaState.NeedGbNew;

    bool ActivateRanked(string id)
    {
        if (id != RankedMain && id != "play:arena:settings" && !id.StartsWith("arena:")) return false;
        if (!RankedShown) return true;
        if (id == "play:arena:settings")
        {
            OpenFromPlay("arena", id, "settings", () =>
            {
                Navigate("settings");
                if (Array.FindIndex(_settingsTabs, t => t.Name == "SSBU Arena") is not (>= 0 and var tab)) return;
                Activate("tab:" + tab);
                if (InColumn && _used != UsedLast.Mouse) HandleColumnKey(Key.Right);   // (its options are what was asked for, not the categories)
            });
            return true;
        }
        var buttons = RankedButtons();
        var pressed = id == RankedMain ? buttons.FirstOrDefault() : buttons.FirstOrDefault(b => b.Id == id);
        if (pressed is { Id: "arena:cancel", On: true }) ArenaStop();   // (StopQuestion.cs)
        else if (pressed.Id != null && pressed.On) ActionRequested?.Invoke(pressed.Id);
        return true;
    }

    /// <summary>the line under the menu's name, translated</summary>
    string RankedLine()
    {
        var s = Arena.State;
        if (Arena.Note != "") return Arena.Note;
        switch (s.Kind)
        {
            case ArenaStateKind.Checking: return UiLocale.Text("Looking for SSBU Arena on this PC\u2026");
            case ArenaStateKind.NotSupported: return OperatingSystem.IsWindows() ? UiLocale.Text("SSBU Arena runs on Windows only.") : NotHereYet("SSBU Arena");   // (Wine; a release without this system)
            case ArenaStateKind.NotInstalled:
                return DiskTooSmall(s)
                    ? UiLocale.Format("Needs {0} GB free on {1} ({2} GB free)", ArenaState.NeedGbNew, s.HintDrive!.TrimEnd('\\'), Math.Floor(s.HintFreeGb!.Value))
                    : UiLocale.Text("About 4 GB and 10 to 25 minutes. You can keep playing meanwhile.");
            case ArenaStateKind.Incomplete:
                return UiLocale.Text(s.Cancelled ? "The install was cancelled. It goes on where it stopped." : "The install of SSBU Arena did not finish. It goes on where it stopped.");
            case ArenaStateKind.UpdateAvailable:
                return UiLocale.Text(s.UpdateRequired || s.GameBehind ? "This version can no longer play online. Update it to play ranked." : "A new version of SSBU Arena: a few minutes.");
            case ArenaStateKind.Playing:
                return UiLocale.Text("OpenSmash stays hidden and keeps you online. It comes back when the game closes.");
            case ArenaStateKind.Error:
                return s.Offer == ArenaOffer.SignIn ? UiLocale.Text("Sign in to OpenSmash to play SSBU Arena online. Offline works without an account.")
                    : s.ErrorName == "disk_space" && s.NeedGb is double need && s.Drive != null ? UiLocale.Format("Not enough free space: SSBU Arena needs {0} GB free on {1}.", Math.Ceiling(need), s.Drive.TrimEnd('\\'))
                    : s.ErrorName == "opensmash_data_damaged" ? UiLocale.Text("OpenSmash's game data is damaged. Check it in setup, then retry.")   // (the shared sentence is too long here)
                    : UiLocale.Text(ArenaText.Error(s.ErrorName));
            case ArenaStateKind.Ready:
                if (GameRunning) return UiLocale.Text(ArenaBlocked);
                if (ArenaText.Shaders(s) is { Length: > 0 } shaders) return UiLocale.Text(shaders);
                if (Community.Busy) return UiLocale.Text("Finish in the browser.");
                if (s.Play?.Hint == "smart_app_control") return UiLocale.Text("Windows blocked SSBU Arena's game. Turn off Smart App Control in Windows Security.");   // (the shared sentence is too long here)
                if (ArenaText.LastPlay(s) is { Length: > 0 } last) return UiLocale.Text(last);
                if (Arena.PlayBusy) return UiLocale.Text("SSBU Arena's window is open");
                if (Community.AccountMode && !Community.SignedIn) return UiLocale.Text("Sign in to play online. Offline works without an account.");
                return "";   // (nothing to say: the choices are enough)
        }
        return "";
    }

    /// <summary>the panel and its menu: where SSBU Arena stands, a job's progress and the state's buttons as choices</summary>
    PlayMenu RankedMenu()
    {
        var state = Arena.State;
        string line = RankedLine(), detail = "";
        int percent = -1;
        if (state.Kind is ArenaStateKind.Installing or ArenaStateKind.Starting && state.Progress is { } p)
        {
            line = UiLocale.Text(ArenaText.Phase(p.Phase, state.Kind == ArenaStateKind.Starting));
            if (!p.Indeterminate) percent = (int)Math.Floor(p.Percent);
            if (ArenaText.Left(p) is { Text: not "" } left) detail = UiLocale.Format(left.Text, left.Args);
        }
        else if (state.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable && !Community.AccountMode && MyRankedRow() is { } mine)   // (the player's own tier and rating once they are on the board)
        {
            detail = (mine.Tier != "" ? mine.Tier : UiLocale.Text("Unranked")) + "  \u00B7  " + RankedBoard.RatingShown(mine);
            if (line == "") (line, detail) = (detail, "");
        }
        var items = RankedButtons().Select((b, i) => new PlayItem(i == 0 ? RankedMain : b.Id, b.Label, state.Kind == ArenaStateKind.Starting && b.Id == "arena:cancel" ? "Go back without starting the game." : RankedHelp(b.Id), i == 0 && b.Primary, b.On, b.Id)).ToList();
        if (state.Kind is ArenaStateKind.Installing or ArenaStateKind.Starting)
        {   // (how far the job is, its choices, and what it does now)
            items = [new("", percent >= 0 ? percent + "%" : state.Kind == ArenaStateKind.Starting ? "Starting" : "Installing", "", true), .. items, new("", detail == "" ? line : line + "\n" + detail, "")];
            line = detail = "";
        }
        else if (items.Count == 0) items = [new("", state.Kind switch { ArenaStateKind.Checking => "Checking\u2026", ArenaStateKind.Playing => "Playing", _ => "SSBU Arena" }, "", true)];
        _rankedJob = state.Kind is ArenaStateKind.Installing or ArenaStateKind.Starting;
        if (state.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable && !Arena.PlayBusy)
        {
            if (Community.HasApp) items.Add(new("play:arena:board", "Leaderboard", "See who is on top."));
            items.Add(new("play:arena:settings", "Settings", "Change, update or remove SSBU Arena."));
        }
        _rankedSays = line != "";
        _rankedHome = !_rankedJob && state.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable or ArenaStateKind.Playing or ArenaStateKind.Error && state.InstallDir != null;
        return new("arena", "Ranked", "Play ranked 1v1 in SSBU Arena.", line, [.. items], detail, percent);
    }

    // the line in the help bar about a choice of the menu
    static string RankedHelp(string id) => id switch
    {
        "arena:play" => "Start SSBU Arena and find a ranked match.",
        "arena:offline" => "Start SSBU Arena without going online.",
        "arena:signin" => "Sign in to play online.",
        "arena:install" => "Download and install SSBU Arena.",
        "arena:shaders" => "Play opens when they are done.",
        "arena:update" => "Get the new version of SSBU Arena.",
        "arena:cancel" => "Stop. You can go on later.",
        "arena:retry" => "Try the same thing again.",
        "arena:folder" => "Choose where SSBU Arena is installed.",
        "arena:fix" => "Let SSBU Arena repair this.",
        "arena:setup" => "Link SSBU Arena to OpenSmash's game files again.",
        "arena:verify" => "Check OpenSmash's game files.",
        "arena:origmenu" => "Start SSBU Arena with the game's own menu.",
        "arena:settings" => "Open SSBU Arena's own settings window.",
        "arena:logs" => "Open SSBU Arena's help page.",
        "arena:logfolder" => "The folder with SSBU Arena's logs.",
        "arena:details" => "See what went wrong.",
        _ => "",
    };
}
