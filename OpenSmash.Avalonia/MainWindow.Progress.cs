// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Avalonia.Input.Platform;
using Avalonia.Threading;
using OpenSmash.Core;

namespace OpenSmash;

public sealed partial class MainWindow
{
    readonly object _progressGate = new();
    readonly Dictionary<int, Action> _jobCancels = new();
    int? _activeUpdateJobId, _activeShaderJobId;
    bool _shaderCancelledByUser, _buildCancelledByUser, _userStoppedBuild;
    int _progressDirty;

    void InitializeProgress()
    {
        Surface.ProgressJobs.Changed += OnProgressJobsChanged;
        Surface.CancelTrackedJobRequested += CancelTrackedJob;
        Surface.CopyTextRequested = CopyProgressLogAsync;
    }

    void DisposeProgress()
    {
        Surface.ProgressJobs.Changed -= OnProgressJobsChanged;
        Surface.CancelTrackedJobRequested -= CancelTrackedJob;
        if (Surface.CopyTextRequested == CopyProgressLogAsync) Surface.CopyTextRequested = null;
        lock (_progressGate) _jobCancels.Clear();
    }

    async Task<bool> CopyProgressLogAsync(string text)
    {
        try
        {
            if (Clipboard is not { } clipboard) return false;
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception error)
        {
            if (_project is { } p) Updater.Log(p.Root, "progress log copy failed: " + error.Message);
            return false;
        }
    }

    void OnProgressJobsChanged()
    {
        if (_closed || Interlocked.Exchange(ref _progressDirty, 1) != 0) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _progressDirty, 0);
                if (!_closed) Surface.InvalidateVisual();
            }, DispatcherPriority.Background);
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _progressDirty, 0);
        }
    }

    int BeginTrackedJob(string kind, string name, string? logPath = null, Action? cancel = null, string step = "", float fraction = -1, int? resumeId = null)
    {
        int id = Surface.ProgressJobs.ResumeOrBegin(resumeId, kind, name, "", logPath, cancel != null);
        if (!string.IsNullOrEmpty(step) || fraction >= 0)
            Surface.ProgressJobs.Step(id, step.Length > 0 ? step : null, fraction >= 0 ? fraction : null);
        if (cancel != null) lock (_progressGate) _jobCancels[id] = cancel;
        return id;
    }

    void ProgressStep(int? id, string? step = null, float? fraction = null, string? eta = null, bool? canCancel = null)
    {
        if (id is int jobId) Surface.ProgressJobs.Step(jobId, step, fraction, eta, canCancel);
    }

    void ProgressLogPath(int? id, string? logPath)
    {
        if (id is int jobId && !string.IsNullOrEmpty(logPath)) Surface.ProgressJobs.SetLogPath(jobId, logPath);
    }

    void ProgressLine(int? id, string line)
    {
        if (id is int jobId) Surface.ProgressJobs.Line(jobId, line);
    }

    void ProgressRestart(int? id, string reason)
    {
        if (id is int jobId) Surface.ProgressJobs.NoteRestart(jobId, reason);
    }

    void EndTrackedJob(int? id, ProgressStatus status, string error = "", bool recordUnseen = true)
    {
        if (id is not int jobId) return;
        lock (_progressGate) _jobCancels.Remove(jobId);
        Surface.ProgressJobs.Finish(jobId, status, error, recordUnseen);
    }

    void CancelTrackedJob(int id)
    {
        Action? cancel;
        lock (_progressGate) _jobCancels.TryGetValue(id, out cancel);
        if (cancel == null) return;
        Surface.ProgressJobs.MarkCancelling(id);
        cancel();
    }

    void StopBuildFromProgress()
    {
        if (_buildStop is not { } stop || _buildCancelledByUser) return;
        _buildCancelledByUser = true;
        Surface.SetOperationLabel("Stopping");
        _ = stop.CancelAsync();
    }

    void StopShadersFromProgress()
    {
        if (_shaderCancel is not { } cancel || _shaderCancelledByUser) return;
        _shaderCancelledByUser = true;
        _ = cancel.CancelAsync();
    }
}
