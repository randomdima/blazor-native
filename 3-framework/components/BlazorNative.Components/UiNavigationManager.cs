using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using BlazorNative.Dom;

namespace BlazorNative.Components;

/// <summary>
/// Blazor's <see cref="NavigationManager"/> in a native app (Hosting-Model-Plan.md §4), as Blazor WebAssembly's with its
/// script and the browser's session history: the URL is the app's own, on the fixed origin
/// (<see cref="BlazorNativeHost.Origin"/>), and navigating within the app's base changes it in place, after the
/// location-changing handlers (<c>NavigationLock</c>) agree. A URL outside the base leads nowhere natively: it is reported
/// once and nothing changes. Also the router's link interception, always on, and its scroll to a fragment (<c>:target</c>,
/// scrolled into view).
/// </summary>
/// <remarks>
/// <para>
/// The history is a list of entries, each a URL, its <see cref="NavigationManager.HistoryEntryState"/> and the document it
/// belongs to; back and forward (<see cref="Go"/>: the host's Alt+Left and Alt+Right, a mouse's back and forward buttons)
/// step through it as Blazor's script handles a browser's <c>popstate</c>: the handlers asked with
/// <c>IsNavigationIntercepted</c> false, then <see cref="NavigationManager.LocationChanged"/> raised with it true.
/// </para>
/// <para>
/// As WebAssembly's, <see cref="NavigationManager.NavigateTo(string, NavigationOptions)"/> asks the handlers first, with
/// the URL as given, and changes the location later, never inside the call: <see cref="NavigationManager.LocationChanged"/>
/// is raised from the dispatcher's queue, after the caller returned. A followed link changes it at once, after the click's
/// handlers; one to a fragment of the page adds an entry and targets the element, raising nothing. A forced load
/// (<c>forceLoad</c>) and <see cref="Refresh"/> load the app again (<see cref="BlazorNativeHost"/>: its root components
/// rendered anew in a new scope), as a browser loads the page again; an entry of another load is loaded again when back
/// or forward reaches it. Read against aspnetcore's <c>NavigationManager.ts</c> and <c>WebAssemblyNavigationManager.cs</c>
/// (Engineering-Notes.md, Blazor's SDKs).
/// </para>
/// </remarks>
public sealed class UiNavigationManager : NavigationManager, INavigationInterception, IScrollToLocationHash
{
    private readonly HashSet<string> _reported = new HashSet<string>();
    private readonly List<Entry> _history = new List<Entry>();
    private int _current, _document;
    private DomRenderer _renderer;

    /// <summary>
    /// A history entry: its URL as the browser's address bar has it, its state, the load of the app it belongs to, and the
    /// document's scroll position (CSS px) when it was left.
    /// </summary>
    private sealed record Entry(string Uri, string State, int Document)
    {
        public (float X, float Y) Scroll { get; set; }
    }

    /// <param name="baseUri">The app's base, ending in '/'.</param>
    /// <param name="uri">Where it starts, within the base.</param>
    public UiNavigationManager(string baseUri, string uri)
    {
        Initialize(baseUri, uri);
        _history.Add(new Entry(Uri, null, 0));
    }

    internal void Attach(DomRenderer renderer) => _renderer = renderer;

    /// <summary>
    /// The app is to be loaded again at a URL with a state (a forced load, a refresh, an entry of another document): the
    /// host renders its root components anew (<see cref="BlazorNativeHost"/>). Unset, a load navigates in place.
    /// </summary>
    internal Action<string, string> Loading { get; set; }

    /// <summary>
    /// Whether <see cref="Refresh"/> without <c>forceReload</c> stays in place, as blazor.web.js's enhanced refresh keeps a
    /// Web App's interactive components; else it loads the app again, as blazor.webassembly.js's does.
    /// </summary>
    internal bool RefreshesInPlace { get; set; }

    /// <summary>The history's URLs, oldest first, and which is current: for the host, never components.</summary>
    public IReadOnlyList<string> History => [.. _history.Select(entry => entry.Uri)];

    public int HistoryIndex => _current;

    /// <summary>Whether there is an entry <paramref name="steps"/> away: back (negative) or forward (positive).</summary>
    public bool CanGo(int steps) => steps != 0 && _current + steps >= 0 && _current + steps < _history.Count;

    /// <summary>
    /// Back (negative) or forward (positive) through the history, as a browser's buttons: for the host's keys and buttons,
    /// never components (Blazor has no such API; its apps call the browser's). The handlers are asked from the dispatcher's
    /// queue; nothing at the history's end.
    /// </summary>
    public void Go(int steps)
    {
        if (CanGo(steps))
            Later(() => GoAsync(steps));
    }

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        ArgumentNullException.ThrowIfNull(uri);
        Later(() => NavigateToAsync(uri, options));
    }

    /// <summary>As WebAssembly's, no handler is asked: the app is loaded again, or for a Web App stays in place (<see cref="RefreshesInPlace"/>).</summary>
    public override void Refresh(bool forceReload = false)
        => Later(() =>
        {
            if (!forceReload && RefreshesInPlace)
                Commit(Current.Uri, Current.State, replace: true, intercepted: false);
            else
                Reload();
            return Task.CompletedTask;
        });

    /// <summary>The app loaded again at the current entry (a refresh, the error UI's Reload), which keeps its state.</summary>
    internal void Reload()
    {
        _history[_current] = Current with { Document = ++_document };
        Load(Current);
    }

    private Entry Current => _history[_current];

    /// <summary>
    /// The current entry's URL, as a browser's address bar has it: <see cref="NavigationManager.Uri"/> but after a link to a
    /// fragment of the page, which Blazor's own location does not follow.
    /// </summary>
    public string Address => Current.Uri;

    /// <summary>WebAssembly's order: the handlers for every navigation by code, told the URL as the caller gave it, then the browser's part.</summary>
    private async Task NavigateToAsync(string uri, NavigationOptions options)
    {
        if (!await AskAsync(uri, options.HistoryEntryState, intercepted: false))
            return;
        string absoluteUri = ToAbsoluteUri(uri).AbsoluteUri;
        if (!IsWithinBase(absoluteUri))
        {
            ReportUnopened(absoluteUri);
            return;
        }
        if (options.ForceLoad)
        {
            // As the browser's location.href: no state; the URL it is at already is loaded again in its entry.
            var entry = new Entry(absoluteUri, null, ++_document);
            if (options.ReplaceHistoryEntry || absoluteUri == Current.Uri)
                _history[_current] = entry;
            else
                Push(entry);
            Load(entry);
            return;
        }
        Commit(absoluteUri, options.HistoryEntryState, options.ReplaceHistoryEntry, intercepted: false);
    }

    /// <summary>
    /// A link within the base followed (<see cref="BlazorNativeHost"/>): one to a fragment of the page adds an entry and
    /// targets its element; another asks the handlers, then navigates, at once.
    /// </summary>
    internal void Follow(string absoluteUri)
    {
        if (IsSamePageWithHash(absoluteUri))
        {
            Commit(absoluteUri, null, replace: false, intercepted: true);
            return;
        }
        if (_renderer == null)
        {
            _ = FollowAsync(absoluteUri);
            return;
        }
        Interlocked.Increment(ref _navigating);
        using (_renderer.UiDispatcher.Enter())
            _ = Settle(() => FollowAsync(absoluteUri));
    }

    private async Task FollowAsync(string absoluteUri)
    {
        if (await AskAsync(absoluteUri, null, intercepted: true))
            Commit(absoluteUri, null, replace: false, intercepted: true);
    }

    /// <summary>
    /// The browser's part of an internal navigation, as Blazor's script does it: a fragment of the page the address shows
    /// adds or replaces an entry and targets its element, without <see cref="NavigationManager.LocationChanged"/> (Blazor's
    /// own <see cref="NavigationManager.Uri"/> stays); any other URL adds or replaces an entry, then the location changes,
    /// and the document scrolls to its top after the next batch when the path changed (<c>resetScrollAfterNextBatch</c>).
    /// </summary>
    private void Commit(string absoluteUri, string state, bool replace, bool intercepted)
    {
        bool samePage = IsSamePageWithHash(absoluteUri);
        bool samePath = IsSamePath(absoluteUri, Current.Uri);
        var entry = new Entry(absoluteUri, state, Current.Document);
        if (replace)
            _history[_current] = entry;
        else
            Push(entry);
        if (samePage)
        {
            ScrollToHash(absoluteUri);
            return;
        }
        if (!samePath)
            _renderer?.AfterNextBatch(() => ScrollDocument((0, 0), layout: false));
        SetLocation(absoluteUri, state, intercepted);
    }

    /// <summary>Whether two URLs differ at most in their query and fragment: Blazor's test before it resets the scroll.</summary>
    private static bool IsSamePath(string a, string b)
        => System.Uri.TryCreate(a, UriKind.Absolute, out System.Uri x) && System.Uri.TryCreate(b, UriKind.Absolute, out System.Uri y)
           && string.Equals(x.GetLeftPart(UriPartial.Path), y.GetLeftPart(UriPartial.Path), StringComparison.Ordinal);

    private void Push(Entry entry)
    {
        SaveScroll();
        _history.RemoveRange(_current + 1, _history.Count - _current - 1);
        _history.Add(entry);
        _current++;
    }

    /// <summary>The document's scroll position kept in the entry being left, as a browser keeps it for its traversal.</summary>
    private void SaveScroll()
    {
        if (_renderer?.Interaction?.View is { Document.DocumentElement: { } root } view)
        {
            (int x, int y) = view.Scroll.Offset(root);
            Current.Scroll = (x / view.DeviceScale, y / view.DeviceScale);
        }
    }

    /// <summary>
    /// The document scrolled to <paramref name="position"/> (CSS px), clamped; after a layout brought up to date when
    /// <paramref name="layout"/>, so a position restored is clamped by the content just rendered, not the last frame's.
    /// </summary>
    private void ScrollDocument((float X, float Y) position, bool layout)
    {
        if (_renderer?.Interaction?.View is not { Document.DocumentElement: { } root } view)
            return;
        if (layout)
            view.EnsureLayout();
        view.Scroll.ScrollTo(root, (int)MathF.Round(position.X * view.DeviceScale), (int)MathF.Round(position.Y * view.DeviceScale));
    }

    /// <summary>
    /// A browser's <c>popstate</c>, as Blazor's script handles it: the handlers asked, then the location changes; another
    /// document's entry loads the app again, at its top. Within a load the entry's scroll position comes back once the
    /// location change rendered, as Chromium's <c>history.scrollRestoration</c> <c>auto</c> restores it after Blazor's first
    /// batch: a page whose first batch is shorter (still loading) stays clamped, a fragment's element is not scrolled to.
    /// </summary>
    private async Task GoAsync(int steps)
    {
        if (!CanGo(steps))
            return;
        int target = _current + steps;
        Entry entry = _history[target];
        if (entry.Document != Current.Document)
        {
            SaveScroll();
            _current = target;
            Load(entry);
            return;
        }
        if (!await AskAsync(entry.Uri, entry.State, intercepted: false) || target >= _history.Count || _history[target] != entry)
            return;
        SaveScroll();
        _current = target;
        SetLocation(entry.Uri, entry.State, intercepted: true);         // Blazor's popstate handler says intercepted, though it asked the handlers not
        if (entry.Uri.Contains('#'))
            ScrollToHash(entry.Uri);
        _renderer?.AfterBatch(() => ScrollDocument(entry.Scroll, layout: true));
    }

    private void SetLocation(string absoluteUri, string state, bool intercepted)
    {
        Uri = absoluteUri;
        HistoryEntryState = state;
        NotifyLocationChanged(intercepted);
    }

    /// <summary>The location the app was loaded again at, set before its root components render: no event, as a fresh page's.</summary>
    internal void Restart(string absoluteUri, string state)
    {
        Uri = absoluteUri;
        HistoryEntryState = state;
    }

    private void Load(Entry entry)
    {
        if (Loading != null)
            Loading(entry.Uri, entry.State);
        else
            SetLocation(entry.Uri, entry.State, intercepted: false);
    }

    /// <summary>Blazor's <c>isSamePageWithHash</c>: <paramref name="absoluteUri"/> has a fragment and is otherwise the page the address shows.</summary>
    private bool IsSamePageWithHash(string absoluteUri)
    {
        int hash = absoluteUri.IndexOf('#');
        if (hash < 0)
            return false;
        string page = Current.Uri;
        int pageHash = page.IndexOf('#');
        return string.Equals(pageHash >= 0 ? page[..pageHash] : page, absoluteUri[..hash], StringComparison.Ordinal);
    }

    private void ScrollToHash(string absoluteUri) => ((IScrollToLocationHash)this).RefreshScrollPositionForHash(absoluteUri);

    private async Task<bool> AskAsync(string absoluteUri, string state, bool intercepted)
    {
        try
        {
            return await NotifyLocationChangingAsync(absoluteUri, state, intercepted);
        }
        catch (Exception e)
        {
            Report(e);
            return false;
        }
    }

    /// <summary>
    /// Runs <paramref name="navigation"/> from the dispatcher's queue, after the caller returned (as WebAssembly's script
    /// answers .NET's call later); at once before the renderer exists.
    /// </summary>
    private void Later(Func<Task> navigation)
    {
        if (_renderer == null)
        {
            _ = navigation();
            return;
        }
        Interlocked.Increment(ref _navigating);
        _renderer.UiDispatcher.Post(() => _ = Settle(navigation));
    }

    private int _navigating;

    /// <summary>
    /// Whether a navigation is under way: posted and not yet done, its handlers perhaps awaiting (a <c>NavigationLock</c>'s).
    /// For the host, never components (the web mirror holds a viewer's answer until it settles, Web-Mirror-Plan.md WM4).
    /// </summary>
    public bool Navigating => Volatile.Read(ref _navigating) > 0;

    private async Task Settle(Func<Task> navigation)
    {
        try
        {
            await navigation();
        }
        finally
        {
            Interlocked.Decrement(ref _navigating);
        }
    }

    /// <summary>Whether <paramref name="absoluteUri"/> is within the app's base: a route of the app, not a place elsewhere.</summary>
    public bool IsWithinBase(string absoluteUri)
        => absoluteUri.StartsWith(BaseUri, StringComparison.OrdinalIgnoreCase)
           || (absoluteUri.Length == BaseUri.Length - 1 && BaseUri.StartsWith(absoluteUri, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A link or navigation leaving the app's base, or for another window: nothing natively (Hosting-Model-Plan.md §7: the
    /// platform seam has no opener); reported once per URL, with <paramref name="why"/>.
    /// </summary>
    internal void ReportUnopened(string uri, string why = null)
    {
        if (_reported.Add(uri))
            Console.WriteLine($"razor: {uri} {why ?? $"is outside the app ({BaseUri})"}: it does not open here (reported once)");
    }

    /// <summary>
    /// Nothing: in a browser it has Blazor's script hold the history's own navigations for the location-changing handlers;
    /// here every navigation, back and forward included, asks them. The base refuses navigation locks.
    /// </summary>
    protected override void SetNavigationLockState(bool value)
    {
    }

    protected override void HandleLocationChangingHandlerException(Exception ex, LocationChangingContext context) => Report(ex);

    private void Report(Exception e)
    {
        if (_renderer?.Dispatcher is UiDispatcher dispatcher)
            dispatcher.Report(e);
        else
            Console.WriteLine($"razor: {e}");
    }

    /// <summary>Interception is always on: every link within the base navigates in place (<see cref="BlazorNativeHost"/>).</summary>
    Task INavigationInterception.EnableNavigationInterceptionAsync() => Task.CompletedTask;

    /// <summary>
    /// The fragment's element becomes <c>:target</c> and is scrolled into view, as Blazor's <c>scrollToElement</c> does each
    /// time (its target unchanged too), against the layout of what was just rendered; nothing without one.
    /// </summary>
    Task IScrollToLocationHash.RefreshScrollPositionForHash(string locationAbsolute)
    {
        int hash = locationAbsolute.IndexOf('#');
        if (hash >= 0 && hash < locationAbsolute.Length - 1 && _renderer?.Interaction is { } interaction)
            _renderer.AfterBatch(() =>
            {
                interaction.View.EnsureLayout();
                interaction.SetTarget(System.Uri.UnescapeDataString(locationAbsolute[(hash + 1)..]));
                if (interaction.Target is { } target)
                    interaction.ScrollIntoView(target, start: true);
            });
        return Task.CompletedTask;
    }
}
