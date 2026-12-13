// Launch presets (0.6.0): OpenSmash.Core.LaunchPresets (config\launch_presets.json, schema 1: read, written, what turning a
// preset on changes) and the PLAY page's MODDED card list and MODS > PRESETS (OpenSmash.Launcher/LauncherForm.Presets*.cs),
// with made-up mods (no tools\os_mods.py is run). LAUNCHER_TEST_PLAY_SHOTS=<folder>: the PLAY page, the list, the editor,
// the HDR card (the stub's state) at 1280x720 and 854x480.
using System.Drawing;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

static partial class Tests
{
    static void PresetStoreChecks(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "config"));
        var empty = LaunchPresets.Load(root);
        Check(empty.Presets.Count == 0 && !empty.Foreign && empty.Selected == LaunchPresets.AllId, "presets: none yet, All my mods chosen");

        var p = new LaunchPresets();
        var a = p.Add("Skins pack", new[] { "Green Mario", "Pink Mario", "Green Mario" }, null);
        var b = p.Add("Skins pack", new[] { "Victory Fix" }, false);
        Check(a.Id != b.Id && b.Name == "Skins pack 2" && a.Mods.Count == 2, "presets: unique ids and names, a mod once");
        p.Default = b.Id; p.Last = a.Id; p.Applied = a.Id;
        p.Base = new LaunchPreset { Mods = new List<string> { "Green Mario" }, CodePatches = true };
        Check(p.Save(root) && File.Exists(LaunchPresets.PathIn(root)), "presets: written to config\\launch_presets.json");
        var back = LaunchPresets.Load(root);
        Check(back.Presets.Count == 2 && back.Find(b.Id)!.CodePatches == false && back.Find(a.Id)!.CodePatches == null && back.Default == b.Id
              && back.Last == a.Id && back.Applied == a.Id && back.Base!.CodePatches == true && back.Base.Mods.SequenceEqual(new[] { "Green Mario" }),
            "presets: read back as written (code patches null / true / false, default, last, applied, the MODS page's set)");
        Check(back.Selected == b.Id, "presets: the default (★) is the one the card starts on");
        back.Default = null;
        Check(back.Selected == a.Id, "presets: without a default, the last chosen");
        back.Remove(a.Id);
        Check(back.Find(a.Id) == null && back.Last == null && back.Applied == null && back.Selected == LaunchPresets.AllId, "presets: a deleted one is not chosen nor applied");

        var installed = new Dictionary<string, bool> { ["Green Mario"] = true, ["Pink Mario"] = false, ["Victory Fix"] = true };
        var d = LaunchPresets.Diff(a, installed, null);
        Check(d.TurnOn.SequenceEqual(new[] { "Pink Mario" }) && d.TurnOff.SequenceEqual(new[] { "Victory Fix" }) && d.CodePatches == null && d.Missing.Count == 0,
            "presets: switching on turns its mods on and the others off");
        var d2 = LaunchPresets.Diff(new LaunchPreset { Mods = new List<string> { "Green Mario", "Gone" }, CodePatches = false }, installed, null);
        Check(d2.Missing.SequenceEqual(new[] { "Gone" }) && d2.CodePatches == false, "presets: a mod not installed any more is said; the code patches' switch");
        Check(!LaunchPresets.Diff(new LaunchPreset { Mods = new List<string> { "Green Mario", "Victory Fix" }, CodePatches = true }, installed, true).Changes,
            "presets: the same set: nothing to switch");

        File.WriteAllText(LaunchPresets.PathIn(root), "{\"schema\": 2, \"presets\": []}");
        var foreign = LaunchPresets.Load(root);
        Check(foreign.Foreign && !foreign.Save(root) && File.ReadAllText(LaunchPresets.PathIn(root)).Contains("\"schema\": 2"), "presets: another schema is left alone");
        File.WriteAllText(LaunchPresets.PathIn(root), "{ not json");
        Check(LaunchPresets.Load(root).Foreign, "presets: a broken file is left alone");
        Check(LaunchPresets.CleanName("  a\tb\nc  ") == "abc" && LaunchPresets.CleanName(new string('x', 90)).Length == LaunchPresets.MaxName, "presets: names on one line, 40 characters at most");
        File.Delete(LaunchPresets.PathIn(root));
    }

    /// <summary>made-up installed mods in the form's list (as os_mods.py status gives them)</summary>
    static void FakeMods(LauncherForm form, params (string Name, bool On, bool Plugin)[] mods)
    {
        var type = typeof(LauncherForm);
        var list = (System.Collections.IList)type.GetField("_mods", Any)!.GetValue(form)!;
        list.Clear();
        var info = type.Assembly.GetType("OpenSmash.Launcher.ModInfo")!;
        foreach (var (name, on, plugin) in mods.Append((":code_patches", true, false)))
        {
            object m = Activator.CreateInstance(info, true)!;
            info.GetField("Name")!.SetValue(m, name);
            info.GetField("Title")!.SetValue(m, name == ":code_patches" ? "ARCropolis code patches" : name);
            info.GetField("Enabled")!.SetValue(m, on);
            info.GetField("Plugin")!.SetValue(m, plugin);
            list.Add(m);
        }
        type.GetField("_modsChecked", Any)!.SetValue(form, true);
    }

    static void PresetUi(LauncherForm form, List<(string Name, ArenaState State)> states, string? outDir)
    {
        var type = typeof(LauncherForm);
        void Set(string f, object? v) => type.GetField(f, Any)!.SetValue(form, v);
        object? Get(string f) => type.GetField(f, Any)!.GetValue(form);
        object? Call(string m, params object?[] a) => type.GetMethod(m, Any)!.Invoke(form, a);
        string? Shot(string name) => outDir == null ? null : Path.Combine(outDir, name);
        void Arena(string name) { Set("_arenaState", states.First(x => x.Name == name).State); Set("_arenaNote", ""); }
        FakeMods(form, ("Green and Black Mario", true, false), ("Black and Pink Mario", true, false), ("Additional Slots Victory Fix", true, true),
            ("Smash Remix Music", false, false), ("Final Destination Night", false, false));
        var presets = new LaunchPresets();
        var skins = presets.Add("Skins pack", new[] { "Green and Black Mario", "Black and Pink Mario" }, null);
        presets.Add("Chaos night", new[] { "Green and Black Mario", "Additional Slots Victory Fix", "Final Destination Night", "Removed Stage Pack" }, true);
        presets.Add("Music only", new[] { "Smash Remix Music" }, false);
        presets.Default = skins.Id;
        Check(presets.Save((string)Get("_repo")!), "preset list: the test presets saved (opening the list reads the file)");
        Set("_presets", presets);
        Set("_presetSel", skins.Id);
        Set("_presetsOpen", false);

        // the box says the chosen preset; the list
        var (name, count, plugins, missing) = ((string, int, int, int))Call("PresetSummary", presets.Presets[1].Id)!;
        Check(count == 4 && plugins == 1 && missing == 1, "preset list: mods, plugin mods and the ones not installed counted");
        var (allName, allCount, _, _) = ((string, int, int, int))Call("PresetSummary", LaunchPresets.AllId)!;
        Check(allName == "All my mods" && allCount == 3, "preset list: All my mods = the mods on now (the MODS page's)");
        Arena("ready");
        PlayPaint(form, 1280, 720, Shot("play-arena-ready.png"));
        Arena("not-installed");
        PlayPaint(form, 1280, 720, Shot("play-arena-not-installed.png"));
        Call("ActivatePlayHit", "play:preset");
        Check((bool)Get("_presetsOpen")!, "preset list: the box opens it");
        presets = (LaunchPresets)Get("_presets")!;   // (opening it read the file again)
        Check(presets.Presets.Count == 3 && (string)Get("_presetSel")! == skins.Id, "preset list: the file read back, the default chosen");
        foreach (var (w, h) in new[] { (1280, 720), (854, 480) })
        {
            var hits = PlayPaint(form, w, h, Shot(w == 1280 ? "play-modded-list-open.png" : "play-modded-list-open-854x480.png"));
            float status = h - 40f * h / 720;
            var items = hits.Where(x => x.Id.StartsWith("pdd:item:") || x.Id is "pdd:save" or "pdd:edit").ToList();
            Check(items.Count >= 4 + 2 - (h < 600 ? 2 : 0) && items.All(x => x.R.Bottom <= status + 0.5f && x.R.Top >= 64f * h / 720 && x.R.Right <= w), $"preset list {w}x{h}: its rows and footer inside the window");
        }
        // the keys / pad in the list: down to the footer, right to Edit, back up; Enter on a row chooses it
        Set("_presetsHover", 0);
        void Key(Keys k) => Call("PresetsKey", new KeyEventArgs(k));
        for (int i = 0; i < 6; i++) Key(Keys.Down);
        Check((int)Get("_presetsHover")! == 4, "preset list keys: Down reaches + Save current mods (after All my mods)");
        Key(Keys.Right);
        Check((int)Get("_presetsHover")! == 5, "preset list keys: Right reaches Edit presets");
        Key(Keys.Up); Key(Keys.Up);
        Key(Keys.Enter);
        Check(!(bool)Get("_presetsOpen")! && (string)Get("_presetSel")! == presets.Presets[2].Id, "preset list keys: Enter chooses the row and closes the list");
        Call("ActivatePlayHit", "play:preset");
        Key(Keys.Escape);
        Check(!(bool)Get("_presetsOpen")!, "preset list keys: Esc (the pad's B) closes it");

        // MODS > PRESETS
        presets = (LaunchPresets)Get("_presets")!;
        Set("_presetEdit", presets.Presets[1].Id);
        Set("_peScroll", 0);
        foreach (var (w, h) in new[] { (1280, 720), (854, 480) })
        {
            Set("_playFocus", "");
            var hits = PlayPaint(form, w, h, Shot(w == 1280 ? "presets-editor.png" : "presets-editor-854x480.png"), "presets");
            Check(new[] { "pe:rename", "pe:default", "pe:delete", "pe:code", "pe:mod:0", "pe:new", "pe:fromcur" }.All(id => hits.Any(x => x.Id == id)), $"preset editor {w}x{h}: rename, default, delete, code patches, the mods, new");
            var focus = ((List<(string Id, RectangleF R)>)Get("_playFocusables")!).ToList();
            var seen = new HashSet<string> { focus[0].Id };
            var todo = new Queue<string>(seen);
            var step = type.GetMethod("FocusStep", Any)!;
            while (todo.Count > 0)
            {
                string at = todo.Dequeue();
                foreach (var k in new[] { Keys.Left, Keys.Right, Keys.Up, Keys.Down })
                {
                    string next = (string)step.Invoke(null, new object[] { focus, at, k })!;
                    if (seen.Add(next)) todo.Enqueue(next);
                }
            }
            Check(seen.Count == focus.Count, $"preset editor {w}x{h}: the arrows reach all {focus.Count} controls");
        }
        var chaos = presets.Presets[1];
        int before = chaos.Mods.Count;
        var rows = ((System.Collections.IList)Call("PresetEditorMods", chaos)!).Cast<object>().Select(o => (string)o.GetType().GetField("Item1")!.GetValue(o)!).ToList();
        Check(rows.Last() == "Removed Stage Pack", "preset editor: a mod not installed any more listed last, to take out");
        Call("ActivatePresetEditorHit", "pe:mod:" + rows.IndexOf("Smash Remix Music"));
        Call("ActivatePresetEditorHit", "pe:code");
        Check(chaos.Mods.Count == before + 1 && chaos.Mods.Contains("Smash Remix Music") && chaos.CodePatches == false, "preset editor: a tick adds the mod; the code patches go on > off");
        Call("ActivatePresetEditorHit", "pe:default");
        Check(presets.Default == chaos.Id, "preset editor: SET AS DEFAULT");
        var root = (string)Get("_repo")!;
        Check(LaunchPresets.Load(root).Find(chaos.Id)?.Mods.Contains("Smash Remix Music") == true, "preset editor: saved at once");

        if (outDir == null) return;
        // the pictures: without SSBU Arena, the stats when the board has the player
        Arena("ready");
        Set("_presetSel", skins.Id);
        // (the HDR card in its other states: pictured once from the stub, ui_060_shots/play-hdr-*.png; the stub is always "not installed")
        PlayPaint(form, 854, 480, Shot("play-arena-ready-854x480.png"));
        Arena("installing");
        PlayPaint(form, 1280, 720, Shot("play-arena-installing.png"));
        Arena("error-sign-in");
        PlayPaint(form, 1280, 720, Shot("play-arena-not-signed-in.png"));
        Arena("update-available");
        PlayPaint(form, 1280, 720, Shot("play-arena-update.png"));
        Arena("error-game-files");
        PlayPaint(form, 1280, 720, Shot("play-arena-error.png"));
        Environment.SetEnvironmentVariable("OPENSMASH_ARENA_CARD", "0");
        PlayPaint(form, 1280, 720, Shot("play-no-arena.png"));
        Environment.SetEnvironmentVariable("OPENSMASH_ARENA_CARD", null);
        // (a made-up account in the board: TIER, RATING, RANK under the title)
        var acc = new Account(root);
        typeof(Account).GetProperty("Me")!.SetValue(acc, new Profile { Id = "x", Username = "Nicolo", Tag = 1234 });
        Set("_account", acc);
        Set("_rankedRows", new List<RankedRow> { new RankedRow { Rank = 87, Username = "Nicolo", Tag = 1234, Tier = "Gold II", TierColor = "#E8B84A", Rating = 1412, Placed = true } });
        Arena("ready");
        Set("_keys", true); Set("_playFocus", "arena:play");
        PlayPaint(form, 1280, 720, Shot("play-arena-ready-with-rank.png"));
        Set("_keys", false); Set("_account", null); Set("_rankedRows", null);
        PlayPaint(form, 1280, 720, Shot("profile.png"), "competitive");
        // PROFILE and PLAY by the keys / pad: every control, the header's pages and close (the old home page's QUIT) too
        foreach (var view in new[] { "competitive", "play" })
        {
            PlayPaint(form, 1280, 720, null, view);
            var focus = ((List<(string Id, RectangleF R)>)Get("_playFocusables")!).ToList();
            var ids = focus.Select(f => f.Id).ToHashSet();
            var seen = new HashSet<string> { focus[0].Id };
            var todo = new Queue<string>(seen);
            var step = type.GetMethod("FocusStep", Any)!;
            while (todo.Count > 0)
            {
                string at = todo.Dequeue();
                foreach (var k in new[] { Keys.Left, Keys.Right, Keys.Up, Keys.Down })
                    if (seen.Add((string)step.Invoke(null, new object[] { focus, at, k })!)) todo.Enqueue((string)step.Invoke(null, new object[] { focus, at, k })!);
            }
            string[] want = view == "competitive" ? new[] { "comp:arena", "comp:full", "comp:region:1", "nav:play", "nav:settings", "close", "report" } : new[] { "nav:play", "nav:mods", "close", "report", "play:mods" };
            if (!(want.All(ids.Contains) && seen.Count == focus.Count)) Console.WriteLine("  " + view + ": " + string.Join(" ", focus.Select(f => f.Id + (seen.Contains(f.Id) ? "" : "(NOT REACHED)") + $"@{f.R.X:0},{f.R.Y:0},{f.R.Width:0}x{f.R.Height:0}")));
            Check(want.All(ids.Contains) && seen.Count == focus.Count, $"{view} by the arrows: {string.Join(", ", want)} among the {focus.Count} controls, all reached");
        }
    }
}
