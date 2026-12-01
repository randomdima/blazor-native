using System.Globalization;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The device pixel ratio as zoom at style (HiDPI-Plan.md H1, §3.1 C): the reference pages rendered by Chromium at ratios
/// 2 and 1.5 (<c>NAME@R</c>) against the engine at the same ratio, geometry exactly in device 1/64 px and frames within
/// <see cref="RenderTests"/>' budgets; and relative units and <c>@media</c> giving the same CSS values at every ratio.
/// </summary>
[Collection(TextPorts.Collection)]
public class DeviceScaleTests(ITestOutputHelper output)
{
    /// <summary>The pages with references at a ratio, from the files ui_reference.py wrote.</summary>
    public static TheoryData<string, float> Ratios()
    {
        var data = new TheoryData<string, float>();
        foreach (string file in Directory.GetFiles(Repository.Path("tests/reference/expected"), "*@*.png").Order())
        {
            string name = Path.GetFileNameWithoutExtension(file);
            int at = name.IndexOf('@');
            data.Add(name[..at], float.Parse(name[(at + 1)..], CultureInfo.InvariantCulture));
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Ratios))]
    public void BoxesMatchChromiumExactlyAtARatio(string page, float ratio)
    {
        List<string> differences = LayoutTests.Differences(page, ratio);
        Assert.True(differences.Count == 0, $"{differences.Count} differ:\n" + string.Join("\n", differences.Take(30)));
    }

    [Theory]
    [MemberData(nameof(Ratios))]
    public void FramesMatchChromiumAtARatio(string page, float ratio)
    {
        var render = new RenderTests(output);
        if (render.Render(page, ratio) is var (pixels, width, height))
            render.Compare(LayoutTests.ReferenceName(page, ratio), pixels, width, height);
    }

    private const string Units = """
        <!DOCTYPE html>
        <html><head><style>
        html { font-size: 20px; }
        body { margin: 0; font-size: 10px; }
        div { height: 7px; }
        #em { width: 10em; }
        #rem { width: 5rem; }
        #percent { width: 50%; }
        #vw { width: 25vw; }
        #calc { width: calc(2em + 10px + 10vw - 1rem); }
        #nested { font-size: 1.5em; width: 4em; }
        #keyword { font-size: large; width: 2em; }
        #sum { width: calc(50% + 12px); }
        #media { width: 11px; }
        @media (min-width: 400px) { #media { width: 33px; } }
        @media (max-width: 20em) { #media { width: 55px; } }
        </style></head><body>
        <div id="em"></div><div id="rem"></div><div id="percent"></div><div id="vw"></div><div id="calc"></div>
        <div id="nested"></div><div id="keyword"></div><div id="sum"></div><div id="media"></div>
        </body></html>
        """;

    private static readonly string[] UnitIds = ["em", "rem", "percent", "vw", "calc", "nested", "keyword", "sum", "media"];

    /// <summary>Each element's border-box width in CSS px: layout's device units divided by the ratio.</summary>
    private static Dictionary<string, double> Widths(DocumentView view, float ratio)
        => UnitIds.ToDictionary(id => id, id => view.Layout.BoxOf(HitTestTests.ById(view.Document, id)).Width / (double)LayoutUnits.PerPixel / ratio);

    private static DocumentView At(string markup, float ratio, int cssWidth, int cssHeight)
    {
        (_, DocumentView view) = HitTestTests.Page(markup, before: v => v.DeviceScale = ratio);
        view.Update(cssWidth * ratio, cssHeight * ratio);
        return view;
    }

    /// <summary>
    /// em, rem, %, vw, calc() mixing them and font-size keywords resolve to the same CSS px at 1, 1.5 and 2: zoomed once,
    /// not again through an already zoomed base; @media compares the viewport in CSS px, its em at 16 CSS px.
    /// </summary>
    [Theory]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void RelativeUnitsAndMediaGiveTheSameCssValuesAtEveryRatio(float ratio)
    {
        foreach ((int width, double media) in new[] { (400, 33.0), (320, 55.0), (360, 11.0) })
        {
            Dictionary<string, double> atOne = Widths(At(Units, 1, width, 300), 1), atRatio = Widths(At(Units, ratio, width, 300), ratio);
            Assert.Equal(media, atOne["media"]);
            foreach (string id in UnitIds)
                Assert.True(Math.Abs(atOne[id] - atRatio[id]) <= 1.0 / ratio, $"#{id} at {width} px: {atOne[id]} at 1, {atRatio[id]} at {ratio}");
        }
        Dictionary<string, double> widths = Widths(At(Units, ratio, 400, 300), ratio);
        Assert.Equal(100, widths["em"]);                             // 10 × 10 px, not 10 × 10 × ratio
        Assert.Equal(100, widths["rem"]);
        Assert.Equal(200, widths["percent"]);
        Assert.Equal(100, widths["vw"]);
        Assert.Equal(50, widths["calc"]);                            // 20 + 10 + 40 − 20
        Assert.Equal(60, widths["nested"]);
        Assert.Equal(36, widths["keyword"]);
        Assert.Equal(212, widths["sum"]);
    }

    /// <summary>Border widths floor in device px (CSS Values 4 §6.1): 1.5 px is 3 device px at 2, 2 at 1.5; under 1 device px is 1.</summary>
    [Theory]
    [InlineData(1f, 1, 1)]
    [InlineData(1.5f, 2, 1)]
    [InlineData(2f, 3, 1)]
    public void BorderWidthsFloorInDevicePixels(float ratio, int thick, int thin)
    {
        DocumentView view = At("""
            <!DOCTYPE html><html><head><style>
            body { margin: 0; } div { width: 10px; height: 10px; }
            #thick { border-left: 1.5px solid; } #thin { border-left: 0.3px solid; }
            </style></head><body><div id="thick"></div><div id="thin"></div></body></html>
            """, ratio, 200, 100);
        Assert.Equal(thick, view.Layout.BoxOf(HitTestTests.ById(view.Document, "thick")).Width / LayoutUnits.PerPixel - (int)(10 * ratio));
        Assert.Equal(thin, view.Layout.BoxOf(HitTestTests.ById(view.Document, "thin")).Width / LayoutUnits.PerPixel - (int)(10 * ratio));
    }

    /// <summary>
    /// px inside values that are not plain lengths are zoomed too: a translation's sum (calc() of a percentage and px,
    /// folded when parsed), matrix()'s translation, shadows, origins, gradient stops; a font-size keyword and line height.
    /// A translation's sum is drawn transformed, so the geometry references do not see it and the frames' budgets hid it
    /// (18-calc@2, 0.09% of pixels): it is checked here.
    /// </summary>
    [Fact]
    public void PxInsideTransformsShadowsOriginsAndGradientsAreZoomed()
    {
        DocumentView view = At("""
            <!DOCTYPE html><html><head><style>
            #a { transform: translateX(calc(50% - 10px)) translateY(3px); transform-origin: 10px 20%; box-shadow: 1px 2px 3px 4px red;
                 background-image: linear-gradient(red 10px, blue); font-size: medium; line-height: 20px; letter-spacing: 1px; }
            #b { transform: matrix(1, 0, 0, 1, 5, 6) rotate(30deg); }
            </style></head><body><div id="a">a</div><div id="b">b</div></body></html>
            """, 2, 200, 100);
        Style.ComputedStyle a = HitTestTests.ById(view.Document, "a").Style!, b = HitTestTests.ById(view.Document, "b").Style!;
        Css.TransformFunction[] translate = ((Css.TransformList)a[Css.CssProperty.Transform].Data!).Functions;
        Assert.Equal(Css.CssValue.Sum(-20, 50), translate[0].Arguments[0]);
        Assert.Equal(6, translate[1].Arguments[0].Number);
        Assert.Equal([20, 20], ((Css.ValueList)a[Css.CssProperty.TransformOrigin].Data!).Items.Select(i => i.Number));
        Css.BoxShadow shadow = ((Css.ShadowList)a[Css.CssProperty.BoxShadow].Data!).Shadows[0];
        Assert.Equal([2f, 4, 6, 8], new[] { shadow.OffsetX.Number, shadow.OffsetY.Number, shadow.Blur.Number, shadow.Spread.Number });
        Assert.Equal(20, ((Css.LinearGradient)a[Css.CssProperty.BackgroundImage].Data!).Stops[0].Position.Number);
        Assert.Equal(32, a.FontSize);
        Assert.Equal(40, a[Css.CssProperty.LineHeight].Number);
        Assert.Equal(2, a[Css.CssProperty.LetterSpacing].Number);
        Css.CssValue[] matrix = ((Css.TransformList)b[Css.CssProperty.Transform].Data!).Functions[0].Arguments;
        Assert.Equal([1f, 0, 0, 1, 10, 12], matrix.Select(m => m.Number));
        Assert.Equal(30, ((Css.TransformList)b[Css.CssProperty.Transform].Data!).Functions[1].Arguments[0].Number);
    }

    /// <summary>A change of ratio restyles the whole document: the list equals a fresh view's at the new ratio, and at 1 again a fresh view's at 1.</summary>
    [Fact]
    public void AChangeOfRatioPaintsWhatAFreshViewDoes()
    {
        const string Page = "11-transforms";
        (DocumentView view, float width, float height) = IncrementalTests.View(Page);
        string atOne = DisplayListDump.Write(view.List, TextPorts.Vendored);
        view.DeviceScale = 2;
        Assert.Equal(ViewChange.LaidOut, view.Update(width * 2, height * 2));
        (DocumentView fresh, _, _) = IncrementalTests.View(Page, ratio: 2);
        Assert.Equal(DisplayListDump.Write(fresh.List, TextPorts.Vendored), DisplayListDump.Write(view.List, TextPorts.Vendored));
        view.DeviceScale = 1;
        view.Update(width, height);
        Assert.Equal(atOne, DisplayListDump.Write(view.List, TextPorts.Vendored));
    }
}
