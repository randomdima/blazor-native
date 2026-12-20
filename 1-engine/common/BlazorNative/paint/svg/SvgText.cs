using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Style;

namespace BlazorNative.Images
{
    /// <summary>A piece of a <c>text</c> element's glyphs in one element's style: their outlines as a path in the text's user units.</summary>
    internal sealed class SvgTextRun
    {
        /// <summary>The <c>text</c> or <c>tspan</c> whose style paints it; the style it was laid out with.</summary>
        public Element Source;
        public ComputedStyle Seen;
        public SvgVerb[] Verbs;
        public float[] Points;
        /// <summary>Its glyphs' cells in the text's user units: a tspan's box is the union of its runs'.</summary>
        public float Left, Top, Right, Bottom;
    }

    /// <summary>
    /// An SVG <c>text</c> element laid out (SVG 2 §11, SVG-Plan.md SV6): its characters, white space collapsed, shaped by
    /// the text port in each piece's font, from its current text position: the first of the <c>x</c>, <c>y</c>, <c>dx</c>
    /// and <c>dy</c> values of the text and of each <c>tspan</c>, an absolute position starting a chunk that
    /// <c>text-anchor</c> moves by its advance (start, middle, end). Glyphs sit on the alphabetic baseline at y; the box is
    /// the union of the glyphs' cells, each its advance wide and the font's ascent and descent tall.
    /// </summary>
    /// <remarks>
    /// Left out: per-character positions (a list's values past its first), <c>rotate</c>, <c>textLength</c>, baselines other
    /// than alphabetic, <c>textPath</c>, vertical text and bidirectional reordering.
    /// </remarks>
    internal static class SvgText
    {
        private static readonly ConditionalWeakTable<ITextPort, Dictionary<(int Font, int Glyph), GlyphOutlineStep[]>> Outlines = new();

        private readonly record struct Piece(Element Source, string Text, bool Positioned, float X, float Y, float Dx, float Dy, bool HasX, bool HasY, byte Anchor);

        /// <summary>
        /// Lays <paramref name="node"/>'s text out: its runs, and its box in its user units. <paramref name="scale"/> is the
        /// device pixel ratio (computed font sizes are device px); <paramref name="anchor"/> the inherited text-anchor.
        /// </summary>
        public static void Lay(SvgNode node, ITextPort port, float scale, float vw, float vh)
        {
            var pieces = new List<Piece>();
            Collect(node.Element, node.Anchor, vw, vh, scale, pieces, true);
            Collapse(pieces);
            var runs = new List<SvgTextRun>();
            var path = new SvgPath();
            var glyphs = new List<TextGlyph>();
            var steps = new List<GlyphOutlineStep>();
            float x = 0, y = 0;
            bool any = false;
            float left = 0, top = 0, right = 0, bottom = 0;
            int chunkRun = 0;
            float chunkStart = 0;
            byte chunkAnchor = node.Anchor;
            var chunkBoxes = new List<(float Left, float Top, float Right, float Bottom)>();
            foreach (Piece piece in pieces)
            {
                if (piece.HasX || piece.HasY)
                {
                    if (piece.HasX)
                    {
                        Anchor(runs, chunkRun, chunkStart, x, chunkAnchor, chunkBoxes);
                        (chunkRun, chunkStart, chunkAnchor) = (runs.Count, piece.X, piece.Anchor);
                        x = piece.X;
                    }
                    if (piece.HasY)
                        y = piece.Y;
                }
                x += piece.Dx;
                y += piece.Dy;
                if (piece.Text.Length == 0 || piece.Source.Style is not { } style || port == null)
                    continue;
                float size = style.FontSize / scale;
                if (!(size > 0))
                    continue;
                int font = port.MatchFont(style.FontFamilies, (int)style.FontWeight.Number, style.FontStyle.Keyword != CssKeywords.Normal);
                port.Shape(font, size, piece.Text, glyphs);
                FontMetrics metrics = port.Metrics(font, size);
                Dictionary<(int, int), GlyphOutlineStep[]> cache = Outlines.GetValue(port, static _ => new Dictionary<(int, int), GlyphOutlineStep[]>());
                path.Truncate(0, 0);
                float start = x;
                foreach (TextGlyph glyph in glyphs)
                {
                    if (!cache.TryGetValue((font, glyph.Glyph), out GlyphOutlineStep[] outline))
                    {
                        steps.Clear();
                        cache[(font, glyph.Glyph)] = outline = port.GlyphOutline(font, glyph.Glyph, 1, steps) ? steps.ToArray() : [];
                    }
                    foreach (GlyphOutlineStep step in outline)
                    {
                        switch (step.Kind)
                        {
                            case GlyphOutlineKind.Move:
                                path.Move(x + step.X * size, y + step.Y * size);
                                break;
                            case GlyphOutlineKind.Line:
                                path.Line(x + step.X * size, y + step.Y * size);
                                break;
                            case GlyphOutlineKind.Quadratic:
                                path.QuadraticTo(x + step.ControlX * size, y + step.ControlY * size, x + step.X * size, y + step.Y * size);
                                break;
                            default:
                                path.ClosePath();
                                break;
                        }
                    }
                    x += glyph.Advance;
                }
                runs.Add(new SvgTextRun { Source = piece.Source, Seen = piece.Source.Style, Verbs = path.Verbs.ToArray(), Points = path.Points.ToArray() });
                chunkBoxes.Add((start, y - metrics.Ascent, x, y + metrics.Descent));
            }
            Anchor(runs, chunkRun, chunkStart, x, chunkAnchor, chunkBoxes);
            for (int r = 0; r < runs.Count; r++)
                (runs[r].Left, runs[r].Top, runs[r].Right, runs[r].Bottom) = chunkBoxes[r];
            foreach ((float l, float t, float r, float b) in chunkBoxes)
            {
                (left, top, right, bottom) = any ? (MathF.Min(left, l), MathF.Min(top, t), MathF.Max(right, r), MathF.Max(bottom, b)) : (l, t, r, b);
                any = true;
            }
            node.Runs = runs.ToArray();
            node.Verbs = [];
            node.Points = [];
            node.HasBox = any;
            (node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight) = any ? (left, top, right - left, bottom - top) : (0, 0, 0, 0);
        }

        /// <summary>The chunk's runs from <paramref name="first"/> moved by text-anchor: by its advance at end, half of it at middle.</summary>
        private static void Anchor(List<SvgTextRun> runs, int first, float start, float end, byte anchor, List<(float Left, float Top, float Right, float Bottom)> boxes)
        {
            float shift = anchor switch { 1 => -(end - start) / 2, 2 => -(end - start), _ => 0 };
            if (shift == 0)
                return;
            for (int r = first; r < runs.Count; r++)
            {
                float[] p = runs[r].Points;
                for (int i = 0; i < p.Length; i += 2)
                    p[i] += shift;
                boxes[r] = (boxes[r].Left + shift, boxes[r].Top, boxes[r].Right + shift, boxes[r].Bottom);
            }
        }

        /// <summary>The element's pieces in tree order: its positioning attributes' first values, then its text and its tspans'.</summary>
        private static void Collect(Element element, byte anchor, float vw, float vh, float scale, List<Piece> pieces, bool root)
        {
            AtomTable atoms = element.Document.Atoms;
            float em = element.Style is { } style ? style.FontSize / scale : 16;
            if (!root && element.Style is { } own && !(element.Parent is Element { Style: { } up } && own.TextAnchor.Equals(up.TextAnchor)))
                anchor = AnchorOf(own.TextAnchor.Keyword);      // inherited, it stays the text's (an instance's from its use)
            string x = First(Attribute(element, atoms, "x")), y = First(Attribute(element, atoms, "y"));
            string dx = First(Attribute(element, atoms, "dx")), dy = First(Attribute(element, atoms, "dy"));
            bool hasX = x != null, hasY = y != null;
            pieces.Add(new Piece(element, "", true, Length(x, vw, em), Length(y, vh, em), Length(dx, vw, em), Length(dy, vh, em), hasX || root, hasY || root, anchor));
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is TextNode text)
                    pieces.Add(new Piece(element, text.Data, false, 0, 0, 0, 0, false, false, anchor));
                else if (child is Element { Namespace: ElementNamespace.Svg } e && atoms.Name(e.Tag) is "tspan" or "a" && !SvgScene.IsNotRendered(e.Style))
                    Collect(e, anchor, vw, vh, scale, pieces, false);
            }
        }

        internal static byte AnchorOf(int keyword) => keyword == CssKeywords.Middle ? (byte)1 : keyword == CssKeywords.End ? (byte)2 : (byte)0;

        private static string Attribute(Element element, AtomTable atoms, string name)
        {
            int atom = atoms.Find(name);
            return atom == AtomTable.None ? null : element.GetAttribute(atom);
        }

        /// <summary>A list's first value: the rest position characters one by one, which is left out.</summary>
        private static string First(string list)
        {
            if (list == null)
                return null;
            string[] parts = list.Split([' ', ',', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : null;
        }

        /// <summary>A length in user units, its em and ex of the element's font size.</summary>
        private static float Length(string value, float basis, float em)
        {
            if (value == null)
                return 0;
            if (value.EndsWith("em", StringComparison.OrdinalIgnoreCase) || value.EndsWith("ex", StringComparison.OrdinalIgnoreCase))
            {
                bool ex = value.EndsWith("ex", StringComparison.OrdinalIgnoreCase);
                return float.TryParse(value.AsSpan(0, value.Length - 2), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float n)
                    ? n * em * (ex ? 0.5f : 1) : 0;
            }
            return SvgParser.Length(value, basis, out _);
        }

        /// <summary>White space as <c>white-space: normal</c> collapses it across the pieces: runs of it one space, none at the text's ends.</summary>
        private static void Collapse(List<Piece> pieces)
        {
            bool space = true;              // at the start, a space is dropped
            var text = new System.Text.StringBuilder();
            for (int p = 0; p < pieces.Count; p++)
            {
                if (pieces[p].Positioned)
                    continue;
                text.Clear();
                foreach (char c in pieces[p].Text)
                {
                    bool white = c is ' ' or '\t' or '\n' or '\r';
                    if (white && space)
                        continue;
                    text.Append(white ? ' ' : c);
                    space = white;
                }
                pieces[p] = pieces[p] with { Text = text.ToString() };
            }
            for (int p = pieces.Count - 1; p >= 0; p--)
            {
                if (pieces[p].Positioned)
                    continue;
                if (pieces[p].Text.Length > 0)
                {
                    if (pieces[p].Text[^1] == ' ')
                        pieces[p] = pieces[p] with { Text = pieces[p].Text[..^1] };
                    break;
                }
            }
        }
    }
}
