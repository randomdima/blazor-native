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
    private static (Document Document, LayoutEngine Engine, DisplayList List) Paint(string page)
    {
        (Document document, LayoutEngine engine) = ReferencePages.Layout(page);
        var list = new DisplayList();
        // The whole page: what the viewport cannot show is in the snapshots too. CullingTests draw the culled lists the same.
        new Painter(engine) { Culls = false }.Paint(list);
        return (document, engine, list);
    }

    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void DisplayListsMatchSnapshots(string page)
    {
        string dump = DisplayListDump.Write(Paint(page).List, TextPorts.Vendored);
        string path = Repository.Snapshots(page + ".paint.txt");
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
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void BackgroundsFillChromiumsSnappedBoxes(string page)
    {
        (Document document, LayoutEngine engine, DisplayList list) = Paint(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".json")));
        var chromium = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("box", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray());
        var fills = list.Commands.Where(c => c.Kind == DisplayCommandKind.Rect).Select(c => (c.Rect, c.Color)).ToHashSet();
        var missing = new List<string>();
        int checkedCount = 0;
        foreach ((string path, Element element) in Tree.Elements(document.DocumentElement!, "html:0"))
        {
            LayoutBox box = Find(engine.Root, element);
            if (box == null || box.Kind == BoxKind.Inline || box == engine.Root || element.Tag == KnownAtoms.Body)
                continue;
            // A table paints around its grid without its captions, and row groups, rows and columns into their cells (the frames check them).
            if (box.TablePart is TablePart.Table or TablePart.RowGroup or TablePart.Row or TablePart.Column or TablePart.ColumnGroup)
                continue;
            if (box.TablePart == TablePart.Cell && box.Children.Length == 0 && box.Style[CssProperty.EmptyCells].Keyword == CssKeywords.Hide)
                continue;
            CssValue background = box.Style[CssProperty.BackgroundColor];
            if (background.Kind != CssValueKind.Color || (background.Rgba & 0xFF) == 0)
                continue;
            if (box.Style[CssProperty.MaskImage].Kind == CssValueKind.Url)
                continue;                                   // painted through its mask (58-masks; the frames check it)
            // The colour fills the bottom layer's clip box (CSS Backgrounds 3 §3.10): only a border box is Chromium's box.
            if (!((ValueList)box.Style[CssProperty.BackgroundClip].Data!).Items[^1].IsKeyword(CssKeywords.BorderBox))
                continue;
            double[] b = chromium[path];
            int left = Round(b[0]), top = Round(b[1]);
            var expected = new PixelRect(left, top, Round(b[0] + b[2]) - left, Round(b[1] + b[3]) - top);
            checkedCount++;
            if (!fills.Contains((expected, background.Rgba)))
                missing.Add($"{path}: no fill {expected} #{background.Rgba:x8}");
        }
        Assert.True(missing.Count == 0, string.Join("\n", missing));
        Assert.True(checkedCount > 0 || page is "02-text" or "58-masks" or "59-inline-svg" or "63-svg-css-paint" or "73-canvas-paths" or "74-canvas-paint" or "75-canvas-text-images", "the page has backgrounds to check");
    }

    /// <summary>
    /// A repeated background image is one command however many tiles it has, its tile rasterised from SVG at its size, and
    /// painting it again allocates nothing (Hosting-Model-Plan.md HM4).
    /// </summary>
    [Fact]
    public void ARepeatedBackgroundIsOneCommandAndRepaintsWithoutAllocating()
    {
        (_, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>body { margin: 0; }
            div { width: 600px; height: 400px; border: 4px solid rgba(0, 0, 0, 0.5);
                  background: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='16' height='16'%3E%3Ccircle cx='8' cy='8' r='6'/%3E%3C/svg%3E") 3px 5px; }
            </style></head><body><div></div></body></html>
            """);
        DisplayCommand command = Assert.Single(view.List.Commands, c => c.Kind == DisplayCommandKind.Tiles);
        Assert.Equal(new PixelRect(0, 0, 608, 408), command.Rect);
        ImageTiling tiling = view.List.Tilings[command.Index];
        Assert.Equal((7f, 9f, 16f, 16f, 16f, 16f), (tiling.X, tiling.Y, tiling.Width, tiling.Height, tiling.StepX, tiling.StepY));
        var painter = new Painter(view.Layout);
        var list = new DisplayList();
        painter.Paint(list);
        painter.Paint(list);
        long before = GC.GetAllocatedBytesForCurrentThread();
        painter.Paint(list);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// An icon's mask paints its background colour through the mask image, sized and placed by the mask's longhands, the
    /// shorthand and the -webkit- spellings alike, and no plain fill; a mask over an image layer is ignored (Web-Pages-Plan.md WE10).
    /// </summary>
    [Fact]
    public void AMaskPaintsTheBackgroundColourThroughItsImage()
    {
        const string Svg = "url(\"data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='16' height='16'%3E%3Ccircle cx='8' cy='8' r='6'/%3E%3C/svg%3E\")";
        (_, DocumentView view) = MarkupPage.Load($$"""
            <!DOCTYPE html><html><head><style>body { margin: 0; } div { width: 48px; height: 32px; background-color: #0000ff; }
            #a { mask-image: {{Svg}}; mask-size: contain; mask-repeat: no-repeat; mask-position: center; }
            #b { -webkit-mask: {{Svg}} no-repeat right / 8px 8px; }                       /* right, centred */
            #c { -webkit-mask-image: {{Svg}}; -webkit-mask-size: 16px 16px; }
            #d { mask-image: {{Svg}}; background-image: {{Svg}}; }
            </style></head><body><div id="a"></div><div id="b"></div><div id="c"></div><div id="d"></div></body></html>
            """);
        ImageTiling[] tiles = [.. view.List.Commands.Where(c => c.Kind == DisplayCommandKind.Tiles).Select(c => view.List.Tilings[c.Index])];
        Assert.Equal(4, tiles.Length);
        Assert.Equal((8f, 0f, 32f, 32f, 0f, 0f, 0x0000FFFFu), (tiles[0].X, tiles[0].Y, tiles[0].Width, tiles[0].Height, tiles[0].StepX, tiles[0].StepY, tiles[0].Tint));
        Assert.Equal((40f, 44f, 8f, 8f, 0x0000FFFFu), (tiles[1].X, tiles[1].Y, tiles[1].Width, tiles[1].Height, tiles[1].Tint));
        Assert.Equal((16f, 16f, 16f, 0x0000FFFFu), (tiles[2].Width, tiles[2].StepX, tiles[2].StepY, tiles[2].Tint));
        Assert.Equal(0u, tiles[3].Tint);
        Assert.DoesNotContain(view.List.Commands, c => c.Kind == DisplayCommandKind.Rect && c.Color == 0x0000FFFFu && c.Rect.Y < 96);
    }

    /// <summary>
    /// A gradient layer smaller than its box is a fill per tile, clipped to the box; one tile covering the painting area
    /// is a single fill with the box's radii, as before backgrounds had sizes.
    /// </summary>
    [Fact]
    public void GradientLayersAreAFillPerTile()
    {
        (_, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>body { margin: 0; }
            #a { width: 100px; height: 40px; background: linear-gradient(red, blue) 0 0 / 20px 20px; }
            #b { width: 100px; height: 40px; border-radius: 8px; background: linear-gradient(red, blue); }
            </style></head><body><div id="a"></div><div id="b"></div></body></html>
            """);
        List<DisplayCommand> fills = view.List.Commands.Where(c => c.Kind == DisplayCommandKind.Gradient).ToList();
        Assert.Equal(11, fills.Count);
        Assert.All(fills.Take(10), f => Assert.Equal((20, 20), (f.Rect.Width, f.Rect.Height)));
        Assert.Equal(new PixelRect(0, 40, 100, 40), fills[10].Rect);
        Assert.False(fills[10].Radii.IsZero);
    }

    /// <summary>An unpositioned stop before a positioned one takes its share between its neighbours (CSS Images 3 §3.4.3); it threw before P1.</summary>
    [Fact]
    public void AnUnpositionedStopBetweenPositionedOnesIsSpacedBetweenThem()
    {
        (_, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>body { margin: 0; }
            div { width: 100px; height: 10px; background-image: linear-gradient(to right, #ff0000, #00ff00, #0000ff 80%); }</style></head>
            <body><div></div></body></html>
            """);
        Assert.Equal([0f, 0.4f, 0.8f], view.List.Stops.Select(s => s.Offset));
    }

    /// <summary>Paint order on the panel: its badge (absolute) after the text in flow, the clipped paragraph inside a clip, the dimmed values in layers.</summary>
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

    /// <summary>A fixed <c>::after</c> is placed by the viewport; until Review-Plan Q5 it was painted at its element's box.</summary>
    [Fact]
    public void AFixedPseudoElementIsPlacedByTheViewport()
    {
        (_, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>body { margin: 0; } div { margin: 100px 0 0 120px; }
            div::after { content: ""; position: fixed; left: 4px; top: 6px; width: 10px; height: 10px; background: #010203; }</style></head>
            <body><div>text</div></body></html>
            """);
        Assert.Contains(view.List.Commands, c => c.Kind == DisplayCommandKind.Rect && c.Color == 0x010203FF && c.Rect == new PixelRect(4, 6, 10, 10));
    }

    /// <summary>The root's gradient paints the whole canvas (CSS Backgrounds 3 §2.11.2), over its colour; until Review-Plan Q5 it was left out.</summary>
    [Fact]
    public void TheRootsGradientPaintsTheCanvas()
    {
        (_, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>html { background: #ffffff linear-gradient(#ff0000, #0000ff); } body { margin: 0; height: 50px; }</style></head>
            <body></body></html>
            """);
        // The root's box is the body's 50 px: its gradient repeats down the canvas as Chromium's does (Hosting-Model-Plan HM4).
        List<PixelRect> fills = view.List.Commands.Where(c => c.Kind == DisplayCommandKind.Gradient).Select(c => c.Rect).ToList();
        Assert.Equal(Enumerable.Range(0, 6).Select(i => new PixelRect(0, 50 * i, 400, 50)), fills);
    }

    /// <summary>The ellipsis follows the text kept on an indented first line; until Review-Plan Q5 it was placed as if the line had no indent.</summary>
    [Fact]
    public void TheEllipsisFollowsAnIndentedLine()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>#cut { width: 150px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; text-indent: 30px; }</style></head>
            <body><div id="cut">An indented line far too long to fit</div></body></html>
            """);
        LayoutBox box = view.Layout.BoxFor(Tree.ById(document, "cut"));
        TextFragment kept = box.Children[0].Fragments[^1];
        Assert.False(kept.Hidden);
        Assert.Equal(kept.Rect.X + kept.Rect.Width, box.Ellipses[0].Rect.X);
    }

    private static int Round(double px) => (int)Math.Floor(px + 0.5);

    private static LayoutBox Find(LayoutBox box, Element element)
    {
        if (box.Element == element && box.Generated == PseudoElement.None)
            return box;
        foreach (LayoutBox child in box.Children)
        {
            if (Find(child, element) is LayoutBox found)
                return found;
        }
        return null;
    }
}
