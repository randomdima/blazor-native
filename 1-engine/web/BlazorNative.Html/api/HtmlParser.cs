using System;
using BlazorNative.Dom;

namespace BlazorNative.Html
{
    /// <summary>
    /// The HTML parser in one call (WHATWG HTML §13.2, §13.4): a whole document or a fragment, with the error recovery
    /// browsers have, into the engine's DOM. The strict parser (<c>MarkupParser</c>, Design.md §3.5) stays the one for
    /// markup apps write; this one is for the web's (Browser-Requirements.md WR1). For input that arrives over time, and
    /// for scripts, <see cref="HtmlDocumentParser"/>.
    /// </summary>
    public static class HtmlParser
    {
        /// <summary>The document <paramref name="text"/> describes; never null, as every input makes one.</summary>
        public static Document Parse(string text, string source = null, AtomTable atoms = null, bool scripting = false)
        {
            ArgumentNullException.ThrowIfNull(text);
            var parser = new HtmlDocumentParser(source, atoms) { Scripting = scripting };
            parser.Append(text.AsSpan());
            parser.Close();
            while (parser.Run() == HtmlParseStatus.Script)
                parser.Resume();
            return parser.Document;
        }

        /// <summary>
        /// The document <paramref name="bytes"/> encode, their encoding sniffed (see <see cref="HtmlDocumentParser"/>); parsed
        /// again in the encoding a <c>meta</c> declares when the first parse could not change to it on the fly (§13.2.3.4).
        /// </summary>
        public static Document Parse(ReadOnlySpan<byte> bytes, string transportCharset = null, string source = null, AtomTable atoms = null, bool scripting = false)
        {
            var parser = new HtmlDocumentParser(source, atoms) { Scripting = scripting, TransportCharset = transportCharset };
            parser.Append(bytes);
            parser.Close();
            while (parser.Run() == HtmlParseStatus.Script)
                parser.Resume();
            return parser.EncodingChangeIgnored is { } declared && transportCharset == null
                ? Parse(bytes, declared, source, atoms, scripting)
                : parser.Document;
        }

        /// <summary>
        /// The fragment parsing algorithm (§13.4) in <paramref name="context"/>, an element of the document the nodes are to
        /// be made by: a detached <c>html</c> element of that document holding the fragment's nodes.
        /// </summary>
        public static Element ParseFragment(string text, Element context, bool scripting = false)
        {
            ArgumentNullException.ThrowIfNull(text);
            ArgumentNullException.ThrowIfNull(context);
            Document document = context.Document;
            var tokenizer = new HtmlTokenizer(document.Atoms);
            var builder = new HtmlTreeBuilder(document, tokenizer) { Scripting = scripting };
            Element root = builder.StartFragment(context);
            tokenizer.Append(text);
            tokenizer.Close();
            while (!builder.Stopped && tokenizer.Next(out HtmlToken token))
                builder.Process(token);
            builder.FlushPendingText();
            return root;
        }
    }
}
