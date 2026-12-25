// SPDX-License-Identifier: GPL-3.0-or-later
// Launch presets (0.6.0, the PLAY page's MODDED card): named sets of turned-on mods, plugin mods among them, and ARCropolis'
// code patches switch. PLAY with a preset turns its mods on and every other mod off in mods/mods.json (tools/os_mods.py
// switch, then one apply), then starts the game: the mods stay installed. The player's own set from before that is kept
// here (Base). The launcher (OpenSmash.Avalonia) puts it back as soon as the game is over (Restore), so a preset never changes
// what is on in Your mods. The Windows launcher (OpenSmash.Launcher) leaves the preset's mods on until "All my mods" (AllId) is
// played. "applied": the preset whose set mods.json has now, or null / AllId.
// Stored in config/launch_presets.json:
//   {"schema": 1, "default": "<id>" | null, "last": "<id>" | "all", "applied": "<id>" | "all" | null,
//    "base": {"mods": ["<folder>", ...], "off": ["<folder>", ...], "code_patches": true | false | null} | null,
//    "presets": [{"id": "<id>", "name": "Skins pack", "mods": ["<folder>", ...], "code_patches": true | false | null}]}
// base's mods: the ones that were on, off: the installed ones that were not (missing in files from before 2026-12-25).
// code_patches null: as the game decides (on while a mod runs). A file of another schema, or one that does not read, is
// left alone and the launcher starts without presets.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace OpenSmash.Core
{
    public sealed class LaunchPreset
    {
        public string Id = "";
        public string Name = "";
        public List<string> Mods = new List<string>();
        public bool? CodePatches;
        public List<string> Off;   // (only of Base: the mods that were installed and off; null: not known)
    }

    /// <summary>what turning a preset on changes in mods.json</summary>
    public sealed class PresetSwitch
    {
        public List<string> TurnOn = new List<string>(), TurnOff = new List<string>();
        public bool? CodePatches;      // (null: left as it is)
        public bool ClearCodePatches;  // (mods.json's code_patches taken out, so the game decides again)
        public List<string> Missing = new List<string>();   // the preset's mods no longer installed
        public bool Changes => TurnOn.Count > 0 || TurnOff.Count > 0 || CodePatches != null || ClearCodePatches;
    }

    public sealed class LaunchPresets
    {
        public const int Schema = 1;
        public const string AllId = "all";
        public const string FileName = "launch_presets.json";
        public const string CodePatchesName = ":code_patches";   // (tools/os_mods.py CODE: listed as a mod, but not one)
        public const int MaxPresets = 30, MaxName = 40;

        public List<LaunchPreset> Presets = new List<LaunchPreset>();
        public string Default;   // a preset's id, or null
        public string Last;      // the entry last chosen on the MODDED card (AllId: All my mods), or null
        public string Applied;   // whose set mods.json has now: a preset's id, or null / AllId (the MODS page's own)
        public LaunchPreset Base;   // All my mods' set (Mods, CodePatches), kept while a preset is on; null: the MODS page's own

        /// <summary>a file this launcher should not overwrite (another schema, or broken)</summary>
        public bool Foreign;

        public static string PathIn(string repo) => System.IO.Path.Combine(repo, "config", FileName);

        public LaunchPreset Find(string id) => id == null ? null : Presets.FirstOrDefault(p => p.Id == id);

        public static LaunchPresets Load(string repo)
        {
            var r = new LaunchPresets();
            string path = PathIn(repo);
            try
            {
                if (!File.Exists(path)) return r;
                return Parse(File.ReadAllText(path)) ?? new LaunchPresets { Foreign = true };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new LaunchPresets { Foreign = true }; }
        }

        public static LaunchPresets Parse(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var sc) || sc.ValueKind != JsonValueKind.Number || sc.GetInt32() != Schema)
                    return null;
                var r = new LaunchPresets();
                if (root.TryGetProperty("presets", out var ps) && ps.ValueKind == JsonValueKind.Array)
                    foreach (var p in ps.EnumerateArray())
                    {
                        var one = ReadPreset(p);
                        if (one != null && one.Id != AllId && r.Find(one.Id) == null && r.Presets.Count < MaxPresets) r.Presets.Add(one);
                    }
                r.Default = Str(root, "default");
                if (r.Find(r.Default) == null) r.Default = null;
                r.Last = Str(root, "last");
                if (r.Last != AllId && r.Find(r.Last) == null) r.Last = null;
                r.Applied = Str(root, "applied");
                if (r.Applied != AllId && r.Find(r.Applied) == null) r.Applied = null;
                if (root.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.Object) r.Base = ReadPreset(b, needId: false);
                return r;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
        }

        static string Str(JsonElement o, string n) =>
            o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static LaunchPreset ReadPreset(JsonElement p, bool needId = true)
        {
            if (p.ValueKind != JsonValueKind.Object) return null;
            var one = new LaunchPreset { Id = Str(p, "id") ?? "", Name = CleanName(Str(p, "name")) };
            if (needId && (one.Id == "" || one.Id.Length > 40)) return null;
            if (needId && one.Name == "") one.Name = "Preset";
            one.Mods = Names(p, "mods") ?? one.Mods;
            if (!needId) one.Off = Names(p, "off");
            if (p.TryGetProperty("code_patches", out var cp) && (cp.ValueKind == JsonValueKind.True || cp.ValueKind == JsonValueKind.False))
                one.CodePatches = cp.GetBoolean();
            return one;
        }

        static List<string> Names(JsonElement p, string n)
        {
            if (!p.TryGetProperty(n, out var ms) || ms.ValueKind != JsonValueKind.Array) return null;
            var names = new List<string>();
            foreach (var m in ms.EnumerateArray())
                if (m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString()) && !names.Contains(m.GetString())) names.Add(m.GetString());
            return names;
        }

        /// <summary>a name as shown: one line, no control characters, at most MaxName characters</summary>
        public static string CleanName(string name)
        {
            string s = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            return s.Length > MaxName ? s.Substring(0, MaxName).TrimEnd() : s;
        }

        public string ToJson()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                void Preset(LaunchPreset p, bool id)
                {
                    w.WriteStartObject();
                    if (id) { w.WriteString("id", p.Id); w.WriteString("name", p.Name); }
                    w.WriteStartArray("mods");
                    foreach (var m in p.Mods) w.WriteStringValue(m);
                    w.WriteEndArray();
                    if (!id && p.Off != null)
                    {
                        w.WriteStartArray("off");
                        foreach (var m in p.Off) w.WriteStringValue(m);
                        w.WriteEndArray();
                    }
                    if (p.CodePatches is bool b) w.WriteBoolean("code_patches", b); else w.WriteNull("code_patches");
                    w.WriteEndObject();
                }
                void Str(string n, string v) { if (v == null) w.WriteNull(n); else w.WriteString(n, v); }
                w.WriteStartObject();
                w.WriteNumber("schema", Schema);
                Str("default", Default);
                Str("last", Last);
                Str("applied", Applied);
                if (Base == null) w.WriteNull("base");
                else { w.WritePropertyName("base"); Preset(Base, false); }
                w.WriteStartArray("presets");
                foreach (var p in Presets) Preset(p, true);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        /// <summary>written whole (a temporary file, then moved over the old one); false when it could not be, or the file
        /// is one this launcher does not read</summary>
        public bool Save(string repo)
        {
            if (Foreign) return false;
            string path = PathIn(repo);
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, ToJson());
                File.Move(tmp, path, true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>a new preset's id: short, unique</summary>
        public string NewId()
        {
            for (int i = Presets.Count + 1; ; i++)
            {
                string id = "p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (Find(id) == null) return id;
            }
        }

        /// <summary>a name not taken yet: "Preset", "Preset 2"...</summary>
        public string FreeName(string start)
        {
            string name = CleanName(start);
            if (name == "") name = "Preset";
            if (!Presets.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))) return name;
            for (int i = 2; ; i++)
            {
                // (a long name makes room for the number: cut off, it was the same name again, and this never ended)
                string number = " " + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string n = CleanName(name.Substring(0, Math.Min(name.Length, MaxName - number.Length)).TrimEnd() + number);
                if (!Presets.Any(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase))) return n;
            }
        }

        public LaunchPreset Add(string name, IEnumerable<string> mods, bool? codePatches)
        {
            var p = new LaunchPreset { Id = NewId(), Name = FreeName(name), Mods = mods.Distinct().ToList(), CodePatches = codePatches };
            Presets.Add(p);
            return p;
        }

        public void Remove(string id)
        {
            Presets.RemoveAll(p => p.Id == id);
            if (Default == id) Default = null;
            if (Last == id) Last = null;
            if (Applied == id) Applied = null;   // (its mods stay on until All my mods brings Base back)
        }

        /// <summary>the entry the MODDED card starts on: the default (★) when there is one, else the last played, else All my
        /// mods</summary>
        public string Selected => Find(Default) != null ? Default : Last != null && (Last == AllId || Find(Last) != null) ? Last : AllId;

        /// <summary>what turning `want` on changes, from the installed mods (folder -> on). Missing: mods of `want` that are not
        /// installed any more (then nothing should be switched).</summary>
        public static PresetSwitch Diff(LaunchPreset want, IReadOnlyDictionary<string, bool> installed, bool? codePatchesNow)
        {
            var d = new PresetSwitch();
            var on = new HashSet<string>(want.Mods, StringComparer.Ordinal);
            foreach (var m in want.Mods) if (!installed.ContainsKey(m)) d.Missing.Add(m);
            foreach (var kv in installed)
            {
                bool should = on.Contains(kv.Key);
                if (should && !kv.Value) d.TurnOn.Add(kv.Key);
                else if (!should && kv.Value) d.TurnOff.Add(kv.Key);
            }
            if (want.CodePatches != null && want.CodePatches != codePatchesNow) d.CodePatches = want.CodePatches;
            d.TurnOn.Sort(StringComparer.Ordinal);
            d.TurnOff.Sort(StringComparer.Ordinal);
            return d;
        }

        /// <summary>what Play Modded starts with: the default preset, else All my mods</summary>
        public string Playing => Find(Default) != null ? Default : AllId;

        /// <summary>what playing an entry changes in mods.json. All my mods puts the MODS page's own set back (Base; nothing
        /// changes when none is kept). For a preset, the set on now is kept as Base first, unless one is kept already or a mod
        /// of the preset is missing (then nothing should be switched).</summary>
        public PresetSwitch Plan(string id, IReadOnlyDictionary<string, bool> installed, bool? codePatchesNow)
        {
            var preset = id == AllId ? null : Find(id);
            if (preset == null)
            {
                if (Base == null) return new PresetSwitch();
                var back = Diff(Base, installed, codePatchesNow);
                back.Missing.Clear();   // (a mod removed since is no reason not to play the others)
                back.ClearCodePatches = Base.CodePatches == null && codePatchesNow != null;
                return back;
            }
            var d = Diff(preset, installed, codePatchesNow);
            if (d.Missing.Count == 0 && Base == null)
            {
                List<string> That(bool on) => installed.Where(kv => kv.Value == on).Select(kv => kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
                Base = new LaunchPreset { Mods = That(true), Off = That(false), CodePatches = codePatchesNow };
            }
            return d;
        }

        /// <summary>what puts the player's own set back after a preset was played (nothing when none is kept). Only the mods that
        /// were there when it was kept are switched: one removed since is left out, one that came since stays as it is. Which preset
        /// is the default stays too. Once the changes are made: Restored.</summary>
        public PresetSwitch Restore(IReadOnlyDictionary<string, bool> installed, bool? codePatchesNow)
        {
            var d = new PresetSwitch();
            if (Base == null) return d;
            var own = new HashSet<string>(Base.Mods, StringComparer.Ordinal);
            // (a file from before "off" was kept: what the preset turned on goes off again. Is that preset gone as well, everything
            // that is not the player's own does)
            var others = Base.Off ?? Find(Applied)?.Mods;
            foreach (var kv in installed)
                if (own.Contains(kv.Key)) { if (!kv.Value) d.TurnOn.Add(kv.Key); }
                else if (kv.Value && (others == null || others.Contains(kv.Key))) d.TurnOff.Add(kv.Key);
            if (Base.CodePatches != codePatchesNow) { d.CodePatches = Base.CodePatches; d.ClearCodePatches = Base.CodePatches == null; }
            d.TurnOn.Sort(StringComparer.Ordinal);
            d.TurnOff.Sort(StringComparer.Ordinal);
            return d;
        }

        /// <summary>the player's own set is on again (after Restore's changes were made)</summary>
        public void Restored() { Base = null; Applied = null; }

        /// <summary>an entry's set is on now (after Plan's changes were made)</summary>
        public void Played(string id)
        {
            if (id == AllId || Find(id) == null) { Base = null; Applied = null; Last = AllId; }
            else Applied = Last = id;
        }

        /// <summary>the mods on now are exactly the preset's (its mods no longer installed left out)</summary>
        public static bool IsOnNow(LaunchPreset p, IReadOnlyDictionary<string, bool> installed)
        {
            var want = new HashSet<string>(p.Mods.Where(installed.ContainsKey), StringComparer.Ordinal);
            return want.SetEquals(installed.Where(kv => kv.Value).Select(kv => kv.Key));
        }

        static string ModsJson(string repo) => System.IO.Path.Combine(repo, "mods", "mods.json");

        /// <summary>mods.json's own code_patches (null: absent, as the game decides)</summary>
        public static bool? CodePatchesSetting(string repo)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ModsJson(repo)));
                return doc.RootElement.TryGetProperty("code_patches", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        /// <summary>mods.json's code_patches taken out (the game decides again: on while a mod runs). os_mods.py has no
        /// command for it; the file is the mod manager's, rewritten the way tools/mods.py writes it (indent 2).</summary>
        public static void ClearCodePatchesSetting(string repo)
        {
            string path = ModsJson(repo);
            using var ms = new MemoryStream();
            using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("code_patches", out _)) return;
                using var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                w.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (prop.Name != "code_patches") prop.WriteTo(w);
                w.WriteEndObject();
            }
            File.WriteAllBytes(path, ms.ToArray());
        }
    }
}
