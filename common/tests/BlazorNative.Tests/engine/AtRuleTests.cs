using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary><c>@layer</c>, <c>@supports</c> and the logical properties (Web-Pages-Plan.md WE9), as GitHub's Primer sheets use them.</summary>
[Collection(TextPorts.Collection)]
public class AtRuleTests
{
    private static Element Load(string css, out DocumentView view)
    {
        (Document document, view) = MarkupPage.Load($"""
            <!DOCTYPE html>
            <html><head><style>{css}</style></head>
            <body><div id="a" class="box"></div></body></html>
            """);
        view.Update(800, 600);
        return Tree.ById(document, "a");
    }

    /// <summary>A layered rule loses to an unlayered one whatever its specificity (CSS Cascade 5 §6.4); layers among themselves tie (Tech-Debt E31).</summary>
    [Fact]
    public void LayeredRulesApplyBelowUnlayeredOnes()
    {
        Element a = Load("""
            @layer base, theme;
            @layer base { #a.box { width: 10px } div { height: 10px } }
            div { width: 20px }
            @layer theme { @media (min-width: 1px) { #a { height: 30px } } }
            """, out _);
        Assert.Equal((20f, 30f), (a.Style!.Width.Number, a.Style!.Height.Number));
    }

    [Theory]
    [InlineData("(display: flex)", true)]
    [InlineData("(display: no-such-display)", false)]
    [InlineData("(--brand: red)", true)]
    [InlineData("not (display: no-such-display)", true)]
    [InlineData("(display: flex) and (no-such-property: 1)", false)]
    [InlineData("(no-such-property: 1) or (width: 1px)", true)]
    [InlineData("selector(:is(p, div))", true)]
    [InlineData("selector(p:::nope)", false)]
    [InlineData("font-tech(color-COLRv1)", false)]
    public void SupportsKeepsItsRulesWhenItsConditionHolds(string condition, bool holds)
    {
        Element a = Load($"#a {{ width: 10px }} @supports {condition} {{ #a {{ width: 50px }} }}", out _);
        Assert.Equal(holds ? 50f : 10f, a.Style!.Width.Number);
    }

    [Fact]
    public void LogicalPropertiesMapToPhysicalOnesLeftToRight()
    {
        Element a = Load("""
            #a { padding-inline: 1px 2px; padding-block: 3px; margin-inline-start: 5px; margin-block-end: 6px;
                 inline-size: 70px; max-block-size: 40px; block-size: 80px; border-block-end: 4px solid; border-inline-start-width: 7px; border-inline-start-style: dashed }
            """, out _);
        Assert.Equal((1f, 2f, 3f, 3f), (a.Style!.PaddingLeft.Number, a.Style!.PaddingRight.Number, a.Style!.PaddingTop.Number, a.Style!.PaddingBottom.Number));
        Assert.Equal((5f, 6f), (a.Style!.MarginLeft.Number, a.Style!.MarginBottom.Number));
        Assert.Equal((70f, 80f, 40f), (a.Style!.Width.Number, a.Style!.Height.Number, a.Style!.MaxHeight.Number));
        Assert.Equal((4f, 7f), (a.Style!.BorderBottomWidth.Number, a.Style!.BorderLeftWidth.Number));
    }
}
