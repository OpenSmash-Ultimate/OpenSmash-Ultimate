using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// A question over the whole window ("Delete the shaders?"), answered before anything else can be clicked:
/// <code>
///   if (await Dialogs.Instance.ConfirmAsync("Delete the shaders?", "The next Play makes them again.", "Delete", danger: true)) ...
/// </code>
/// MainWindow.axaml draws Current; Escape or Cancel answers false.
/// </summary>
internal sealed partial class Dialogs : ObservableObject
{
    public static Dialogs Instance { get; } = new();

    [ObservableProperty] private Dialog? _current;

    public Task<bool> ConfirmAsync(string title, string message, string confirm, bool danger = false) =>
        Ask(title, message, confirm, danger, null, false).Result;

    /// <summary>Something to read, with one button (OK).</summary>
    public async Task TellAsync(string title, string message)
    {
        var dialog = Ask(title, message, "OK", false, null, false);
        dialog.HasCancel = false;
        await dialog.Result;
    }

    /// <summary>A question with two ways forward and Cancel: 1 the first (confirm), 2 the second (other), 0 cancelled.</summary>
    public async Task<int> ChooseAsync(string title, string message, string confirm, string other) =>
        (await ChooseWithCheckAsync(title, message, confirm, other)).Choice;

    public async Task<(int Choice, bool Checked)> ChooseWithCheckAsync(string title, string message, string confirm, string other,
        string? check = null)
    {
        var dialog = Ask(title, message, confirm, false, check, false);
        dialog.OtherText = UiText.T(other);
        int choice = await dialog.Choice;
        return (choice, dialog.IsChecked);
    }

    /// <summary>A question with a box to tick ("Keep my saves"): whether it was confirmed, and whether the box was ticked.</summary>
    public async Task<(bool Yes, bool Checked)> ConfirmWithCheckAsync(string title, string message, string confirm, string check,
        bool isChecked, bool danger = false)
    {
        var dialog = Ask(title, message, confirm, danger, check, isChecked);
        bool yes = await dialog.Result;
        return (yes, dialog.IsChecked);
    }

    Dialog Ask(string title, string message, string confirm, bool danger, string? check, bool isChecked)
    {
        Current?.Answer(false);   // (one question at a time: an earlier one is answered no)
        var dialog = new Dialog(this, UiText.T(title), message, UiText.T(confirm), danger,
            check == null ? "" : UiText.T(check), isChecked);
        Current = dialog;
        return dialog;
    }

    internal void Close(Dialog dialog)
    {
        if (ReferenceEquals(Current, dialog)) Current = null;
    }
}

internal sealed partial class Dialog(Dialogs owner, string title, string message, string confirmText, bool isDanger,
    string checkText = "", bool isChecked = false) : ObservableObject
{
    public string CheckText { get; } = checkText;
    public bool HasCheck => CheckText.Length > 0;
    [ObservableProperty] private bool _isChecked = isChecked;
    readonly TaskCompletionSource<int> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Title { get; } = title;
    public string Message { get; } = message;
    public string ConfirmText { get; } = confirmText;
    public string CancelText { get; } = UiText.T("Cancel");
    public bool IsDanger { get; } = isDanger;
    public Task<bool> Result => Confirmed();
    async Task<bool> Confirmed() => await _result.Task.ConfigureAwait(false) == 1;
    /// <summary>1 confirmed, 2 the other button, 0 cancelled.</summary>
    public Task<int> Choice => _result.Task;

    /// <summary>A second way forward beside the confirm button ("Play anyway"); "" for none.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOther))] private string _otherText = "";
    public bool HasOther => OtherText.Length > 0;
    /// <summary>A message with one button has no Cancel (Escape still closes it).</summary>
    [ObservableProperty] private bool _hasCancel = true;

    [RelayCommand] void Confirm() => Answer(1);
    [RelayCommand] void Other() => Answer(2);
    [RelayCommand] void Cancel() => Answer(0);

    internal void Answer(bool yes) => Answer(yes ? 1 : 0);

    void Answer(int choice)
    {
        owner.Close(this);
        _result.TrySetResult(choice);
    }
}
