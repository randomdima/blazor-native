using BlazorNative;
using BlazorNative.Components;

namespace Shell;

/// <summary>
/// <see cref="IAppViews"/> natively: the host's views (<see cref="BlazorNativeViews"/>), every app opened as the page starts,
/// and the shortcuts as a key filter on the page's interaction, which sees keys before any view's elements (Mirror-Plan.md N2).
/// </summary>
public sealed class NativeAppViews : IAppViews, IDisposable
{
    private readonly BlazorNativeViews _views;
    private Interaction _interaction;
    private readonly UiKeyFilter _filter;
    private readonly string[] _apps;

    public NativeAppViews(BlazorNativeViews views, UiWindow window)
    {
        _views = views;
        _apps = [.. views.Apps];
        _views.Changed += OnChanged;
        _filter = Filter;
        // A page rendered as a whole document is made after its first render, which makes this: filter from its first frame.
        if (window.Page != null)
            Listen(window);
        else
            window.RequestAnimationFrame(_ => Listen(window));
        foreach (string app in _apps)
            _views.Open(app);
    }

    private void Listen(UiWindow window)
    {
        _interaction = window.Page.Interaction;
        _interaction.AddKeyFilter(_filter);
    }

    public IReadOnlyList<string> Apps => _apps;

    public event Action Changed;

    public event Action<ShellShortcut> Shortcut;

    public bool IsOpen(string name) => _views[name] != null;

    public void Open(string name) => _views.Open(name);

    public void Close(string name) => _views[name]?.Close();

    public string TitleOf(string name) => _views[name]?.Title;

    public string IconOf(string name) => _views[name]?.Icon;

    private void OnChanged(UiView view) => Changed?.Invoke();

    private bool Filter(UiKey key, UiModifiers modifiers, int text, bool down)
    {
        ShellShortcut? shortcut = (key, modifiers) switch
        {
            (UiKey.Tab, UiModifiers.Control) => ShellShortcut.NextTab,
            (UiKey.Tab, UiModifiers.Control | UiModifiers.Shift) => ShellShortcut.PreviousTab,
            (UiKey.Other, UiModifiers.Control) when text is 'w' or 'W' => ShellShortcut.CloseTab,
            _ => null,
        };
        if (shortcut is not { } taken)
            return false;
        if (down)
            Shortcut?.Invoke(taken);
        return true;
    }

    public void Dispose()
    {
        _views.Changed -= OnChanged;
        _interaction?.RemoveKeyFilter(_filter);
    }
}
