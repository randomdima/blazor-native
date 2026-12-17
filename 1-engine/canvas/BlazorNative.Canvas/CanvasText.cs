using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BlazorNative.Layout;
using BlazorNative.Paint;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// <c>measureText()</c>'s answer (HTML §4.12.5.1.5's <c>TextMetrics</c>), in CSS px: the advance, the ink's extent from
    /// the anchor point, and the font's ascent and descent and baselines from the context's <c>textBaseline</c>.
    /// </summary>
    public readonly record struct CanvasTextMetrics(float Width, float ActualLeft, float ActualRight, float FontAscent, float FontDescent,
        float ActualAscent, float ActualDescent, float EmAscent, float EmDescent, float Hanging, float Alphabetic, float Ideographic);

    /// <summary>A canvas's text (HTML §4.12.5.1.5): shaped by the text port, drawn as the glyphs' outlines filled or stroked.</summary>
    internal static class CanvasText
    {
        private static readonly ConditionalWeakTable<ITextPort, Dictionary<(int Font, int Glyph), GlyphOutlineStep[]>> Outlines = new ConditionalWeakTable<ITextPort, Dictionary<(int, int), GlyphOutlineStep[]>>();

        /// <summary>A shaped run: its font in the port, its glyphs and its advance in px.</summary>
        public readonly record struct Run(int Font, List<TextGlyph> Glyphs, float Width, FontMetrics Metrics);

        /// <summary>The text shaped in <paramref name="font"/>, ASCII white space as spaces (the standard's text preparation).</summary>
        public static Run Shape(ITextPort port, CanvasFont font, string text)
        {
            int id = port.MatchFont(font.Families, font.Weight, font.Italic);
            var glyphs = new List<TextGlyph>();
            string prepared = text.AsSpan().IndexOfAny("\t\n\f\r") >= 0
                ? text.Replace('\t', ' ').Replace('\n', ' ').Replace('\f', ' ').Replace('\r', ' ')
                : text;
            if (prepared.Length > 0)
                port.Shape(id, font.Size, prepared, glyphs);
            float width = 0;
            foreach (TextGlyph glyph in glyphs)
                width += glyph.Advance;
            return new Run(id, glyphs, width, port.Metrics(id, font.Size));
        }

        /// <summary>The ascent and descent of the font's em box in px: its size split as its ascent and descent are.</summary>
        private static (float Ascent, float Descent) Em(in Run run, float size)
        {
            float total = run.Metrics.Ascent + run.Metrics.Descent;
            return total > 0 ? (size * run.Metrics.Ascent / total, size * run.Metrics.Descent / total) : (size * 0.8f, size * 0.2f);
        }

        /// <summary>How far below the anchor's y the alphabetic baseline lies for <paramref name="baseline"/>.</summary>
        public static float BaselineShift(in Run run, float size, CanvasTextBaseline baseline)
        {
            (float emAscent, float emDescent) = Em(run, size);
            return baseline switch
            {
                CanvasTextBaseline.Top => emAscent,
                CanvasTextBaseline.Hanging => run.Metrics.Ascent * 0.8f,
                CanvasTextBaseline.Middle => (emAscent - emDescent) / 2,
                CanvasTextBaseline.Ideographic or CanvasTextBaseline.Bottom => -emDescent,
                _ => 0,
            };
        }

        /// <summary>How far left of the anchor's x the text starts for <paramref name="align"/> (left to right).</summary>
        public static float AlignShift(float width, CanvasTextAlign align) => align switch
        {
            CanvasTextAlign.End or CanvasTextAlign.Right => width,
            CanvasTextAlign.Center => width / 2,
            _ => 0,
        };

        /// <summary>
        /// The run's glyph outlines added to <paramref name="path"/> through <paramref name="m"/>, the pen from
        /// (<paramref name="x"/>, <paramref name="y"/>) on the alphabetic baseline, advances scaled by <paramref name="scaleX"/>.
        /// </summary>
        public static void AddOutlines(ITextPort port, in Run run, float size, float x, float y, float scaleX, Affine m, CanvasPath path)
        {
            Dictionary<(int, int), GlyphOutlineStep[]> cache = Outlines.GetValue(port, static _ => new Dictionary<(int, int), GlyphOutlineStep[]>());
            Affine saved = path.Transform;
            float pen = 0;
            var steps = new List<GlyphOutlineStep>();
            foreach (TextGlyph glyph in run.Glyphs)
            {
                GlyphOutlineStep[] outline;
                lock (cache)
                {
                    if (!cache.TryGetValue((run.Font, glyph.Glyph), out outline))
                    {
                        steps.Clear();
                        outline = port.GlyphOutline(run.Font, glyph.Glyph, 1, steps) ? steps.ToArray() : [];
                        cache[(run.Font, glyph.Glyph)] = outline;
                    }
                }
                if (outline.Length > 0)
                {
                    // Outlines are in ems at size 1: placed at the pen and scaled to the size.
                    path.Transform = m.Then(new Affine(size * scaleX, 0, 0, size, x + pen * scaleX, y));
                    foreach (GlyphOutlineStep step in outline)
                    {
                        switch (step.Kind)
                        {
                            case GlyphOutlineKind.Move:
                                path.MoveTo(step.X, step.Y);
                                break;
                            case GlyphOutlineKind.Line:
                                path.LineTo(step.X, step.Y);
                                break;
                            case GlyphOutlineKind.Quadratic:
                                path.QuadraticCurveTo(step.ControlX, step.ControlY, step.X, step.Y);
                                break;
                            default:
                                path.ClosePath();
                                break;
                        }
                    }
                }
                pen += glyph.Advance;
            }
            path.Transform = saved;
        }

        /// <summary><c>measureText()</c> of a shaped run under the context's alignment and baseline.</summary>
        public static CanvasTextMetrics Measure(ITextPort port, in Run run, float size, CanvasTextAlign align, CanvasTextBaseline baseline)
        {
            var ink = new CanvasPath();
            AddOutlines(port, run, size, 0, 0, 1, Affine.Identity, ink);
            (float left, float top, float right, float bottom) = ink.Bounds();
            float shiftX = AlignShift(run.Width, align), shiftY = BaselineShift(run, size, baseline);
            (float emAscent, float emDescent) = Em(run, size);
            // Distances from the anchor's baseline, up positive for ascents and baselines, down for descents; the alphabetic
            // baseline lies shiftY below it.
            bool any = !ink.IsEmpty;
            return new CanvasTextMetrics(
                Width: run.Width,
                ActualLeft: any ? shiftX - left : 0,
                ActualRight: any ? right - shiftX : 0,
                FontAscent: run.Metrics.Ascent - shiftY,
                FontDescent: run.Metrics.Descent + shiftY,
                ActualAscent: any ? -top - shiftY : 0,
                ActualDescent: any ? bottom + shiftY : 0,
                EmAscent: emAscent - shiftY,
                EmDescent: emDescent + shiftY,
                Hanging: run.Metrics.Ascent * 0.8f - shiftY,
                Alphabetic: -shiftY,
                Ideographic: -emDescent - shiftY);
        }
    }
}
