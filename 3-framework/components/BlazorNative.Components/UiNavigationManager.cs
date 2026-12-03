using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using BlazorNative.Dom;

namespace BlazorNative.Components;

/// <summary>
/// Blazor's <see cref="NavigationManager"/> in a native app (Hosting-Model-Plan.md §4), as Hybrid has its own: the URL is the
/// app's own, on the fixed origin (<see cref="BlazorNativeHost.Origin"/>), and navigating within the app's base changes it in
/// place, with the location-changing handlers (<c>NavigationLock</c>) asked first. A URL outside the base leads nowhere
/// natively: it is reported once and nothing changes. Also the router's link interception, always on, and its scroll to a
/// fragment (<c>:target</c>, scrolled into view).
/// </summary>
/// <remarks>
/// A forced load (<c>forceLoad</c>, <see cref="Refresh"/>) navigates in place too: there is no page to load again. Back and
/// forward are not kept yet.
/// </remarks>
public sealed class UiNavigationManager : NavigationManager, INavigationInterception, IScrollToLocationHash
{
    private readonly HashSet<string> _reported = new HashSet<string>();
    private DomRenderer _renderer;

    /// <param name="baseUri">The app's base, ending in '/'.</param>
    /// <param name="uri">Where it starts, within the base.</param>
    public UiNavigationManager(string baseUri, string uri) => Initialize(baseUri, uri);

    internal void Attach(DomRenderer renderer) => _renderer = renderer;

    protected override void NavigateToCore(string uri, NavigationOptions options) => Navigate(ToAbsoluteUri(uri).AbsoluteUri, options.HistoryEntryState, intercepted: false);

    public override void Refresh(bool forceReload = false) => Navigate(Uri, HistoryEntryState, intercepted: false);

    /// <summary>
    /// <see cref="NavigateAsync"/> started under the renderer's dispatcher, so what the new page awaits as it initialises
    /// continues on the UI thread whoever navigated.
    /// </summary>
    internal void Navigate(string absoluteUri, string state, bool intercepted)
    {
        if (_renderer == null)
        {
            _ = NavigateAsync(absoluteUri, state, intercepted);
            return;
        }
        using (_renderer.UiDispatcher.Enter())
            _ = NavigateAsync(absoluteUri, state, intercepted);
    }

    /// <summary>Whether <paramref name="absoluteUri"/> is within the app's base: a route of the app, not a place elsewhere.</summary>
    public bool IsWithinBase(string absoluteUri)
        => absoluteUri.StartsWith(BaseUri, StringComparison.OrdinalIgnoreCase)
           || (absoluteUri.Length == BaseUri.Length - 1 && BaseUri.StartsWith(absoluteUri, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Goes to <paramref name="absoluteUri"/> as Blazor's script does: the location-changing handlers are asked, and unless
    /// one cancels the URL changes and <see cref="NavigationManager.LocationChanged"/> is raised; synchronously when no
    /// handler waits. <paramref name="intercepted"/>: a link was followed.
    /// </summary>
    internal async Task NavigateAsync(string absoluteUri, string state, bool intercepted)
    {
        if (!IsWithinBase(absoluteUri))
        {
            ReportUnopened(absoluteUri);
            return;
        }
        try
        {
            if (!await NotifyLocationChangingAsync(absoluteUri, state, intercepted))
                return;
        }
        catch (Exception e)
        {
            Report(e);
            return;
        }
        Uri = absoluteUri;
        HistoryEntryState = state;
        NotifyLocationChanged(intercepted);
    }

    /// <summary>
    /// A link or navigation leaving the app's base, or for another window: nothing natively (Hosting-Model-Plan.md §7: no
    /// opener yet); reported once per URL, with <paramref name="why"/>.
    /// </summary>
    internal void ReportUnopened(string uri, string why = null)
    {
        if (_reported.Add(uri))
            Console.WriteLine($"razor: {uri} {why ?? $"is outside the app ({BaseUri})"}: it does not open here (reported once)");
    }

    /// <summary>
    /// Nothing: in a browser it has Blazor's script hold the history's own navigations for the location-changing handlers;
    /// here every navigation comes through <see cref="NavigateAsync"/>, which asks them. The base refuses navigation locks.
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

    /// <summary>The fragment's element becomes <c>:target</c> and is scrolled into view, as the browser does; nothing without one.</summary>
    Task IScrollToLocationHash.RefreshScrollPositionForHash(string locationAbsolute)
    {
        int hash = locationAbsolute.IndexOf('#');
        if (hash >= 0 && _renderer?.Interaction is { } interaction)
            _renderer.AfterBatch(() => interaction.SetTarget(System.Uri.UnescapeDataString(locationAbsolute[(hash + 1)..])));
        return Task.CompletedTask;
    }
}
