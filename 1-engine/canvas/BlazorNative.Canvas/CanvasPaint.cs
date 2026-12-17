using System;
using System.Collections.Generic;
using BlazorNative.Paint;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// What a fill or a stroke paints with (HTML §4.12.5.1.10): a colour, a gradient or a pattern. Gradients and patterns are
    /// in the user space of the transform the shape is drawn under.
    /// </summary>
    public abstract class CanvasPaint
    {
        private protected CanvasPaint()
        {
        }

        /// <summary>A binding's object for the paint (a script's <c>CanvasGradient</c>), which the engine never reads.</summary>
        public object HostData { get; set; }

        /// <summary>
        /// The premultiplied colours of row <paramref name="y"/>'s pixels from <paramref name="x0"/> on, four floats a pixel in
        /// [0, 1], for a shape drawn under <paramref name="inverse"/> (device px to user units).
        /// </summary>
        internal abstract void Row(int y, int x0, Span<float> rgba, in Affine inverse);

        /// <summary>The colour when the paint is one, premultiplied; null for a gradient or pattern.</summary>
        internal virtual (float R, float G, float B, float A)? Solid => null;
    }

    /// <summary>A colour (straight 0xRRGGBBAA).</summary>
    public sealed class CanvasColor : CanvasPaint
    {
        public static readonly CanvasColor Black = new CanvasColor(0x000000FF);

        private readonly (float R, float G, float B, float A) _premultiplied;

        public CanvasColor(uint rgba)
        {
            Rgba = rgba;
            float a = (rgba & 0xFF) / 255f;
            _premultiplied = ((rgba >> 24) / 255f * a, (rgba >> 16 & 0xFF) / 255f * a, (rgba >> 8 & 0xFF) / 255f * a, a);
        }

        public uint Rgba { get; }

        internal override (float R, float G, float B, float A)? Solid => _premultiplied;

        internal override void Row(int y, int x0, Span<float> rgba, in Affine inverse)
        {
            (float r, float g, float b, float a) = _premultiplied;
            for (int i = 0; i < rgba.Length; i += 4)
                (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (r, g, b, a);
        }
    }

    /// <summary>
    /// A gradient (HTML §4.12.5.1.10's <c>CanvasGradient</c>): linear between two points, radial between two circles, or
    /// conic about a point, its stops interpolated in sRGB with alpha not premultiplied, and padded past its ends.
    /// </summary>
    public sealed class CanvasGradient : CanvasPaint
    {
        private enum Kind : byte { Linear, Radial, Conic }

        private readonly Kind _kind;
        private readonly float _x0, _y0, _r0, _x1, _y1, _r1, _angle;
        private readonly List<(float Offset, uint Rgba)> _stops = new List<(float, uint)>();
        private float[] _table;                                 // 256 premultiplied colours along t, made on first use

        private CanvasGradient(Kind kind, float x0, float y0, float r0, float x1, float y1, float r1, float angle)
            => (_kind, _x0, _y0, _r0, _x1, _y1, _r1, _angle) = (kind, x0, y0, r0, x1, y1, r1, angle);

        public static CanvasGradient Linear(float x0, float y0, float x1, float y1) => new CanvasGradient(Kind.Linear, x0, y0, 0, x1, y1, 0, 0);

        /// <returns>Null for a negative radius (the binding's <c>IndexSizeError</c>).</returns>
        public static CanvasGradient Radial(float x0, float y0, float r0, float x1, float y1, float r1)
            => r0 < 0 || r1 < 0 ? null : new CanvasGradient(Kind.Radial, x0, y0, r0, x1, y1, r1, 0);

        /// <summary>A conic gradient about (x, y), starting at <paramref name="startAngle"/> radians from the x axis, clockwise.</summary>
        public static CanvasGradient Conic(float startAngle, float x, float y) => new CanvasGradient(Kind.Conic, x, y, 0, 0, 0, 0, startAngle);

        /// <summary><c>addColorStop()</c>: a stop at <paramref name="offset"/> in [0, 1]; stops at one offset keep their order.</summary>
        /// <returns>False for an offset outside [0, 1] (the binding's <c>IndexSizeError</c>).</returns>
        public bool AddColorStop(float offset, uint rgba)
        {
            if (!(offset >= 0 && offset <= 1))
                return false;
            int at = _stops.Count;
            while (at > 0 && _stops[at - 1].Offset > offset)
                at--;
            _stops.Insert(at, (offset, rgba));
            _table = null;
            return true;
        }

        internal override void Row(int y, int x0, Span<float> rgba, in Affine inverse)
        {
            if (_stops.Count == 0)
            {
                rgba.Clear();                                   // no stops: transparent black
                return;
            }
            float[] table = _table ??= Table();
            float py = y + 0.5f;
            for (int i = 0; i < rgba.Length; i += 4)
            {
                (float ux, float uy) = inverse.Apply(x0 + i / 4 + 0.5f, py);
                float t = Position(ux, uy);
                if (float.IsNaN(t))
                {
                    (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (0, 0, 0, 0);
                    continue;
                }
                int k = (int)MathF.Round(Math.Clamp(t, 0, 1) * 255) * 4;
                (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (table[k], table[k + 1], table[k + 2], table[k + 3]);
            }
        }

        /// <summary>Where (x, y) lies along the gradient: 0 at its start, 1 at its end; NaN where a radial gradient paints nothing.</summary>
        private float Position(float x, float y)
        {
            switch (_kind)
            {
                case Kind.Linear:
                {
                    float dx = _x1 - _x0, dy = _y1 - _y0, length = dx * dx + dy * dy;
                    return length == 0 ? float.NaN : ((x - _x0) * dx + (y - _y0) * dy) / length;
                }
                case Kind.Conic:
                {
                    float angle = MathF.Atan2(y - _y0, x - _x0) - _angle;
                    float turn = angle / (2 * MathF.PI);
                    return turn - MathF.Floor(turn);
                }
                default:
                    return Radial(x, y);
            }
        }

        /// <summary>
        /// The two-circle gradient (HTML §4.12.5.1.10): the largest t with r(t) ≥ 0 whose circle passes through the point,
        /// circles interpolated between the start and end ones.
        /// </summary>
        private float Radial(float x, float y)
        {
            float cdx = _x1 - _x0, cdy = _y1 - _y0, dr = _r1 - _r0;
            float px = x - _x0, py = y - _y0;
            float a = cdx * cdx + cdy * cdy - dr * dr;
            float b = px * cdx + py * cdy + _r0 * dr;
            float c = px * px + py * py - _r0 * _r0;
            if (MathF.Abs(a) < 1e-6f)
            {
                if (b == 0)
                    return float.NaN;
                float t = c / (2 * b);
                return _r0 + t * dr >= 0 ? t : float.NaN;
            }
            float discriminant = b * b - a * c;
            if (discriminant < 0)
                return float.NaN;
            float root = MathF.Sqrt(discriminant);
            float t1 = (b + root) / a, t2 = (b - root) / a;
            float high = MathF.Max(t1, t2), low = MathF.Min(t1, t2);
            if (_r0 + high * dr >= 0)
                return high;
            return _r0 + low * dr >= 0 ? low : float.NaN;
        }

        private float[] Table()
        {
            var table = new float[256 * 4];
            for (int i = 0; i < 256; i++)
            {
                float t = i / 255f;
                int after = 0;
                while (after < _stops.Count && _stops[after].Offset <= t)
                    after++;
                (float r, float g, float b, float a) color;
                if (after == 0)
                    color = Premultiplied(_stops[0].Rgba);
                else if (after == _stops.Count)
                    color = Premultiplied(_stops[^1].Rgba);
                else
                {
                    (float o0, uint c0) = _stops[after - 1];
                    (float o1, uint c1) = _stops[after];
                    // Straight colours interpolated, alpha not premultiplied (HTML §4.12.5.1.10), then premultiplied.
                    float f = o1 > o0 ? (t - o0) / (o1 - o0) : 1;
                    float a = Lerp(c0 & 0xFF, c1 & 0xFF, f) / 255;
                    color = (Lerp(c0 >> 24, c1 >> 24, f) / 255 * a, Lerp(c0 >> 16 & 0xFF, c1 >> 16 & 0xFF, f) / 255 * a,
                        Lerp(c0 >> 8 & 0xFF, c1 >> 8 & 0xFF, f) / 255 * a, a);
                }
                (table[i * 4], table[i * 4 + 1], table[i * 4 + 2], table[i * 4 + 3]) = color;
            }
            return table;
        }

        private static float Lerp(uint a, uint b, float f) => a + ((float)b - a) * f;

        private static (float R, float G, float B, float A) Premultiplied(uint rgba)
        {
            float a = (rgba & 0xFF) / 255f;
            return ((rgba >> 24) / 255f * a, (rgba >> 16 & 0xFF) / 255f * a, (rgba >> 8 & 0xFF) / 255f * a, a);
        }
    }

    /// <summary>How a pattern repeats (<c>createPattern()</c>'s repetition).</summary>
    public enum CanvasRepetition : byte
    {
        Repeat,
        RepeatX,
        RepeatY,
        NoRepeat,
    }

    /// <summary>A pattern (HTML §4.12.5.1.10's <c>CanvasPattern</c>): an image repeated from the origin, placed by its own transform.</summary>
    public sealed class CanvasPattern : CanvasPaint
    {
        private readonly CanvasImageSource _image;
        private readonly CanvasRepetition _repetition;
        private Affine _inverse = Affine.Identity;

        public CanvasPattern(CanvasImageSource image, CanvasRepetition repetition) => (_image, _repetition) = (image, repetition);

        /// <summary>Whether the pattern samples smoothly: the context's <c>imageSmoothingEnabled</c> when it draws.</summary>
        internal bool Smooth { get; set; } = true;

        /// <summary><c>setTransform()</c>: from the pattern's space to the user space it is drawn in.</summary>
        public void SetTransform(Affine transform) => _inverse = transform.Inverse();

        internal override void Row(int y, int x0, Span<float> rgba, in Affine inverse)
        {
            Affine toImage = _inverse.Then(inverse);
            float py = y + 0.5f;
            for (int i = 0; i < rgba.Length; i += 4)
            {
                (float u, float v) = toImage.Apply(x0 + i / 4 + 0.5f, py);
                bool outside = (_repetition is CanvasRepetition.RepeatY or CanvasRepetition.NoRepeat && (u < 0 || u >= _image.Width))
                               || (_repetition is CanvasRepetition.RepeatX or CanvasRepetition.NoRepeat && (v < 0 || v >= _image.Height));
                if (outside)
                {
                    (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (0, 0, 0, 0);
                    continue;
                }
                _image.Sample(u, v, Smooth, wrapX: _repetition is CanvasRepetition.Repeat or CanvasRepetition.RepeatX,
                    wrapY: _repetition is CanvasRepetition.Repeat or CanvasRepetition.RepeatY, rgba.Slice(i, 4));
            }
        }
    }
}
