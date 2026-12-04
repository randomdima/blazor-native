// uidemo [SECONDS]: a tour of Razor components, a tab panel of examples: a dashboard, a validated form, a data grid,
// widgets built from boxes, the events the engine raises, scrollers, the performance work's test scenarios with what
// each change cost, and the ways it runs (the Modes tab). One project built two ways from the same components: natively
// on Blazor Native (BLAZOR_NATIVE, this repository's default) and as a Blazor WebAssembly app (-p:BlazorNative=false).
// Only this startup and the services behind IDemoPage, IDemoCosts and IDemoHost differ (EngineServices.cs, BrowserServices.cs).
#if BLAZOR_NATIVE
using BlazorNative;
using BlazorNative.Components;
#if WEB_MIRROR
using System.Net;
using BlazorNative.WebMirror;
#endif
#else
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
#endif
using Microsoft.AspNetCore.Components.Web;
using UiDemo;

#if BLAZOR_NATIVE
PerformanceDiagnostics.Enable();       // the Tests tab's figures; first, before the engine reads the setting
var builder = BlazorNativeHostBuilder.CreateDefault(args);
#else
var builder = WebAssemblyHostBuilder.CreateDefault(args);
#endif
builder.RootComponents.Add<DemoRoot>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.Services.AddDemoServices();

#if BLAZOR_NATIVE
#if WEB_MIRROR
// The web mirror, on in this demo on a desktop: this machine only, at a free port, so it reaches no one unasked (it has no
// login). BLAZOR_NATIVE_WEB_MIRROR=off turns it off, 8123 or 0.0.0.0:8123 serves elsewhere; without this call it is off,
// and -p:BlazorNativeWebMirror=false builds without it. The WebAssembly build, published beside the app by
// -p:UiDemoWeb=true, is served at /web/.
if (!OperatingSystem.IsAndroid())
{
    string web = Path.Combine(AppContext.BaseDirectory, "web", "wwwroot");
    builder.Services.AddWebMirror(options =>
    {
        options.Address = IPAddress.Loopback;
        options.WebAppFolder = Directory.Exists(web) ? web : null;
    });
}
#endif
return builder.Build().Run(args.Length > 0 && int.TryParse(args[0], out int seconds) ? seconds : 0);
#else
await builder.Build().RunAsync();
return 0;
#endif
