using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using BlazorNative;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Style;
using BlazorNative.Vulkan;
using Microsoft.Extensions.DependencyInjection;
using UiDemo;

// pointerbench [MOVES] [--fonts DIR] [--ratio R] (Performance-Plan.md P17): UiDemo's pointer scenario off screen on
// lavapipe at 1280x800 CSS px (at device pixel ratio R, 1 by default: HiDPI-Plan.md H5), at 10,000 and 100,000 arrows, by pure CSS (the pointer moved from hover zone to hover zone) and by inline
// styles (the same points), MOVES moves each (10 by default) after a second of them to warm up. Each move is split as the
// host runs it: the pointer's input and Razor's event (render and diff, the edits applied), then the update (style,
// split into its phases, layout, paint), the instances and the frame (record, submit, wait), with the GPU's time, each
// with its bytes and the collector's pauses. Then, per count, the arrows eased (a transition of their transform, added
// by the bench's own rule) after a move in pure CSS: MOVES frames of the transitions running. First (P20), the demo's
// startup to the scenario, cold, what the hover zones' elements cost while shown, and a zone change with one arrow, with
// sibling combinators by state on and off. The engine's diagnostics are on unless BLAZOR_NATIVE_DIAGNOSTICS says;
// POINTERBENCH_TYPED=0 substitutes every var() as text
// (StyleEngine.UseTypedSubstitution, P19's A/B); POINTERBENCH_INPLACE=0 repaints for a transform-only change
// (DocumentView.TransformsInPlace, P18's A/B); POINTERBENCH_TYPES=1 adds, to each count of moves, what they allocated by
// type (GCAllocationTick, Engineering-Notes.md).
const string App = "pointerbench";
const string Eased = "bench-eased";
PerformanceDiagnostics.EnableUnlessConfigured();
int moves = args.Length > 0 && int.TryParse(args[0], out int m) && m > 0 ? m : 10;
string fonts = Array.IndexOf(args, "--fonts") is var f and >= 0 && f + 1 < args.Length ? args[f + 1] : null;
float ratio = Array.IndexOf(args, "--ratio") is var r and >= 0 && r + 1 < args.Length && float.TryParse(args[r + 1], CultureInfo.InvariantCulture, out float given) && given > 0 ? given : 1;
(int Width, int Height) = UiPage.DeviceSize((1280, 800), ratio);
fonts ??= Directory.Exists(UiHost.DefaultFonts) ? UiHost.DefaultFonts : Path.Combine(AppContext.BaseDirectory, "../../../../../1-engine/text/fonts");

(var text, var glyphs) = UiHost.LoadText(fonts);
long startup = Stopwatch.GetTimestamp();
// The demo's host page with its stylesheets inlined, as the tests load it (common/tests/BlazorNative.Tests UiDemoPage), so
// the head's <base href="/"> does not send them to the file system's root; and the bench's own rule after them.
string webRoot = Path.Combine(AppContext.BaseDirectory, "../../../../../4-apps/uidemo/UiDemo/wwwroot");
string html = Regex.Replace(File.ReadAllText(Path.Combine(webRoot, "index.html")), """<link rel="stylesheet" href="([^"]+)" />""",
        link => "<style>\n" + File.ReadAllText(Path.Combine(webRoot, link.Groups[1].Value)) + "</style>")
    .Replace("</head>", $"<style>.{Eased} .ptrarrow {{ transition: transform 300ms linear; }}</style>\n</head>", StringComparison.Ordinal);
var page = new UiPage(Path.Combine(webRoot, "index.html"), html, text, glyphs) { DeviceScale = ratio };
long parsed = Stopwatch.GetTimestamp();
using ServiceProvider services = new ServiceCollection().AddUiComponents().AddDemoServices().BuildServiceProvider();
using var razor = new DomRenderer(page.Document, services) { Interaction = page.Interaction };
Task rendered = razor.AddComponentAsync<DemoRoot>(page.Document.GetElementById("app"));
if (rendered.IsFaulted)
{
    Console.WriteLine($"{App}: the demo did not render: {rendered.Exception.InnerException}");
    return 1;
}
using UiDevice device = UiDevice.Create(App, screen: false, "llvmpipe");
using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
using var target = new UiOffscreen(device, Width, Height);
Interaction input = page.Interaction;
DocumentView view = page.View;
view.Style.UseTypedSubstitution = Environment.GetEnvironmentVariable("POINTERBENCH_TYPED") != "0";
view.TransformsInPlace = Environment.GetEnvironmentVariable("POINTERBENCH_INPLACE") != "0";
using AllocationsByType allocations = Environment.GetEnvironmentVariable("POINTERBENCH_TYPES") == "1" ? new AllocationsByType() : null;
Console.WriteLine($"{App}: off screen {Width}x{Height}{(ratio != 1 ? $" device px at ratio {ratio:0.###}" : "")} on {device.Name}, diagnostics {(PerformanceDiagnostics.Enabled ? "on" : "off")}, " +
    $"typed var() {(view.Style.UseTypedSubstitution ? "on" : "off")}, transforms in place {(view.TransformsInPlace ? "on" : "off")}");

void Frame()
{
    razor.Pump();
    page.Render(renderer, Width, Height);
    target.Render(renderer);
}
Element Id(string id) => page.Document.GetElementById(id) ?? throw new InvalidOperationException("no #" + id);
void Press(UiKey key, int character = 0)
{
    input.KeyDown(key, UiModifiers.None, character);
    input.KeyUp(key, UiModifiers.None);
}
void Activate(string id)
{
    input.Focus(Id(id), visible: true);
    Press(UiKey.Enter);
    Frame();
    Frame();
}

Frame();
long firstFrame = Stopwatch.GetTimestamp();
input.Focus(Id("tabs"), visible: true);
Press(UiKey.Other, '7');                                            // the Tests tab
Frame();
long testsTab = Stopwatch.GetTimestamp();
Activate("scenario-pointer");
long scenario = Stopwatch.GetTimestamp();
Console.WriteLine($"{App}: startup, cold, {TestPointer.ZoneColumns} x {TestPointer.ZoneRows} zones: the page and its sheet {Ms(startup, parsed):F0} ms, " +
    $"the demo rendered and its first frame {Ms(parsed, firstFrame):F0} ms, the Tests tab opened {Ms(firstFrame, testsTab):F0} ms, the pointer scenario opened {Ms(testsTab, scenario):F0} ms");
MeasureZonesShown();
if (!Build(1))
    return 1;
// The zones alone: with one arrow a move is the zone change, the hover's invalidation (in input) and the field's restyle
// against every column's and row's rule; with UseSiblingsByState off, matching walks the earlier zones and every later
// zone restyles, as before P20.
Activate("ptr-css");
foreach (bool byState in new[] { true, false })
{
    view.Style.UseSiblingsByState = byState;
    Measure(1, false, $"zones by state {(byState ? "on" : "off")}");
}
view.Style.UseSiblingsByState = true;
foreach (int count in new[] { 10_000, 100_000 })
{
    if (!Build(count))
        return 1;
    foreach (bool inline in new[] { false, true })
    {
        Activate(inline ? "ptr-inline" : "ptr-css");
        Measure(count, inline);
    }
    MeasureEased(count);
}
return 0;

// What the zones' elements cost while shown, warm: the scenario opened again, and a layout change beside them (the hint's
// margin), each the median of 8.
void MeasureZonesShown()
{
    var (opened, layout, paint) = (new List<double>(), new List<double>(), new List<double>());
    int styleAtom = page.Document.Atoms.Intern("style");
    for (int i = 0; i < 8; i++)
    {
        Activate("scenario-paint");
        long start = Stopwatch.GetTimestamp();
        Activate("scenario-pointer");
        opened.Add(Ms(start, Stopwatch.GetTimestamp()));
        Id("ptr-hint").SetAttribute(styleAtom, i % 2 == 0 ? "margin-top: 1px" : "margin-top: 2px");
        Frame();
        layout.Add(view.LayoutMilliseconds);
        paint.Add(view.PaintMilliseconds);
    }
    Id("ptr-hint").RemoveAttribute(styleAtom);
    Frame();
    Console.WriteLine($"{App}: the zones shown, warm: the pointer scenario opened {Median(opened):F1} ms; a layout change beside them: layout {Median(layout):F2} ms, paint {Median(paint):F2} ms");

    static double Median(List<double> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }
}

bool Build(int count)
{
    Element field = Id("ptr-count");
    input.Focus(field, visible: true);
    Press(UiKey.End);
    while (field.Control.Value.Length > 0)
        Press(UiKey.Backspace);
    foreach (char c in count.ToString(CultureInfo.InvariantCulture))
        input.KeyDown(UiKey.Other, UiModifiers.None, c);
    Press(UiKey.Enter);
    Frame();
    Frame();
    if (Id("ptr-grid").TextContent.StartsWith(count.ToString("N0", CultureInfo.InvariantCulture) + " arrows", StringComparison.Ordinal))
        return true;
    Console.WriteLine($"{App}: the field was not built with {count} arrows");
    return false;
}

// A move eases every arrow toward its new turn; each frame after it is the transitions' alone, on a clock of the bench's.
void MeasureEased(int count)
{
    Activate("ptr-css");
    Element root = page.Document.DocumentElement;
    int classAtom = page.Document.Atoms.Intern("class");
    root.SetAttribute(classAtom, Eased);
    input.Focus(Id("ptrarea"), visible: true);
    Frame();
    view.TryGetClientRect(Id("ptrfield"), out LayoutRect box);
    Func<long> clock = view.Animations.Clock;
    long now = clock();
    view.Animations.Clock = () => now;
    int zone = 0;
    (int X, int Y) Zone() => ((int)(box.X / 64.0 + (zone * 7 % TestPointer.ZoneColumns + 0.5) / TestPointer.ZoneColumns * box.Width / 64.0),
        (int)(box.Y / 64.0 + (zone * 5 % TestPointer.ZoneRows + 0.5) / TestPointer.ZoneRows * box.Height / 64.0));
    double update = 0, style = 0, paint = 0, instances = 0, frame = 0;
    long bytes = 0;
    int rewritten = 0, transformed = 0, n = 0;
    var gpu = new GpuTimes(renderer, 2 * moves);
    for (int round = 0; round < 3; round++)
    {
        zone++;
        input.PointerMove(Zone().X, Zone().Y);
        Frame();                                                    // the move: its restyle starts the transitions
        for (int i = 0; i < moves; i++)
        {
            now += 16;
            long allocated = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            page.Render(renderer, Width, Height);
            long updated = Stopwatch.GetTimestamp();
            target.Render(renderer);
            long drawn = Stopwatch.GetTimestamp();
            if (round == 0)
                continue;                                           // warming up
            n++;
            gpu.Take();
            update += Ms(start, updated) - page.LastInstancesMilliseconds;
            (style, paint, instances, frame) = (style + view.StyleMilliseconds, paint + view.PaintMilliseconds, instances + page.LastInstancesMilliseconds, frame + Ms(updated, drawn));
            bytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
            rewritten += view.TransformsRewritten;
            transformed += view.LastChange == ViewChange.Transformed ? 1 : 0;
        }
        now += 1000;
        Frame();                                                    // the transitions end
    }
    view.Animations.Clock = clock;
    root.RemoveAttribute(classAtom);
    Frame();
    Console.WriteLine($"{App}: eased arrows (transition: transform 300ms), {count:N0} arrows, a frame of the transitions over {n}: update {update / n:F2} ms " +
        $"(the animator's values and style {(update - paint) / n:F2} ms, of which style {style / n:F2} ms; paint {paint / n:F2} ms), instances {instances / n:F2} ms, " +
        $"{bytes / n:N0} B; {transformed} of {n} in place, {rewritten / n:N0} transforms rewritten; frame (record, submit, wait) {frame / n:F2} ms; GPU {gpu.Summary()}");
}

void Measure(int count, bool inline, string label = null)
{
    input.Focus(Id("ptrarea"), visible: true);                      // scrolled into view
    Frame();
    view.TryGetClientRect(Id("ptrfield"), out LayoutRect box);
    // Zone centres, each move to another zone: inline styles move to the same points.
    (int X, int Y) Point(int i)
    {
        int c = (i * 7 + 3) % TestPointer.ZoneColumns, r = (i * 5 + 1) % TestPointer.ZoneRows;
        return ((int)(box.X / 64.0 + (c + 0.5) / TestPointer.ZoneColumns * box.Width / 64.0), (int)(box.Y / 64.0 + (r + 0.5) / TestPointer.ZoneRows * box.Height / 64.0));
    }
    var sums = new Sums();
    long warmUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
    int move = 0;
    for (int warm = 0; warm < 2 || Stopwatch.GetTimestamp() < warmUntil; warm++)
        Move(Point(move++), null);
    var gpu = new GpuTimes(renderer, moves);
    allocations?.Start();
    for (int i = 0; i < moves; i++)
    {
        Move(Point(move++), sums);
        gpu.Take();
    }
    string what = $"{(inline ? "inline styles" : "pure CSS")}, {count:N0} arrow{(count == 1 ? "" : "s")}{(label == null ? "" : ", " + label)}";
    sums.Report(what, moves, gpu);
    allocations?.Report(what, moves);
}

void Move((int X, int Y) point, Sums sums)
{
    razor.Pump();                                                   // the frame callbacks, before the update as the host runs them
    TimeSpan paused = GC.GetTotalPauseDuration();
    int collections = GC.CollectionCount(0);
    RazorCosts razorBefore = razor.Totals;
    StylePhases phasesBefore = view.Style.Phases;
    (int cacheHits, int attributesShared, int typed) sharedBefore = (view.Style.CacheHits, view.Style.StyleAttributesShared, view.Style.TypedSubstitutions);
    long allocated = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
    input.PointerMove(point.X, point.Y);
    long moved = Stopwatch.GetTimestamp(), movedAllocated = GC.GetAllocatedBytesForCurrentThread();
    page.Render(renderer, Width, Height);
    long updated = Stopwatch.GetTimestamp();
    target.Render(renderer);
    long drawn = Stopwatch.GetTimestamp();
    if (sums == null)
        return;
    RazorCosts events = razor.Totals - razorBefore;
    StylePhases phases = view.Style.Phases - phasesBefore;
    sums.Add(Ms(start, drawn), GC.GetAllocatedBytesForCurrentThread() - allocated, (GC.GetTotalPauseDuration() - paused).TotalMilliseconds, GC.CollectionCount(0) - collections,
        Ms(start, moved) - events.Milliseconds, movedAllocated - allocated - events.Bytes, events,
        view.StyleMilliseconds, view.StyleBytes, view.ElementsRestyled, (view.Style.CacheHits - sharedBefore.cacheHits, view.Style.StyleAttributesShared - sharedBefore.attributesShared, view.Style.TypedSubstitutions - sharedBefore.typed), phases,
        view.LayoutMilliseconds, view.PaintMilliseconds, view.PaintBytes, view.List.Commands.Count, view.BoxesClassified,
        page.LastInstancesMilliseconds, page.LastInstancesBytes, renderer.QuadCount,
        (view.LastChange == ViewChange.Transformed, view.TransformsRewritten, renderer.TransformsRewritten >= 0),
        Ms(moved, updated) - view.StyleMilliseconds - view.LayoutMilliseconds - view.PaintMilliseconds - page.LastInstancesMilliseconds, Ms(updated, drawn));
}

static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

/// <summary>
/// Bytes allocated by type from the runtime's GCAllocationTick events, one per ~100 KB with the type that crossed it: each
/// type's share to about 1% over many ticks. Events arrive on the listener's thread, a little after they happen.
/// </summary>
internal sealed class AllocationsByType : System.Diagnostics.Tracing.EventListener
{
    private readonly Dictionary<string, long> _bytes = new Dictionary<string, long>();
    private volatile bool _counting;

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (!_counting || e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal))
            return;
        int type = e.PayloadNames.IndexOf("TypeName"), amount = e.PayloadNames.IndexOf("AllocationAmount64");
        string name = type >= 0 ? e.Payload[type] as string ?? "?" : "?";
        long bytes = amount >= 0 ? Convert.ToInt64(e.Payload[amount], CultureInfo.InvariantCulture) : 100_000;
        lock (_bytes)
            _bytes[name] = _bytes.GetValueOrDefault(name) + bytes;
    }

    public void Start()
    {
        Thread.Sleep(500);                  // the warm-up's events
        lock (_bytes)
            _bytes.Clear();
        _counting = true;
    }

    public void Report(string what, int moves)
    {
        Thread.Sleep(500);
        _counting = false;
        List<KeyValuePair<string, long>> types;
        lock (_bytes)
            types = _bytes.OrderByDescending(pair => pair.Value).ToList();
        long total = types.Sum(pair => pair.Value);
        Console.WriteLine($"pointerbench:   by type ({what}; GCAllocationTick, a move): " + string.Join(", ",
            types.Take(12).Select(pair => $"{pair.Key} {pair.Value / moves:N0} B ({pair.Value * 100.0 / Math.Max(1, total):F0}%)")));
    }
}

/// <summary>A run of moves' figures, summed; reported per move.</summary>
internal sealed class Sums
{
    private readonly List<double> _totals = new List<double>(), _paintAndInstances = new List<double>();
    private double _gc, _input, _style, _layout, _paint, _instances, _between, _frame;
    private long _bytes, _inputBytes, _styleBytes, _paintBytes, _instancesBytes;
    private int _collections, _restyled, _cacheHits, _attributesShared, _typed, _commands, _classified, _quads, _inPlace, _rewritten, _rendererInPlace;
    private RazorCosts _razor;
    private StylePhases _phases;

    public void Add(double total, long bytes, double gc, int collections, double input, long inputBytes, RazorCosts razor,
        double style, long styleBytes, int restyled, (int CacheHits, int AttributesShared, int Typed) shared, StylePhases phases, double layout, double paint, long paintBytes, int commands, int classified,
        double instances, long instancesBytes, int quads, (bool InPlace, int Rewritten, bool RendererInPlace) transforms, double between, double frame)
    {
        (_inPlace, _rewritten, _rendererInPlace) = (_inPlace + (transforms.InPlace ? 1 : 0), _rewritten + transforms.Rewritten, _rendererInPlace + (transforms.RendererInPlace ? 1 : 0));
        _totals.Add(total);
        _paintAndInstances.Add(paint + instances);
        (_bytes, _gc, _collections, _input, _inputBytes) = (_bytes + bytes, _gc + gc, _collections + collections, _input + input, _inputBytes + inputBytes);
        _razor += razor;
        (_style, _styleBytes, _restyled) = (_style + style, _styleBytes + styleBytes, _restyled + restyled);
        (_cacheHits, _attributesShared, _typed) = (_cacheHits + shared.CacheHits, _attributesShared + shared.AttributesShared, _typed + shared.Typed);
        _phases += phases;
        (_layout, _paint, _paintBytes, _commands, _classified) = (_layout + layout, _paint + paint, _paintBytes + paintBytes, commands, classified);
        (_instances, _instancesBytes, _quads, _between, _frame) = (_instances + instances, _instancesBytes + instancesBytes, quads, _between + between, _frame + frame);
    }

    public void Report(string what, int n, GpuTimes gpu)
    {
        const string App = "pointerbench";
        _totals.Sort();
        _paintAndInstances.Sort();
        double razorOwn = _razor.Milliseconds - _razor.ApplyMilliseconds;
        long razorOwnBytes = _razor.Bytes - _razor.ApplyBytes;
        PhaseCost values = _phases.Values - _phases.Substitution;
        double phased = _phases.Matching.Milliseconds + _phases.AttributeParsing.Milliseconds + _phases.Cascade.Milliseconds + _phases.CustomProperties.Milliseconds + _phases.Values.Milliseconds;
        long phasedBytes = _phases.Matching.Bytes + _phases.AttributeParsing.Bytes + _phases.Cascade.Bytes + _phases.CustomProperties.Bytes + _phases.Values.Bytes;
        Console.WriteLine($"{App}: {what}, a move over {n}: {Mean(_totals.Sum())} ms (median {_totals[n / 2]:F2}), {Bytes(_bytes / n)}; the collector's pauses {_gc / n:F2} ms in it, {(double)_collections / n:F1} gen-0 collections");
        Console.WriteLine($"{App}:   input (hit test, hover, dispatch) {_input / n:F3} ms, {Bytes(_inputBytes / n)}; Razor: {(double)_razor.Events / n:F1} events, {(double)_razor.ComponentsRendered / n:F1} components rendered, " +
            $"{_razor.Edits / n:N0} edits; handlers, render and diff {razorOwn / n:F2} ms, {Bytes(razorOwnBytes / n)}; edits applied {_razor.ApplyMilliseconds / n:F2} ms, {Bytes(_razor.ApplyBytes / n)}");
        Console.WriteLine($"{App}:   style {_style / n:F2} ms, {Bytes(_styleBytes / n)}, {_restyled / n:N0} elements restyled, {_cacheHits / n:N0} from the shared-style cache: " +
            $"style attributes parsed {_phases.AttributeParsing.Count / n:N0} ({_phases.AttributeParsing.Milliseconds / n:F2} ms, {Bytes(_phases.AttributeParsing.Bytes / n)}) " +
            $"and shared by text {_attributesShared / n:N0}, matching {_phases.Matching.Milliseconds / n:F2} ms ({Bytes(_phases.Matching.Bytes / n)}), " +
            $"cascade {_phases.Cascade.Milliseconds / n:F2} ms ({Bytes(_phases.Cascade.Bytes / n)}), custom properties {_phases.CustomProperties.Milliseconds / n:F2} ms ({Bytes(_phases.CustomProperties.Bytes / n)}), " +
            $"var() substituted {_phases.Substitution.Count / n:N0}, {_typed / n:N0} typed ({_phases.Substitution.Milliseconds / n:F2} ms, {Bytes(_phases.Substitution.Bytes / n)}), " +
            $"computing values besides {values.Milliseconds / n:F2} ms ({Bytes(values.Bytes / n)}), the rest {(_style - phased) / n:F2} ms ({Bytes((_styleBytes - phasedBytes) / n)})");
        Console.WriteLine($"{App}:   layout {_layout / n:F2} ms; paint {_paint / n:F2} ms, {Bytes(_paintBytes / n)}, {_commands:N0} commands, {_classified:N0} boxes classified, " +
            $"{_inPlace} of {n} moves' transforms rewritten in place ({_rewritten / n:N0} a move; {_rendererInPlace} in place in the renderer); " +
            $"instances {_instances / n:F2} ms, {Bytes(_instancesBytes / n)}, {_quads:N0} quads (paint and instances: median {_paintAndInstances[n / 2]:F2} ms); between the stages (boxes given their new styles) {_between / n:F2} ms; frame (record, submit, wait) {_frame / n:F2} ms; GPU {gpu.Summary()}");

        string Mean(double sum) => (sum / n).ToString("F2", CultureInfo.InvariantCulture);
    }

    private static string Bytes(long bytes) => bytes.ToString("N0", CultureInfo.InvariantCulture) + " B";
}
