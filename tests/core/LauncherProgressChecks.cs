// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using OpenSmash.Core;

static class LauncherProgressChecks
{
    public static void Run(Action<bool, string> check)
    {
        long ticks = 10_000;
        var p = new LauncherProgress(() => ticks);
        int events = 0;
        p.Changed += () => events++;

        // Enqueue and remove
        int q1 = p.Enqueue("mods", "Mod A", "Waiting");
        int q2 = p.Enqueue("mods", "Mod B", "Waiting");
        check(p.Snapshots().Queued.Count == 2, "progress tracker: queued jobs tracked");
        check(p.RemoveQueued(q1) && !p.RemoveQueued(q1) && p.Snapshots().Queued.Select(x => x.Id).SequenceEqual([q2]), "progress tracker: queued job removed cleanly");

        // Begin, step, sanitize ANSI/CR/console bars, and bounded log ring buffer
        int b1 = p.Begin("build", "Building OpenSmash", Path.Combine(Path.GetTempPath(), "build.log"), canCancel: true, step: "Compiling", fraction: 0.25f);
        p.Line(b1, "\x1B[32m[1/4] compiling main.c\x1B[0m\r\n");
        p.Line(b1, "\r[####----]  40%  step A\r[######--]  60%  step B");
        p.Line(b1, "[########] 100%  finished step");
        ticks += System.Diagnostics.Stopwatch.Frequency * 5;
        var s1 = p.Get(b1)!;
        check(s1.Status == ProgressStatus.Running && s1.CanCancel && Math.Abs(s1.ElapsedSeconds - 5.0) < 0.01, "progress tracker: elapsed clock monotonic");
        check(s1.Lines.Count == 2 && s1.Lines[0] == "[1/4] compiling main.c" && s1.Lines[1].Contains("100%"), "progress tracker: ansi stripped, CR kept last, console bar deduped");

        for (int i = 0; i < LauncherProgress.MaxLogLines + 50; i++) p.Line(b1, "line " + i);
        var capped = p.Get(b1)!;
        check(capped.Lines.Count == LauncherProgress.MaxLogLines && capped.Lines[^1] == "line " + (LauncherProgress.MaxLogLines + 49), "progress tracker: ring buffer bounded at MaxLogLines");

        p.MarkCancelling(b1);
        check(p.Get(b1)!.Cancelling, "progress tracker: cancelling flag set");
        p.Finish(b1, ProgressStatus.Stopped);
        check(p.UnseenFailure() == null && p.Snapshots().History[0].Status == ProgressStatus.Stopped, "progress tracker: stopped job does not mark unseen failure");

        // OSC/BiDi sanitization, >MaxLineChars truncation, DroppedLines ring-buffer accounting, and lightweight summaries
        int sec = p.Begin("build", "Sec\u202EJob", step: "\x1B]0;title\x07Clean");
        p.Line(sec, "\x1B]0;evil\x07ok\u202Eline\x08");
        p.Line(sec, new string('x', LauncherProgress.MaxLineChars + 200));
        for (int i = 0; i < LauncherProgress.MaxLogLines; i++) p.Line(sec, "fill " + i);
        var secSnap = p.Get(sec)!;
        check(!secSnap.Name.Contains('\u202E') && !secSnap.Lines[0].Contains('\u202E') && secSnap.DroppedLines >= 2 && p.FindActiveId("build") == sec && p.ActiveSummary().ActiveCount == 1,
            "progress tracker: strips unsafe BiDi/OSC chars, bounds line length, counts DroppedLines, and exposes ActiveSummary");
        p.Finish(sec, ProgressStatus.Done);

        // Shader restart loop and .nro plugin crash extraction
        int sh = p.Begin("shaders", "Preparing shaders", canCancel: true);
        p.Line(sh, "warm: drawing the cache once through (attempt 1)");
        p.Line(sh, "plugin fault in smashline_hook.nro crashed with code 139");
        p.Line(sh, "warm: drawing the cache once through (attempt 2)");
        p.Step(sh, fraction: 0.85f);
        int shResumed = p.ResumeOrBegin(sh, "shaders", "Preparing shaders", canCancel: true);
        p.Step(shResumed, fraction: 0.05f);   // reset Fraction in ResumeOrBegin prevents double attempt bump
        check(p.Get(shResumed)!.Attempts == 3 && p.UnseenFailure() == null, "progress tracker: ResumeOrBegin resets fraction before next step and clears failure");
        p.Finish(shResumed, ProgressStatus.Failed);
        var failed = p.Get(shResumed)!;
        check(failed.Attempts == 3 && failed.Error == "smashline_hook.nro" && failed.Lines.Any(l => l.Contains("=== Attempt 2 (smashline_hook.nro) ===")),
            "progress tracker: shader restart loop and failing plugin captured");
        check(p.UnseenFailure()?.Id == shResumed, "progress tracker: failure marks UnseenFailure");
        int healed = p.ResumeOrBegin(shResumed, "shaders", "Preparing shaders", canCancel: true);
        p.Finish(healed, ProgressStatus.Done);
        check(p.UnseenFailure() == null, "progress tracker: resumed failed job that finishes Done clears UnseenFailure");
        int f2 = p.Begin("shaders", "Shaders fail");
        p.Finish(f2, ProgressStatus.Failed, "err");
        p.ClearUnseenFailure("mods");
        check(p.UnseenFailure()?.Id == f2, "progress tracker: ClearUnseenFailure respects kind filter");
        p.ClearUnseenFailure();
        check(p.UnseenFailure() == null, "progress tracker: ClearUnseenFailure clears flag");

        // History cap + ResumeOrBegin
        int resumed = p.ResumeOrBegin(null, "shaders", "Shaders 2", reason: "initial", canCancel: true);
        int same = p.ResumeOrBegin(resumed, "shaders", "Shaders 2", reason: "retry pass", canCancel: true);
        check(same == resumed && p.Get(resumed)!.Attempts == 2 && p.Get(resumed)!.RestartReason.Contains("retry pass"), "progress tracker: ResumeOrBegin continues existing active entry");
        p.Finish(resumed, ProgressStatus.Done);
        for (int i = 0; i < LauncherProgress.MaxHistory + 10; i++)
        {
            int j = p.Begin("mods", "Mod " + i);
            p.Finish(j, ProgressStatus.Done);
        }
        check(p.Snapshots().History.Count == LauncherProgress.MaxHistory && events > 10, "progress tracker: history bounded and change notifications fired");
    }
}
