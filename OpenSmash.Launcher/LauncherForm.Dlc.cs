using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OpenSmash.Launcher
{
    // Settings > DLC: the add-on content (DLC) the game sees, and adding more after the install without setting the game up
    // again. The game reads only a list, dump\modules\aoc.cfg (runtime/hle_env.c: one "<index> <title id> v<version> ..." a
    // line): Smash's DLC fighters, stages and music are data of the 13.0.5 update already, an owned add-on content only
    // turns them on. Adding DLC = tools/nca.py aoc-cfg --merge over the files the player picks (.nsp, .xci with the DLC in it,
    // .nsz, or an installed-content folder of .nca files): it opens only each package's metadata NCA, checks that it is an
    // add-on content of this game (01006A800016E000), and adds it to the list. The files are not copied anywhere.
    // The build's step 7 (tools/build_game.py) reads the game folder's DLC again with --merge too, so what is added here stays.
    static class DlcList
    {
        public const string App = "01006A800016E000";
        public static readonly string[] Extensions = { ".nsp", ".xci", ".nsz", ".nca" };

        public sealed class Entry
        {
            public int Index, Version = -1;
            public string TitleId = "";
        }

        public static string File(string repo) => Path.Combine(repo, "dump", "modules", "aoc.cfg");

        // The entries of an aoc.cfg (the runtime takes a line's first number; anything else on it is for people).
        public static List<Entry> Parse(IEnumerable<string> lines)
        {
            var list = new Dictionary<int, Entry>();
            foreach (string raw in lines)
            {
                string[] w = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (w.Length == 0 || w[0].StartsWith("#") || !int.TryParse(w[0], out int index) || index <= 0) continue;
                var e = new Entry { Index = index };
                if (w.Length > 1 && Regex.IsMatch(w[1], "^[0-9A-Fa-f]{16}$")) e.TitleId = w[1].ToUpperInvariant();
                if (w.Length > 2 && w[2].StartsWith("v") && int.TryParse(w[2].Substring(1), out int v)) e.Version = v;
                list[index] = e;
            }
            return list.Values.OrderBy(e => e.Index).ToList();
        }

        public static List<Entry> Read(string path)
        {
            try { return System.IO.File.Exists(path) ? Parse(System.IO.File.ReadAllLines(path)) : new List<Entry>(); }
            catch (IOException) { return new List<Entry>(); }
            catch (UnauthorizedAccessException) { return new List<Entry>(); }
        }

        // "1-12, 15, 20-22": the indices, runs of consecutive ones as a-b.
        public static string Ranges(IEnumerable<int> indices)
        {
            var all = indices.Distinct().OrderBy(i => i).ToList();
            var parts = new List<string>();
            for (int i = 0; i < all.Count;)
            {
                int j = i;
                while (j + 1 < all.Count && all[j + 1] == all[j] + 1) j++;
                parts.Add(j > i ? $"{all[i]}-{all[j]}" : $"{all[i]}");
                i = j + 1;
            }
            return string.Join(", ", parts);
        }

        // The keys folder the install used (dump\build_folders.txt, "keys=<folder>"), when it still holds prod.keys; else null.
        public static string? SavedKeys(string repo)
        {
            try
            {
                string saved = Path.Combine(repo, "dump", "build_folders.txt");
                if (!System.IO.File.Exists(saved)) return null;
                foreach (string line in System.IO.File.ReadAllLines(saved))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.Substring(0, eq).Trim() != "keys") continue;
                    string dir = Environment.ExpandEnvironmentVariables(line.Substring(eq + 1).Trim());
                    return HasKeys(dir) ? dir : null;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            return null;
        }

        public static bool HasKeys(string? dir)
        {
            try { return !string.IsNullOrEmpty(dir) && System.IO.File.Exists(Path.Combine(dir, "prod.keys")); }
            catch (ArgumentException) { return false; }
        }

        // What tools/nca.py aoc-cfg --merge said: (found in the files, now in the list, new), or null when it said neither.
        public static (int Found, int Total, int New)? Result(string output)
        {
            var m = Regex.Match(output, @"found (\d+) add-on contents; wrote .*: (\d+) add-on contents \((\d+) new\)");
            if (m.Success) return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
            if (output.Contains("no add-on content (DLC) of")) return (0, -1, 0);
            return null;
        }
    }

    public partial class LauncherForm
    {
        List<DlcList.Entry>? _dlc;   // (null: not read yet - read when the tab is shown)
        DateTime _dlcStamp;
        string _dlcText = "";
        bool _dlcBusy;

        void DlcRead()
        {
            _dlc = DlcList.Read(DlcList.File(_repo));
            Invalidate();
        }

        string DlcStatus()
        {
            var list = _dlc ?? new List<DlcList.Entry>();
            if (list.Count == 0)
                return "No DLC is turned on. Add the DLC you dumped from your Switch: .nsp or .nsz files, an .xci with the DLC in it, or an installed-content folder. "
                     + "The launcher checks that they are this game's DLC and turns on what they hold. The files are not copied: the DLC's fighters, stages and music are already in the 13.0.5 update.";
            return UiLocale.Interpolate($"Turned on: add-on contents {DlcList.Ranges(list.Select(e => e.Index))}.") + " "
                 + UiLocale.Text("The game reads this list when it starts. To add more, pick your other DLC files: the ones already on stay on.");
        }

        // ADD DLC FILES / ADD A FOLDER: the files or the folder picked, read by tools/nca.py aoc-cfg --merge.
        async Task DlcAddAsync(bool folder)
        {
            if (_dlcBusy) return;
            string modules = Path.GetDirectoryName(DlcList.File(_repo))!;
            if (!Directory.Exists(modules))
            {
                UiLocale.Message(this, UiLocale.Text("Set up the game first (Install): the DLC is added to an installed game."), "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var picked = new List<string>();
            if (folder)
            {
                using var dlg = new FolderBrowserDialog { Description = UiLocale.Text("The folder with your DLC files (.nsp, .xci, .nsz) or an emulator's installed content (registered)"), UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return;
                picked.Add(dlg.SelectedPath);
            }
            else
            {
                using var dlg = new OpenFileDialog
                {
                    Title = UiLocale.Text("Your DLC files"),
                    Filter = "Switch DLC (*.nsp;*.xci;*.nsz;*.nca)|*.nsp;*.xci;*.nsz;*.nca|" + UiLocale.Text("All files") + "|*.*",
                    Multiselect = true,
                };
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0) return;
                picked.AddRange(dlg.FileNames);
            }
            string? keys = DlcList.SavedKeys(_repo);
            if (keys == null)
            {
                // (the keys folder the install used is gone, or this folder was set up another way: the same as the install asks)
                string first = folder ? picked[0] : Path.GetDirectoryName(picked[0]) ?? "";
                if (DlcList.HasKeys(first)) keys = first;
                else
                {
                    using var dlg = new FolderBrowserDialog { Description = UiLocale.Text("The folder with your prod.keys (and title.keys), as at the install"), UseDescriptionForTitle = true };
                    if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return;
                    if (!DlcList.HasKeys(dlg.SelectedPath))
                    {
                        UiLocale.Message(this, UiLocale.Interpolate($"There is no prod.keys in {dlg.SelectedPath}."), "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    keys = dlg.SelectedPath;
                }
            }
            _dlcBusy = true;
            _dlcText = UiLocale.Text("Reading the DLC…");
            Invalidate();
            var args = new List<string> { Path.Combine(_repo, "tools", "nca.py"), "aoc-cfg" };
            args.AddRange(picked);
            args.AddRange(new[] { "--keys", keys, "--out", DlcList.File(_repo), "--app", DlcList.App, "--merge" });
            string output = "";
            int code;
            try { code = await Task.Run(() => RunPython(args.ToArray(), out output)); }
            catch (Exception ex) { code = 1; output = ex.Message; }
            _dlcBusy = false;
            var r = DlcList.Result(output);
            if (code != 0 || r == null)
                _dlcText = UiLocale.Text("Could not read the DLC:\n") + LastLines(output, 4);
            else if (r.Value.Found == 0)
                _dlcText = UiLocale.Text("These files hold no DLC of Super Smash Bros. Ultimate. Nothing was changed.");
            else
            {
                try { File.Delete(Path.Combine(modules, "aoc.none")); } catch (IOException) { } catch (UnauthorizedAccessException) { }   // ("no DLC" from the install's step 7)
                _dlcText = r.Value.New == 0
                    ? UiLocale.Interpolate($"Found {r.Value.Found} DLC packages: all of them were already on.")
                    : UiLocale.Interpolate($"Turned on {r.Value.New} more DLC packages ({r.Value.Found} found). Start the game again if it is open.");
            }
            DlcRead();
        }

        static string LastLines(string text, int n)
        {
            var lines = text.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - n)));
        }

        bool ActivateDlcHit(string id)
        {
            switch (id)
            {
                case "dlc:files": _ = DlcAddAsync(false); return true;
                case "dlc:folder": _ = DlcAddAsync(true); return true;
                case "dlc:refresh": _dlcText = ""; DlcRead(); return true;
                default: return false;
            }
        }

        void PaintDlcSettings(Graphics g, int W, int H, float x, float cw, float listTop, float viewH)
        {
            float s = _s;
            DateTime stamp;   // (read again when the file changed: an update's build, or by hand)
            try { stamp = File.GetLastWriteTimeUtc(DlcList.File(_repo)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { stamp = default; }
            if (_dlc == null || stamp != _dlcStamp) { _dlcStamp = stamp; _dlc = DlcList.Read(DlcList.File(_repo)); }
            var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
            float cwIn = Math.Min(cw, 720 * s);
            float pad = 30 * s;
            // (as tall as what it holds, as the Update card: the last add's answer, the list, the buttons)
            float MeasureText(string t) => g.MeasureString(UiLocale.Text(t), FB(14 * s), (int)Math.Max(1, cwIn - pad * 2)).Height;
            float answerPart = _dlcText.Length > 0 ? Math.Min(64 * s, MeasureText(_dlcText) + 2 * s) + 12 * s : 0;
            float ch = Math.Min(viewH, 90 * s + answerPart + Math.Max(44 * s, MeasureText(DlcStatus()) + 4 * s) + 16 * s + 44 * s + 28 * s);
            using (var p = Theme.CutCorners(x, listTop, cwIn, ch, 18 * s))
            {
                using (var b = new SolidBrush(A(White(10)))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            Font hf = FM(12 * s);
            float hsp = 12 * s * 0.16f;
            Theme.Label(g, "DLC", hf, A(Theme.Accent), x + pad, listTop, 52 * s, hsp);
            float rule = x + pad + Theme.TextWidth(g, "DLC", hf, hsp) + 14 * s;
            if (rule < x + cwIn - pad) HLine(g, rule, x + cwIn - pad, listTop + 26 * s);
            int n = _dlc.Count;
            string big = _dlcBusy ? "READING THE DLC…" : n == 0 ? "NO DLC ON" : n == 1 ? "1 DLC PACKAGE ON" : UiLocale.Interpolate($"{n} DLC PACKAGES ON");
            Theme.Label(g, big, FD(34 * s), A(n > 0 && !_dlcBusy ? Theme.Text : Theme.Muted), x + pad, listTop + 38 * s, 34 * s, 0.34f * s);
            float ty = listTop + 90 * s;
            float bh = 44 * s, by = listTop + ch - bh - 28 * s;
            float textH = by - ty - 16 * s;
            if (_dlcText.Length > 0)
            {   // (the last add's answer first, the list under it)
                float answerH = Math.Min(Math.Min(textH, 64 * s), g.MeasureString(UiLocale.Text(_dlcText), FB(14 * s), (int)(cwIn - pad * 2)).Height + 2 * s);
                Theme.DrawWrapped(g, _dlcText, FB(14 * s), A(Theme.Text), x + pad, ty, cwIn - pad * 2, answerH);
                ty += answerH + 12 * s;
                textH = by - ty - 16 * s;
            }
            Theme.DrawWrapped(g, DlcStatus(), FB(14 * s), A(Theme.Muted), x + pad, ty, cwIn - pad * 2, Math.Max(0, textH));
            float wFiles = 230 * s, wFolder = 190 * s, wRef = 130 * s, gap = 12 * s;
            float xFiles = x + cwIn - pad - wFiles, xFolder = xFiles - gap - wFolder, xRef = xFolder - gap - wRef;
            bool can = !_dlcBusy;
            Theme.ButtonAnimated(g, "REFRESH", xRef, by, wRef, bh, s, false, Hov("dlc:refresh", can && _hover == "dlc:refresh"), can, 12 * s, _alpha, press: Press("dlc:refresh"));
            if (can) AddHit("dlc:refresh", xRef, by, wRef, bh);
            Theme.ButtonAnimated(g, "ADD A FOLDER…", xFolder, by, wFolder, bh, s, false, Hov("dlc:folder", can && _hover == "dlc:folder"), can, 12 * s, _alpha, press: Press("dlc:folder"));
            if (can) AddHit("dlc:folder", xFolder, by, wFolder, bh);
            Theme.ButtonAnimated(g, _dlcBusy ? "WORKING…" : "ADD DLC FILES…", xFiles, by, wFiles, bh, s, true, Hov("dlc:files", can && _hover == "dlc:files"), can, 13 * s, _alpha, press: Press("dlc:files"));
            if (can) AddHit("dlc:files", xFiles, by, wFiles, bh);
            PopFade(g, st);
        }
    }
}
