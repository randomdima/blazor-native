using BlazorNative;
using HtmlView;

// pagebench PATH [--changes N [--target ID]] [--whole], with htmlview's options (4-apps/htmlview/HtmlView/Program.cs):
// --changes N measures a paint-only and a layout change N times each, and a text change when the element's first child is
// text, with each stage's cost and the GPU's, on the element with id --target ID (default: the one under the viewport's
// middle), scrolled into view first; it turns the engine's diagnostics on (PerformanceDiagnostics) unless they are set
// either way. --whole paints what the viewport cannot show too, as before Performance-Plan.md P15, for comparing.
const string App = "pagebench";
const string Usage = "[--changes N [--target ID]] [--whole]";
int changes = 0;
string target = null;
bool whole = false;
var viewer = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    string value = i + 1 < args.Length ? args[i + 1] : null;
    switch (args[i])
    {
        case "--changes" when int.TryParse(value, out int n) && n > 0:
            changes = n;
            i++;
            break;
        case "--target" when value != null:
            target = value;
            i++;
            break;
        case "--whole":
            whole = true;
            break;
        default:
            viewer.Add(args[i]);
            break;
    }
}
if (changes > 0)
    PerformanceDiagnostics.EnableUnlessConfigured();                // they report bytes and counters; BLAZOR_NATIVE_DIAGNOSTICS=0 measures without
return Viewer.Run(App, viewer.ToArray(), new ViewerHooks
{
    Usage = Usage,
    Loaded = page => page.View.Culls = !whole,
    Measure = (page, renderer, width, height, frame) =>
    {
        if (changes > 0)
            page.MeasureChanges(renderer, width, height, frame, changes, target, App);
    },
});
