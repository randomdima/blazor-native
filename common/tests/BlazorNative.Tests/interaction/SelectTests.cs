using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>The drop-down select (Tech-Debt E2): what it shows, choosing by keys and by its list, and its events.</summary>
[Collection(TextPorts.Collection)]
public class SelectTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } select { font-size: 14px; }</style></head>
        <body>
        <select id="fruit"><option value="a">Apple</option><option value="b" disabled>Banana</option><option value="c">Cherry</option>
          <optgroup label="More"><option value="d">Date</option></optgroup></select>
        <select id="size"><option>Small</option><option selected>Medium</option></select>
        <select id="off" disabled><option>Nothing</option></select>
        <button id="after">after</button>
        </body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events) Setup()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        interaction.Dispatched += e => { if (e.Type is UiEventType.Input or UiEventType.Change) events.Add(e); };
        view.Update(400, 300);
        return (document, view, interaction, events);
    }

    private static Element Id(Document d, string id) => Tree.ById(d, id);

    /// <summary>The text the select's box shows.</summary>
    private static string Shown(DocumentView view, Element select)
    {
        view.Update(400, 300);
        Layout.LayoutBox box = view.Layout.BoxFor(select)!;
        return box.Children[0].Text.Data;
    }

    private static (int X, int Y) Centre(PixelRect r) => (r.X + r.Width / 2, r.Y + r.Height / 2);

    private static void Click(DocumentView view, Interaction interaction, (int X, int Y) at)
    {
        interaction.PointerDown(Interaction.PrimaryButton, at.X, at.Y);
        interaction.PointerUp(Interaction.PrimaryButton, at.X, at.Y);
        view.Update(400, 300);
    }

    private static (int, int) CentreOf(DocumentView view, Element element)
    {
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        return ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
    }

    [Fact]
    public void ItShowsTheSelectedOptionElseTheFirstAndIsAsWideAsItsWidestOption()
    {
        (Document document, DocumentView view, _, _) = Setup();
        Assert.Equal("Apple", Shown(view, Id(document, "fruit")));
        Assert.Equal("Medium", Shown(view, Id(document, "size")));
        Assert.Equal("c", (Id(document, "fruit").Control.Value = "c", Id(document, "fruit").Control.Value).Item2);
        Assert.Equal("Cherry", Shown(view, Id(document, "fruit")));
        Assert.Equal(["a", "b", "c", "d"], Id(document, "fruit").Control.Options().Select(FormControl.ValueOf));   // an optgroup's too
    }

    [Fact]
    public void AValueSetBeforeItsOptionsExistChoosesTheOptionWhenItComes()
    {
        (Document document, DocumentView view, _, _) = Setup();
        Element size = Id(document, "size");
        size.Control.Value = "Large";                                    // as Razor sets a bound select's value before its options
        Element large = document.CreateElement(KnownAtoms.Option);
        large.TextContent = "Large";
        size.AppendChild(large);
        Assert.Equal("Large", size.Control.Value);
        Assert.Equal("Large", Shown(view, size));
    }

    [Fact]
    public void ArrowsChooseSkippingDisabledOptionsAndFireInputAndChange()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element fruit = Id(document, "fruit");
        Assert.True(interaction.RequestFocus(fruit));
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        Assert.Equal("c", fruit.Control.Value);                           // Banana is disabled
        Assert.Equal([UiEventType.Input, UiEventType.Change], events.Select(e => e.Type));
        interaction.KeyDown(UiKey.End, UiModifiers.None);
        Assert.Equal("d", fruit.Control.Value);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);               // at the end: nothing more
        Assert.Equal(4, events.Count);
        interaction.KeyDown(UiKey.Home, UiModifiers.None);
        Assert.Equal("Apple", Shown(view, fruit));
        Assert.Null(interaction.OpenedSelect);
    }

    [Fact]
    public void AClickOpensItsListOverThePageAndAClickOnAnOptionChoosesIt()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element fruit = Id(document, "fruit");
        Click(view, interaction, CentreOf(view, fruit));
        Assert.Same(fruit.Control, interaction.OpenedSelect);
        Assert.Equal(fruit, interaction.Focused);
        // The list's rows are the last hit regions: one per option, below the select.
        List<HitRegion> rows = view.List.HitRegions.Where(r => r.Element.Tag == KnownAtoms.Option).ToList();
        Assert.Equal(4, rows.Count);
        Assert.True(rows[0].Rect.Y >= view.Layout.BoxOf(fruit).Y / 64);
        Assert.Equal(view.List.HitRegions[^1], rows[^1]);
        interaction.PointerMove(Centre(rows[2].Rect).X, Centre(rows[2].Rect).Y);
        Assert.Equal("c", FormControl.ValueOf(fruit.Control.Highlight));
        Click(view, interaction, Centre(rows[2].Rect));
        Assert.Null(interaction.OpenedSelect);
        Assert.Equal("c", fruit.Control.Value);
        Assert.Equal([UiEventType.Input, UiEventType.Change], events.Select(e => e.Type));
        Assert.DoesNotContain(view.List.HitRegions, r => r.Element.Tag == KnownAtoms.Option);   // closed: no rows
    }

    [Fact]
    public void ADisabledOptionCannotBeChosenAndAClickOutsideClosesTheList()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element fruit = Id(document, "fruit");
        Click(view, interaction, CentreOf(view, fruit));
        HitRegion banana = view.List.HitRegions.First(r => r.Element.Tag == KnownAtoms.Option && FormControl.ValueOf(r.Element) == "b");
        Click(view, interaction, Centre(banana.Rect));
        Assert.Equal("a", fruit.Control.Value);
        Click(view, interaction, CentreOf(view, fruit));                  // open again, then a press elsewhere
        Click(view, interaction, (390, 290));
        Assert.Null(interaction.OpenedSelect);
        Assert.Empty(events);
    }

    [Fact]
    public void KeysOpenMoveAndChooseOrCancelInTheList()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element fruit = Id(document, "fruit");
        interaction.RequestFocus(fruit);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        Assert.Same(fruit.Control, interaction.OpenedSelect);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        Assert.Equal("c", FormControl.ValueOf(fruit.Control.Highlight));                         // past the disabled one
        Assert.Equal("a", fruit.Control.Value);                           // moving the highlight chooses nothing yet
        interaction.KeyDown(UiKey.Escape, UiModifiers.None);
        Assert.Null(interaction.OpenedSelect);
        Assert.Equal("a", fruit.Control.Value);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.Alt);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Null(interaction.OpenedSelect);
        Assert.Equal("c", fruit.Control.Value);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public void ADisabledSelectTakesNoFocusAndDoesNotOpen()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element off = Id(document, "off");
        Assert.False(interaction.RequestFocus(off));
        Click(view, interaction, CentreOf(view, off));
        Assert.Null(interaction.OpenedSelect);
    }

    /// <summary>Review-Plan Q3 (A3): the highlight was an index, so options removed while the list was open moved or broke it.</summary>
    [Fact]
    public void TheHighlightFollowsItsOptionWhenARenderRemovesOthers()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element fruit = Id(document, "fruit");
        interaction.RequestFocus(fruit);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);           // Cherry
        fruit.RemoveChild(fruit.FirstElementChild!);                      // Apple goes
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Equal("c", fruit.Control.Value);

        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);           // Date, in the optgroup
        fruit.RemoveChild(fruit.FirstElementChild!.NextElementSibling!.NextElementSibling!);   // the optgroup and Date go
        view.Update(400, 300);
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);               // nothing highlighted is left: nothing chosen
        Assert.Null(interaction.OpenedSelect);
        Assert.Equal("c", fruit.Control.Value);
    }

    /// <summary>
    /// Review-Plan Q3 (Design.md §3.2): a select's options and labels are walked, not listed, so its layout, its open list's
    /// paint and the pointer's moves over it allocate nothing, labels that need white space collapsed included.
    /// </summary>
    [Fact]
    public void AnOpenListIsLaidOutPaintedAndHoveredWithoutAllocating()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } select { font-size: 14px; }</style></head>
            <body><select id="s"><option>Apple</option><option value="b">
              Banana   split </option><optgroup label="g"><option><b>Cherry</b> pie</option></optgroup></select></body></html>
            """);
        var interaction = new Interaction(view, view.Style);
        Element select = Id(document, "s"), body = (Element)select.Parent!;
        FormControl control = select.Control;
        Assert.Equal(["Apple", "Banana split", "Cherry pie"], control.Options().Select(FormControl.LabelOf));
        Click(view, interaction, CentreOf(view, select));
        List<HitRegion> rows = view.List.HitRegions.Where(r => r.Element.Tag == KnownAtoms.Option).ToList();
        Assert.Equal(3, rows.Count);
        int style = document.Atoms.Intern("style");
        string[] paddings = ["padding-top: 1px", "padding-top: 1.5px"];
        const int Warm = 3, Rounds = 6;
        long allocated = 0;
        for (int i = 0; i < Warm + Rounds; i++)
        {
            body.SetAttribute(style, paddings[i % 2]);
            view.Style.Style(document);
            long before = GC.GetAllocatedBytesForCurrentThread();
            (int x, int y) = Centre(rows[i % 3].Rect);
            interaction.PointerMove(x, y);
            ViewChange change = view.Update(400, 300);
            int count = 0, index = control.SelectedIndex;
            foreach (Element option in control.Options())
                count += FormControl.LabelOf(option).Length + FormControl.ValueOf(option).Length;
            if (i >= Warm)
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(ViewChange.LaidOut, change);
            Assert.Equal(0, index);
            Assert.Equal(5 + 5 + 12 + 1 + 10 + 10, count);
        }
        Assert.Same(control, interaction.OpenedSelect);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void LeavingTheSelectClosesItsList()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element fruit = Id(document, "fruit");
        Click(view, interaction, CentreOf(view, fruit));
        Assert.NotNull(interaction.OpenedSelect);
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Null(interaction.OpenedSelect);
        Assert.NotEqual(fruit, interaction.Focused);
    }
}
