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
    [Fact]
    public void ResetLeavesEveryFieldAsANewBoxHasIt()
    {
        (Document document, _) = HitTestTests.Page(Markup);
        Element element = document.DocumentElement!;
        TextNode text = document.CreateText("x");
        var fresh = new LayoutBox(BoxKind.Text, element, element.Style, text);
        var recycled = new LayoutBox(BoxKind.Block, null, null);
        recycled.Poison();
        foreach (FieldInfo field in BoxTreeDump.Fields)
            SetAway(recycled, field, field.GetValue(fresh));
        recycled.Reset(BoxKind.Text, element, element.Style, text);
        foreach (FieldInfo field in BoxTreeDump.Fields)
        {
            object expected = field.GetValue(fresh), actual = field.GetValue(recycled);
            if (field.FieldType.IsValueType)
                Assert.True(Equals(expected, actual), $"{field.Name}: {actual}, a new box has {expected}");
            else if (typeof(IList).IsAssignableFrom(field.FieldType))
                Assert.True(((IList)actual)?.Count is null or 0, $"{field.Name} is not emptied");
            else
                Assert.True(ReferenceEquals(expected, actual), $"{field.Name} is not reset");
        }
    }

    private static void SetAway(LayoutBox box, FieldInfo field, object fresh)
    {
        Type type = field.FieldType;
        object value = field.GetValue(box);
        if (type == typeof(int))
            field.SetValue(box, (int)fresh! + 7777);
        else if (type == typeof(bool))
            field.SetValue(box, !(bool)fresh!);
        else if (type == typeof(byte))
            field.SetValue(box, (byte)((byte)fresh! ^ 0xFF));
        else if (type.IsEnum)
            field.SetValue(box, Enum.GetValues(type).Cast<object>().First(v => !v.Equals(fresh)));
        else if (type == typeof(CollapsedMargin))
            field.SetValue(box, new CollapsedMargin(3, -4));
        else if (type == typeof(LayoutMemo))
            field.SetValue(box, new LayoutMemo { MeasuredPass = 1, Last = new ContentLayout { Pass = 1 }, Sizing = new ContentLayout { Pass = 1 }, DeferredPass = 1, RangeKnown = true });
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            var list = (IList)(value ?? Activator.CreateInstance(type)!);
            Type item = type.GetGenericArguments()[0];
            list.Add(item == typeof(LayoutBox) ? new LayoutBox(BoxKind.Block, null, null) : Activator.CreateInstance(item));
            if (!field.IsInitOnly)
                field.SetValue(box, list);
        }
        else if (type == typeof(LayoutBox))
            field.SetValue(box, new LayoutBox(BoxKind.Block, null, null));
        else if (!type.IsValueType)
            field.SetValue(box, null);
        else
            Assert.Fail($"{field.Name}: a field of type {type.Name}, which this test cannot set away from a new box's value: teach it");
    }

    /// <summary>A tree of the last one's shape is built from the same boxes, each in the same place, so their lists' capacity fits.</summary>
    [Fact]
    public void ATreeOfTheSameShapeIsBuiltFromTheSameBoxes()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup, before: v => v.Layout.PoisonRecycledBoxes = false);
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
        (Document document, DocumentView view) = HitTestTests.Page(Markup, before: v => v.Layout.PoisonRecycledBoxes = true);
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
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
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
