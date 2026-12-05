using BlazorNative;
using BlazorNative.Components;
using BlazorNative.WebMirror;

// The native startup: Blazor Native's host builder, the engine's diagnostics and the web mirror.
partial class Program
{
    private static BlazorNativeHostBuilder CreateBuilder(string[] args)
    {
        PerformanceDiagnostics.Enable();       // the Tests tab's figures; first, before the engine reads the setting
        var builder = BlazorNativeHostBuilder.CreateDefault(args);
        // The web mirror, offered on a desktop. Where it listens is configuration's: appsettings.json beside the app says this
        // machine only at a free port, as it has no login; BLAZOR_NATIVE_WEB_MIRROR=off or BlazorNative__WebMirror__Enabled=false
        // turns it off. The WebAssembly build that -p:UiDemoWeb=true publishes beside the app is served at /web/.
        if (!OperatingSystem.IsAndroid())
        {
            string web = Path.Combine(AppContext.BaseDirectory, "web", "wwwroot");
            builder.Services.AddWebMirror(options => options.WebAppFolder = Directory.Exists(web) ? web : null);
        }
        return builder;
    }

    /// <summary>Runs until the window closes, or for the first argument's seconds when it is a number above 0.</summary>
    private static Task<int> RunAsync(BlazorNativeHostBuilder builder, string[] args)
        => Task.FromResult(builder.Build().Run(args.Length > 0 && int.TryParse(args[0], out int seconds) ? seconds : 0));
}
