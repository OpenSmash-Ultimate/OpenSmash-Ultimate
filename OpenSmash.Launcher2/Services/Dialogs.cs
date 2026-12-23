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

    public Task<bool> ConfirmAsync(string title, string message, string confirm, bool danger = false)
    {
        Current?.Answer(false);   // (one question at a time: an earlier one is answered no)
        var dialog = new Dialog(this, UiText.T(title), UiText.T(message), UiText.T(confirm), danger);
        Current = dialog;
        return dialog.Result;
    }

    internal void Close(Dialog dialog)
    {
        if (ReferenceEquals(Current, dialog)) Current = null;
    }
}

internal sealed partial class Dialog(Dialogs owner, string title, string message, string confirmText, bool isDanger) : ObservableObject
{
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
