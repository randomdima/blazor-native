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
}
