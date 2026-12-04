using System.Net;
using BlazorNative.App;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.WebMirror;

/// <summary>
/// The web mirror registered by an app's native startup (Web-Mirror-Plan.md WM1), under <c>#if BLAZOR_NATIVE</c> as the
/// rest of it: <c>builder.Services.AddWebMirror();</c>. Pages, components and services do not change.
/// </summary>
/// <remarks>
/// <c>BLAZOR_NATIVE_WEB_MIRROR</c> wins over the startup's options, so whoever runs the app decides: <c>off</c> (or
/// <c>0</c>, <c>false</c>, <c>no</c>) serves nothing, a port or <c>address:port</c> replaces what it names, <c>on</c>
/// keeps the options.
/// </remarks>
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
    /// snapshot (Web-Mirror-Plan.md WM4); a message alone in the queue is always taken, however large. The same bounds a
    /// viewer's own messages waiting for the app, which takes them before it draws (a minimised or suspended app takes
    /// none): past it that viewer's connection is closed.
    /// </summary>
    public int MaxQueuedBytes { get; set; } = 4 << 20;

    /// <summary>The most messages a viewer may send in a second; more closes its connection.</summary>
    public int MaxMessagesPerSecond { get; set; } = 400;

    /// <summary>The largest message a viewer may send (a field's value crosses whole with each event on it); a larger one, or more than 16 of them a second, closes its connection.</summary>
    public int MaxMessageBytes { get; set; } = 1 << 20;

    /// <summary>
    /// A published Blazor WebAssembly build of the app (its <c>wwwroot</c>), served read-only at <see cref="WebAppPath"/>
    /// beside the mirror: each browser there runs the app itself, a session of its own. Null, the default, serves none.
    /// </summary>
    /// <remarks>
    /// Built for <c>/</c>, as Blazor's templates are: its HTML pages are served with <c>&lt;base href="/"&gt;</c> as
    /// <see cref="WebAppPath"/>, and a path without an extension under it is its <c>index.html</c>, the app's routes.
    /// </remarks>
    public string WebAppFolder { get; set; }

    /// <summary>Where <see cref="WebAppFolder"/> is served: an absolute path ending in <c>/</c>, outside the app's own base.</summary>
    public string WebAppPath { get; set; } = "/web/";

    /// <summary>This machine's addresses for the URLs listed; null, the default, its interfaces'. Tests stand in a network that changes.</summary>
    internal Func<IEnumerable<IPAddress>> MachineAddresses { get; set; }
}
