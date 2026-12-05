// uidemo [SECONDS]: a tour of Razor components, a tab panel of examples: a dashboard, a validated form, a data grid,
// widgets built from boxes, the events the engine raises, scrollers, the performance work's test scenarios with what
// each change cost, and the ways it runs (the Modes tab). One project built two ways from the same components: natively
// on Blazor Native (this repository's default) and as a Blazor WebAssembly app (-p:BlazorNative=false). What both start
// with is here; each build's own startup is a file BlazorNative.Sdk compiles only in that build, Program.Native.cs and
// Program.Web.cs, as are the services behind IDemoPage, IDemoCosts and IDemoHost (EngineServices.Native.cs,
// BrowserServices.Web.cs).
using Microsoft.AspNetCore.Components.Web;
using UiDemo;

var builder = CreateBuilder(args);
builder.RootComponents.Add<DemoRoot>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.Services.AddDemoServices();
return await RunAsync(builder, args);
