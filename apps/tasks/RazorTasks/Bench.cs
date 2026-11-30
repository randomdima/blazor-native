using System.Diagnostics;
using Microsoft.AspNetCore.Components;
using BlazorNative;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Text;

namespace RazorTasks;

/// <summary>
/// <c>razortasks --bench N</c> (Components-Plan.md U4.5): one row of a 1,000-row list changed N times. Razor re-renders
/// its component, diffs it and applies the edits; the direct API sets the text itself. Both are then brought up to date
/// (style, layout, paint); presenting is the frame's, which the U3.7 timings give. Off screen: no device is needed. Then
/// the list edits of <see cref="Edits"/> at 1,000 and 10,000 rows.
/// </summary>
public static class Bench
{
    private const int Rows = 1000;

    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; font-family: sans-serif; }
        ul { margin: 0; padding: 0; width: 600px; }
        li { padding: 2px 8px; border-bottom: 1px solid #e5e7eb; }
        </style></head>
        <body><div id="app"></div><ul id="direct-rows"></ul></body></html>
        """;

    public static int Run(string app, int changes, string fonts)
    {
        (var text, var glyphs) = fonts != null ? UiHost.LoadText(fonts) : UiHost.LoadText();
        var page = new UiPage(Path.Combine(AppContext.BaseDirectory, app + "-bench.html"), Shell, text, glyphs);
        Document document = page.Document;
        DocumentView view = page.View;
        using var renderer = new DomRenderer(document);
        RazorBench component = null;
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object> { ["Count"] = Rows, ["Ready"] = (Action<RazorBench>)(c => component = c) });
        Task rendered = renderer.AddComponentAsync<RazorBench>(document.GetElementById("app"), parameters);
        if (rendered.IsFaulted || component == null)
        {
            Console.WriteLine($"{app}: bench: the component did not render ({rendered.Status}): {rendered.Exception?.InnerException}");
            return 1;
        }
        Element direct = document.GetElementById("direct-rows");
        var cells = new TextNode[Rows];
        for (int i = 0; i < Rows; i++)
        {
            Element li = document.CreateElement("li");
            li.AppendChild(cells[i] = document.CreateText($"Row {i}"));
            direct.AppendChild(li);
        }
        view.Update(1280, 800);

        string[] texts = ["Changed row", "Row changed again"];
        var razor = new double[changes];
        var razorUpdate = new double[changes];
        var directUpdate = new double[changes];
        long razorAllocated = 0, directAllocated = 0;
        long styleBytes = 0, layoutBytes = 0, paintBytes = 0, buildBytes = 0, flowBytes = 0, placeBytes = 0;
        int styled = 0, hits = 0;
        for (int i = 0; i < 2 * changes; i++)
        {
            int row = i * 37 % Rows, slot = i - changes;
            string next = texts[i % 2];
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            component.Change(row, next);
            long diffed = Stopwatch.GetTimestamp();
            view.Update(1280, 800);
            long updated = Stopwatch.GetTimestamp(), between = GC.GetAllocatedBytesForCurrentThread();
            cells[row].Data = next;
            long set = Stopwatch.GetTimestamp();
            (int styledBefore, int hitsBefore) = (view.Style.ElementsStyled, view.Style.CacheHits);
            view.Update(1280, 800);
            long done = Stopwatch.GetTimestamp(), after = GC.GetAllocatedBytesForCurrentThread();
            if (slot < 0)
                continue;                                                           // warming up
            razor[slot] = Milliseconds(start, diffed);
            razorUpdate[slot] = Milliseconds(diffed, updated);
            directUpdate[slot] = Milliseconds(set, done);
            razorAllocated += between - before;
            directAllocated += after - between;
            styleBytes += view.StyleBytes;
            layoutBytes += view.LayoutBytes;
            paintBytes += view.PaintBytes;
            buildBytes += view.Layout.Counters.BuildBytes;
            flowBytes += view.Layout.Counters.FlowBytes;
            placeBytes += view.Layout.Counters.PlaceBytes;
            styled += view.Style.ElementsStyled - styledBefore;
            hits += view.Style.CacheHits - hitsBefore;
        }
        Console.WriteLine($"{app}: bench: one of {Rows} rows changed, over {changes}: Razor (re-render, diff, edits) median {Median(razor):F3} ms, then update median {Median(razorUpdate):F3} ms, " +
            $"{razorAllocated / changes} B allocated per change; direct API update median {Median(directUpdate):F3} ms, {directAllocated / changes} B allocated per change");
        Console.WriteLine($"{app}: bench: direct API update, allocated per change: style {styleBytes / changes} B, layout {layoutBytes / changes} B " +
            $"(box tree {buildBytes / changes} B, flow {flowBytes / changes} B, placing {placeBytes / changes} B), paint {paintBytes / changes} B; " +
            $"{styled / changes} elements restyled, {hits / changes} from the shared-style cache");
        view.Layout.Counters.PerBox = true;                                         // one more change, each box counted apart
        cells[0].Data = "Row counted";
        view.Update(1280, 800);
        Console.WriteLine($"{app}: bench: layout per change: {UiPage.LayoutCountersText(view.Layout.Counters)}");
        view.Layout.Counters.PerBox = false;
        return Edits(app, text, glyphs);
    }

    private enum Way { Razor, RazorComponents, Direct }

    private const int EditSteps = 4, EditRounds = 3;
    private static readonly string[] EditStepNames = ["append", "prepend", "reorder", "remove"];

    /// <summary>
    /// Performance-Plan.md P7: n rows appended to an empty keyed list, n more prepended, all 2n put in a random order, then
    /// all removed; through Razor (rows as elements, and as a component each) and the direct API. Each step's edits and the
    /// update after them per row, as the median of <see cref="EditRounds"/> rounds on a fresh page; a round at 1,000 warms first.
    /// </summary>
    private static int Edits(string app, TextPort text, GlyphCache glyphs)
    {
        foreach (int rows in (int[])[1000, 10000])
        {
            foreach (Way way in Enum.GetValues<Way>())
            {
                if (rows == 1000)
                    EditRound(app, text, glyphs, way, rows);
                var edits = new double[EditSteps, EditRounds];
                var collecting = new double[EditSteps, EditRounds];
                var updates = new double[EditSteps, EditRounds];
                var bytes = new long[EditSteps];
                for (int round = 0; round < EditRounds; round++)
                {
                    (double[] e, double[] c, double[] u, long[] b) = EditRound(app, text, glyphs, way, rows);
                    if (e == null)
                        return 1;
                    for (int s = 0; s < EditSteps; s++)
                        (edits[s, round], collecting[s, round], updates[s, round], bytes[s]) = (e[s], c[s], u[s], b[s]);
                }
                var line = new System.Text.StringBuilder($"{app}: edits: {rows} rows, {way switch { Way.Razor => "Razor", Way.RazorComponents => "Razor, a component a row", _ => "direct API" }}, per row:");
                for (int s = 0; s < EditSteps; s++)
                {
                    int count = s == 0 || s == 1 ? rows : 2 * rows;
                    line.Append($" {EditStepNames[s]} {Median(edits, s) * 1000 / count:F2} µs (GC {Median(collecting, s) * 1000 / count:F2}), {bytes[s] / count} B, update {Median(updates, s) * 1000 / count:F2} µs;");
                }
                Console.WriteLine(line.ToString().TrimEnd(';'));
            }
        }
        return 0;
    }

    private static double Median(double[,] values, int step)
    {
        var row = new double[values.GetLength(1)];
        for (int i = 0; i < row.Length; i++)
            row[i] = values[step, i];
        return Median(row);
    }

    /// <summary>One round of <see cref="Edits"/> on a fresh page: each step's edits, the collections' pauses in them and the update in milliseconds, and the edits' bytes.</summary>
    private static (double[], double[], double[], long[]) EditRound(string app, TextPort text, GlyphCache glyphs, Way way, int rows)
    {
        var page = new UiPage(Path.Combine(AppContext.BaseDirectory, app + "-edits.html"), Shell, text, glyphs);
        Document document = page.Document;
        DocumentView view = page.View;
        Element list = document.GetElementById("direct-rows");
        using var renderer = new DomRenderer(document);
        RazorBench component = null;
        if (way != Way.Direct)
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object>
            {
                ["Count"] = 0, ["RowComponents"] = way == Way.RazorComponents, ["Ready"] = (Action<RazorBench>)(c => component = c),
            });
            Task rendered = renderer.AddComponentAsync<RazorBench>(document.GetElementById("app"), parameters);
            if (rendered.IsFaulted || component == null)
            {
                Console.WriteLine($"{app}: edits: the component did not render ({rendered.Status}): {rendered.Exception?.InnerException}");
                return (null, null, null, null);
            }
        }
        view.Update(1280, 800);

        var order = new int[2 * rows];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;
        new Random(7).Shuffle(order);
        var nodes = new Node[2 * rows];
        int made = 0;

        var edits = new double[EditSteps];
        var collecting = new double[EditSteps];
        var updates = new double[EditSteps];
        var bytes = new long[EditSteps];
        for (int step = 0; step < EditSteps; step++)
        {
            if (way == Way.Direct && step >= 2)
            {
                int i = 0;
                for (Node node = list.FirstChild; node != null; node = node.NextSibling)
                    nodes[i++] = node;                                          // what a caller of the direct API holds already
            }
            TimeSpan pause = GC.GetTotalPauseDuration();
            long allocated = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            switch (step, way)
            {
                case (0, Way.Direct):
                    for (int i = 0; i < rows; i++)
                        list.AppendChild(Row(document, made++));
                    break;
                case (1, Way.Direct):
                    Node first = list.FirstChild;
                    for (int i = 0; i < rows; i++)
                        list.InsertBefore(Row(document, made++), first);
                    break;
                case (2, Way.Direct):
                    foreach (int from in order)
                        list.AppendChild(nodes[from]);
                    break;
                case (3, Way.Direct):
                    for (int i = 0; i < 2 * rows; i++)
                        list.RemoveChild(nodes[i]);
                    break;
                case (0 or 1, _):
                    component.Insert(0, rows);
                    break;
                case (2, _):
                    component.Reorder(order);
                    break;
                default:
                    component.Remove(0, 2 * rows);
                    break;
            }
            long edited = Stopwatch.GetTimestamp();
            collecting[step] = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
            bytes[step] = GC.GetAllocatedBytesForCurrentThread() - allocated;
            view.Update(1280, 800);
            edits[step] = Milliseconds(start, edited);
            updates[step] = Milliseconds(edited, Stopwatch.GetTimestamp());
        }
        return (edits, collecting, updates, bytes);

        static Element Row(Document document, int key)
        {
            Element li = document.CreateElement("li");
            li.AppendChild(document.CreateText($"Row {key}"));
            return li;
        }
    }

    private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }
}
