using BlazorNative.Components;
using UiDemo;

// uidemo [SECONDS]: a tour of Razor components on the UI engine, a tab panel of examples: a dashboard, a validated form,
// a data grid, widgets built from boxes, the events the engine raises, scrollers, and the performance work's test
// scenarios with what each change cost.
const string App = "uidemo";
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;

return RazorHost.Run<DemoRoot>(App, DemoShell.Html, seconds);
