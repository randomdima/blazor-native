using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>Selecting a document's text outside text controls and copying it (Browser-Requirements.md WR29's pointer and copy part, Tech-Debt W5).</summary>
[Collection(TextPorts.Collection)]
public class SelectionTests
{
    private const uint SelectionColor = 0xB4D5FEFF;

    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; font-size: 16px; } p { margin: 0 0 10px; } .gone { display: none; }</style></head>
        <body><p id="one">Hello   brave
          world</p><p id="two">Second <b>bold</b> line<br>after break</p><div class="gone">hidden</div>
        <ul><li>alpha</li><li>beta</li></ul><input id="field" value="typed"></body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction) Setup()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        var interaction = new Interaction(view, view.Style);
        long now = 0;
        interaction.Clock = () => now += 1000;                               // presses never a double click unless a test says
        return (document, view, interaction);
    }

    /// <summary>The painted text regions of <paramref name="element"/>, in paint order.</summary>
    private static List<PixelRect> TextOf(DocumentView view, Element element)
        => view.List.HitRegions.Where(r => r.Part == HitPart.Text && r.Element == element).Select(r => r.Rect).ToList();

    private static int SelectionRects(DocumentView view) => view.List.Commands.Count(c => c.Kind == DisplayCommandKind.Rect && c.Color == SelectionColor);

    private static void Drag(Interaction interaction, (int X, int Y) from, (int X, int Y) to)
    {
        interaction.PointerDown(Interaction.PrimaryButton, from.X, from.Y);
        interaction.PointerMove((from.X + to.X) / 2, (from.Y + to.Y) / 2);
        interaction.PointerMove(to.X, to.Y);
        interaction.PointerUp(Interaction.PrimaryButton, to.X, to.Y);
    }

    [Fact]
    public void ADragSelectsAcrossBlocksAndCtrlCCopiesWithALineBreakBetween()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        PixelRect one = TextOf(view, Tree.ById(document, "one"))[0], two = TextOf(view, Tree.ById(document, "two"))[0];
        Assert.Equal(0, SelectionRects(view));

        Drag(interaction, (one.X + 1, one.Y + one.Height / 2), (two.X + two.Width - 1, two.Y + two.Height / 2));
        Assert.False(view.Selection.IsEmpty);
        Assert.Equal("Hello brave world\nSecond", view.Selection.Text());   // the source's run of spaces and line break, as shown

        view.Update(400, 300);
        Assert.True(SelectionRects(view) >= 2, "the selection is painted behind both paragraphs' text");

        var clipboard = new ProcessClipboard();
        Interaction.Clipboard = clipboard;
        try
        {
            interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'c');
            Assert.Equal("Hello brave world\nSecond", clipboard.Text);
        }
        finally
        {
            Interaction.Clipboard = null;
        }

        PixelRect field = view.List.HitRegions.Last(r => r.Element == Tree.ById(document, "field") && r.Part == HitPart.Box).Rect;
        interaction.PointerDown(Interaction.PrimaryButton, field.X + 2, field.Y + 2);       // a field's press: the page's selection goes
        interaction.PointerUp(Interaction.PrimaryButton, field.X + 2, field.Y + 2);
        Assert.True(view.Selection.IsEmpty);
        view.Update(400, 300);
        Assert.Equal(0, SelectionRects(view));
    }

    [Fact]
    public void APositionPastCollapsedSpacesMapsToTheSourceText()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        PixelRect one = TextOf(view, Tree.ById(document, "one"))[0];
        // "Hello brave world" as shown; from the right end back to the start of "brave", found by its share of the width.
        int braveX = one.X + one.Width * 6 / 17 + 1;
        Drag(interaction, (one.X + one.Width - 1, one.Y + 2), (braveX, one.Y + 2));
        Assert.Equal("brave world", view.Selection.Text());
        TextNode text = (TextNode)Tree.ById(document, "one").FirstChild!;
        Assert.Equal(text, view.Selection.Focus.Node);
        Assert.Equal(text.Data.IndexOf("brave", StringComparison.Ordinal), view.Selection.Focus.Offset);
    }

    [Fact]
    public void ADoubleClickSelectsTheWord()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        var interaction = new Interaction(view, view.Style);
        interaction.Clock = () => 0;                                         // every press within the double click's time
        PixelRect bold = TextOf(view, Tree.ById(document, "two").FirstElementChild!)[0];
        (int x, int y) = (bold.X + bold.Width / 2, bold.Y + bold.Height / 2);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Assert.Equal("bold", view.Selection.Text());
    }

    [Fact]
    public void CtrlASelectsTheBodysTextAndCopiesItInTreeOrder()
    {
        (_, DocumentView view, Interaction interaction) = Setup();
        var clipboard = new ProcessClipboard();
        Interaction.Clipboard = clipboard;
        try
        {
            interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'a');
            interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'c');
            // A line break around each block and for br; the hidden div left out; the field's value is no document text.
            Assert.Equal("Hello brave world\nSecond bold line\nafter break\nalpha\nbeta", clipboard.Text);
        }
        finally
        {
            Interaction.Clipboard = null;
        }
        view.Update(400, 300);
        Assert.True(SelectionRects(view) >= 5);
    }

    [Fact]
    public void APressAwayFromTextOrARemovedNodeClearsTheSelection()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'a');
        Assert.False(view.Selection.IsEmpty);
        PixelRect one = TextOf(view, Tree.ById(document, "one"))[0];
        interaction.PointerDown(Interaction.PrimaryButton, one.X + 1, one.Y + 1);   // a press without a drag: nothing selected
        interaction.PointerUp(Interaction.PrimaryButton, one.X + 1, one.Y + 1);
        Assert.True(view.Selection.IsEmpty);

        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'a');
        Element first = Tree.ById(document, "one");                         // holds the selection's anchor
        first.Parent!.RemoveChild(first);
        interaction.PointerMove(1, 1);                                       // the next input notices the removal
        Assert.True(view.Selection.IsEmpty);
    }

    [Theory]
    [InlineData("a   b", 0, 5, 3)]
    [InlineData("a \n  b", 0, 6, 3)]
    [InlineData("ab", 0, 2, 2)]
    [InlineData("x  y  z", 3, 7, 3)]
    public void CollapsedLengthCountsWhatWhiteSpaceProcessingKeeps(string data, int from, int to, int expected)
    {
        Assert.Equal(expected, DocumentSelection.CollapsedLength(data, Css.CssKeywords.Normal, from, to));
        Assert.Equal(to - from, DocumentSelection.CollapsedLength(data, Css.CssKeywords.Pre, from, to));
        for (int length = 0; length <= expected; length++)
            Assert.Equal(length, DocumentSelection.CollapsedLength(data, Css.CssKeywords.Normal, from, DocumentSelection.Uncollapsed(data, Css.CssKeywords.Normal, from, to, length)));
    }
}
