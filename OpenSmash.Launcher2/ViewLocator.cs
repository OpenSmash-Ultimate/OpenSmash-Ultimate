using Avalonia.Controls;
using Avalonia.Controls.Templates;
using OpenSmash.Launcher2.ViewModels;

namespace OpenSmash.Launcher2;

/// <summary>
/// The view for a page, found by name: OpenSmash.Launcher2.ViewModels.FooViewModel shows as OpenSmash.Launcher2.Views.FooView
/// (App.axaml uses this as its data template). A page's view is made once and kept, so it comes back as it was left
/// (scrolled, the same tab) when the page is chosen again.
/// </summary>
internal sealed class ViewLocator : IDataTemplate
{
    readonly Dictionary<PageViewModel, Control> _made = new();

    public bool Match(object? data) => data is PageViewModel;

    public Control? Build(object? data)
    {
        if (data is not PageViewModel page) return null;
        if (_made.TryGetValue(page, out var made)) return made;
        string name = page.GetType().FullName!.Replace(".ViewModels.", ".Views.").Replace("ViewModel", "View");
        var view = Type.GetType(name) is { } type && Activator.CreateInstance(type) is Control control
            ? control
            : new TextBlock { Text = "No view for " + page.GetType().Name + ": add " + name };
        return _made[page] = view;
    }
}
