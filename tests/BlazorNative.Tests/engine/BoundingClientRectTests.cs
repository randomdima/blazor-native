using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>
/// <see cref="DocumentView.TryGetBoundingClientRect"/>: an element's box through its own and its ancestors' transforms, about
/// their origins and under scroll offsets, as the DOM's <c>getBoundingClientRect</c> (Tech-Debt W23).
/// </summary>
[Collection(TextPorts.Collection)]
public class BoundingClientRectTests
{
    internal const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        div { box-sizing: border-box; }
        .slot { position: absolute; width: 100px; height: 50px; }
        #rot { left: 20px; top: 20px; transform: rotate(30deg); }
        #scl { left: 200px; top: 20px; transform: scale(1.5, 0.5); transform-origin: 0 0; }
        #tr { left: 20px; top: 120px; transform: translate(10px, 20%); }
        #skew { left: 200px; top: 120px; transform: skewX(20deg); }
        #outer { position: absolute; left: 50px; top: 220px; width: 120px; height: 80px; transform: rotate(45deg); transform-origin: 10px 20px; }
        #inner { margin: 10px 0 0 15px; width: 40px; height: 30px; transform: scale(2) translateX(5px); }
        #plain { margin: 5px 0 0 5px; width: 20px; height: 10px; }
        #mat { left: 250px; top: 220px; transform: matrix(1, 0.5, -0.25, 1, 7, -3); transform-origin: 25% 75%; }
        #scroller { position: absolute; left: 20px; top: 360px; width: 150px; height: 100px; overflow: auto; }
        #tall { height: 400px; padding-top: 60px; }
        #spun { width: 60px; height: 30px; transform: rotate(-20deg); }
        #turned { position: absolute; left: 230px; top: 360px; width: 150px; height: 100px; overflow: auto; transform: rotate(10deg) scale(0.8); }
        #tall2 { height: 300px; padding-top: 50px; }
        #inside { width: 50px; height: 20px; }
        </style></head><body>
        <div id="rot" class="slot"></div>
        <div id="scl" class="slot"></div>
        <div id="tr" class="slot"></div>
        <div id="skew" class="slot"></div>
        <div id="outer"><div id="inner"><div id="plain"></div></div></div>
        <div id="mat" class="slot"></div>
        <div id="scroller"><div id="tall"><div id="spun"></div></div></div>
        <div id="turned"><div id="tall2"><div id="inside"></div></div></div>
        </body></html>
        """;

    /// <summary>Headless Chromium 158's <c>getBoundingClientRect()</c> on the same markup, #scroller scrolled by 40 px and #turned by 25.</summary>
    public static TheoryData<string, double, double, double, double> Chromium => new()
    {
        { "rot", 14.198729515075684, -1.6506351232528687, 111.6025390625, 93.30126953125 },
        { "scl", 200, 20, 150, 25 },
        { "tr", 30, 130, 100, 50 },
        { "skew", 190.90074157714844, 120, 118.19850158691406, 50 },
        { "outer", 10.502525329589844, 218.7867889404297, 141.42135620117188, 141.42137145996094 },
        { "inner", 31.715728759765625, 218.7867889404297, 98.99494934082031, 98.99494934082031 },
        { "plain", 67.0710678100586, 225.8578643798828, 42.42640686035156, 42.42640686035156 },
        { "mat", 253.875, 204.5, 112.5, 100 },
        { "spun", 16.678918838500977, 370.6440124511719, 66.64215850830078, 48.71197509765625 },
        { "turned", 238.96560668945312, 360.1888122558594, 132.06878662109375, 99.62237548828125 },
        { "inside", 246.6061248779297, 379.88494873046875, 42.17066955566406, 22.702850341796875 },
    };

    [Theory]
    [MemberData(nameof(Chromium))]
    public void TheBoundsAreTheTransformedBoxsAsChromiumHasThem(string id, double x, double y, double width, double height)
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        view.Scroll.ScrollTo(document.GetElementById("scroller")!, 0, 40);
        view.Scroll.ScrollTo(document.GetElementById("turned")!, 0, 25);
        Assert.True(view.TryGetBoundingClientRect(document.GetElementById(id)!, out var bounds));
        const double tolerance = 0.001;
        Assert.Equal(x, bounds.X, tolerance);
        Assert.Equal(y, bounds.Y, tolerance);
        Assert.Equal(width, bounds.Width, tolerance);
        Assert.Equal(height, bounds.Height, tolerance);
    }

    [Fact]
    public void AnUntransformedBoxKeepsItsClientRect()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        Element tall = document.GetElementById("tall")!;
        Assert.True(view.TryGetClientRect(tall, out var client));
        Assert.True(view.TryGetBoundingClientRect(tall, out var bounds));
        Assert.Equal((client.X / 64f, client.Y / 64f, client.Width / 64f, client.Height / 64f), bounds);
    }

    private const string Inlines = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        p { margin: 0; }
        #wrap { position: absolute; left: 10px; top: 30px; width: 110px; }
        #links { position: absolute; left: 10px; top: 130px; width: 180px; }
        #link { padding: 3px 6px; border: 2px solid; margin: 0 4px; }
        #spin { position: absolute; left: 220px; top: 20px; width: 150px; transform: rotate(30deg); }
        #sc { position: absolute; left: 200px; top: 150px; width: 150px; height: 60px; overflow: auto; }
        .gap { height: 100px; }
        #sc2 { position: absolute; left: 20px; top: 200px; width: 150px; height: 60px; overflow: auto; }
        #fx { position: fixed; left: 220px; top: 240px; width: 150px; height: 50px; overflow: auto; }
        #pinblock { height: 10px; width: 30px; }
        </style></head><body>
        <p id="first">Hello <span id="one">world</span></p>
        <div id="wrap">Some text <span id="three">a span that wraps over three lines or more</span> end</div>
        <div id="links">Go <a id="link" href="#x">to the page</a> now</div>
        <div id="spin">text <span id="inrot">turned</span> here</div>
        <div id="sc"><div class="gap"></div>before <span id="deep">deep down</span> after<div class="gap"></div></div>
        <div id="sc2"><div class="gap"></div>before <span id="seen">scrolled</span> after<div class="gap"></div></div>
        <div id="fx"><div class="gap"></div><div id="pinblock"></div>in <span id="pinned">fixed</span><div class="gap"></div></div>
        </body></html>
        """;

    private static (Document Document, DocumentView View) InlinesPage()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Inlines);
        view.Scroll.ScrollTo(document.GetElementById("sc2")!, 0, 70);
        view.Scroll.ScrollTo(document.GetElementById("fx")!, 0, 80);
        return (document, view);
    }

    /// <summary>
    /// Headless Chromium 158's <c>getBoundingClientRect()</c> on <see cref="Inlines"/>, #sc2 scrolled by 70 px and #fx by 80:
    /// the union of an inline element's pieces (five lines for #three), through an ancestor's transform and scroll offsets.
    /// </summary>
    public static TheoryData<string, double, double, double, double> ChromiumInlines => new()
    {
        { "one", 40.90625, 0, 38.234375, 17 },
        { "three", 10, 30, 92.5, 89 },
        { "link", 39.796875, 125, 96.078125, 27 },
        { "inrot", 252.23182678222656, -1.1770411729812622, 47.79591369628906, 37.40993118286133 },
        { "seen", 69.8125, 230, 55.140625, 17 },
        { "pinblock", 220, 260, 30, 10 },
        { "pinned", 236.90625, 270, 33.796875, 17 },
    };

    [Theory]
    [MemberData(nameof(ChromiumInlines))]
    public void AnInlineElementsBoundsAreItsPiecesAsChromiumHasThem(string id, double x, double y, double width, double height)
    {
        (Document document, DocumentView view) = InlinesPage();
        Assert.True(view.TryGetBoundingClientRect(document.GetElementById(id)!, out var bounds));
        const double tolerance = 0.001;
        Assert.Equal(x, bounds.X, tolerance);
        Assert.Equal(y, bounds.Y, tolerance);
        Assert.Equal(width, bounds.Width, tolerance);
        Assert.Equal(height, bounds.Height, tolerance);
    }

    /// <summary>Chromium 158: <c>scrollIntoView()</c> scrolls #sc to 100, <c>scrollIntoView(false)</c> from 0 to 57.</summary>
    [Theory]
    [InlineData(true, 100, 150)]
    [InlineData(false, 57, 193)]
    public void AnInlineElementScrollsIntoViewAsInChromium(bool start, int scrolled, double y)
    {
        (Document document, DocumentView view) = InlinesPage();
        var interaction = new Interaction(view, view.Style);
        Element deep = document.GetElementById("deep")!;
        interaction.ScrollIntoView(deep, start);
        Assert.Equal((0, scrolled), view.Scroll.Offset(document.GetElementById("sc")!));
        Assert.Equal((0, 0), view.Scroll.Offset(document.DocumentElement!));
        Assert.True(view.TryGetBoundingClientRect(deep, out var bounds));
        Assert.Equal((249.8125f, (float)y, 78.296875f, 17f), bounds);
    }
}
