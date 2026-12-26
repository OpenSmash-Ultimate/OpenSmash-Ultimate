using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Work that goes on in the background (an SSBU Arena repair, later shader preparation, mod downloads, updates), shown as a
/// card at the bottom right of the window whichever page is open. Start one, report on it, end it:
/// <code>
///   var job = Jobs.Instance.Start("Check and repair", cancel: () => handoff.Cancel());
///   job.Report("Checking files", 42);      // (percent null: no bar, only that it runs)
///   job.Finish("Done");                     // or job.Fail("why")
/// </code>
/// A finished job's card goes away by itself after a few seconds; a failed one stays until it is closed.
/// </summary>
internal sealed class Jobs
{
    public static Jobs Instance { get; } = new();

    public ObservableCollection<Job> All { get; } = new();

    public Job Start(string title, Action? cancel = null)
    {
        var job = new Job(this, title, cancel);
        All.Add(job);
        AppLog.Write("job: " + title + ": started");
        return job;
    }

    internal void Remove(Job job) => All.Remove(job);
}

internal sealed partial class Job : ObservableObject
{
    readonly Jobs _owner;
    readonly Action? _cancel;

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private bool _isRunning = true;
    [ObservableProperty] private bool _hasFailed;

    public bool CanCancel => _cancel != null && IsRunning;
    public string StopText => UiText.T("Stop");
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanCancel));

    internal Job(Jobs owner, string title, Action? cancel)
    {
        _owner = owner;
        _title = title;
        _cancel = cancel;
    }

    /// <summary>What it is doing now; percent 0-100, or null when it cannot say how far it is.</summary>
    public void Report(string detail, double? percent = null) => OnUi(() =>
    {
        Detail = detail;
        IsIndeterminate = percent == null;
        if (percent is double p) Percent = Math.Clamp(p, 0, 100);
    });

    public void Finish(string detail = "Done") => OnUi(() =>
    {
        AppLog.Write("job: " + Title + ": " + detail);
        Detail = detail;
        IsRunning = false;
        IsIndeterminate = false;
        Percent = 100;
        DispatcherTimer.RunOnce(() => _owner.Remove(this), TimeSpan.FromSeconds(4));
    });

    public void Fail(string why) => OnUi(() =>
    {
        AppLog.Write("job: " + Title + ": failed: " + why);
        Detail = why;
        IsRunning = false;
        HasFailed = true;
    });

    [RelayCommand]
    void Cancel()
    {
        if (!CanCancel) return;
        Detail = "Stopping…";
        _cancel!();
    }

    [RelayCommand]
    void Dismiss() => _owner.Remove(this);

    static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
