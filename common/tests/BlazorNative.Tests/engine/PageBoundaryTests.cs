using System.Text.Json;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Style;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The page boundary and the engine's own px at a device pixel ratio (HiDPI-Plan.md H2, §8's conversion sweep): what the
/// page sees (events' coordinates, client rects) is CSS px, the engine's own lengths (steps, slop, scrollbars, the caret,
/// the controls' marks, a select's list) are CSS px drawn in device px; and a page without text drawn at 2 is the page at
/// 1 drawn twice as large, which catches what the engine draws that never went through style.
/// </summary>
[Collection(TextPorts.Collection)]
public class PageBoundaryTests(ITestOutputHelper output)
{
    public static TheoryData<float> Ratios => new() { 2f, 1.5f };

    /// <summary>A document from markup, as if it were the file <paramref name="path"/> (its images load beside it), at a ratio, laid out at a CSS size.</summary>
    private static DocumentView View(string markup, float ratio, int cssWidth, int cssHeight, string path = "1-engine/common/tests/reference/pages/test.html")
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, "test.html", atoms, diagnostics)!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, "test.html", CssOrigin.Author, atoms, diagnostics));
        }
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path(path), new FileResources(), diagnostics).GetAwaiter().GetResult();
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
        var view = new DocumentView(document, new StyleEngine(atoms, sheets, cssWidth, cssHeight, diagnostics), new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images });
        view.DeviceScale = ratio;
        view.Update(cssWidth * ratio, cssHeight * ratio);
        return view;
    }

    private static (int X, int Y) Device(float ratio, double cssX, double cssY) => ((int)Math.Round(cssX * ratio), (int)Math.Round(cssY * ratio));

    private const string Box = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #box { position: absolute; left: 50px; top: 40px; width: 100px; height: 60px; overflow: auto; background-color: #336699; }
        #tall { height: 400px; }
        </style></head><body><div id="box"><div id="tall"></div></div></body></html>
        """;

    /// <summary>
    /// Pointer, click and wheel events reach the page in CSS px, as listeners and <see cref="Interaction.Dispatched"/> see
    /// them: a point given in device px is that divided by the ratio, fractions of a CSS px kept.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ratios))]
    public void EventsReachThePageInCssPixels(float ratio)
    {
        DocumentView view = View(Box, ratio, 400, 300);
        var interaction = new Interaction(view, view.Style);
        Element box = view.Document.GetElementById("box")!;
        var seen = new List<(UiEventType Type, double X, double Y)>();
        var reported = new List<(UiEventType Type, double X, double Y)>();
        foreach (UiEventType type in new[] { UiEventType.PointerMove, UiEventType.PointerDown, UiEventType.PointerUp, UiEventType.Click, UiEventType.Wheel })
            box.AddEventListener(type, e => seen.Add((e.Type, e.X, e.Y)));
        interaction.Dispatched += e => reported.Add((e.Type, e.X, e.Y));
        (int x, int y) = Device(ratio, 61, 47);
        interaction.PointerMove(x, y);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x + 1, y);
        interaction.Wheel(0, 1, x, y);
        Assert.Equal([UiEventType.PointerMove, UiEventType.PointerDown, UiEventType.PointerUp, UiEventType.Click, UiEventType.Wheel], seen.Select(e => e.Type));
        Assert.All(seen.Where(e => e.Type != UiEventType.PointerUp && e.Type != UiEventType.Click), e => Assert.Equal((x / (double)ratio, y / (double)ratio), (e.X, e.Y)));
        Assert.All(seen.Where(e => e.Type is UiEventType.PointerUp or UiEventType.Click), e => Assert.Equal(((x + 1) / (double)ratio, y / (double)ratio), (e.X, e.Y)));
        Assert.All(seen, e => Assert.Contains(e, reported));
        Assert.Equal(Device(ratio, Interaction.WheelStep, 0).X, view.Scroll.Offset(box).Y);              // 60 CSS px a notch
    }

    /// <summary>
    /// Client rects are CSS px: on each reference page with geometry at a ratio, every element's bounding client rect is
    /// Chromium's (its geometry divided back by the ratio: what its <c>getBoundingClientRect()</c> gave). Transformed
    /// elements are left out: the geometry was measured with transforms off.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeviceScaleTests.Ratios), MemberType = typeof(DeviceScaleTests))]
    public void ClientRectsAreChromiumsInCssPixels(string page, float ratio)
    {
        (DocumentView view, _, _) = IncrementalTests.View(page, ratio: ratio);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("1-engine/common/tests/reference/expected", LayoutTests.ReferenceName(page, ratio) + ".json")));
        var chromium = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("box", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("box").EnumerateArray().Select(v => v.GetDouble() / ratio).ToArray());
        var differences = new List<string>();
        int compared = 0;
        foreach ((string path, Element element) in StyleTests.Elements(view.Document.DocumentElement!, "html:0"))
        {
            if (Transformed(element) || !view.TryGetBoundingClientRect(element, out var rect))
                continue;
            double[] theirs = chromium[path], ours = [rect.X, rect.Y, rect.Width, rect.Height];
            compared++;
            if (ours.Zip(theirs).Any(p => Math.Abs(p.First - p.Second) > 1e-3))
                differences.Add($"{path}: [{string.Join(", ", ours)}], Chromium [{string.Join(", ", theirs)}]");
        }
        output.WriteLine($"{page}@{ratio}: {compared} client rects");
        Assert.True(differences.Count == 0, $"{differences.Count} differ:\n" + string.Join("\n", differences.Take(20)));

        static bool Transformed(Element element)
        {
            for (Element e = element; e != null; e = e.Parent as Element)
            {
                if (e.Style?.Transform.Kind == CssValueKind.Transform)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Transformed boxes, and boxes in scrolled scrollers, give the bounds Chromium gives at 1 (<see cref="BoundingClientRectTests"/>)
    /// at every ratio: the transforms' px are zoomed, the scroll offsets are device px, the bounds are divided back.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ratios))]
    public void TransformedBoundsAreTheSameCssPixelsAtEveryRatio(float ratio)
    {
        DocumentView view = View(BoundingClientRectTests.Markup, ratio, 400, 300);
        view.Scroll.ScrollTo(view.Document.GetElementById("scroller")!, 0, Device(ratio, 0, 40).Y);
        view.Scroll.ScrollTo(view.Document.GetElementById("turned")!, 0, Device(ratio, 0, 25).Y);
        foreach (object[] row in BoundingClientRectTests.Chromium)
        {
            Assert.True(view.TryGetBoundingClientRect(view.Document.GetElementById((string)row[0])!, out var bounds));
            double[] expected = row.Skip(1).Cast<double>().ToArray(), actual = [bounds.X, bounds.Y, bounds.Width, bounds.Height];
            // #turned's 25 px are 37.5 device px at 1.5, and offsets are whole device px: #inside may be half a device px off.
            double tolerance = (string)row[0] == "inside" ? 0.5 / ratio : 0.01;
            Assert.True(expected.Zip(actual).All(p => Math.Abs(p.First - p.Second) <= tolerance), $"#{row[0]} at {ratio}: [{string.Join(", ", actual)}], Chromium at 1 [{string.Join(", ", expected)}]");
        }
    }

    private const string Text = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #field { position: absolute; left: 20px; top: 20px; width: 300px; font-family: sans-serif; font-size: 16px; }
        </style></head><body><input id="field" value="alpha beta gamma"></body></html>
        """;

    /// <summary>
    /// A double click's presses may be 4 CSS px apart, at every ratio: two presses 3 CSS px apart select a word, two 6
    /// apart do not.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void ADoubleClicksSlopIsCssPixels(float ratio)
    {
        foreach ((int apart, bool word) in new[] { (3, true), (6, false) })
        {
            DocumentView view = View(Text, ratio, 400, 300);
            var interaction = new Interaction(view, view.Style) { Clock = () => 1000 };
            Element field = view.Document.GetElementById("field")!;
            (int x, int y) = Device(ratio, 80, 30);
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
            interaction.PointerUp(Interaction.PrimaryButton, x, y);
            (x, y) = Device(ratio, 80 + apart, 30);
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
            interaction.PointerUp(Interaction.PrimaryButton, x, y);
            Assert.Equal(word, field.Control!.HasSelection);
        }
    }

    /// <summary>The arrow keys and Page Down scroll by CSS px: 40, and the client's height less 40 but at least 40, at every ratio.</summary>
    [Theory]
    [MemberData(nameof(Ratios))]
    public void KeysScrollByCssPixels(float ratio)
    {
        DocumentView view = View(Box, ratio, 400, 300);
        var interaction = new Interaction(view, view.Style);
        Element box = view.Document.GetElementById("box")!;
        interaction.Focus(box, visible: false);
        (int x, int y) = Device(ratio, 60, 50);
        interaction.PointerMove(x, y);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        Assert.Equal(40, view.Scroll.Offset(box).Y / ratio, 0.5 / ratio);
        interaction.KeyDown(UiKey.PageDown, UiModifiers.None);
        Assert.Equal(80, view.Scroll.Offset(box).Y / ratio, 1 / ratio);
    }

    // ---- frames at 2 against the frame at 1, drawn twice as large ----

    /// <summary>
    /// Pages without text with what the engine draws itself: thumbs of a hovered scroller, a focused field's caret and
    /// focus ring, checked marks, a select's chevron and its open list (options without labels), and images at their
    /// natural size and their size attributes.
    /// </summary>
    /// <remarks>
    /// The controls' font is 13 px, whose ascent and descent (Liberation Sans: 11.77 and 2.75 px) round up to twice as
    /// many device px at 2: a line's or a list row's height comes from them, rounded in device px as Chromium rounds them,
    /// and a size whose rounding is not doubled would move the rows below by a device px each. List markers are left
    /// out: Chromium does not zoom their offsets, ring and inset (21-lists@2), so they are not drawn twice as large.
    /// </remarks>
    public static TheoryData<string> Scenes => new() { "thumbs", "caret", "marks", "select", "list", "images" };

    private const string SceneCss = """
        body { margin: 0; background-color: #ffffff; }
        .at { position: absolute; }
        #scroller { left: 10px; top: 10px; width: 120px; height: 80px; overflow: auto; background-color: #e0f0ff; }
        #scroller div { width: 300px; height: 400px; }
        #field { left: 150px; top: 14px; width: 120px; height: 24px; box-sizing: border-box; font-family: sans-serif; font-size: 13px; }
        #c1 { left: 150px; top: 60px; } #c2 { left: 180px; top: 60px; } #r1 { left: 210px; top: 60px; }
        #big { left: 240px; top: 60px; width: 24px; height: 24px; }
        #sel { left: 10px; top: 110px; width: 120px; height: 24px; font-family: sans-serif; font-size: 13px; }
        img { position: absolute; }
        """;

    private static string Scene(string scene) => $$"""
        <!DOCTYPE html>
        <html><head><style>{{SceneCss}}</style></head><body>
        {{scene switch
        {
            "thumbs" => """<div class="at" id="scroller"><div></div></div>""",
            "caret" => """<input class="at" id="field">""",
            "marks" => """<input type="checkbox" class="at" id="c1" checked><input type="checkbox" class="at" id="big" checked><input type="radio" class="at" id="c2" checked><input type="radio" class="at" id="r1">""",
            "select" or "list" => """<select class="at" id="sel"><option></option><option></option><option></option></select>""",
            "images" => """<img src="gradient.png" style="left: 10px; top: 10px"><img src="disc.png" style="left: 100px; top: 10px"><img src="gradient.png" width="32" style="left: 10px; top: 120px"><img src="disc.png" width="40" height="20" style="left: 100px; top: 120px">""",
            _ => throw new ArgumentException(scene),
        }}}
        </body></html>
        """;

    /// <summary>Brings a scene to what it shows: the pointer over the scroller, the field focused, the select's list open.</summary>
    private static void Act(string scene, DocumentView view, float ratio)
    {
        var interaction = new Interaction(view, view.Style);
        switch (scene)
        {
            case "thumbs":
                (int x, int y) = Device(ratio, 50, 50);
                interaction.PointerMove(x, y);
                break;
            case "caret":
                interaction.Focus(view.Document.GetElementById("field"), visible: true);
                break;
            case "list":
                (x, y) = Device(ratio, 50, 120);
                interaction.PointerDown(Interaction.PrimaryButton, x, y);
                interaction.PointerUp(Interaction.PrimaryButton, x, y);
                Assert.NotNull(interaction.OpenedSelect);
                interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);             // the second row highlighted
                break;
        }
        view.Update(view.Layout.ViewportWidth / LayoutUnits.PerPixel, view.Layout.ViewportHeight / LayoutUnits.PerPixel);
    }

    [Theory]
    [MemberData(nameof(Scenes))]
    public void AtTwoTheEngineDrawsThePageAtOneTwiceAsLarge(string scene)
    {
        (UiDevice device, string problem) = RenderTests.Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        const int Width = 320, Height = 220;
        var frames = new List<uint[]>();
        foreach (float ratio in new[] { 1f, 2f })
        {
            DocumentView view = View(Scene(scene), ratio, Width, Height);
            Act(scene, view, ratio);
            frames.Add(RenderTests.Frame(device, view));
        }
        AssertUpscaled(output, scene, frames[0], Width, Height, frames[1]);
    }

    // ---- the window frame the app draws (UiWindowFrame) ----

    private static (App.UiPage Page, App.UiInput Input, App.UiWindowFrame Frame) Framed(PlatformTests.FramelessPlatform platform, float ratio, string markup)
    {
        var text = (Text.TextPort)TextPorts.Vendored;
        var glyphs = new Text.GlyphCache(text);
        var page = new App.UiPage("test.html", markup, text, glyphs) { DeviceScale = ratio };
        var input = new App.UiInput(page, "test", platform);
        var frame = input.Frame = new App.UiWindowFrame(platform, input, text, glyphs, translucent: true) { DeviceScale = ratio };
        frame.Layout(pageOpaque: true);
        frame.Update();
        return (page, input, frame);
    }

    private const string FramedPage = """
        <!DOCTYPE html><html><head><style>body { margin: 0; } #box { width: 10px; height: 10px; background-color: #ff0000; }</style></head>
        <body><div id="box"></div></body></html>
        """;

    /// <summary>
    /// The frame's title bar, shadow margin, grips, corner radius and minimum size are CSS px: at a ratio the window's size
    /// is device px, and so is every rectangle the frame reports and sends the platform (HiDPI-Plan.md H3 converts them
    /// to the compositor's logical px at the seam). A click on its buttons, in device px, still reaches them.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ratios))]
    public void AWindowFramesOwnLengthsAreCssPixels(float ratio)
    {
        using var platform = new PlatformTests.FramelessPlatform { WindowSize = App.UiPage.DeviceSize((400, 300), ratio) };
        (_, App.UiInput input, App.UiWindowFrame frame) = Framed(platform, ratio, FramedPage);
        int D(int css) => LayoutUnits.DevicePixels(css, ratio);
        (int width, int height) = platform.WindowSize;
        int m = D(App.UiWindowFrame.Margin), title = D(App.UiWindowFrame.TitleHeight);
        Assert.Equal((width + 2 * m, height + 2 * m), frame.Surface);
        Assert.Equal((m, m + title, width, height - title), frame.Content);
        Assert.Equal((m, m, width, height), platform.Geometry);
        Assert.Equal(D(App.UiWindowFrame.OuterGrip), platform.Grab);
        Assert.Equal(new PixelRect(m, m + D(12), width, height - D(12)), platform.Opaque);
        Assert.Equal((D(240), D(80)), platform.Minimum);
        Assert.Equal(Platform.UiEdges.Left, frame.EdgesAt(m - D(App.UiWindowFrame.OuterGrip), m + D(150)));
        Assert.Equal(Platform.UiEdges.None, frame.EdgesAt(m + D(App.UiWindowFrame.InnerGrip), m + D(150)));
        Assert.Equal(Platform.UiEdges.Top | Platform.UiEdges.Left, frame.EdgesAt(m + D(19), m - 1));

        // From the right: 8 CSS px of padding, then 24 px buttons 8 px apart; the close button's middle.
        (int x, int y) = (m + width - D(8 + 12), m + title / 2);
        platform.Script = sink =>
        {
            sink.PointerMove(x, y);
            sink.PointerButton(0, down: true, x, y);
            sink.PointerButton(0, down: false, x, y);
        };
        input.Process(0);
        Assert.True(platform.Stopping.IsCancellationRequested);
    }

    /// <summary>
    /// The frame at 2 is the frame at 1 drawn twice as large: title bar, buttons, rounded corners and the shadow, with
    /// the page under it. The close button's glyph is text, rasterised at each size, and is left out; the title is empty.
    /// The buttons are centred in the title bar at a half CSS px ((39 − 24) / 2), snapped to a whole one at 1.
    /// </summary>
    [Fact]
    public void AtTwoTheWindowFrameIsTheFrameAtOneTwiceAsLarge()
    {
        (UiDevice device, string problem) = RenderTests.Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        var frames = new List<uint[]>();
        (int Width, int Height) surface = default;
        foreach (float ratio in new[] { 1f, 2f })
        {
            using var platform = new PlatformTests.FramelessPlatform { WindowSize = App.UiPage.DeviceSize((400, 300), ratio) };
            platform.SetTitle("");
            (App.UiPage page, _, App.UiWindowFrame frame) = Framed(platform, ratio, FramedPage);
            using var renderer = new UiRenderer(device, RenderTests.Glyphs.Value);
            Assert.True(frame.Render(renderer));
            page.Render(renderer, frame.Content.Width, frame.Content.Height);
            using var target = new UiOffscreen(device, frame.Surface.Width, frame.Surface.Height);
            frames.Add(target.Render(renderer).ToArray());
            if (ratio == 1)
                surface = frame.Surface;
        }
        int m = App.UiWindowFrame.Margin, right = m + 400 - 8;
        AssertUpscaled(output, "frame", frames[0], surface.Width, surface.Height, frames[1],
            skip: (x, y) => x >= right - 24 && x < right && y >= m + 8 && y < m + 32, halfPixels: true);
    }

    /// <summary>
    /// The frame at 2 (<paramref name="two"/>, twice the size) averaged over each 2×2 block against the frame at 1: what
    /// the engine draws twice as large in device px averages back to it, but for anti-aliased edges; a part drawn at its
    /// CSS size in device px, or twice too far, does not. A pixel differs when a channel is more than 32 off, or 48 at an
    /// edge (a pixel more than 64 off a neighbour at 1): a curve's coverage is estimated over one device px at 1 and over
    /// four at 2 (the frame's 12 px corners, 35 off at their middle). Pixels <paramref name="skip"/> says are not compared. With
    /// <paramref name="halfPixels"/>, a block may also be taken a device px off in either direction: a box at a half CSS
    /// px is snapped to a whole one at 1 and is whole at 2. A line drawn a device px thin still averages to half its colour.
    /// </summary>
    internal static void AssertUpscaled(ITestOutputHelper output, string name, uint[] one, int width, int height, uint[] two, Func<int, int, bool> skip = null, bool halfPixels = false)
    {
        int reach = halfPixels ? 1 : 0;
        int differing = 0, worst = 0, compared = 0;
        (int X, int Y) worstAt = default;
        var diff = new uint[one.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (skip?.Invoke(x, y) == true)
                    continue;
                compared++;
                int d = int.MaxValue;
                for (int oy = -reach; oy <= reach; oy++)
                {
                    for (int ox = -reach; ox <= reach; ox++)
                    {
                        int bx = Math.Clamp(2 * x + ox, 0, 2 * width - 2), by = Math.Clamp(2 * y + oy, 0, 2 * height - 2), block = 0;
                        for (int shift = 0; shift < 32; shift += 8)
                        {
                            int sum = 0;
                            for (int dy = 0; dy < 2; dy++)
                            {
                                for (int dx = 0; dx < 2; dx++)
                                    sum += (int)(two[(by + dy) * 2 * width + bx + dx] >> shift) & 0xFF;
                            }
                            block = Math.Max(block, Math.Abs((sum + 2) / 4 - (int)((one[y * width + x] >> shift) & 0xFF)));
                        }
                        d = Math.Min(d, block);
                    }
                }
                if (d > worst)
                    (worst, worstAt) = (d, (x, y));
                differing += d > (Edge(x, y) ? 48 : 32) ? 1 : 0;
                diff[y * width + x] = d == 0 ? 0xFFFFFFu : d <= 8 ? 0xC0C0FFu : d <= 32 ? 0xFFC000u : 0xFF0000u;
            }
        }
        output.WriteLine($"{name}: {differing} of {compared} pixels differ from the frame at 1, worst {worst} at {worstAt}");
        if (Environment.GetEnvironmentVariable("BLAZOR_NATIVE_RENDER_DUMP") == "1")
        {
            string directory = Repository.Path(".tmp/ui-render");
            Directory.CreateDirectory(directory);
            Png.Write(Path.Combine(directory, $"upscaled.{name}.1.png"), width, height, one);
            Png.Write(Path.Combine(directory, $"upscaled.{name}.2.png"), 2 * width, 2 * height, two);
            Png.Write(Path.Combine(directory, $"upscaled.{name}.diff.png"), width, height, diff);
        }
        Assert.True(differing == 0, $"{name}: {differing} pixels differ from the frame at 1 (worst {worst} at {worstAt})");

        bool Edge(int x, int y)
        {
            for (int ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
            {
                for (int nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                {
                    for (int shift = 0; shift < 32; shift += 8)
                    {
                        if (Math.Abs((int)((one[ny * width + nx] >> shift) & 0xFF) - (int)((one[y * width + x] >> shift) & 0xFF)) > 64)
                            return true;
                    }
                }
            }
            return false;
        }
    }
}
