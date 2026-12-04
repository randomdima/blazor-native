namespace BlazorNative.App;

/// <summary>
/// What a native app runs beside its page because its startup or environment asked for it, not its components: the web
/// mirror (Web-Mirror-Plan.md WM1). A host attaches each once its page exists, on the UI thread, and disposes it with the
/// app; <c>BlazorNativeHost</c> takes them from the app's services.
/// </summary>
public interface IUiPageCompanion : IDisposable
{
    /// <summary>Called once, on the UI thread, before the page's first frame.</summary>
    void Attach(UiAppPage app);
}

/// <summary>A native app's page as a <see cref="IUiPageCompanion"/> sees it.</summary>
public sealed class UiAppPage(string name, UiPage page, StaticWebAssets assets, Func<string> location)
{
    /// <summary>The app's name in its messages.</summary>
    public string Name { get; } = name;

    public UiPage Page { get; } = page;

    /// <summary>The app's files by URL; its <see cref="StaticWebAssets.BaseAddress"/> is the app's base.</summary>
    public StaticWebAssets Assets { get; } = assets;

    /// <summary>The app's address now, as a browser's address bar shows it (its history entry's URL, after a link to a fragment too), read on the UI thread.</summary>
    public Func<string> Location { get; } = location;

    /// <summary>The host page's markup and its absolute URL, for an app mounted into one; null for an app that renders the whole document.</summary>
    public string HostPage { get; init; }
    public string HostPageUrl { get; init; }

    /// <summary>
    /// Has the app write its elements' event attributes into the document from now on (a listener's <c>on…</c>,
    /// <c>:preventDefault</c>, <c>:stopPropagation</c>), as a mirrored view's does, for a companion whose viewers send only
    /// what the document listens to; null for an app that has none.
    /// </summary>
    public Action MarkEvents { get; init; }

    /// <summary>A viewer's history step or address, an absolute URL: the app goes there, on the UI thread; null for an app that cannot.</summary>
    public Action<string> Navigate { get; init; }

    /// <summary>The other apps' views the page shows in its frames (Mirror-Plan.md N6), on the UI thread; null for a page that shows none.</summary>
    public BlazorNative.Mirror.MirrorViews Views { get; init; }

    /// <summary>The entry of the app's history <see cref="Location"/> is at, from 0, read on the UI thread; null for an app that does not say.</summary>
    public Func<int> HistoryIndex { get; init; }

    /// <summary>Whether a navigation is under way (its handlers awaiting), read on the UI thread; null for an app whose navigations are never pending.</summary>
    public Func<bool> Navigating { get; init; }
}
