namespace Shell;

/// <summary>
/// What the shell's page needs that HTML and Blazor do not give it (Hosting-Model-Plan.md §2): the apps it can show, its
/// views' titles and icons, closing them, and its own shortcuts, taken before a view sees the keys. The page shows a view
/// with an <c>iframe</c> whose <c>src</c> is <c>/apps/{name}/</c>.
/// </summary>
/// <remarks>Implemented at native startup (<see cref="NativeAppViews"/>); a web host would implement it in JS over same-origin frames (not written).</remarks>
public interface IAppViews
{
    /// <summary>The apps the shell can show, by name.</summary>
    IReadOnlyList<string> Apps { get; }

    /// <summary>Whether the app's view is open: its app runs.</summary>
    bool IsOpen(string name);

    /// <summary>Opens the app's view: its app starts.</summary>
    void Open(string name);

    /// <summary>Closes the app's view: its app is told, and ends.</summary>
    void Close(string name);

    /// <summary>The view's title, its app's; null until it has one.</summary>
    string TitleOf(string name);

    /// <summary>The URL of the view's icon, its app's, as a path on the page's origin where it is one; null for none.</summary>
    string IconOf(string name);

    /// <summary>A view opened, closed by its app, or changed its title or icon.</summary>
    event Action Changed;

    /// <summary>One of the shell's shortcuts was pressed, wherever the focus was.</summary>
    event Action<ShellShortcut> Shortcut;
}

public enum ShellShortcut
{
    /// <summary>Ctrl+Tab.</summary>
    NextTab,

    /// <summary>Ctrl+Shift+Tab.</summary>
    PreviousTab,

    /// <summary>Ctrl+W.</summary>
    CloseTab,
}
