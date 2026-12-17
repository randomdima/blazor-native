using System;
using BlazorNative.Images;
using BlazorNative.Paint;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// Paints what a <see cref="PathRasterizer"/> covers into a bitmap (HTML §4.12.5.1.19's drawing model): the paint's
    /// premultiplied colour at each covered pixel, times the coverage, the global alpha and the clip, composited onto the
    /// bitmap by the operator. An operator that changes what the shape does not cover (copy, source-in, source-out,
    /// destination-in, destination-atop) is applied over the whole clip region, the shape gathered first.
    /// </summary>
    internal sealed class CanvasRaster : ICoverageSink
    {
        private readonly PathRasterizer _path = new PathRasterizer();
        private float[] _paint = new float[256];
        private float[] _mask = [];                     // the gathered coverage, for the unbounded operators
        private bool _gathering;

        private byte[] _pixels;
        private int _width, _height;
        private CanvasPaint _source;
        private Affine _inverse;
        private float _alpha;
        private CanvasComposite _op;
        private float[] _clip;
        private int _x0, _y0, _x1, _y1;                 // what changed

        public PathRasterizer Path => _path;

        /// <summary>Starts a shape over <paramref name="bitmap"/>: <see cref="Path"/> takes its edges, <see cref="Draw"/> paints them.</summary>
        public void Begin(CanvasBitmap bitmap)
        {
            _path.Begin(bitmap.Width, bitmap.Height);
            _rect = false;
        }

        // An axis-aligned rectangle in device px, covered exactly instead of the path (BeginRect).
        private bool _rect;
        private float _rectX0, _rectY0, _rectX1, _rectY1;
        private float[] _rowCoverage = [];

        /// <summary>
        /// Starts a shape that is an axis-aligned rectangle in device px (a rectangle, an image drawn, under a transform that
        /// only scales and moves): its coverage is the overlap of each pixel with it, exactly what the path's scanlines approach.
        /// </summary>
        public void BeginRect(CanvasBitmap bitmap, float x0, float y0, float x1, float y1)
        {
            (_rectX0, _rectY0, _rectX1, _rectY1) = (MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(x0, x1), MathF.Max(y0, y1));
            _rect = true;
        }

        private void Cover(bool evenOdd)
        {
            if (!_rect)
            {
                _path.Cover(evenOdd, this);
                return;
            }
            float x0 = MathF.Max(_rectX0, 0), x1 = MathF.Min(_rectX1, _width), y0 = MathF.Max(_rectY0, 0), y1 = MathF.Min(_rectY1, _height);
            if (!(x1 > x0) || !(y1 > y0))
                return;
            int left = (int)x0, right = (int)MathF.Ceiling(x1), count = right - left;
            if (_rowCoverage.Length < count)
                _rowCoverage = new float[count];
            Span<float> row = _rowCoverage.AsSpan(0, count);
            for (int y = (int)y0; y < y1; y++)
            {
                float vertical = MathF.Min(y + 1, y1) - MathF.Max(y, y0);
                for (int i = 0; i < count; i++)
                    row[i] = vertical * (MathF.Min(left + i + 1, x1) - MathF.Max(left + i, x0));
                Row(y, left, row);
            }
        }

        /// <summary>
        /// Paints the shape's edges with <paramref name="paint"/> (in the user space <paramref name="inverse"/> leads back to)
        /// at <paramref name="alpha"/>, composited by <paramref name="op"/>, inside <paramref name="clip"/> (a coverage per
        /// pixel; null for none).
        /// </summary>
        public void Draw(CanvasBitmap bitmap, bool evenOdd, CanvasPaint paint, Affine inverse, float alpha, CanvasComposite op, float[] clip)
        {
            (_pixels, _width, _height, _source, _inverse, _alpha, _op, _clip) = (bitmap.Data, bitmap.Width, bitmap.Height, paint, inverse, alpha, op, clip);
            (_x0, _y0, _x1, _y1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
            if (bitmap.Width == 0 || bitmap.Height == 0 || alpha <= 0 && Bounded(op))
                return;
            if (Bounded(op))
            {
                Cover(evenOdd);
                if (_x1 > _x0)
                    bitmap.Changed(_x0, _y0, _x1, _y1);
                return;
            }
            int size = bitmap.Width * bitmap.Height;
            if (_mask.Length < size)
                _mask = new float[size];
            else
                Array.Clear(_mask, 0, size);
            _gathering = true;
            try
            {
                Cover(evenOdd);
            }
            finally
            {
                _gathering = false;
            }
            for (int y = 0; y < bitmap.Height; y++)
                Blend(y, 0, _mask.AsSpan(y * _width, _width), unbounded: true);
            bitmap.Changed(0, 0, bitmap.Width, bitmap.Height);
        }

        /// <summary>Whether the operator leaves alone what the source does not cover.</summary>
        private static bool Bounded(CanvasComposite op) => op is not (CanvasComposite.Copy or CanvasComposite.SourceIn or CanvasComposite.SourceOut
            or CanvasComposite.DestinationIn or CanvasComposite.DestinationAtop);

        public void Row(int y, int x0, ReadOnlySpan<float> coverage)
        {
            if (_gathering)
            {
                coverage.CopyTo(_mask.AsSpan(y * _width + x0));
                return;
            }
            Blend(y, x0, coverage, unbounded: false);
        }

        private void Blend(int y, int x0, ReadOnlySpan<float> coverage, bool unbounded)
        {
            int count = coverage.Length;
            if (!unbounded && _clip == null && _source.Solid is { } solid && SolidRow(y, x0, coverage, solid))
                return;
            if (_paint.Length < count * 4)
                _paint = new float[count * 8];
            Span<float> paint = _paint.AsSpan(0, count * 4);
            _source.Row(y, x0, paint, _inverse);
            int line = y * _width;
            bool touched = false;
            for (int i = 0; i < count; i++)
            {
                float clip = _clip?[line + x0 + i] ?? 1;
                float c = coverage[i] * _alpha;
                if (!unbounded)
                {
                    c *= clip;
                    if (c <= 0)
                        continue;
                }
                else if (clip <= 0)
                    continue;
                int at = (line + x0 + i) * 4;
                float sr = paint[i * 4] * c, sg = paint[i * 4 + 1] * c, sb = paint[i * 4 + 2] * c, sa = paint[i * 4 + 3] * c;
                float dr = _pixels[at] / 255f, dg = _pixels[at + 1] / 255f, db = _pixels[at + 2] / 255f, da = _pixels[at + 3] / 255f;
                (float r, float g, float b, float a) = Composite(_op, sr, sg, sb, sa, dr, dg, db, da);
                if (unbounded && clip < 1)
                    (r, g, b, a) = (dr + (r - dr) * clip, dg + (g - dg) * clip, db + (b - db) * clip, da + (a - da) * clip);
                _pixels[at] = Byte(r);
                _pixels[at + 1] = Byte(g);
                _pixels[at + 2] = Byte(b);
                _pixels[at + 3] = Byte(a);
                touched = true;
            }
            if (touched && !unbounded)
            {
                _x0 = Math.Min(_x0, x0);
                _x1 = Math.Max(_x1, x0 + count);
                _y0 = Math.Min(_y0, y);
                _y1 = Math.Max(_y1, y + 1);
            }
        }

        /// <summary>
        /// A colour over a row without a clip, the commonest drawing (rectangles, text, clearing): its fully covered pixels
        /// written, or cleared, without the general path's arithmetic, which takes the edges. False for an operator it does
        /// not take.
        /// </summary>
        private bool SolidRow(int y, int x0, ReadOnlySpan<float> coverage, (float R, float G, float B, float A) solid)
        {
            bool over = _op == CanvasComposite.SourceOver, clear = _op == CanvasComposite.DestinationOut;
            if (!BitConverter.IsLittleEndian || !(over || clear) || solid.A * _alpha < 1)
                return false;
            uint colour = (uint)Byte(solid.R) | (uint)Byte(solid.G) << 8 | (uint)Byte(solid.B) << 16 | 0xFF000000u;
            Span<uint> row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_pixels.AsSpan((y * _width + x0) * 4, coverage.Length * 4));
            for (int i = 0; i < coverage.Length; i++)
            {
                float c = coverage[i];
                if (c >= 1)
                    row[i] = clear ? 0 : colour;
                else if (c > 0)
                {
                    int at = (y * _width + x0 + i) * 4;
                    float dr = _pixels[at] / 255f, dg = _pixels[at + 1] / 255f, db = _pixels[at + 2] / 255f, da = _pixels[at + 3] / 255f;
                    (float r, float g, float b, float a) = Composite(_op, solid.R * c, solid.G * c, solid.B * c, solid.A * c, dr, dg, db, da);
                    (_pixels[at], _pixels[at + 1], _pixels[at + 2], _pixels[at + 3]) = (Byte(r), Byte(g), Byte(b), Byte(a));
                }
            }
            _x0 = Math.Min(_x0, x0);
            _x1 = Math.Max(_x1, x0 + coverage.Length);
            _y0 = Math.Min(_y0, y);
            _y1 = Math.Max(_y1, y + 1);
            return true;
        }

        private static byte Byte(float v) => (byte)(Math.Clamp(v, 0, 1) * 255 + 0.5f);

        /// <summary>The operator on premultiplied source and destination (Compositing and Blending 1 §9 and §10).</summary>
        internal static (float R, float G, float B, float A) Composite(CanvasComposite op, float sr, float sg, float sb, float sa, float dr, float dg, float db, float da)
        {
            switch (op)
            {
                case CanvasComposite.SourceOver:
                    return (sr + dr * (1 - sa), sg + dg * (1 - sa), sb + db * (1 - sa), sa + da * (1 - sa));
                case CanvasComposite.SourceIn:
                    return (sr * da, sg * da, sb * da, sa * da);
                case CanvasComposite.SourceOut:
                    return (sr * (1 - da), sg * (1 - da), sb * (1 - da), sa * (1 - da));
                case CanvasComposite.SourceAtop:
                    return (sr * da + dr * (1 - sa), sg * da + dg * (1 - sa), sb * da + db * (1 - sa), da);
                case CanvasComposite.DestinationOver:
                    return (sr * (1 - da) + dr, sg * (1 - da) + dg, sb * (1 - da) + db, sa * (1 - da) + da);
                case CanvasComposite.DestinationIn:
                    return (dr * sa, dg * sa, db * sa, da * sa);
                case CanvasComposite.DestinationOut:
                    return (dr * (1 - sa), dg * (1 - sa), db * (1 - sa), da * (1 - sa));
                case CanvasComposite.DestinationAtop:
                    return (sr * (1 - da) + dr * sa, sg * (1 - da) + dg * sa, sb * (1 - da) + db * sa, sa);
                case CanvasComposite.Lighter:
                    return (MathF.Min(1, sr + dr), MathF.Min(1, sg + dg), MathF.Min(1, sb + db), MathF.Min(1, sa + da));
                case CanvasComposite.Copy:
                    return (sr, sg, sb, sa);
                case CanvasComposite.Xor:
                    return (sr * (1 - da) + dr * (1 - sa), sg * (1 - da) + dg * (1 - sa), sb * (1 - da) + db * (1 - sa), sa * (1 - da) + da * (1 - sa));
            }
            // A blend mode, source-over with the blended colour where both are (§10.1).
            float a = sa + da * (1 - sa);
            if (sa <= 0 || da <= 0)
                return (sr + dr * (1 - sa), sg + dg * (1 - sa), sb + db * (1 - sa), a);
            float csr = sr / sa, csg = sg / sa, csb = sb / sa, cdr = dr / da, cdg = dg / da, cdb = db / da;
            float br, bg, bb;
            if (op >= CanvasComposite.Hue)
                (br, bg, bb) = NonSeparable(op, csr, csg, csb, cdr, cdg, cdb);
            else
                (br, bg, bb) = (Separable(op, csr, cdr), Separable(op, csg, cdg), Separable(op, csb, cdb));
            float both = sa * da;
            return (sr * (1 - da) + dr * (1 - sa) + both * br, sg * (1 - da) + dg * (1 - sa) + both * bg, sb * (1 - da) + db * (1 - sa) + both * bb, a);
        }

        private static float Separable(CanvasComposite op, float s, float d) => op switch
        {
            CanvasComposite.Multiply => s * d,
            CanvasComposite.Screen => s + d - s * d,
            CanvasComposite.Overlay => HardLight(d, s),
            CanvasComposite.Darken => MathF.Min(s, d),
            CanvasComposite.Lighten => MathF.Max(s, d),
            CanvasComposite.ColorDodge => d <= 0 ? 0 : s >= 1 ? 1 : MathF.Min(1, d / (1 - s)),
            CanvasComposite.ColorBurn => d >= 1 ? 1 : s <= 0 ? 0 : 1 - MathF.Min(1, (1 - d) / s),
            CanvasComposite.HardLight => HardLight(s, d),
            CanvasComposite.SoftLight => SoftLight(s, d),
            CanvasComposite.Difference => MathF.Abs(s - d),
            CanvasComposite.Exclusion => s + d - 2 * s * d,
            _ => s,
        };

        private static float HardLight(float s, float d) => s <= 0.5f ? d * 2 * s : d + (2 * s - 1) - d * (2 * s - 1);

        private static float SoftLight(float s, float d)
        {
            if (s <= 0.5f)
                return d - (1 - 2 * s) * d * (1 - d);
            float dd = d <= 0.25f ? ((16 * d - 12) * d + 4) * d : MathF.Sqrt(d);
            return d + (2 * s - 1) * (dd - d);
        }

        private static (float, float, float) NonSeparable(CanvasComposite op, float sr, float sg, float sb, float dr, float dg, float db) => op switch
        {
            CanvasComposite.Hue => SetLum(SetSat(sr, sg, sb, Sat(dr, dg, db)), Lum(dr, dg, db)),
            CanvasComposite.Saturation => SetLum(SetSat(dr, dg, db, Sat(sr, sg, sb)), Lum(dr, dg, db)),
            CanvasComposite.Color => SetLum((sr, sg, sb), Lum(dr, dg, db)),
            _ => SetLum((dr, dg, db), Lum(sr, sg, sb)),
        };

        private static float Lum(float r, float g, float b) => 0.3f * r + 0.59f * g + 0.11f * b;

        private static float Sat(float r, float g, float b) => MathF.Max(r, MathF.Max(g, b)) - MathF.Min(r, MathF.Min(g, b));

        private static (float, float, float) SetLum((float R, float G, float B) c, float l)
        {
            float d = l - Lum(c.R, c.G, c.B);
            float r = c.R + d, g = c.G + d, b = c.B + d;
            float lum = Lum(r, g, b), n = MathF.Min(r, MathF.Min(g, b)), x = MathF.Max(r, MathF.Max(g, b));
            if (n < 0)
                (r, g, b) = (lum + (r - lum) * lum / (lum - n), lum + (g - lum) * lum / (lum - n), lum + (b - lum) * lum / (lum - n));
            if (x > 1)
                (r, g, b) = (lum + (r - lum) * (1 - lum) / (x - lum), lum + (g - lum) * (1 - lum) / (x - lum), lum + (b - lum) * (1 - lum) / (x - lum));
            return (r, g, b);
        }

        private static (float, float, float) SetSat(float r, float g, float b, float s)
        {
            float max = MathF.Max(r, MathF.Max(g, b)), min = MathF.Min(r, MathF.Min(g, b));
            if (max <= min)
                return (0, 0, 0);
            return ((r - min) * s / (max - min), (g - min) * s / (max - min), (b - min) * s / (max - min));
        }
    }

    /// <summary>
    /// <c>drawImage()</c>'s paint: the source rectangle of an image mapped onto the destination rectangle in user space,
    /// sampled within the source rectangle (its edge texels repeated, never its neighbours').
    /// </summary>
    internal sealed class ImagePaint : CanvasPaint
    {
        public CanvasImageSource Image;
        public float SourceX, SourceY, SourceWidth, SourceHeight, DestinationX, DestinationY, DestinationWidth, DestinationHeight;
        public bool Smooth;

        internal override void Row(int y, int x0, Span<float> rgba, in Affine inverse)
        {
            float scaleX = SourceWidth / DestinationWidth, scaleY = SourceHeight / DestinationHeight;
            int left = Math.Max(0, (int)MathF.Floor(SourceX)), top = Math.Max(0, (int)MathF.Floor(SourceY));
            int right = Math.Min(Image.Width, (int)MathF.Ceiling(SourceX + SourceWidth)), bottom = Math.Min(Image.Height, (int)MathF.Ceiling(SourceY + SourceHeight));
            float py = y + 0.5f;
            for (int i = 0; i < rgba.Length; i += 4)
            {
                (float ux, float uy) = inverse.Apply(x0 + i / 4 + 0.5f, py);
                float u = SourceX + (ux - DestinationX) * scaleX, v = SourceY + (uy - DestinationY) * scaleY;
                Image.Sample(u, v, Smooth, false, false, left, top, right, bottom, rgba.Slice(i, 4));
            }
        }
    }
}
