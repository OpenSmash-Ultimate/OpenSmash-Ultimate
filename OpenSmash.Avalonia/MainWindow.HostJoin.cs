using Avalonia.Input.Platform;
using OpenSmash.Core;
namespace OpenSmash;

// The Play cards' PRIVATE ROOM (as OpenSmash.Launcher/LauncherForm.HostJoin.cs; only the Windows launcher's is tested by
// hand): the game started once, without mods (VANILLA) or with the enabled ones (MODDED), hosting a room or joining one by
// its code. The menu that asks which is Visuals/PlayRoom.cs.
public sealed partial class MainWindow
{
    IReadOnlyDictionary<string, string>? WithPrivatePlay(IReadOnlyDictionary<string, string>? ticket)
    {
        if (_backgroundActions && _project != null && OpenSmash.Core.BetaReport.GameEnvironment(_project.Root) is { } beta)
        {   // (a pre-release: fight by fight; MainWindow.BetaData.cs)
            if (ticket != null) foreach (var entry in ticket) beta[entry.Key] = entry.Value;
            ticket = beta;
        }
        if (Surface.PrivatePlay == null) return ticket;
        var all = new Dictionary<string, string>(Surface.PrivatePlay);
        if (ticket != null) foreach (var entry in ticket) all[entry.Key] = entry.Value;
        return all;
    }

    // The last code joined and the router warning's "Don't warn again": launcher.ini, where the Windows launcher keeps them, else the
    // files of their own this launcher wrote before.
    internal static string JoinedCode(Project p)
    {
        try
        {
            if (IniFile.Value(p.ConfigFile("launcher.ini"), "opensmash", "join_code") is { Length: > 0 } code) return code;
            string file = p.ConfigFile("join_code.txt"); return File.Exists(file) ? File.ReadAllText(file) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }
    static bool RouterWarningOff(Project p)
    {
        try { if (string.Equals(IniFile.Value(p.ConfigFile("launcher.ini"), "opensmash", "upnp_warn"), "off", StringComparison.OrdinalIgnoreCase)) return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return File.Exists(p.ConfigFile("upnp_warn_off.txt"));
    }

    // The game copies its room's code on Windows only (runtime/gpu_display.c display_clipboard_copy): elsewhere this launcher does,
    // hidden behind it, as soon as the game has written the code down.
    async Task CopyRoomCode(string file, CancellationToken over)
    {
        try
        {
            string old = File.Exists(file) ? File.ReadAllText(file) : "";   // (one that could not be deleted)
            while (true)
            {
                await Task.Delay(500, over);
                string text = File.Exists(file) ? File.ReadAllText(file) : "";
                if (text == old || OpenSmash.Core.PrivatePlay.FindCode(text) is not { } code) continue;
                if (Clipboard is { } clipboard) await clipboard.SetTextAsync(code);
                return;
            }
        }
        catch (Exception) { }   // (the game is over, or the clipboard will not take it: the code is in the file, as the game says)
    }

    // The official lobby takes signed-in players only: said before the game starts.
    async Task<bool> SignedInForLobby()
    {
        if (!AccountMode || _account is { } a && (a.SignedIn || a.HasSession)) return true;   // (no accounts here: the game says what is missing)
        if (await Surface.RoomWarn("Sign in to play online.", "The online lobby needs your OpenSmash account.", "Sign in", main: true) == "yes") await CommunityAction("community:signin");
        return _account is { SignedIn: true };
    }

    async Task StartRoom(bool host, FriendRoom? friends = null)
    {
        var p = RequireProject();
        if (Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning || Surface.HasPrompt || ArenaInTheWay()) return;
        if (GameMissing(p)) return;   // (MainWindow.Play.cs)
        string way = friends != null ? Surface.FriendsPanel : Surface.RoomPanel, code = friends?.Code ?? (host ? "" : Surface.RoomCode);   // ("vanilla", "mods" or "hdr"; a host's code: only of a room in the official lobby)
        void Keep(string key, string value) { try { Directory.CreateDirectory(Path.GetDirectoryName(p.ConfigFile("launcher.ini"))!); IniFile.Set(p.ConfigFile("launcher.ini"), "opensmash", key, value); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        var asked = Surface.RoomAsk(host ? "Checking your router" : "Looking for the host");
        try
        {
            if (friends != null)
            {
                if (!OpenSmash.Core.PrivatePlay.IsLobbyRoom(code) || !await SignedInForLobby()) return;
            }
            else if (host)
            {
                var router = RouterWarningOff(p) ? OpenSmash.Core.PrivatePlay.RouterAnswer.Opens : await Task.Run(OpenSmash.Core.PrivatePlay.AskRouter);
                if (!Surface.RoomAsked(asked)) return;   // (the menu was left meanwhile)
                if (router != OpenSmash.Core.PrivatePlay.RouterAnswer.Opens)
                {
                    string answer = await Surface.RouterWarn(router == OpenSmash.Core.PrivatePlay.RouterAnswer.BehindAnother);
                    if (answer == "no") return;
                    if (answer == "mid") Keep("upnp_warn", "off");
                    if (answer == "yes")
                    {   // (the way that needs no router: a room in the official lobby, for this start only; friends type its code in Join)
                        code = OpenSmash.Core.PrivatePlay.NewLobbyRoom(OpenSmash.Core.ServerRegion.Current(p.Root));
                        if (!await SignedInForLobby()) return;
                        Surface.RoomAskAgain(asked);
                    }
                }
            }
            else if (OpenSmash.Core.PrivatePlay.IsLobbyRoom(code))
            {
                if (!await SignedInForLobby()) return;
                while (true)
                {
                    string ticket = await AccountTicket(p.Root) ?? LobbyBoard.StoredTicket(p.Root) ?? "";
                    var answer = await OpenSmash.Core.PrivatePlay.AskLobbyRoomAsync(code, ticket, p.Root);
                    if (!Surface.RoomAsked(asked)) return;
                    if (answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.Found) break;
                    if (answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.Unauthorized)
                    {
                        if (await Surface.RoomWarn("Sign in to play online.", "The online lobby needs your OpenSmash account.", "Sign in", main: true) == "yes")
                            await CommunityAction("community:signin");
                        return;
                    }
                    string next = answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.NoNetwork
                        ? await Surface.RoomWarn("No internet connection", "Check your internet connection, then try again.", "Try again", main: true)
                        : answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.Empty
                            ? await Surface.RoomWarn("The host does not answer", "The host's game has to be running. If it is, ask for a new code.", "Try again", main: true)
                            : await Surface.RoomWarn("The host does not answer", "Check your internet connection, then try again.", "Try again", "Join anyway", main: true);
                    if (next == "no") return;
                    if (next == "mid") break;
                    Surface.RoomAskAgain(asked);
                }
                Keep("join_code", code);
            }
            else
            {
                while (true)
                {
                    var answer = await OpenSmash.Core.PrivatePlay.AskHostAsync(code);
                    if (!Surface.RoomAsked(asked)) return;
                    if (answer == OpenSmash.Core.PrivatePlay.HostAnswer.Yes) break;
                    // (a code made for the host's own network holds an address that means nothing outside it)
                    bool near = OpenSmash.Core.PrivatePlay.ReadRoomCode(code, out var address, out _) && !System.Net.IPAddress.IsLoopback(address) && !OpenSmash.Core.PrivatePlay.Reachable(address.ToString());
                    string next = answer == OpenSmash.Core.PrivatePlay.HostAnswer.NoNetwork
                        ? await Surface.RoomWarn("No internet connection", "Check your internet connection, then try again.", "Try again", main: true)
                        : await Surface.RoomWarn("The host does not answer", near ? "This code only works on the host's own network, and only while their game is running." : "The host's game has to be running. If it is, ask for a new code.", "Try again", "Join anyway", main: true);
                    if (next == "no") return;
                    if (next == "mid") break;
                    Surface.RoomAskAgain(asked);
                }
                Keep("join_code", code);   // (only a code that led somewhere)
            }
            while ((_checkingChanges || Surface.HasPrompt) && !_closed && Surface.RoomAsked(asked)) await Task.Delay(100);   // (Play would return unseen during the start-up check of the mods folder, or under its prompts)
            if (_closed || !Surface.RoomAsked(asked)) return;
        }
        finally { Surface.RoomAskEnd(asked); }
        using var hosted = new CancellationTokenSource();
        try
        {
            Surface.HdrLaunch = way == "hdr";   // (MainWindow.Hdr.cs)
            Surface.PrivatePlayMods = way != "vanilla";
            Surface.PrivatePlay = OpenSmash.Core.PrivatePlay.Environment(host, code);   // (set only now, so a plain Play queued during the wait does not start a room game)
            if (!host && friends is { Peer: not null }) Surface.PrivatePlay["SSBU_PRIVATE_HOST_NAME"] = friends.Peer;
            // (the last room's address: read before the game has written this one's, it sent friends to a room that is gone)
            if (host) try { File.Delete(p.PathIn("netplay_address.txt")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (host && code != "") try { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(code); } catch (Exception) { }   // (the game copies it too, and says so)
            else if (host && !OperatingSystem.IsWindows()) _ = CopyRoomCode(p.PathIn("netplay_address.txt"), hosted.Token);
            _runningFriendRoom = friends;
            await Play();
        }
        finally { _runningFriendRoom = null; hosted.Cancel(); Surface.PrivatePlay = null; Surface.HdrLaunch = false; Surface.InvalidateVisual(); }
    }
}
