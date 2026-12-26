using Avalonia.VisualTree;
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
// (a test run never sends a setup error report: its failures are made on purpose)
Environment.SetEnvironmentVariable("OPENSMASH_SETUP_REPORTS", "0");
// (mods' GameBanana pictures: only the ones kept in the copy show; none is downloaded)
Environment.SetEnvironmentVariable("OPENSMASH_MOD_ART", "0");
// (the Play page's server picker: no lobby is asked; NA East answers in 44 ms, EU in 120, South America not at all)
OpenSmash.Core.ServerRegion.Asker = (region, _) => region.Id switch { "na-east" => [44, 45, 43], "eu" => [118, 120, 121], _ => [] };
// SSBU Arena's rows come from a saved `SSBU-Arena.exe --settings-get` line, never from an install: what a change would
// send is kept in ArenaLink.Sent and printed.
int jsonAt = Array.IndexOf(args, "--arena-json");
ArenaLink? arena = jsonAt >= 0 ? ArenaLink.Recorded(File.ReadAllText(args[jsonAt + 1]).Trim()) : null;
Directory.CreateDirectory(output);

SlashBackground.SkipEntrance = true;
// (the Play page's fighters: at rest, and only the silhouettes kept in the copy; none is taken from a game)
FighterStage.Still = true;
Environment.SetEnvironmentVariable("OPENSMASH_FIGHTER_ART", "0");
AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .With(new FontManagerOptions { DefaultFamilyName = "avares://OpenSmash.Launcher2/Assets/Fonts#Inter" })
    .SetupWithoutStarting();

// --decode-bntx: every .bntx in the first folder to a .png in the second (the fighter art reader, looked at by eye)
if (args.Contains("--decode-bntx"))
{
    int unread = 0;
    foreach (string file in Directory.GetFiles(project, "*.bntx"))
    {
        var image = Bntx.Decode(File.ReadAllBytes(file));
        if (image == null) { Console.Error.WriteLine("not read: " + file); unread++; continue; }
        string png = Path.Combine(output, Path.GetFileNameWithoutExtension(file) + ".png");
#pragma warning disable CS0618
        using (var bitmap = FighterArt.ToBitmap(image)) bitmap.Save(png);
#pragma warning restore CS0618
        Console.WriteLine($"{png} {image.Width}x{image.Height}");
    }
    return unread;
}

// --make-fighter-art: the Play page's silhouettes taken from the first folder's game, as the launcher does, into its
// build\work\fighter_art
if (args.Contains("--make-fighter-art"))
{
    Environment.SetEnvironmentVariable("OPENSMASH_FIGHTER_ART", null);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    string[] wanted = FighterArt.Pool;
    var made = FighterArt.LoadAsync(project, wanted).GetAwaiter().GetResult();
    int stages = FighterArt.Stages.Count(s => FighterArt.LoadStageAsync(project, s).GetAwaiter().GetResult() != null);
    Console.WriteLine($"{made.Count} of {wanted.Length} fighters, {stages} of {FighterArt.Stages.Length} stages in {sw.ElapsedMilliseconds} ms; missing: "
                      + string.Join(" ", wanted.Where(k => !made.ContainsKey(k))));
    return made.Count > 0 ? 0 : 1;
}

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
    // (finished jobs' cards go after 4 s: the checks run faster, so the Mods screens take them away to show the page)
    if (name.StartsWith("mods-")) foreach (var job in Jobs.Instance.All.Where(j => !j.IsRunning).ToList()) Jobs.Instance.All.Remove(job);
    Settle();
    using var frame = window.CaptureRenderedFrame();
    if (frame == null) { Console.Error.WriteLine("no frame: " + name); failures++; return; }
    string path = Path.Combine(output, name + ".png");
#pragma warning disable CS0618   // (the PNG default; the newer overload wants encoder options it does not need)
    frame.Save(path);
#pragma warning restore CS0618
    Console.WriteLine(path);
}

// --mods-perf: how long a page switch takes with the Mods page read (a copy with many mods: make_sandbox MODS_MANY).
// "show" is the pages' own OnHidden/OnShown, "draw" the layout and a frame after it.
if (args.Contains("--mods-perf"))
{
    window.Height = size[1];
    model.Show("Mods");
    for (int i = 0; i < 600 && !(model.Mods.HasRead && !model.Mods.IsLoading); i++) { Thread.Sleep(50); Settle(); }
    for (int i = 0; i < 20; i++) { Thread.Sleep(50); Settle(); }
    Console.WriteLine($"mods perf: {model.Mods.Mine?.Rows.Count} rows");
    var modList = window.GetVisualDescendants().OfType<ItemsControl>().FirstOrDefault(c => c.Name == "ModList");
    int made = modList?.GetRealizedContainers().Count() ?? 0;
    Console.WriteLine($"  the list's panel: {modList?.ItemsPanelRoot?.GetType().Name}, rows made: {made}");
    // (only the rows in view are made: all of them made is what made a page switch slow with a long list)
    if (made > 60) { Console.Error.WriteLine($"mods perf: {made} rows made, the list does not virtualize"); failures++; }
    string Time(string page)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        model.Show(page);
        double shown = sw.Elapsed.TotalMilliseconds;
        Settle();
        using (window.CaptureRenderedFrame()) { }
        return $"{page} {shown:F0}+{sw.Elapsed.TotalMilliseconds - shown:F0}";
    }
    {
        var mine = model.Mods.Mine!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        mine.LoadPresets();
        double presets = sw.Elapsed.TotalMilliseconds;
        mine.Rebuild();
        double rebuild = sw.Elapsed.TotalMilliseconds - presets;
        _ = model.Mods.RefreshAsync();
        Console.WriteLine($"  the Installed tab: presets {presets:F0} ms, rows {rebuild:F0} ms, refresh starts {sw.Elapsed.TotalMilliseconds - presets - rebuild:F0} ms");
        for (int i = 0; i < 40; i++) { Thread.Sleep(50); Settle(); }
    }
    for (int round = 0; round < 4; round++)
        Console.WriteLine($"  round {round}: " + string.Join(", ", new[] { "Play", "Mods", "Settings", "Mods", "News", "Mods" }.Select(Time)) + " ms (show+draw)");
    return failures;
}
model.Show("Play");
foreach (var mode in model.Play.Modes)
{
    model.Play.SelectedMode = mode;
    for (int i = 0; i < 100 && model.Play.IsStageLoading; i++) { Thread.Sleep(20); Settle(); }
    Capture("play-" + mode.Title.ToLowerInvariant());
}
// --stage-lineup N: the stage's next N fighters of Ranked and of Vanilla, each at rest (a mode come back to shows its
// next one): how each fighter's size and place come out (play-lineup-<mode>-NN.png)
int lineupAt = Array.IndexOf(args, "--stage-lineup");
if (lineupAt >= 0 && lineupAt + 1 < args.Length && int.TryParse(args[lineupAt + 1], out int lineup))
{
    foreach (string id in new[] { "ranked", "vanilla" })
        for (int n = 0; n < lineup; n++)
        {
            model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == (id == "ranked" ? "hdr" : "ranked"));
            Settle();
            model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == id);
            for (int i = 0; i < 100 && model.Play.IsStageLoading; i++) { Thread.Sleep(20); Settle(); }
            Capture($"play-lineup-{id}-{n:D2}");
        }
    return failures;
}
// --stage-perf: the stage in motion at 60 frames a second on its own clock: Vanilla's first fighter landing, its cut
// to the next, then a change of mode to Ranked and to HDR, 4 s each (a cut comes 5.2 s after a landing, so the first
// one is at 5.7 s). How long the stage's own Render takes each frame (FighterStage.TestRenderMs), drawn alone into a
// picture its size - in software here, far slower than a graphics card, so what counts is a frame over the resting
// ones: a fighter's coloring (50 to 90 ms each, about nine a cut) made in Render was a cut's stutter. Then each
// coloring's cost on its own. Wants a copy with fighter art (build\work\fighter_art). Fails when a frame takes 30 ms
// more than the resting frames' median.
if (args.Contains("--stage-perf"))
{
    double clock = 0;
    FighterStage.Still = false;
    FighterStage.TestClock = () => clock;
    var plan = new (double At, string Mode)[] { (0, "vanilla"), (8, "ranked"), (12, "hdr") };
    var times = new List<(double At, double Ms)>();
    double worst = 0, rendered = 0, resting = 0;
    FighterStage.TestRenderMs = ms => rendered += ms;
    void Span(string what, double from, double to)
    {
        var span = times.Where(x => x.At >= from && x.At < to).Select(x => x.Ms).ToList();
        if (span.Count == 0) return;
        worst = Math.Max(worst, span.Max());
        Console.WriteLine($"  {what,-22} worst {span.Max(),5:F1} ms, median {span.OrderBy(x => x).ElementAt(span.Count / 2),4:F1} ms, over 8 ms: {span.Count(x => x > 8)} of {span.Count}");
    }
    int step = 0;
    for (int frame = 0; frame < 60 * 16; frame++)
    {
        clock = frame / 60.0;
        if (step < plan.Length && clock >= plan[step].At)
        {
            model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == plan[step].Mode);
            // (the new mode's fighters and stage are read off the UI thread, as in the launcher: waited for, not timed)
            for (int i = 0; i < 200 && model.Play.IsStageLoading; i++) { Thread.Sleep(20); Dispatcher.UIThread.RunJobs(); }
            step++;
        }
        // (its Render into a picture the size of the page: the stage alone, timed in its Render)
        rendered = 0;
        Dispatcher.UIThread.RunJobs();
        var stage = window.GetVisualDescendants().OfType<FighterStage>().First();
        using (var target = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(Math.Max(1, (int)stage.Bounds.Width), Math.Max(1, (int)stage.Bounds.Height))))
        using (var ctx = target.CreateDrawingContext())
            stage.Render(ctx);
        times.Add((clock, rendered));
        if (frame == 60 * 4) Span("landing (0-1 s)", 0, 1);
        if (frame == 60 * 4)
        {
            Span("resting (2-4 s)", 2, 4);
            var rest = times.Where(x => x.At >= 2 && x.At < 4).Select(x => x.Ms).OrderBy(x => x).ToList();
            resting = rest[rest.Count / 2];
        }
        if (frame == 60 * 8 - 1) Span("cut (5-7 s)", 5, 7);
        if (frame == 60 * 12 - 1) Span("change to Ranked", 8, 10);
    }
    Span("change to HDR", 12, 14);
    {
        // (the colorings made: each one's cost, made here on its own - a cut wants about nine)
        var stageControl = window.GetVisualDescendants().OfType<FighterStage>().First();
        var tints = (System.Collections.IDictionary)typeof(FighterStage).GetField("_tints", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(stageControl)!;
        Console.WriteLine($"  colorings kept now: {tints.Count}");
        var make = typeof(FighterStage).GetMethod("Make", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        string artDir = Directory.GetDirectories(Path.Combine(project, "build", "work", "fighter_art")).First();
        foreach (string key in new[] { "mario", "cloud", "bayonetta" })
        {
            string png = Path.Combine(artDir, key + ".png");
            if (!File.Exists(png)) continue;
            var art = new Avalonia.Media.Imaging.Bitmap(png);
            var red = Avalonia.Media.Color.Parse("#ff3b30");
            var line = new List<string>();
            foreach (var (kind, name) in new[] { (0, "figure"), (2, "aura"), (3, "echo") })
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                make.Invoke(null, [(art, red, kind == 0 ? Avalonia.Media.Colors.White : Avalonia.Media.Colors.Transparent, kind == 0 ? Avalonia.Media.Colors.Black : Avalonia.Media.Colors.Transparent, kind)]);
                line.Add($"{name} {sw.Elapsed.TotalMilliseconds:F0} ms");
            }
            Console.WriteLine($"  one coloring of {key} ({art.PixelSize.Width}x{art.PixelSize.Height}): " + string.Join(", ", line));
        }
    }
    FighterStage.TestClock = null;
    FighterStage.TestRenderMs = null;
    FighterStage.Still = true;
    if (worst > resting + 30) { Console.Error.WriteLine($"stage perf: a frame took {worst - resting:F0} ms more than the resting ones"); failures++; }
    return failures;
}
// --play-only: the Play page's modes and nothing else (a quick look while working on its art)
if (args.Contains("--play-only") && !args.Contains("--stage-frames")) return failures;
// --stage-frames: the stage in motion on its own clock, a frame each 0.1 s for 12 s: Vanilla landing, a cut to its next
// fighter at 5.7 s, then a change to Ranked at 9 s (play-motion-NNN.png)
if (args.Contains("--stage-frames"))
{
    double clock = 0;
    FighterStage.Still = false;
    FighterStage.TestClock = () => clock;
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "vanilla");
    for (int i = 0; i < 100 && model.Play.IsStageLoading; i++) { Thread.Sleep(20); Settle(); }
    for (int frame = 0; frame <= 120; frame++)
    {
        clock = frame * 0.1;
        if (frame == 90)
        {
            model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "ranked");
            for (int i = 0; i < 100 && model.Play.IsStageLoading; i++) { Thread.Sleep(20); Settle(); }
        }
        Capture($"play-motion-{frame:D3}");
    }
    FighterStage.TestClock = null;
    FighterStage.Still = true;
    return failures;
}
// the server picker (the official servers): the stubbed pings, its list open, then NA East chosen and back to Auto
{
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "vanilla");
    for (int i = 0; i < 20 && !model.Play.Servers.Any(x => x.Ms >= 0); i++) { Thread.Sleep(150); Settle(); }
    Console.WriteLine($"server picker: shown {model.Play.HasServerPicker}, button [{model.Play.CurrentServer?.Label} {model.Play.CurrentServer?.DotMs}] line [{model.Play.OnlineLine}]");
    foreach (var server in model.Play.Servers)
        Console.WriteLine($"  {server.Id}: {server.Label} [{server.Note}] {server.MsText} bars {server.Bars}{(server.IsCurrent ? " (current)" : "")}");
    if (!model.Play.HasServerPicker || !model.Play.Servers.Any(x => x.Ms >= 0)) { Console.Error.WriteLine("server picker: not shown or not measured"); failures++; }
    var picker = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "ServerPicker");
    if (picker?.Flyout is { } flyout)
    {
        flyout.ShowAt(picker);
        Capture("play-server-picker");
        // (a real click on EU's row in the open list, as the mouse does: the button's own OnClick)
        Settle();
        var rowButtons = ((flyout as Flyout)?.Content as Control)?.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("server-choice")).ToList() ?? [];
        Console.WriteLine($"server picker: {rowButtons.Count} rows in the open list");
        var euRow = rowButtons.FirstOrDefault(b => b.DataContext is ServerChoiceViewModel { Id: "eu" });
        if (euRow != null)
        {
            new Avalonia.Automation.Peers.ButtonAutomationPeer(euRow).Invoke();
            Settle();
            Console.WriteLine($"server picker: clicked EU: setting [{OpenSmash.Core.ServerRegion.Setting(project)}] button [{model.Play.CurrentServer?.Label}] open {flyout.IsOpen}");
            if (OpenSmash.Core.ServerRegion.Setting(project) != "eu") { Console.Error.WriteLine("server picker: a click on EU did not choose it"); failures++; }
        }
        else { Console.Error.WriteLine("server picker: no EU row in the open list"); failures++; }
        flyout.Hide();
    }
    else { Console.Error.WriteLine("server picker: no button"); failures++; }
    string Region() => OpenSmash.Core.ServerRegion.Setting(project);
    void Choose(string id, string shot)
    {
        model.Play.Servers.First(x => x.Id == id).ChooseCommand.Execute(null);
        Settle();
        Console.WriteLine($"server picker: chose {id}: setting [{Region()}] button [{model.Play.CurrentServer?.Label} {model.Play.CurrentServer?.DotMs}] change shown {model.Play.ShowsChange}");
        if (Region() != id) { Console.Error.WriteLine($"server picker: {id} was not kept"); failures++; }
        Capture(shot);
    }
    Choose("eu", "play-server-eu");
    Choose(OpenSmash.Core.ServerRegion.Auto, "play-server-auto");
    Choose("na-east", "play-server-na-east");
}
// Modded's preset pill: its list open, a click on another preset, then back to the one before
{
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "modded");
    Settle();
    var pill = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "PresetPicker");
    string before = model.Play.SelectedPreset?.Id ?? "";
    Console.WriteLine($"preset pill: shown {pill?.IsEffectivelyVisible}, {model.Play.PresetOptions.Count} presets, current [{model.Play.SelectedPreset?.Name}]");
    if (pill?.Flyout is Flyout flyout && model.Play.PresetOptions.Count > 1)
    {
        flyout.ShowAt(pill);
        Capture("play-preset-picker");
        Settle();
        var other = (flyout.Content as Control)?.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.DataContext is PresetOptionViewModel { IsCurrent: false });
        if (other != null) new Avalonia.Automation.Peers.ButtonAutomationPeer(other).Invoke();
        Settle();
        Console.WriteLine($"preset pill: clicked [{(other?.DataContext as PresetOptionViewModel)?.Name}]: current [{model.Play.SelectedPreset?.Name}], open {flyout.IsOpen}, chips [{string.Join(" | ", model.Play.Chips.Select(c => c.Text))}]");
        if (other == null || model.Play.SelectedPreset?.Id == before) { Console.Error.WriteLine("preset pill: a click did not choose"); failures++; }
        Capture("play-preset-chosen");
        model.Play.SelectedPreset = model.Play.Presets.First(p => p.Id == before);
        Settle();
    }
    else { Console.Error.WriteLine("preset pill: not there or no presets"); failures++; }
}
// the top bar's theme palette
{
    var palette = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("theme"));
    Console.WriteLine($"themes: {model.Themes.Count}, current [{model.Themes.FirstOrDefault(t => t.IsCurrent)?.Name}]");
    if (palette?.Flyout is { } flyout && model.HasThemes) { flyout.ShowAt(palette); Capture("theme-palette"); flyout.Hide(); }
    else { Console.Error.WriteLine("theme palette: no button or no themes"); failures++; }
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
    // (the theme: the top bar's palette, no row in Settings)
    model.Themes.First(t => t.Name == "Nord").ChooseCommand.Execute(null);
    Settle();
    Console.WriteLine($"theme chosen: [{model.Themes.FirstOrDefault(t => t.IsCurrent)?.Name}]");
    Capture("settings-graphics-nord");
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
// --ranked-plan: Ranked's buttons for every error SSBU Arena can answer with (OpenSmash.Core ArenaCodes), signed in and not.
if (args.Contains("--ranked-plan"))
{
    foreach (var field in typeof(OpenSmash.Core.Arena.ArenaCodes).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(int)))
    {
        int code = (int)field.GetValue(null)!;
        if (code == 0) continue;
        var state = OpenSmash.Core.Arena.ArenaCard.Failed(new OpenSmash.Core.Arena.ArenaState(), code, "");
        var plan = PlayViewModel.Plan(state, signedIn: true, canSignIn: true, signingIn: false, "Tester#0001");
        Console.WriteLine($"{field.Name,-22} {state.Offer,-20} [{plan.Primary}:{plan.PrimaryText}] [{plan.Secondary}:{plan.SecondaryText}] links [{string.Join(", ", plan.Links.Select(l => l.Id))}]  {plan.Detail}");
    }
}
// --online-check: Settings > Online's card and the Play page's online line, against a copy: an HDR queue code left as a
// Friends code (Back to Public), HDR mode's queue line with its mark (the line from before shown), and Advanced's
// Rollback netcode and Room browser rows (online_rollback.txt, online_protocol.txt). Only run it against a copy.
if (args.Contains("--online-check"))
{
    string Line(string name) { string f = Path.Combine(project, "config", name); return File.Exists(f) ? File.ReadAllText(f).Trim() : "(none)"; }
    SettingRowViewModel OnlineRow(string key)
    {
        foreach (var tab in model.Settings.Tabs.ToList())
        {
            model.Settings.SelectedTab = tab;
            Settle();
            var rows = model.Settings.Sections.SelectMany(s => s.Rows)
                .SelectMany(r => r is SwitchGroupRowViewModel g ? g.Toggles.Select(t => (SettingRowViewModel)t.Row) : [r]);
            if (rows.FirstOrDefault(r => r.Spec.Key == key) is { } row) return row;
        }
        throw new InvalidOperationException("no row " + key);
    }
    void Card(string label)
    {
        model.Settings.ShowTab("Online");
        for (int i = 0; i < 12; i++) { Thread.Sleep(250); Settle(); }
        var card = (OnlineSummaryViewModel)model.Settings.SelectedTab!.Top!;
        Console.WriteLine($"{label}: heading [{card.Heading}] numbers [{card.Numbers}] server [{card.ServerText}]");
        Console.WriteLine($"  leftover [{card.LeftoverText}]");
        Console.WriteLine($"  ranked [{card.RankedText}] lobby row [{model.Settings.Sections.SelectMany(s => s.Rows).OfType<ChoiceRowViewModel>().FirstOrDefault(r => r.Spec.Key == "lobby")?.Selected?.Label}]");
        Console.WriteLine("  online_server.txt: " + Line("online_server.txt"));
    }
    if (tall) window.Height = 1400;
    model.Show("Settings");
    Card("as found");
    Capture("online-as-found");
    var cardNow = (OnlineSummaryViewModel)model.Settings.SelectedTab!.Top!;
    if (cardNow.HasLeftover)
    {
        cardNow.BackToPublicCommand.Execute(null);
        Card("after Back to Public");
        Capture("online-back-to-public");
    }
    // HDR mode's queue line, with its mark (tools/hdr_queue.py enter): the player's own line is the one shown
    string queueLine = "eu.lobby.opensmashultimate.com:39421 hdr1";
    Directory.CreateDirectory(Path.Combine(project, "dump", "hdr"));
    File.WriteAllText(Path.Combine(project, "config", "online_server.txt"), queueLine + "\n");
    File.WriteAllText(Path.Combine(project, "dump", "hdr", "queue.json"),
        System.Text.Json.JsonSerializer.Serialize(new { before = "eu.lobby.opensmashultimate.com:39421 friends", set = queueLine }));
    model.Settings.ReloadIfChanged();
    Card("HDR queue on (before: Friends code friends)");
    Capture("online-hdr-queue");
    model.Show("Play");
    foreach (var mode in model.Play.Modes)
    {
        model.Play.SelectedMode = mode;
        Settle();
        Console.WriteLine($"play {mode.Id}: [{model.Play.OnlineLine}] live [{model.Play.LiveText}]");
    }
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "hdr");
    Capture("online-play-hdr");
    // Ranked's leaderboard (the accounts service's public ranked_board): every region, then NA East
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "ranked");
    var board = model.Play.Board!;
    for (int i = 0; i < 40 && !board.HasRows && !(board.HasMessage && !board.Message.StartsWith("Asking")); i++) { Thread.Sleep(250); Settle(); }
    for (int i = 0; i < 8; i++) { Thread.Sleep(250); Settle(); }   // (the fighter icons)
    Console.WriteLine($"board: {board.Rows.Count} rows, message [{board.Message}], first [{board.Rows.FirstOrDefault()?.Name} {board.Rows.FirstOrDefault()?.Rating}]");
    Capture("online-play-ranked-board");
    board.ChooseRegionCommand.Execute(board.Regions.First(r => r.Label == "NA EAST"));
    for (int i = 0; i < 40 && board.Rows.Count == 0; i++) { Thread.Sleep(250); Settle(); }
    for (int i = 0; i < 8; i++) { Thread.Sleep(250); Settle(); }
    Console.WriteLine($"board NA East: {board.Rows.Count} rows, first [{board.Rows.FirstOrDefault()?.Name}]");
    Capture("online-play-ranked-na");
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "vanilla");
    Capture("online-play-vanilla");
    model.Show("Settings");

    // Advanced's netplay rows
    var rollback = (SwitchRowViewModel)OnlineRow("net_rollback");
    var protocol = (SwitchRowViewModel)OnlineRow("net_protocol");
    Console.WriteLine($"rollback row on: {rollback.IsOn}, room browser row on: {protocol.IsOn}");
    rollback.IsOn = false;
    protocol.IsOn = true;
    Settle();
    Console.WriteLine("online_rollback.txt: " + Line("online_rollback.txt") + "   online_protocol.txt: " + Line("online_protocol.txt"));
    model.Settings.ShowTab("Advanced");
    Settle();
    foreach (var section in model.Settings.Sections) section.IsExpanded = true;
    Capture("online-advanced");
    rollback.IsOn = true;
    protocol.IsOn = false;
    Settle();
    Console.WriteLine("back: online_rollback.txt: " + Line("online_rollback.txt") + "   online_protocol.txt: " + Line("online_protocol.txt"));
    // a change of the Online mode while HDR's line is there: the player's choice replaces it
    var lobbyRow = (ChoiceRowViewModel)OnlineRow("lobby");
    Console.WriteLine("lobby choices: " + string.Join(" | ", lobbyRow.Options.Select(o => o.Label)));
    lobbyRow.Selected = lobbyRow.Options.First(o => o.Value == "offline");
    Settle();
    Card("chose Offline while HDR's line was there");
    Capture("online-offline");
}
// --play-check: the Play page's starts, against a copy whose tools\os_mods.py and build\ssbu.exe are stand-ins (they record
// how they were called in build\fake_tools.txt and build\fake_game_runs.txt). Never against a real install: it starts the
// game. Dialogs are answered from a list (1 the confirm button, 2 the other one, 0 Cancel) and printed.
if (args.Contains("--play-check"))
{
    string fakeTools = Path.Combine(project, "tools", "os_mods.py");
    if (!File.Exists(fakeTools) || !File.ReadAllText(fakeTools).Contains("stand-in"))
    {
        Console.Error.WriteLine("--play-check needs a copy with the stand-in tools\\os_mods.py: it starts the game");
        return 3;
    }
    window.Height = size[1];
    var answers = new Queue<int>();
    string? captureDialog = null;
    Dialogs.Instance.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName != nameof(Dialogs.Current) || Dialogs.Instance.Current is not { } d) return;
        Console.WriteLine("  dialog: " + d.Title + " | " + d.Message.Replace('\n', ' '));
        int answer = answers.Count > 0 ? answers.Dequeue() : 1;
        Dispatcher.UIThread.Post(() =>
        {
            if (captureDialog != null) { Capture(captureDialog); captureDialog = null; }
            if (answer == 1) d.ConfirmCommand.Execute(null);
            else if (answer == 2) d.OtherCommand.Execute(null);
            else d.CancelCommand.Execute(null);
        });
    };
    int aside = 0, back = 0;
    model.Play.StepAside += () => aside++;
    model.Play.ComeBack += () => back++;
    string build = Path.Combine(project, "build");
    long toolsAt = 0, runsAt = 0;
    void Print()
    {
        foreach (var (file, label) in new[] { ("fake_tools.txt", "tool"), ("fake_game_runs.txt", "game") })
        {
            string path = Path.Combine(build, file);
            if (!File.Exists(path)) continue;
            string text = File.ReadAllText(path);
            ref long at = ref (label == "tool" ? ref toolsAt : ref runsAt);
            foreach (string line in text[(int)Math.Min(at, text.Length)..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (!line.StartsWith("run ") && line != "----") Console.WriteLine("  " + label + ": " + line.TrimEnd('\r'));
            at = text.Length;
        }
    }
    void Pump(Func<bool> done, string what, int ms = 60000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < ms) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(20); }
        if (!done()) { Console.Error.WriteLine("timed out: " + what); failures++; }
    }
    void Press(string scenario, string mode, string? preset = null, string? captureBefore = null)
    {
        Console.WriteLine("== " + scenario);
        model.Show("Play");
        model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == mode);
        if (preset != null) model.Play.SelectedPreset = model.Play.Presets.First(p => p.Name.StartsWith(preset));
        Settle();
        if (captureBefore != null) Capture(captureBefore);
        int backBefore = back;
        long started = Length("fake_game_runs.txt");
        bool runs = model.Play.CanPrimary;
        Console.WriteLine("  button: " + model.Play.PrimaryText + (runs ? "" : " (off)") + " | " + model.Play.Detail.Replace('\n', ' '));
        var task = model.Play.PrimaryCommand.ExecuteAsync(null);
        Pump(() => task.IsCompleted, scenario);
        // (a game that started: until it ended)
        // (a game that started: until it ended, and its message, if any, was answered)
        if (Length("fake_game_runs.txt") > started) Pump(() => back > backBefore, scenario + ": the game's end", 20000);
        Thread.Sleep(500);
        Settle();
        Print();
    }
    long Length(string name) => File.Exists(Path.Combine(build, name)) ? new FileInfo(Path.Combine(build, name)).Length : 0;
    void Flags(string json) => File.WriteAllText(Path.Combine(build, "fake_flags.json"), json);
    void Set(string name, string? value)
    {
        string path = Path.Combine(build, name);
        if (value == null) File.Delete(path); else File.WriteAllText(path, value);
    }
    string ModsJson() => File.ReadAllText(Path.Combine(project, "mods", "mods.json")).Replace("\n", "").Replace(" ", "");
    Set("fake_secs.txt", "1");
    Flags("{}");

    Press("Vanilla", "vanilla", captureBefore: "play-vanilla-ready");
    Press("Modded, the Tourney preset (Alpha only)", "modded", "Tourney", captureBefore: "play-modded-preset");
    Console.WriteLine("  mods.json: " + ModsJson());
    Flags("{\"needs_build\": \"the runtime changed\"}");
    answers.Enqueue(1);   // Update and play
    captureDialog = "play-dialog-plugins";
    Press("Modded, All my mods back, plugins to build (Update and play)", "modded", "All my mods");
    Console.WriteLine("  mods.json: " + ModsJson());
    Flags("{\"needs_build\": \"the runtime changed\"}");
    answers.Enqueue(0);   // Cancel
    Press("Modded, plugins to build (Cancel)", "modded");
    Flags("{}");

    Console.WriteLine("== HDR: install");
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "hdr");
    Settle();
    Capture("play-hdr-not-installed");
    Console.WriteLine("  button: " + model.Play.PrimaryText + " | " + model.Play.Detail.Replace('\n', ' '));
    int backBeforeInstall = back;
    long startedBeforeInstall = Length("fake_game_runs.txt");
    var install = model.Play.PrimaryCommand.ExecuteAsync(null);
    Thread.Sleep(500);
    Settle();
    Capture("play-hdr-installing");
    Pump(() => install.IsCompleted, "HDR's install");
    // (the install plays HDR when it is done: until that game ended, or the next press would be Back to the game)
    if (Length("fake_game_runs.txt") > startedBeforeInstall) Pump(() => back > backBeforeInstall, "HDR's install: the game's end", 20000);
    Print();
    Flags("{\"hdr_unready\": true}");
    Press("HDR, its plugins not ready", "hdr", captureBefore: "play-hdr-ready");
    Console.WriteLine("  mods.json: " + ModsJson());
    Flags("{}");
    Press("Vanilla after HDR (its workspace left)", "vanilla");
    Console.WriteLine("  mods.json: " + ModsJson());

    Console.WriteLine("== Private room: Host (the router check off), and Join's checks");
    OpenSmash.Core.IniFile.Set(Path.Combine(project, "config", "launcher.ini"), "opensmash", "upnp_warn", "off");
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "modded");
    model.Play.OpenPrivateCommand.Execute(null);
    Settle();
    Capture("play-private-host");
    model.Play.PrivateRoom.JoinCommand.Execute(null);
    model.Play.PrivateRoom.Code = "hello";
    var bad = model.Play.PrivateRoom.StartCommand.ExecuteAsync(null);
    Pump(() => bad.IsCompleted, "a bad code");
    Settle();
    Console.WriteLine("  join with \"hello\": " + model.Play.PrivateRoom.Error);
    Capture("play-private-join-error");
    model.Play.PrivateRoom.HostCommand.Execute(null);
    int hostBack = back;
    var host = model.Play.PrivateRoom.StartCommand.ExecuteAsync(null);
    Pump(() => host.IsCompleted && back > hostBack, "hosting");
    Print();
    // (Join without the host check, which would reach the address in the code: the start itself)
    int joinBack = back;
    var join = model.Play.Start(new PlayStart(PlayMode.Vanilla, Private: true, Host: false, Code: "1A2B3-C4D5E"));
    Pump(() => join.IsCompleted && back > joinBack, "joining");
    Print();

    Set("fake_early.txt", "x");
    Set("fake_exit.txt", "3");
    captureDialog = "play-dialog-early-exit";
    Press("The game stops before its window", "vanilla");
    Set("fake_early.txt", null);
    Set("fake_exit.txt", "-1073741819");
    Press("The game crashes (0xC0000005)", "vanilla");
    Set("fake_exit.txt", null);

    Console.WriteLine("== Yuzu room (Settings > Online)");
    OpenSmash.Core.OnlineSettings.SaveRoomMode(Path.Combine(project, "config", "launcher.ini"), true);
    File.WriteAllText(Path.Combine(project, "config", "yuzu_client.json"), "{\"server\": \"room.example:24872\", \"nickname\": \"harness\", \"proxy_profile\": \"eden\"}");
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "modded");
    model.Play.OnShown();
    Settle();
    Console.WriteLine("  button: " + model.Play.PrimaryText + " | " + model.Play.Detail.Replace('\n', ' '));
    model.Play.PrimaryCommand.Execute(null);
    Settle();
    Capture("play-yuzu-room");
    var check = model.Play.Room!.CheckCommand.ExecuteAsync(null);
    Pump(() => check.IsCompleted, "the room's check");
    Settle();
    Console.WriteLine("  check setup: " + model.Play.Room.Status);
    Capture("play-yuzu-room-check");
    OpenSmash.Core.OnlineSettings.SaveRoomMode(Path.Combine(project, "config", "launcher.ini"), false);
    model.Play.CloseRoomCommand.Execute(null);
    Console.WriteLine("step aside " + aside + ", come back " + back);
}
// --mods-check: the Mods page's changes, against a copy whose tools\os_mods.py is the Mods stand-in (it records its calls in
// build\fake_tools.txt; the mods' details are build\fake_mods.json). Never against a real install: it deletes mods.
// Questions are answered yes; the pickers answer from a list (Pickers.Answer); the clipboard is Pickers.ClipboardText.
if (args.Contains("--mods-check"))
{
    string fake = Path.Combine(project, "tools", "os_mods.py");
    if (!File.Exists(fake) || !File.ReadAllText(fake).Contains("Mods page checks"))
    {
        Console.Error.WriteLine("--mods-check needs a copy with the Mods stand-in tools\\os_mods.py: it deletes mods");
        return 3;
    }
    Environment.SetEnvironmentVariable("OPENSMASH_WEBVIEW", "0");
    window.Height = size[1];
    Dialogs.Instance.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName != nameof(Dialogs.Current) || Dialogs.Instance.Current is not { } d) return;
        Console.WriteLine("  dialog: " + d.Title + " | " + d.Message.Replace('\n', ' '));
        Dispatcher.UIThread.Post(() => d.ConfirmCommand.Execute(null));
    };
    string build = Path.Combine(project, "build");
    long toolsAt = 0;
    void Tools()
    {
        string path = Path.Combine(build, "fake_tools.txt");
        if (!File.Exists(path)) return;
        string text = File.ReadAllText(path);
        foreach (string line in text[(int)Math.Min(toolsAt, text.Length)..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (!line.StartsWith("os_mods status")) Console.WriteLine("  tool: " + line.TrimEnd('\r'));
        toolsAt = text.Length;
    }
    void Wait(Task task, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool Done() => task.IsCompleted && !model.Mods.IsBusy && !model.Mods.IsLoading;
        while (!Done() && clock.ElapsedMilliseconds < 30000) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(20); }
        if (!Done()) { Console.Error.WriteLine("timed out: " + what); failures++; }
        if (task.IsFaulted) { Console.Error.WriteLine(what + ": " + task.Exception); failures++; }
        Settle();
    }
    var mine = model.Mods.Mine!;
    void Rows()
    {
        foreach (var r in mine.Rows)
            Console.WriteLine("  " + (r.IsChild ? "    " : "") + r.Title + " | " + r.Kind + " | " + r.State + " | " + (r.IsOn switch { true => "on", false => "off", null => "mixed" })
                              + (r.IsPick ? " | colors " + string.Join("/", r.Variants) + " = " + r.Variant : "")
                              + (r.HasThumb ? " | picture" : r.ShowsPicture ? " | no picture" : "")
                              + (r.IsGroup ? " | " + r.PartsText + (r.IsOpen ? " shown" : " hidden") : "")
                              + (r.IsLastChild ? " | last part" : ""));
    }
    ModRowViewModel Row(string title) => mine.Rows.First(r => r.Title.StartsWith(title));
    string handMade = Path.Combine(output, "hand-made mod");
    Directory.CreateDirectory(Path.Combine(handMade, "fighter"));
    File.WriteAllText(Path.Combine(handMade, "fighter", "x.txt"), "x");
    string listFile = Path.Combine(output, "friend-list.json");
    File.WriteAllText(listFile, "{}");
    Pickers.Answer = title => title.StartsWith("Add a mod") ? handMade : title.StartsWith("Save") ? Path.Combine(output, "saved-list.json")
                              : title.StartsWith("Open a friend") ? listFile : title.StartsWith("Add plugins") ? output : null;

    Console.WriteLine("== Installed (the saved list first, then os_mods.py status)");
    // (the first read, started when the screens before showed the page, answered what the saved list says: the rows must
    // be there without the page being shown again)
    Wait(Task.CompletedTask, "first read");
    Console.WriteLine("  after the first read, before showing the page again: " + mine.Rows.Count + " rows, spinner " + mine.ShowsSpinner);
    if (mine.Rows.Count == 0 || mine.ShowsSpinner) { Console.Error.WriteLine("the first read showed no rows"); failures++; }
    model.Show("Mods");
    Wait(Task.CompletedTask, "status");
    // (the spinner of the first read is in the "mods" picture of the screens before these checks)
    Console.WriteLine("  read: spinner " + mine.ShowsSpinner);
    Rows();
    Console.WriteLine("  new mods: " + mine.NewModsText);
    Console.WriteLine("  notes: " + mine.PluginNote + " | " + mine.HdrNote);
    Capture("mods-installed");
    // (scrolled down: the big title folds away, Browse mods goes onto the tabs' line; back at the top, it comes back)
    var modList = window.GetVisualDescendants().OfType<ItemsControl>().First(v => v.Name == "ModList").GetVisualDescendants().OfType<ScrollViewer>().First();
    modList.Offset = new Avalonia.Vector(0, 200);
    Settle(); Settle();
    Console.WriteLine("  scrolled: folded " + model.Mods.IsCompact + ", Browse on the tabs' line " + model.Mods.ShowsCompactBrowse);
    Capture("mods-compact");
    modList.Offset = new Avalonia.Vector(0, 0);
    Settle(); Settle();
    Console.WriteLine("  back at the top: folded " + model.Mods.IsCompact);

    Console.WriteLine("== Warnings filter, then a search");
    mine.Filters.First(f => f.Key == "warn").ChooseCommand.Execute(null);
    Settle();
    Rows();
    Capture("mods-warnings");
    mine.Filters.First(f => f.Key == "all").ChooseCommand.Execute(null);
    mine.Search = "palette";
    Settle();
    Rows();
    mine.Search = "";

    Console.WriteLine("== Neon Battlefield off");
    Wait(Row("Neon Battlefield").ToggleCommand.ExecuteAsync(null), "toggle");
    Tools();
    Console.WriteLine("  now: " + Row("Neon Battlefield").State + " " + Row("Neon Battlefield").IsOn);

    Console.WriteLine("== Midnight Palettes: Blue");
    Row("Midnight Palettes").Variant = "Blue";
    Wait(Task.Delay(300), "pick");
    Tools();
    Console.WriteLine("  now: " + Row("Midnight Palettes").Variant + " " + Row("Midnight Palettes").IsOn);

    Console.WriteLine("== Shadow (a group) off, then its parts hidden");
    Wait(Row("Shadow The Hedgehog").ToggleCommand.ExecuteAsync(null), "group");
    Tools();
    Row("Shadow The Hedgehog").OpenCommand.Execute(null);
    Settle();
    Rows();
    // (shown again: its parts go back right under it, the other rows as they were)
    var before = mine.Rows.ToList();
    Row("Shadow The Hedgehog").OpenCommand.Execute(null);
    Settle();
    int at = mine.Rows.IndexOf(Row("Shadow The Hedgehog"));
    Console.WriteLine("  shown again: " + string.Join(", ", mine.Rows.Skip(at).Take(3).Select(r => (r.IsChild ? "part " : "") + r.Title))
                      + "; other rows kept: " + before.All(mine.Rows.Contains));
    Row("Shadow The Hedgehog").OpenCommand.Execute(null);
    Settle();

    Console.WriteLine("== Sans Moveset on (its plugin built)");
    Wait(Row("Sans Moveset").ToggleCommand.ExecuteAsync(null), "sans");
    Tools();
    Console.WriteLine("  now: " + Row("Sans Moveset").State);

    Console.WriteLine("== Delete Purple Hexagon");
    Wait(Row("Purple Hexagon").RemoveCommand.ExecuteAsync(null), "remove");
    Tools();
    Console.WriteLine("  folder left: " + Directory.Exists(Path.Combine(project, "mods", "Purple Hexagon CSS_ SSS & Title Screen")));

    Console.WriteLine("== The new mod found: turned on");
    Wait(mine.TurnOnNewModsCommand.ExecuteAsync(null), "new mods");
    Tools();
    Console.WriteLine("  still new: " + mine.HasNewMods + "; known: " + File.ReadAllText(Path.Combine(build, "work", "known_mods.txt")).Contains("Hand copied mod"));

    Console.WriteLine("== Add a mod's folder (copied)");
    Wait(mine.AddCommand.ExecuteAsync(null), "add");
    Tools();
    Console.WriteLine("  copied: " + File.Exists(Path.Combine(project, "mods", "hand-made mod", "fighter", "x.txt")));

    Console.WriteLine("== Check mods");
    Wait(mine.CheckModsCommand.ExecuteAsync(null), "check");
    Tools();
    Console.WriteLine("  " + mine.CheckText.Replace("\n", " / ") + " || " + mine.UpdatesText.Replace("\n", " / "));
    Capture("mods-check");
    Wait(mine.InstallUpdatesCommand.ExecuteAsync(null), "updates");
    Tools();

    Console.WriteLine("== The switches edit the preset Tourney");
    mine.SelectedPreset = mine.Presets.First(p => p.Name.StartsWith("Tourney"));
    Settle();
    Console.WriteLine("  note: " + mine.PresetNote);
    Wait(Row("Classic Effects").ToggleCommand.ExecuteAsync(null), "preset toggle");
    Wait(Row("Sunset Stadium").ToggleCommand.ExecuteAsync(null), "preset toggle");
    Tools();
    Rows();
    Capture("mods-preset");
    Console.WriteLine("  presets: " + File.ReadAllText(Path.Combine(project, "config", "launch_presets.json")).Replace("\n", "").Replace("  ", ""));
    mine.SelectedPreset = mine.Presets[0];

    Console.WriteLine("== Plugins");
    model.Mods.ShowTab("Plugins");
    Settle();
    foreach (var p in model.Mods.Plugins!.Rows) Console.WriteLine("  " + p.Badge + " | " + p.Name + " " + p.Version + " | " + p.Source);
    Console.WriteLine("  note: " + model.Mods.Plugins.Note);
    Capture("mods-plugins");
    Wait(model.Mods.Plugins.DownloadMissingCommand.ExecuteAsync(null), "fetch");
    Wait(model.Mods.Plugins.RefreshPluginsCommand.ExecuteAsync(null), "refresh");
    Tools();
    Console.WriteLine("  log: " + model.Mods.Plugins.Log.Replace("\n", " / ") + "; note now: '" + model.Mods.Plugins.Note + "'");

    Console.WriteLine("== Presets");
    model.Mods.ShowTab("Presets");
    Settle();
    var presets = model.Mods.Presets!;
    foreach (var p in presets.Rows) Console.WriteLine("  " + (p.IsDefault ? "* " : "  ") + p.Name + " | " + p.ModsText + " | " + p.MissingText + " | " + p.CodeChoice);
    Capture("mods-presets");
    presets.Rows[1].Name = "Skins only";
    presets.Rows[1].Rename();
    presets.Rows[1].ToggleDefaultCommand.Execute(null);
    presets.Rows[1].CodeChoice = presets.Rows[1].CodeChoices[2];
    presets.SaveCurrentCommand.Execute(null);
    Settle();
    Wait(presets.Rows[0].DeleteCommand.ExecuteAsync(null), "delete preset");
    foreach (var p in presets.Rows) Console.WriteLine("  " + (p.IsDefault ? "* " : "  ") + p.Name + " | " + p.ModsText + " | " + p.CodeChoice);
    presets.NewCommand.Execute(null);
    Settle();
    Console.WriteLine("  New preset → tab " + model.Mods.SelectedTab?.Id + ", editing " + mine.SelectedPreset?.Name);
    mine.SelectedPreset = mine.Presets[0];

    Console.WriteLine("== Share");
    var share = model.Mods.Share!;
    Wait(share.CopyCodeCommand.ExecuteAsync(null), "copy code");
    Console.WriteLine("  clipboard: " + Pickers.ClipboardText);
    Wait(share.PasteCodeCommand.ExecuteAsync(null), "paste code");
    Wait(share.SaveListCommand.ExecuteAsync(null), "save list");
    Console.WriteLine("  saved: " + File.Exists(Path.Combine(output, "saved-list.json")));
    Tools();

    Console.WriteLine("== Browse: the page's messages (its web view is not made here)");
    model.Mods.ShowTab("Browse");
    Settle();
    Capture("mods-browse");
    var browse = model.Mods.Browse!;
    var scripts = new List<string>();
    browse.Script = s => { scripts.Add(s); return Task.CompletedTask; };
    Wait(browse.MessageAsync("{\"type\":\"ready\"}"), "ready");
    Wait(browse.MessageAsync("{\"type\":\"install\",\"modId\":\"5555\",\"name\":\"Cool Mod\"}"), "install");
    Wait(browse.MessageAsync("{\"type\":\"install\",\"modId\":\"55; rm\",\"name\":\"Bad\"}"), "bad id");
    Wait(browse.MessageAsync("{\"type\":\"install_plugin\",\"name\":\"Smashline\",\"url\":\"https://github.com/HDR-Development/smashline\"}"), "plugin");
    Wait(browse.MessageAsync("{\"type\":\"install_plugin\",\"name\":\"Evil\",\"url\":\"https://example.com/x\"}"), "bad plugin");
    Wait(browse.MessageAsync("{\"type\":\"remove\",\"modId\":\"5555\",\"name\":\"Cool Mod\"}"), "remove");
    Wait(browse.MessageAsync("not json"), "garbage");
    Tools();
    // (the page itself: Launcher2's own, with the fonts and the theme put in; a theme chosen while it is open goes to it)
    string page = browse.Html();
    bool pageOk = page.Contains("window.__osm") && page.Contains("@font-face") && !page.Contains("/*@osm-fonts*/")
                  && page.Contains("window.__osm.setTheme(") && page.Contains("invokeCSharpAction");
    Console.WriteLine("  page: " + page.Length + " chars, fonts and theme in: " + pageOk);
    if (!pageOk) failures++;
    int scriptsBefore = scripts.Count;
    var res = Application.Current!.Resources;
    var (wasAccent, wasBackground, wasText) = ((Avalonia.Media.Color)res["AccentColor"]!, (Avalonia.Media.Color)res["BackgroundColor"]!, (Avalonia.Media.Color)res["TextColor"]!);
    OpenSmash.Launcher2.Services.ThemeService.Apply(Avalonia.Media.Color.Parse("#268bd2"), Avalonia.Media.Color.Parse("#fdf6e3"), Avalonia.Media.Color.Parse("#073642"));
    Settle();
    bool pushed = scripts.Skip(scriptsBefore).Any(s => s.Contains("setTheme(") && s.Contains("\"--bg\":\"#fdf6e3\"") && s.EndsWith(",true);"));
    Console.WriteLine("  theme change pushed to the page: " + pushed);
    if (!pushed) failures++;
    scripts.RemoveRange(scriptsBefore, scripts.Count - scriptsBefore);
    OpenSmash.Launcher2.Services.ThemeService.Apply(wasAccent, wasBackground, wasText);
    Settle();
    foreach (string s in scripts) Console.WriteLine("  script: " + (s.Length > 160 ? s[..160] + "…" : s));
    browse.MessageAsync("{\"type\":\"escape\"}").Wait();
    Settle();
    Console.WriteLine("  after escape: browsing " + model.Mods.IsBrowsing);
    Console.WriteLine("  new mods left: " + string.Join(", ", model.Mods.NewMods));

    Console.WriteLine("== Play while a change runs");
    File.WriteAllText(Path.Combine(build, "fake_flags.json"), "{\"delay\": 1.5}");
    var slow = Row("Minimal HUD").ToggleCommand.ExecuteAsync(null);
    Thread.Sleep(300);
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine("  mods busy: " + model.Mods.IsBusy + "; why not: " + model.Mods.Service!.WhyNot());
    Wait(slow, "slow toggle");
    File.WriteAllText(Path.Combine(build, "fake_flags.json"), "{}");
    Tools();
    Rows();
    Capture("mods-end");

    Console.WriteLine("== Play > Modded > Manage mods");
    model.Show("Play");
    model.Play.SelectedMode = model.Play.Modes.First(m => m.Id == "modded");
    Settle();
    Console.WriteLine("  modded: " + model.Play.IsModded + ", presets shown: " + model.Play.HasPresets);
    Capture("mods-play-modded");
    model.Play.ManageModsCommand.Execute(null);
    Settle();
    Console.WriteLine("  page: " + model.SelectedNav?.English + ", tab: " + model.Mods.SelectedTab?.Id);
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
