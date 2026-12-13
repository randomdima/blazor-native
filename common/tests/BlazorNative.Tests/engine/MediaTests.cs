using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>@media (Media Queries Level 4's subset): which queries match a viewport, and rules that come and go with its size.</summary>
[Collection(TextPorts.Collection)]
public class MediaTests
{
    private static (CssMedia Media, Diagnostics Diagnostics) Parse(string prelude)
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse($"@media {prelude} {{ p {{ color: red }} }}", "page.css", CssOrigin.Author, new AtomTable(), diagnostics);
        return (Assert.Single(sheet.Media), diagnostics);
    }

    [Theory]
    [InlineData("(max-width: 600px)", true, false)]
    [InlineData("(min-width: 37.5em)", false, true)]
    [InlineData("screen and (min-width: 500px) and (max-width: 1300px)", false, true)]
    [InlineData("(width < 600px)", true, false)]
    [InlineData("(600px <= width)", false, true)]
    [InlineData("(400px < width) and (height >= 500px)", false, true)]
    [InlineData("(orientation: portrait)", true, false)]
    [InlineData("only screen and (orientation: landscape)", false, true)]
    [InlineData("not all and (orientation: portrait)", false, true)]
    [InlineData("print, (max-height: 600px)", false, true)]
    [InlineData("all", true, true)]
    [InlineData("print", false, false)]
    [InlineData("(hover: hover) and (pointer: fine)", true, true)]
    [InlineData("(any-pointer: coarse)", false, false)]
    [InlineData("(forced-colors: active)", false, false)]
    public void AQueryMatchesThePhoneOrTheDesktop(string prelude, bool phone, bool desktop)
    {
        (CssMedia media, Diagnostics diagnostics) = Parse(prelude);
        Assert.Equal(0, diagnostics.Count);
        Assert.Equal(phone, media.Matches(400, 800));
        Assert.Equal(desktop, media.Matches(1200, 600));
    }

    [Theory]
    [InlineData("(scan: interlace)")]
    [InlineData("(min-width: 50%)")]
    [InlineData("screen (min-width: 1px)")]
    [InlineData("(min-width: 1px) or (max-width: 2px)")]
    [InlineData("screen and")]
    public void AQueryOutsideTheSubsetIsReportedAndMatchesNothing(string prelude)
    {
        (CssMedia media, Diagnostics diagnostics) = Parse(prelude);
        Assert.Equal(1, diagnostics.Count);
        Assert.False(media.Matches(400, 800));
    }

    /// <summary>A resize step asks every <c>@media</c> whether it still matches (Review-Plan Q4: a closure per query and call).</summary>
    [Fact]
    public void MatchingAllocatesNothing()
    {
        (CssMedia media, _) = Parse("screen and (min-width: 500px) and (max-width: 1300px), (orientation: portrait)");
        int matched = 0;
        for (int i = 0; i < 100; i++)
            matched += media.Matches(400 + i * 10, 800) ? 1 : 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            matched += media.Matches(400 + i, 600) ? 1 : 0;
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(91 + 901, matched);                    // widths up to 1300, or portrait
    }

    /// <summary>
    /// <c>@keyframes</c> in an <c>@media</c> counts only while it matches, a running animation taking the keyframes the new
    /// size gives it (Review-Plan Q4; Chromium 158 keeps the outer keyframes at a size the query does not match).
    /// </summary>
    [Fact]
    public void KeyframesInAMediaRuleCountWhileItMatches()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes fade { from, to { opacity: 0.25 } }
            @media (max-width: 600px) { @keyframes fade { from, to { opacity: 0.75 } } }
            @media (max-width: 600px) { @keyframes only { from, to { opacity: 0.5 } } }
            #a { animation: fade 100s; }
            #b { animation: only 100s; }
            </style></head>
            <body><div id="a"></div><div id="b"></div></body></html>
            """, view => view.Animations.Clock = () => 0);
        Element a = Tree.ById(document, "a"), b = Tree.ById(document, "b");
        view.Update(800, 600);
        Assert.Equal((0.25f, 1f), (a.Style!.Opacity.Number, b.Style!.Opacity.Number));
        view.Update(500, 900);
        Assert.Equal((0.75f, 0.5f), (a.Style!.Opacity.Number, b.Style!.Opacity.Number));
        view.Update(800, 600);
        Assert.Equal((0.25f, 1f), (a.Style!.Opacity.Number, b.Style!.Opacity.Number));
    }

    [Fact]
    public void RulesFollowTheViewportAndKeepTheirPlaceInTheCascade()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            .box { width: 300px; }
            @media (max-width: 600px) { .box { width: 100px; } @media (orientation: landscape) { .box { width: 50px; } } }
            .box.fixed { width: 200px; }
            </style></head>
            <body><div class="box" id="a"></div><div class="box fixed" id="b"></div></body></html>
            """);
        Element a = Tree.ById(document, "a"), b = Tree.ById(document, "b");
        view.Update(800, 600);
        Assert.Equal((300f, 200f), (a.Style!.Width.Number, b.Style!.Width.Number));
        view.Update(500, 900);
        Assert.Equal((100f, 200f), (a.Style!.Width.Number, b.Style!.Width.Number));   // the later, more specific rule still wins
        view.Update(580, 400);
        Assert.Equal(50f, a.Style!.Width.Number);                                      // nested: both must match
        view.Update(1000, 400);
        Assert.Equal(300f, a.Style!.Width.Number);
    }
}
