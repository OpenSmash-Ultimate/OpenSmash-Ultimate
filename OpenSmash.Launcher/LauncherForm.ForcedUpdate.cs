// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.0) The forced update, as SSBU Arena's start window (tools/launcher/arena/UpdateWindow.cs) does it: at every start of a
// release copy a screen covers the whole launcher (no pages, no PLAY) while the latest release is read; a newer launcher
// replaces this one (SHA-256 checked) and starts again (--updated: the screen comes back and goes on), then the game is brought
// to the release (the installer, the prebuilt runtime, the rebuild of what changed - ApplyUpdateAsync, the same code as
// Settings > Update). Only then the launcher. No "Remind later", no "Don't show this again".
// When it cannot be done, the same ways out as SSBU Arena's:
//   - GitHub does not answer (offline, the API's hourly limit, its own trouble; github.com's releases/latest page asked too):
//     "Could not check for updates" and why, for 4 s; then the launcher as it is (it checks again at its next start). Online,
//     an older build is turned away by the official lobby with "update OpenSmash" (its minimum online level).
//   - the update fails (download, SHA-256, installer, build): "The update failed", why and the report's code; TRY AGAIN, or
//     CONTINUE to the launcher with the game of before (the update's files say where it stopped; the next start tries again).
//   - the launcher cannot replace itself (an antivirus, a file in use): written to the log, the game's update goes on.
//   - the game (OpenSmash's or SSBU Arena's) is open: "Close the game to update" (it looks again every 3 s for a minute, as
//     SSBU Arena's launcher does), then the launcher, whose Settings > Update says it.
// Not for a git checkout, the "main" channel, OPENSMASH_UPDATE=off, an install that is not finished (no build\ssbu.exe, no
// installer) or OPENSMASH_FORCED_UPDATE=0 (the switch: the update is then in Settings > Update only).
using System.Drawing;
using System.Drawing.Drawing2D;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    partial class LauncherForm
    {
        /// <summary>the start screen's state: null = not on screen; "check", "work", "wait" (the game is open), "done",
        /// "nocheck" (GitHub did not answer), "failed" (TRY AGAIN / CONTINUE)</summary>
        string? _boot;
        string _bootTitle = "", _bootText = "", _bootNote = "";
        double _bootAt = -1, _bootShownAt = -1;
        TaskCompletionSource<bool>? _bootChoice;   // (failed: true = try again, false = continue)
        bool _lastUpdateFailed;                    // (ApplyUpdateAsync: the last update ended with an error)
        string _lastUpdateWhy = "";

        bool BootScreenOn => _boot != null;

        /// <summary>OPENSMASH_FORCED_UPDATE: anything but "0" = on</summary>
        internal static bool ForcedUpdateSwitch(string? variable) => (variable ?? "").Trim() != "0";

        /// <summary>the start screen runs here: a release copy, installed and built, the switch on</summary>
        bool ForcedUpdate => ForcedUpdateSwitch(Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE")) && ReleaseMode
                             && File.Exists(GameFolder.Installer(_repo)) && GameFolder.IsBuilt(_repo);

        /// <summary>What the start screen says under the game's update: the release's game_build (opensmash-release.json, 0.6.0
        /// on), else nothing. Its "recompile" is for a player who comes from the version before that change: from a later one
        /// nothing of the game is compiled (0.6.4-rc.2 to rc.3: a minute, announced as 7). So the minutes are only named once
        /// the build says it (<paramref name="recompiles"/>: LauncherForm.cs GameBuildRecompiles), whatever the release said.</summary>
        internal static string GameBuildNote(string? kind, int minutes, bool recompiles)
        {
            if (recompiles)
                return "This update recompiles the game once: " + (minutes > 0 ? "about " + minutes + " min" : "about 10 min") +
                       " on a 6-core PC, longer on slower ones. Leave OpenSmash open: it carries on at the next start if it is closed.";
            if (kind == "recompile") return "Leave OpenSmash open: about a minute, or some minutes more if the game's code has to be compiled again.";
            if (kind == "runtime") return "A short update: about a minute.";
            if (kind == "none") return "A short update: only the files that changed.";
            return "";
        }

        void Boot(string state, string title, string text, string note = "")
        {
            if (InvokeRequired) { BeginInvoke(() => Boot(state, title, text, note)); return; }
            if (_boot != state) _bootAt = Now;
            if (_bootShownAt < 0) _bootShownAt = Now;
            _boot = state;
            _bootTitle = title;
            _bootText = text;
            _bootNote = note;
            Invalidate();
        }

        /// <summary>on screen long enough to be read (SSBU Arena's Later: 0.9 s at least from the first frame)</summary>
        async Task BootLinger(int ms)
        {
            int min = 900 - (int)((Now - _bootShownAt) * 1000);
            await Task.Delay(Math.Max(1, Math.Max(ms, min)));
        }

        void BootEnd()
        {
            _boot = null;
            _bootChoice = null;
            ClearLoad();
            Invalidate();
        }

        static string VersionLine() => "OpenSmash " + (Updater.Current.ToString() == "0.0.0" ? "(local build)" : Updater.Current.ToString());

        bool GameOpenForUpdate() =>
            ArenaPlayBusy || _arenaState.GameRunning || _arena?.Busy == true || (_gameProcess != null && !_gameProcess.HasExited) || OpenSmashGameRunningElsewhere();

        /// <summary>the start screen: returns when the launcher may be used (or is closing: a new launcher was started)</summary>
        async Task BootUpdateAsync()
        {
            Updater.CleanUp();
            Updater.Log(_repo, "start screen: launcher " + Updater.Current + ", channel " + ChannelSetting());
            while (!IsDisposed)
            {
                Boot("check", "Checking for updates", VersionLine());
                _loadProgress = -1;
                await CheckForUpdatesAsync(false);
                if (IsDisposed) return;
                if (_updateState == "error" || _updateState == "idle")
                {   // (SSBU Arena: "Could not check for updates" and why, 4 s, then the launcher as it is)
                    string why = Releases.LastCheckError ?? _updateMessage;
                    Updater.Log(_repo, "start screen: no check (" + why + "): the launcher opens as it is");
                    Boot("nocheck", "Could not check for updates", ShortError(why),
                         "OpenSmash opens as it is and checks again at its next start. Online, an older version is told to update.");
                    await BootLinger(4000);
                    BootEnd();
                    return;
                }
                if (_updateState != "available" || _release == null)
                {
                    Boot("done", "Up to date", VersionLine().Replace("(local build)", _release?.Version.ToString() ?? ""));
                    _loadProgress = 1;
                    await BootLinger(500);
                    BootEnd();
                    return;
                }
                // the game (or SSBU Arena's) is open: its files cannot be replaced. Looked at again every 3 s for a minute.
                for (int i = 0; i < 20 && GameOpenForUpdate(); i++)
                {
                    Boot("wait", "Close the game to update", UiLocale.Interpolate($"OpenSmash {_release.Version} is ready to install: close the game and the update starts."));
                    await Task.Delay(3000);
                    if (IsDisposed) return;
                }
                if (GameOpenForUpdate())
                {
                    Updater.Log(_repo, "start screen: the game is open, the update is left to Settings > Update");
                    _updateMessage = UiLocale.Interpolate($"Close the game to update OpenSmash to {_release.Version}, then press UPDATE.");
                    BootEnd();
                    return;
                }
                bool launcher = Updater.LauncherOutdated(_release);
                Boot("work", launcher ? "Updating the launcher" : UiLocale.Interpolate($"Updating to {_release.Version}"),
                     launcher ? UiLocale.Interpolate($"OpenSmash {_release.Version}: it starts again by itself") : "Downloading " + _release.Tag + "…",
                     launcher ? "" : GameBuildNote(_release.GameBuild, _release.GameBuildMinutes, false));
                Updater.Log(_repo, "start screen: update to " + _release.Version + (launcher ? " (launcher first)" : "") +
                                   (_release.GameBuild != null ? ", game_build " + _release.GameBuild + (_release.GameBuildMinutes > 0 ? " " + _release.GameBuildMinutes + " min" : "") : ""));
                await ApplyUpdateAsync();
                if (IsDisposed || _closingForUpdate) return;      // (the new launcher was started)
                if (!_lastUpdateFailed)
                {
                    Boot("done", UiLocale.Interpolate($"Updated to {_release.Version}"), "Opening OpenSmash");
                    _loadProgress = 1;
                    await BootLinger(700);
                    BootEnd();
                    return;
                }
                // (SSBU Arena: "The update failed", why; TRY AGAIN or CONTINUE)
                Boot("failed", "The update failed", ShortError(_lastUpdateWhy),
                     (_reportLine.Length > 0 ? _reportLine + "   ·   " : "") + "CONTINUE opens OpenSmash with the version you had, which may be too old to play online; the next start tries again.");
                _bootChoice = new TaskCompletionSource<bool>();
                bool again = await _bootChoice.Task;
                if (!again) { Updater.Log(_repo, "start screen: the update failed, CONTINUE"); BootEnd(); return; }
                Updater.Log(_repo, "start screen: TRY AGAIN");
            }
        }

        bool _closingForUpdate;   // (a new launcher was started: this one closes)

        /// <summary>a new launcher was started (--updated): this one ends so it gets the single-instance mutex (it waits 20 s for
        /// it). Close() is posted to the message loop; the process ends after 3 s if it is still there. (12/12 test: right after the
        /// running exe was replaced, Close() and Application.Exit() returned with the window open and no FormClosing - a WM_CLOSE
        /// from outside closed it - and the new launcher gave up after its 20 s, leaving the old screen on. Nothing is lost here:
        /// the start screen runs before the settings are read.)</summary>
        void CloseForNewLauncher()
        {
            _closingForUpdate = true;
            Updater.Log(_repo, "closing for the new launcher");
            try { BeginInvoke(new Action(Close)); } catch { }
            var t = new System.Windows.Forms.Timer { Interval = 3000 };
            t.Tick += (s, e) => { t.Stop(); Updater.Log(_repo, "the window did not close by itself: the process ends for the new launcher"); Environment.Exit(0); };
            t.Start();
        }

        bool ActivateBootHit(string id)
        {
            if (!BootScreenOn) return false;
            switch (id)
            {
                case "boot:retry": _bootChoice?.TrySetResult(true); return true;
                case "boot:continue": _bootChoice?.TrySetResult(false); return true;
                case "boot:log": OpenUpdateLog(); return true;
                case "close": Close(); return true;
                case "min": WindowState = FormWindowState.Minimized; return true;
            }
            return true;      // (nothing under the screen takes a click)
        }

        void OpenUpdateLog()
        {
            // (0.6.2, A014D85F) the updater's own output first (its error is there), then the installer's transcript, then
            // the update check's lines
            foreach (var f in new[] { UpdateOutputLog(_repo), Path.Combine(_repo, "install.log"), Path.Combine(_repo, "build", "launcher_update.log") })
            {
                if (!File.Exists(f)) continue;
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(f) { UseShellExecute = true }); } catch { }
                return;
            }
        }

        /// <summary>closing the window while the update runs: asked first (it carries on at the next start)</summary>
        bool BootCloseRefused()
        {
            if (_boot != "work" || !_updateApplying || _closingForUpdate) return false;
            var answer = MessageBox.Show(this, UiLocale.Text("OpenSmash is being updated. If you close it now, the update carries on at the next start.\n\nClose OpenSmash?"),
                                         "OpenSmash update", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            return answer != DialogResult.Yes;
        }

        // ---------------------------------------------------------------------------------------------------------------
        // The screen: the whole window (the header's close and minimize stay), the brand, the state, a bar, the buttons.
        void PaintBootScreen(Graphics g, int W, int H)
        {
            float s = _s;
            using (var b = new SolidBrush(Color.FromArgb(255, 8, 9, 12))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("boot:block", 0, 0, W, H);

            // the window's own buttons (close, minimize)
            float cx = W - 40 * s, cy = HeaderH * s / 2, a = 7 * s;
            using (var pen = new Pen(A(Theme.Mix(Theme.Muted, Theme.Accent, Hov("close", _hover == "close"))), Math.Max(1.4f, 1.6f * s)))
            {
                g.DrawLine(pen, cx - a, cy - a, cx + a, cy + a);
                g.DrawLine(pen, cx + a, cy - a, cx - a, cy + a);
            }
            AddHit("close", cx - 17 * s, cy - 17 * s, 34 * s, 34 * s);
            float nx = cx - 40 * s;
            using (var pen = new Pen(A(Theme.Mix(Theme.Muted, Theme.Text, Hov("min", _hover == "min"))), Math.Max(1.4f, 1.6f * s)))
                g.DrawLine(pen, nx - a, cy, nx + a, cy);
            AddHit("min", nx - 17 * s, cy - 17 * s, 34 * s, 34 * s);

            float mw = Math.Min(720 * s, W - 80 * s), mx = (W - mw) / 2, top = H / 2f - 150 * s;
            float e = Theme.Ease(Clamp01((float)(Now - _bootShownAt) / 0.35f));
            var st = PushFade(g, e, 12 * s);

            // brand
            float mark = 40 * s;
            float ww = Theme.TextWidth(g, "OPENSMASH", FD(26 * s), 1f * s) + Theme.TextWidth(g, "-ULTIMATE", FD(26 * s), 1f * s);
            float bx = (W - (mark + 14 * s + ww)) / 2;
            if (_logo != null) g.DrawImage(_logo, bx, top, mark, mark);
            float wx = bx + mark + 14 * s;
            float w1 = Theme.Label(g, "OPENSMASH", FD(26 * s), A(Theme.Text), wx, top, mark, 1f * s);
            Theme.Label(g, "-ULTIMATE", FD(26 * s), A(Theme.Dim), wx + w1 + 1f * s, top, mark, 1f * s);

            // state, percent
            float ty = top + mark + 56 * s;
            bool failed = _boot == "failed", warn = failed || _boot == "nocheck" || _boot == "wait";
            Theme.Label(g, UiLocale.Text(_bootTitle).ToUpperInvariant(), FD(24 * s), A(failed ? Theme.Accent : Theme.Text), mx, ty, 32 * s, 0.6f * s);
            bool bar = _boot == "check" || _boot == "work" || _boot == "done" || _boot == "wait";
            float p = _boot == "done" ? 1 : _loadProgress;
            if (bar && p >= 0 && _boot == "work")
                Theme.Label(g, (int)(Math.Clamp(p, 0, 1) * 100) + "%", FD(24 * s), A(Theme.Accent), mx, ty, 32 * s, 0.6f * s, StringAlignment.Far, mw);

            // the bar (indeterminate while the length is not known)
            float by = ty + 44 * s, bh = 6 * s, cut = 4 * s;
            using (var track = Theme.Para(mx, by, mw, bh, cut))
            using (var b = new SolidBrush(A(White(16))))
                g.FillPath(b, track);
            if (bar)
            {
                float p0, p1;
                if (p < 0) { float span = 0.22f, t = (float)(Now % 1.3 / 1.3); p0 = t * (1 + span) - span; p1 = p0 + span; }
                else { p0 = 0; p1 = Math.Clamp(p, 0.02f, 1f); }
                float x0 = mx + Math.Max(0, p0) * mw, x1 = mx + Math.Min(1, p1) * mw;
                if (x1 - x0 > 1)
                {
                    var cs = g.Save();
                    using (var clip = Theme.Para(mx, by, mw, bh, cut)) g.SetClip(clip);
                    using (var fill = Theme.Para(x0, by, Math.Max(bh, x1 - x0), bh, cut))
                    using (var b = new SolidBrush(A(Theme.Accent)))
                        g.FillPath(b, fill);
                    g.Restore(cs);
                }
            }

            // what it does now: the update's own line while it runs (the installer's steps, the build's percent and time left)
            string text = _boot == "work" && _updateApplying && !string.IsNullOrEmpty(_loadLabel) && _loadLabel != "UPDATING OPENSMASH"
                ? _loadLabel : UiLocale.Text(_bootText);
            float dy = by + bh + 16 * s;
            Theme.DrawWrapped(g, text, FB(15 * s), A(warn ? Theme.Text : Theme.Muted), mx, dy, mw, 64 * s);
            string note = _bootNote;
            if (_boot == "work" && _updateApplying && _gameBuildRecompiles) note = GameBuildNote(_release?.GameBuild, _release?.GameBuildMinutes ?? 0, true);   // (the build said it)
            if (note.Length > 0) Theme.DrawWrapped(g, UiLocale.Text(note), FB(13 * s), A(Theme.Muted), mx, dy + 64 * s, mw, 60 * s);

            if (failed && _bootChoice != null)
            {
                float bhh = 44 * s, byy = dy + 136 * s, wb = 170 * s;
                float xc = mx + mw - wb, xr = xc - 12 * s - wb, xl = mx;
                Theme.ButtonAnimated(g, "CONTINUE", xc, byy, wb, bhh, s, false, Hov("boot:continue", _hover == "boot:continue"), true, 13 * s, _alpha, press: Press("boot:continue"));
                AddHit("boot:continue", xc, byy, wb, bhh);
                Theme.ButtonAnimated(g, "TRY AGAIN", xr, byy, wb, bhh, s, true, Hov("boot:retry", _hover == "boot:retry"), true, 13 * s, _alpha, press: Press("boot:retry"));
                AddHit("boot:retry", xr, byy, wb, bhh);
                Theme.ButtonAnimated(g, "OPEN THE LOG", xl, byy, wb, bhh, s, false, Hov("boot:log", _hover == "boot:log"), true, 13 * s, _alpha, press: Press("boot:log"));
                AddHit("boot:log", xl, byy, wb, bhh);
            }
            PopFade(g, st);
        }
    }
}
