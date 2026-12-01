using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

using OpenSmash.Launcher;

namespace OpenSmash;

// The Host / Join button (as OpenSmash.Launcher/LauncherForm.HostJoin.cs; only the Windows launcher's is tested by
// hand): the game started once without mods, hosting a room or joining one by its code.
public sealed partial class MainWindow
{
    IReadOnlyDictionary<string, string>? WithPrivatePlay(IReadOnlyDictionary<string, string>? ticket)
    {
        if (Surface.PrivatePlay == null) return ticket;
        var all = new Dictionary<string, string>(Surface.PrivatePlay);
        if (ticket != null) foreach (var entry in ticket) all[entry.Key] = entry.Value;
        return all;
    }

    async Task HostJoin()
    {
        var p = RequireProject();
        if (!p.IsBuilt || Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning || Surface.HasPrompt) return;
        // (the last code and password typed and the router warning: files of their own, launcher.ini being the settings page's)
        string codeFile = p.ConfigFile("join_code.txt"), quietFile = p.ConfigFile("upnp_warn_off.txt");
        string code = File.Exists(codeFile) ? File.ReadAllText(codeFile).Trim() : "";
        string passwordFile = p.ConfigFile("join_password.txt");
        string password = File.Exists(passwordFile) ? File.ReadAllText(passwordFile).TrimEnd('\r', '\n') : "";
        bool host;
        while (true)
        {
            var chosen = await AskHostOrJoin(code, password);
            if (chosen == null) return;
            (host, code, password) = chosen.Value;
            if (!host)
            {
                try { Directory.CreateDirectory(Path.GetDirectoryName(codeFile)!); File.WriteAllText(codeFile, code + "\n"); File.WriteAllText(passwordFile, password + "\n"); } catch (IOException) { }
                if (await OpenSmash.Core.PrivatePlay.HostAnswersAsync(code)) break;
                if ((await Warn("The host or server does not answer. Check the room code, and that it is running.", "Join anyway", false)).go) break;
                continue;
            }
            if (File.Exists(quietFile) || await Task.Run(OpenSmash.Core.PrivatePlay.RouterOpensPorts)) break;
            var answer = await Warn("Your router did not open the port (UPnP). Friends outside your network may not be able to join.", "Host anyway", true);
            if (!answer.go) continue;
            if (answer.never) try { Directory.CreateDirectory(Path.GetDirectoryName(quietFile)!); File.WriteAllText(quietFile, ""); } catch (IOException) { }
            break;
        }
        Surface.PrivatePlay = OpenSmash.Core.PrivatePlay.Environment(host, code, password);
        try { await Play(); }
        finally { Surface.PrivatePlay = null; Surface.InvalidateVisual(); }
    }

    static TextBlock Words(string text) => new() { Text = UiLocale.Text(text), TextWrapping = TextWrapping.Wrap };

    static Window Box(Panel rows) => new()
    {
        Title = "OpenSmash", Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = rows
    };

    static Button Wide(string text) => new()
    {
        Content = UiLocale.Text(text), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
    };

    async Task<(bool host, string code, string password)?> AskHostOrJoin(string lastCode, string lastPassword)
    {
        var rows = new StackPanel { Margin = new Thickness(20), Spacing = 8 };
        var window = Box(rows);
        var code = new TextBox { Text = lastCode, PlaceholderText = "XXXXX-XXXXX", MaxLength = 16 };
        var password = new TextBox { Text = lastPassword, PasswordChar = '*', MaxLength = 32 };
        var wrong = Words("");
        var host = Wide("HOST");
        var join = Wide("JOIN");
        host.Click += (_, _) => window.Close(((bool, string, string)?)(true, code.Text ?? "", password.Text ?? ""));
        void Join()
        {
            string typed = OpenSmash.Core.PrivatePlay.CleanCode(code.Text);
            if (!OpenSmash.Core.PrivatePlay.PasswordOk(password.Text))
                wrong.Text = UiLocale.Text("The password can have up to 32 letters, digits and symbols (no accents or emoji).");
            else if (OpenSmash.Core.OnlineSettings.IsRoomCode(typed)) window.Close(((bool, string, string)?)(false, typed, password.Text ?? ""));
            else wrong.Text = UiLocale.Text("That is not a room code: it has 10 letters and digits, like XXXXX-XXXXX.");
        }
        join.Click += (_, _) => Join();
        code.KeyDown += (_, e) => { if (e.Key == Key.Enter) Join(); };
        password.KeyDown += (_, e) => { if (e.Key == Key.Enter) Join(); };
        // (a clipboard: the board with its clip cut out, drawn so that no icon font is needed)
        var clipboard = Geometry.Parse("M4,3 H7 V6 H17 V3 H20 V22 H4 Z M9,1 H15 V4 H9 Z");
        var paste = new Button { Content = new PathIcon { Data = clipboard, Width = 16, Height = 16 }, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Stretch };
        ToolTip.SetTip(paste, UiLocale.Text("Paste code"));
        paste.Click += async (_, _) =>
        {
            string copied = "";
            // (a clipboard that fails to answer must not end the launcher: this handler has no caller to catch it)
            try { if (window.Clipboard != null) copied = OpenSmash.Core.PrivatePlay.CleanCode(await window.Clipboard.TryGetTextAsync()); }
            catch (Exception) { }
            if (copied != "")
            {
                code.Text = copied.Length > code.MaxLength ? copied[..code.MaxLength] : copied;
                wrong.Text = "";
            }
            code.Focus();
            code.CaretIndex = (code.Text ?? "").Length;
        };
        var entry = new DockPanel();
        DockPanel.SetDock(paste, Dock.Right);
        entry.Children.Add(paste);
        entry.Children.Add(code);
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        window.Opened += (_, _) => { if (lastCode != "") { code.Focus(); code.SelectAll(); } };
        foreach (Control c in new Control[]
        {
            Words("Both start the game without mods. Your mod list and settings stay as they are."),
            Words("In the game: Local Wireless > Create a Room. The game copies your room code to give to friends."),
            Words("The code contains your internet address: share it only with people you trust."),
            host,
            Words("Type or paste the room code of a friend's game or private server. In the game: Local Wireless > Rooms List, then the room. On a server, one player creates a room first."),
            entry, Words("Password (only if the server or room has one)"), password, Words("A server may connect players straight to each other: they then see your internet address. To refuse, turn off Direct connections in the in-game menu."), wrong, join
        }) rows.Children.Add(c);
        return await window.ShowDialog<(bool, string, string)?>(this);
    }

    async Task<(bool go, bool never)> Warn(string text, string anyway, bool offerNever)
    {
        var rows = new StackPanel { Margin = new Thickness(20), Spacing = 8 };
        var window = Box(rows);
        var never = new CheckBox { Content = UiLocale.Text("Don't warn me again"), IsVisible = offerNever };
        var go = Wide(anyway);
        var back = Wide("Back");
        go.Click += (_, _) => window.Close(true);
        back.Click += (_, _) => window.Close(false);
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(false); };
        foreach (Control c in new Control[] { Words(text), never, go, back }) rows.Children.Add(c);
        bool chosen = await window.ShowDialog<bool>(this);
        return (chosen, never.IsChecked == true);
    }
}
