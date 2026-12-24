using System.Collections;
using System.Reflection;
using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>
/// Box recycling (Performance-Plan.md P5): each layout rents the previous tree's boxes, reset through one path. Whether
/// a recycled tree equals a fresh one after changes is <see cref="IncrementalTests"/>'; allocation is <see cref="LayoutTests"/>'.
/// </summary>
[Collection(TextPorts.Collection)]
public class BoxRecyclingTests
{
    private const string Markup = """
        <!DOCTYPE html><html><head><style>li::before { content: "-"; } .row { display: flex; }</style></head>
        <body><ol><li>one <b>two</b></li><li>three</li></ol><div class="row"><span>a</span><img width="4" height="4"></div><input value="x"></body></html>
        """;

    /// <summary>
    /// Every field of a box, whatever its value (each set away from a new box's, every lazy list made and filled), is as a
    /// new box's after <see cref="LayoutBox.Reset"/>. Fields are found by reflection, so a field added and not reset fails here.
    /// </summary>
    [Theory]
    [InlineData(BoxKind.Text)]
    [InlineData(BoxKind.Block)]
    public void ResetLeavesEveryFieldAsANewBoxHasIt(BoxKind kind)
    {
        (Document document, _) = MarkupPage.Load(Markup);
        Element element = document.DocumentElement!;
        TextNode text = document.CreateText("x");
        var fresh = new LayoutBox(kind, element, element.Style, text);
        var recycled = new LayoutBox(BoxKind.Block, null, null);
        recycled.Poison();
        foreach (BoxField field in BoxTreeDump.Fields)
            SetAway(recycled, field, field.Get(fresh));
        recycled.Reset(kind, element, element.Style, text);
        foreach (BoxField field in BoxTreeDump.Fields)
        {
            object expected = field.Get(fresh), actual = field.Get(recycled);
            if (field.Type.IsValueType)
                Assert.True(Equals(expected, actual), $"{field.Name}: {actual}, a new box has {expected}");
            else if (field.Count != null || typeof(IList).IsAssignableFrom(field.Type))
                Assert.True(((IList)actual)?.Count is null or 0, $"{field.Name} is not emptied");
            else
                Assert.True(ReferenceEquals(expected, actual), $"{field.Name} is not reset");
        }
    }

    private static void SetAway(LayoutBox box, BoxField field, object fresh)
    {
        Type type = field.Type;
        if (type == typeof(int))
            field.Set(box, (int)fresh! + 7777);
        else if (type == typeof(bool))
            field.Set(box, !(bool)fresh!);
        else if (type == typeof(byte))
            field.Set(box, (byte)((byte)fresh! ^ 0xFF));
        else if (type.IsEnum)
            field.Set(box, Enum.GetValues(type).Cast<object>().First(v => !v.Equals(fresh)));
        else if (type == typeof(CollapsedMargin))
            field.Set(box, new CollapsedMargin(3, -4));
        else if (type == typeof(LayoutMemo))
            field.Set(box, new LayoutMemo { MeasuredPass = 1, Last = new ContentLayout { Pass = 1 }, Sizing = new ContentLayout { Pass = 1 }, DeferredPass = 1, RangeKnown = true });
        else if (field.Count != null)
        {
            Type item = type.GetElementType()!;
            field.Set(box, item == typeof(LayoutBox) ? new LayoutBox(BoxKind.Block, null, null) : Activator.CreateInstance(item));
        }
        else if (type == typeof(LayoutBox))
            field.Set(box, new LayoutBox(BoxKind.Block, null, null));
        else if (!type.IsValueType)
            field.Set(box, null);
        else
            Assert.Fail($"{field.Name}: a field of type {type.Name}, which this test cannot set away from a new box's value: teach it");
    }

    /// <summary>A tree of the last one's shape is built from the same boxes, each in the same place, so their lists' capacity fits.</summary>
    [Fact]
    public void ATreeOfTheSameShapeIsBuiltFromTheSameBoxes()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup, before: v => v.Layout.PoisonRecycledBoxes = false);
        List<LayoutBox> before = PreOrder(view.Layout.Root);
        document.DocumentElement!.FirstElementChild!.NextElementSibling!.SetAttribute(document.Atoms.Intern("style"), "padding-left: 3px");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        List<LayoutBox> after = PreOrder(view.Layout.Root);
        Assert.Equal(before.Count, after.Count);
        Assert.True(before.Zip(after).All(pair => ReferenceEquals(pair.First, pair.Second)));
    }

    /// <summary>
    /// With <see cref="LayoutEngine.PoisonRecycledBoxes"/>, a box kept across a layout reads as garbage, not as a plausible
    /// box of the new tree, and the new tree is made of other boxes; its results are a fresh tree's (IncrementalTests).
    /// </summary>
    [Fact]
    public void APoisonedBoxKeptAcrossALayoutShowsIt()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup, before: v => v.Layout.PoisonRecycledBoxes = true);
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        LayoutBox kept = view.Layout.BoxFor(body)!;
        int width = kept.Width;
        body.SetAttribute(document.Atoms.Intern("style"), "padding-left: 3px");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Null(kept.Style);
        Assert.NotEqual(width, kept.Width);
        Assert.NotSame(kept, view.Layout.BoxFor(body));
        Assert.DoesNotContain(kept, PreOrder(view.Layout.Root));
    }

    /// <summary>
    /// A subtree removed from the document is not kept alive by the boxes of a larger tree laid out before: neither by the
    /// pool's boxes the smaller tree does not rent, nor by the flex items' stack, both kept at their largest.
    /// </summary>
    [Fact]
    public void BoxesKeptForReuseDoNotKeepARemovedSubtreeAlive()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        WeakReference removed = AddFlexRowsLayOutAndRemove(document, view);
        for (int i = 0; i < 3 && removed.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(removed.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference AddFlexRowsLayOutAndRemove(Document document, DocumentView view)
    {
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        Element rows = document.CreateElement(document.Atoms.Intern("div"));
        for (int r = 0; r < 200; r++)
        {
            Element row = document.CreateElement(document.Atoms.Intern("div"));
            row.SetAttribute(document.Atoms.Intern("class"), "row");
            for (int c = 0; c < 5; c++)
                row.AppendChild(document.CreateElement(document.Atoms.Intern("span")));
            rows.AppendChild(row);
        }
        body.AppendChild(rows);
        view.Update(400, 300);
        body.RemoveChild(rows);
        view.Update(400, 300);
        return new WeakReference(rows.FirstChild);
    }

    /// <summary>
    /// A box holds its common fields only (Memory-Plan.md ME6): rare ones and a laid-out block's work are side objects, and a
    /// text box makes neither, nor a children array; 416 bytes before.
    /// </summary>
    [Fact]
    public void ABoxIsSmallAndATextBoxMakesNoSideObjects()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var box = new LayoutBox(BoxKind.Block, null, null);
        long size = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(size <= 216, $"a box takes {size} B");
        GC.KeepAlive(box);

        (Document document, DocumentView view) = MarkupPage.Load("<!DOCTYPE html><html><body><p>one <b>two</b> three</p></body></html>");
        foreach (LayoutBox text in PreOrder(view.Layout.Root).Where(b => b.Kind == BoxKind.Text))
        {
            foreach (string side in new[] { "_rare", "_work", "_children" })
                Assert.Null(typeof(LayoutBox).GetField(side, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(text));
        }
    }

    /// <summary>
    /// A box that was a block and is now a text or inline box drops the block's work, and a text box the rare fields too
    /// (Memory-Plan.md ME11): in a browser boxes change roles between layouts.
    /// </summary>
    [Fact]
    public void ARecycledBoxDropsTheSideObjectsItsNewKindNeverUses()
    {
        foreach ((BoxKind kind, bool rare, bool work) in new[] { (BoxKind.Block, true, true), (BoxKind.Inline, true, false), (BoxKind.Text, false, false) })
        {
            var box = new LayoutBox(BoxKind.Block, null, null);
            box.Poison();
            box.Reset(kind, null, null, null);
            Assert.Equal(rare, Side("_rare") != null);
            Assert.Equal(work, Side("_work") != null);

            object Side(string name) => typeof(LayoutBox).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(box);
        }
    }

    /// <summary>
    /// Scratch gives back after a document shrinks (Tech-Debt S62): a recycled box's children array falls to twice its use
    /// once more than four times larger, and the display list's arrays fall after 8 paints that used a quarter of them.
    /// </summary>
    [Fact]
    public void ListsKeptAtTheirLargestShrinkAfterTheDocumentDoes()
    {
        (Document document, DocumentView view) = MarkupPage.Load("<!DOCTYPE html><html><body><div id=\"list\"></div></body></html>",
            before: v => v.Layout.PoisonRecycledBoxes = false);
        Element list = document.GetElementById("list")!;
        for (int i = 0; i < 2000; i++)
        {
            Element item = document.CreateElement(document.Atoms.Intern("div"));
            item.SetAttribute(document.Atoms.Intern("style"), "height: 1px; background: red");
            list.AppendChild(item);
        }
        view.Update(400, 300);
        LayoutBox listBox = view.Layout.BoxFor(list)!;
        FieldInfo children = typeof(LayoutBox).GetField("_children", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(((LayoutBox[])children.GetValue(listBox)!).Length >= 2000);
        int commands = view.List.Commands.Capacity;
        while (list.FirstChild!.NextSibling != null)
            list.RemoveChild(list.FirstChild);
        for (int i = 0; i < 10; i++)
        {
            list.SetAttribute(document.Atoms.Intern("style"), i % 2 == 0 ? "padding-left: 1px" : "padding-left: 2px");
            view.Update(400, 300);
        }
        Assert.True(((LayoutBox[])children.GetValue(view.Layout.BoxFor(list)!)!).Length <= 2);
        Assert.True(view.List.Commands.Capacity < commands / 4, $"{view.List.Commands.Capacity} of {commands} kept");
    }

    private static List<LayoutBox> PreOrder(LayoutBox root)
    {
        var boxes = new List<LayoutBox>();
        Walk(root);
        return boxes;

        void Walk(LayoutBox box)
        {
            boxes.Add(box);
            foreach (LayoutBox child in box.Children)
                Walk(child);
        }
    }
}
