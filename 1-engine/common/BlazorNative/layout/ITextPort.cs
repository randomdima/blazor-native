using System;
using System.Collections.Generic;
using BlazorNative.Css;

namespace BlazorNative.Layout
{
    /// <summary>A font's vertical metrics at a size, in px, rounded as Chromium rounds them (ascent and descent to whole pixels).</summary>
    public readonly record struct FontMetrics(float Ascent, float Descent, float LineGap)
    {
        /// <summary>The height of a lower-case x in px, unrounded.</summary>
        public float XHeight { get; init; }
    }

    /// <summary>A shaped glyph as layout sees it: the glyph, the UTF-16 index it came from, and its advance in px.</summary>
    /// <remarks>The glyph id is the port's, passed through to the glyph cache as it is: a glyph from a fallback face carries its face in it.</remarks>
    public readonly record struct TextGlyph(int Glyph, int Cluster, float Advance);

    /// <summary>A step of a glyph's outline (<see cref="ITextPort.GlyphOutline"/>): move, line, quadratic curve, close.</summary>
    public enum GlyphOutlineKind : byte
    {
        Move,
        Line,
        Quadratic,
        Close,
    }

    /// <summary>One step of a glyph's outline in px from the pen, y down: to (<see cref="X"/>, <see cref="Y"/>), a curve through (<see cref="ControlX"/>, <see cref="ControlY"/>).</summary>
    public readonly record struct GlyphOutlineStep(GlyphOutlineKind Kind, float X, float Y, float ControlX = 0, float ControlY = 0);

    /// <summary>A place a line may end: before the UTF-16 index <see cref="Position"/>; mandatory after a line break character.</summary>
    public readonly record struct BreakOpportunity(int Position, bool Mandatory);

    /// <summary>
    /// The text port (UI-Engine-Plan.md §4.6): what layout and paint need of fonts and text, implemented by the text
    /// library. Called per run, never per glyph.
    /// </summary>
    public interface ITextPort
    {
        /// <summary>The font for a style's family list, weight and slant: an id the other calls take.</summary>
        int MatchFont(FontFamily[] families, int weight, bool italic);

        FontMetrics Metrics(int font, float size);

        /// <summary>A font's family, weight and slant, as dumps name it: ids depend on the order fonts were first matched.</summary>
        string FontName(int font);

        /// <summary>A glyph of the font's runs as dumps name it: its id, with its face's name when it is drawn from another face than the font's own.</summary>
        string GlyphName(int font, int glyph);

        /// <summary>Shapes <paramref name="text"/> in <paramref name="font"/> at <paramref name="size"/> px into <paramref name="glyphs"/> (cleared first).</summary>
        void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs);

        /// <summary>The positions in <paramref name="text"/> before which a line may break (cleared first); mandatory ones are flagged.</summary>
        void FindBreaks(ReadOnlySpan<char> text, List<BreakOpportunity> breaks);

        /// <summary>
        /// Appends the outline of <paramref name="glyph"/> (a glyph of font <paramref name="font"/>'s runs, as
        /// <see cref="Shape"/> gives it) at <paramref name="size"/> px to <paramref name="steps"/>; false when the port has
        /// no outlines (a canvas then draws no text: Web-Pages-Plan.md WE23).
        /// </summary>
        bool GlyphOutline(int font, int glyph, float size, List<GlyphOutlineStep> steps) => false;

        /// <summary>
        /// Milliseconds until faces the document's text waits for change what it shows (one arrived, or its text is to be seen
        /// in another meanwhile): 0 once they have, <see cref="ForDocument"/> then giving a port the text is matched through
        /// anew; <see cref="int.MaxValue"/> while nothing is waited for.
        /// </summary>
        int FacesDueMilliseconds => int.MaxValue;

        /// <summary>
        /// The port for a document styled by <paramref name="sheets"/>: the process's port with their <c>@font-face</c> faces,
        /// each loaded once text needs it, through <paramref name="resources"/> relative to its sheet (<paramref name="location"/>
        /// for one without a location of its own), what fails reported; the process's port itself when they define none. A
        /// document's faces are its own: a nested document's port does not see its parent's.
        /// </summary>
        ITextPort ForDocument(IReadOnlyList<CssStyleSheet> sheets, string location, Images.IResourcePort resources, Diagnostics diagnostics);
    }
}
