using System.Text;
using BlazorNative.Dom;
using BlazorNative.Mirror;

namespace BlazorNative.WebMirror;

/// <summary>
/// A document as text for comparing it with a viewer's (the web mirror's proof): one line per node, indented two spaces
/// per level; an element as <c>&lt;tag name="value" …&gt;</c>, its attributes in order; a text node as its data, a comment
/// as <c>&lt;!--"data"--&gt;</c>; event attributes left out, as the viewer keeps them as data; every string as <c>JSON.stringify</c> writes it, so a script in the viewer writes the
/// same text (<c>hosting-templates.cs</c> holds its twin). A control's line ends with its state in braces (WM2).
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
                text.Append('>');
                State(text, e);
                text.Append('\n');
                for (Node child = e.FirstChild; child != null; child = child.NextSibling)
                    Append(text, child, depth + 1);
                return;
        }
    }

    /// <summary>
    /// A control's state, which is no attribute: a text control's value and selection (none for the types whose selection a
    /// browser does not expose: email, number and the pickers), a checkbox's or radio button's checkedness, a select's chosen option by
    /// its index among the select's options (-1 for none), as the DOM's <c>selectedIndex</c>.
    /// </summary>
    private static void State(StringBuilder text, Element element)
    {
        if (FormControl.Of(element) is not { } control)
            return;
        if (control.IsText)
        {
            Json(text.Append(" {value="), control.Value);
            if (element.GetAttribute(KnownAtoms.Type)?.ToLowerInvariant() is not ("email" or "number" or "date" or "month" or "week" or "time"
                or "datetime-local" or "color" or "range" or "file" or "image"))
                text.Append(" selection=").Append(control.SelectionStart).Append(',').Append(control.SelectionEnd);
            text.Append('}');
        }
        else if (control.Kind is ControlKind.Checkbox or ControlKind.Radio)
            text.Append(" {checked=").Append(control.Checked ? "true" : "false").Append('}');
        else if (control.Kind == ControlKind.Select)
        {
            int index = 0, chosen = -1;
            Count(element);
            text.Append(" {chosen=").Append(chosen).Append('}');

            void Count(Element parent)
            {
                for (Element child = parent.FirstElementChild; child != null && chosen < 0; child = child.NextElementSibling)
                {
                    if (child.Tag == KnownAtoms.Option)
                    {
                        if (child == control.SelectedOption)
                            chosen = index;
                        index++;
                    }
                    else if (child.Tag == KnownAtoms.Optgroup)
                        Count(child);
                }
            }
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
