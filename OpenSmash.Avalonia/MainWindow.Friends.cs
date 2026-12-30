using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenSmash.Core;

namespace OpenSmash;

public sealed partial class MainWindow
{
    sealed record Contact(string name, string kind, bool online, string? code, bool invited);
    sealed record FriendRoom(bool Host, string Code, string? Invitee);
    Func<Task>? _publishFriendRoom;
    bool _visibleToFriends;

    static async Task<Contact[]> FriendsRequest(Account account, string op, string? target = null, string? lobby = null)
    {
        var body = JsonSerializer.Serialize(new { op, target, lobby });
        string json = await account.RestAsync("POST", "/rest/v1/rpc/os_friends", body);
        return JsonSerializer.Deserialize<Contact[]>(json) ?? [];
    }

    // The lease starts when the game actually opens. Only a regional lobby
    // code may be published. Direct-host codes contain the player's address.
    static async Task PublishRoom(Account account, FriendRoom room, CancellationToken stop)
    {
        if (!room.Host || !PrivatePlay.IsLobbyRoom(room.Code)) return;
        try
        {
            while (!stop.IsCancellationRequested && account.SignedIn)
            {
                await FriendsRequest(account, room.Invitee == null ? "host" : "invite", room.Invitee, room.Code);
                await Task.Delay(30000, stop);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* An unavailable friends service must leave the room usable by code. */ }
        finally
        {
            if (account.SignedIn)
                try { await FriendsRequest(account, "offline", lobby: room.Code); } catch (Exception) { /* lease expires */ }
        }
    }

    async Task OpenFriends()
    {
        if (!await SignedInForLobby()) return;
        if (_account is not { SignedIn: true } account || account.Me == null)
        {
            await Surface.RoomWarn("Friends", "Sign in with an OpenSmash account to use Friends.", "OK");
            return;
        }
        var rows = new StackPanel { Spacing = 10 };
        var name = new TextBox { PlaceholderText = "Username#0000", Width = 230, MaxLength = 80 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var header = new StackPanel { Spacing = 14, Margin = new Thickness(0,0,0,18) };
        var frame = new DockPanel { Margin = new Thickness(24) };
        var dialog = new Window {
            Title = "OpenSmash friends", Width = 700, Height = 540, MinWidth = 630, MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = frame
        };
        DockPanel.SetDock(header, Dock.Top);
        frame.Children.Add(header);
        frame.Children.Add(new ScrollViewer { Content = rows });
        header.Children.Add(new TextBlock { Text = "Friends    /    " + account.Me.Display, FontSize = 25, FontWeight = FontWeight.Bold });
        header.Children.Add(actions);
        header.Children.Add(status);
        actions.Children.Add(name);
        bool closed = false, waiting = false;
        var visibility = new Button();
        void ShowVisibility() => visibility.Content = _visibleToFriends ? "Appear offline" : "Go online";
        ShowVisibility();
        dialog.Closed += (_, _) => closed = true;
        void ButtonFor(StackPanel panel, string label, Action click)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => { if (!waiting) click(); };
            panel.Children.Add(button);
        }
        void Host(string? invitee) => dialog.Close(new FriendRoom(true, PrivatePlay.NewLobbyRoom(ServerRegion.Current(RequireProject().Root)), invitee));
        var host = new Button { Content = "Host for friends", IsEnabled = false };
        host.Click += (_, _) => Host(null);
        async Task Load(string op, string? target = null)
        {
            if (waiting || closed) return;
            waiting = true;
            frame.IsEnabled = false;
            status.Text = "Checking friends...";
            try
            {
                var people = await FriendsRequest(account, op, target);
                if (closed) return;
                if (op == "offline" || op == "online") _visibleToFriends = op == "online";
                ShowVisibility();
                rows.Children.Clear();
                host.IsEnabled = true;
                status.Text = people.Length == 0 ? "Add a friend with their full name and four-digit tag."
                    : "Host for friends shares the lobby with all your friends. Invite shares it with one friend. Anyone given the code can still join.";
                foreach (var person in people)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    bool join = person.kind == "friend" && PrivatePlay.IsLobbyRoom(person.code);
                    string state = person.kind switch {
                        "received" => "Friend request", "sent" => "Request sent", "blocked" => "Blocked",
                        _ => person.invited ? "Invited you" : join ? "Hosting" : person.online ? "Online" : "Offline"
                    };
                    var label = new StackPanel { Width = 220 };
                    label.Children.Add(new TextBlock { Text = person.name, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis });
                    label.Children.Add(new TextBlock { Text = state, Opacity = .78 });
                    row.Children.Add(label);
                    void Change(string text, string action) => ButtonFor(row, text, () => _ = Load(action, person.name));
                    if (join) ButtonFor(row, "Join", () => dialog.Close(new FriendRoom(false, person.code!, null)));
                    if (person.kind == "friend") ButtonFor(row, "Invite", () => Host(person.name));
                    if (person.kind == "received") Change("Accept", "accept");
                    if (person.kind == "blocked") Change("Unblock", "unblock");
                    else
                    {
                        Change(person.kind == "received" ? "Decline" : person.kind == "sent" ? "Cancel" : "Remove", "remove");
                        Change("Block", "block");
                    }
                    rows.Children.Add(row);
                }
                if (op == "request") name.Text = "";
            }
            catch (Exception error)
            {
                host.IsEnabled = false;
                status.Text = error is AccountException { Status: 404 }
                    ? "This account server does not support Friends yet. You can still join by room code."
                    : op == "request" ? "Check the username and four-digit tag." : "Could not update friends. Try refreshing.";
            }
            finally { waiting = false; frame.IsEnabled = true; }
        }
        ButtonFor(actions, "Add friend", () => _ = Load("request", name.Text?.Trim()));
        ButtonFor(actions, "Refresh", () => _ = Load("list"));
        actions.Children.Add(host);
        visibility.Click += (_, _) => _ = Load(_visibleToFriends ? "offline" : "online");
        actions.Children.Add(visibility);
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => { if (!name.IsFocused) _ = Load(_visibleToFriends ? "online" : "list"); };
        dialog.Closed += (_, _) => timer.Stop();
        dialog.Opened += (_, _) => { timer.Start(); _ = Load(_visibleToFriends ? "online" : "list"); };
        var selected = await dialog.ShowDialog<FriendRoom?>(this);
        if (selected != null && account == _account && account.SignedIn && !_closed)
            await StartRoom(selected.Host, selected);
    }
}
