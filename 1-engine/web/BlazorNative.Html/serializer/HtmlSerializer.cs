using System.Text;
using BlazorNative.Dom;

namespace BlazorNative.Html
{
    /// <summary>
    /// The HTML fragment serialization algorithm (WHATWG HTML §13.3, Browser-Requirements.md WR4): what <c>innerHTML</c> and
    /// <c>outerHTML</c> read. Attribute names are written as the element holds them (a foreign element's qualified names,
    /// <c>xlink:href</c>, are already its atoms); a <c>template</c>'s contents are its detached content element's.
    /// </summary>
    public static class HtmlSerializer
    {
        /// <summary>The markup of <paramref name="node"/>'s children (<c>innerHTML</c>).</summary>
        public static string SerializeChildren(Node node)
        {
            var text = new StringBuilder();
            AppendChildren(text, node);
            return text.ToString();
        }

        /// <summary>The markup of <paramref name="node"/> itself and what it holds (<c>outerHTML</c>).</summary>
        public static string Serialize(Node node)
        {
            var text = new StringBuilder();
            AppendNode(text, node, null);
            return text.ToString();
        }

        private static void AppendChildren(StringBuilder text, Node node)
        {
            if (node is Element { Namespace: ElementNamespace.Html, Tag: KnownAtoms.Template } template && template.Document.TemplateContent(template) is { } content)
                node = content;
            if (node is not ParentNode parent)
                return;
            for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                AppendNode(text, child, node as Element);
        }

        private static void AppendNode(StringBuilder text, Node node, Element parent)
        {
            switch (node)
            {
                case Element element:
                    AtomTable atoms = element.Document.Atoms;
                    string name = atoms.Name(element.Tag);
                    text.Append('<').Append(name);
                    for (int i = 0; i < element.AttributeCount; i++)
                    {
                        text.Append(' ').Append(atoms.Name(element.AttributeName(i))).Append("=\"");
                        Escape(text, element.AttributeValue(i), attribute: true);
                        text.Append('"');
                    }
                    text.Append('>');
                    if (element.Namespace == ElementNamespace.Html && IsVoid(element.Tag))
                        return;
                    AppendChildren(text, element);
                    text.Append("</").Append(name).Append('>');
                    return;
                case TextNode t:
                    if (parent is { Namespace: ElementNamespace.Html } && IsRawText(parent.Tag, parent))
                        text.Append(t.Data);
                    else
                        Escape(text, t.Data, attribute: false);
                    return;
                case Comment c:
                    text.Append("<!--").Append(c.Data).Append("-->");
                    return;
                case DocumentType d:
                    text.Append("<!DOCTYPE ").Append(d.Name).Append('>');
                    return;
                case ParentNode p:
                    AppendChildren(text, p);
                    return;
            }
        }

        /// <summary>Void elements (§13.1.2), and the legacy ones serialization treats alike.</summary>
        private static bool IsVoid(int tag) => tag is KnownAtoms.Area or KnownAtoms.Base or KnownAtoms.Basefont or KnownAtoms.Bgsound
            or KnownAtoms.Br or KnownAtoms.Col or KnownAtoms.Embed or KnownAtoms.Frame or KnownAtoms.Hr or KnownAtoms.Img or KnownAtoms.Input
            or KnownAtoms.Keygen or KnownAtoms.Link or KnownAtoms.Meta or KnownAtoms.Param or KnownAtoms.Source or KnownAtoms.Track or KnownAtoms.Wbr;

        /// <summary>Text written as is: in <c>style</c>, <c>script</c>, <c>xmp</c>, <c>iframe</c>, <c>noembed</c>, <c>noframes</c>, <c>plaintext</c>, and <c>noscript</c> (scripting assumed on).</summary>
        private static bool IsRawText(int tag, Element parent) => tag is KnownAtoms.Style or KnownAtoms.Script or KnownAtoms.Xmp or KnownAtoms.Iframe
            or KnownAtoms.Noembed or KnownAtoms.Noframes or KnownAtoms.Plaintext or KnownAtoms.Noscript;

        /// <summary>"Escaping a string" (§13.3): &amp;, no-break space, and &lt; &gt; in text or " in attributes.</summary>
        private static void Escape(StringBuilder text, string value, bool attribute)
        {
            foreach (char c in value)
            {
                switch (c)
                {
                    case '&':
                        text.Append("&amp;");
                        break;
                    case ' ':
                        text.Append("&nbsp;");
                        break;
                    case '"' when attribute:
                        text.Append("&quot;");
                        break;
                    case '<' when !attribute:
                        text.Append("&lt;");
                        break;
                    case '>' when !attribute:
                        text.Append("&gt;");
                        break;
                    default:
                        text.Append(c);
                        break;
                }
            }
        }
    }
}
