using System;
using System.IO;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    internal enum SvgVerb : byte { Move, Line, Quadratic, Cubic, Close }

    internal enum SvgLineCap : byte { Butt, Round, Square }

    internal enum SvgLineJoin : byte { Miter, Round, Bevel }

    internal enum SvgItemKind : byte { Shape, PushLayer, PopLayer }

    /// <summary>One painted shape: its path in the document's arrays, in its own user units, and how it is filled and stroked.</summary>
    internal struct SvgShape
    {
        public int FirstVerb, VerbCount, FirstPoint;
        /// <summary>From the shape's user units to the root's (the viewBox's).</summary>
        public Affine Transform;
        /// <summary>Straight 0xRRGGBB00 colours and their alphas, opacities folded in; an alpha of 0 paints nothing.</summary>
        public uint FillRgb, StrokeRgb;
        public float FillAlpha, StrokeAlpha;
        public float StrokeWidth, MiterLimit;
        public bool EvenOdd;
        public SvgLineCap Cap;
        public SvgLineJoin Join;
    }

    /// <summary>A step of the painting order: a shape, or a group's layer opened or composited at an opacity.</summary>
    internal readonly record struct SvgItem(SvgItemKind Kind, int Shape, float Opacity);

    /// <summary>How the viewBox is fitted into the viewport (SVG 1.1 §7.8): an alignment per axis (0 min, 1 mid, 2 max), or none to stretch.</summary>
    internal readonly record struct SvgAspect(bool None, byte AlignX, byte AlignY, bool Slice)
    {
        public static readonly SvgAspect Default = new SvgAspect(false, 1, 1, false);
    }

    /// <summary>
    /// An SVG document as an image (Hosting-Model-Plan.md HM5): the subset icons use, parsed once into flat arrays of path
    /// verbs and points in user units, with each shape's paint resolved, and rasterised at whatever size it is drawn
    /// (<see cref="SvgRasterizer"/>). What the subset lacks is listed in <see cref="Skipped"/>, never an error.
    /// </summary>
    public sealed class SvgDocument
    {
        internal SvgVerb[] Verbs;
        internal float[] Points;
        internal SvgShape[] Shapes;
        internal SvgItem[] Items;
        internal (float X, float Y, float Width, float Height)? ViewBox;
        internal SvgAspect Aspect;
        /// <summary>The root's width and height attributes in CSS px; NaN where absent or a percentage.</summary>
        internal float Width, Height;

        /// <summary>What the subset skipped, each named once: elements, properties and values the engine does not draw.</summary>
        public string[] Skipped { get; internal set; }

        /// <summary>The size an <c>img</c> takes from it, in CSS px (CSS Images 3 §4.1, as Chromium sizes it).</summary>
        /// <remarks>
        /// Width and height from the attributes, either from the other through the viewBox's ratio. With a ratio alone
        /// Chromium fills the available width, and with neither takes 300×150 without a ratio; both are given as the largest
        /// size of the ratio within 300×150, a size with that ratio, which layout's replaced boxes need (Tech-Debt E13).
        /// </remarks>
        public (int Width, int Height) NaturalSize => NaturalSizeOf(Width, Height, ViewBox);

        /// <summary><see cref="NaturalSize"/> from a root's width and height in CSS px (NaN where absent) and its viewBox.</summary>
        internal static (int Width, int Height) NaturalSizeOf(float width, float height, (float X, float Y, float Width, float Height)? viewBox)
        {
            float ratio = viewBox is var (_, _, w, h) && w > 0 && h > 0 ? w / h : float.NaN;
            if (float.IsNaN(width) && !float.IsNaN(height) && !float.IsNaN(ratio))
                width = height * ratio;
            else if (float.IsNaN(height) && !float.IsNaN(width) && !float.IsNaN(ratio))
                height = width / ratio;
            else if (float.IsNaN(width) && float.IsNaN(height))
                (width, height) = float.IsNaN(ratio) ? (DefaultWidth, DefaultHeight) : ratio >= 2 ? (DefaultWidth, DefaultWidth / ratio) : (DefaultHeight * ratio, DefaultHeight);
            width = float.IsNaN(width) ? DefaultWidth : width;
            height = float.IsNaN(height) ? DefaultHeight : height;
            return (Clamp(width), Clamp(height));
        }

        /// <summary>
        /// Its natural dimensions in CSS px and ratio as CSS Images 3 §5.2 sizes a background with them: NaN where it has
        /// none (a width alone and a viewBox give a height through the ratio; a viewBox alone gives only the ratio).
        /// </summary>
        public (float Width, float Height, float Ratio) Intrinsic
        {
            get
            {
                float ratio = ViewBox is var (_, _, w, h) && w > 0 && h > 0 ? w / h
                    : !float.IsNaN(Width) && !float.IsNaN(Height) && Width > 0 && Height > 0 ? Width / Height : float.NaN;
                float width = float.IsNaN(Width) && !float.IsNaN(Height) ? Height * ratio : Width;
                float height = float.IsNaN(Height) && !float.IsNaN(Width) ? Width / ratio : Height;
                return (width, height, ratio);
            }
        }

        private const float DefaultWidth = 300, DefaultHeight = 150;

        private static int Clamp(float px) => (int)MathF.Round(Math.Clamp(px, 0, 1 << 16));

        /// <summary>Markup that starts as SVG does: an XML declaration, a comment, a doctype or an <c>svg</c> tag, after a byte order mark and white space.</summary>
        public static bool Recognises(ReadOnlySpan<byte> data)
        {
            if (data.StartsWith("\uFEFF"u8))
                data = data[3..];
            int i = 0;
            while (i < data.Length && data[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                i++;
            data = data[i..];
            return data.StartsWith("<svg"u8) || data.StartsWith("<?xml"u8) || data.StartsWith("<!--"u8) || data.StartsWith("<!DOCTYPE svg"u8);
        }

        /// <exception cref="InvalidDataException">Not well-formed, not SVG, or past the parser's bounds.</exception>
        public static SvgDocument Parse(ReadOnlySpan<byte> data) => SvgParser.Parse(data);

        /// <summary>From the root's user units to a raster of <paramref name="width"/> × <paramref name="height"/> px (SVG 1.1 §7.8).</summary>
        internal Affine Viewport(int width, int height)
        {
            (float x, float y, float w, float h) = ViewBox ?? (0, 0, float.IsNaN(Width) ? DefaultWidth : Width, float.IsNaN(Height) ? DefaultHeight : Height);
            if (w <= 0 || h <= 0)
                return new Affine(0, 0, 0, 0, 0, 0);
            float sx = width / w, sy = height / h;
            float tx = 0, ty = 0;
            if (!Aspect.None)
            {
                sx = sy = Aspect.Slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
                tx = (width - w * sx) * Aspect.AlignX / 2;
                ty = (height - h * sy) * Aspect.AlignY / 2;
            }
            return new Affine(sx, 0, 0, sy, tx - x * sx, ty - y * sy);
        }
    }
}
