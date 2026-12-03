// uidemo [SECONDS]: a tour of Razor components, a tab panel of examples: a dashboard, a validated form, a data grid,
// widgets built from boxes, the events the engine raises, scrollers, and the performance work's test scenarios with what
// each change cost. One project built two ways from the same components: natively on Blazor Native (BLAZOR_NATIVE, this
// repository's default) and as a Blazor WebAssembly app (-p:BlazorNative=false). Only this startup and the services behind
// IDemoPage and IDemoCosts differ (EngineServices.cs, BrowserServices.cs).
#if BLAZOR_NATIVE
using BlazorNative;
using BlazorNative.Components;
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
return builder.Build().Run(args.Length > 0 && int.TryParse(args[0], out int seconds) ? seconds : 0);
#else
await builder.Build().RunAsync();
return 0;
#endif
