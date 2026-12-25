// SPDX-License-Identifier: GPL-3.0-or-later
// (v0.5.5) The launcher window's setup error reports (OpenSmash.Core SetupReport.cs, SetupReports.cs): an update that
// stopped (its download, unpacking, files replaced - a file in use or access denied by an antivirus among them - the
// launcher's own replacement), the game's rebuild after an update or a repair (the end of its output: a standard plugin's
// or ARCropolis' compile error is there), the maintenance build; at Play, a game not rebuilt after an update (StaleGame.cs)
// and a game that could not start (its game library did not load, #599, or it ended before writing a log line). The error
// code goes with the message the player already gets. OPENSMASH_SETUP_REPORTS=0: none; OPENSMASH_STALE_CHECK=0: no check.
using System.Text.RegularExpressions;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    partial class LauncherForm
    {
        /// <summary>the last report's first line (its code), for the message that follows it; "" when none</summary>
        string _reportLine = "";
        /// <summary>the current update's failure was reported already (by the rebuild)</summary>
        bool _setupReported;
        /// <summary>a stale game is said once a run</summary>
        bool _staleSaid;

        string ReportSuffix() => _reportLine.Length > 0 ? "\n\n" + _reportLine : "";

        /// <summary>the most telling line of a step's output: its last error line, else its last line. The installer's closing
        /// lines that only point above ("The build stopped (the message above says why)", "The build failed (see above)")
        /// give way to the error line before them, which says why: they made one report code of every cause (F17684EE,
        /// BFDDE6B5: no game, no keys, a game window open, a full disk, ...).</summary>
        internal static string ErrorLine(string output)
        {
            var lines = (output ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("##ssbu ", StringComparison.Ordinal)).ToList();
            bool Telling(string l) => Regex.IsMatch(l, @"\b(error|failed|fatal|cannot|could not|stopped|denied|in use)\b", RegexOptions.IgnoreCase)
                                      && !Regex.IsMatch(l, @"^(LOG percent|\[\d+/\d+\])");
            string? hit = lines.LastOrDefault(l => Telling(l) && !PointsAbove(l)) ?? lines.LastOrDefault(Telling);
            return hit ?? lines.LastOrDefault() ?? "";
        }

        /// <summary>the setup's own "ERROR: ..." line of the step that stopped, without the word; null: it has none.
        /// "ERROR: The build stopped (the message above says why)" gives way to the ERROR line before it, which says why
        /// (PointsAbove); an earlier step's ERROR line is not taken.</summary>
        internal static string? StepError(IReadOnlyList<string> log)
        {
            int from = log.Count;
            while (from > 0 && !Regex.IsMatch(log[from - 1], @"^\[\d+/\d+\] ")) from--;
            var errors = log.Skip(from).Where(l => l.StartsWith("ERROR:", StringComparison.Ordinal)).Select(l => l.Substring(6).Trim()).Where(l => l.Length > 0).ToList();
            return errors.LastOrDefault(l => !PointsAbove(l)) ?? errors.LastOrDefault();
        }

        /// <summary>a closing line that only says the reason is above it (see ErrorLine)</summary>
        internal static bool PointsAbove(string line) =>
            Regex.IsMatch(line, @"the message above says why|\(see above\)\.? If the PC ran out of memory|^(\+ FullyQualifiedErrorId : )?The game build failed \(\d+\)\.?$|^PS>|^>> |^\+ ",
                          RegexOptions.IgnoreCase);

        /// <summary>sends a report of this window's (flow: update | rebuild | build | stale | game_start); its first line is
        /// _reportLine at once, its result _updateDetail later</summary>
        void ReportSetup(string flow, string where, string error, int? exitCode = null, string? output = null, Exception? ex = null, IEnumerable<string>? logs = null)
        {
            var f = new SetupFailure
            {
                Kind = SetupReport.KindFor(flow, null, flow == "update" ? ErrorLine(output ?? "") + " " + error : null),
                Where = where, Error = error, ExitCode = exitCode, Root = _repo, Output = output, Detail = ex?.ToString(), Logs = logs,
            };
            SetupReports.Send(f, this, line =>
            {
                _reportLine = line;
                if (flow is "update" or "rebuild" && _updateState == "error") { _updateDetail = line; Invalidate(); }
            });
        }

        /// <summary>(BuildGameAfterUpdateAsync) the installer's build step stopped: a build_error with its output</summary>
        void ReportRebuild(int code, string output)
        {
            _setupReported = true;
            ReportSetup("rebuild", "install_opensmash.ps1 -BuildAfterUpdate", "exit " + code + ": " + ErrorLine(output), code, output);
        }

        /// <summary>(ApplyUpdateAsync) the update stopped: an update_error (a build_error when its output says the build
        /// failed), unless the rebuild reported it already</summary>
        void ReportUpdate(string why, Exception? ex, string output)
        {
            if (_setupReported) return;
            _setupReported = true;
            string error = ex != null ? SetupReport.Describe(ex) : SetupReport.FirstLine(why);
            string said = ErrorLine(output);   // (the updater's own error line: "The updater stopped (exit 1)." alone says nothing)
            if (said.Length > 0 && !error.Contains(said, StringComparison.Ordinal)) error += " — " + said;
            ReportSetup("update", "update (" + (ReleaseMode ? "release " + (_release?.Version?.ToString() ?? "?") : "main") + ")", error, null, output, ex);
        }

        /// <summary>(Play) a game not rebuilt after an update, or a launcher not updated with its game: told once a run, and
        /// reported (stale_game). The check reads two small files: no waiting.</summary>
        void CheckStaleGame()
        {
            if (_staleSaid) return;
            StaleGame.Finding? found;
            try { found = StaleGame.Check(_repo, ReleaseMode ? _release : null); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            if (found == null) return;
            _staleSaid = true;
            Updater.Log(_repo, "stale game: " + found.Detail);
            var f = StaleGame.Failure(_repo, found);
            string first = SetupReports.FirstMessage(f);
            SetupReports.Send(f, this, null);
            // (0.6.0 e2e: a MessageBox opened in the middle of the screen and could end up behind the launcher, PLAY greyed
            // with nothing saying why. Now a window of the launcher's own, over it and centred on it, and the PLAY page's
            // strip says what waits while it is open)
            bool hadLoad = _loadOn; string oldLabel = _loadLabel; float oldProgress = _loadProgress;
            SetLoad(UiLocale.Text("GAME NOT REBUILT  ·  READ THE MESSAGE OVER THE LAUNCHER"), -1);
            Invalidate();
            try { OwnedNotice(UiLocale.Text("OpenSmash"), UiLocale.Text(found.Message) + (first.Length > 0 ? "\n\n" + first : "")); }
            finally
            {
                if (hadLoad) SetLoad(oldLabel, oldProgress); else ClearLoad();
                Invalidate();
            }
        }

        /// <summary>a message in a small window owned by the launcher: centred on it, always over it (modal), drawn in the
        /// launcher's look (dark, a red bar on top, a light OK); Enter, Esc, Space or a click on OK closes it</summary>
        void OwnedNotice(string title, string text)
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            if (!Visible) Show();
            Activate();
            using var f = new NoticeForm(title, text, DeviceDpi / 96f);
            f.ShowDialog(this);
        }

        sealed class NoticeForm : Form
        {
            readonly string _title, _text;
            readonly float _k;
            Rectangle _ok;
            bool _hot;

            public NoticeForm(string title, string text, float k)
            {
                _title = title; _text = text; _k = k;
                FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false; KeyPreview = true; BackColor = Theme.Bg2; Text = title;
                AutoScaleMode = AutoScaleMode.None;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
                int w = (int)(480 * k), pad = (int)(26 * k);
                using var font = new Font("Segoe UI", 14f * k, GraphicsUnit.Pixel);
                Size measured;
                using (var g = CreateGraphics())
                    measured = Size.Ceiling(g.MeasureString(text, font, w - 2 * pad));
                int textTop = (int)(64 * k), bh = (int)(36 * k), bw = (int)(110 * k);
                _ok = new Rectangle(w - pad - bw, textTop + measured.Height + (int)(22 * k), bw, bh);
                ClientSize = new Size(w, _ok.Bottom + pad);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                float k = _k, pad = 26 * k;
                using (var b = new SolidBrush(Theme.Bg2)) g.FillRectangle(b, ClientRectangle);
                using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, 0, 0, ClientSize.Width, 4 * k);
                using (var pen = new Pen(Theme.Line, Math.Max(1, k))) g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
                using (var tf = new Font("Segoe UI Semibold", 12f * k, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(Theme.Accent))
                    g.DrawString(_title.ToUpperInvariant(), tf, b, pad, 24 * k);
                using (var font = new Font("Segoe UI", 14f * k, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(Theme.Text))
                    g.DrawString(_text, font, b, new RectangleF(pad, 64 * k, ClientSize.Width - 2 * pad, _ok.Top - 64 * k));
                using (var b = new SolidBrush(_hot ? Theme.Accent : Theme.Text)) g.FillRectangle(b, _ok);
                using (var bf = new Font("Segoe UI Semibold", 13f * k, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(_hot ? Color.White : Theme.Bg))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(UiLocale.Text("OK"), bf, b, _ok, sf);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                bool hot = _ok.Contains(e.Location);
                if (hot != _hot) { _hot = hot; Invalidate(); }
                Cursor = hot ? Cursors.Hand : Cursors.Default;
            }

            protected override void OnMouseClick(MouseEventArgs e)
            {
                if (_ok.Contains(e.Location)) { DialogResult = DialogResult.OK; Close(); }
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode is Keys.Enter or Keys.Escape or Keys.Space) { DialogResult = DialogResult.OK; Close(); }
            }

            protected override void OnShown(EventArgs e) { base.OnShown(e); Activate(); }
        }

        /// <summary>(Play) the game ended as it was starting: a game_start_error when it could not use its game library or wrote
        /// nothing; the line to add to the message</summary>
        string ReportGameStart(System.Diagnostics.Process proc)
        {
            int? code = null;
            try { code = proc.ExitCode; } catch (InvalidOperationException) { }
            var f = StaleGame.StartFailure(_repo, Path.Combine(_buildDir, "play.log"), code);
            if (f == null) return "";
            string first = SetupReports.FirstMessage(f);
            SetupReports.Send(f, this, null);
            return first.Length > 0 ? "\n\n" + first : "";
        }
    }
}
