using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative.Images
{
    /// <summary>
    /// Rasterises an <see cref="SvgScene"/> on the CPU into premultiplied 8-bit RGBA (SVG-Plan.md SV2): each shape covered
    /// by a <see cref="PathRasterizer"/> and painted source-over with the paint its computed style gives, a group or shape
    /// with an opacity below 1 composited from a layer of its own (SVG 2 §13, Compositing 1).
    /// </summary>
    /// <remarks>Reuses its buffers between scenes; one instance per thread.</remarks>
    internal sealed class SvgScenePainter
    {
        private const int MaxLayers = 8;

        private readonly PathRasterizer _path = new PathRasterizer();
        private readonly PremultipliedSink _sink = new PremultipliedSink();
        private readonly List<byte[]> _layers = new List<byte[]>();
        private readonly Stack<(int End, float Opacity, Affine Outer)> _open = new Stack<(int, float, Affine)>();
        private int _width, _height;

        /// <summary>The scene's nodes into <paramref name="canvas"/>, cleared, <paramref name="width"/> × <paramref name="height"/> px, through <paramref name="viewport"/>.</summary>
        public void Paint(SvgScene scene, byte[] canvas, int width, int height, Affine viewport)
        {
            (_width, _height) = (width, height);
            IReadOnlyList<SvgNode> nodes = scene.Nodes;
            int depth = 0;
            byte[] target = canvas;
            Affine matrix = viewport;
            _open.Clear();
            float diagonal = Diagonal(scene, viewport, width, height);
            for (int i = 0; i <= nodes.Count; i++)
            {
                while (_open.Count > 0 && _open.Peek().End <= i)
                {
                    (_, float opacity, Affine outer) = _open.Pop();
                    matrix = outer;
                    if (opacity < 1)
                    {
                        byte[] layer = target;
                        target = --depth == 0 ? canvas : _layers[depth - 1];
                        if (depth + 1 <= MaxLayers)
                            Composite(layer, target, opacity);
                    }
                }
                if (i == nodes.Count)
                    break;
                SvgNode node = nodes[i];
                ComputedStyle style = node.Element.Style;
                if (SvgScene.IsNotRendered(style))
                {
                    i = node.End - 1;
                    continue;
                }
                Affine own = matrix.Then(node.Local);
                float alpha = Math.Clamp(style.Opacity.Number, 0, 1);
                if (node.Kind == SvgNodeKind.Group)
                {
                    if (alpha <= 0)
                    {
                        i = node.End - 1;
                        continue;
                    }
                    _open.Push((node.End, alpha, matrix));
                    matrix = own;
                    if (alpha < 1)
                        target = Layer(++depth) ?? target;
                    continue;
                }
                if (style.Visibility.Keyword != CssKeywords.Visible || node.Verbs.Length == 0)
                    continue;
                float fill = PaintAlpha(style.Fill, style) * Math.Clamp(style.FillOpacity.Number, 0, 1);
                float strokeWidth = StrokeWidth(style, diagonal);
                float stroke = strokeWidth > 0 ? PaintAlpha(style.Stroke, style) * Math.Clamp(style.StrokeOpacity.Number, 0, 1) : 0;
                bool layered = alpha < 1 && fill > 0 && stroke > 0;
                if (!layered)
                    (fill, stroke) = (fill * alpha, stroke * alpha);
                if (fill <= 0 && stroke <= 0)
                    continue;
                byte[] into = target;
                if (layered && Layer(depth + 1) is byte[] shapeLayer)
                    into = shapeLayer;
                if (fill > 0)
                {
                    _path.Begin(width, height);
                    _path.Fill(node.Verbs, node.Points, own);
                    Cover(into, node.EvenOdd, PaintRgb(style.Fill, style), fill);
                }
                if (stroke > 0)
                {
                    _path.Begin(width, height);
                    _path.Stroke(node.Verbs, node.Points, own, new StrokeStyle(strokeWidth, node.Cap, node.Join, node.MiterLimit));
                    Cover(into, false, PaintRgb(style.Stroke, style), stroke);
                }
                if (!ReferenceEquals(into, target))
                    Composite(into, target, alpha);
            }
            _sink.Canvas = null;
        }

        /// <summary>The viewport's normalised diagonal in user units (SVG 2 §8.9), which a percentage stroke width refers to.</summary>
        private static float Diagonal(SvgScene scene, Affine viewport, int width, int height)
        {
            float w = viewport.A != 0 ? width / viewport.A : 0, h = viewport.D != 0 ? height / viewport.D : 0;
            return MathF.Sqrt((w * w + h * h) / 2);
        }

        internal static float StrokeWidth(ComputedStyle style, float diagonal)
        {
            CompactValue width = style.StrokeWidth;
            float value = width.Kind == CssValueKind.Percentage ? width.Number * diagonal / 100 : width.Number;
            return value > 0 && float.IsFinite(value) ? value : 0;
        }

        /// <summary>The alpha a paint gives: none paints nothing, <c>currentColor</c> takes the element's colour.</summary>
        internal static float PaintAlpha(CompactValue paint, ComputedStyle style)
        {
            if (paint.IsKeyword(CssKeywords.None))
                return 0;
            uint rgba = paint.IsKeyword(CssKeywords.Currentcolor) ? style.Color.Rgba : paint.Rgba;
            return (rgba & 0xFF) / 255f;
        }

        internal static uint PaintRgb(CompactValue paint, ComputedStyle style)
            => (paint.IsKeyword(CssKeywords.Currentcolor) ? style.Color.Rgba : paint.Rgba) & 0xFFFFFF00;

        /// <summary>Layer <paramref name="depth"/> cleared; null past the deepest kept, which paints into the one below.</summary>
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
                Array.Clear(layer, 0, size);
            return layer;
        }

        private void Cover(byte[] canvas, bool evenOdd, uint rgb, float alpha)
        {
            (_sink.Canvas, _sink.Width) = (canvas, _width);
            (_sink.R, _sink.G, _sink.B, _sink.Alpha) = (rgb >> 24, rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, alpha);
            _path.Cover(evenOdd, _sink);
        }

        /// <summary><paramref name="layer"/>, premultiplied, source-over <paramref name="below"/> at <paramref name="opacity"/>.</summary>
        private void Composite(byte[] layer, byte[] below, float opacity)
        {
            int size = _width * _height * 4;
            for (int i = 0; i < size; i += 4)
            {
                float alpha = layer[i + 3] * opacity / 255;
                if (alpha <= 0)
                    continue;
                for (int c = 0; c < 4; c++)
                    below[i + c] = (byte)MathF.Round(layer[i + c] * opacity + below[i + c] * (1 - alpha));
            }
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
