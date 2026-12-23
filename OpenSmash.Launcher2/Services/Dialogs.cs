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
    readonly TaskCompletionSource<bool> _result = new();

    public string Title { get; } = title;
    public string Message { get; } = message;
    public string ConfirmText { get; } = confirmText;
    public string CancelText { get; } = UiText.T("Cancel");
    public bool IsDanger { get; } = isDanger;
    public Task<bool> Result => _result.Task;

    [RelayCommand] void Confirm() => Answer(true);
    [RelayCommand] void Cancel() => Answer(false);

    internal void Answer(bool yes)
    {
        owner.Close(this);
        _result.TrySetResult(yes);
    }
}
