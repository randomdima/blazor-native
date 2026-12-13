using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>Floats apart from the reference pages (Web-Pages-Plan.md WE13): a float inside an inline box, and a style change making and unmaking one.</summary>
[Collection(TextPorts.Collection)]
public class FloatTests
{
    /// <summary>
    /// A float inside an inline box goes to the block container around it, after the inline box (Tech-Debt E33): Wikipedia's
    /// sidebar table sits in a <c>span</c> and would otherwise be an atom on a line of its own, pushing the text below.
    /// </summary>
    [Fact]
    public void AFloatInsideAnInlineBoxFloatsInItsBlockContainer()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; width: 400px; } #f { float: right; width: 100px; height: 100px; }</style></head>
            <body><div id="c"><span><span id="f"></span></span><p id="p">text beside the float</p></div></body></html>
            """);
        view.Update(800, 600);
        LayoutRect f = view.Layout.BoxOf(document.GetElementById("f")!);
        LayoutRect p = view.Layout.BoxOf(document.GetElementById("p")!);
        Assert.Equal((300 * 64, 16 * 64), (f.X, f.Y));                    // the paragraph's margin collapses through the container
        Assert.True(p.Y < 100 * 64, "the paragraph starts beside the float, not below it");
    }

    [Fact]
    public void AStyleChangeMakesAndUnmakesAFloat()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; width: 400px; } #a { width: 100px; height: 50px; } .f { float: right; }</style></head>
            <body><div id="a"></div><div id="b">after</div></body></html>
            """);
        view.Update(800, 600);
        Element a = document.GetElementById("a")!, b = document.GetElementById("b")!;
        Assert.Equal(50 * 64, view.Layout.BoxOf(b).Y);
        a.SetAttribute("class", "f");
        view.Update(800, 600);
        Assert.Equal((300 * 64, 0), (view.Layout.BoxOf(a).X, view.Layout.BoxOf(b).Y));
        a.SetAttribute("class", "");
        view.Update(800, 600);
        Assert.Equal((0, 50 * 64), (view.Layout.BoxOf(a).X, view.Layout.BoxOf(b).Y));
    }

    /// <summary>A long paragraph beside a float starts beside it: only a first piece too wide for the space moves a line below (Wikipedia's article text beside its infobox).</summary>
    [Fact]
    public void ALongParagraphStartsBesideAFloat()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; width: 600px; font-size: 16px; } #f { float: right; width: 200px; height: 300px; } p { margin: 0; }</style></head>
            <body><div id="f"></div><p id="p">Many words that run on for several lines beside the float and then beyond it, so that the line breaking is
            asked about positions past the end of the first line before the first line is placed beside the float as it should be.</p></body></html>
            """);
        view.Update(800, 600);
        LayoutBox p = view.Layout.Root.Children[0].Children[1];
        Assert.Equal(0, view.Layout.BoxOf(document.GetElementById("p")!).Y);
        Assert.True(p.Height < 300 * 64, "the lines sit beside the float, none pushed below it");
    }
}
