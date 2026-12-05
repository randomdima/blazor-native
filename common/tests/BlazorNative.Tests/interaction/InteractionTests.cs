using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>Pointer interaction (Interaction-Plan.md U3.1): hover and active chains, state invalidation, click targets and the cursor.</summary>
[Collection(TextPorts.Collection)]
public class InteractionTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        .card { width: 200px; height: 100px; background-color: #eeeeee; }
        .card:hover, .card.hovered { background-color: #3366cc; }
        .card:hover .label, .card.hovered .label { color: #ffffff; }
        .button:active { background-color: #ff0000; }
        .tip:hover + .note { color: #00aa00; }
        .box:hover { background-color: #cc6633; }
        .box { width: 60px; } .box p { margin: 0; height: 10px; }
        .button { width: 80px; height: 30px; }
        .note, .tip { width: 100px; height: 20px; }
        </style></head>
        <body><div class="card" id="card"><p class="label" id="label">Label text</p><div class="button" id="button"></div></div>
        <div class="tip" id="tip"></div><div class="note" id="note">note</div><div id="plain" style="height: 50px"></div><a href="next.html" id="link">a link</a><div class="box" id="box"><p>one</p><p>two</p></div></body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events) Setup()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        interaction.Dispatched += events.Add;
        return (document, view, interaction, events);
    }

    private static (int X, int Y) Inside(DocumentView view, Element element)
    {
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        return (box.X / 64 + 2, box.Y / 64 + 2);
    }

    [Fact]
    public void HoverReachesTheChainRestylesWithoutLayoutAndEqualsTheSameStyleWrittenAsAClass()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element card = Tree.ById(document, "card"), label = Tree.ById(document, "label");
        (int x, int y) = Inside(view, label);
        interaction.PointerMove(x, y);
        Assert.Same(label, interaction.Hovered);
        Assert.True(label.State.HasFlag(ElementState.Hover) && card.State.HasFlag(ElementState.Hover) && document.DocumentElement!.State.HasFlag(ElementState.Hover));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));

        (Document classed, DocumentView classedView) = MarkupPage.Load(Markup);
        Tree.ById(classed, "card").SetAttribute(classed.Atoms.Intern("class"), "card hovered");
        classedView.Update(400, 300);
        Assert.Equal(DisplayListDump.Write(classedView.List, TextPorts.Vendored), DisplayListDump.Write(view.List, TextPorts.Vendored));

        interaction.PointerMove(390, 290);                             // the canvas: only the root is hovered
        Assert.False(card.State.HasFlag(ElementState.Hover));
        Assert.True(document.DocumentElement!.State.HasFlag(ElementState.Hover));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
    }

    [Fact]
    public void AStateChangeRestylesOnlyWhatASelectorCanNowMatch()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        int styled = view.Style.ElementsStyled;
        (int x, int y) = Inside(view, Tree.ById(document, "plain"));
        interaction.PointerMove(x, y);                                 // no rule tests :hover on it or its ancestors' compounds
        Assert.Equal(ViewChange.None, view.Update(400, 300));
        Assert.Equal(styled, view.Style.ElementsStyled);

        (x, y) = Inside(view, Tree.ById(document, "box"));
        interaction.PointerMove(x, y);                                 // .box:hover, tested on its subject only: the box, not its children
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(styled += 1, view.Style.ElementsStyled);

        (x, y) = Inside(view, Tree.ById(document, "tip"));
        interaction.PointerMove(x, y);                                 // the box again; .tip:hover + .note: the next sibling restyles, the tip needs nothing
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(styled + 2, view.Style.ElementsStyled);
        Assert.Equal(0x00AA00FFu, Colour(Tree.ById(document, "note").Style.Color));
    }

    [Fact]
    public void ActiveFollowsThePrimaryButtonAndAClickGoesToTheCommonAncestor()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element button = Tree.ById(document, "button"), label = Tree.ById(document, "label"), card = Tree.ById(document, "card");
        (int x, int y) = Inside(view, button);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        Assert.True(button.State.HasFlag(ElementState.Active) && card.State.HasFlag(ElementState.Active));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        (int lx, int ly) = Inside(view, label);
        interaction.PointerUp(Interaction.PrimaryButton, lx, ly);
        Assert.False(button.State.HasFlag(ElementState.Active));
        Assert.Equal([UiEventType.PointerDown, UiEventType.PointerUp, UiEventType.Click], events.Where(e => e.Type is UiEventType.PointerDown or UiEventType.PointerUp or UiEventType.Click).Select(e => e.Type));
        Assert.Same(card, events.Single(e => e.Type == UiEventType.Click).Target);

        events.Clear();
        interaction.PointerDown(2, x, y);                              // a secondary button activates nothing and clicks nothing
        interaction.PointerUp(2, x, y);
        Assert.False(button.State.HasFlag(ElementState.Active));
        Assert.Equal([UiEventType.PointerDown, UiEventType.PointerUp], events.Where(e => e.Type is UiEventType.PointerDown or UiEventType.PointerUp or UiEventType.Click).Select(e => e.Type));
    }

    [Fact]
    public void RemovingTheHoveredOrPressedElementLeavesNoStateOnItsFormerAncestors()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element card = Tree.ById(document, "card"), label = Tree.ById(document, "label"), button = Tree.ById(document, "button");
        (int x, int y) = Inside(view, label);
        interaction.PointerMove(x, y);
        card.RemoveChild(label);
        view.Update(400, 300);
        (int px, int py) = Inside(view, Tree.ById(document, "plain"));
        interaction.PointerMove(px, py);
        Assert.False(card.State.HasFlag(ElementState.Hover));
        Assert.False(label.State.HasFlag(ElementState.Hover));
        Assert.True(document.DocumentElement!.State.HasFlag(ElementState.Hover));
        view.Update(400, 300);
        Assert.Equal(0xEEEEEEFFu, Colour(card.Style.BackgroundColor));

        (x, y) = Inside(view, button);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        card.RemoveChild(button);
        view.Update(400, 300);
        interaction.PointerUp(Interaction.PrimaryButton, px, py);
        Assert.False(card.State.HasFlag(ElementState.Active));
        Assert.False(document.DocumentElement!.State.HasFlag(ElementState.Active));
    }

    [Fact]
    public void TheCursorFollowsTheHoveredElementsCursorProperty()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        HitResult text = default;
        int tx = 0, ty = 0;
        for (tx = 0; tx < 200 && !(text = view.List.HitTest(tx, ty = Inside(view, Tree.ById(document, "label")).Y + 4)).OverText; tx++)
        {
        }
        interaction.PointerMove(tx, ty);
        Assert.Equal(CssKeywords.Text, interaction.Cursor);
        (int x, int y) = Inside(view, Tree.ById(document, "button"));
        interaction.PointerMove(x, y);
        Assert.Equal(CssKeywords.Default, interaction.Cursor);
        (x, y) = Inside(view, Tree.ById(document, "link"));
        interaction.PointerMove(x + 2, y + 4);
        Assert.Equal(CssKeywords.Pointer, interaction.Cursor);
    }

    /// <summary>
    /// A <c>cursor</c> with images (Mirror-Plan.md N9): the keyword after them is the cursor, <c>auto</c> resolved as
    /// always, and the images are inherited with it; an element with a keyword alone names none.
    /// </summary>
    [Fact]
    public void ACursorsImagesComeWithItsKeyword()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>
            body { margin: 0; } div { width: 200px; height: 40px; }
            #tab { cursor: url(bn-cursor:tab) 1 2, auto; }
            </style></head><body><div id="tab"><p style="margin: 0">Some text</p></div><div id="plain" style="cursor: move"></div></body></html>
            """);
        var interaction = new Interaction(view, view.Style);
        (int x, int y) = Inside(view, Tree.ById(document, "tab"));
        interaction.PointerMove(x + 150, y + 30);
        Assert.Equal(CssKeywords.Default, interaction.Cursor);
        CursorList images = Assert.IsType<CursorList>(interaction.CursorImages);
        Assert.Equal([new CursorUrl("bn-cursor:tab", 1, 2)], images.Images);
        int tx = 0, ty = y + 4;
        while (tx < 200 && !view.List.HitTest(tx, ty).OverText)
            tx++;
        interaction.PointerMove(tx, ty);
        Assert.Equal(CssKeywords.Text, interaction.Cursor);                                 // auto over the paragraph's text
        Assert.Equal(images, interaction.CursorImages);                                     // inherited by the paragraph
        (x, y) = Inside(view, Tree.ById(document, "plain"));
        interaction.PointerMove(x, y);
        Assert.Equal(CssKeywords.Move, interaction.Cursor);
        Assert.Null(interaction.CursorImages);
    }

    private static uint Colour(CompactValue value) => value.Rgba;
}
