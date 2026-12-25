using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;

// Mods > Presets (Visuals/PresetsArtwork.cs) and Play Modded with a preset (MainWindow.Presets.cs), with made-up mods and an
// os_mods.py that only switches a list of them.
static class PresetChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    const string FakeTool = """
import json,sys,pathlib
root=pathlib.Path(__file__).resolve().parent.parent
index=root/'mods'/'mods.json'
state=json.loads(index.read_text())
cmd=sys.argv[1]
if cmd=='status':
 mods=[{'name':n,'title':m.get('title',n),'enabled':m['enabled'],'plugins':m.get('plugins',[]),'author':m.get('author',''),'group':m.get('group',''),'variant_group':m.get('pick',False),'thumb':str(root/'mods'/n/'thumb.png')} for n,m in state['mods'].items()]
 mods.append({'name':':code_patches','title':'ARCropolis code patches','enabled':True})
 print(json.dumps({'mods':mods}))
else:
 with (root/'calls.txt').open('a') as f:f.write(' '.join(sys.argv[1:])+'\n')
 if cmd=='switch' and (root/'fail').exists() and sys.argv[-1]=='on':
  print('RESULT '+json.dumps({'ok':False,'error':'synthetic failure'}));sys.exit()
 if cmd=='switch':
  for n in sys.argv[2:-1]:
   if n==':code_patches':state['code_patches']=sys.argv[-1]=='on'
   else:state['mods'][n]['enabled']=sys.argv[-1]=='on'
  index.write_text(json.dumps(state))
 if cmd in ('enable','disable'):
  for n in sys.argv[2:]:state['mods'][n]['enabled']=cmd=='enable'
  index.write_text(json.dumps(state))
 print('RESULT '+json.dumps({'ok':True}))
""";

    static void Finish(Task task, Func<bool>? orUntil = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted && orUntil?.Invoke() != true) { Dispatcher.UIThread.RunJobs(); if (DateTime.UtcNow > deadline) throw new TimeoutException("Preset check timed out"); Thread.Sleep(5); }
        if (task.IsCompleted) task.GetAwaiter().GetResult();
    }

    public static void Run(string root, string? screenshotDir)
    {
        string home = Path.Combine(root, "presets");
        foreach (string folder in new[] { "runtime", "tools", "mods", "config" }) Directory.CreateDirectory(Path.Combine(home, folder));
        File.WriteAllText(Path.Combine(home, "tools", "os_mods.py"), FakeTool);
        var project = new Project(home, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic fixture");
        (string Name, bool On, bool Plugin)[] all = [("Green Mario", true, false), ("Night Stage", false, false), ("Pink Mario", false, false), ("Smash Remix Music", true, false), ("Victory Fix", true, true),
            ("Arena Lights", false, false), ("Classic Menu", true, false), ("Retro Announcer", false, false), ("Stage Pack Dawn", false, false), ("Stage Pack Dusk", false, false), ("Winter Outfits", false, false), ("Zero Suit Recolor", false, false)];
        string index = Path.Combine(home, "mods", "mods.json");
        File.WriteAllText(index, JsonSerializer.Serialize(new { mods = all.ToDictionary(m => m.Name, m => new { enabled = m.On, plugins = m.Plugin ? new[] { "x.nro" } : [] }) }));
        foreach (var m in all) Directory.CreateDirectory(Path.Combine(home, "mods", m.Name));
        // (made-up pictures for some of them)
        for (int i = 0; i < all.Length; i++)
        {
            if (i % 4 == 3) continue;
            using var pic = new SkiaSharp.SKBitmap(320, 180); using var to = new SkiaSharp.SKCanvas(pic); using var paint = new SkiaSharp.SKPaint { IsAntialias = true };
            to.Clear(SkiaSharp.SKColor.FromHsv(i * 47 % 360, 70, 80));
            for (int k = 0; k < 7; k++) { paint.Color = SkiaSharp.SKColor.FromHsv((i * 47 + k * 25) % 360, 60, 95 - k * 8); to.DrawCircle(30 + k * 45, 40 + k * i * 37 % 130, 20 + k * 7, paint); }
            using var data = pic.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90); File.WriteAllBytes(Path.Combine(home, "mods", all[i].Name, "thumb.png"), data.ToArray());
        }
        string[] On() { using var doc = JsonDocument.Parse(File.ReadAllText(index)); return doc.RootElement.GetProperty("mods").EnumerateObject().Where(m => m.Value.GetProperty("enabled").GetBoolean()).Select(m => m.Name).Order().ToArray(); }
        string[] own = On();

        var window = new MainWindow([], home, enableBackgroundActions: false);
        window.Show(); window.Width = 1440; window.Height = 810;
        var surface = window.Surface; surface.FrozenTime = 10;
        T Get<T>(string field) => (T)typeof(OpenSmash.Visuals.ClassicSurface).GetField(field, Any)!.GetValue(surface)!;
        var hits = Get<List<(string Id, System.Drawing.RectangleF R)>>("_hits");
        void Frame(string? name = null)
        {
            Dispatcher.UIThread.RunJobs();
            surface.FrozenTime += 5; surface.InvalidateVisual(); window.CaptureRenderedFrame()?.Dispose();
            surface.FrozenTime += 5; surface.InvalidateVisual();   // (a second time: the flash of what was just selected is over)
            using var frame = window.CaptureRenderedFrame();
            if (screenshotDir != null && name != null) frame!.Save(Path.Combine(screenshotDir, name + ".png"));
        }
        void Set(string field, object value) => typeof(OpenSmash.Visuals.ClassicSurface).GetField(field, Any)!.SetValue(surface, value);
        void Key(PhysicalKey key) { window.KeyPressQwerty(key, RawInputModifiers.None); window.KeyReleaseQwerty(key, RawInputModifiers.None); }   // (to the control that has the focus)
        void Mods() => Finish((Task)typeof(MainWindow).GetMethod("RefreshMods", Any)!.Invoke(window, null)!);
        LaunchPresets Saved() => LaunchPresets.Load(home);
        string Line() => (string)typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("ModdedLine", Any)!.Invoke(surface, null)!;
        string Note() => (string)typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("PresetNote", Any)!.Invoke(surface, [false])!;
        string Focus() => Get<string>("_presetFocus"); string Hover() => Get<string>("_hover");
        LaunchPreset Shown() => Get<LaunchPresets>("_presets").Find(Get<string>("_presetEdit"));
        List<string> Rows() => ((System.Collections.IList)typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("PresetMods", Any)!.Invoke(surface, [Shown()])!).Cast<(string Name, string, bool, bool)>().Select(r => r.Name).ToList();
        List<string> Offered() => Get<System.Collections.IList>("_pickShown").Cast<object>().Select(o => (string)((System.Runtime.CompilerServices.ITuple)o)[1]!).ToList();
        // (as a player with the mouse: Add mods, the boxes, Add)
        void Put(params string[] mods) { surface.Activate("ps:add"); Frame(); foreach (string m in mods) surface.Activate("ps:ask:pick:" + Offered().IndexOf(m)); surface.Activate("ps:ask:add"); }
        void TakeOut(string mod) { Frame(); surface.Activate("ps:out:" + Rows().IndexOf(mod)); }
        void Click(string id) { Frame(); var at = hits.Last(h => h.Id == id).R; var p = new Avalonia.Point(at.X + at.Width / 2, at.Y + at.Height / 2); window.MouseMove(p); Dispatcher.UIThread.RunJobs(); Frame(); window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Dispatcher.UIThread.RunJobs(); Frame(); }

        Mods();
        Check(Line().Contains("4 mods"), "presets: without one, Modded says how many mods are on (the code patches' switch is not a mod)");
        surface.Navigate("play"); surface.OpenPlayMenu("mods"); Frame("modded-1440x810");
        foreach (string id in new[] { "room", "list", "presets" }) { typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hover", Any)!.SetValue(surface, "play:mods:" + id); Frame("modded-" + id); }
        typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hover", Any)!.SetValue(surface, "");
        surface.Navigate("mods_home"); Frame("mods-presets-button");
        Check(hits.Any(h => h.Id == "act:presets"), "presets: the Mods page has a Presets button");
        surface.Activate("act:presets"); Frame("presets-empty");
        Check(surface.CurrentView == "presets" && hits.Any(h => h.Id == "ps:new") && hits.Any(h => h.Id == "nav:back"), "presets: the page opens empty, with New preset and Back");

        surface.Activate("ps:new"); Frame("presets-new");
        var box = Get<TextBox>("_presetName");
        Check(surface.HasPrompt && box.IsVisible && box.Text == "My preset", "presets: New preset asks for a name");
        surface.Activate("nav:play"); Check(surface.CurrentView == "presets", "presets: the page behind the box is blocked");
        Check(!hits.Any(h => h.Id is "ps:ask:empty" or "ps:ask:current"), "presets: and for nothing else");
        box.Text = "  "; surface.Activate("ps:ask:save"); Check(surface.HasPrompt && Saved().Presets.Count == 0, "presets: an empty name is not taken");
        box.Text = "Everyday"; Key(PhysicalKey.Enter); Frame("presets-new-empty");
        Check(!surface.HasPrompt && Saved().Presets.Single() is { Name: "Everyday", Mods.Count: 0, CodePatches: null } && Saved().Default == null, "presets: a new one is empty, saved at once, and not in use");
        Check(Get<string>("_presetEdit") == Saved().Presets[0].Id && Focus() == "ps:add", "presets: it opens, on Add mods");

        // Add mods: the keys
        Key(PhysicalKey.Enter); Frame("presets-add");
        Check(surface.HasPrompt && Offered().SequenceEqual(all.Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase)) && Get<int>("_pickRows") == 8 && Hover() == "ps:ask:pick:0", "presets: Add mods lists every installed mod, eight at a time, from the first");
        Key(PhysicalKey.Enter); Key(PhysicalKey.ArrowDown); Key(PhysicalKey.Enter); Key(PhysicalKey.ArrowDown); Key(PhysicalKey.Enter); Key(PhysicalKey.Enter); Frame("presets-add-ticked");
        Check(Get<HashSet<string>>("_pickOn").Order().SequenceEqual(["Arena Lights", "Classic Menu"]) && Saved().Presets[0].Mods.Count == 0, "presets: Enter ticks and unticks; nothing is added yet");
        for (int i = 0; i < 20; i++) Key(PhysicalKey.ArrowDown); Frame();
        Check(Hover() == "ps:ask:add" && Get<int>("_pickFirst") == all.Length - 8, "presets: the list scrolls under the keys, then comes Add (" + Hover() + ")");
        Key(PhysicalKey.Escape); Check(!surface.HasPrompt && Saved().Presets[0].Mods.Count == 0 && Focus() == "ps:add", "presets: Esc leaves without adding or asking");
        surface.Activate("ps:add"); Frame(); Check(Get<HashSet<string>>("_pickOn").Count == 0, "presets: opened again, nothing is ticked");
        window.KeyTextInput("stage pack"); Frame("presets-add-search"); Check(Offered().SequenceEqual(["Stage Pack Dawn", "Stage Pack Dusk"]), "presets: typing searches");
        surface.Activate("ps:ask:pick:1"); for (int i = 0; i < 10; i++) Key(PhysicalKey.Backspace); window.KeyTextInput("xyz"); Frame("presets-add-none"); Check(Offered().Count == 0, "presets: a search can find nothing");
        for (int i = 0; i < 3; i++) Key(PhysicalKey.Backspace); surface.Activate("ps:ask:add"); Frame();
        Check(!surface.HasPrompt && Saved().Presets[0].Mods.SequenceEqual(["Stage Pack Dusk"]), "presets: what was ticked before the search is added");
        // and the mouse
        Click("ps:add"); Click("ps:ask:pick:0"); Click("ps:ask:pick:3"); Frame("presets-add-mouse"); Click("ps:ask:add");
        Check(!surface.HasPrompt && Saved().Presets[0].Mods.Count == 3 && !Offered().Contains("Stage Pack Dusk"), "presets: by mouse two more, and the one that is in it was not offered");
        string first = Rows()[0]; var over = hits.First(h => h.Id == "ps:mod:0").R; window.MouseMove(new(over.X + 200, over.Y + over.Height / 2)); Frame("presets-mouse-x");
        Click("ps:out:0"); Check(!surface.HasPrompt && Saved().Presets[0].Mods.Count == 2 && !Saved().Presets[0].Mods.Contains(first), "presets: the x takes a mod out at once");
        window.MouseMove(new(5, 5)); Frame();
        // taken out with the keys; the selection stays in the list
        surface.Activate("ps:sel:" + Saved().Presets[0].Id); Key(PhysicalKey.Enter); Check(Focus() == "ps:use", "presets: Enter goes into the preset (" + Focus() + ")");
        Key(PhysicalKey.ArrowDown); Key(PhysicalKey.ArrowDown); Key(PhysicalKey.Delete); Check(Saved().Presets[0].Mods.Count == 1 && Focus() == "ps:mod:0", "presets: Delete takes one out");
        Key(PhysicalKey.Delete); Check(Saved().Presets[0].Mods.Count == 0 && Focus() == "ps:add" && On().SequenceEqual(own), "presets: and the last one; nothing was switched on the way");
        // every mod in it, and one with colors
        Put(all.Select(m => m.Name).ToArray()); surface.Activate("ps:add"); Frame("presets-add-all");
        Check(Offered().Count == 0 && hits.Any(h => h.Id == "ps:ask:cancel") && !hits.Any(h => h.Id == "ps:ask:add"), "presets: with every mod in it there is only Close"); Key(PhysicalKey.Escape);
        foreach (string mod in all.Select(m => m.Name).Except(own)) TakeOut(mod);
        Check(Saved().Presets[0].Mods.Order().SequenceEqual(own), "presets: and out again, all but four");

        surface.Activate("ps:new"); Frame(); box.Text = "Tournament"; surface.Activate("ps:ask:save");
        Check(Saved().Presets[1] is { Name: "Tournament", Mods.Count: 0 }, "presets: a second one is as empty");
        Put("Victory Fix", "Pink Mario");
        // Code patches and Use this preset are held before they change
        surface.Activate("ps:sel:" + Saved().Presets[1].Id); Key(PhysicalKey.Enter); Key(PhysicalKey.ArrowRight); Check(Saved().Default == null, "presets: Right alone does not put it in use");
        Key(PhysicalKey.Enter); Frame("presets-held"); Key(PhysicalKey.ArrowRight); Check(Saved().Default == null, "presets: while it is held nothing is kept yet"); Key(PhysicalKey.Escape); Check(Saved().Default == null && Focus() == "ps:use" && surface.CurrentView == "presets", "presets: Esc lets it as it was");
        Key(PhysicalKey.Enter); Key(PhysicalKey.ArrowRight); Key(PhysicalKey.Enter); Check(Saved().Default == Saved().Presets[1].Id, "presets: Enter, Right, Enter puts it in use");
        surface.Activate("ps:sel:" + Saved().Presets[0].Id); surface.Activate("ps:use:opt:1"); Check(Saved().Default == Saved().Presets[0].Id, "presets: another one in use takes its place"); surface.Activate("ps:use:opt:0"); Check(Saved().Default == null, "presets: and none is");
        surface.Activate("ps:sel:" + Saved().Presets[1].Id); Click("ps:use:opt:1"); Click("ps:code:opt:1"); window.MouseMove(new(5, 5));
        var tournament = Saved().Presets[1];
        Check(tournament.Mods.Order().SequenceEqual(["Pink Mario", "Victory Fix"]) && tournament.CodePatches == false && Saved().Default == tournament.Id, "presets: mods, code patches and the one in use are saved");
        surface.Activate("ps:rename"); Frame("presets-rename"); box.Text = "Tournament night"; Key(PhysicalKey.Enter);
        Check(Saved().Presets[1].Name == "Tournament night" && On().SequenceEqual(own), "presets: renamed with Enter; editing switches no mod");
        surface.Navigate("play"); Frame("play-preset");
        surface.OpenPlayMenu("mods"); Frame("modded-preset");
        window.Width = 800; window.Height = 1000; Frame("modded-800x1000"); window.Width = 1440; window.Height = 810; Frame();
        Check(((string)typeof(OpenSmash.Visuals.ClassicSurface).GetProperty("ModdedPreset", Any)!.GetValue(surface)!)is var strip && strip.Contains("Tournament night") && strip.Contains("mods"), "presets: Modded's menu names the preset in use on its strip, and says how many mods it has (" + strip + ")");
        surface.Navigate("mods"); Frame("mods-preset-used"); Check(Note() == "Modded plays the preset \"Tournament night\".", "presets: and so does the Mods page (" + Note() + ")");

        // Play Modded: SwitchPreset is the step before the plugin check
        Task<bool> Switch() => (Task<bool>)typeof(MainWindow).GetMethod("SwitchPreset", Any)!.Invoke(window, null)!;
        bool Play() { var task = Switch(); Finish(task); Check(!surface.OperationRunning, "presets: nothing is left running"); return task.Result; }
        string calls = Path.Combine(home, "calls.txt");
        File.WriteAllText(Path.Combine(home, "fail"), "");
        Check(!Play() && surface.HasPrompt && Saved().Base!.Mods.Order().SequenceEqual(own), "presets: a switch that fails starts nothing and keeps the player's own set");
        surface.Activate("modal:yes"); File.Delete(Path.Combine(home, "fail"));
        Check(Play() && On().SequenceEqual(["Pink Mario", "Victory Fix"]), "presets: Play turns the preset's mods on and the others off");
        Check(LaunchPresets.CodePatchesSetting(home) == false && Saved().Applied == tournament.Id && Saved().Base!.Mods.Order().SequenceEqual(own), "presets: its code patches too, and the player's own set is kept");
        File.Delete(calls);
        Check(Play() && On().SequenceEqual(["Pink Mario", "Victory Fix"]) && Saved().Base!.Mods.Order().SequenceEqual(own), "presets: played again before they came back, the own set that is kept is still the player's");
        surface.Navigate("play"); surface.OpenPlayMenu("mods"); Frame("modded-preset-played");
        Check(hits.Where(h => h.Id.StartsWith("play:mods")).Select(h => h.Id).Distinct().Order().SequenceEqual(["play:mods", "play:mods:list", "play:mods:presets", "play:mods:room"]), "presets: Modded's menu has Play, Private room, Manage mods and the preset (" + string.Join(", ", hits.Where(h => h.Id.StartsWith("play:mods")).Select(h => h.Id).Distinct()) + ")");
        { var was = Saved().Default; var order = Saved().Presets.Select(p => p.Id).ToList(); var seen = new List<string?>();
          for (int i = 0; i <= order.Count; i++) { surface.Activate("play:mods:presets"); Frame(i == 0 ? "modded-preset-next" : null); seen.Add(Saved().Default); }
          int from = was == null ? -1 : order.IndexOf(was); var want = Enumerable.Range(1, order.Count + 1).Select(i => (from + i) % (order.Count + 1) is var k && k < order.Count ? order[k] : null).ToList();
          Check(surface.CurrentView == "play" && seen.SequenceEqual(want) && Saved().Default == was, "presets: the preset tile on Modded goes through every preset and none, and round (" + string.Join(", ", seen.Select(x => x ?? "none")) + ")"); }
        { var was = Saved().Default; var order = Saved().Presets.Select(p => p.Id).Append(null).ToList(); int from = order.IndexOf(was);
          surface.GetType().GetField("_sel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(surface, 1); Frame();
          Key(PhysicalKey.ArrowRight); Frame(); var right = Saved().Default; Key(PhysicalKey.ArrowLeft); Frame(); var back = Saved().Default; Key(PhysicalKey.ArrowLeft); Frame(); var left = Saved().Default; Key(PhysicalKey.ArrowRight); Frame();
          Check(right == order[(from + 1) % order.Count] && back == was && left == order[(from + order.Count - 1) % order.Count] && Saved().Default == was && Get<int>("_sel") == 1, "presets: Right and Left on the strip step through the presets, both ways, and stay on it"); }
        surface.Activate("play:mods:list"); Frame(); Check(surface.CurrentView == "mods_home", "presets: Manage mods opens the Mods menu");
        Key(PhysicalKey.Escape); Frame(); Check(surface.CurrentView == "play" && Get<string>("_playOpen") == "mods", "presets: and Esc goes back to Modded's menu");
        surface.Navigate("mods"); Frame("mods-preset-on");
        Check(Note() == "Playing the preset \"Tournament night\". Your own mods come back when the game closes.", "presets: the Mods page says that a preset is played (" + Note() + ")");
        var asked = new List<string>(); Action<string> hear = asked.Add; surface.ActionRequested += hear; surface.Activate("modtoggle:0"); surface.Activate("modrow:7"); surface.ActionRequested -= hear;
        Check(asked.Count == 0, "presets: and the mods can't be switched meanwhile");

        // The game is over: the player's own set comes back, whatever went on
        Task<string?> Back() => (Task<string?>)typeof(MainWindow).GetMethod("OwnModsBack", Any)!.Invoke(window, null)!;
        string? After() { var back = Back(); Finish(back); Check(!surface.OperationRunning, "presets: nothing is left running after the game"); return back.Result; }
        surface.GameRunning = true; Check(After() == "" && Saved().Base != null, "presets: not while a game still runs"); surface.GameRunning = false;
        File.WriteAllText(Path.Combine(home, "fail"), "");
        Check(After() is { Length: > 0 } && Saved().Base!.Mods.Order().SequenceEqual(own) && Note() == "Your own mods are not back yet.", "presets: could they not be put back, they stay kept, and Mods says so");
        var told = (Task)typeof(MainWindow).GetMethod("OwnModsHome", Any)!.Invoke(window, null)!; Finish(told); Frame("presets-not-back"); Check(surface.HasPrompt, "presets: it is told"); surface.Activate("modal:yes");
        told = (Task)typeof(MainWindow).GetMethod("OwnModsHome", Any)!.Invoke(window, null)!; Finish(told); Check(!surface.HasPrompt, "presets: once");
        Check(!Play() && surface.HasPrompt, "presets: pressing Play tells it again"); surface.Activate("modal:yes"); File.Delete(Path.Combine(home, "fail"));
        // (a mod installed while the game ran)
        var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(index))!; state["mods"]!["Fresh Mod"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = true }; File.WriteAllText(index, state.ToJsonString());
        Check(After() == null && On().SequenceEqual(own.Append("Fresh Mod").Order()) && LaunchPresets.CodePatchesSetting(home) == null, "presets: then the own mods and code patches are back, and a mod installed meanwhile stays on");
        Check(Saved() is { Base: null, Applied: null } && Saved().Default == tournament.Id && Note() == "Modded plays the preset \"Tournament night\".", "presets: the preset stays in use");
        state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(index))!; ((System.Text.Json.Nodes.JsonObject)state["mods"]!).Remove("Fresh Mod"); File.WriteAllText(index, state.ToJsonString()); Mods();
        // (a launcher that opens after one that is gone, and with a file from before "off" was kept in it)
        Check(Play() && On().SequenceEqual(["Pink Mario", "Victory Fix"]), "presets: played once more");
        var file0 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(LaunchPresets.PathIn(home)))!; ((System.Text.Json.Nodes.JsonObject)file0["base"]!).Remove("off"); File.WriteAllText(LaunchPresets.PathIn(home), file0.ToJsonString());
        var opened = new MainWindow([], home, enableBackgroundActions: false); opened.Show(); var look = (Task)typeof(MainWindow).GetMethod("CheckExternalChanges", Any)!.Invoke(opened, [false, true])!; Finish(look, () => opened.Surface.HasPrompt);
        Check(On().SequenceEqual(own) && Saved().Base == null && Saved().Default == tournament.Id, "presets: the next launcher puts them back as well"); opened.Close(); window.Activate(); surface.Focus(); Mods();
        surface.Navigate("presets"); surface.Activate("ps:sel:" + tournament.Id); surface.Activate("ps:use:opt:0");
        Check(Saved().Default == null && Line().Contains("4 mods") && Note() == "", "presets: with none in use, Modded counts the player's own mods again");
        Check(Play() && On().SequenceEqual(own) && Saved().Base == null, "presets: and Play plays those");

        // PrepareExternalChanges: Vanilla leaves the presets alone, Modded switches
        Task<bool> Prepare() => (Task<bool>)typeof(MainWindow).GetMethod("PrepareExternalChanges", Any)!.Invoke(window, [true, false])!;
        surface.Activate("ps:use:opt:1");
        surface.SetLaunchMode("vanilla"); var vanilla = Prepare(); Finish(vanilla);
        Check(vanilla.Result && On().SequenceEqual(own), "presets: Play vanilla switches nothing");
        surface.SetLaunchMode("mods"); var modded = Prepare(); Finish(modded);
        Check(modded.Result && On().SequenceEqual(["Pink Mario", "Victory Fix"]), "presets: Play modded switches to the preset in use"); After();

        // a mod of the preset that is gone
        var edited = Saved(); edited.Find(tournament.Id).Mods.Add("Removed Pack"); edited.Save(home);
        Check(!Play() && surface.HasPrompt, "presets: a mod no longer installed is said and nothing starts"); Frame("presets-missing");
        surface.Activate("modal:yes"); Frame();
        Check(surface.CurrentView == "presets" && Get<string>("_presetEdit") == tournament.Id, "presets: that message opens the preset");
        Check(Focus() == "ps:mod:0" && Rows()[0] == "Removed Pack", "presets: on the missing mod"); Frame("presets-missing-row"); Key(PhysicalKey.Delete); Check(!Saved().Find(tournament.Id).Mods.Contains("Removed Pack"), "presets: the missing mod is taken out");

        // the page as it is used: several presets, narrow windows, keys
        edited = Saved(); edited.Find(tournament.Id).Mods.Add("Removed Pack");
        edited.Add("A long name for a preset, 40 characters!", all.Select(m => m.Name), null); edited.Add("Solo", ["Green Mario"], true); edited.Save(home);
        surface.Navigate("mods_home"); surface.Navigate("presets");
        foreach (string id in new[] { tournament.Id, edited.Presets[2].Id })
            foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (960, 1040), (800, 1000) })
            {
                window.Width = w; window.Height = h; surface.Activate("ps:sel:" + id); Set("_presetFocus", "ps:sel:" + id);
                Frame($"presets-{(id == tournament.Id ? "default" : "long")}-{w}x{h}");
                MoveChecks.Walk(window, () => typeof(OpenSmash.Visuals.ClassicSurface).GetField("_presetFocus", Any)!.GetValue(surface) as string is { Length: > 0 } on ? on : (string)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_presetFramed", Any)!.GetValue(surface)!, $"presets at {w}x{h}");
                surface.Activate("ps:sel:" + id);
                var own2 = hits.Where(x => x.Id.StartsWith("ps:") && !x.Id.Contains(":opt:") && !x.Id.StartsWith("ps:out:")).ToList();   // (those lie in their rows)
                Check(own2.Count > 7 && own2.All(a => a.R.Left >= 0 && a.R.Right <= w && a.R.Bottom <= h && own2.All(b => a.Id == b.Id || !System.Drawing.RectangleF.Inflate(a.R, -1, -1).IntersectsWith(b.R))), $"presets: everything clickable is in the window and clear of the rest at {w}x{h}");
            }
        foreach (string code in new[] { "fr", "de", "ja" })
        {
            OpenSmash.Launcher.UiLocale.Select(code); Frame("presets-800x1000-" + code);
            var clear = hits.Where(x => x.Id.StartsWith("ps:") && !x.Id.Contains(":opt:") && !x.Id.StartsWith("ps:out:")).ToList();
            Check(clear.All(a => a.R.Right <= 800 && clear.All(b => a.Id == b.Id || !System.Drawing.RectangleF.Inflate(a.R, -1, -1).IntersectsWith(b.R))), "presets: the narrow page has room for " + code);
        }
        OpenSmash.Launcher.UiLocale.Select("en");
        window.Width = 1440; window.Height = 810; surface.Activate("ps:sel:" + tournament.Id); Frame();
        var reached = new HashSet<string>(); var todo = new Queue<string>(["ps:sel:" + tournament.Id]);
        var step = typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("FocusStep", BindingFlags.Static | BindingFlags.NonPublic)!;
        var focus = Get<List<(string Id, System.Drawing.RectangleF R)>>("_presetFocusables").ToList();
        while (todo.TryDequeue(out string? at)) if (reached.Add(at)) foreach (var k in new[] { Avalonia.Input.Key.Left, Avalonia.Input.Key.Right, Avalonia.Input.Key.Up, Avalonia.Input.Key.Down }) todo.Enqueue((string)step.Invoke(null, [focus, at, k])!);
        Check(reached.Count == focus.Count, "presets: the arrows reach all of the page's " + focus.Count + " controls");
        Key(PhysicalKey.ArrowDown); Key(PhysicalKey.Enter);
        Check(Get<string>("_presetEdit") == edited.Presets[2].Id, "presets: Down and Enter pick the next preset");
        surface.Activate("ps:mod:0"); typeof(OpenSmash.Visuals.ClassicSurface).GetField("_presetFocus", Any)!.SetValue(surface, "ps:mod:0");
        for (int i = 0; i < 30; i++) { Key(PhysicalKey.ArrowDown); Frame(); } Check(Focus() == "ps:code", "presets: the last row is Code patches"); Key(PhysicalKey.ArrowUp); Frame();
        Check(hits.Any(h => h.Id == Get<string>("_presetFocus")) && Get<string>("_presetFocus") == "ps:mod:" + (all.Length - 1), "presets: the mods' list scrolls under the keys to its last row, and Code patches is the last of all"); Frame("presets-keys");
        surface.Activate("ps:delete"); Frame("presets-delete"); surface.Activate("modal:yes");
        Check(Saved().Presets.Count == 3 && surface.CurrentView == "presets", "presets: one deleted after asking");
        Key(PhysicalKey.Escape); Check(surface.CurrentView == "mods_home", "presets: Esc goes back to the Mods menu");

        // the switches on the Mods page: they go over at once, and are worked through one after the other
        Mods(); Frame(); File.Delete(calls); string[] before = On();
        string[] rows = Get<System.Collections.IList>("_modLines").Cast<object>().Take(2).Select(m => ((string[])m.GetType().GetField("Names", Any | BindingFlags.Public)!.GetValue(m)!)[0]).ToArray();
        surface.ActionRequested += async id => { if (id == "mods:set") await (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!; };   // (this window does nothing by itself)
        surface.Activate("modtoggle:0"); surface.Activate("modtoggle:1"); surface.Activate("modtoggle:2"); surface.Activate("modtoggle:2");
        Finish(new TaskCompletionSource().Task, () => !Get<bool>("_modsWorking"));
        Check(File.ReadAllLines(calls).SequenceEqual(rows.Select(n => $"{(before.Contains(n) ? "disable" : "enable")} {n}")) && !surface.HasPrompt, "mods: two switches in a row both count, one switched there and back does nothing");

        string file = LaunchPresets.PathIn(home); File.WriteAllText(file, "{\"schema\": 2}");
        surface.Navigate("presets"); surface.Activate("ps:new");
        Check(surface.HasPrompt && Get<string>("_presetAsk") == "" && File.ReadAllText(file) == "{\"schema\": 2}", "presets: a file of another version is left alone");
        surface.Activate("modal:yes"); window.Close();
    }
}
