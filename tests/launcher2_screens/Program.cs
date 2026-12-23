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

// The controller panels read a simulated pad (never the PC's own: SDL is not opened)
var pad = new FakePads();
PadPanelViewModel.TestSource = () => pad;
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
    if (tab.Panel != null) { Thread.Sleep(300); Settle(); }
    // (Update looks at GitHub once: its answer is waited for, up to a minute)
    for (int i = 0; i < 240 && tab.Panel is UpdateViewModel { Busy: true }; i++) { Thread.Sleep(250); Settle(); }
    Capture("settings-" + tab.Id.ToLowerInvariant().Replace(" & ", "-").Replace(' ', '-'));
}

// Advanced with every heading unfolded (they start folded)
model.Settings.ShowTab("Advanced");
Settle();
foreach (var section in model.Settings.Sections) section.IsExpanded = true;
Settle();
Capture("settings-advanced-open");

// The controller screens, with a simulated pad (never the PC's own: SDL is not opened)
model.Settings.ShowTab("Controls");
Settle();
var controller = (ControllerViewModel)model.Settings.SelectedTab!.Top!;
controller.Remap.BeginCapture("A");
Settle();
Capture("settings-remap-capture");
model.Settings.Escape();
controller.Remap.IsOpen = false;
controller.Sticks.Left.CalibrateCommand.Execute(null);
pad.Left = (30000, 2000);
for (int i = 0; i < 6; i++) { Thread.Sleep(20); Settle(); }
Capture("settings-sticks-calibrating");
model.Settings.Escape();
pad.Left = (0, 0);

// The SSBU Arena tab with no SSBU Arena installed (a made-up install_path.txt that is not there): its look reads
// GitHub's release list, nothing is installed or run.
if (OperatingSystem.IsWindows())
{
    // --arena-install <install_path.txt | default>: an installed SSBU Arena instead, looked at only (--os-status)
    int installAt = Array.IndexOf(args, "--arena-install");
    string? installFile = installAt < 0 ? Path.Combine(output, "no-arena", "install_path.txt")
        : args[installAt + 1] == "default" ? null : args[installAt + 1];
    var link = ArenaLink.Create(project, installFile)!;
    model.Settings.Screen = new ArenaViewModel(link);
    for (int i = 0; i < 120 && ((ArenaViewModel)model.Settings.Screen).Heading is "SSBU Arena" or "Install not finished" && i < 120; i++) { Thread.Sleep(250); Settle(); }
    Capture("settings-ssbu-arena");
    model.Settings.Screen = null;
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
            // (a switch shown in a group row is found through the group)
            var rows = model.Settings.Sections.SelectMany(s => s.Rows)
                .SelectMany(r => r is SwitchGroupRowViewModel g ? g.Toggles.Select(t => (SettingRowViewModel)t.Row) : [r]);
            if (rows.FirstOrDefault(r => r.Spec.Key == key) is { } row) return row;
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

    // The controller rows both games have: [device default] in controllers.ini, and SSBU Arena's rows (would-send lines).
    ((SliderRowViewModel)Row("pad_deadzone")).Value = 45;      // (SSBU Arena takes at most 40)
    Thread.Sleep(600);     // (one slider at a time, as by hand: a row's change reloads the others)
    Settle();
    ((SliderRowViewModel)Row("pad_rumble")).Value = 60;
    Thread.Sleep(600);
    Settle();
    ((SwitchRowViewModel)Row("pad_invert_ry")).IsOn = true;
    var style = (ChoiceRowViewModel)Row("pad_style");
    style.Selected = style.Options.First(o => o.Value == "pro");
    Settle();

    // Button layout: A set to the pad's bottom face button, D-pad moves on; Calibrate sticks: the left dead zone to 12.
    // Both land in the pad's own [device <GUID>] section of controllers.ini.
    model.Settings.ShowTab("Controls");
    Settle();
    var controllerW = (ControllerViewModel)model.Settings.SelectedTab!.Top!;
    controllerW.Remap.BeginCapture("A");
    pad.Held.Add("south");
    for (int i = 0; i < 4; i++) { Thread.Sleep(30); Settle(); }
    pad.Held.Clear();
    controllerW.Remap.DpadOn = true;
    Console.WriteLine("remap: " + controllerW.Status);
    controllerW.Sticks.Left.Deadzone = 12;
    Console.WriteLine("sticks: " + controllerW.Status);
    // Storage's Save disk space (config\save_disk.txt)
    model.Settings.ShowTab("Storage");
    Settle();
    var storage = (StorageViewModel)model.Settings.Body!;
    storage.SaveDisk = !storage.SaveDisk;
    Console.WriteLine("storage: " + storage.Status);

    if (arena != null)
    {
        // an SSBU Arena row, and a row both games have (written to OpenSmash's file, then sent to SSBU Arena)
        var record = (SwitchRowViewModel)Row("arena:record_local");
        record.IsOn = !record.IsOn;
        var fps = (SwitchRowViewModel)Row("overlay");
        fps.IsOn = !fps.IsOn;
        ((ButtonRowViewModel)Row("arena:repair_files")).RunCommand.Execute(null);
        Settle();
        arena.FlushAsync().GetAwaiter().GetResult();
        foreach (string sent in arena.Sent) Console.WriteLine("would send to SSBU Arena: " + sent);
    }
}
return failures;

/// <summary>One made-up pad: what it holds and where its sticks are is set by the harness.</summary>
sealed class FakePads : OpenSmash.Launcher.IPadSource
{
    public readonly HashSet<string> Held = new();
    public (int X, int Y) Left = (9000, -6000), Right = (0, 0);
    static readonly OpenSmash.Launcher.PadDevice Pad = new(7, "Xbox Series X Controller", "xboxone", "0300d2c75e040000120b000015057200");
    public string Problem => "";
    public IReadOnlyList<OpenSmash.Launcher.PadDevice> Pads() => [Pad];
    public ISet<string> Pressed(uint id) => new HashSet<string>(Held);
    public (int X, int Y) Stick(uint id, bool right) => right ? Right : Left;
    public void Dispose() { }
}
