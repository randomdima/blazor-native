using System.Text;
using BlazorNative.Dom;
using BlazorNative.Mirror;

namespace BlazorNative.WebMirror;

/// <summary>
/// A document as text for comparing it with a viewer's (the web mirror's proof): one line per node, indented two spaces
/// per level; an element as <c>&lt;tag name="value" …&gt;</c>, its attributes in order; a text node as its data, a comment
/// as <c>&lt;!--"data"--&gt;</c>; event attributes left out, as the viewer keeps them as data; every string as <c>JSON.stringify</c> writes it, so a script in the viewer writes the
/// same text (<c>hosting-templates.cs</c> holds its twin). Control state is not in it: what the DOM holds as properties is
/// WM2's to compare.
/// </summary>
internal static class DomText
{
    public static string Of(Document document)
    {
        var text = new StringBuilder();
        for (Node child = document.FirstChild; child != null; child = child.NextSibling)
            Append(text, child, 0);
        return text.ToString();
    }

    private static void Append(StringBuilder text, Node node, int depth)
    {
        text.Append(' ', 2 * depth);
        switch (node)
        {
            case TextNode t:
                Json(text, t.Data).Append('\n');
                return;
            case Comment c:
                Json(text.Append("<!--"), c.Data).Append("-->\n");
                return;
            case Element e:
                AtomTable atoms = e.Document.Atoms;
                text.Append('<').Append(atoms.Name(e.Tag));
                for (int i = 0; i < e.AttributeCount; i++)
                {
                    string name = atoms.Name(e.AttributeName(i));
                    if (!MirrorEncoding.IsEventAttribute(name))
                        Json(text.Append(' ').Append(name).Append('='), e.AttributeValue(i));
                }
                text.Append(">\n");
                for (Node child = e.FirstChild; child != null; child = child.NextSibling)
                    Append(text, child, depth + 1);
                return;
        }
    }

    /// <summary><paramref name="value"/> as ECMAScript's well-formed <c>JSON.stringify</c> writes it.</summary>
    internal static StringBuilder Json(StringBuilder text, string value)
    {
        text.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                default:
                    bool lone = char.IsHighSurrogate(c) ? i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])
                        : char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(value[i - 1]));
                    if (c < 0x20 || lone)
                        text.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        text.Append(c);
                    break;
            }
        }
        return text.Append('"');
    }
}
