using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The renderer's frames of the reference pages on lavapipe against Chromium's screenshots (UI-Engine-Plan.md §9). Without
/// Vulkan they fail, or pass and say so (<see cref="RenderDevice"/>). BLAZOR_NATIVE_RENDER_DUMP=1 writes each frame and
/// its difference to .tmp/ui-render.
/// </summary>
[Collection(TextPorts.Collection)]
public class RenderTests(ITestOutputHelper output)
{
    private readonly ChromiumFrames _chromium = new(output);

    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void FramesMatchChromium(string page)
    {
        if (_chromium.Render(page) is var (pixels, width, height))
            _chromium.Compare(page, pixels, width, height);
    }

    /// <summary>
    /// Quad batches compile only the kinds they draw (Performance-Plan.md P25) and still split only where kind, texture or
    /// tests change: the batch counts are those measured before (pagebench's draws on 4a35d27). Every quad pipeline
    /// draws fills, so a batch of fills and borders is "Borders".
    /// </summary>
    [Theory]
    [InlineData("11-transforms", 12, "Fills; Fills; Fills; Fills; Fills; Borders")]
    [InlineData("13-shadows", 18, "Shadows; Shadows; Shadows; Shadows; Shadows; Borders, Shadows; Shadows; Shadows; Borders, Shadows")]
    [InlineData("15-border-styles", 1, "Borders")]
    [InlineData("27-rounded-clips", 19, "Fills; Fills; Fills; Fills; Fills; Fills; Borders; Fills; Fills; Fills; Fills; Fills; Gradients; Fills; Shadows; Fills; Fills")]
    [InlineData("51-background-gradients", 4, "Gradients; Gradients, Borders; Gradients")]
    public void QuadBatchesCompileOnlyTheirKinds(string page, int batches, string quadKinds)
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        (Document _, LayoutEngine engine) = ReferencePages.Layout(page, 1);
        var list = new BlazorNative.Paint.DisplayList();
        new BlazorNative.Paint.Painter(engine).Paint(list);
        using var renderer = new UiRenderer(device, RenderDevice.Glyphs.Value, engine.Images);
        renderer.SetDisplayList(list);
        using var target = new UiOffscreen(device, list.Width, list.Height);
        target.Render(renderer);
        output.WriteLine($"{page}: {renderer.BatchCount} batches; quad batches' kinds: {string.Join("; ", renderer.QuadBatchKinds())}");
        Assert.Equal(batches, renderer.BatchCount);
        Assert.Equal(quadKinds, string.Join("; ", renderer.QuadBatchKinds()));
    }

    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void Vulkan11DrawsTheSameFrames(string page)
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        Assert.True(device.Vulkan13, $"{device.Name}: the 1.3 path is the reference");
        Assert.False(RenderDevice.Vulkan11.Value.Vulkan13);
        (DocumentView view, float _, float _) = ReferencePages.View(page);
        Assert.Equal(RenderDevice.Frame(device, view), RenderDevice.Frame(RenderDevice.Vulkan11.Value, view));
    }

    /// <summary>The page's interaction states (its bn-state metas, Interaction-Plan.md U3.1) by page and variant name.</summary>
    public static TheoryData<string, string> States()
    {
        var data = new TheoryData<string, string>();
        foreach (string page in ReferencePages.Painted)
        {
            string html = File.ReadAllText(Repository.ReferencePages(page + ".html"));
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
        if (RenderDevice.Get(output) is not { } device)
            return;
        string html = File.ReadAllText(Repository.ReferencePages(page + ".html"));
        string[] spec = System.Text.RegularExpressions.Regex.Match(html, $"<meta\\s+name=\"bn-state\"\\s+content=\"{state} ([^\"]+)\"").Groups[1].Value.Split(' ');
        (DocumentView view, float width, float height) = ReferencePages.View(page);
        if (spec[0] == "scroll")
        {
            // "scroll #ID|viewport X Y": scrolled as the wheel or keys would leave it, through the same offsets.
            Element scroller = spec[1] == "viewport" ? view.Document.DocumentElement : Tree.ById(view.Document, spec[1].TrimStart('#'));
            Assert.True(view.Scroll.ScrollTo(scroller, int.Parse(spec[2]), int.Parse(spec[3])));
            Assert.Equal((int.Parse(spec[2]), int.Parse(spec[3])), view.Scroll.Offset(scroller));
            Assert.Equal(ViewChange.Repainted, view.Update(width, height));
            _chromium.Compare($"{page}.{state}", RenderDevice.Frame(device, view), view.List.Width, view.List.Height);
            return;
        }
        Element target = Tree.ById(view.Document, spec[1].TrimStart('#'));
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
            _chromium.Compare($"{page}.{state}", RenderDevice.Frame(device, view), view.List.Width, view.List.Height);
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
        _chromium.Compare($"{page}.{state}", RenderDevice.Frame(device, view), view.List.Width, view.List.Height);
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
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    [InlineData("rings")]
    public void RingsDrawnAsStripsMatchWholeQuadsExactly(string page)
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        DocumentView view = page == "rings" ? MarkupPage.Load(Rings).View : ReferencePages.View(page).View;
        if (page == "rings")
            view.Update(800, 400);
        foreach (UiDevice vulkan in new[] { device, RenderDevice.Vulkan11.Value })
        {
            uint[] strips = RenderDevice.Frame(vulkan, view, out int quads, alpha: true);
            uint[] whole = RenderDevice.Frame(vulkan, view, out int wholeQuads, alpha: true, strips: false);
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
        if (_chromium.Render("28-decoration") is not var (pixels, width, height))
            return;
        (_, _, uint[] reference) = Png.Read(Repository.ReferenceExpected("28-decoration.png"));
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
}
