using System.Collections;
using System.Reflection;
using System.Text;
using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>
/// A box tree as text, for comparing a recycled tree with a fresh one (Performance-Plan.md P5): every field of every box,
/// found by reflection so that a field added to <see cref="LayoutBox"/> is compared without being listed here. Elements are
/// written as their path, text nodes as their data, fragments with their glyphs; a lazy list not made reads as empty.
/// </summary>
internal static class BoxTreeDump
{
    // The shape is the dump's own; styles are objects of each view's engine, compared through the display list; the memo
    // is a pass's cache, stamped with the pass, not a result; a transform's entry is the last painter's, checked by it.
    private static readonly HashSet<string> Structural = ["Parent", "children", "Style", "Memo", "TransformEntry"];

    /// <summary>Every field of a box, those of its side objects (<see cref="BoxRare"/>, <see cref="BoxWork"/>) as its own.</summary>
    internal static readonly BoxField[] Fields = BoxField.All();

    public static string Write(LayoutEngine layout, Document document)
    {
        var paths = Tree.Elements(document.DocumentElement!, "html:0").ToDictionary(e => e.Element, e => e.Path);
        var text = new StringBuilder();
        Walk(layout.Root, 0);
        return text.ToString();

        void Walk(LayoutBox box, int depth)
        {
            text.Append(' ', depth * 2);
            foreach (BoxField field in Fields)
            {
                if (!Structural.Contains(field.Name))
                    text.Append(field.Name).Append('=').Append(Format(field.Get(box) ?? Empty(field.Type), paths, layout.Text)).Append(' ');
            }
            text.AppendLine();
            foreach (LayoutBox child in box.Children)
                Walk(child, depth + 1);
        }
    }

    /// <summary>A lazy list not made reads as an empty one; any other null stays null.</summary>
    private static object Empty(Type type) => type.IsArray || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? Array.Empty<object>() : null;

    /// <param name="fonts">Names a fragment's font, whose id is a document's own where it has <c>@font-face</c> faces.</param>
    internal static string Format(object value, IReadOnlyDictionary<Element, string> paths, ITextPort fonts = null) => value switch
    {
        null => "null",
        string s => s,
        Element element => paths != null && paths.TryGetValue(element, out string path) ? path : "(element " + element.Tag + ")",
        TextNode node => "\"" + node.Data + "\"",
        TextFragment fragment => Fragment(fragment, fonts),
        IEnumerable list => "[" + string.Join(", ", list.Cast<object>().Select(item => Format(item, paths, fonts))) + "]",
        _ => value.ToString(),
    };

    private static string Fragment(TextFragment f, ITextPort fonts)
        => $"{f.Rect} {f.Start}-{f.End} hidden={f.Hidden} font={fonts?.FontName(f.Font) ?? f.Font.ToString()} size={f.Size} ascent={f.Ascent} glyphs=({(f.Glyphs.Array == null ? "" : string.Join(" ", f.Glyphs))})";
}

/// <summary>
/// One field of a box as the dump and the recycling test see it: a field of <see cref="LayoutBox"/>, or of one of its side
/// objects (a side object not made reads as a new one's fields); a list kept as an array and a count reads as its items.
/// </summary>
internal sealed class BoxField
{
    private static readonly Dictionary<string, string> Counts = new()
    {
        ["_children"] = "_childCount", ["_fragments"] = "_fragmentCount", ["_pieces"] = "_pieceCount", ["Ellipses"] = "EllipsisCount",
    };

    private static readonly Dictionary<Type, object> NewSides = new() { [typeof(BoxRare)] = new BoxRare(), [typeof(BoxWork)] = new BoxWork() };

    private BoxField(FieldInfo field, FieldInfo side, FieldInfo count) => (Field, Side, Count) = (field, side, count);

    /// <summary>The field itself, of the box or of its side object.</summary>
    public FieldInfo Field { get; }

    /// <summary>The box's field holding the side object, or null.</summary>
    public FieldInfo Side { get; }

    /// <summary>The count of an array list, or null.</summary>
    public FieldInfo Count { get; }

    public string Name => Field.Name.StartsWith('<') ? Field.Name[1..Field.Name.IndexOf('>')] : Field.Name.TrimStart('_');

    public Type Type => Field.FieldType;

    public static BoxField[] All()
    {
        var fields = new List<BoxField>();
        foreach (FieldInfo field in Of(typeof(LayoutBox)))
        {
            if (NewSides.ContainsKey(field.FieldType))
                fields.AddRange(Of(field.FieldType).Where(f => !Counts.ContainsValue(f.Name)).Select(f => Make(f, field)));
            else if (!Counts.ContainsValue(field.Name))
                fields.Add(Make(field, null));
        }
        return fields.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();

        static IEnumerable<FieldInfo> Of(Type type) => type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static BoxField Make(FieldInfo field, FieldInfo side)
        {
            FieldInfo count = null;
            if (field.FieldType.IsArray)
            {
                Assert.True(Counts.TryGetValue(field.Name, out string countName), $"{field.Name}: an array whose count this test does not know: teach it");
                count = field.DeclaringType!.GetField(countName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
            return new BoxField(field, side, count);
        }
    }

    /// <summary>The object holding the field: the box, its side object, or a new side object where the box has none.</summary>
    private object Holder(LayoutBox box) => Side == null ? box : Side.GetValue(box) ?? NewSides[Side.FieldType];

    public object Get(LayoutBox box)
    {
        object holder = Holder(box), value = Field.GetValue(holder);
        if (Count == null || value == null)
            return value;
        var items = (Array)value;
        int count = (int)Count.GetValue(holder)!;
        object[] used = new object[count];
        Array.Copy(items, used, count);
        return used;
    }

    /// <summary>Sets the field on the box, making its side object first; an array list gets <paramref name="value"/> as its one item.</summary>
    public void Set(LayoutBox box, object value)
    {
        object holder = box;
        if (Side != null)
        {
            holder = Side.GetValue(box);
            if (holder == null)
                Side.SetValue(box, holder = Activator.CreateInstance(Side.FieldType)!);
        }
        if (Count == null)
        {
            Field.SetValue(holder, value);
            return;
        }
        Array items = Array.CreateInstance(Type.GetElementType()!, 1);
        items.SetValue(value, 0);
        Field.SetValue(holder, items);
        Count.SetValue(holder, 1);
    }
}
