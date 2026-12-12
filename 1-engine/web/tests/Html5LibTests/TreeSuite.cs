using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BlazorNative.Dom;

namespace BlazorNative.Html.Tests
{
    /// <summary>
    /// html5lib-tests' tree-construction suite (its <c>tree-construction/README.md</c>): each test's data parsed as a
    /// document, or as a fragment in its context, with scripting on unless it says <c>#script-off</c>, and the tree dumped
    /// in the suite's format. Errors are not compared.
    /// </summary>
    internal static class TreeSuite
    {
        /// <summary>
        /// The file's tests; <paramref name="chunked"/>, each document's text appended a few characters at a time, the parser
        /// run after each piece (WR2's incremental parsing must build the same tree).
        /// </summary>
        public static FileResult Run(string file, StringBuilder failures, bool chunked = false)
        {
            string name = (chunked ? "tree-construction-chunked/" : "tree-construction/") + Path.GetFileName(file);
            int passed = 0, total = 0;
            foreach (Dictionary<string, string> test in Tests(File.ReadAllText(file)))
            {
                total++;
                string data = test["data"];
                bool scripting = !test.ContainsKey("script-off");
                string expected = test.TryGetValue("document", out string document) ? document : "";
                string got;
                try
                {
                    if (test.TryGetValue("document-fragment", out string context))
                    {
                        if (chunked)
                        {
                            total--;
                            continue;
                        }
                        got = Fragment(data, context.Trim(), scripting);
                    }
                    else
                        got = Dump(chunked ? Chunked(data, scripting) : HtmlParser.Parse(data, scripting: scripting));
                }
                catch (Exception e)
                {
                    got = $"threw {e.GetType().Name}: {e.Message}\n{e.StackTrace}";
                }
                if (got == expected)
                    passed++;
                else
                    failures.Append($"## {name} #{total}\n\n```html\n{data}\n```\n\n{(test.ContainsKey("document-fragment") ? $"fragment in `{test["document-fragment"].Trim()}`\n\n" : "")}expected\n\n```\n{expected}```\n\ngot\n\n```\n{got}```\n\n");
            }
            return new FileResult(name, passed, total);
        }

        /// <summary>The tests of a <c>.dat</c> file: each a map from section name (<c>data</c>, <c>document</c>, ...) to its text.</summary>
        private static IEnumerable<Dictionary<string, string>> Tests(string text)
        {
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            Dictionary<string, string> test = null;
            string section = null;
            var content = new StringBuilder();
            void End()
            {
                if (test != null && section != null)
                    test[section] = section == "data" && content.Length > 0 ? content.ToString(0, content.Length - 1) : content.ToString();
            }
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line == "#data")
                {
                    End();
                    if (test != null)
                        yield return Finish(test);
                    test = new Dictionary<string, string>();
                    section = "data";
                    content.Clear();
                    continue;
                }
                if (line.StartsWith('#') && test != null && line.Length > 1 && char.IsAsciiLetter(line[1]) && !line.Contains(' '))
                {
                    End();
                    section = line[1..];
                    content.Clear();
                    continue;
                }
                content.Append(line).Append('\n');
            }
            End();
            if (test != null)
                yield return Finish(test);
        }

        /// <summary>The document section's lines without the blank line that separates tests.</summary>
        private static Dictionary<string, string> Finish(Dictionary<string, string> test)
        {
            if (test.TryGetValue("document", out string document))
                test["document"] = document.TrimEnd('\n') + "\n";
            return test;
        }

        /// <summary>The document parsed from pieces of 1 to 7 characters in turn.</summary>
        private static Document Chunked(string data, bool scripting)
        {
            var parser = new HtmlDocumentParser { Scripting = scripting };
            int size = 1;
            for (int at = 0; at < data.Length; at += size, size = size % 7 + 1)
            {
                parser.Append(data.AsSpan(at, Math.Min(size, data.Length - at)));
                while (parser.Run() == HtmlParseStatus.Script)
                    parser.Resume();
            }
            parser.Close();
            while (parser.Run() == HtmlParseStatus.Script)
                parser.Resume();
            return parser.Document;
        }

        private static string Dump(Document document)
        {
            var dump = new StringBuilder();
            for (Node child = document.FirstChild; child != null; child = child.NextSibling)
                Dump(dump, child, 0);
            return dump.ToString();
        }

        private static string Fragment(string data, string context, bool scripting)
        {
            var document = new Document(new AtomTable());
            string[] parts = context.Split(' ');
            ElementNamespace ns = parts.Length == 1 ? ElementNamespace.Html : parts[0] == "svg" ? ElementNamespace.Svg : ElementNamespace.MathML;
            Element element = document.CreateElement(parts[^1], ns);
            Element root = HtmlParser.ParseFragment(data, element, scripting);
            var dump = new StringBuilder();
            for (Node child = root.FirstChild; child != null; child = child.NextSibling)
                Dump(dump, child, 0);
            return dump.ToString();
        }

        private static void Dump(StringBuilder dump, Node node, int depth)
        {
            dump.Append("| ").Append(' ', depth * 2);
            switch (node)
            {
                case TextNode text:
                    dump.Append('"').Append(text.Data).Append("\"\n");
                    return;
                case Comment comment:
                    dump.Append("<!-- ").Append(comment.Data).Append(" -->\n");
                    return;
                case DocumentType doctype:
                    dump.Append("<!DOCTYPE ").Append(doctype.Name);
                    if (doctype.PublicId != null || doctype.SystemId != null)
                        dump.Append(" \"").Append(doctype.PublicId ?? "").Append("\" \"").Append(doctype.SystemId ?? "").Append('"');
                    dump.Append(">\n");
                    return;
                case Element element:
                    AtomTable atoms = element.Document.Atoms;
                    string prefix = element.Namespace switch { ElementNamespace.Svg => "svg ", ElementNamespace.MathML => "math ", _ => "" };
                    dump.Append('<').Append(prefix).Append(atoms.Name(element.Tag)).Append(">\n");
                    var attributes = new List<string>();
                    for (int i = 0; i < element.AttributeCount; i++)
                    {
                        string name = atoms.Name(element.AttributeName(i));
                        if (element.Namespace != ElementNamespace.Html && ForeignNames.NamespacedAttribute(name) is { } qualified)
                            name = qualified.Prefix + " " + qualified.LocalName;
                        attributes.Add($"{name}=\"{element.AttributeValue(i)}\"");
                    }
                    foreach (string attribute in attributes.OrderBy(a => a[..a.IndexOf('=')], StringComparer.Ordinal))
                        dump.Append("| ").Append(' ', depth * 2 + 2).Append(attribute).Append('\n');
                    if (element.Namespace == ElementNamespace.Html && element.Tag == KnownAtoms.Template)
                    {
                        dump.Append("| ").Append(' ', depth * 2 + 2).Append("content\n");
                        if (element.Document.TemplateContent(element) is { } content)
                        {
                            for (Node child = content.FirstChild; child != null; child = child.NextSibling)
                                Dump(dump, child, depth + 2);
                        }
                    }
                    for (Node child = element.FirstChild; child != null; child = child.NextSibling)
                        Dump(dump, child, depth + 1);
                    return;
            }
        }
    }
}
