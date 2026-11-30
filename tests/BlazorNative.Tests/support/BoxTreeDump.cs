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
    private static readonly HashSet<string> Structural = ["<Parent>k__BackingField", "<Children>k__BackingField", "<Style>k__BackingField", "Memo", "TransformEntry"];

    internal static readonly FieldInfo[] Fields = typeof(LayoutBox).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();

    public static string Write(LayoutEngine layout, Document document)
    {
        var paths = StyleTests.Elements(document.DocumentElement!, "html:0").ToDictionary(e => e.Element, e => e.Path);
        var text = new StringBuilder();
        Walk(layout.Root, 0);
        return text.ToString();

        void Walk(LayoutBox box, int depth)
        {
            text.Append(' ', depth * 2);
            foreach (FieldInfo field in Fields)
            {
                if (!Structural.Contains(field.Name))
                    text.Append(Name(field)).Append('=').Append(Format(field.GetValue(box) ?? Empty(field), paths)).Append(' ');
            }
            text.AppendLine();
            foreach (LayoutBox child in box.Children)
                Walk(child, depth + 1);
        }
    }

    private static string Name(FieldInfo field) => field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')] : field.Name.TrimStart('_');

    /// <summary>A lazy list not made reads as an empty one; any other null stays null.</summary>
    private static object Empty(FieldInfo field) => field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>) ? Array.Empty<object>() : null;

    internal static string Format(object value, IReadOnlyDictionary<Element, string> paths) => value switch
    {
        null => "null",
        string s => s,
        Element element => paths != null && paths.TryGetValue(element, out string path) ? path : "(element " + element.Tag + ")",
        TextNode node => "\"" + node.Data + "\"",
        TextFragment fragment => Fragment(fragment),
        IEnumerable list => "[" + string.Join(", ", list.Cast<object>().Select(item => Format(item, paths))) + "]",
        _ => value.ToString(),
    };

    private static string Fragment(TextFragment f)
        => $"{f.Rect} {f.Start}-{f.End} hidden={f.Hidden} font={f.Font} size={f.Size} ascent={f.Ascent} glyphs=({(f.Glyphs.Array == null ? "" : string.Join(" ", f.Glyphs))})";
}
