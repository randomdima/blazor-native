using System.Text.Json;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>
/// Paint (UI-Engine-Plan.md §9): display-list dumps of the reference pages against stored snapshots, and the backgrounds
/// against Chromium's boxes snapped to pixels. Set BLAZOR_NATIVE_UPDATE_SNAPSHOTS=1 to rewrite the snapshots, then review the diff.
/// </summary>
[Collection(TextPorts.Collection)]
public class PaintTests
{
    public static TheoryData<string> Pages => new TheoryData<string> { "01-boxes", "02-text", "03-flex", "04-panel", "05-flex-cases", "06-baselines", "07-images", "08-states", "09-scroll", "10-forms", "11-transforms", "12-selectors", "13-shadows", "14-text-overflow", "15-border-styles", "16-select", "17-generated", "18-calc", "19-text", "20-wrap", "21-lists", "22-fit", "23-sticky", "24-positioned", "25-triangles", "26-trig", "27-rounded-clips", "28-decoration", "29-inline-margins", "30-atomic-baselines", "31-flex-order-baselines", "32-inline-radii", "33-anisotropic", "34-inline-slice" };

    private static (Document Document, LayoutEngine Engine, DisplayList List) Paint(string page)
    {
        (Document document, LayoutEngine engine) = LayoutTests.Layout(page);
        var list = new DisplayList();
        // The whole page: what the viewport cannot show is in the snapshots too. CullingTests draw the culled lists the same.
        new Painter(engine) { Culls = false }.Paint(list);
        return (document, engine, list);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void DisplayListsMatchSnapshots(string page)
    {
        string dump = DisplayListDump.Write(Paint(page).List, TextPorts.Vendored);
        string path = Repository.Path("common/tests/BlazorNative.Tests/snapshots", page + ".paint.txt");
        if (Environment.GetEnvironmentVariable("BLAZOR_NATIVE_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, dump);
        }
        Assert.True(File.Exists(path), $"no snapshot {path}: run with BLAZOR_NATIVE_UPDATE_SNAPSHOTS=1");
        string expected = File.ReadAllText(path);
        if (dump != expected)
        {
            string[] ours = dump.Split('\n'), theirs = expected.Split('\n');
            int line = 0;
            while (line < ours.Length && line < theirs.Length && ours[line] == theirs[line])
                line++;
            Assert.Fail($"{page} differs from its snapshot at line {line + 1}:\n  ours:     {(line < ours.Length ? ours[line] : "(end)")}\n  snapshot: {(line < theirs.Length ? theirs[line] : "(end)")}");
        }
    }

    /// <summary>Every block-level element with a background colour fills exactly Chromium's border box, rounded to pixels as Chromium snaps it.</summary>
    [Theory]
    [MemberData(nameof(Pages))]
    public void BackgroundsFillChromiumsSnappedBoxes(string page)
    {
        (Document document, LayoutEngine engine, DisplayList list) = Paint(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("1-engine/common/tests/reference/expected", page + ".json")));
        var chromium = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("box", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray());
        var fills = list.Commands.Where(c => c.Kind == DisplayCommandKind.Rect).Select(c => (c.Rect, c.Color)).ToHashSet();
        var missing = new List<string>();
        int checkedCount = 0;
        foreach ((string path, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0"))
        {
            LayoutBox box = Find(engine.Root, element);
            if (box == null || box.Kind == BoxKind.Inline || box == engine.Root || element.Tag == KnownAtoms.Body)
                continue;
            CssValue background = box.Style[CssProperty.BackgroundColor];
            if (background.Kind != CssValueKind.Color || (background.Rgba & 0xFF) == 0)
                continue;
            double[] b = chromium[path];
            int left = Round(b[0]), top = Round(b[1]);
            var expected = new PixelRect(left, top, Round(b[0] + b[2]) - left, Round(b[1] + b[3]) - top);
            checkedCount++;
            if (!fills.Contains((expected, background.Rgba)))
                missing.Add($"{path}: no fill {expected} #{background.Rgba:x8}");
        }
        Assert.True(missing.Count == 0, string.Join("\n", missing));
        Assert.True(checkedCount > 0 || page == "02-text", "the page has backgrounds to check");
    }

    /// <summary>Paint order on the panel: its badge (absolute) after the text in flow, the clipped paragraph inside a clip, the dimmed values in layers.</summary>
    /// <summary>An unpositioned stop before a positioned one takes its share between its neighbours (CSS Images 3 §3.4.3); it threw before P1.</summary>
    [Fact]
    public void AnUnpositionedStopBetweenPositionedOnesIsSpacedBetweenThem()
    {
        (_, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html><html><head><style>body { margin: 0; }
            div { width: 100px; height: 10px; background-image: linear-gradient(to right, #ff0000, #00ff00, #0000ff 80%); }</style></head>
            <body><div></div></body></html>
            """);
        Assert.Equal([0f, 0.4f, 0.8f], view.List.Stops.Select(s => s.Offset));
    }

    [Fact]
    public void PanelPaintsInAppendixEOrder()
    {
        string dump = DisplayListDump.Write(Paint("04-panel").List, TextPorts.Vendored);
        string[] lines = dump.Split('\n');
        int heading = Array.FindIndex(lines, l => l.StartsWith("glyphs ") && l.Contains(" 20px "));
        int badge = Array.FindIndex(lines, l => l.StartsWith("rect ") && l.Contains("#2e6da4ff"));
        int clip = Array.FindIndex(lines, l => l.StartsWith("clip "));
        Assert.True(heading > 0 && badge > heading, "the badge paints after the panel's text in flow");
        Assert.True(clip > 0 && lines[clip + 1].StartsWith("  glyphs "), "the clipped paragraph's lines paint inside its clip");
        Assert.Contains(lines, l => l.StartsWith("layer 0.5"));
        Assert.Contains(lines, l => l.StartsWith("partition "));
    }

    private static int Round(double px) => (int)Math.Floor(px + 0.5);

    private static LayoutBox Find(LayoutBox box, Element element)
    {
        if (box.Element == element)
            return box;
        foreach (LayoutBox child in box.Children)
        {
            if (Find(child, element) is LayoutBox found)
                return found;
        }
        return null;
    }
}
