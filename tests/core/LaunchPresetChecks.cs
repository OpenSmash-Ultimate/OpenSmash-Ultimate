// SPDX-License-Identifier: GPL-3.0-or-later
// The player's own mods around a preset that is played (LaunchPresets.cs: Plan, Played, Restore, Restored), with made-up mods.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenSmash.Core;

static class LaunchPresetChecks
{
    public static void Run(Action<bool, string> check)
    {
        // mods.json as a table, and a change carried out on it as MainWindow.Presets.cs does
        var mods = new SortedDictionary<string, bool>(StringComparer.Ordinal); bool? code = null;
        void Mods(string on, string off, bool? patches = null) { mods.Clear(); foreach (var m in on.Split(' ', StringSplitOptions.RemoveEmptyEntries)) mods[m] = true; foreach (var m in off.Split(' ', StringSplitOptions.RemoveEmptyEntries)) mods[m] = false; code = patches; }
        void Do(PresetSwitch d) { foreach (var m in d.TurnOff) mods[m] = false; foreach (var m in d.TurnOn) mods[m] = true; if (d.CodePatches != null) code = d.CodePatches; if (d.ClearCodePatches) code = null; }
        string On() => string.Join(" ", mods.Where(m => m.Value).Select(m => m.Key));
        void Play(LaunchPresets p, string id) { Do(p.Plan(id, mods, code)); p.Played(id); }
        void Over(LaunchPresets p) { Do(p.Restore(mods, code)); p.Restored(); }
        (LaunchPresets All, string Id) Made(bool? patches = null) { var p = new LaunchPresets(); var one = p.Add("Night", new[] { "b", "c" }, patches); p.Default = one.Id; return (p, one.Id); }

        var made = new LaunchPresets().Add("New", Array.Empty<string>(), null);
        check(made.Mods.Count == 0 && made.CodePatches == null, "presets: a new one is empty");

        Mods("a b", "c d"); var (all, id) = Made(false);
        check(all.Restore(mods, code).Changes == false && all.Base == null, "presets: nothing is put back when none was played");
        Play(all, id);
        check(On() == "b c" && code == false && all.Base.Mods.SequenceEqual(new[] { "a", "b" }) && all.Base.Off.SequenceEqual(new[] { "c", "d" }), "presets: played, its mods are on and the player's own set is kept");
        var read = LaunchPresets.Parse(all.ToJson());
        check(read.Base.Mods.SequenceEqual(all.Base.Mods) && read.Base.Off.SequenceEqual(all.Base.Off) && read.Presets[0].Off == null, "presets: the set that is kept is read back as written");
        Over(all);
        check(On() == "a b" && code == null && all.Base == null && all.Applied == null, "presets: after the game the player's own mods and code patches are back");
        check(all.Default == id && all.Playing == id && all.Presets[0].Mods.SequenceEqual(new[] { "b", "c" }), "presets: it stays the one in use, with its mods");

        Mods("a", "b c", true); (all, id) = Made(); Play(all, id); check(code == true, "presets: Auto leaves the code patches as they are");
        code = false; Over(all); check(code == true && On() == "a", "presets: what the game's own menu changed meanwhile is replaced");

        Mods("a b", "c"); (all, id) = Made(); Play(all, id); Play(all, id);
        check(all.Base.Mods.SequenceEqual(new[] { "a", "b" }), "presets: two starts in a row keep the set from before the first"); Over(all); check(On() == "a b", "presets: and it comes back");
        Play(all, id); mods["a"] = true; Over(all); mods["a"] = false; mods["c"] = true; Play(all, id); Over(all); check(On() == "b c", "presets: the next start keeps what is on by then");

        Mods("a b", "c d"); (all, id) = Made(); Play(all, id); mods.Remove("a"); mods.Remove("c"); mods["new"] = true; mods["new off"] = false; Over(all);
        check(On() == "b new" && !mods.ContainsKey("a") && !mods["new off"], "presets: a mod removed meanwhile is left out, one that came meanwhile stays as it is (" + On() + ")");
        Mods("a b", "c d"); (all, id) = Made(); Play(all, id); all.Remove(id); Over(all); check(On() == "a b" && all.Default == null, "presets: the preset deleted meanwhile, the player's own set comes back all the same");
        Mods("a b", "c d"); (all, id) = Made(); Play(all, id); all.Find(id).Mods.Clear(); Over(all); check(On() == "a b", "presets: the preset changed meanwhile, the same");
        Mods("a", ""); (all, id) = Made(); var plan = all.Plan(id, mods, code); check(plan.Missing.Count == 2 && all.Base == null, "presets: with mods missing nothing is kept, as nothing is switched");
        Mods("a b", "c"); (all, id) = Made(); all.Find(id).Mods.Clear(); Play(all, id); check(On() == "", "presets: an empty one plays without mods"); Over(all); check(On() == "a b", "presets: and they come back after it");

        // files from before: the old launcher closed with a preset on ("off" was not written)
        string Old(string applied) => "{\"schema\":1,\"default\":\"p1\",\"last\":\"p1\",\"applied\":" + applied + ",\"base\":{\"mods\":[\"a\",\"b\"],\"code_patches\":null},\"presets\":[{\"id\":\"p1\",\"name\":\"Night\",\"mods\":[\"b\",\"c\"],\"code_patches\":true}]}";
        Mods("b c new", "a d", true); all = LaunchPresets.Parse(Old("\"p1\"")); check(all.Base is { Off: null } && all.Default == "p1", "presets: a file from before is read"); Over(all);
        check(On() == "a b new" && code == null, "presets: its set is put back, and what came since stays on (" + On() + ")");
        Mods("b c new", "a d"); all = LaunchPresets.Parse(Old("null")); Over(all); check(On() == "a b", "presets: without the preset that was on, only the player's own are");
    }
}
