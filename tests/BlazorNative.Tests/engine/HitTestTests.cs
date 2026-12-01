using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>Hit testing (Interaction-Plan.md §4.3): the topmost region in paint order holding a point, clipped as it is painted.</summary>
[Collection(TextPorts.Collection)]
public class HitTestTests
{
    /// <summary>A document from markup, styled, laid out at 400×300 and painted.</summary>
    internal static (Document Document, DocumentView View) Page(string markup, Action<DocumentView> before = null)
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
        Assert.True(diagnostics.Errors == 0, string.Join("\n", diagnostics));
        var view = new DocumentView(document, new StyleEngine(atoms, sheets, 400, 300, diagnostics), new LayoutEngine(TextPorts.Vendored, diagnostics));
        before?.Invoke(view);
        view.Update(400, 300);
        return (document, view);
    }

    internal static Element ById(Document document, string id)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Single(e => e.Id == document.Atoms.Intern(id));

    private static (int X, int Y) Middle(LayoutRect box) => ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);

    [Fact]
    public void ThePointFindsTheDeepestBoxThatHoldsIt()
    {
        (Document document, LayoutEngine engine) = LayoutTests.Layout("01-boxes");
        var list = new DisplayList();
        new Painter(engine).Paint(list);
        Element html = document.DocumentElement!;
        Element body = html.FirstElementChild!.NextElementSibling!;
        Element fixedBox = body.FirstElementChild!;
        Element boxed = fixedBox.NextElementSibling!.NextElementSibling!;
        Element inner = boxed.FirstElementChild!;

        (int x, int y) = Middle(engine.BoxOf(fixedBox));
        Assert.Same(fixedBox, list.HitTest(x, y).Element);
        (x, y) = Middle(engine.BoxOf(inner));
        Assert.Same(inner, list.HitTest(x, y).Element);
        LayoutRect boxedBox = engine.BoxOf(boxed);
        Assert.Same(boxed, list.HitTest(boxedBox.X / 64 + 1, boxedBox.Y / 64 + 1).Element);     // its padding, outside the inner box
        Assert.Same(html, list.HitTest(2, 2).Element);                                         // in the body's margin

        Element relative = body.FirstElementChild!;
        while (relative.NextElementSibling is { } next)
            relative = next;
        LayoutRect moved = engine.BoxOf(relative);
        Assert.Same(relative, list.HitTest(moved.X / 64 + 2, moved.Y / 64 + 2).Element);
        Assert.NotSame(relative, list.HitTest(moved.X / 64 - 1, moved.Y / 64 + 2).Element);    // where it would be unmoved, 30 px left
    }

    [Fact]
    public void StackingOrderClipsAndPointerEventsDecideWhatIsHit()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            .layer { position: absolute; top: 0; width: 100px; height: 100px; }
            #high { left: 0; z-index: 2; }
            #low { left: 50px; z-index: 1; }
            #clip { position: absolute; top: 150px; left: 0; width: 50px; height: 50px; overflow: hidden; }
            #wide { width: 200px; height: 20px; }
            #glass { position: absolute; top: 150px; left: 200px; width: 100px; height: 100px; pointer-events: none; }
            #ghost { position: absolute; top: 150px; left: 300px; width: 50px; height: 50px; visibility: hidden; }
            #under { position: absolute; top: 150px; left: 200px; width: 150px; height: 100px; z-index: -1; }
            </style></head>
            <body><div class="layer" id="high"></div><div class="layer" id="low"></div>
            <div id="clip"><div id="wide"></div></div><div id="under"></div><div id="glass"></div><div id="ghost"></div></body></html>
            """);
        DisplayList list = view.List;
        Assert.Same(ById(document, "high"), list.HitTest(75, 50).Element);          // both cover it: the higher z-index wins, though earlier
        Assert.Same(ById(document, "low"), list.HitTest(120, 50).Element);
        Assert.Same(ById(document, "wide"), list.HitTest(40, 155).Element);
        Assert.NotSame(ById(document, "wide"), list.HitTest(100, 155).Element);     // outside its parent's overflow clip
        Assert.Same(ById(document, "under"), list.HitTest(250, 200).Element);       // through pointer-events: none
        Assert.Same(ById(document, "under"), list.HitTest(310, 160).Element);       // and through a hidden box
    }

    [Fact]
    public void TextIsHitAsItsElementAndSaysSo()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } p { margin: 0; width: 300px; }</style></head>
            <body><p id="p">Words <span id="s">in a span</span></p></body></html>
            """);
        HitResult overText = view.List.HitTest(5, 8);
        Assert.Same(ById(document, "p"), overText.Element);
        Assert.True(overText.OverText);
        HitResult past = view.List.HitTest(290, 8);
        Assert.Same(ById(document, "p"), past.Element);
        Assert.False(past.OverText);
        LayoutRect span = view.Layout.BoxOf(ById(document, "s"));
        Assert.Same(ById(document, "s"), view.List.HitTest(span.X / 64 + 3, 8).Element);
    }

    [Fact]
    public void ATransformedBoxIsHitWhereItIsDrawn()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } #bar { margin: 100px 0 0 100px; width: 200px; height: 20px; transform: rotate(90deg); }</style></head>
            <body><div id="bar"></div></body></html>
            """);
        Element bar = ById(document, "bar");
        // 200 x 20 at (100, 100), turned about its centre (200, 110): it now stands from y 10 to 210 at x 190 to 210.
        Assert.Same(bar, view.List.HitTest(200, 30).Element);
        Assert.NotSame(bar, view.List.HitTest(120, 110).Element);
    }

    /// <summary>Flex items paint, and so are hit, in order-modified document order (Flexbox 1 §5.4); a change of <c>order</c> lays them out again.</summary>
    [Fact]
    public void FlexItemsAreHitInTheirOrder()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; display: flex; } div { width: 100px; height: 50px; margin-right: -50px; }</style></head>
            <body><div id="a" style="order: 1"></div><div id="b"></div></body></html>
            """);
        Element a = ById(document, "a"), b = ById(document, "b");
        // b comes first at x 0 to 100, a after it at 50 to 150, painted over it.
        Assert.Same(b, view.List.HitTest(25, 25).Element);
        Assert.Same(a, view.List.HitTest(75, 25).Element);

        a.SetAttribute(document.Atoms.Intern("style"), "order: 0");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Same(a, view.List.HitTest(25, 25).Element);
        Assert.Same(b, view.List.HitTest(75, 25).Element);
    }

    [Fact]
    public void ARoundedClipsCornersAreNotHitOutsideTheirCurves()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            .clip { position: absolute; width: 100px; height: 100px; overflow: hidden; }
            .fill { width: 100px; height: 100px; }
            #round { left: 0; top: 0; border-radius: 50px; }
            #oval { left: 150px; top: 0; width: 200px; border-radius: 50%; }
            #oval .fill { width: 200px; }
            #outer { left: 0; top: 150px; border-radius: 50px 0 0 0; }
            #inner { position: static; border-radius: 0 0 50px 0; }
            #scaling { left: 150px; top: 150px; border-radius: 50px; }
            #scaled { transform: scale(1.5); }
            #turned { left: 300px; top: 150px; border-radius: 50px 0 0 0; transform: rotate(180deg); }
            </style></head>
            <body><div class="clip" id="round"><div class="fill" id="roundFill"></div></div>
            <div class="clip" id="oval"><div class="fill" id="ovalFill"></div></div>
            <div class="clip" id="outer"><div class="clip" id="inner"><div class="fill" id="deep"></div></div></div>
            <div class="clip" id="scaling"><div class="fill" id="scaled"></div></div>
            <div class="clip" id="turned"><div class="fill" id="turnedFill"></div></div></body></html>
            """);
        DisplayList list = view.List;
        Element round = ById(document, "roundFill");
        // Outside a curve nothing is hit: Interaction takes the root there, as Chromium's elementFromPoint gives html.
        Assert.Null(list.HitTest(5, 5).Element);                            // 63 px from the corner's centre (50, 50), radius 50
        Assert.Same(round, list.HitTest(20, 20).Element);                   // 42 px from it
        Assert.Same(round, list.HitTest(2, 50).Element);
        Assert.Null(list.HitTest(94, 94).Element);

        // 50% of 200 × 100: radii 100 × 50, so (205, 3), which a circle of 50 would hold, is outside the curve.
        Element oval = ById(document, "ovalFill");
        Assert.Null(list.HitTest(160, 10).Element);
        Assert.Null(list.HitTest(205, 3).Element);
        Assert.Same(oval, list.HitTest(190, 20).Element);
        Assert.Null(list.HitTest(340, 90).Element);

        // A rounded clip inside another: each clips its own corners.
        Element deep = ById(document, "deep");
        Assert.Null(list.HitTest(5, 155).Element);                          // the outer's top left
        Assert.Same(ById(document, "outer"), list.HitTest(94, 244).Element); // the inner's bottom right, in the outer's square corner
        Assert.Same(deep, list.HitTest(50, 200).Element);

        // Content transformed inside a rounded clip is still clipped by its corners.
        Element scaled = ById(document, "scaled");
        Assert.Null(list.HitTest(155, 155).Element);
        Assert.Same(scaled, list.HitTest(200, 200).Element);

        // A rounded clip under its box's transform: the top left corner, turned, is at the bottom right.
        Element turned = ById(document, "turnedFill");
        Assert.Null(list.HitTest(395, 245).Element);
        Assert.Same(turned, list.HitTest(305, 155).Element);
        Assert.Same(turned, list.HitTest(395, 155).Element);
    }

    [Fact]
    public void ARoundedBoxsCornersHitWhatIsUnderThem()
    {
        // Chromium's elementFromPoint gives the same for each point (CSS Backgrounds 3 §5.3).
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            #parent { position: absolute; left: 0; top: 0; width: 400px; height: 300px; }
            #round { position: absolute; left: 0; top: 0; width: 100px; height: 100px; border-radius: 50px; }
            #oval { position: absolute; left: 150px; top: 0; width: 200px; height: 100px; border-radius: 50%; }
            #over { position: absolute; left: 0; top: 150px; width: 100px; height: 100px; border-radius: 50px; }
            #child { width: 150px; height: 150px; margin: -20px 0 0 -20px; }
            #turned { position: absolute; left: 150px; top: 150px; width: 100px; height: 100px; border-radius: 50px 0 0 0; transform: rotate(180deg); }
            </style></head>
            <body><div id="parent"><div id="round"></div><div id="oval"></div><div id="over"><div id="child"></div></div><div id="turned"></div></div></body></html>
            """);
        DisplayList list = view.List;
        Element parent = ById(document, "parent"), round = ById(document, "round");
        Assert.Same(parent, list.HitTest(5, 5).Element);
        Assert.Same(round, list.HitTest(20, 20).Element);
        Assert.Same(round, list.HitTest(2, 50).Element);
        Assert.Same(parent, list.HitTest(94, 94).Element);

        // Radii 100 × 50: (205, 3), which a circle of 50 would hold, is outside the curve.
        Element oval = ById(document, "oval");
        Assert.Same(parent, list.HitTest(160, 10).Element);
        Assert.Same(parent, list.HitTest(205, 3).Element);
        Assert.Same(oval, list.HitTest(190, 20).Element);
        Assert.Same(parent, list.HitTest(340, 90).Element);

        // The shape is the box's own: a child overflowing it, unclipped, is hit in its corners.
        Element child = ById(document, "child");
        Assert.Same(child, list.HitTest(5, 155).Element);
        Assert.Same(child, list.HitTest(98, 248).Element);

        // Under its own transform: the top left corner, turned, is at the bottom right.
        Element turned = ById(document, "turned");
        Assert.Same(parent, list.HitTest(245, 245).Element);
        Assert.Same(turned, list.HitTest(155, 155).Element);
    }

    [Fact]
    public void AnInlineBoxsPiecesAreShapedByTheirRadii()
    {
        // Chromium's elementFromPoint gives the same for each point. Under box-decoration-break: slice only a wrapped box's
        // outer corners are rounded: its first piece's left ones, its last piece's right ones (CSS Fragmentation 3 §5.4).
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; font: 20px/60px sans-serif; }
            p { margin: 0; position: absolute; left: 0; }
            #p1 { top: 0; }
            #p2 { top: 100px; width: 180px; }
            span { padding: 10px 20px; border: 2px solid blue; border-radius: 20px; background: orange; }
            </style></head>
            <body><p id="p1">x <span id="one">word</span></p>
            <p id="p2">x <span id="wrap">aaa bbb ccc ddd eee fff ggg hhh iii</span></p></body></html>
            """);
        DisplayList list = view.List;
        Element p1 = ById(document, "p1"), one = ById(document, "one");
        Assert.Same(p1, list.HitTest(16, 8).Element);
        Assert.Same(p1, list.HitTest(100, 8).Element);
        Assert.Same(p1, list.HitTest(16, 51).Element);
        Assert.Same(p1, list.HitTest(100, 51).Element);
        Assert.Same(one, list.HitTest(21, 13).Element);
        Assert.Same(one, list.HitTest(95, 46).Element);

        Element p2 = ById(document, "p2"), wrap = ById(document, "wrap");
        Assert.Same(p2, list.HitTest(16, 108).Element);
        Assert.Same(wrap, list.HitTest(143, 108).Element);
        Assert.Same(p2, list.HitTest(16, 151).Element);
        Assert.Same(wrap, list.HitTest(143, 151).Element);
        Assert.Same(wrap, list.HitTest(1, 168).Element);
        Assert.Same(wrap, list.HitTest(169, 168).Element);
        Assert.Same(wrap, list.HitTest(1, 211).Element);
        Assert.Same(wrap, list.HitTest(169, 211).Element);
        Assert.Same(wrap, list.HitTest(1, 228).Element);
        Assert.Same(p2, list.HitTest(33, 228).Element);
        Assert.Same(wrap, list.HitTest(1, 271).Element);
        Assert.Same(p2, list.HitTest(33, 271).Element);
        Assert.Same(wrap, list.HitTest(6, 233).Element);
        Assert.Same(wrap, list.HitTest(28, 266).Element);
    }
}
