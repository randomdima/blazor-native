using System.Net;
using BlazorNative.App;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.WebMirror;

/// <summary>
/// The web mirror registered by an app's native startup (Web-Mirror-Plan.md WM1), under <c>#if BLAZOR_NATIVE</c> as the
/// rest of it: <c>builder.Services.AddWebMirror();</c>. Pages, components and services do not change.
/// </summary>
public static class WebMirrorServices
{
    /// <summary>
    /// Serves the app's window document to browsers from its first frame: <see cref="WebMirrorService"/>,
    /// a singleton, also an <see cref="IUiPageCompanion"/> the host attaches to its page.
    /// </summary>
    public static IServiceCollection AddWebMirror(this IServiceCollection services, Action<WebMirrorOptions> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new WebMirrorOptions();
        configure?.Invoke(options);
        services.AddSingleton(_ => new WebMirrorService(options));
        services.AddSingleton<IUiPageCompanion>(provider => provider.GetRequiredService<WebMirrorService>());
        return services;
    }
}

/// <summary>How the web mirror serves (<see cref="WebMirrorServices.AddWebMirror"/>).</summary>
public sealed class WebMirrorOptions
{
    /// <summary>
    /// The address to listen on; null, the default, listens on every interface (dual-mode IPv6, or IPv4 where IPv6 is
    /// unavailable).
    /// </summary>
    /// <remarks>
    /// The mirror has no authentication: whoever can reach the address and port sees and drives the app. Bind
    /// <see cref="IPAddress.Loopback"/> for this machine only; an app served wider brings its own login.
    /// </remarks>
    public IPAddress Address { get; set; }

    /// <summary>The port to listen on; 0, the default, takes a free one.</summary>
    public int Port { get; set; }

    /// <summary>
    /// Called on the UI thread with the viewers' URL once the mirror serves (the loopback's when bound to every
    /// interface); unless set, the URLs are printed on the console.
    /// </summary>
    public Action<string> Started { get; set; }

    /// <summary>
    /// The most viewers' WebSockets at once, each frame of a viewer's page one of its own (Web-Mirror-Plan.md WM5);
    /// another is refused (503) until one closes.
    /// </summary>
    public int MaxViewers { get; set; } = 32;

    /// <summary>
    /// The most bytes queued for a viewer and not yet taken by its socket. A viewer that falls further behind (a stalled
    /// tab, a slow link under a flood of changes) is dropped, its queue freed, and its script reconnects for a fresh
    /// snapshot (Web-Mirror-Plan.md WM4); a message alone in the queue is always taken, however large.
    /// </summary>
    public int MaxQueuedBytes { get; set; } = 4 << 20;

    /// <summary>The most messages a viewer may send in a second; more closes its connection.</summary>
    public int MaxMessagesPerSecond { get; set; } = 400;

    /// <summary>The largest message a viewer may send (a field's value crosses whole with each event on it); a larger one, or more than 16 of them a second, closes its connection.</summary>
    public int MaxMessageBytes { get; set; } = 1 << 20;
}
