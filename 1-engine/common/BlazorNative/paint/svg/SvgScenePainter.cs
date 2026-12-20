using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative.Images
{
    /// <summary>
    /// Rasterises an <see cref="SvgScene"/> on the CPU into premultiplied 8-bit RGBA (SVG-Plan.md SV2, SV5): each shape
    /// covered by a <see cref="PathRasterizer"/> and painted source-over with the paint its computed style gives, a group or
    /// shape with an opacity below 1 composited from a layer of its own (SVG 2 §13, Compositing 1). Only a clip rectangle
    /// is painted, the damage of a change, and a node whose drawn bounds miss it is passed over.
    /// </summary>
    /// <remarks>
    /// A rect, and a stroke of a rect or of a horizontal or vertical line with butt or square caps, under a transform that
    /// keeps axes aligned is covered exactly as a rectangle (<see cref="PathRasterizer.CoverRect"/>), without its edges:
    /// charts are mostly such shapes. Reuses its buffers between scenes; one instance per thread.
    /// </remarks>
    internal sealed class SvgScenePainter
    {
        private const int MaxLayers = 8;

        private readonly PathRasterizer _path = new PathRasterizer();
        private readonly PremultipliedSink _sink = new PremultipliedSink();
        private readonly List<byte[]> _layers = new List<byte[]>();
        private readonly Stack<(int End, float Opacity, Affine Outer, bool Layered, SvgNode Clipped, Affine ClipDevice)> _open = new();
        private int _width, _height;
        private PixelRect _clip;

        /// <summary>How many shapes the paints covered: for the tests' count of what a change repaints.</summary>
        public int ShapesPainted { get; private set; }

        /// <summary>
        /// The scene's nodes into <paramref name="canvas"/>, <paramref name="width"/> × <paramref name="height"/> px, through
        /// <paramref name="viewport"/>, inside <paramref name="clip"/> only, which is cleared first.
        /// </summary>
        public void Paint(SvgScene scene, byte[] canvas, int width, int height, Affine viewport, PixelRect clip)
        {
            (_width, _height, _clip) = (width, height, clip);
            Clear(canvas);
            IReadOnlyList<SvgNode> nodes = scene.Nodes;
            int depth = 0;
            byte[] target = canvas;
            Affine matrix = viewport;
            _open.Clear();
            float diagonal = scene.Diagonal;
            for (int i = 0; i <= nodes.Count; i++)
            {
                while (_open.Count > 0 && _open.Peek().End <= i)
                {
                    (_, float opacity, Affine outer, bool ownLayer, SvgNode clipped, Affine clipDevice) = _open.Pop();
                    matrix = outer;
                    if (ownLayer)
                    {
                        byte[] layer = target;
                        target = --depth == 0 ? canvas : _layers[depth - 1];
                        if (depth + 1 <= MaxLayers)
                            Composite(layer, target, opacity, clipped != null ? Mask(clipped, clipDevice) : null);
                    }
                }
                if (i == nodes.Count)
                    break;
                SvgNode node = nodes[i];
                ComputedStyle style = node.Element.Style;
                if (SvgScene.IsNotRendered(style) || !Meets(node))
                {
                    i = node.End - 1;
                    continue;
                }
                Affine own = matrix.Then(node.Local);
                float alpha = Math.Clamp(style.Opacity.Number, 0, 1);
                if (node.Kind == SvgNodeKind.Group && alpha <= 0)
                {
                    i = node.End - 1;
                    continue;
                }
                if (node.Kind == SvgNodeKind.Group || node.Clip != null)
                {
                    // A group's opacity, and any element's clip, apply to what it paints as a whole: a layer of its own.
                    bool ownLayer = node.Clip != null || alpha < 1 && node.Kind == SvgNodeKind.Group;
                    float groupAlpha = node.Kind == SvgNodeKind.Group ? alpha : 1;
                    _open.Push((node.Kind == SvgNodeKind.Group ? node.End : i + 1, groupAlpha, matrix, ownLayer, node.Clip != null ? node : null, own));
                    if (ownLayer)
                        target = Layer(++depth) ?? target;
                    if (node.Kind == SvgNodeKind.Group)
                    {
                        matrix = own;
                        continue;
                    }
                }
                if (node.Kind == SvgNodeKind.Text)
                {
                    PaintText(node, own, alpha, target, diagonal, scene.Scale, scene.PaintOf(i));
                    continue;
                }
                SvgPaint paint = scene.PaintOf(i);
                if (!paint.Visible || node.Verbs.Length == 0)
                    continue;
                float fill = paint.FillAlpha;
                float strokeWidth = StrokeWidth(paint.StrokeWidth, diagonal, scene.Scale);
                float stroke = strokeWidth > 0 ? paint.StrokeAlpha : 0;
                bool layered = alpha < 1 && fill > 0 && stroke > 0;
                if (!layered)
                    (fill, stroke) = (fill * alpha, stroke * alpha);
                if (fill <= 0 && stroke <= 0)
                    continue;
                byte[] into = target;
                if (layered && Layer(depth + 1) is byte[] shapeLayer)
                    into = shapeLayer;
                ShapesPainted++;
                if (fill > 0 && Begin(into, paint.Fill, paint.FillServer, paint.Color, fill, node, own))
                {
                    if (node.IsRect && own.B == 0 && own.C == 0)
                        CoverBox(own, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight, 0, 0);
                    else
                    {
                        _path.Fill(node.Verbs, node.Points, own);
                        _path.Cover(node.EvenOdd, _coverTo);
                    }
                }
                if (stroke > 0 && Begin(into, paint.Stroke, paint.StrokeServer, paint.Color, stroke, node, own)
                    && (node.Dashes != null || !StrokeAsBox(node, own, strokeWidth)))
                {
                    _path.Stroke(node.Verbs, node.Points, own, new StrokeStyle(strokeWidth, node.Cap, node.Join, node.MiterLimit, node.Dashes, node.DashOffset));
                    _path.Cover(false, _coverTo);
                }
                if (!ReferenceEquals(into, target))
                    Composite(into, target, alpha);
            }
            _sink.Canvas = null;
        }

        /// <summary>A text's runs, each in its own element's fill and stroke, the text's opacity folded into them.</summary>
        private void PaintText(SvgNode node, Affine own, float alpha, byte[] target, float diagonal, float scale, SvgPaint textPaint)
        {
            foreach (SvgTextRun run in node.Runs)
            {
                if (run.Source.Style is not { } style || run.Verbs.Length == 0)
                    continue;
                SvgPaint paint = run.Source == node.Element ? textPaint : SvgPaint.Of(style, run.Source);
                if (!paint.Visible)
                    continue;
                ShapesPainted++;
                float fill = paint.FillAlpha * alpha;
                if (fill > 0 && Begin(target, paint.Fill, paint.FillServer, paint.Color, fill, node, own))
                {
                    _path.Fill(run.Verbs, run.Points, own);
                    _path.Cover(false, _coverTo);
                }
                float strokeWidth = StrokeWidth(paint.StrokeWidth, diagonal, scale);
                float stroke = strokeWidth > 0 ? paint.StrokeAlpha * alpha : 0;
                if (stroke > 0 && Begin(target, paint.Stroke, paint.StrokeServer, paint.Color, stroke, node, own))
                {
                    _path.Stroke(run.Verbs, run.Points, own, new StrokeStyle(strokeWidth, node.Cap, node.Join, node.MiterLimit));
                    _path.Cover(false, _coverTo);
                }
            }
        }

        /// <summary>Whether a node's drawn bounds meet the clip: a shape's or a whole group's outside it paints nothing there.</summary>
        private bool Meets(SvgNode node)
            => node.DrawnRight > _clip.X && node.DrawnLeft < _clip.Right && node.DrawnBottom > _clip.Y && node.DrawnTop < _clip.Bottom;

        private void BeginPath(byte[] canvas, uint rgb, float alpha)
        {
            _path.Begin(_width, _height);
            _path.Clip(_clip);
            (_sink.Canvas, _sink.Width) = (canvas, _width);
            (_sink.R, _sink.G, _sink.B, _sink.Alpha) = (rgb >> 24, rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, alpha);
            _coverTo = _sink;
        }

        /// <summary>
        /// A path begun in a paint: a colour, or a gradient placed by the node's box and <paramref name="device"/>. False when
        /// it paints nothing (a gradient over an empty box), so there is nothing to cover.
        /// </summary>
        private bool Begin(byte[] canvas, CompactValue paint, SvgGradient server, uint color, float alpha, SvgNode node, Affine device)
        {
            if (server == null)
            {
                BeginPath(canvas, PaintRgb(paint, color), alpha);
                return true;
            }
            if (server.DeviceToGradient(device, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight) is not Affine toGradient)
                return false;
            _path.Begin(_width, _height);
            _path.Clip(_clip);
            (_gradient.Canvas, _gradient.Width, _gradient.Alpha, _gradient.Gradient, _gradient.ToGradient) = (canvas, _width, alpha, server, toGradient);
            _coverTo = _gradient;
            return true;
        }

        private readonly SvgGradient.Sink _gradient = new SvgGradient.Sink();
        private ICoverageSink _coverTo;

        /// <summary>A box in user units through an axis-aligned <paramref name="m"/>, grown by half widths, less its inside when it is a stroke's.</summary>
        private void CoverBox(Affine m, float x, float y, float width, float height, float halfX, float halfY, bool ring = false)
        {
            (float ax, float ay) = m.Apply(x, y);
            (float bx, float by) = m.Apply(x + width, y + height);
            float left = MathF.Min(ax, bx), right = MathF.Max(ax, bx), top = MathF.Min(ay, by), bottom = MathF.Max(ay, by);
            (float, float, float, float)? hole = ring && right - left > 2 * halfX && bottom - top > 2 * halfY
                ? (left + halfX, top + halfY, right - halfX, bottom - halfY) : null;
            _path.CoverRect(left - halfX, top - halfY, right + halfX, bottom + halfY, _coverTo, hole);
        }

        /// <summary>
        /// A stroke covered as rectangles where it is made of them: a rect's with miter joins, or a path of separate
        /// horizontal and vertical segments (a <c>line</c>, a candle's wicks) with butt or square caps, under an axis-aligned
        /// transform. False for any other, which is outlined.
        /// </summary>
        private bool StrokeAsBox(SvgNode node, Affine m, float width)
        {
            if (m.B != 0 || m.C != 0)
                return false;
            float halfX = width * MathF.Abs(m.A) / 2, halfY = width * MathF.Abs(m.D) / 2;
            if (node.IsRect && node.Join == SvgLineJoin.Miter)
            {
                CoverBox(m, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight, halfX, halfY, ring: true);
                return true;
            }
            SvgVerb[] verbs = node.Verbs;
            if (node.Cap == SvgLineCap.Round || verbs.Length % 2 != 0)
                return false;
            float[] p = node.Points;
            for (int v = 0; v < verbs.Length; v += 2)
            {
                if (verbs[v] != SvgVerb.Move || verbs[v + 1] != SvgVerb.Line || p[v * 2] != p[v * 2 + 2] && p[v * 2 + 1] != p[v * 2 + 3])
                    return false;
            }
            for (int v = 0; v < verbs.Length; v += 2)
            {
                bool vertical = p[v * 2] == p[v * 2 + 2], horizontal = p[v * 2 + 1] == p[v * 2 + 3];
                if (vertical && horizontal)
                {
                    if (node.Cap == SvgLineCap.Square)
                        return false;                   // a dot a square cap draws as a square turned with no direction: outlined
                    continue;                           // of no length: a butt cap draws nothing
                }
                (float ax, float ay) = m.Apply(p[v * 2], p[v * 2 + 1]);
                (float bx, float by) = m.Apply(p[v * 2 + 2], p[v * 2 + 3]);
                float capX = node.Cap == SvgLineCap.Square && horizontal ? halfX : 0, capY = node.Cap == SvgLineCap.Square && vertical ? halfY : 0;
                float left = MathF.Min(ax, bx) - (vertical ? halfX : capX), right = MathF.Max(ax, bx) + (vertical ? halfX : capX);
                float top = MathF.Min(ay, by) - (horizontal ? halfY : capY), bottom = MathF.Max(ay, by) + (horizontal ? halfY : capY);
                _path.CoverRect(left, top, right, bottom, _coverTo);
            }
            return true;
        }

        /// <summary>
        /// The stroke width in user units: a computed length is device px (style zooms absolute lengths by the ratio,
        /// <paramref name="scale"/>), a percentage one of the viewport's <paramref name="diagonal"/>.
        /// </summary>
        internal static float StrokeWidth(ComputedStyle style, float diagonal, float scale) => StrokeWidth(style.StrokeWidth, diagonal, scale);

        internal static float StrokeWidth(CompactValue width, float diagonal, float scale)
        {
            float value = width.Kind == CssValueKind.Percentage ? width.Number * diagonal / 100 : width.Number / scale;
            return value > 0 && float.IsFinite(value) ? value : 0;
        }

        /// <summary>The alpha a paint gives: none paints nothing, <c>currentColor</c> takes the element's colour.</summary>
        internal static float PaintAlpha(CompactValue paint, ComputedStyle style) => PaintAlpha(paint, style.Color.Rgba);

        internal static float PaintAlpha(CompactValue paint, uint color)
        {
            if (paint.IsKeyword(CssKeywords.None))
                return 0;
            uint rgba = paint.IsKeyword(CssKeywords.Currentcolor) ? color : paint.Rgba;
            return (rgba & 0xFF) / 255f;
        }

        internal static uint PaintRgb(CompactValue paint, ComputedStyle style) => PaintRgb(paint, style.Color.Rgba);

        internal static uint PaintRgb(CompactValue paint, uint color)
            => (paint.IsKeyword(CssKeywords.Currentcolor) ? color : paint.Rgba) & 0xFFFFFF00;

        /// <summary>The clip's pixels of <paramref name="canvas"/> made transparent.</summary>
        private void Clear(byte[] canvas)
        {
            if (_clip.X == 0 && _clip.Width == _width)
            {
                Array.Clear(canvas, _clip.Y * _width * 4, _clip.Height * _width * 4);
                return;
            }
            for (int y = _clip.Y; y < _clip.Bottom; y++)
                Array.Clear(canvas, (y * _width + _clip.X) * 4, _clip.Width * 4);
        }

        /// <summary>Layer <paramref name="depth"/>, its clip cleared; null past the deepest kept, which paints into the one below.</summary>
        private byte[] Layer(int depth)
        {
            if (depth > MaxLayers)
                return null;
            while (_layers.Count < depth)
                _layers.Add(null);
            int size = _width * _height * 4;
            byte[] layer = _layers[depth - 1];
            if (layer == null || layer.Length < size)
                _layers[depth - 1] = layer = new byte[size];
            else
                Clear(layer);
            return layer;
        }

        /// <summary>
        /// <paramref name="layer"/>, premultiplied, source-over <paramref name="below"/> at <paramref name="opacity"/>, inside
        /// the clip, each pixel times <paramref name="mask"/>'s coverage where one is given.
        /// </summary>
        private void Composite(byte[] layer, byte[] below, float opacity, float[] mask = null)
        {
            for (int y = _clip.Y; y < _clip.Bottom; y++)
            {
                int end = (y * _width + _clip.Right) * 4;
                for (int i = (y * _width + _clip.X) * 4; i < end; i += 4)
                {
                    float o = mask != null ? opacity * mask[i / 4] : opacity;
                    float alpha = layer[i + 3] * o / 255;
                    if (alpha <= 0)
                        continue;
                    for (int c = 0; c < 4; c++)
                        below[i + c] = (byte)MathF.Round(layer[i + c] * o + below[i + c] * (1 - alpha));
                }
            }
        }

        private float[] _mask = [];
        private readonly SvgClip.Sink _maskSink = new SvgClip.Sink();

        /// <summary>The clip of <paramref name="node"/> as coverage inside the clip rectangle: the union of its shapes', through <paramref name="device"/>.</summary>
        private float[] Mask(SvgNode node, Affine device)
        {
            int size = _width * _height;
            if (_mask.Length < size)
                _mask = new float[size];
            for (int y = _clip.Y; y < _clip.Bottom; y++)
                Array.Clear(_mask, y * _width + _clip.X, _clip.Width);
            SvgClip clip = node.Clip;
            Affine toDevice = clip.ToDevice(device, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight);
            (_maskSink.Mask, _maskSink.Width) = (_mask, _width);
            foreach ((SvgVerb[] verbs, float[] points, Affine local, bool evenOdd) in clip.Shapes)
            {
                _path.Begin(_width, _height);
                _path.Clip(_clip);
                _path.Fill(verbs, points, toDevice.Then(local));
                _path.Cover(evenOdd, _maskSink);
            }
            return _mask;
        }

        /// <summary>A colour at an alpha painted source-over, premultiplied, where the path covers.</summary>
        private sealed class PremultipliedSink : ICoverageSink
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
}
