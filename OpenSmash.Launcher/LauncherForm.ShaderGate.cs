// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher;

// Play stays shut until every shader is prepared (OpenSmash.Core ShaderGate: the rule and its states; tools/shader_aot.py --state
// answers it, tools/shader_aot.py prepares). Asked at the launcher's start, after every build of the game, after the game, and
// once more before each start. While it is shut the cards' PLAY says PREPARING SHADERS and the strip at the bottom has the bar and
// the time left; a failure says why, with TRY AGAIN and, after the second in a row, PLAY ANYWAY.
// SSBU Arena's PLAY is not this one's: its game prepares its own.
// OPENSMASH_SHADERS_AUTO=0 (tests, developers): nothing is prepared unasked, and Play is open.
public partial class LauncherForm
{
    ShaderGate? _gate;
    ShaderGate Gate => _gate ??= new ShaderGate(_repo);
    System.Windows.Forms.Timer? _gateTimer;
    Task? _gateAsk;
    int _gateLater;           // (seconds until it is asked again; 0: not waited for)
    bool _shadersStopped;     // (this launcher stopped its own run, for a build or its end: no failure)
    static bool ShadersByHand => Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO") == "0";

    bool ShadersOpen => Gate.Open || ShadersByHand;
    bool ShadersRun => _shaderProc is { HasExited: false };
    bool ShadersReady => Gate.Now == ShaderGate.Phase.Ready;

    /// <summary>what stands in PLAY's place on a card, and whether it can be pressed</summary>
    (string Id, string Label, bool On) PlayOr(string id, string label)
    {
        bool live = _built && !Busy;
        if (!_built || ShadersOpen) return (id, label, live);
        return Gate.Now switch
        {
            ShaderGate.Phase.Failed => ("shaders:retry", "TRY AGAIN", live),
            ShaderGate.Phase.Asking => (id, label, false),   // (under a second at the launcher's start: only grey)
            _ => (id, "PREPARING SHADERS", false),
        };
    }

    /// <summary>beside it, instead of "Private room": why Play is shut, once the preparation failed</summary>
    bool ShadersFailed => _built && !ShadersOpen && Gate.Now == ShaderGate.Phase.Failed;

    /// <summary>asks whether the shaders are prepared, and prepares them if not</summary>
    void AskShadersIfNeeded() => _ = AskShaders();

    Task AskShaders()
    {
        if (!_built || IsDisposed || ShadersRun) return Task.CompletedTask;
        if (_gateAsk is { IsCompleted: false }) return _gateAsk;
        return _gateAsk = Ask();
        async Task Ask()
        {
            _gateLater = 0;
            var s = await Task.Run(ShaderAnswer);
            if (!IsDisposed && !ShadersRun) GateDo(Gate.Answered(s, DateTime.UtcNow));
        }
    }

    volatile bool _modsChanged;   // (RunPython, HdrRun: a tool has changed the mods, which can bring shaders of their own; however short it ran)
    sealed class AtEnd(Action what) : IDisposable { public void Dispose() => what(); }
    void NoteMods(string[] args) { if (args.Length > 0 && ShaderGate.ChangesMods(args[0], args.Length > 1 ? args[1] : "")) _modsChanged = true; }
    bool _olderShaderTool;   // (said once in the log)
    ShaderState? ShaderAnswer()
    {
        if (!ShaderGate.ToolAnswers(_repo))
        {
            if (!_olderShaderTool) Updater.Log(_repo, "tools\\shader_aot.py is an older OpenSmash's: the shaders are not asked about, Play is open");
            _olderShaderTool = true;
            return ShaderGate.OlderTool;
        }
        try
        {
            using var p = Process.Start(ShaderTool("--state"));
            if (p == null) return null;
            var text = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60000)) { p.Kill(entireProcessTree: true); return null; }
            return text.Wait(5000) ? ShaderState.FromOutput(text.Result) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException) { return null; }
    }

    ProcessStartInfo ShaderTool(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _pythonExe, WorkingDirectory = _repo, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
        psi.ArgumentList.Add(Path.Combine(_repo, "tools", "shader_aot.py"));
        foreach (string a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    void GateDo(ShaderGate.Next next)
    {
        switch (next)
        {
            case ShaderGate.Next.Ask: AskShadersIfNeeded(); break;
            case ShaderGate.Next.Start when ShadersByHand: _shaderPrompt = true; _shaderPromptAt = Now; break;
            case ShaderGate.Next.Start when Busy || _storageBusy || _shaderClearing: _gateLater = 5; break;   // (a build holds the program: after it)
            case ShaderGate.Next.Start: StartShaders("high"); break;   // (the player waits for it)
            case ShaderGate.Next.Later: _gateLater = Gate.LaterSeconds; break;
            case ShaderGate.Next.Stop: ShaderRunHangs(); break;
            case ShaderGate.Next.Nothing:
                if (ShadersReady) StoreTheRest();
                break;
        }
        GateShow();
    }

    /// <summary>from the window's opening on: once a second, nothing to do while Play is open</summary>
    void WatchShaders()
    {
        if (_gateTimer != null) return;
        _gateTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _gateTimer.Tick += (_, _) => GateTick();
        Disposed += (_, _) => _gateTimer.Dispose();
        _gateTimer.Start();
        AskShadersIfNeeded();
    }

    void GateTick()
    {
        if (IsDisposed || !_built) return;
        if (_modsChanged && !Busy && !_hdrBusy && _gateAsk is not { IsCompleted: false })   // (an answer still on its way is from before the change)
        {
            _modsChanged = false;
            Gate.Built();
            AskShadersIfNeeded();
            return;
        }
        if (_gateLater > 0)
        {
            if (--_gateLater == 0) AskShadersIfNeeded();
            return;
        }
        if (_gateAsk is { IsCompleted: false }) return;
        if (Gate.Now == ShaderGate.Phase.Asking) { AskShadersIfNeeded(); return; }
        if (Gate.Now != ShaderGate.Phase.Preparing) return;
        var next = Gate.Look(_shaderProc != null, DateTime.UtcNow);   // (not ShadersRun: one that has ended is this launcher's own until ShadersEnded says so, else it is asked about, and run again, as another window's)
        if (next != ShaderGate.Next.Nothing) { GateDo(next); return; }
        GateShow();
        ShaderFailureSaid();   // (another window's run that hangs)
    }

    // the strip at the bottom (LauncherForm.Paint.cs PaintStatus): the bar, the percent and the time left
    void GateShow()
    {
        bool shut = !ShadersOpen && Gate.Now == ShaderGate.Phase.Preparing;
        _shaderUi = shut || ShadersRun || _shaderClearing;
        if (_shaderUi && !_shaderClearing)
        {
            _shaderFrac = Gate.Fraction;
            _shaderDetail = shut ? "PREPARING SHADERS  ·  Play opens when they are done" : "PREPARING SHADERS";
            var (left, args) = Gate.Left();
            _shaderEta = left == "" ? "" : UiLocale.Format(left, args);
        }
        Invalidate();
    }

    void StartShaders(string priority)
    {
        _shaderPrompt = false;
        if (ShadersRun) return;
        StopStoring();
        _shadersStopped = false;
        var proc = new Process { StartInfo = ShaderTool("--priority", priority), EnableRaisingEvents = true };
        // (its lines are for the console and the log; what is shown comes from prepared.json. Read, or the pipe would fill up)
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.Exited += (_, _) =>
        {
            int code;
            try { code = proc.ExitCode; } catch (InvalidOperationException) { code = 1; }
            try { BeginInvoke(() => { if (_shaderProc == proc) ShadersEnded(_shadersStopped ? ShaderGate.Stopped : code); }); } catch (InvalidOperationException) { }
        };
        try
        {
            _shaderProc = null;
            proc.Start();
            _shaderProc = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { ShadersEnded(null); }
    }

    void ShadersEnded(int? code)
    {
        _shaderProc = null;
        if (IsDisposed) return;
        GateDo(Gate.Ended(code, byUs: _shadersStopped));
        ShaderFailureSaid();
    }

    void ShaderFailureSaid()
    {
        if (Gate.Now != ShaderGate.Phase.Failed) return;
        Updater.Log(_repo, "the preparation of the shaders failed: " + Gate.Code + (Gate.Why == "" ? "" : ", " + Gate.Why));
        if (Visible && !ShadersOpen && !_waitingForGame) ShowShaderFailure();
    }

    /// <summary>its run stopped, for a build that needs build\ssbu.exe or for the launcher's end: it carries on later, no failure</summary>
    void StopShaderRun()
    {
        if (!ShadersRun) return;
        _shadersStopped = true;
        try { _shaderProc!.Kill(entireProcessTree: true); _shaderProc.WaitForExit(10000); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    /// <summary>its run made no progress for a long time (ShaderGate.Look): ended, and said as a failure. Not waited for: one
    /// that hangs inside the driver may not even go when it is ended</summary>
    void ShaderRunHangs()
    {
        var proc = _shaderProc;
        _shaderProc = null;
        _shadersStopped = false;
        Task.Run(() =>
        {
            try { proc?.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException) { }
        });
        ShadersEnded(ShaderGate.Hung);
    }

    void RetryShaders()
    {
        if (!Busy) GateDo(Gate.Retry());
    }

    void ShowShaderFailure()
    {
        if (Gate.Now != ShaderGate.Phase.Failed) return;
        string text = UiLocale.Text(Gate.Cause);
        if (Gate.Why != "") text += "\n\n" + Gate.Why;
        var again = new TaskDialogButton(UiLocale.Text("TRY AGAIN"));
        var anyway = new TaskDialogButton(UiLocale.Text("PLAY ANYWAY"));
        var close = new TaskDialogButton(UiLocale.Text("Close"));
        var page = new TaskDialogPage
        {
            Caption = "OpenSmash", Heading = UiLocale.Text("The shaders could not be prepared."), Icon = TaskDialogIcon.Warning,
            Buttons = { again }, DefaultButton = again, AllowCancel = true,
        };
        if (Gate.CanPlayAnyway)
        {
            page.Buttons.Add(anyway);
            text += "\n\n" + UiLocale.Text("PLAY ANYWAY: missing shaders are made on the loading screens, which take longer then.");
        }
        page.Buttons.Add(close);
        page.Text = text;
        var chosen = TaskDialog.ShowDialog(this, page);
        if (chosen == again) RetryShaders();
        else if (chosen == anyway && Gate.PlayAnyway()) Updater.Log(_repo, "PLAY ANYWAY chosen, shaders not all prepared: " + Gate.Code);
        GateShow();
    }

    /// <summary>asked once more before a start (a new driver, card or renderer since the last answer): false, and Play is shut again</summary>
    async Task<bool> ShadersLetPlay()
    {
        if (ShadersByHand || ShaderGate.Off) return true;
        bool mods = _modsChanged;   // (a preset has just switched some: asked for the new set)
        if (mods)
        {
            if (_gateAsk is { IsCompleted: false } old) await old;
            _modsChanged = false;
            Gate.Built();
        }
        if (Gate.Anyway) return true;
        if (!Gate.Open && Gate.Now != ShaderGate.Phase.Asking && !(mods && Gate.Now == ShaderGate.Phase.Failed)) return false;   // (Asking: the first answer is waited for, below)
        SetLoad("CHECKING THE SHADERS", -1);
        try { await AskShaders(); }
        finally { ClearLoad(); }
        return Gate.Open;
    }

    /// <summary>the game's environment for this start, with PLAY ANYWAY told: without it the game waits before its own menu</summary>
    Dictionary<string, string>? WithShaderWord(IReadOnlyDictionary<string, string>? env)
    {
        var all = env == null ? new Dictionary<string, string>() : new Dictionary<string, string>(env);
        if (Gate.ForTheGame() is { } told) { all[ShaderGate.AnywayVariable] = told.Anyway; all[ShaderGate.WhyVariable] = told.Why; }
        return all.Count == 0 ? null : all;
    }
}
