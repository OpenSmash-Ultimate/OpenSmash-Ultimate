using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using OpenSmash.Launcher2;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;
using OpenSmash.Launcher2.ViewModels;
using OpenSmash.Launcher2.Views;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: Launcher2.Screens <OpenSmash folder> <output folder> [--arena-json <saved --settings-get line>] [--write-check]");
    return 2;
}
string project = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
// SSBU Arena's rows come from a saved `SSBU-Arena.exe --settings-get` line, never from an install: what a change would
// send is kept in ArenaLink.Sent and printed.
int jsonAt = Array.IndexOf(args, "--arena-json");
ArenaLink? arena = jsonAt >= 0 ? ArenaLink.Recorded(File.ReadAllText(args[jsonAt + 1]).Trim()) : null;
Directory.CreateDirectory(output);

SlashBackground.SkipEntrance = true;
AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .With(new FontManagerOptions { DefaultFamilyName = "avares://OpenSmash.Launcher2/Assets/Fonts#Inter" })
    .SetupWithoutStarting();

var model = App.CreateViewModel(project, "off", arena);
arena?.LoadAsync().GetAwaiter().GetResult();
// --size WxH: the window's size in logical pixels (1280x720 is a 1920x1080 screen at 150% scaling); default 1440x900
int sizeAt = Array.IndexOf(args, "--size");
var size = sizeAt >= 0 ? args[sizeAt + 1].Split('x').Select(double.Parse).ToArray() : [1440, 900];
bool tall = !args.Contains("--no-tall");
// --theme "<name>": a built-in palette first (written to the folder, as choosing it on the page does)
int themeAt = Array.IndexOf(args, "--theme");
if (themeAt >= 0) model.Settings.Change("theme_preset", "builtin:" + args[themeAt + 1]);
var window = new MainWindow { DataContext = model, Width = size[0], Height = size[1] };
window.Show();
int failures = 0;

void Settle()
{
    for (int i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
}

void Capture(string name)
{
    Settle();
    using var frame = window.CaptureRenderedFrame();
    if (frame == null) { Console.Error.WriteLine("no frame: " + name); failures++; return; }
    string path = Path.Combine(output, name + ".png");
#pragma warning disable CS0618   // (the PNG default; the newer overload wants encoder options it does not need)
    frame.Save(path);
#pragma warning restore CS0618
    Console.WriteLine(path);
}

model.Show("Play");
foreach (var mode in model.Play.Modes)
{
    model.Play.SelectedMode = mode;
    Capture("play-" + mode.Title.ToLowerInvariant());
}
model.Show("Mods");
Capture("mods");

// the shared pieces every page uses: a background job's card, and a question over the window
var job = Jobs.Instance.Start("Check and repair", cancel: () => { });
job.Report("Checking the game files", 42);
var failed = Jobs.Instance.Start("Make the stage backgrounds");
failed.Fail("The game files are not there: run Check and repair first.");
Capture("overlay-jobs");
job.Finish();
failed.DismissCommand.Execute(null);
var asked = Dialogs.Instance.ConfirmAsync("Delete the shaders?", "The next Play prepares them again (about 10 minutes).", "Delete", danger: true);
Capture("overlay-dialog");
Dialogs.Instance.Current!.CancelCommand.Execute(null);
if (asked.Result) { Console.Error.WriteLine("the dialog's Cancel answered yes"); failures++; }
Jobs.Instance.All.Clear();
model.Show("Settings");
if (tall) window.Height = 2400;   // (tall enough for a whole tab; --no-tall keeps the window's own height)
foreach (var tab in model.Settings.Tabs.ToList())
{
    model.Settings.SelectedTab = tab;
    Capture("settings-" + tab.Id.ToLowerInvariant().Replace(" & ", "-").Replace(' ', '-'));
}
// --write-check changes a few rows the way the page does (through the rows' properties), so the folder's diff shows what a
// change writes. Only run it against a copy.
if (args.Contains("--write-check"))
{
    SettingRowViewModel Row(string key)
    {
        foreach (var tab in model.Settings.Tabs.ToList())
        {
            model.Settings.SelectedTab = tab;
            Settle();
            if (model.Settings.Sections.SelectMany(s => s.Rows).FirstOrDefault(r => r.Spec.Key == key) is { } row) return row;
        }
        throw new InvalidOperationException("no row " + key);
    }
    var window_ = (ChoiceRowViewModel)Row("window");
    window_.Selected = window_.Options.First(o => o != window_.Selected);
    var theme = (ChoiceRowViewModel)Row("theme_preset");
    theme.Selected = theme.Options.First(o => o.Label == "Nord");
    Capture("settings-display-nord");
    var volume = (SliderRowViewModel)Row("volume");
    volume.Value = 55;
    Thread.Sleep(600);
    Settle();
    ((TextRowViewModel)Row("name")).Text = "harness";
    var ping = (SwitchRowViewModel)Row("net_ping");
    ping.IsOn = !ping.IsOn;
    Settle();
    Console.WriteLine("notice: " + model.Settings.Notice);
    // A private lobby without a code is not written: the page says what is missing instead.
    ((TextRowViewModel)Row("code")).Text = "";
    Settle();
    Console.WriteLine("notice after clearing the lobby code: " + model.Settings.Notice);
    Capture("settings-online-no-code");

    // Yuzu room: launcher.ini's online_mode, the room in yuzu_client.json once it is complete; online_server.txt untouched.
    var lobby = (ChoiceRowViewModel)Row("lobby");
    if (lobby.Options.FirstOrDefault(o => o.Value == "yuzu") is { } yuzu)
    {
        lobby.Selected = yuzu;
        Settle();
        Console.WriteLine("notice after choosing Yuzu room: " + model.Settings.Notice);
        ((TextRowViewModel)Row("room_server")).Text = "room.example:24872";
        ((TextRowViewModel)Row("room_nickname")).Text = "harness";
        Settle();
        Console.WriteLine("notice after filling the room: " + model.Settings.Notice);
        Capture("settings-online-yuzu");
    }

    if (arena != null)
    {
        // an SSBU Arena row, and a row both games have (written to OpenSmash's file, then sent to SSBU Arena)
        var dead = (SliderRowViewModel)Row("arena:deadzone");
        dead.Value = 15;
        Thread.Sleep(600);
        Settle();
        var vib = (SwitchRowViewModel)Row("arena:rumble");
        vib.IsOn = !vib.IsOn;
        var fps = (SwitchRowViewModel)Row("overlay");
        fps.IsOn = !fps.IsOn;
        ((ButtonRowViewModel)Row("arena:repair_files")).RunCommand.Execute(null);
        Settle();
        arena.FlushAsync().GetAwaiter().GetResult();
        foreach (string sent in arena.Sent) Console.WriteLine("would send to SSBU Arena: " + sent);
    }
}
return failures;
