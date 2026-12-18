using System;
using System.Collections.Generic;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>
    /// Rasterises an <see cref="SvgDocument"/> on the CPU at a size in device px (Hosting-Model-Plan.md HM5): each shape
    /// covered by a <see cref="PathRasterizer"/> and painted source-over in premultiplied 8-bit RGBA, groups with an opacity
    /// through a layer.
    /// </summary>
    /// <remarks>Reuses its buffers between shapes and images; one instance per thread.</remarks>
    public sealed class SvgRasterizer
    {
        private const int MaxLayers = 8;

        private readonly PathRasterizer _path = new PathRasterizer();
        private readonly SolidSink _solid = new SolidSink();
        private int _width, _height;
        private readonly List<byte[]> _layers = new List<byte[]>();
        private int _depth;

        /// <summary>The document drawn into <paramref name="width"/> × <paramref name="height"/> px, as straight RGBA.</summary>
        public DecodedImage Rasterize(SvgDocument document, int width, int height)
        {
            (_width, _height) = (width, height);
            _depth = 0;
            byte[] canvas = Layer(0);
            Affine viewport = document.Viewport(width, height);
            foreach (SvgItem item in document.Items)
            {
                switch (item.Kind)
                {
                    case SvgItemKind.Shape:
                        if (_depth < MaxLayers)
                            Shape(document, document.Shapes[item.Shape], viewport, _layers[_depth]);
                        break;
                    case SvgItemKind.PushLayer:
                        if (++_depth < MaxLayers)
                            Layer(_depth);
                        break;
                    case SvgItemKind.PopLayer:
                        if (_depth-- < MaxLayers)
                            Composite(_layers[_depth + 1], _layers[_depth], item.Opacity);
                        break;
                }
            }
            var straight = new byte[width * height * 4];
            for (int i = 0; i < straight.Length; i += 4)
            {
                int alpha = canvas[i + 3];
                if (alpha == 0)
                    continue;
                for (int c = 0; c < 3; c++)
                    straight[i + c] = (byte)Math.Min(255, (canvas[i + c] * 255 + alpha / 2) / alpha);
                straight[i + 3] = (byte)alpha;
            }
            // The canvas's bytes are not kept: a large image leaves no large buffer behind.
            _layers.Clear();
            _solid.Canvas = null;
            return new DecodedImage(width, height, straight);
        }

        private byte[] Layer(int depth)
        {
            while (_layers.Count <= depth)
                _layers.Add(null);
            int size = _width * _height * 4;
            if (_layers[depth] is byte[] existing && existing.Length == size)
                Array.Clear(existing);
            else
                _layers[depth] = new byte[size];
            return _layers[depth];
        }

        private static void Composite(byte[] layer, byte[] below, float opacity)
        {
            for (int i = 0; i < layer.Length; i += 4)
            {
                float alpha = layer[i + 3] * opacity / 255;
                if (alpha <= 0)
                    continue;
                for (int c = 0; c < 4; c++)
                    below[i + c] = (byte)MathF.Round(layer[i + c] * opacity + below[i + c] * (1 - alpha));
            }
        }

        private void Shape(SvgDocument document, in SvgShape shape, Affine viewport, byte[] canvas)
        {
            Affine device = viewport.Then(shape.Transform);
            ReadOnlySpan<SvgVerb> verbs = document.Verbs.AsSpan(shape.FirstVerb, shape.VerbCount);
            ReadOnlySpan<float> points = document.Points.AsSpan(shape.FirstPoint);
            if (shape.FillAlpha > 0)
            {
                _path.Begin(_width, _height);
                _path.Fill(verbs, points, device);
                Paint(canvas, shape.EvenOdd, shape.FillRgb, shape.FillAlpha);
            }
            if (shape.StrokeAlpha > 0 && shape.StrokeWidth > 0)
            {
                _path.Begin(_width, _height);
                _path.Stroke(verbs, points, device, new StrokeStyle(shape.StrokeWidth, shape.Cap, shape.Join, shape.MiterLimit));
                Paint(canvas, false, shape.StrokeRgb, shape.StrokeAlpha);
            }
        }

        private void Paint(byte[] canvas, bool evenOdd, uint rgb, float alpha)
        {
            (_solid.Canvas, _solid.Width) = (canvas, _width);
            (_solid.R, _solid.G, _solid.B, _solid.Alpha) = (rgb >> 24, rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, alpha);
            _path.Cover(evenOdd, _solid);
        }

        /// <summary>A colour at an alpha painted source-over where the path covers.</summary>
        private sealed class SolidSink : ICoverageSink
        {
            public byte[] Canvas;
            public int Width;
            public float R, G, B, Alpha;

            public void Row(int y, int x0, ReadOnlySpan<float> coverage)
            {
                int line = y * Width * 4;
                for (int i = 0; i < coverage.Length; i++)
                {
                    float a = Alpha * coverage[i], keep = 1 - a;
                    int at = line + (x0 + i) * 4;
                    Canvas[at] = (byte)(R * a + Canvas[at] * keep + 0.5f);
                    Canvas[at + 1] = (byte)(G * a + Canvas[at + 1] * keep + 0.5f);
                    Canvas[at + 2] = (byte)(B * a + Canvas[at + 2] * keep + 0.5f);
                    Canvas[at + 3] = (byte)(255 * a + Canvas[at + 3] * keep + 0.5f);
                }
            }
        }
    }

    /// <summary>What a <see cref="PathRasterizer"/> covers, a pixel row at a time.</summary>
    internal interface ICoverageSink
    {
        /// <summary>Row <paramref name="y"/>'s coverage from pixel <paramref name="x0"/> on, each in (0, 1]; pixels left out are not covered.</summary>
        void Row(int y, int x0, ReadOnlySpan<float> coverage);
    }

    /// <summary>How a path is stroked (SVG 2 §13.5, the canvas's line styles): its width, caps, joins and dashes, in user units.</summary>
    /// <param name="Dashes">Lengths of dashes and gaps in turn, an even count, repeated; null or empty for a solid line.</param>
    internal readonly record struct StrokeStyle(float Width, SvgLineCap Cap, SvgLineJoin Join, float MiterLimit, float[] Dashes = null, float DashOffset = 0);

    /// <summary>
    /// The engine's path coverage on the CPU (Hosting-Model-Plan.md HM5; the canvas's since Web-Pages-Plan.md WE23): a path
    /// flattened in device px, its stroke outlined as the union of a quad per segment, a join per vertex and a cap per open
    /// end (in user units, so a stroke scales with its transform), and covered by scanlines at <see cref="SubScanlines"/>
    /// rows a pixel with exact horizontal coverage under the non-zero or even-odd rule.
    /// </summary>
    /// <remarks>Reuses its buffers between paths; one instance per thread.</remarks>
    internal sealed class PathRasterizer
    {
        /// <summary>Coverage rows a pixel: 1/32 of a pixel's coverage at most per horizontal edge, about 8 of 255.</summary>
        public const int SubScanlines = 16;

        /// <summary>How far a flattened curve may stray from the curve, in device px.</summary>
        public const float Tolerance = 0.1f;

        private struct Edge
        {
            public float X0, Y0, X1, Y1, Slope;
            public int Direction;
        }

        private sealed class EdgeOrder : IComparer<Edge>
        {
            public int Compare(Edge a, Edge b) => a.Y0.CompareTo(b.Y0);
        }

        private static readonly EdgeOrder ByTop = new EdgeOrder();

        private Edge[] _edges = new Edge[256];
        private int _edgeCount;
        private int[] _active = new int[64];
        private float[] _crossingX = new float[64];
        private int[] _crossingDirection = new int[64];
        private int[] _crossingEdge = new int[64];
        private float[] _area = Array.Empty<float>(), _cover = Array.Empty<float>(), _row = Array.Empty<float>();
        private int _width, _height;
        private int _clipX0, _clipY0, _clipX1, _clipY1;
        /// <summary>The pixels of the row being covered that a span changed, each once (by its stamp), in no order.</summary>
        private int[] _touched = new int[64], _stamps = [];
        private int _touchedCount, _stamp = 1;

        // A stroke's flattened contours in user units: points, where each contour starts, and whether it is closed.
        private float[] _xs = new float[256], _ys = new float[256];
        private int _pointCount;
        private readonly List<(int Start, int End, bool Closed)> _contours = new List<(int, int, bool)>();

        /// <summary>Starts a path over <paramref name="width"/> × <paramref name="height"/> device px: what lies outside is never covered.</summary>
        public void Begin(int width, int height)
        {
            (_width, _height) = (width, height);
            (_clipX0, _clipY0, _clipX1, _clipY1) = (0, 0, width, height);
            if (_area.Length < width + 2)
                (_area, _cover, _row, _stamps) = (new float[width + 2], new float[width + 2], new float[width + 2], new int[width + 2]);
            _edgeCount = 0;
        }

        /// <summary>Covers only the pixels inside <paramref name="clip"/> as well, until the next <see cref="Begin"/>.</summary>
        public void Clip(PixelRect clip)
            => (_clipX0, _clipY0, _clipX1, _clipY1) = (Math.Max(0, clip.X), Math.Max(0, clip.Y), Math.Min(_width, clip.Right), Math.Min(_height, clip.Bottom));

        /// <summary>
        /// Covers an axis-aligned rectangle in device px exactly, less <paramref name="hole"/> (a stroke's inside) where given,
        /// handing <paramref name="sink"/> each row inside the clip: a fill of a rect or a stroke of one, or a straight
        /// horizontal or vertical line, without its edges.
        /// </summary>
        public void CoverRect(float x0, float y0, float x1, float y1, ICoverageSink sink, (float X0, float Y0, float X1, float Y1)? hole = null)
        {
            int firstRow = Math.Max(_clipY0, (int)MathF.Floor(y0)), endRow = Math.Min(_clipY1, (int)MathF.Ceiling(y1));
            int first = Math.Max(_clipX0, (int)MathF.Floor(x0)), end = Math.Min(_clipX1, (int)MathF.Ceiling(x1));
            if (firstRow >= endRow || first >= end)
                return;
            for (int row = firstRow; row < endRow; row++)
            {
                float cy = Overlap(row, y0, y1);
                float hy = hole is var (_, hy0, _, hy1) ? Overlap(row, hy0, hy1) : 0;
                int last = -1, start = -1;
                for (int x = first; x < end; x++)
                {
                    float coverage = Overlap(x, x0, x1) * cy;
                    if (hy > 0 && hole is var (hx0, _, hx1, _))
                        coverage -= Overlap(x, hx0, hx1) * hy;
                    _row[x] = coverage > 0 ? MathF.Min(1, coverage) : 0;
                    if (coverage > 0)
                    {
                        if (start < 0)
                            start = x;
                        last = x;
                    }
                }
                if (start >= 0)
                    sink.Row(row, start, _row.AsSpan(start, last - start + 1));
            }

            static float Overlap(int pixel, float from, float to) => MathF.Max(0, MathF.Min(pixel + 1, to) - MathF.Max(pixel, from));
        }

        /// <summary>Whether the path has no edge in the area: it covers nothing.</summary>
        public bool IsEmpty => _edgeCount == 0;

        /// <summary>The scale of the largest axis of <paramref name="m"/>: how many device px a user unit can be.</summary>
        public static float ScaleOf(Affine m) => MathF.Max(MathF.Sqrt(m.A * m.A + m.B * m.B), MathF.Sqrt(m.C * m.C + m.D * m.D));

        /// <summary>
        /// Walks a path (<paramref name="verbs"/> over <paramref name="points"/>) through <paramref name="m"/>, curves flattened
        /// to <paramref name="tolerance"/> (Wang's bound), calling <paramref name="point"/> with each point and whether it starts
        /// a contour, and with NaN where a contour is closed.
        /// </summary>
        public static void Flatten(ReadOnlySpan<SvgVerb> verbs, ReadOnlySpan<float> p, Affine m, float tolerance, Action<float, float, bool> point)
        {
            int at = 0;
            float x = 0, y = 0, startX = 0, startY = 0;
            bool closed = true;
            foreach (SvgVerb verb in verbs)
            {
                if (verb == SvgVerb.Close)
                {
                    (x, y, closed) = (startX, startY, true);
                    point(float.NaN, float.NaN, false);
                    continue;
                }
                if (verb != SvgVerb.Move && closed)
                {
                    // A segment after a close starts a new contour at the closed one's start (SVG 1.1 §8.3.3).
                    point(x, y, true);
                }
                closed = false;
                switch (verb)
                {
                    case SvgVerb.Move:
                        (x, y) = m.Apply(p[at], p[at + 1]);
                        (startX, startY) = (x, y);
                        point(x, y, true);
                        at += 2;
                        break;
                    case SvgVerb.Line:
                        (x, y) = m.Apply(p[at], p[at + 1]);
                        point(x, y, false);
                        at += 2;
                        break;
                    case SvgVerb.Quadratic:
                    {
                        (float cx, float cy) = m.Apply(p[at], p[at + 1]);
                        (float ex, float ey) = m.Apply(p[at + 2], p[at + 3]);
                        float deviation = MathF.Sqrt(Square(x - 2 * cx + ex) + Square(y - 2 * cy + ey));
                        int n = Segments(MathF.Sqrt(deviation / (4 * tolerance)));
                        for (int i = 1; i <= n; i++)
                        {
                            float t = (float)i / n, u = 1 - t;
                            point(u * u * x + 2 * u * t * cx + t * t * ex, u * u * y + 2 * u * t * cy + t * t * ey, false);
                        }
                        (x, y) = (ex, ey);
                        at += 4;
                        break;
                    }
                    case SvgVerb.Cubic:
                    {
                        (float ax, float ay) = m.Apply(p[at], p[at + 1]);
                        (float bx, float by) = m.Apply(p[at + 2], p[at + 3]);
                        (float ex, float ey) = m.Apply(p[at + 4], p[at + 5]);
                        float deviation = MathF.Sqrt(MathF.Max(Square(x - 2 * ax + bx) + Square(y - 2 * ay + by), Square(ax - 2 * bx + ex) + Square(ay - 2 * by + ey)));
                        int n = Segments(MathF.Sqrt(0.75f * deviation / tolerance));
                        for (int i = 1; i <= n; i++)
                        {
                            float t = (float)i / n, u = 1 - t;
                            float a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                            point(a * x + b * ax + c * bx + d * ex, a * y + b * ay + c * by + d * ey, false);
                        }
                        (x, y) = (ex, ey);
                        at += 6;
                        break;
                    }
                }
            }
        }

        private static float Square(float v) => v * v;

        private static int Segments(float n) => float.IsFinite(n) ? Math.Clamp((int)MathF.Ceiling(n), 1, 256) : 1;

        /// <summary>The fill's edges, added to the path's: every contour closed back to its start.</summary>
        public void Fill(ReadOnlySpan<SvgVerb> verbs, ReadOnlySpan<float> points, Affine device)
        {
            float startX = 0, startY = 0, lastX = 0, lastY = 0;
            bool open = false;
            Flatten(verbs, points, device, Tolerance, (x, y, start) =>
            {
                if (open && (start || float.IsNaN(x)))
                {
                    AddEdge(lastX, lastY, startX, startY);
                    open = false;
                }
                if (float.IsNaN(x))
                    return;
                if (start)
                    (startX, startY, open) = (x, y, true);
                else
                    AddEdge(lastX, lastY, x, y);
                (lastX, lastY) = (x, y);
            });
            if (open)
                AddEdge(lastX, lastY, startX, startY);
        }

        /// <summary>An edge in device px, from (<paramref name="x0"/>, <paramref name="y0"/>) to (<paramref name="x1"/>, <paramref name="y1"/>).</summary>
        public void AddEdge(float x0, float y0, float x1, float y1)
        {
            if (y0 == y1 || !float.IsFinite(x0 + y0 + x1 + y1))
                return;
            int direction = 1;
            if (y0 > y1)
            {
                (x0, y0, x1, y1) = (x1, y1, x0, y0);
                direction = -1;
            }
            if (y1 <= 0 || y0 >= _height)
                return;
            if (_edgeCount == _edges.Length)
                Array.Resize(ref _edges, _edges.Length * 2);
            _edges[_edgeCount++] = new Edge { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Slope = (x1 - x0) / (y1 - y0), Direction = direction };
        }

        // ---- strokes ----

        /// <summary>
        /// The stroke's outline, added to the path, as pieces that overlap, each turned the same way so the non-zero rule
        /// unites them (SVG 2 §13.5): flattened in user units, dashed and outlined there, and carried into device px.
        /// </summary>
        public void Stroke(ReadOnlySpan<SvgVerb> verbs, ReadOnlySpan<float> points, Affine device, in StrokeStyle style)
        {
            float scale = ScaleOf(device);
            if (!(scale > 0) || !(style.Width > 0))
                return;
            _pointCount = 0;
            _contours.Clear();
            int contourStart = 0;
            Flatten(verbs, points, Affine.Identity, Tolerance / scale, (x, y, start) =>
            {
                if (float.IsNaN(x))
                {
                    if (_pointCount > contourStart)
                        _contours.Add((contourStart, _pointCount, true));
                    contourStart = _pointCount;
                    return;
                }
                if (start)
                {
                    if (_pointCount > contourStart)
                        _contours.Add((contourStart, _pointCount, false));
                    contourStart = _pointCount;
                }
                else if (_pointCount > contourStart && MathF.Abs(x - _xs[_pointCount - 1]) + MathF.Abs(y - _ys[_pointCount - 1]) < 1e-6f)
                    return;
                AddPoint(x, y);
            });
            if (_pointCount > contourStart)
                _contours.Add((contourStart, _pointCount, false));
            if (style.Dashes is { Length: > 0 } dashes)
                Dash(dashes, style.DashOffset);

            float half = style.Width / 2;
            int roundSteps = Math.Clamp((int)MathF.Ceiling(MathF.PI / MathF.Acos(Math.Clamp(1 - Tolerance / (half * scale), -1, 1))), 8, 128);
            foreach ((int start, int end, bool closed) in _contours)
            {
                int count = end - start;
                // A closed contour's last point repeats its first: drop it, the closing segment joins them.
                if (closed && count > 1 && MathF.Abs(_xs[end - 1] - _xs[start]) + MathF.Abs(_ys[end - 1] - _ys[start]) < 1e-6f)
                    count--;
                if (count == 1)
                {
                    // A zero-length subpath shows its caps alone (SVG 2 §13.5.6).
                    if (style.Cap == SvgLineCap.Round)
                        Circle(_xs[start], _ys[start], half, roundSteps, device);
                    else if (style.Cap == SvgLineCap.Square)
                        Quad(_xs[start] - half, _ys[start] - half, _xs[start] + half, _ys[start] - half, _xs[start] + half, _ys[start] + half, _xs[start] - half, _ys[start] + half, device);
                    continue;
                }
                int segments = closed ? count : count - 1;
                for (int i = 0; i < segments; i++)
                {
                    int a = start + i, b = start + (i + 1) % count;
                    (float dx, float dy) = Direction(a, b);
                    float nx = -dy * half, ny = dx * half;
                    Quad(_xs[a] + nx, _ys[a] + ny, _xs[b] + nx, _ys[b] + ny, _xs[b] - nx, _ys[b] - ny, _xs[a] - nx, _ys[a] - ny, device);
                    if (closed || i > 0)
                        Join(start + (i + count - 1) % count, a, b, half, style, roundSteps, scale, device);
                }
                if (!closed)
                {
                    Cap(start, start + 1, half, style.Cap, roundSteps, device);
                    Cap(end - 1, end - 2, half, style.Cap, roundSteps, device);
                }
            }
        }

        private void AddPoint(float x, float y)
        {
            if (_pointCount == _xs.Length)
            {
                Array.Resize(ref _xs, _xs.Length * 2);
                Array.Resize(ref _ys, _ys.Length * 2);
            }
            (_xs[_pointCount], _ys[_pointCount]) = (x, y);
            _pointCount++;
        }

        /// <summary>
        /// The contours cut into dashes (the canvas's "trace a path" with a dash list, HTML §4.12.5.1.4): each dash an open
        /// contour of its own, the pattern running on across a contour's segments and starting again at each contour.
        /// </summary>
        private void Dash(float[] dashes, float offset)
        {
            float period = 0;
            foreach (float d in dashes)
                period += d;
            if (!(period > 0) || !float.IsFinite(period))
                return;
            var source = _contours.ToArray();
            _contours.Clear();
            foreach ((int start, int end, bool closed) in source)
            {
                // Where in the pattern the contour starts, and whether that is in a dash.
                float phase = offset % period;
                if (phase < 0)
                    phase += period;
                int index = 0;
                while (phase >= dashes[index])
                {
                    phase -= dashes[index];
                    index = (index + 1) % dashes.Length;
                }
                float left = dashes[index] - phase;             // of the current dash or gap
                bool on = index % 2 == 0;
                int dashStart = -1;
                if (on)
                    dashStart = BeginDash(_xs[start], _ys[start]);
                int last = closed ? end : end - 1;
                for (int i = start; i < last; i++)
                {
                    int j = i + 1 < end ? i + 1 : start;
                    float x0 = _xs[i], y0 = _ys[i], x1 = _xs[j], y1 = _ys[j];
                    float length = MathF.Sqrt(Square(x1 - x0) + Square(y1 - y0)), done = 0;
                    while (length - done > left)
                    {
                        done += left;
                        float t = done / length, x = x0 + (x1 - x0) * t, y = y0 + (y1 - y0) * t;
                        if (on)
                        {
                            AddPoint(x, y);
                            _contours.Add((dashStart, _pointCount, false));
                        }
                        else
                            dashStart = BeginDash(x, y);
                        on = !on;
                        index = (index + 1) % dashes.Length;
                        left = dashes[index];
                    }
                    left -= length - done;
                    if (on)
                        AddPoint(x1, y1);
                }
                if (on && _pointCount > dashStart)
                    _contours.Add((dashStart, _pointCount, false));
            }
        }

        private int BeginDash(float x, float y)
        {
            int start = _pointCount;
            AddPoint(x, y);
            return start;
        }

        private (float X, float Y) Direction(int from, int to)
        {
            float dx = _xs[to] - _xs[from], dy = _ys[to] - _ys[from];
            float length = MathF.Sqrt(dx * dx + dy * dy);
            return length > 0 ? (dx / length, dy / length) : (1, 0);
        }

        /// <summary>The join at <paramref name="at"/> between the segments from <paramref name="before"/> and to <paramref name="after"/>, on the outer side of the turn.</summary>
        private void Join(int before, int at, int after, float half, in StrokeStyle style, int roundSteps, float scale, Affine device)
        {
            (float d0x, float d0y) = Direction(before, at);
            (float d1x, float d1y) = Direction(at, after);
            float cross = d0x * d1y - d0y * d1x, dot = d0x * d1x + d0y * d1y;
            if (MathF.Abs(cross) < 1e-6f && dot > 0)
                return;
            float x = _xs[at], y = _ys[at];
            float side = cross > 0 ? -1 : 1;
            float o0x = x - d0y * half * side, o0y = y + d0x * half * side;
            float o1x = x - d1y * half * side, o1y = y + d1x * half * side;
            // A turn whose join would differ from a bevel by less than the tolerance is bevelled (curves' flattening).
            float halfCos = MathF.Sqrt(MathF.Max(0, (1 + dot) / 2));
            bool slight = half * scale * (1 - halfCos) < Tolerance;
            if (style.Join == SvgLineJoin.Round && !slight)
            {
                Circle(x, y, half, roundSteps, device);
                return;
            }
            if (style.Join == SvgLineJoin.Miter && halfCos > 0 && 1 / halfCos <= style.MiterLimit)
            {
                float mx = o0x + o1x - 2 * x, my = o0y + o1y - 2 * y;
                float length = MathF.Sqrt(mx * mx + my * my);
                if (length > 0)
                {
                    float reach = half / halfCos / length;
                    Quad(x, y, o0x, o0y, x + mx * reach, y + my * reach, o1x, o1y, device);
                    return;
                }
            }
            Quad(x, y, o0x, o0y, o1x, o1y, x, y, device);
        }

        /// <summary>The cap at <paramref name="end"/>, the contour running on to <paramref name="inward"/>.</summary>
        private void Cap(int end, int inward, float half, SvgLineCap cap, int roundSteps, Affine device)
        {
            if (cap == SvgLineCap.Butt)
                return;
            float x = _xs[end], y = _ys[end];
            if (cap == SvgLineCap.Round)
            {
                Circle(x, y, half, roundSteps, device);
                return;
            }
            (float dx, float dy) = Direction(inward, end);
            float nx = -dy * half, ny = dx * half, ex = dx * half, ey = dy * half;
            Quad(x + nx, y + ny, x + nx + ex, y + ny + ey, x - nx + ex, y - ny + ey, x - nx, y - ny, device);
        }

        private void Circle(float cx, float cy, float r, int steps, Affine device)
        {
            // As a fan of quads from the centre, each turned the same way.
            float step = 2 * MathF.PI / steps;
            float px = cx + r, py = cy;
            for (int i = 1; i <= steps; i += 2)
            {
                (float s1, float c1) = MathF.SinCos(step * i);
                (float s2, float c2) = MathF.SinCos(step * Math.Min(i + 1, steps));
                float qx = cx + r * c1, qy = cy + r * s1, ex = cx + r * c2, ey = cy + r * s2;
                Quad(cx, cy, px, py, qx, qy, ex, ey, device);
                (px, py) = (ex, ey);
            }
        }

        /// <summary>A quadrilateral (or a triangle, a point repeated) in user units, turned to positive area, as device edges.</summary>
        private void Quad(float ax, float ay, float bx, float by, float cx, float cy, float dx, float dy, Affine device)
        {
            float area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax) + (cx - ax) * (dy - ay) - (cy - ay) * (dx - ax);
            if (area == 0 || !float.IsFinite(area))
                return;
            if (area < 0)
                (bx, by, dx, dy) = (dx, dy, bx, by);
            (float x0, float y0) = device.Apply(ax, ay);
            (float x1, float y1) = device.Apply(bx, by);
            (float x2, float y2) = device.Apply(cx, cy);
            (float x3, float y3) = device.Apply(dx, dy);
            AddEdge(x0, y0, x1, y1);
            AddEdge(x1, y1, x2, y2);
            AddEdge(x2, y2, x3, y3);
            AddEdge(x3, y3, x0, y0);
        }

        /// <summary>Whether (x, y) in device px is inside the path's edges under the non-zero rule, or the even-odd one (a canvas's <c>isPointInStroke</c>).</summary>
        public bool Contains(float x, float y, bool evenOdd = false)
        {
            int winding = 0;
            for (int i = 0; i < _edgeCount; i++)
            {
                ref Edge edge = ref _edges[i];
                if (y >= edge.Y0 && y < edge.Y1 && edge.X0 + (y - edge.Y0) * edge.Slope > x)
                    winding += edge.Direction;
            }
            return evenOdd ? (winding & 1) != 0 : winding != 0;
        }

        // ---- coverage ----

        /// <summary>Covers the path's edges row by row, handing <paramref name="sink"/> each row's covered pixels.</summary>
        public void Cover(bool evenOdd, ICoverageSink sink)
        {
            if (_edgeCount == 0)
                return;
            Array.Sort(_edges, 0, _edgeCount, ByTop);
            float top = _edges[0].Y0, bottom = 0;
            for (int i = 0; i < _edgeCount; i++)
                bottom = MathF.Max(bottom, _edges[i].Y1);
            int firstRow = Math.Max(_clipY0, (int)MathF.Floor(top)), endRow = Math.Min(_clipY1, (int)MathF.Ceiling(bottom));
            int next = 0, activeCount = 0;
            const float weight = 1f / SubScanlines;
            for (int row = firstRow; row < endRow; row++)
            {
                int minX = int.MaxValue, maxX = -1;
                for (int k = 0; k < SubScanlines; k++)
                {
                    float y = row + (k + 0.5f) * weight;
                    while (next < _edgeCount && _edges[next].Y0 <= y)
                    {
                        if (activeCount == _active.Length)
                            Array.Resize(ref _active, _active.Length * 2);
                        _active[activeCount++] = next++;
                    }
                    int crossings = 0;
                    for (int i = 0; i < activeCount; i++)
                    {
                        ref Edge edge = ref _edges[_active[i]];
                        if (edge.Y1 <= y)
                        {
                            _active[i--] = _active[--activeCount];
                            continue;
                        }
                        if (edge.Y0 > y)
                            continue;
                        if (crossings == _crossingX.Length)
                        {
                            Array.Resize(ref _crossingX, crossings * 2);
                            Array.Resize(ref _crossingDirection, crossings * 2);
                            Array.Resize(ref _crossingEdge, crossings * 2);
                        }
                        float x = edge.X0 + (y - edge.Y0) * edge.Slope;
                        int j = crossings++;
                        for (; j > 0 && _crossingX[j - 1] > x; j--)
                        {
                            _crossingX[j] = _crossingX[j - 1];
                            _crossingDirection[j] = _crossingDirection[j - 1];
                            _crossingEdge[j] = _crossingEdge[j - 1];
                        }
                        _crossingX[j] = x;
                        _crossingDirection[j] = edge.Direction;
                        _crossingEdge[j] = _active[i];
                    }
                    // The active edges in this sub-scanline's order of x: the next one's is nearly the same, so its
                    // insertion sort moves little (a long stroke that turns back crosses a row many times).
                    if (crossings == activeCount)
                        Array.Copy(_crossingEdge, _active, crossings);
                    int winding = 0;
                    float spanStart = 0;
                    for (int i = 0; i < crossings; i++)
                    {
                        bool wasInside = evenOdd ? (winding & 1) != 0 : winding != 0;
                        winding += _crossingDirection[i];
                        bool inside = evenOdd ? (winding & 1) != 0 : winding != 0;
                        if (inside && !wasInside)
                            spanStart = _crossingX[i];
                        else if (!inside && wasInside)
                            Span(spanStart, _crossingX[i], weight, ref minX, ref maxX);
                    }
                }
                if (maxX < 0)
                    continue;
                Resolve(row, minX, maxX, sink);
            }
        }

        /// <summary>
        /// A row's coverage from its area and cover rows, handed to <paramref name="sink"/> a run of covered pixels at a time:
        /// only the pixels a span touched and the runs between them are visited, so a row whose crossings lie far apart (a
        /// long thin stroke that turns back) costs its crossings, not its width.
        /// </summary>
        private void Touch(int x)
        {
            if (_stamps[x] == _stamp)
                return;
            _stamps[x] = _stamp;
            if (_touchedCount == _touched.Length)
                Array.Resize(ref _touched, _touched.Length * 2);
            _touched[_touchedCount++] = x;
        }

        private void Resolve(int row, int minX, int maxX, ICoverageSink sink)
        {
            Array.Sort(_touched, 0, _touchedCount);
            float running = 0;
            int first = -1, last = -1, k = 0, end = Math.Min(maxX + 1, _clipX1);
            for (int x = minX; x < end;)
            {
                while (k < _touchedCount && _touched[k] < x)
                    k++;
                float coverage;
                int next;
                if (k < _touchedCount && _touched[k] == x)
                {
                    running += _cover[x];
                    coverage = MathF.Min(1, _area[x] + running);
                    next = x + 1;
                }
                else
                {
                    // No span changed these: each has the coverage running into it; rounding's residue is none.
                    coverage = running > 1e-6f ? MathF.Min(1, running) : 0;
                    next = Math.Min(end, k < _touchedCount ? _touched[k] : end);
                }
                if (coverage > 0)
                {
                    if (first < 0)
                        first = x;
                    for (int i = x; i < next; i++)
                        _row[i] = coverage;
                    last = next - 1;
                }
                else if (first >= 0)
                {
                    sink.Row(row, first, _row.AsSpan(first, last - first + 1));
                    first = -1;
                }
                x = next;
            }
            for (int i = 0; i < _touchedCount; i++)
                (_area[_touched[i]], _cover[_touched[i]]) = (0, 0);
            (_area[maxX + 1], _cover[maxX + 1]) = (0, 0);
            _touchedCount = 0;
            if (++_stamp == int.MaxValue)
            {
                Array.Clear(_stamps);
                _stamp = 1;
            }
            if (first >= 0)
                sink.Row(row, first, _row.AsSpan(first, last - first + 1));
        }

        /// <summary>
        /// A span of one sub-scanline from <paramref name="x0"/> to <paramref name="x1"/>: its partly covered end pixels into
        /// the area row, its whole pixels as a step up and down in the cover row, summed when the row is painted.
        /// </summary>
        private void Span(float x0, float x1, float weight, ref int minX, ref int maxX)
        {
            x0 = Math.Max(x0, _clipX0);
            x1 = Math.Min(x1, _clipX1);
            if (!(x1 > x0))
                return;
            int i0 = (int)x0, i1 = (int)x1;
            if (i0 == i1)
            {
                _area[i0] += (x1 - x0) * weight;
                Touch(i0);
            }
            else
            {
                _area[i0] += (i0 + 1 - x0) * weight;
                _cover[i0 + 1] += weight;
                _cover[i1] -= weight;
                _area[i1] += (x1 - i1) * weight;
                Touch(i0);
                Touch(i0 + 1);
                Touch(i1);
            }
            minX = Math.Min(minX, i0);
            maxX = Math.Max(maxX, i1);
        }
    }
}
