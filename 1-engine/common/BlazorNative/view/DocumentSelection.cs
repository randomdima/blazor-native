using System;
using System.Collections.Generic;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative
{
    /// <summary>A point in a document's text: a text node and a UTF-16 offset into its data.</summary>
    public readonly record struct TextPosition(TextNode Node, int Offset);

    /// <summary>
    /// The selection of a document's text outside text controls (Browser-Requirements.md WR29, its pointer and copy part): made
    /// by the pointer and Ctrl+A (<see cref="Interaction"/>), painted behind the glyphs, copied in tree order with block
    /// boundaries as line breaks (<see cref="Text"/>). One per <see cref="DocumentView"/>; used on the UI thread only.
    /// </summary>
    /// <remarks>
    /// No <c>Range</c> or script API, no keyboard extension (Shift+arrows), no <c>user-select</c>. Offsets are into a text
    /// node's data as written; layout's fragments count the same, and glyphs count the text after white space collapsed
    /// (<see cref="CollapsedLength"/> maps between them).
    /// </remarks>
    public sealed class DocumentSelection
    {
        private readonly Dictionary<TextNode, (int Start, int End)> _ranges = new Dictionary<TextNode, (int, int)>();

        /// <summary>Where the selection started; null node for none.</summary>
        public TextPosition Anchor { get; private set; }

        /// <summary>Where it ends, the pointer's side.</summary>
        public TextPosition Focus { get; private set; }

        /// <summary>Whether no text is selected.</summary>
        public bool IsEmpty => _ranges.Count == 0;

        /// <summary>Selects from <paramref name="anchor"/> to <paramref name="focus"/>, either way round; the text between is repainted.</summary>
        public void Select(TextPosition anchor, TextPosition focus)
        {
            if (anchor == Anchor && focus == Focus && !Stale())
                return;
            MarkSelected();
            (Anchor, Focus) = (anchor, focus);
            Collect();
            MarkSelected();
        }

        public void Clear()
        {
            MarkSelected();
            (Anchor, Focus) = (default, default);
            _ranges.Clear();
        }

        /// <summary>The part of <paramref name="node"/>'s data selected; false when none of it is.</summary>
        internal bool TryRange(TextNode node, out int start, out int end)
        {
            if (_ranges.Count == 0 || !_ranges.TryGetValue(node, out (int Start, int End) range))
            {
                (start, end) = (0, 0);
                return false;
            }
            (start, end) = (Math.Min(range.Start, node.Data.Length), Math.Min(range.End, node.Data.Length));
            return end > start;
        }

        /// <summary>A node removed, or its data shortened past an end, since the ranges were taken.</summary>
        private bool Stale()
            => Anchor.Node is { } a && (!a.IsConnected || Anchor.Offset > a.Data.Length) || Focus.Node is { } f && (!f.IsConnected || Focus.Offset > f.Data.Length);

        /// <summary>Drops the selection if a node of it left the document (<see cref="Interaction"/>'s check after each change of the tree).</summary>
        internal void ForgetRemoved()
        {
            if (Anchor.Node is { IsConnected: false } || Focus.Node is { IsConnected: false })
                Clear();
        }

        private void MarkSelected()
        {
            foreach (TextNode node in _ranges.Keys)
                (node.Parent as Element)?.MarkDirty(NodeFlags.PaintDirty);
        }

        private void Collect()
        {
            _ranges.Clear();
            if (Anchor.Node is not { IsConnected: true } || Focus.Node is not { IsConnected: true })
                return;
            (TextPosition start, TextPosition end) = Before(Focus, Anchor) ? (Focus, Anchor) : (Anchor, Focus);
            for (Node node = start.Node; node != null; node = Next(node))
            {
                if (node is TextNode text)
                {
                    int from = text == start.Node ? Math.Min(start.Offset, text.Data.Length) : 0;
                    int to = text == end.Node ? Math.Min(end.Offset, text.Data.Length) : text.Data.Length;
                    if (to > from)
                        _ranges[text] = (from, to);
                }
                if (node == end.Node)
                    break;
            }
        }

        /// <summary>The node after <paramref name="node"/> in tree order: its first child, else the next sibling of it or of an ancestor.</summary>
        internal static Node Next(Node node)
        {
            if (node is ParentNode { FirstChild: { } child })
                return child;
            for (; node != null; node = node.Parent)
            {
                if (node.NextSibling != null)
                    return node.NextSibling;
            }
            return null;
        }

        /// <summary>Whether <paramref name="a"/> comes before <paramref name="b"/> in the document.</summary>
        internal static bool Before(TextPosition a, TextPosition b)
        {
            if (a.Node == b.Node)
                return a.Offset < b.Offset;
            Node x = a.Node, y = b.Node;
            int dx = Depth(x), dy = Depth(y);
            for (; dx > dy; dx--)
                x = x.Parent;
            for (; dy > dx; dy--)
                y = y.Parent;
            if (x == y)
                return x == a.Node;                                     // a text node has no children: not reached for two
            while (x.Parent != y.Parent)
                (x, y) = (x.Parent, y.Parent);
            for (Node n = x.NextSibling; n != null; n = n.NextSibling)
            {
                if (n == y)
                    return true;
            }
            return false;

            static int Depth(Node node)
            {
                int depth = 0;
                for (; node.Parent != null; node = node.Parent)
                    depth++;
                return depth;
            }
        }

        /// <summary>
        /// The selected text as a browser copies it: in tree order, white space collapsed as the text's style collapses it, a
        /// line break around each block (and for <c>br</c>), a tab between table cells; nothing of elements not rendered.
        /// </summary>
        public string Text()
        {
            if (_ranges.Count == 0)
                return "";
            (TextPosition start, TextPosition end) = Before(Focus, Anchor) ? (Focus, Anchor) : (Anchor, Focus);
            var text = new StringBuilder();
            bool inside = false, done = false, breakPending = false;
            Element root = start.Node.Document?.DocumentElement;
            if (root != null)
                Walk(root);
            return text.ToString().Trim();

            void Walk(Node node)
            {
                if (done)
                    return;
                if (node == start.Node)
                    inside = true;
                if (node is TextNode t)
                {
                    if (inside && TryRange(t, out int from, out int to))
                        Append(t, from, to);
                    done = node == end.Node;
                    return;
                }
                if (node is not Element element)
                    return;
                int display = element.Style?.Display.Keyword ?? CssKeywords.None;
                if (display == CssKeywords.None)
                    return;
                if (element.Tag == KnownAtoms.Br)
                {
                    if (inside)
                        Break();
                    return;
                }
                bool block = display is not (CssKeywords.Inline or CssKeywords.InlineBlock or CssKeywords.InlineFlex or CssKeywords.InlineGrid
                    or CssKeywords.InlineTable or CssKeywords.Contents or CssKeywords.TableCell);
                if (block)
                    breakPending = true;
                else if (display == CssKeywords.TableCell && inside && text.Length > 0 && !breakPending && text[^1] != '\n')
                    text.Append('\t');
                for (Node child = element.FirstChild; child != null && !done; child = child.NextSibling)
                    Walk(child);
                if (block)
                    breakPending = true;
            }

            void Append(TextNode node, int from, int to)
            {
                int whiteSpace = node.Parent is Element { Style: { } style } ? style.WhiteSpace.Keyword : CssKeywords.Normal;
                bool keepSpaces = whiteSpace is CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces;
                bool keepBreaks = keepSpaces || whiteSpace == CssKeywords.PreLine;
                string data = node.Data;
                for (int i = from; i < to; i++)
                {
                    char c = data[i];
                    if (c == '\n' && keepBreaks)
                    {
                        Break();
                        continue;
                    }
                    if (!keepSpaces && c is ' ' or '\t' or '\n' or '\r')
                    {
                        if (text.Length > 0 && text[^1] is not (' ' or '\n') && !breakPending)
                            text.Append(' ');
                        continue;
                    }
                    if (breakPending)
                    {
                        if (text.Length > 0)
                            Break();
                        breakPending = false;
                    }
                    text.Append(c);
                }
            }

            void Break()
            {
                while (text.Length > 0 && text[^1] == ' ')
                    text.Length--;
                text.Append('\n');
                breakPending = false;
            }
        }

        /// <summary>
        /// How many characters of the text after white space processing <paramref name="data"/>'s range [<paramref name="from"/>,
        /// <paramref name="to"/>) is under <paramref name="whiteSpace"/>, <paramref name="from"/> being a kept character (a
        /// fragment's start): a space after another collapses where spaces collapse (CSS Text 3 §4.1).
        /// </summary>
        internal static int CollapsedLength(string data, int whiteSpace, int from, int to)
        {
            if (!CollapsesSpaces(whiteSpace))
                return to - from;
            int length = 0;
            for (int i = from; i < to && i < data.Length; i++)
            {
                if (!Collapsed(data, whiteSpace, from, i))
                    length++;
            }
            return length;
        }

        /// <summary>The offset in <paramref name="data"/> where the <paramref name="length"/>th character after white space processing from <paramref name="from"/> starts (<see cref="CollapsedLength"/>'s inverse); <paramref name="to"/> past the last.</summary>
        internal static int Uncollapsed(string data, int whiteSpace, int from, int to, int length)
        {
            if (!CollapsesSpaces(whiteSpace))
                return Math.Min(from + length, to);
            int kept = 0;
            for (int i = from; i < to && i < data.Length; i++)
            {
                if (Collapsed(data, whiteSpace, from, i))
                    continue;
                if (kept == length)
                    return i;
                kept++;
            }
            return to;
        }

        private static bool CollapsesSpaces(int whiteSpace) => whiteSpace is not (CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces);

        private static bool Collapsed(string data, int whiteSpace, int from, int i)
        {
            return i > from && Collapses(data[i]) && Collapses(data[i - 1]);

            bool Collapses(char c) => c is ' ' or '\t' || c == '\n' && whiteSpace != CssKeywords.PreLine;
        }

        /// <summary>The word around <paramref name="offset"/> in <paramref name="data"/>: letters, digits and joiners, else the run of the one character class there.</summary>
        internal static (int Start, int End) WordAt(string data, int offset)
        {
            if (data.Length == 0)
                return (0, 0);
            offset = Math.Clamp(offset, 0, data.Length - 1);
            int kind = Kind(data[offset]);
            int start = offset, end = offset + 1;
            while (start > 0 && Kind(data[start - 1]) == kind)
                start--;
            while (end < data.Length && Kind(data[end]) == kind)
                end++;
            return (start, end);

            static int Kind(char c) => char.IsLetterOrDigit(c) || c is '_' or '\'' || char.IsSurrogate(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark ? 0
                : char.IsWhiteSpace(c) ? 1 : 2;
        }
    }
}
