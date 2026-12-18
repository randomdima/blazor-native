using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>Hit testing (Interaction-Plan.md §4.3): the topmost region in paint order holding a point, clipped as it is painted.</summary>
[Collection(TextPorts.Collection)]
public class HitTestTests
{
    private static (int X, int Y) Middle(LayoutRect box) => ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);

    [Fact]
    public void ThePointFindsTheDeepestBoxThatHoldsIt()
    {
        (Document document, LayoutEngine engine) = ReferencePages.Layout("01-boxes");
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
        (Document document, DocumentView view) = MarkupPage.Load("""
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
        Assert.Same(Tree.ById(document, "high"), list.HitTest(75, 50).Element);          // both cover it: the higher z-index wins, though earlier
        Assert.Same(Tree.ById(document, "low"), list.HitTest(120, 50).Element);
        Assert.Same(Tree.ById(document, "wide"), list.HitTest(40, 155).Element);
        Assert.NotSame(Tree.ById(document, "wide"), list.HitTest(100, 155).Element);     // outside its parent's overflow clip
        Assert.Same(Tree.ById(document, "under"), list.HitTest(250, 200).Element);       // through pointer-events: none
        Assert.Same(Tree.ById(document, "under"), list.HitTest(310, 160).Element);       // and through a hidden box
    }

    [Fact]
    public void LayersInsidePositionedBoxesWithZIndexAutoStackWithTheirContext()
    {
        // A dialog's overlay pattern: the dialog inside a positioned app (z-index auto, an inline wrapper, an inline-block),
        // the backdrop a later sibling one z-index lower. CSS 2.2 Appendix E: the app makes no stacking context, so its
        // positioned descendants stack in the root's, and the dialog is above the backdrop, as in Chromium.
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            #app { position: absolute; top: 0; left: 0; width: 600px; height: 300px; }
            #dialog { position: fixed; top: 20px; left: 40px; width: 200px; height: 100px; z-index: 12; }
            #badge { display: inline-block; width: 100px; height: 40px; }
            #pin { position: relative; z-index: 12; width: 50px; height: 20px; }
            #backdrop { position: fixed; inset: 0; z-index: 11; }
            #above { position: absolute; top: 200px; left: 400px; width: 50px; height: 50px; z-index: 13; }
            #fixed { position: fixed; top: 200px; left: 380px; width: 100px; height: 80px; }
            #inside { position: absolute; top: 0; left: 0; width: 100px; height: 80px; z-index: 99; }
            </style></head>
            <body><div id="app">text <span><div id="dialog"></div></span><div id="badge"><div id="pin"></div></div></div>
            <div id="backdrop"></div><div id="above"></div><div id="fixed"><div id="inside"></div></div></body></html>
            """);
        DisplayList list = view.List;
        Assert.Same(Tree.ById(document, "dialog"), list.HitTest(100, 60).Element);
        LayoutRect pin = view.Layout.BoxOf(Tree.ById(document, "pin"));
        Assert.Same(Tree.ById(document, "pin"), list.HitTest(pin.X / 64 + 2, pin.Y / 64 + 2).Element);   // out of an inline-block
        Assert.Same(Tree.ById(document, "backdrop"), list.HitTest(300, 60).Element);
        // A fixed box makes a stacking context whatever its z-index: its child's 99 counts only inside it.
        Assert.Same(Tree.ById(document, "above"), list.HitTest(420, 220).Element);
    }

    [Fact]
    public void TextIsHitAsItsElementAndSaysSo()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } p { margin: 0; width: 300px; }</style></head>
            <body><p id="p">Words <span id="s">in a span</span></p></body></html>
            """);
        HitResult overText = view.List.HitTest(5, 8);
        Assert.Same(Tree.ById(document, "p"), overText.Element);
        Assert.True(overText.OverText);
        HitResult past = view.List.HitTest(290, 8);
        Assert.Same(Tree.ById(document, "p"), past.Element);
        Assert.False(past.OverText);
        LayoutRect span = view.Layout.BoxOf(Tree.ById(document, "s"));
        Assert.Same(Tree.ById(document, "s"), view.List.HitTest(span.X / 64 + 3, 8).Element);
    }

    [Fact]
    public void ATransformedBoxIsHitWhereItIsDrawn()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } #bar { margin: 100px 0 0 100px; width: 200px; height: 20px; transform: rotate(90deg); }</style></head>
            <body><div id="bar"></div></body></html>
            """);
        Element bar = Tree.ById(document, "bar");
        // 200 x 20 at (100, 100), turned about its centre (200, 110): it now stands from y 10 to 210 at x 190 to 210.
        Assert.Same(bar, view.List.HitTest(200, 30).Element);
        Assert.NotSame(bar, view.List.HitTest(120, 110).Element);
    }

    /// <summary>Flex items paint, and so are hit, in order-modified document order (Flexbox 1 §5.4); a change of <c>order</c> lays them out again.</summary>
    [Fact]
    public void FlexItemsAreHitInTheirOrder()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; display: flex; } div { width: 100px; height: 50px; margin-right: -50px; }</style></head>
            <body><div id="a" style="order: 1"></div><div id="b"></div></body></html>
            """);
        Element a = Tree.ById(document, "a"), b = Tree.ById(document, "b");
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
        (Document document, DocumentView view) = MarkupPage.Load("""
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
        Element round = Tree.ById(document, "roundFill");
        // Outside a curve nothing is hit: Interaction takes the root there, as Chromium's elementFromPoint gives html.
        Assert.Null(list.HitTest(5, 5).Element);                            // 63 px from the corner's centre (50, 50), radius 50
        Assert.Same(round, list.HitTest(20, 20).Element);                   // 42 px from it
        Assert.Same(round, list.HitTest(2, 50).Element);
        Assert.Null(list.HitTest(94, 94).Element);

        // 50% of 200 × 100: radii 100 × 50, so (205, 3), which a circle of 50 would hold, is outside the curve.
        Element oval = Tree.ById(document, "ovalFill");
        Assert.Null(list.HitTest(160, 10).Element);
        Assert.Null(list.HitTest(205, 3).Element);
        Assert.Same(oval, list.HitTest(190, 20).Element);
        Assert.Null(list.HitTest(340, 90).Element);

        // A rounded clip inside another: each clips its own corners.
        Element deep = Tree.ById(document, "deep");
        Assert.Null(list.HitTest(5, 155).Element);                          // the outer's top left
        Assert.Same(Tree.ById(document, "outer"), list.HitTest(94, 244).Element); // the inner's bottom right, in the outer's square corner
        Assert.Same(deep, list.HitTest(50, 200).Element);

        // Content transformed inside a rounded clip is still clipped by its corners.
        Element scaled = Tree.ById(document, "scaled");
        Assert.Null(list.HitTest(155, 155).Element);
        Assert.Same(scaled, list.HitTest(200, 200).Element);

        // A rounded clip under its box's transform: the top left corner, turned, is at the bottom right.
        Element turned = Tree.ById(document, "turnedFill");
        Assert.Null(list.HitTest(395, 245).Element);
        Assert.Same(turned, list.HitTest(305, 155).Element);
        Assert.Same(turned, list.HitTest(395, 155).Element);
    }

    [Fact]
    public void ARoundedBoxsCornersHitWhatIsUnderThem()
    {
        // Chromium's elementFromPoint gives the same for each point (CSS Backgrounds 3 §5.3).
        (Document document, DocumentView view) = MarkupPage.Load("""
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
        Element parent = Tree.ById(document, "parent"), round = Tree.ById(document, "round");
        Assert.Same(parent, list.HitTest(5, 5).Element);
        Assert.Same(round, list.HitTest(20, 20).Element);
        Assert.Same(round, list.HitTest(2, 50).Element);
        Assert.Same(parent, list.HitTest(94, 94).Element);

        // Radii 100 × 50: (205, 3), which a circle of 50 would hold, is outside the curve.
        Element oval = Tree.ById(document, "oval");
        Assert.Same(parent, list.HitTest(160, 10).Element);
        Assert.Same(parent, list.HitTest(205, 3).Element);
        Assert.Same(oval, list.HitTest(190, 20).Element);
        Assert.Same(parent, list.HitTest(340, 90).Element);

        // The shape is the box's own: a child overflowing it, unclipped, is hit in its corners.
        Element child = Tree.ById(document, "child");
        Assert.Same(child, list.HitTest(5, 155).Element);
        Assert.Same(child, list.HitTest(98, 248).Element);

        // Under its own transform: the top left corner, turned, is at the bottom right.
        Element turned = Tree.ById(document, "turned");
        Assert.Same(parent, list.HitTest(245, 245).Element);
        Assert.Same(turned, list.HitTest(155, 155).Element);
    }

    [Fact]
    public void AnInlineBoxsPiecesAreShapedByTheirRadii()
    {
        // Chromium's elementFromPoint gives the same for each point. Under box-decoration-break: slice only a wrapped box's
        // outer corners are rounded: its first piece's left ones, its last piece's right ones (CSS Fragmentation 3 §5.4).
        (Document document, DocumentView view) = MarkupPage.Load("""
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
        Element p1 = Tree.ById(document, "p1"), one = Tree.ById(document, "one");
        Assert.Same(p1, list.HitTest(16, 8).Element);
        Assert.Same(p1, list.HitTest(100, 8).Element);
        Assert.Same(p1, list.HitTest(16, 51).Element);
        Assert.Same(p1, list.HitTest(100, 51).Element);
        Assert.Same(one, list.HitTest(21, 13).Element);
        Assert.Same(one, list.HitTest(95, 46).Element);

        Element p2 = Tree.ById(document, "p2"), wrap = Tree.ById(document, "wrap");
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

    /// <summary>CSSOM View's <c>elementsFromPoint</c> (Web-Pages-Plan WE25): every element painted at the point, topmost first, each once.</summary>
    [Fact]
    public void EveryElementAtAPointIsListedTopmostFirst()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            #outer { width: 200px; height: 100px; }
            #inner { width: 100px; height: 50px; }
            #over { position: absolute; left: 50px; top: 10px; width: 20px; height: 20px; }
            #glass { position: absolute; left: 50px; top: 10px; width: 20px; height: 20px; pointer-events: none; }
            </style></head>
            <body><div id="outer"><div id="inner">text</div></div><div id="over"></div><div id="glass"></div></body></html>
            """);
        var hits = new List<Element>();
        view.ElementsAt(60, 20, hits);
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        Assert.Equal([Tree.ById(document, "over"), Tree.ById(document, "inner"), Tree.ById(document, "outer"), body, document.DocumentElement], hits);
        hits.Clear();
        view.ElementsAt(-1, 20, hits);
        Assert.Empty(hits);
    }

    /// <summary>A hit test between frames sees what changed since the last one, and the next update still reports the repaint, so the renderer takes the new list.</summary>
    [Fact]
    public void EnsurePaintedLetsAHitTestSeeAChangeBeforeTheNextFrame()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } div { width: 100px; height: 50px; }</style></head>
            <body><div id="a"></div><div id="b"></div></body></html>
            """);
        Element a = Tree.ById(document, "a"), b = Tree.ById(document, "b");
        a.SetAttribute(document.Atoms.Intern("style"), "height: 0");
        Assert.Same(a, view.List.HitTest(10, 10).Element);                       // the list as last painted
        view.EnsurePainted();
        Assert.Same(b, view.List.HitTest(10, 10).Element);
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal(ViewChange.None, view.Update(400, 300));
    }

    /// <summary>CSSOM View's caret position from a point (WE25): the nearest boundary in the text of the element hit, or in a text control's value.</summary>
    [Fact]
    public void ATextPositionIsFoundAtAPointInTextAndInAControl()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; font: 16px monospace; } p { margin: 0; width: 300px; height: 20px; } textarea { display: block; width: 200px; height: 60px; font: 16px monospace; padding: 0; border: 0; }</style></head>
            <body><p id="one">abcdef</p><p id="two">ghijkl</p><textarea id="t">xyz
            second</textarea></body></html>
            """);
        TextNode one = (TextNode)Tree.ById(document, "one").FirstChild!, two = (TextNode)Tree.ById(document, "two").FirstChild!;
        LayoutRect first = view.Layout.BoxOf(Tree.ById(document, "one"));
        TextPosition? atStart = view.TextPositionAt(1, first.Y / 64 + 5);
        Assert.Equal(new TextPosition(one, 0), atStart);
        TextPosition? pastEnd = view.TextPositionAt(250, first.Y / 64 + 5);
        Assert.Equal(new TextPosition(one, 6), pastEnd);
        // Within the second paragraph, the point over the first one finds the second's text.
        Assert.Equal(two, view.TextPositionAt(250, first.Y / 64 + 5, Tree.ById(document, "two"))?.Node);
        Assert.Null(view.TextPositionAt(5, 5, Tree.ById(document, "t")));

        FormControl control = FormControl.Of(Tree.ById(document, "t"))!;
        LayoutRect area = view.Layout.BoxOf(control.Element);
        Assert.Equal(0, view.ControlPositionAt(control, area.X / 64 + 1, area.Y / 64 + 5));
        Assert.Equal(3, view.ControlPositionAt(control, area.X / 64 + 150, area.Y / 64 + 5));      // past the first line's end
        Assert.Equal(control.Value.Length, view.ControlPositionAt(control, area.X / 64 + 190, area.Y / 64 + 55));
    }

    /// <summary>Text's rectangles as painted (WE25, the DOM's <c>Range.getClientRects</c>): one per line a span crosses, and a caret's place with no width.</summary>
    [Fact]
    public void TextRectanglesFollowTheGlyphsOnEachLine()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; font: 16px monospace; } p { margin: 0; width: 60px; }</style></head>
            <body><p id="p">aaaa bbbb</p></body></html>
            """);
        TextNode text = (TextNode)Tree.ById(document, "p").FirstChild!;
        var rects = new List<(float X, float Y, float Width, float Height)>();
        view.TextRects(text, 1, 3, rects);
        (float x, float y, float width, float height) = Assert.Single(rects);
        float advance = width / 2;
        Assert.True(advance > 5 && advance < 15, $"{advance}");
        Assert.Equal(advance, x, 0.05);
        Assert.Equal(0, y);
        Assert.True(height > 10);

        rects.Clear();
        view.TextRects(text, 2, 7, rects);                                           // over the wrap: two lines
        Assert.Equal(2, rects.Count);
        Assert.True(rects[1].Y >= height);

        rects.Clear();
        view.TextRects(text, 4, 4, rects);
        Assert.Equal(0, Assert.Single(rects).Width);
        Assert.Equal(4 * advance, rects[0].X, 0.05);
    }
}
