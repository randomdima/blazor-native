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
    /// Serves the app's window document to browsers on the loopback from its first frame: <see cref="WebMirrorService"/>,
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
    /// <summary>The loopback port to listen on; 0, the default, takes a free one.</summary>
    public int Port { get; set; }

    /// <summary>
    /// Called on the UI thread with the viewers' URL, its token included, once the mirror serves; unless set, the URL is
    /// printed on the console. Whoever has the URL can see the app.
    /// </summary>
    public Action<string> Started { get; set; }
}
