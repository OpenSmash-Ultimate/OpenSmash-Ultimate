// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena's protocol 2 from OpenSmash.Core (ArenaPlay.cs, ArenaSettings.cs), without the network or SSBU Arena:
// - lines of real runs of SSBU-Arena.exe built from SSBU Arena's protocol-2 branch (tests/core/arena: play_offline, play_online,
//   play_crash, settings, status_v2, action_delete_shaders, uninstall_dry_run; recorded 03/12/2026 through ArenaHandoff on a
//   copy of a test install, the folders replaced with D:\Games\SSBU Arena) read into the card's states and the settings model;
//   play_v1_contract.jsonl: the --play-ranked lines of the contract's 3.2 (0.2.80 prints them only with its window);
// - the tickets' renewal time, the pipe's lines, the arguments (never a ticket), mastery / avatar / crash report shapes;
// - the shared rows (only region, ping, crash reports);
// - ArenaHandoff with this program standing in for SSBU-Arena.exe: an online play (mastery, avatar, then the ticket on
//   the pipe, renewals, Starting, Playing, Ready), offline, not signed in, a crash report handed to the account, 56 retried once
//   with a fresh ticket, an error with its action, Cancel while starting, the settings get / set / shared sync, an action, the
//   uninstall's dry run, and an install of protocol 1 (--play-ranked with the bare ticket, settings: update first).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;
using OpenSmash.Core.Arena;

static class ArenaPlayChecks
{
    const string FakeVariable = "OPENSMASH_ARENA_FAKE", FakeStatus = "OPENSMASH_ARENA_FAKE_STATUS";
    const string OutDir = "OPENSMASH_ARENA_FAKE_OUT", PlayRec = "OPENSMASH_ARENA_FAKE_PLAY", Hold = "OPENSMASH_ARENA_FAKE_HOLD_MS",
                 HoldAfter = "OPENSMASH_ARENA_FAKE_HOLD_AFTER", NoPassOnce = "OPENSMASH_ARENA_FAKE_NOPASS_ONCE",
                 Hidden = "OPENSMASH_ARENA_FAKE_HIDDEN";      // (the hidden game that makes the shaders: silent, speaks, or away: silent and started from another folder)
    const string Away = "OPENSMASH_ARENA_FAKE_AWAY";
    public const string ShadersFile = "OPENSMASH_ARENA_FAKE_SHADERS";      // (a file with what --os-status says of them)
    static string GameName => OperatingSystem.IsWindows() ? "ssbu.exe" : "ssbu_native";
    static readonly Regex TicketShape = new Regex(@"[0-9a-fA-F-]{36}\|[^|\s]{1,64}\|\d+(\|\d+)?\.[0-9a-fA-F]{64}");

    static string Recordings => Path.Combine(AppContext.BaseDirectory, "arena");
    static List<ArenaLine> Read(string name) =>
        File.ReadAllLines(Path.Combine(Recordings, name)).Select(ArenaLine.Parse).Where(l => l != null).ToList();

    public static async Task Run(Action<bool, string> check)
    {
        Recorded(check);
        PlayStates(check);
        Tickets(check);
        AccountShapes(check);
        Settings(check);
        Shared(check);
        if (OperatingSystem.IsWindows()) await Processes(check, true);
        await Processes(check, false);   // (as on macOS and Linux: the folder's SSBU-Arena, which has no file version)
    }

    static readonly string[] V2Files = { "play_offline.jsonl", "play_online.jsonl", "play_crash.jsonl", "settings.jsonl", "status_v2.jsonl", "action_delete_shaders.jsonl", "uninstall_dry_run.jsonl" };

    static void Recorded(Action<bool, string> check)
    {
        foreach (string f in V2Files)
        {
            var raw = File.ReadAllLines(Path.Combine(Recordings, f)).Where(x => x.StartsWith("{")).ToList();
            check(raw.Count > 0 && !raw.Any(x => x.Contains("\\\\Users\\\\") || x.Contains("AppData") || x.Contains("RECOMP")), "arena v2 recordings: no personal folder in " + f);
            check(raw.All(x => ArenaLine.Parse(x) is ArenaLine l && l.Ev != null && x.All(c => c < 0x7f)), "arena v2 recordings: every line a protocol line, ASCII: " + f);
            check(f == "status_v2.jsonl" || raw.All(x => ArenaLine.Parse(x).V == 2), "arena v2 recordings: \"v\":2 (--os-status stays \"v\":1): " + f);
            check(!raw.Any(x => TicketShape.IsMatch(x)), "arena v2 recordings: no ticket in " + f);
        }
    }

    // ---- the play's lines into the card's states
    static ArenaState Ready() => ArenaCard.FromInstall(Read("status_v2.jsonl").Single(x => x.Ev == "status"), null, null, null);

    static (ArenaState End, List<ArenaState> Seen) Feed(ArenaState s, List<ArenaLine> lines)
    {
        var seen = new List<ArenaState>();
        foreach (var l in lines) { s = ArenaCard.ApplyPlay(s, l); seen.Add(s); }
        return (s, seen);
    }

    static void PlayStates(Action<bool, string> check)
    {
        var r = Ready();
        check(r.Kind == ArenaStateKind.Ready && r.Protocol == 2 && r.Has("play") && r.Has("settings-set") && r.Has("uninstall") && !r.Has("teleport")
              && r.SettingsRev != null && !r.GameRunning && !r.LauncherOpen, "arena v2 status: Ready, protocol 2, its commands (" + r + ")");
        // the shaders before Play; an SSBU Arena that does not say (older) is left as it was
        ArenaState With(string shaders, ArenaRelease latest = null, string archive = null)
        {
            var l = Read("status_v2.jsonl").Single(x => x.Ev == "status"); l.ShadersState = shaders;
            return ArenaCard.FromInstall(l, null, null, latest, true, archive);
        }
        string[] Ids(ArenaState s) => ArenaText.Buttons(s, new ArenaButtonInputs()).Where(b => b.On).Select(b => b.Id).ToArray();
        check(!r.NeedsShaders && Ids(r).SequenceEqual(new[] { "arena:play", "arena:offline" }) && Ids(With("ready")).SequenceEqual(Ids(r)) && Ids(With("not_supported")).SequenceEqual(Ids(r)),
              "arena shaders: ready, not supported or not said: Play");
        check(With("needed").NeedsShaders && Ids(With("needed")).SequenceEqual(new[] { "arena:shaders" }) && Ids(With("failed")).SequenceEqual(new[] { "arena:play", "arena:offline", "arena:shaders" })
              && ArenaText.Shaders(With("failed")) != "" && ArenaText.Shaders(With("ready")) == "", "arena shaders: needed: no Play; failed: Play, and it is said");
        check(ArenaText.Left(new ArenaProgress { EtaSeconds = 59 }).Text == "less than a minute left" && ArenaText.Left(new ArenaProgress { EtaSeconds = 61 }).Args[0] is 2
              && ArenaText.Left(new ArenaProgress()).Text == "", "arena shaders: the time left in words");
        // (macOS, Linux) another archive under the same version number is an update
        string one = new string('a', 64), two = new string('b', 64);
        ArenaRelease Same(string sha) => new ArenaRelease { Version = r.Version, SumsSha256 = sha };
        check(With("ready", Same(one), one).Kind == ArenaStateKind.Ready && With("ready", Same(two), one) is { Kind: ArenaStateKind.UpdateAvailable, GameBehind: true }
              && With("ready", Same(two)).Kind == ArenaStateKind.Ready, "arena release: the same version, another archive: an update; not known which: none");
        check(!ArenaCard.FromInstall(Read("status.jsonl").Single(x => x.Ev == "status"), null, null, null).Has("play"), "arena v1 status: no play command");

        var off = Read("play_offline.jsonl");
        var (end, seen) = Feed(ArenaCard.BeginPlay(r, "play", false), off);
        check(seen.Any(x => x.Kind == ArenaStateKind.Starting && x.Progress?.Phase == "check") && seen.Any(x => x.Kind == ArenaStateKind.Starting && x.Progress?.Phase == "launch"),
              "arena play offline: Starting through its phases");
        var playing = seen.FirstOrDefault(x => x.Kind == ArenaStateKind.Playing);
        check(playing != null && playing.Play.GamePid > 0 && !playing.Play.Online && playing.Progress == null, "arena play offline: game_started: Playing, the game's pid");
        check(seen.Any(x => x.Kind == ArenaStateKind.Playing && x.Play.Exited), "arena play offline: game_exited: still Playing until the run's end");
        check(end.Kind == ArenaStateKind.Ready && end.Play.Result == "played" && end.Play.Exited && end.Play.Secs > 0
              && end.Play.Crash is { Kind: "exit", Send: true } && end.Play.ExitCode == -1,      // (the test ended the game: an abnormal exit is reported too)
              "arena play offline: done: Ready, played; the ended game's \"exit\" report (" + end + ")");
        check(off.Any(l => l.Phase == "shaders" && l.Percent > 0 && l.EtaSeconds > 0), "arena play offline: the shaders' preparation with percent and time left");
        check(off.Where(l => l.Ev == "progress").Any(l => l.Percent == null) && seen.Any(x => x.Progress?.Indeterminate == true), "arena play: a step without a percent: a moving bar");

        var on = Read("play_online.jsonl");
        (end, seen) = Feed(ArenaCard.BeginPlay(r, "play", true), on);
        check(seen.Any(x => x.Progress?.Phase == "ticket") && seen.Any(x => x.Kind == ArenaStateKind.Playing && x.Play.Online), "arena play online: the pass, then Playing online");
        check(end.Kind == ArenaStateKind.Ready && end.Play.Renewed >= 1 && end.Play.TicketExpires > 0, "arena play online: the pass renewed in the game (" + end.Play + ")");

        var cr = Read("play_crash.jsonl");
        (end, _) = Feed(ArenaCard.BeginPlay(r, "play", false), cr);
        var c = end.Play.Crash;
        check(c != null && c.Kind == "crash" && c.Send && c.Product == "arena" && c.Stamp != null && c.CrashFile.EndsWith("-crash.txt") && c.LogFile.EndsWith("-game.log")
              && c.Exception.StartsWith("===") && c.Version != null, "arena play: the crash report line (" + c + ")");
        check(ArenaCrashReport.From(ArenaLine.Parse("{\"v\":2,\"ev\":\"crash_report\",\"kind\":\"exit\",\"send\":false,\"why\":\"crash_reports off\"}")) is { Send: false, Kind: "exit", Product: "arena" },
              "arena play: crash reports off: nothing to send");

        // errors with their action
        ArenaState Err(string json) => ArenaCard.ApplyPlay(ArenaCard.BeginPlay(r, "play", true), ArenaLine.Parse(json));
        var e = Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":54,\"error\":\"game_code\",\"msg\":\"The game DLL was not built from the files of this version.\",\"action\":\"repair-code\"}");
        check(e.Kind == ArenaStateKind.Error && e.ErrorCode == 54 && e.Offer == ArenaOffer.RepairCode && e.ErrorAction == "repair-code" && e.Operation == "play" && e.Progress == null, "arena play: 54 game_code: Repair code (" + e + ")");
        e = Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":51,\"error\":\"game_files\",\"msg\":\"x\",\"action\":\"repair-files\",\"problems\":[\"missing: a\",\"changed: b\"]}");
        check(e.Offer == ArenaOffer.RepairFiles && e.Problems.Length == 2, "arena play: 51 game_files: Repair, the problems");
        e = Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":52,\"error\":\"codecs\",\"msg\":\"x\",\"action\":\"install-codecs\",\"missing\":[\"HEVC\"]}");
        check(e.Offer == ArenaOffer.InstallCodecs && e.Problems.Single() == "HEVC", "arena play: 52 codecs: Install codecs, the missing ones");
        check(Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":56,\"error\":\"no_pass\",\"msg\":\"x\",\"action\":\"ticket\"}").Offer == ArenaOffer.NewTicket
              && Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":55,\"error\":\"shared_data\",\"msg\":\"x\",\"action\":\"setup\"}").Offer == ArenaOffer.Setup
              && Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":50,\"error\":\"online_settings\",\"msg\":\"x\",\"action\":\"settings\"}").Offer == ArenaOffer.OpenSettings
              && Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":53,\"error\":\"arena_menu\",\"msg\":\"x\",\"action\":\"repair-files\"}").Offer == ArenaOffer.RepairFiles
              && Err("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":41,\"error\":\"launch_failed\",\"msg\":\"x\",\"action\":null,\"hint\":\"graphics\"}").Offer == ArenaOffer.Retry,
              "arena play: 56, 55, 50, 53, 41: what each offers");
        var ex = ArenaCard.ApplyPlay(playing, ArenaLine.Parse("{\"v\":2,\"ev\":\"play\",\"state\":\"game_exited\",\"exit_code\":1,\"hint\":\"graphics\",\"msg\":\"Update the graphics driver\"}"));
        check(ex.Play.Hint == "graphics" && ex.Play.HintMessage == "Update the graphics driver" && ex.Play.ExitCode == 1, "arena play: game_exited with the graphics hint");
        var adopted = ArenaCard.ApplyPlay(ArenaCard.BeginPlay(r, "play", true), ArenaLine.Parse("{\"v\":2,\"ev\":\"play\",\"state\":\"game_started\",\"online\":true,\"pid\":5,\"adopted\":true}"));
        check(adopted.Kind == ArenaStateKind.Playing && adopted.Play.Adopted, "arena play: a game already running followed (adopted)");
        var exp = ArenaCard.ApplyPlay(adopted, ArenaLine.Parse("{\"v\":2,\"ev\":\"info\",\"msg\":\"x\",\"expiring\":true}"));
        check(exp.Play.Expiring && ArenaCard.ApplyPlay(exp, ArenaLine.Parse("{\"v\":2,\"ev\":\"info\",\"msg\":\"online pass renewed\",\"renewed\":true,\"expires\":5}")).Play is { Expiring: false, Renewed: 1 },
              "arena play: expiring, then renewed");
        check(ArenaCard.ApplyPlay(adopted, ArenaLine.Parse("{\"v\":2,\"ev\":\"info\",\"msg\":\"just a line\"}")) == adopted, "arena play: an info line of nothing changes nothing");

        // protocol 1 (the contract's 3.2: SSBU Arena's window)
        var v1 = Read("play_v1_contract.jsonl");
        (end, seen) = Feed(ArenaCard.BeginPlay(r, "play-ranked", true), v1.Where(l => l.State != "forwarded" && l.State != "gave_up" && l.Ev != "error").ToList());
        check(seen.First().Kind == ArenaStateKind.Starting && seen.Any(x => x.Kind == ArenaStateKind.Playing) && end.Kind == ArenaStateKind.Ready && end.Play.Exited,
              "arena play v1: window, game, back to Ready when the game ended (the window stays)");
        check(ArenaCard.ApplyPlay(ArenaCard.BeginPlay(r, "play-ranked", true), v1.First(l => l.State == "forwarded")).Play.Forwarded, "arena play v1: forwarded to the open window");
    }

    // ---- tickets: when, and the pipe's lines
    static void Tickets(Action<bool, string> check)
    {
        long now = 1_800_000_000;
        string T(long exp, long issued = 0) => "a0230000-0000-0000-0000-0000000000c1|Test|" + exp + "|" + (issued == 0 ? now : issued) + "." + new string('a', 64);
        check(ArenaTickets.RenewIn(T(now + 4 * 3600), now) == TimeSpan.FromHours(1), "arena tickets: a 4-hour pass: renewed within the hour (at most an hour)");
        check(ArenaTickets.RenewIn(T(now + 1800), now) == TimeSpan.FromSeconds(900), "arena tickets: renewed at half of what is left");
        check(ArenaTickets.RenewIn(T(now + 40), now) == TimeSpan.FromSeconds(30), "arena tickets: at least 30 s");
        check(ArenaTickets.RenewIn(T(now - 5), now) == TimeSpan.FromSeconds(60) && ArenaTickets.RenewIn("not a ticket", now) == TimeSpan.FromSeconds(60), "arena tickets: expired or not one: in a minute");
        string t = T(now + 100);
        check(ArenaTickets.TicketLine(t, 1) == t, "arena pipe v1: the bare ticket");
        using (var d = JsonDocument.Parse(ArenaTickets.TicketLine(t, 2)))
            check(d.RootElement.GetProperty("cmd").GetString() == "ticket" && d.RootElement.GetProperty("t").GetString() == t, "arena pipe v2: {\"cmd\":\"ticket\",\"t\":...}");
        using (var d = JsonDocument.Parse(ArenaTickets.MasteryLine(new[] { "mario 1234", "pikachu 56" })))
            check(d.RootElement.GetProperty("cmd").GetString() == "mastery" && d.RootElement.GetProperty("lines").GetArrayLength() == 2, "arena pipe v2: the mastery command");
        using (var d = JsonDocument.Parse(ArenaTickets.AvatarLine("pikachu")))
            check(d.RootElement.GetProperty("cmd").GetString() == "avatar" && d.RootElement.GetProperty("name").GetString() == "pikachu", "arena pipe v2: the avatar command");
        check(ArenaTickets.TicketLine(t, 2).All(c => c != '\n') && ArenaTickets.MasteryLine(new[] { "a\nb" }).All(c => c != '\n'), "arena pipe: one line each");
        check(string.Join(" ", ArenaHandoff.PlayArgs(2, true, false, true)) == "--play --ticket-stdin"
              && string.Join(" ", ArenaHandoff.PlayArgs(2, false, false, true)) == "--play --ticket-stdin --offline"
              && string.Join(" ", ArenaHandoff.PlayArgs(2, false, true, false)) == "--play --offline --allow-original-menu"
              && string.Join(" ", ArenaHandoff.PlayArgs(1, true, false, true)) == "--play-ranked --ticket-stdin", "arena play: the arguments (never a ticket)");
    }

    // ---- what OpenSmash's account gives SSBU Arena
    static void AccountShapes(Action<bool, string> check)
    {
        var me = Mastery.ParseServiceMe("[{\"fighter\":\"mario\",\"points\":1200,\"veteran\":34,\"total\":1234,\"games\":9,\"wins\":5}," +
                                        "{\"fighter\":\"pikachu\",\"points\":56,\"veteran\":0,\"total\":56,\"games\":2,\"wins\":1}," +
                                        "{\"fighter\":\"a_very_long_fighter_key_x\",\"total\":5,\"games\":1}]");
        var ml = ArenaAccount.MasteryLines(me);
        check(ml.SequenceEqual(new[] { "mario 1234", "pikachu 56" }), "arena mastery: my_opensmash_mastery() as SSBU Arena's lines (a key over 23 dropped): " + string.Join(", ", ml));
        check(ArenaAccount.MasteryLines(null) == null, "arena mastery: no answer: nothing sent");
        check(ArenaAccount.ParseAvatar("[{\"avatar\":\"pikachu\"}]") == "pikachu" && ArenaAccount.ParseAvatar("[{\"avatar\":\"icon_12\"}]") == "icon_12"
              && ArenaAccount.ParseAvatar("[{\"avatar\":null}]") == null && ArenaAccount.ParseAvatar("[]") == null && ArenaAccount.ParseAvatar("[{\"avatar\":\"../x\"}]") == null
              && ArenaAccount.ParseAvatar("not json") == null, "arena avatar: profiles.avatar, only a fighter key or icon_<n>");
        var rep = ArenaCrashReport.From(Read("play_crash.jsonl").Single(l => l.Ev == "crash_report"));
        var (cp, lp) = ArenaAccount.StorageNames("a0230000-0000-0000-0000-0000000000c1", rep, true);
        check(cp == "r/a0230000-0000-0000-0000-0000000000c1/" + rep.Stamp + "-arena-crash.txt" && lp.EndsWith("-arena-game.log") && ArenaAccount.StorageNames("x", rep, false).Log == null,
              "arena crash report: the bucket's names (r/<own id>/...)");
        var args = ArenaAccount.CrashArgs(rep, cp, lp);
        check((string)args["p_product"] == "arena" && (string)args["p_version"] == rep.Version && (string)args["p_exception"] == rep.Exception && (string)args["p_crash_path"] == cp
              && (string)args["p_log_path"] == lp && args.ContainsKey("p_gpu") && args.ContainsKey("p_stack") && args.Count == 9, "arena crash report: crash_report_add's arguments, product arena");
    }

    // ---- the settings model
    static void Settings(Action<bool, string> check)
    {
        var raw = File.ReadAllLines(Path.Combine(Recordings, "settings.jsonl")).Where(x => x.StartsWith("{")).ToList();
        var s = ArenaSettings.Parse(raw.First(x => x.Contains("\"groups\"")));
        check(s != null && s.Ok && s.Rev != null && s.Groups.Select(g => g.Id).SequenceEqual(new[] { "online", "replays", "video", "audio", "controllers", "saves", "files", "more" }),
              "arena settings: the recorded --settings-get, its 8 groups in order");
        check(s.All.Count() >= 30 && s.All.All(i => i.Type != ArenaSettingType.Unknown) && s.All.Select(i => i.Id).Distinct().Count() == s.All.Count(), "arena settings: every row known, ids unique (" + s.All.Count() + ")");
        var d = s["input_delay"];
        check(d.Type == ArenaSettingType.Choice && d.Choices.Count == 6 && d.Choices[0].Value == "auto" && d.ValueText == "auto" && d.ValueLabel.StartsWith("Auto") && d.Applies == "next_start" && d.SharedWithOpenSmash == null && !d.ReadOnly,
              "arena settings: input delay, a choice (" + d + ")");
        check(s.All.Where(i => i.SharedWithOpenSmash != null).Select(i => i.Id).OrderBy(x => x).SequenceEqual(new[] { "crash_reports", "ping", "region" }), "arena settings: shared with OpenSmash: only region, ping, crash reports");
        check(s["ping"].Type == ArenaSettingType.Bool && s["ping"].Value is bool, "arena settings: ping, a bool");
        var vol = s["volume"];
        check(vol.Type == ArenaSettingType.Slider && vol.Min == 0 && vol.Max == 100 && vol.Value is double && vol.Unit != null, "arena settings: volume, a slider with its range");
        check(s["saves_folder"].Type == ArenaSettingType.Path && s["saves_folder"].ReadOnly && ((string)s["saves_folder"].Value).StartsWith("D:\\Games\\SSBU Arena"), "arena settings: the saves folder, read only");
        check(s["repair_files"].Type == ArenaSettingType.Action && s["repair_files"].Action == "repair-files" && s["controls"].Type == ArenaSettingType.Page && s["controls"].Page == "settings:controls",
              "arena settings: an action row and a page row");
        var later = ArenaSettings.Parse("{\"v\":2,\"ev\":\"settings\",\"ok\":true,\"rev\":\"x\",\"groups\":[{\"id\":\"g\",\"title\":\"G\",\"items\":[{\"id\":\"hologram\",\"type\":\"hologram\",\"value\":1},{\"id\":\"region\",\"type\":\"choice\",\"value\":\"eu\",\"choices\":[[\"eu\",\"Europe\"]],\"locked\":\"a server set by hand\"}]}]}");
        check(later["hologram"].Type == ArenaSettingType.Unknown && later["hologram"].ReadOnly && later["region"].ReadOnly && later["region"].Locked != null, "arena settings: a later type is not drawn; a locked region is read only");
        check(ArenaSettings.Parse("{\"v\":2,\"ev\":\"done\"}") == null && ArenaSettings.Parse("nope") == null, "arena settings: not a settings line");

        var set = ArenaSettingsResult.Parse(raw.First(x => x.Contains("\"applied\"") && x.Contains("rejected\":[{")));
        check(set.Ok && set.Applied.Contains("input_delay") && set.Changed.Contains("region") && set.Rejected.Single().Id == "fps" && set.Rejected.Single().Why == "not_a_bool"
              && set.Applies == "next_start" && set.Rev != null, "arena settings: the recorded --settings-set (" + set + ")");
        var busy = ArenaSettingsResult.Parse("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":3,\"error\":\"busy\",\"msg\":\"SSBU Arena's window is open\",\"action\":null}");
        check(!busy.Ok && busy.ErrorCode == 3 && busy.Offer == ArenaOffer.CloseArena, "arena settings: busy: close SSBU Arena's window first");
        var stages = ArenaSettingsResult.Parse("{\"v\":2,\"ev\":\"settings\",\"ok\":true,\"applied\":[\"stage_bg\"],\"changed\":[\"stage_bg\"],\"rejected\":[],\"applies\":\"next_start\",\"follow_up\":[\"make-stages\"],\"rev\":\"d\"}");
        check(stages.FollowUp.Single() == "make-stages", "arena settings: a follow-up action");
    }

    static void Shared(Action<bool, string> check)
    {
        check(ArenaShared.Rows.Length == 4 && ArenaShared.Rows.Select(r => r.OpenSmashKey).SequenceEqual(new[] { "region", "net_ping", "reports", "rooms_relay" }), "arena shared: only region, ping, crash reports, Always use the relay");
        check(ArenaShared.ToArena("region", "na-east") as string == "na-east" && ArenaShared.ToArena("region", "") as string == "auto" && ArenaShared.ToArena("region", "mars") == null
              && ArenaShared.ToArena("net_ping", "0") is false && ArenaShared.ToArena("net_ping", "1") is true && ArenaShared.ToArena("reports", "off") is false
              && ArenaShared.ToArena("reports", "on") is true && ArenaShared.ToArena("volume", "80") == null && ArenaShared.ToArena("window", "borderless") == null,
              "arena shared: OpenSmash's values as SSBU Arena's (window and volume are not shared)");
        check(ArenaShared.ToOpenSmash("ping", false) == "0" && ArenaShared.ToOpenSmash("crash_reports", true) == "on" && ArenaShared.ToOpenSmash("region", "sa") == "sa"
              && ArenaShared.ToOpenSmash("input_delay", "3") == null, "arena shared: SSBU Arena's values as OpenSmash's");
        var s = ArenaSettings.Parse(File.ReadAllLines(Path.Combine(Recordings, "settings.jsonl")).First(x => x.Contains("\"groups\"")));
        var p = ArenaShared.Pending(s, new Dictionary<string, string> { ["region"] = "eu", ["net_ping"] = "0", ["reports"] = "on", ["volume"] = "10" });
        check(p.Count == 2 && (string)p["region"] == "eu" && p["ping"] is false, "arena shared: what SSBU Arena needs to match OpenSmash: " + string.Join(", ", p.Select(kv => kv.Key + "=" + kv.Value)));
        check(ArenaShared.Pending(s, new Dictionary<string, string> { ["region"] = s["region"].ValueText, ["net_ping"] = "1", ["reports"] = "on" }).Count == 0, "arena shared: already the same: nothing");
        // (0.6.0) the input delay: Auto only; a fixed one saved before goes back to auto, with the shared rows or alone
        check(ArenaShared.IsFixed("input_delay") && !ArenaShared.IsFixed("volume") && ArenaShared.Fixed.Single() == ("input_delay", "auto"), "arena fixed: only the input delay, auto");
        var fixedDelay = ArenaSettings.Parse(File.ReadAllLines(Path.Combine(Recordings, "settings.jsonl")).First(x => x.Contains("\"groups\"")));
        fixedDelay["input_delay"].Value = "3";
        var pf = ArenaShared.Pending(fixedDelay, new Dictionary<string, string> { ["region"] = s["region"].ValueText, ["net_ping"] = "1", ["reports"] = "on" });
        check(pf.Count == 1 && (string)pf["input_delay"] == "auto", "arena fixed: a saved 3 frames goes back to auto: " + string.Join(", ", pf.Select(kv => kv.Key + "=" + kv.Value)));
        check(ArenaShared.Pending(fixedDelay, new Dictionary<string, string>()).Count == 1, "arena fixed: also with no OpenSmash values");
        var locked = ArenaSettings.Parse("{\"v\":2,\"ev\":\"settings\",\"ok\":true,\"groups\":[{\"id\":\"online\",\"items\":[{\"id\":\"region\",\"type\":\"choice\",\"value\":\"auto\",\"locked\":\"by hand\",\"shared_with_opensmash\":\"region\"}]}]}");
        check(ArenaShared.Pending(locked, new Dictionary<string, string> { ["region"] = "eu" }).Count == 0, "arena shared: a locked region is left alone");
        // Always use the relay: the first answer is sent whatever it is; after it, OpenSmash's relay is, and SSBU Arena's own is never taken away
        ArenaSettings Relay(string value, string asked) => ArenaSettings.Parse("{\"v\":2,\"ev\":\"settings\",\"ok\":true,\"groups\":[{\"id\":\"online\",\"items\":[{\"id\":\"rooms_relay\",\"type\":\"bool\",\"value\":" + value + asked + "}]}]}");
        Dictionary<string, object> Sent(ArenaSettings arena, string mine) => ArenaShared.Pending(arena, mine == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["rooms_relay"] = mine });
        const string no = ",\"asked\":false", yes = ",\"asked\":true";
        check(Sent(Relay("true", no), "on")["rooms_relay"] is true && Sent(Relay("true", no), "off")["rooms_relay"] is false, "arena rooms: the first answer is sent, also the relay it already has");
        check(Sent(Relay("true", no), null).Count == 0 && Sent(Relay("true", no), "").Count == 0, "arena rooms: nothing without an answer");
        check(Sent(Relay("false", yes), "on")["rooms_relay"] is true && Sent(Relay("true", yes), "off").Count == 0 && Sent(Relay("false", yes), "off").Count == 0 && Sent(Relay("true", yes), "on").Count == 0,
              "arena rooms: the relay goes over, the relay chosen in SSBU Arena stays");
        check(Relay("true", "")["rooms_relay"].Asked == null && s["rooms_relay"] == null && !p.ContainsKey("rooms_relay"), "arena rooms: an older SSBU Arena has no such row: nothing sent");
    }

    // ---- ArenaHandoff with this program in place of SSBU-Arena.exe

    /// <summary>this program as SSBU-Arena.exe for the protocol-2 commands (ArenaChecks.Fake calls it); null: not one of them</summary>
    public static int? Fake(string[] args, string recDir, Func<string, string> here)
    {
        string outDir = Environment.GetEnvironmentVariable(OutDir);
        void Note(string file, string text) { if (outDir != null) lock (FakeGate) File.AppendAllText(Path.Combine(outDir, file), text + "\n"); }
        IEnumerable<string> Rec(string name) => File.ReadAllLines(Path.IsPathRooted(name) ? name : Path.Combine(recDir, name)).Where(x => x.StartsWith("{")).Select(here);
        void Out(string line) { Console.WriteLine(line); Console.Out.Flush(); }
        int End(string last) => ArenaLine.Parse(last) is ArenaLine l && l.Ev == "error" ? l.Code ?? 70 : 0;
        // the shaders made by a hidden game that never closes by itself; true: it was ended from here, as one that did its work
        bool Prepared(string how)
        {
            const string line = "{\"v\":2,\"ev\":\"progress\",\"phase\":\"shaders\",\"title\":\"Compiling the shaders\",\"percent\":40}";
            Out(line);
            string exe = how == "away" ? Environment.GetEnvironmentVariable(Away) : Path.Combine(Path.GetDirectoryName(Environment.ProcessPath), GameName);
            using var game = Process.Start(new ProcessStartInfo(exe, "--arena-fake-child") { UseShellExecute = false, CreateNoWindow = true });
            Note("games.txt", game.Id.ToString());
            for (int i = 0; how == "speaks" && i < 40; i++) { Thread.Sleep(100); if (game.HasExited) return false; Out(line); }
            if (how == "speaks") game.Kill();
            game.WaitForExit();
            return how == "speaks";
        }
        string hidden = Environment.GetEnvironmentVariable(Hidden);
        if (args.Contains("--play") || args.Contains("--play-ranked"))
        {
            Note("args.txt", string.Join(" ", args));
            if (args.Contains("--ticket-stdin"))
                new Thread(() => { string l; while ((l = Console.In.ReadLine()) != null) Note("stdin.txt", l); }) { IsBackground = true }.Start();
            Thread.Sleep(200);      // (the first lines of the pipe)
            if (Environment.GetEnvironmentVariable(NoPassOnce) == "1" && outDir != null && !File.Exists(Path.Combine(outDir, "nopass.done")))
            {
                File.WriteAllText(Path.Combine(outDir, "nopass.done"), "");
                Out("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":56,\"error\":\"no_pass\",\"msg\":\"The online pass handed over is missing, expired or not a lobby ticket\",\"action\":\"ticket\"}");
                return 56;
            }
            if (!string.IsNullOrEmpty(hidden)) Prepared(hidden);      // (SSBU Arena goes on without them)
            int hold = int.TryParse(Environment.GetEnvironmentVariable(Hold), out int h) ? h : 0;
            string after = Environment.GetEnvironmentVariable(HoldAfter) ?? "game_started";
            string last = null;
            foreach (string line in Rec(Environment.GetEnvironmentVariable(PlayRec) ?? "play_offline.jsonl"))
            {
                Out(last = line);
                Thread.Sleep(line.Contains(after) ? hold : 5);
            }
            Thread.Sleep(300);      // (the last renewals still go to a living process)
            return End(last);
        }
        if (args.Contains("--settings-get")) { Out(Rec("settings.jsonl").First(x => x.Contains("\"groups\""))); return 0; }
        if (args.Contains("--settings-set"))
        {
            Note("settings_set.txt", Console.In.ReadToEnd().Trim());
            Out(Rec("settings.jsonl").First(x => x.Contains("\"applied\"") && x.Contains("rejected\":[{")));
            return 0;
        }
        if (args.Contains("--action") || args.Contains("--uninstall"))
        {
            Note("args.txt", string.Join(" ", args));
            string last = null;
            if (args.Contains(ArenaCard.PrepareShaders) && !string.IsNullOrEmpty(hidden) && !Prepared(hidden) && !Prepared(hidden))
            {
                File.WriteAllText(Environment.GetEnvironmentVariable(ShadersFile), "failed");
                Out(last = "{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":41,\"error\":\"launch_failed\",\"msg\":\"The shader preparation failed twice\"}");
                return End(last);
            }
            foreach (string line in Rec(args.Contains("--action") ? "action_delete_shaders.jsonl" : "uninstall_dry_run.jsonl")) { Out(last = line); Thread.Sleep(5); }
            return End(last);
        }
        return null;
    }
    static readonly object FakeGate = new object();

    sealed class FakeAccount : IArenaAccount
    {
        public bool SignedIn { get; set; } = true;
        public readonly List<string> Tickets = new();
        public int Uploads;
        public ArenaCrashReport Uploaded;
        public Task<string> NewTicketAsync(CancellationToken cancel)
        {
            lock (Tickets)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string p = "a0230000-0000-0000-0000-0000000000c1|Test|" + (now + 7200 + Tickets.Count) + "|" + (now - 5);
                string t = p + "." + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(p))).ToLowerInvariant();
                Tickets.Add(t);
                return Task.FromResult(t);
            }
        }
        public Task<IReadOnlyList<string>> MasteryLinesAsync(CancellationToken cancel) => Task.FromResult<IReadOnlyList<string>>(new[] { "mario 1234", "pikachu 56" });
        public Task<string> AvatarAsync(CancellationToken cancel) => Task.FromResult("pikachu");
        public Task<bool> UploadCrashAsync(ArenaCrashReport r, Action<string> log, CancellationToken cancel) { Uploads++; Uploaded = r; return Task.FromResult(true); }
    }

    static async Task<bool> Until(Func<bool> ok, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (ok()) return true; await Task.Delay(50); }
        return ok();
    }

    static async Task Processes(Action<bool, string> checkAs, bool windows)
    {
        void check(bool ok, string what) => checkAs(ok, windows ? what : "macOS and Linux: " + what);
        string dir = Path.Combine(Path.GetTempPath(), "os-core-arena-play-" + Guid.NewGuid().ToString("N"));
        string os = Path.Combine(dir, "OpenSmash Ultimate"), fake = Path.Combine(dir, "SSBU Arena"), cache = Path.Combine(dir, "cache"), ip = Path.Combine(dir, "install_path.txt"), outDir = Path.Combine(dir, "out");
        try
        {
            Directory.CreateDirectory(os);
            Directory.CreateDirectory(fake);
            Directory.CreateDirectory(outDir);
            foreach (string f in Directory.GetFiles(AppContext.BaseDirectory))
                File.Copy(f, Path.Combine(fake, Path.GetFileName(f) == Path.GetFileName(Environment.ProcessPath) ? ArenaChecks.FakeName : Path.GetFileName(f)));
            if (!windows && OperatingSystem.IsWindows()) File.Copy(Environment.ProcessPath, Path.Combine(fake, "SSBU-Arena"));   // (its name on macOS and Linux)
            Directory.CreateDirectory(Path.Combine(fake, "arena"));
            foreach (string f in Directory.GetFiles(Recordings)) File.Copy(f, Path.Combine(fake, "arena", Path.GetFileName(f)));
            File.WriteAllText(ip, fake + "\r\n");
            var env = new Dictionary<string, string>
            {
                [FakeVariable] = Path.Combine(fake, "arena", "setup.jsonl"), [FakeStatus] = "v2", [OutDir] = outDir,
                [PlayRec] = "play_online.jsonl", [Hold] = "1500",
            };
            var opt = new ArenaOptions { CacheDir = cache, InstallPathFile = ip, Windows = windows, Here = true, Environment = env, RenewEvery = TimeSpan.FromMilliseconds(200) };
            string[] Lines(string f) => File.Exists(Path.Combine(outDir, f)) ? File.ReadAllLines(Path.Combine(outDir, f)) : new string[0];
            string Only(string f) { var l = Lines(f); return l.Length == 1 ? l[0] : "(" + l.Length + " lines)"; }     // (a red check, not the end of the whole run)
            void Clear() { foreach (string f in Directory.GetFiles(outDir)) File.Delete(f); }
            var logs = new List<string>();

            var a = new ArenaHandoff(os, opt) { Log = s => { lock (logs) logs.Add(s); } };
            var seen = new List<ArenaState>();
            a.StateChanged += (_, s) => { lock (seen) seen.Add(s); };
            var s0 = await a.RefreshAsync(checkRelease: false);
            check(s0.Kind == ArenaStateKind.Ready && s0.Protocol == 2 && s0.Has("play"), "arena play run: a protocol-2 install, Ready (" + s0 + ")");
            check(File.Exists(s0.Exe) && (OperatingSystem.IsWindows() || Path.GetFileName(s0.Exe) == "SSBU-Arena"), "arena play run: the program PLAY starts is there (" + s0.Exe + ")");

            // online: mastery, avatar, the ticket on the pipe, then renewals
            var acct = new FakeAccount();
            var end = await a.PlayAsync(acct);
            var pipe = Lines("stdin.txt");
            check(end.Kind == ArenaStateKind.Ready && end.Play.Result == "played" && end.Play.Online && end.Operation == "play", "arena play run: online, to the end: Ready (" + end + ")");
            check(seen.Any(x => x.Kind == ArenaStateKind.Starting) && seen.Any(x => x.Kind == ArenaStateKind.Playing && x.Play.GamePid > 0), "arena play run: Starting, then Playing");
            check(Only("args.txt") == "--play --ticket-stdin", "arena play run: --play --ticket-stdin, no ticket on the command line");
            check(pipe.Length >= 3 && pipe[0].Contains("\"mastery\"") && pipe[0].Contains("mario 1234") && pipe[1] == ArenaTickets.AvatarLine("pikachu")
                  && pipe[2] == ArenaTickets.TicketLine(acct.Tickets[0], 2), "arena play run: the pipe: mastery, avatar, then the ticket");
            check(end.Play.TicketsSent >= 2 && pipe.Length >= 5 && pipe.Length <= 3 + end.Play.TicketsSent      // (the last one may reach a process that is ending)
                  && pipe.Skip(3).SequenceEqual(acct.Tickets.Skip(1).Take(pipe.Length - 3).Select(t => ArenaTickets.TicketLine(t, 2))),
                  "arena play run: renewed on the pipe while it ran (" + end.Play.TicketsSent + " sent, " + (pipe.Length - 3) + " read)");
            check(acct.Tickets.Distinct().Count() == acct.Tickets.Count, "arena play run: a new ticket every time");
            check(!logs.Any(l => acct.Tickets.Any(t => l.Contains(t) || l.Contains(t.Substring(t.LastIndexOf('.') + 1)))) && logs.Any(l => l.Contains("renewed on the pipe")), "arena play run: no ticket in the log");
            check(!a.Busy && !a.PlayBusy, "arena play run: nothing running after it");

            // offline, signed in: only the avatar on the pipe, no ticket asked
            Clear(); env[PlayRec] = "play_offline.jsonl"; env[Hold] = "0";
            int asked = acct.Tickets.Count;
            end = await a.PlayAsync(acct, new ArenaPlayOptions { Offline = true });
            check(end.Kind == ArenaStateKind.Ready && !end.Play.Online && Only("args.txt") == "--play --ticket-stdin --offline" && Lines("stdin.txt").SequenceEqual(new[] { ArenaTickets.AvatarLine("pikachu") })
                  && acct.Tickets.Count == asked, "arena play run: offline: the avatar only (SSBU Arena takes mastery only online), no ticket");
            // not signed in: offline without a pipe; online refused before anything starts
            Clear(); acct.SignedIn = false;
            end = await a.PlayAsync(acct, new ArenaPlayOptions { Offline = true });
            check(end.Kind == ArenaStateKind.Ready && Only("args.txt") == "--play --offline" && Lines("stdin.txt").Length == 0, "arena play run: offline, not signed in: no pipe");
            Clear();
            end = await a.PlayAsync(acct);
            check(end.Kind == ArenaStateKind.Error && end.Offer == ArenaOffer.SignIn && end.ErrorCode == 56 && Lines("args.txt").Length == 0, "arena play run: online, not signed in: Sign in (nothing started)");
            acct.SignedIn = true;

            // a crash: the report handed to the account
            Clear(); env[PlayRec] = "play_crash.jsonl"; int up0 = acct.Uploads;     // (the offline recording has an "exit" report: the test ended the game)
            end = await a.PlayAsync(acct, new ArenaPlayOptions { Offline = true });
            check(end.Kind == ArenaStateKind.Ready && acct.Uploads == up0 + 1 && acct.Uploaded.Kind == "crash" && end.Play.CrashSent == true, "arena play run: the crash report uploaded with OpenSmash's account (" + end.Play + ")");
            Clear();
            end = await a.PlayAsync(acct, new ArenaPlayOptions { Offline = true, UploadCrash = false });
            check(acct.Uploads == up0 + 1 && end.Play.Crash != null && end.Play.CrashSent == null, "arena play run: upload off: not uploaded");

            // 56 on the first try: once more with a fresh ticket
            Clear(); env[PlayRec] = "play_online.jsonl"; env[Hold] = "0"; env[NoPassOnce] = "1";
            asked = acct.Tickets.Count;
            end = await a.PlayAsync(acct);
            check(end.Kind == ArenaStateKind.Ready && Lines("args.txt").Length == 2 && acct.Tickets.Count - asked >= 2, "arena play run: 56 no_pass: retried once with a fresh ticket (" + end + ")");
            env.Remove(NoPassOnce);

            // an error with its action
            Clear();
            string errRec = Path.Combine(dir, "play_error.jsonl");
            File.WriteAllLines(errRec, Read("play_offline.jsonl").Take(2).Select(l => l.Raw)
                .Append("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":54,\"error\":\"game_code\",\"msg\":\"The game DLL was not built from the files of this version.\",\"action\":\"repair-code\"}"));
            env[PlayRec] = errRec;
            end = await a.PlayAsync(acct);
            check(end.Kind == ArenaStateKind.Error && end.ErrorCode == 54 && end.Offer == ArenaOffer.RepairCode && end.ErrorAction == "repair-code" && !a.Busy, "arena play run: 54: Error, Repair code (" + end + ")");

            // Cancel while starting
            Clear(); env[PlayRec] = "play_offline.jsonl"; env[Hold] = "20000"; env[HoldAfter] = "\"phase\":\"check\"";
            var t = a.PlayAsync(acct, new ArenaPlayOptions { Offline = true });
            check(await Until(() => a.State.Kind == ArenaStateKind.Starting && a.State.Progress?.Phase == "check"), "arena play run: starting");
            check(a.PlayAsync(acct) == t && a.InstallAsync().Result.Kind == ArenaStateKind.Starting, "arena play run: Play again is the same run; no setup meanwhile");
            a.Cancel();
            var sw = Stopwatch.StartNew();
            end = await t;
            check(end.Cancelled && end.Kind == ArenaStateKind.Ready && sw.ElapsedMilliseconds < 10000 && !a.Busy, "arena play run: Cancel while starting (" + end + ")");
            env.Remove(HoldAfter); env[Hold] = "0";

            // the settings
            Clear();
            var gs = await a.GetSettingsAsync();
            check(gs.Ok && gs["input_delay"] != null && gs.Groups.Count == 8, "arena settings run: --settings-get");
            var r = await a.SetSettingsAsync(new Dictionary<string, object> { ["input_delay"] = "3", ["ping"] = false, ["deadzone"] = 15 });
            check(r.Ok && Only("settings_set.txt") == "{\"input_delay\":\"3\",\"ping\":false,\"deadzone\":15}" && a.State.SettingsRev == r.Rev, "arena settings run: --settings-set, the values on standard input (" + r + ")");
            Clear();
            var sync = await a.SyncSharedAsync(new Dictionary<string, string> { ["region"] = "sa", ["net_ping"] = "1", ["reports"] = "on" });
            check(sync.Ok && Only("settings_set.txt") == "{\"region\":\"sa\"}", "arena settings run: the shared rows synced (only what differs)");
            Clear();
            // (the decision of 03/12/2026) whatever OpenSmash has, only region, ping and crash reports are ever written
            var all = new Dictionary<string, string> { ["region"] = "sa", ["net_ping"] = "0", ["reports"] = "off", ["window"] = "fullscreen", ["window_size"] = "2560x1440", ["aspect"] = "21:9", ["overlay"] = "1", ["volume"] = "10", ["keyboard_player"] = "0", ["complete_save"] = "off" };
            await a.SyncSharedAsync(all);
            check(Only("settings_set.txt") == "{\"region\":\"sa\",\"ping\":false,\"crash_reports\":false}", "arena settings run: only the three shared rows written: " + string.Join(" / ", Lines("settings_set.txt")));
            Clear();
            foreach (var kv in all.Skip(3)) check((await a.SetSharedAsync(kv.Key, kv.Value)).ErrorCode == 2, "arena settings run: " + kv.Key + " is not SSBU Arena's to get");
            check(Lines("settings_set.txt").Length == 0, "arena settings run: and nothing was run for them");
            Clear();
            var none = await a.SyncSharedAsync(new Dictionary<string, string> { ["region"] = gs["region"].ValueText, ["net_ping"] = "1", ["reports"] = "on" }, gs);
            check(none.Nothing && Lines("settings_set.txt").Length == 0, "arena settings run: the same values: nothing run");
            check((await a.SetSharedAsync("volume", "3")).ErrorCode == 2 && (await a.SetSettingsAsync(new Dictionary<string, object>())).Nothing, "arena settings run: not a shared key, nothing to set");

            // an action and the uninstall's dry run (as a setup: Installing, then the install looked at again)
            Clear(); seen.Clear();
            end = await a.RunActionAsync("delete-shaders");
            check(end.Kind == ArenaStateKind.Ready && end.Result == "deleted" && seen.Any(x => x.Kind == ArenaStateKind.Installing && x.Operation == "action:delete-shaders")
                  && Only("args.txt").StartsWith("--action delete-shaders --status-file "), "arena action run: delete-shaders (" + end + ")");
            check((await a.RunActionAsync("x; rm")).ErrorCode == 2, "arena action run: not an action name: refused");
            Clear();
            end = await a.UninstallAsync(keepSaves: true, dryRun: true);
            check(end.Kind == ArenaStateKind.Ready && end.Result == "dry_run" && Only("args.txt").StartsWith("--uninstall --keep-saves --dry-run --status-file "), "arena uninstall run: the dry run (" + end + ")");

            // the shaders' preparation: one that speaks is left alone; a hidden game that says nothing any more is ended, and Play is offered
            File.Copy(Environment.ProcessPath, Path.Combine(fake, GameName));
            string shaders = Path.Combine(dir, "shaders.txt");
            env[Away] = Environment.ProcessPath; env[ShadersFile] = shaders; env[PlayRec] = "play_offline.jsonl";
            var watched = new ArenaOptions { CacheDir = cache, InstallPathFile = ip, Windows = windows, Here = true, Environment = env, ShadersQuiet = TimeSpan.FromSeconds(2), ShadersQuietAgain = TimeSpan.FromSeconds(1) };
            async Task<ArenaState> Prepare(string how)
            {
                Clear(); env[Hidden] = how; File.WriteAllText(shaders, "needed");
                var c = new ArenaHandoff(os, watched) { Log = s => { lock (logs) logs.Add(s); } };
                check((await c.RefreshAsync(checkRelease: false)).NeedsShaders, "arena shaders run: needed (" + how + ")");
                var clock = Stopwatch.StartNew();
                var e = await c.RunActionAsync(ArenaCard.PrepareShaders);
                check(clock.ElapsedMilliseconds < 60000 && !c.Busy, "arena shaders run: it ended (" + how + ", " + clock.ElapsedMilliseconds + " ms)");
                return e;
            }
            // (the games themselves, not only the program that started them)
            async Task<bool> Ended(int games) { var ids = Lines("games.txt").Select(int.Parse).ToArray(); return ids.Length == games && await Until(() => ids.All(ArenaChecks.Gone), 5000); }
            bool Plays(ArenaState s) => s.Kind == ArenaStateKind.Ready && s.Shaders == "failed" && ArenaText.Buttons(s, new ArenaButtonInputs()).Any(x => x.Id == "arena:play" && x.On);
            end = await Prepare("speaks");
            check(end.Kind == ArenaStateKind.Ready && end.Result == "deleted" && await Ended(1), "arena shaders run: one that speaks is left alone, however long it takes (" + end + ")");
            end = await Prepare("silent");
            check(Plays(end) && await Ended(2), "arena shaders run: silent twice: the hidden games ended, Play is offered (" + end + ")");
            end = await Prepare("away");
            check(Plays(end) && await Ended(1), "arena shaders run: silent, and its game is not found in the install: SSBU Arena is ended with all it started, Play is offered (" + end + ")");
            Clear(); env[Hidden] = "silent";
            end = await new ArenaHandoff(os, watched).PlayAsync(acct, new ArenaPlayOptions { Offline = true });
            check(end.Kind == ArenaStateKind.Ready && end.Play.Result == "played" && await Ended(1), "arena shaders run: silent in a start: ended, and the game starts (" + end + ")");
            env.Remove(Hidden); env.Remove(ShadersFile); env.Remove(Away);

            // protocol 1 (0.2.80): --play-ranked with the bare ticket; settings only in SSBU Arena's window
            Clear(); env[FakeStatus] = "ready"; env[PlayRec] = Path.Combine(fake, "arena", "play_v1_contract.jsonl");
            var b = new ArenaHandoff(os, opt);
            var s1 = await b.RefreshAsync(checkRelease: false);
            var g1 = await b.GetSettingsAsync();
            check(s1.Protocol == 1 && g1.NeedsUpdate && !g1.Ok && (await b.SetSettingsAsync(new Dictionary<string, object> { ["ping"] = true })).ErrorCode == 2, "arena v1 run: settings: update first");
            int before = acct.Tickets.Count;
            end = await b.PlayAsync(acct);
            check(Only("args.txt") == "--play-ranked --ticket-stdin" && Lines("stdin.txt").FirstOrDefault() == acct.Tickets[before] && end.Play.Mode == "play-ranked",
                  "arena v1 run: --play-ranked --ticket-stdin, the bare ticket (no mastery, no avatar) (" + end + ")");
        }
        finally
        {
            for (int i = 0; i < 20; i++) { try { Directory.Delete(dir, true); break; } catch { Thread.Sleep(250); } }
        }
    }
}
