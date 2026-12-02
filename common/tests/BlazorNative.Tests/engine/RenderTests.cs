using System.Text.Json;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The renderer's frames of the reference pages on lavapipe against Chromium's screenshots (UI-Engine-Plan.md §9). Without
/// Vulkan the tests pass and say so. BLAZOR_NATIVE_RENDER_DUMP=1 writes each frame and its difference to .tmp/ui-render.
/// </summary>
[Collection(TextPorts.Collection)]
public class RenderTests(ITestOutputHelper output)
{
    internal static readonly Lazy<(UiDevice Device, string Problem)> Device = new(() =>
    {
        try
        {
            return (UiDevice.Create("ui-tests", screen: false, preferredDevice: "llvmpipe"), null);
        }
        catch (Exception e) when (e is VulkanException or DllNotFoundException or InvalidOperationException)
        {
            return (null, e.Message);
        }
    });

    /// <summary>The same device kept to Vulkan 1.1: a render pass and 1.1's barriers.</summary>
    internal static readonly Lazy<UiDevice> Vulkan11 = new(() => UiDevice.Create("ui-tests", surface: null, preferredDevice: "llvmpipe", vulkan13: false));

    internal static readonly Lazy<GlyphCache> Glyphs = new(() => new GlyphCache((TextPort)TextPorts.Vendored));

    /// <summary>The frame of <paramref name="page"/> at a device pixel ratio, or null when there is no Vulkan.</summary>
    internal (uint[] Pixels, int Width, int Height)? Render(string page, float ratio = 1)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return null;
        }
        (Document _, LayoutEngine engine) = LayoutTests.Layout(page, ratio);
        var list = new DisplayList();
        new Painter(engine).Paint(list);
        using var renderer = new UiRenderer(device, Glyphs.Value, engine.Images);
        renderer.SetDisplayList(list);
        using var target = new UiOffscreen(device, list.Width, list.Height);
        uint[] first = target.Render(renderer).ToArray();
        // Frames again from the same renderer, through its other slots: each must be the first one again.
        for (int again = 0; again < 3; again++)
        {
            renderer.SetDisplayList(list);
            Assert.True(target.Render(renderer).SequenceEqual(first), $"{page}: frame {again + 2} differs from the first");
        }
        uint[] pixels = first;
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        output.WriteLine($"{page}: {list.Width}x{list.Height} on {device.Name}: {renderer.QuadCount} quads, {renderer.GlyphCount} glyphs, {renderer.ImageCount} images, {renderer.BatchCount} batches");
        return (pixels, list.Width, list.Height);
    }

    [Theory]
    [MemberData(nameof(PaintTests.Pages), MemberType = typeof(PaintTests))]
    public void FramesMatchChromium(string page)
    {
        if (Render(page) is var (pixels, width, height))
            Compare(page, pixels, width, height);
    }

    [Theory]
    [MemberData(nameof(PaintTests.Pages), MemberType = typeof(PaintTests))]
    public void Vulkan11DrawsTheSameFrames(string page)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        Assert.True(device.Vulkan13, $"{device.Name}: the 1.3 path is the reference");
        Assert.False(Vulkan11.Value.Vulkan13);
        (DocumentView view, float _, float _) = IncrementalTests.View(page);
        Assert.Equal(Frame(device, view), Frame(Vulkan11.Value, view));
    }

    /// <summary>The page's interaction states (its bn-state metas, Interaction-Plan.md U3.1) by page and variant name.</summary>
    public static TheoryData<string, string> States()
    {
        var data = new TheoryData<string, string>();
        foreach (string page in PaintTests.Pages)
        {
            string html = File.ReadAllText(Repository.Path("1-engine/common/tests/reference/pages", page + ".html"));
            foreach (System.Text.RegularExpressions.Match state in System.Text.RegularExpressions.Regex.Matches(html, "<meta\\s+name=\"bn-state\"\\s+content=\"([^ ]+) "))
                data.Add(page, state.Groups[1].Value);
        }
        return data;
    }

    /// <summary>
    /// A state as the engine reaches it: the pointer moved onto the variant's element (just inside its border box's top
    /// left), with the primary button pressed there for :active, or Tab pressed until it has the focus; the frame against Chromium's rendering of that state.
    /// </summary>
    [Theory]
    [MemberData(nameof(States))]
    public void StatesMatchChromium(string page, string state)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        string html = File.ReadAllText(Repository.Path("1-engine/common/tests/reference/pages", page + ".html"));
        string[] spec = System.Text.RegularExpressions.Regex.Match(html, $"<meta\\s+name=\"bn-state\"\\s+content=\"{state} ([^\"]+)\"").Groups[1].Value.Split(' ');
        (DocumentView view, float width, float height) = IncrementalTests.View(page);
        if (spec[0] == "scroll")
        {
            // "scroll #ID|viewport X Y": scrolled as the wheel or keys would leave it, through the same offsets.
            Element scroller = spec[1] == "viewport" ? view.Document.DocumentElement : HitTestTests.ById(view.Document, spec[1].TrimStart('#'));
            Assert.True(view.Scroll.ScrollTo(scroller, int.Parse(spec[2]), int.Parse(spec[3])));
            Assert.Equal((int.Parse(spec[2]), int.Parse(spec[3])), view.Scroll.Offset(scroller));
            Assert.Equal(ViewChange.Repainted, view.Update(width, height));
            Compare($"{page}.{state}", Frame(device, view), view.List.Width, view.List.Height);
            return;
        }
        Element target = HitTestTests.ById(view.Document, spec[1].TrimStart('#'));
        if (spec[0] == "check")
        {
            // "check #ID": a click on the control, as the person would check it.
            Layout.LayoutRect control = view.Layout.BoxOf(target);
            var clicker = new Interaction(view, view.Style);
            clicker.PointerDown(Interaction.PrimaryButton, (control.X + control.Width / 2) / 64, (control.Y + control.Height / 2) / 64);
            clicker.PointerUp(Interaction.PrimaryButton, (control.X + control.Width / 2) / 64, (control.Y + control.Height / 2) / 64);
            clicker.PointerLeave();
            clicker.Focus(null, visible: false);                    // the reference has neither hover nor focus
            Assert.True(target.State.HasFlag(ElementState.Checked));
            view.Update(width, height);
            Compare($"{page}.{state}", Frame(device, view), view.List.Width, view.List.Height);
            return;
        }
        LayoutRect box = view.Layout.BoxOf(target);
        int x = box.X / 64 + 3, y = box.Y / 64 + 3;
        var interaction = new Interaction(view, view.Style);
        string[] states = spec[0].Split(',');
        if (states.Contains("hover"))
        {
            interaction.PointerMove(x, y);
            Assert.Same(target, interaction.Hovered);
        }
        if (states.Contains("active"))
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
        if (states.Contains("focus-visible"))
        {
            while (interaction.Focused != target)                      // as the keyboard gets there
            {
                interaction.KeyDown(UiKey.Tab, UiModifiers.None);
                Assert.NotNull(interaction.Focused);
            }
        }
        Assert.NotEqual(ViewChange.None, view.Update(width, height));
        Compare($"{page}.{state}", Frame(device, view), view.List.Width, view.List.Height);
    }

    /// <summary>Rings past the reference pages' (Performance-Plan.md P12): uneven and elliptical radii, radii past the widths, patterns, shadows offset past their box, spread and clipped.</summary>
    private const string Rings = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; padding: 20px; background-color: #eeeeee; display: flex; flex-wrap: wrap; gap: 26px; width: 720px; }
        div { width: 90px; height: 70px; background-color: #ffffff; }
        .a { border: 7px solid #336699; border-radius: 30px 5px 18px 40px / 12px 33px 20px 9px; }
        .b { border-style: dashed dotted double solid; border-width: 3px 6px 9px 1px; border-color: #aa2222 #22aa22 #2222aa #888800; border-radius: 22px; }
        .c { border: 2px solid #000000; border-radius: 50%; box-shadow: 12px 15px 6px 4px rgba(0, 0, 0, 0.5); }
        .d { box-shadow: -30px 0 0 rgba(200, 0, 0, 0.7), 0 0 20px 10px rgba(0, 0, 120, 0.4); border-radius: 10px 0 25px 0; }
        .e { border: 21px solid rgba(0, 128, 0, 0.5); border-radius: 13.5px; box-shadow: inset 4px 4px 9px #000000, 0 3px 7px rgba(0, 0, 0, 0.6); }
        .f { width: 160px; height: 18px; border: 1px solid #555555; box-shadow: 0 1px 2px rgba(0, 0, 0, 0.25), 0 2px 8px 1px rgba(0, 0, 0, 0.14); }
        .clip { overflow: hidden; width: 70px; height: 50px; padding: 6px; background-color: transparent; }
        .clip div { width: 120px; height: 100px; }
        </style></head><body>
        <div class="a"></div><div class="b"></div><div class="c"></div><div class="d"></div><div class="e"></div><div class="f"></div>
        <div class="clip"><div class="c"></div></div><div class="clip"><div class="b"></div></div>
        </body></html>
        """;

    /// <summary>
    /// Borders and outer shadows drawn as the strips around their holes give the very frames whole quads give: on the
    /// reference pages and <see cref="Rings"/>, through Vulkan 1.3 and 1.1.
    /// </summary>
    [Theory]
    [MemberData(nameof(PaintTests.Pages), MemberType = typeof(PaintTests))]
    [InlineData("rings")]
    public void RingsDrawnAsStripsMatchWholeQuadsExactly(string page)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        DocumentView view = page == "rings" ? HitTestTests.Page(Rings).View : IncrementalTests.View(page).View;
        if (page == "rings")
            view.Update(800, 400);
        foreach (UiDevice vulkan in new[] { device, Vulkan11.Value })
        {
            uint[] strips = Frame(vulkan, view, out int quads, alpha: true);
            uint[] whole = Frame(vulkan, view, out int wholeQuads, alpha: true, strips: false);
            Assert.True(strips.SequenceEqual(whole), $"{page} through Vulkan {(vulkan.Vulkan13 ? "1.3" : "1.1")}: the strips differ");
            output.WriteLine($"{page}: {wholeQuads} quads whole, {quads} with strips");
            if (page == "rings")
                Assert.True(quads > wholeQuads + 20, $"{quads} quads with strips");
        }
    }

    /// <summary>
    /// The decoration page's lines, held tighter than the budgets (Tech-Debt E11 let a missing line pass them): every pixel
    /// of a line in either frame is the other frame's too, within 8. A line is a run of at least 24 px of one colour with a
    /// channel below 192, which no glyph or background of the page makes. Chromium covers a line's ends in part where the
    /// engine snaps them to whole pixels: a run's end pixels are left out, and a lone pixel inside one may differ, where
    /// two fragments' lines meet between pixels.
    /// </summary>
    [Fact]
    public void DecorationLinesMatchChromiums()
    {
        if (Render("28-decoration") is not var (pixels, width, height))
            return;
        (_, _, uint[] reference) = Png.Read(Repository.Path("1-engine/common/tests/reference/expected", "28-decoration.png"));
        var wrong = new List<string>();
        int checkedPixels = Check(reference, pixels, "Chromium's") + Check(pixels, reference, "the engine's");
        output.WriteLine($"{checkedPixels} pixels of lines checked");
        Assert.True(checkedPixels > 4000, $"{checkedPixels} pixels of lines");
        Assert.True(wrong.Count == 0, $"{wrong.Count} differ:\n" + string.Join("\n", wrong.Take(20)));

        int Check(uint[] lines, uint[] other, string whose)
        {
            int count = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width;)
                {
                    uint color = lines[y * width + x];
                    int end = x + 1;
                    while (end < width && lines[y * width + end] == color)
                        end++;
                    if (end - x >= 24 && Math.Min(color >> 16, Math.Min(color >> 8 & 0xFF, color & 0xFF)) < 192)
                    {
                        for (int i = x + 1; i < end - 1; i++)
                        {
                            count++;
                            int row = y * width;
                            if (Differs(other[row + i], color) && (Differs(other[row + i - 1], color) || Differs(other[row + i + 1], color)))
                                wrong.Add($"{whose} line at ({i}, {y}) is {color:x6}, the other frame {other[row + i]:x6}");
                        }
                    }
                    x = end;
                }
            }
            return count;
        }

        static bool Differs(uint a, uint b)
            => Math.Max(Math.Abs((int)(a >> 16) - (int)(b >> 16)), Math.Max(Math.Abs((int)(a >> 8 & 0xFF) - (int)(b >> 8 & 0xFF)), Math.Abs((int)(a & 0xFF) - (int)(b & 0xFF)))) > 8;
    }

    internal static uint[] Frame(UiDevice device, DocumentView view) => Frame(device, view, out _);

    /// <summary><paramref name="list"/>'s frame, alpha kept; its transforms moving as <paramref name="movesAs"/>'s, a renderer of a list with the same transforms.</summary>
    internal static uint[] Frame(UiDevice device, DisplayList list, Images.ImageStore images, UiRenderer movesAs = null) => Frame(device, list, images, out _, alpha: true, movesAs: movesAs);

    private static uint[] Frame(UiDevice device, DocumentView view, out int quads, bool alpha = false, bool strips = true)
        => Frame(device, view.List, view.Layout.Images, out quads, alpha, strips);

    /// <param name="alpha">Keeps each pixel's alpha, which the references lack.</param>
    private static uint[] Frame(UiDevice device, DisplayList list, Images.ImageStore images, out int quads, bool alpha = false, bool strips = true, UiRenderer movesAs = null)
    {
        using var renderer = new UiRenderer(device, Glyphs.Value, images) { DrawsRingsAsStrips = strips };
        if (movesAs != null)
            renderer.MoveAs(movesAs);
        renderer.SetDisplayList(list);
        using var offscreen = new UiOffscreen(device, list.Width, list.Height);
        uint[] pixels = offscreen.Render(renderer).ToArray();
        quads = renderer.QuadCount;
        if (alpha)
            return pixels;
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        return pixels;
    }

    /// <summary>A frame against the Chromium screenshot <paramref name="name"/>.png, within the budgets below.</summary>
    internal void Compare(string name, uint[] pixels, int width, int height)
    {
        string page = name;
        (int refWidth, int refHeight, uint[] reference) = Png.Read(Repository.Path("1-engine/common/tests/reference/expected", name + ".png"));
        Assert.Equal((refWidth, refHeight), (width, height));
        int over8 = 0, over32 = 0, worst = 0;
        var diff = new uint[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            int d = Math.Max(Math.Abs((int)(pixels[i] >> 16) - (int)(reference[i] >> 16)),
                Math.Max(Math.Abs((int)(pixels[i] >> 8 & 0xFF) - (int)(reference[i] >> 8 & 0xFF)), Math.Abs((int)(pixels[i] & 0xFF) - (int)(reference[i] & 0xFF))));
            worst = Math.Max(worst, d);
            over8 += d > 8 ? 1 : 0;
            over32 += d > 32 ? 1 : 0;
            diff[i] = d == 0 ? 0xFFFFFFu : d <= 8 ? 0xC0C0FFu : d <= 32 ? 0xFFC000u : 0xFF0000u;
        }
        double share8 = 100.0 * over8 / pixels.Length, share32 = 100.0 * over32 / pixels.Length;
        output.WriteLine($"{page}: {share8:0.000}% of pixels differ by more than 8, {share32:0.000}% by more than 32, worst {worst}");
        if (Environment.GetEnvironmentVariable("BLAZOR_NATIVE_RENDER_DUMP") == "1")
        {
            string directory = Repository.Path(".tmp/ui-render");
            Directory.CreateDirectory(directory);
            Png.Write(Path.Combine(directory, page + ".actual.png"), width, height, pixels);
            Png.Write(Path.Combine(directory, page + ".diff.png"), width, height, diff);
        }
        Assert.True(share32 <= Budget32, $"{page}: {share32:0.000}% of pixels differ by more than 32 (budget {Budget32}%)");
        Assert.True(share8 <= Budget8, $"{page}: {share8:0.000}% of pixels differ by more than 8 (budget {Budget8}%)");
    }

    /// <summary>
    /// Shares of a frame's pixels allowed to differ from Chromium's by more than 8 and 32 of 255. What is left after
    /// layout, paint and text match: anti-aliasing of thin rounded rings and per-glyph rasterisation detail.
    /// </summary>
    private const double Budget8 = 2.0, Budget32 = 0.2;
}
