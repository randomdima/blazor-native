using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// <c>display: contents</c> as Chromium has it (Tech-Debt E23, 53-display-contents.html): its children blockified by the
/// nearest ancestor that makes a box, empty generated boxes making no line, custom elements, and what text inside it hits.
/// </summary>
[Collection(TextPorts.Collection)]
public class DisplayContentsTests
{
    private static string Display(Element element) => GeneratedDisplay(element.Style!, element.Document.Atoms);

    private static string GeneratedDisplay(ComputedStyle style, AtomTable atoms) => ChromiumFormat.Serialize(CssProperty.Display, style[CssProperty.Display], style, false, atoms);

    [Fact]
    public void ChildrenOfContentsInAFlexContainerAreBlockified()
    {
        (Document document, _) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            .flex { display: flex; } .contents { display: contents; } .contents::before { content: "x"; }
            </style></head>
            <body><div class="flex"><div class="contents" id="c"><span id="a">a</span><div class="contents"><b id="b">b</b></div></div></div>
            <div><div class="contents"><span id="plain">p</span></div></div></body></html>
            """);
        Assert.Equal("contents", Display(Tree.ById(document, "c")));
        Assert.Equal("block", Display(Tree.ById(document, "a")));
        Assert.Equal("block", Display(Tree.ById(document, "b")));                  // through two contents elements
        Assert.Equal("block", GeneratedDisplay(Tree.ById(document, "c").BeforeStyle!, document.Atoms));
        Assert.Equal("inline", Display(Tree.ById(document, "plain")));
    }

    /// <summary>The matched-properties cache keys on the box parent: two spans matched alike, one under contents in a flex container.</summary>
    [Fact]
    public void TheCacheKeysOnTheBoxParent()
    {
        (Document document, _) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>.flex { display: flex; } .contents { display: contents; }</style></head>
            <body><div class="flex"><div class="contents"><span id="a">a</span></div></div>
            <div class="flex"><div><span id="b">b</span></div></div>
            <div class="flex"><div class="contents"><span id="c">c</span></div></div></body></html>
            """);
        Assert.Equal("block", Display(Tree.ById(document, "a")));
        Assert.Equal("inline", Display(Tree.ById(document, "b")));
        Assert.Equal("block", Display(Tree.ById(document, "c")));
    }

    [Fact]
    public void ChangingTheBoxParentRestylesTheRightChildren()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            .flex { display: flex; } .contents { display: contents; } .contents::after { content: "x"; }
            </style></head>
            <body><div id="outer"><div id="middle" class="contents"><div id="inner" class="contents"><span id="a">a</span></div></div></div></body></html>
            """);
        Element outer = Tree.ById(document, "outer"), middle = Tree.ById(document, "middle"), a = Tree.ById(document, "a");
        Assert.Equal("inline", Display(a));

        outer.SetAttribute("class", "flex");                   // the flex parent's display changes
        view.Update(400, 300);
        Assert.Equal("block", Display(a));
        Assert.Equal("block", GeneratedDisplay(middle.AfterStyle!, document.Atoms));
        Assert.Equal("block", GeneratedDisplay(Tree.ById(document, "inner").AfterStyle!, document.Atoms));

        middle.SetAttribute("class", "");                      // a contents ancestor makes a box again
        view.Update(400, 300);
        Assert.Equal("block", Display(middle));
        Assert.Equal("inline", Display(a));

        middle.SetAttribute("class", "contents");
        view.Update(400, 300);
        Assert.Equal("block", Display(a));

        outer.SetAttribute("class", "");
        view.Update(400, 300);
        Assert.Equal("inline", Display(a));
        Assert.Equal("inline", GeneratedDisplay(middle.AfterStyle!, document.Atoms));
    }

    /// <summary>
    /// An empty <c>::before</c> or <c>::after</c> makes no line, as an empty inline element does (CSS 2.1 §9.4.2), unless it has
    /// inline edges or is atomic; a list marker does make one, an empty item a line tall (read from Chromium 158).
    /// </summary>
    [Fact]
    public void EmptyGeneratedBoxesMakeNoLineButMarkersDo()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; font: 16px sans-serif; }
            .blocks > div { height: 20px; }
            .before::before { content: ""; } .after::after { content: ""; }
            .padded::before { content: ""; padding: 0 4px; } .atomic::before { content: ""; display: inline-block; }
            ul { margin: 0; }
            </style></head>
            <body><div class="blocks before" id="b"><div></div></div><div class="blocks after" id="a"><div></div></div>
            <div class="before" id="e"></div>
            <div class="blocks padded" id="p"><div></div></div><div class="blocks atomic" id="i"><div></div></div>
            <ul><li id="li"></li></ul></body></html>
            """);
        int Height(string id) => view.Layout.BoxOf(Tree.ById(document, id)).Height / 64;
        Assert.Equal(20, Height("b"));
        Assert.Equal(20, Height("a"));
        Assert.Equal(0, Height("e"));
        Assert.True(Height("p") > 20);
        Assert.True(Height("i") > 20);
        Assert.True(Height("li") > 0);
    }

    [Fact]
    public void CustomElementNamesAreAcceptedSilently()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("<!DOCTYPE html><html><head></head><body><nav-menu><x-a.b-c></x-a.b-c></nav-menu><font-face></font-face><navmenu></navmenu></body></html>", "custom.html", atoms, diagnostics)!;
        Assert.NotNull(document);
        string[] warned = Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()).ToArray();
        Assert.DoesNotContain(warned, w => w.Contains("<nav-menu>", StringComparison.Ordinal) || w.Contains("<x-a.b-c>", StringComparison.Ordinal));
        Assert.Contains(warned, w => w.Contains("<font-face>", StringComparison.Ordinal));     // reserved by HTML
        Assert.Contains(warned, w => w.Contains("<navmenu>", StringComparison.Ordinal));       // no hyphen
    }

    /// <summary>Text directly inside a contents element hits that element, in flow and as a flex item's text, as a click does in Chromium 158.</summary>
    [Fact]
    public void TextInsideContentsHitsTheContentsElement()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; font: 16px sans-serif; } .contents { display: contents; } .flex { display: flex; margin-top: 40px; }</style></head>
            <body><div id="outer"><div class="contents" id="inner">clicktext</div></div>
            <div class="flex"><span class="contents" id="item">flextext</span></div></body></html>
            """);
        Assert.Same(Tree.ById(document, "inner"), view.List.HitTest(10, 8).Element);
        Assert.Same(Tree.ById(document, "item"), view.List.HitTest(10, 66).Element);
    }
}
