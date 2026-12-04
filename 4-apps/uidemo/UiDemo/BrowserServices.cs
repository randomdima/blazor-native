#if !BLAZOR_NATIVE
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace UiDemo;

public static partial class DemoServices
{
    /// <summary>The demo's services in a browser: stand-ins, as a browser answers them only through JavaScript, which the demo does not use.</summary>
    public static IServiceCollection AddDemoServices(this IServiceCollection services)
        => services.AddSingleton<IDemoPage, BrowserServices>().AddSingleton<IDemoCosts, BrowserServices>().AddSingleton<IDemoHost, BrowserHost>();
}

/// <summary><see cref="IDemoHost"/> in a browser: Blazor's WebAssembly runtime, a session per browser, no mirror.</summary>
public sealed class BrowserHost : IDemoHost
{
    public DemoMode Mode => DemoMode.WebAssembly;

    public string Platform => "browser";

    public DemoMirror Mirror => DemoMirror.None;

    public event Action Changed { add { } remove { } }
}

/// <summary>
/// The demo's page services without JavaScript: nothing is measured (an empty rect, a 0×0 viewport, so the pointer
/// scenario fits its arrows to nothing), a frame callback runs a frame's time later, and the engine's costs are not
/// available.
/// </summary>
public sealed class BrowserServices : IDemoPage, IDemoCosts
{
    public DemoRect GetBoundingClientRect(ElementReference element) => default;

    public double InnerWidth => 0;

    public double InnerHeight => 0;

    public void RequestAnimationFrame(Action<double> callback) => _ = Later(callback);

    private static async Task Later(Action<double> callback)
    {
        await Task.Delay(16);
        callback(Environment.TickCount64);
    }

    public bool Available => false;

    public string Unavailable => "the figures are the engine's: this is the demo in a browser, which has no Blazor Native engine to measure.";

    public DemoEventCosts LastEvent => default;

    public DemoUpdateCosts LastUpdate => default;
}
#endif
