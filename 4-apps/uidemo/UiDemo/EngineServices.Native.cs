#if BLAZOR_NATIVE
using BlazorNative;
using BlazorNative.App;
using BlazorNative.Components;
#if WEB_MIRROR
using BlazorNative.WebMirror;
#endif
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace UiDemo;

public static partial class DemoServices
{
    /// <summary>The demo's services answered by the engine (<see cref="UiWindow"/>, <see cref="UiElementReferenceExtensions"/>): native startup's, and a host's that shows the demo.</summary>
    public static IServiceCollection AddDemoServices(this IServiceCollection services)
        => services.AddSingleton<EngineServices>()
            .AddSingleton<IDemoPage>(static s => s.GetRequiredService<EngineServices>())
            .AddSingleton<IDemoCosts>(static s => s.GetRequiredService<EngineServices>())
            .AddSingleton<IDemoHost, EngineHost>();
}

/// <summary>
/// <see cref="IDemoHost"/> natively: the platform the host opens (<see cref="UiHost.PlatformName"/>), or a view's seat,
/// and the web mirror when startup registered it (<c>AddWebMirror</c>). One started only by <c>BLAZOR_NATIVE_WEB_MIRROR</c>
/// is the host's own, not in the container, so it is not seen here.
/// </summary>
public sealed class EngineHost : IDemoHost
{
#if WEB_MIRROR
    private readonly WebMirrorService _mirror;

    public EngineHost(UiWindow window, IServiceProvider services)
    {
        Mode = ModeOf();
        _mirror = services.GetService<WebMirrorService>();
        // Raised after an update or at the host's start; the components render before the next frame, as in any frame callback.
        if (_mirror != null)
            _mirror.Changed += () => window.RequestAnimationFrame(_ => Changed?.Invoke());
    }

    public DemoMirror Mirror => _mirror == null ? DemoMirror.None : new DemoMirror(true, _mirror.Urls, _mirror.Viewers, _mirror.WebAppUrl);

    public event Action Changed;
#else
    public EngineHost() => Mode = ModeOf();

    public DemoMirror Mirror => DemoMirror.None;

    public event Action Changed { add { } remove { } }
#endif

    private static DemoMode ModeOf()
        => UiViewSeat.Current != null ? DemoMode.View : UiHost.PlatformName == "Headless" ? DemoMode.Headless : DemoMode.Window;

    public DemoMode Mode { get; }

    public string Platform => Mode == DemoMode.View ? "a view" : UiHost.PlatformName ?? "none";
}

/// <summary>
/// <see cref="IDemoPage"/> and <see cref="IDemoCosts"/> on the engine's API, for the renderer whose container holds
/// <paramref name="window"/>. Each call passes straight through, allocating nothing of its own: the Tests tab measures the
/// events that make them.
/// </summary>
public sealed class EngineServices(UiWindow window) : IDemoPage, IDemoCosts
{
    public DemoRect GetBoundingClientRect(ElementReference element)
    {
        UiRect rect = element.GetBoundingClientRect();
        return new DemoRect(rect.X, rect.Y, rect.Width, rect.Height);
    }

    public double InnerWidth => window.InnerWidth;

    public double InnerHeight => window.InnerHeight;

    public void RequestAnimationFrame(Action<double> callback) => window.RequestAnimationFrame(callback);

    public bool Available => PerformanceDiagnostics.Enabled;

    public string Unavailable => $"the engine's diagnostics are off. Turn them on with PerformanceDiagnostics.Enable() first in Program.cs, the runtimeconfig switch {PerformanceDiagnostics.SwitchName}, or {PerformanceDiagnostics.EnvironmentVariable}=1.";

    public DemoEventCosts LastEvent
    {
        get
        {
            UiEventCosts e = window.LastEvent;
            return new DemoEventCosts(e.Milliseconds, e.Bytes, e.ComponentsRendered, e.Edits);
        }
    }

    public DemoUpdateCosts LastUpdate
    {
        get
        {
            UiUpdateCosts c = window.LastUpdate;
            return new DemoUpdateCosts(c.Change == ViewChange.LaidOut, c.StyleMilliseconds, c.LayoutMilliseconds, c.PaintMilliseconds,
                c.StyleBytes, c.LayoutBytes, c.PaintBytes, c.ElementsRestyled, c.Boxes, c.BlockLayouts, c.BoxesClassified, c.PaintCommands);
        }
    }
}
#endif
