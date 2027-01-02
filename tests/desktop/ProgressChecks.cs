// SPDX-License-Identifier: GPL-3.0-or-later
using System.Drawing;
using System.Reflection;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// Launcher Progress page (Visuals/ProgressArtwork.cs), clickable status strip (LauncherArtwork.cs),
// and MainWindow tracking (MainWindow.Progress.cs / LauncherProgress.cs).
static class ProgressChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL progress: " + what); Console.WriteLine("PASS progress: " + what); }

    public static void Run(string temporary, string? pictures)
    {
        string root = Path.Combine(temporary, "progress-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var project = new Project(root, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!);
        File.WriteAllText(project.GameExecutable, "synthetic fixture");

        if (pictures != null) Directory.CreateDirectory(pictures);

        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        try
        {
            window.Show();
            var s = window.Surface;
            s.FrozenTime = 50;
            object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
            void Step(double dt = .5)
            {
                for (int i = 0; i < 2; i++)
                {
                    s.FrozenTime += dt;
                    s.InvalidateVisual();
                    Dispatcher.UIThread.RunJobs();
                    using (window.CaptureRenderedFrame()) { }
                    Dispatcher.UIThread.RunJobs();
                }
            }
            void Shot(string name)
            {
                if (pictures == null) return;
                Step(.2);
                using var frame = window.CaptureRenderedFrame();
                frame?.Save(Path.Combine(pictures, name + ".png"));
            }
            List<(string Id, RectangleF R)> Hits() => [.. ((List<(string Id, RectangleF R)>)Get("_hits")!)];
            void ClickHit(string id)
            {
                var r = Hits().LastOrDefault(h => h.Id == id).R;
                Check(r.Width > 0 && r.Height > 0, $"hit '{id}' is painted");
                double scale = (double)Get("_pixelScale")!;
                var p = new Avalonia.Point((r.X + r.Width / 2) / scale, (r.Y + r.Height / 2) / scale);
                window.MouseMove(p); Step(.1);
                window.MouseDown(p, MouseButton.Left);
                window.MouseUp(p, MouseButton.Left);
                Step(.4);
            }
            void Key(PhysicalKey key)
            {
                window.KeyPressQwerty(key, RawInputModifiers.None);
                window.KeyReleaseQwerty(key, RawInputModifiers.None);
                Step(.3);
            }

            // 1. Empty progress state + F9 toggle + Play submenu restoration
            s.Navigate("play");
            Step(1);
            Key(PhysicalKey.F9);
            Check(s.CurrentView == "progress", "F9 opens progress view from Play");
            Shot("progress-empty");
            Key(PhysicalKey.F9);
            Check(s.CurrentView == "play", "F9 again returns to Play");

            s.OpenPlayMenu("mods");
            Step(.8);
            int selBefore = (int)Get("_sel")!;
            string logFile = Path.Combine(root, "build", "test_build.log");
            File.WriteAllText(logFile, "initial line\n");
            bool cancelCalled = false;
            int buildId = (int)typeof(MainWindow).GetMethod("BeginTrackedJob", Any)!.Invoke(window, ["build", "Building the game", logFile, (Action)(() => cancelCalled = true), "Linking runtime", 0.42f, null])!;
            int shaderId = s.ProgressJobs.Begin("shaders", "Preparing shaders", Path.Combine(root, "build", "shaders.log"), canCancel: true, step: "Compiling shaders", fraction: 0.65f);
            int waitModId = s.ProgressJobs.Enqueue("mods", "Queued Texture Pack", "Waiting");
            for (int i = 0; i < 65; i++)
                s.ProgressJobs.Line(buildId, $"[{i + 1}/65] compiling object_{i}.c with optimization flags and diagnostics output for scroll test");

            s.SetOperationProgress("Linking runtime", 0.42f);
            s.OperationRunning = true;
            Step(1);
            Check(Hits().Any(h => h.Id == "job:strip"), "bottom status strip exposes clickable job:strip hit");
            ControlAutomationPeer.CreatePeerForElement(s);
            Step(.3);
            Check(((Dictionary<string, string>)Get("_saysOf")!).TryGetValue("job:strip", out var stripSays) && stripSays.Contains("+1"), "multi-job strip indicates +1 concurrent job");

            ClickHit("job:strip");
            Check(s.CurrentView == "progress", "clicking job:strip navigates to Progress view");
            Step(1);

            // 2. Responsive captures with active, queued, and long wrapped live logs
            (window.Width, window.Height) = (1440, 810); Shot("progress-wide-1440x810");
            (window.Width, window.Height) = (1280, 720); Shot("progress-medium-1280x720");
            (window.Width, window.Height) = (960, 540); Shot("progress-compact-960x540");
            (window.Width, window.Height) = (700, 900); Shot("progress-narrow-700x900");
            (window.Width, window.Height) = (1280, 720); Step(.5);

            // 3. Log scroll preservation when reading older lines while streaming new output
            var logBox = Hits().Last(h => h.Id == "prog:log").R;
            double pxScale = (double)Get("_pixelScale")!;
            window.MouseMove(new((logBox.X + logBox.Width / 2) / pxScale, (logBox.Y + logBox.Height / 2) / pxScale));
            Key(PhysicalKey.Home);
            int scrollAtTop = (int)Get("_progLogScroll")!;
            Check(scrollAtTop > 0, $"Home scrolls up into older log lines ({scrollAtTop})");
            s.ProgressJobs.Line(buildId, "[66/65] late log line streamed while reading top");
            Step(.3);
            Check((int)Get("_progLogScroll")! >= scrollAtTop, "reading offset stays anchored when new log lines arrive");
            Key(PhysicalKey.End);
            Check((int)Get("_progLogScroll") == 0, "End jumps back to live log tail");

            // 4. Copy log writes full log to Clipboard
            string copied = "";
            var prevCopy = s.CopyTextRequested;
            s.CopyTextRequested = async t => { copied = t; return prevCopy != null ? await prevCopy(t) : true; };
            ClickHit("prog:copy");
            s.CopyTextRequested = prevCopy;
            Check(copied.Contains("[Building the game]") && copied.Contains("late log line streamed"), "Copy log exports job summary and log lines");
            if (window.Clipboard is { } cb)
            {
                string? clip = cb.TryGetTextAsync().GetAwaiter().GetResult();
                Check(clip != null && clip.Contains("late log line streamed"), "Clipboard receives copied log text");
            }

            // 5. Stop confirmation + cancel callback WITHOUT closing window, plus Back restores Play submenu
            ClickHit("prog:stop");
            Check(s.HasPrompt, "Stop asks for confirmation first");
            s.Activate("modal:yes");
            Step(.3);
            Check(cancelCalled && window.IsVisible && s.ProgressJobs.Get(buildId)!.Cancelling, "Confirming Stop cancels job without closing launcher");
            s.ProgressJobs.Finish(buildId, ProgressStatus.Stopped);
            s.OperationRunning = false;

            ClickHit("nav:back");
            Check(s.CurrentView == "play" && (string)Get("_playOpen")! == "mods" && (int)Get("_sel")! == selBefore,
                "Back from Progress restores previous Play submenu and selection");

            // 6. Shader restart loop + .nro failure -> sticky failure strip -> open clears badge
            s.ProgressJobs.Line(shaderId, "warm: drawing the cache once through (pass 1)");
            s.ProgressJobs.Line(shaderId, "plugin fault in smashline_bad.nro crashed");
            s.ProgressJobs.Line(shaderId, "warm: drawing the cache once through (pass 2)");
            s.ProgressJobs.Finish(shaderId, ProgressStatus.Failed);
            s.ProgressJobs.RemoveQueued(waitModId);
            Check(s.ProgressJobs.UnseenFailure()?.Id == shaderId, "failing shader job sets UnseenFailure badge");

            s.Navigate("mods_home");
            Step(1);
            Check(Hits().Any(h => h.Id == "job:strip"), "failure chip appears on bottom strip across other tabs");
            Shot("progress-failure-strip");

            ClickHit("job:strip");
            Check(s.CurrentView == "progress" && s.ProgressJobs.UnseenFailure() == null, "opening Progress via failure chip clears unseen failure badge");
            Check((string)Get("_progJobId")! == "prog:job:" + shaderId, "opening via failure chip selects the failed job");
            Shot("progress-failed-shader-detail");

            string prevLang = OpenSmash.Launcher.UiLocale.Preference;
            string? prevEnvLang = Environment.GetEnvironmentVariable("SSBU_UI_LANGUAGE");
            try
            {
                Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", "es");
                OpenSmash.Launcher.UiLocale.Select("es");
                (window.Width, window.Height) = (960, 540);
                Shot("progress-es-960x540");
            }
            finally
            {
                Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", prevEnvLang);
                OpenSmash.Launcher.UiLocale.Select(prevLang);
            }

            // 7. Verify Stop button removal on queued job directly on Progress view
            int qJob = s.ProgressJobs.Enqueue("mods", "Queued Stage Pack", "Waiting");
            Step(.3);
            ClickHit("prog:job:" + qJob);
            Step(.2);
            ClickHit("prog:stop");
            Step(.3);
            Check(s.ProgressJobs.Snapshots().Queued.All(q => q.Id != qJob), "Remove on queued job drops it from queue");

            // 8. WrapLogLines deep-indent safety + CanOpenLogFile traversal protection
            var wrapped = ClassicSurface.WrapLogLines(["                    indented_long_token_without_spaces"], 20);
            Check(wrapped.Count >= 2, "WrapLogLines handles deeply indented lines at narrow width without hanging");
            var canOpen = typeof(ClassicSurface).GetMethod("CanOpenLogFile", Any)!;
            string outsideLog = Path.Combine(root, "outside.log"); File.WriteAllText(outsideLog, "x");
            string exeLog = Path.Combine(root, "build", "bad.exe"); File.WriteAllText(exeLog, "x");
            Check((bool)canOpen.Invoke(s, [logFile])! && !(bool)canOpen.Invoke(s, [outsideLog])! && !(bool)canOpen.Invoke(s, [exeLog])!,
                "CanOpenLogFile permits build log files and rejects traversal or non-log extensions");

            // 9. Preserve reflection signatures relied upon by ShaderGateDesktopChecks and ComfortChecks
            var py4 = typeof(MainWindow).GetMethod("Python", Any, [typeof(string), typeof(string[]), typeof(Action<string>), typeof(CancellationToken)]);
            var hdrJob = typeof(MainWindow).GetMethod("HdrJob", Any);
            Check(py4 != null && hdrJob != null, "MainWindow preserves 4-arg Python and unambiguous HdrJob signatures");
            var hdrTask = (Task)hdrJob!.Invoke(window, ["Syncing HDR", (Func<CancellationToken, Task>)(_ => Task.CompletedTask), false])!;
            while (!hdrTask.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
            hdrTask.GetAwaiter().GetResult();
            Check(s.ProgressJobs.Snapshots().History.Any(h => h.Kind == "hdr" && h.Name == "Syncing HDR" && h.Status == ProgressStatus.Done),
                "HdrJob compatibility overload tracks completion in ProgressJobs");
        }
        finally
        {
            window.Close();
        }
    }
}
