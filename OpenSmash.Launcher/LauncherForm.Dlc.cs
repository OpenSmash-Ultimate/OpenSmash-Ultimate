using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // Settings > DLC: the add-on content (DLC) the game sees, and adding more after the install without setting the game up
    // again. The game reads only a list, dump\modules\aoc.cfg (runtime/hle_env.c: one "<index> <title id> v<version> ..." a
    // line): Smash's DLC fighters, stages and music are data of the 13.0.5 update already, an owned add-on content only
    // turns them on. Adding DLC = tools/nca.py aoc-cfg --merge over the files the player picks (.nsp, .xci with the DLC in it,
    // .nsz, or an installed-content folder of .nca files): it opens only each package's metadata NCA, checks that it is an
    // add-on content of this game (01006A800016E000), and adds it to the list. The files are not copied anywhere.
    // The build's step 7 (tools/build_game.py) reads the game folder's DLC again with --merge too, so what is added here stays.
    // (the list, the keys folder and the tool's answer: OpenSmash.Core DlcList.cs, shared with OpenSmash.Avalonia)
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
                return "Add the DLC you dumped from your Switch (.nsp, .nsz or .xci files, or an installed-content folder). "
                     + "Nothing is copied; the fighters, stages and music are already in the 13.0.5 update.";
            return UiLocale.Interpolate($"Turned on: DLC {DlcList.Ranges(list.Select(e => e.Index))}.") + " "
                 + UiLocale.Text("To add more, pick your other DLC files. The ones already on stay on.");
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
            float cwIn = cw;   // (2026-12-20: as wide as the other tabs' rows, so the group's row at the right sits over its edge; the text keeps a readable width)
            float pad = 30 * s;
            float textW = Math.Min(cwIn - pad * 2, 660 * s);
            // (as tall as what it holds, as the Update card: the last add's answer, the list, the buttons)
            float MeasureText(string t) => g.MeasureString(UiLocale.Text(t), FB(14 * s), (int)Math.Max(1, textW)).Height;
            float answerPart = _dlcText.Length > 0 ? Math.Min(64 * s, MeasureText(_dlcText) + 2 * s) + 12 * s : 0;
            float ch = Math.Min(viewH, 76 * s + answerPart + Math.Max(44 * s, MeasureText(DlcStatus()) + 4 * s) + 16 * s + 44 * s + 28 * s);
            using (var p = Theme.RoundRect(x, listTop, cwIn, ch, 6 * s))
            {
                using (var b = new SolidBrush(A(Theme.Fade(Theme.Text, 0.03f)))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Fade(Theme.Text, 0.2f)), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            int n = _dlc.Count;
            string big = _dlcBusy ? "Reading the DLC…" : n == 0 ? "No DLC on" : n == 1 ? "1 DLC package on" : UiLocale.Interpolate($"{n} DLC packages on");
            Theme.Label(g, big, FB(24 * s, true), A(n > 0 && !_dlcBusy ? Theme.Text : Theme.Muted), x + pad, listTop + 24 * s, 34 * s);
            float ty = listTop + 76 * s;
            float bh = 44 * s, by = listTop + ch - bh - 28 * s;
            float textH = by - ty - 16 * s;
            if (_dlcText.Length > 0)
            {   // (the last add's answer first, the list under it)
                float answerH = Math.Min(Math.Min(textH, 64 * s), g.MeasureString(UiLocale.Text(_dlcText), FB(14 * s), (int)textW).Height + 2 * s);
                Theme.DrawWrapped(g, _dlcText, FB(14 * s), A(Theme.Text), x + pad, ty, textW, answerH);
                ty += answerH + 12 * s;
                textH = by - ty - 16 * s;
            }
            Theme.DrawWrapped(g, DlcStatus(), FB(14 * s), A(Theme.Muted), x + pad, ty, textW, Math.Max(0, textH));
            float gap = 12 * s, k = Math.Min(1, (cwIn - pad * 2 - gap * 2) / (550 * s));   // (smaller in a narrow window)
            float wFiles = 230 * s * k, wFolder = 190 * s * k, wRef = 130 * s * k;
            float xFiles = x + cwIn - pad - wFiles, xFolder = xFiles - gap - wFolder, xRef = xFolder - gap - wRef;
            bool can = !_dlcBusy;
            SettingsButton(g, "Refresh", xRef, by, wRef, bh, false, Hov("dlc:refresh", can && _hover == "dlc:refresh"), can, 14 * s, Press("dlc:refresh"));
            if (can) AddHit("dlc:refresh", xRef, by, wRef, bh);
            SettingsButton(g, "Add a folder…", xFolder, by, wFolder, bh, false, Hov("dlc:folder", can && _hover == "dlc:folder"), can, 14 * s, Press("dlc:folder"));
            if (can) AddHit("dlc:folder", xFolder, by, wFolder, bh);
            SettingsButton(g, _dlcBusy ? "Working…" : "Add DLC files…", xFiles, by, wFiles, bh, true, Hov("dlc:files", can && _hover == "dlc:files"), can, 14 * s, Press("dlc:files"));
            if (can) AddHit("dlc:files", xFiles, by, wFiles, bh);
            PopFade(g, st);
        }
    }
}
