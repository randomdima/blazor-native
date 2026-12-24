using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;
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
        private SvgScene _scene;
        private int _patternDepth;

        /// <summary>How many shapes the paints covered: for the tests' count of what a change repaints.</summary>
        public int ShapesPainted { get; private set; }

        /// <summary>
        /// The scene's nodes into <paramref name="canvas"/>, <paramref name="width"/> × <paramref name="height"/> px, through
        /// <paramref name="viewport"/>, inside <paramref name="clip"/> only, which is cleared first.
        /// </summary>
        public void Paint(SvgScene scene, byte[] canvas, int width, int height, Affine viewport, PixelRect clip)
        {
            (_width, _height, _clip, _scene) = (width, height, clip, scene);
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
                            Composite(layer, target, opacity, clipped != null ? Mask(scene, clipped, clipDevice) : null);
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
                if (node.Kind == SvgNodeKind.Group || node.Clip != null || node.Mask != null)
                {
                    // A group's opacity, and any element's clip, apply to what it paints as a whole: a layer of its own.
                    bool ownLayer = node.Clip != null || node.Mask != null || alpha < 1 && node.Kind == SvgNodeKind.Group;
                    float groupAlpha = node.Kind == SvgNodeKind.Group ? alpha : 1;
                    _open.Push((node.Kind == SvgNodeKind.Group ? node.End : i + 1, groupAlpha, matrix, ownLayer, node.Clip != null || node.Mask != null ? node : null, own));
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
                if (node.Kind == SvgNodeKind.Image)
                {
                    if (scene.PaintOf(i).Visible)
                        PaintImage(node, own, target, alpha);
                    continue;
                }
                SvgPaint paint = scene.PaintOf(i);
                if (!paint.Visible || node.Verbs.Length == 0)
                    continue;
                float fill = paint.FillAlpha;
                float strokeWidth = StrokeWidth(paint.StrokeWidth, diagonal, scene.Scale);
                float stroke = strokeWidth > 0 ? paint.StrokeAlpha : 0;
                bool markers = node.MarkerStart != null || node.MarkerMid != null || node.MarkerEnd != null;
                bool layered = alpha < 1 && (fill > 0 && stroke > 0 || markers);
                if (!layered)
                    (fill, stroke) = (fill * alpha, stroke * alpha);
                if (fill <= 0 && stroke <= 0 && !markers)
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
                if (markers)
                    PaintMarkers(scene, node, own, into, strokeWidth);
                if (!ReferenceEquals(into, target))
                    Composite(into, target, alpha);
            }
            Forget();
        }

        /// <summary>
        /// Lets go of what the paint drew and drew into: the painter outlives its scenes, and through one it would keep the
        /// scene's document (a browser's left page).
        /// </summary>
        private void Forget()
        {
            _scene = null;
            _open.Clear();
            _coverTo = null;
            _sink.Canvas = null;
            (_gradient.Canvas, _gradient.Gradient) = (null, null);
            (_pattern.Canvas, _pattern.Tile) = (null, null);
            (_image.Canvas, _image.Picture) = (null, null);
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
        /// A path begun in a paint: a colour, or a gradient or pattern placed by the node's box and <paramref name="device"/>.
        /// False when it paints nothing (a server over an empty box), so there is nothing to cover.
        /// </summary>
        private bool Begin(byte[] canvas, CompactValue paint, SvgPaintServer paintServer, uint color, float alpha, SvgNode node, Affine device)
        {
            if (paintServer == null)
            {
                BeginPath(canvas, PaintRgb(paint, color), alpha);
                return true;
            }
            if (paintServer is SvgPattern pattern)
                return BeginPattern(canvas, pattern, alpha, node, device);
            var server = (SvgGradient)paintServer;
            if (server.DeviceToGradient(device, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight) is not Affine toGradient)
                return false;
            _path.Begin(_width, _height);
            _path.Clip(_clip);
            (_gradient.Canvas, _gradient.Width, _gradient.Alpha, _gradient.Gradient, _gradient.ToGradient) = (canvas, _width, alpha, server, toGradient);
            _coverTo = _gradient;
            return true;
        }

        private readonly SvgGradient.Sink _gradient = new SvgGradient.Sink();
        private readonly PatternSink _pattern = new PatternSink();

        /// <summary>
        /// A path begun in a pattern: its tile painted once, at the device resolution of the pattern's space and clipped to
        /// the tile, then sampled through the inverse of the tile's placement, repeated both ways.
        /// </summary>
        private bool BeginPattern(byte[] canvas, SvgPattern pattern, float alpha, SvgNode node, Affine device)
        {
            const int MaxTile = 2048;
            if (_patternDepth > 4 || !pattern.UserSpaceTile && !(node.BoxWidth > 0 && node.BoxHeight > 0))
                return false;
            (float tx, float ty, float tw, float th) = pattern.Tile(node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight);
            if (!(tw > 0 && th > 0))
                return false;
            Affine space = device.Then(pattern.Transform);
            float sx = MathF.Sqrt(space.A * space.A + space.B * space.B), sy = MathF.Sqrt(space.C * space.C + space.D * space.D);
            int pw = Math.Clamp((int)MathF.Ceiling(tw * sx), 1, MaxTile), ph = Math.Clamp((int)MathF.Ceiling(th * sy), 1, MaxTile);
            float kx = pw / tw, ky = ph / th;
            Affine toTile = space.Then(new Affine(1 / kx, 0, 0, 1 / ky, tx, ty));
            float det = toTile.A * toTile.D - toTile.B * toTile.C;
            if (det == 0 || !float.IsFinite(det))
                return false;
            byte[] tile = new byte[pw * ph * 4];
            if (pattern.Content != null && _scene != null)
            {
                (int width, int height, PixelRect clip) = (_width, _height, _clip);
                (_width, _height, _clip) = (pw, ph, new PixelRect(0, 0, pw, ph));
                _patternDepth++;
                try
                {
                    Affine content = new Affine(kx, 0, 0, ky, 0, 0).Then(pattern.ContentTransform(tw, th, node.BoxWidth, node.BoxHeight));
                    PaintSubtree(_scene, pattern.Content, content, tile, 1, 0);
                }
                finally
                {
                    _patternDepth--;
                    (_width, _height, _clip) = (width, height, clip);
                }
            }
            _path.Begin(_width, _height);
            _path.Clip(_clip);
            (_pattern.Canvas, _pattern.Width, _pattern.Alpha, _pattern.Tile, _pattern.TileWidth, _pattern.TileHeight, _pattern.ToTile)
                = (canvas, _width, alpha, tile, pw, ph, toTile.Inverse());
            _coverTo = _pattern;
            return true;
        }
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

        /// <summary>
        /// What lets <paramref name="node"/>'s layer through, inside the clip rectangle: its clip's coverage, times its mask's
        /// luminance where it has one.
        /// </summary>
        private float[] Mask(SvgScene scene, SvgNode node, Affine device)
        {
            int size = _width * _height;
            if (_mask.Length < size)
                _mask = new float[size];
            if (node.Clip == null)
            {
                for (int y = _clip.Y; y < _clip.Bottom; y++)
                    Array.Fill(_mask, 1f, y * _width + _clip.X, _clip.Width);
            }
            else
                ClipMask(node, device);
            if (node.Mask != null)
                LuminanceMask(scene, node, device);
            return _mask;
        }

        /// <summary>The clip of <paramref name="node"/> as coverage inside the clip rectangle: the union of its shapes', through <paramref name="device"/>.</summary>
        private void ClipMask(SvgNode node, Affine device)
        {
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
        }

        // ---- elements drawn only through a reference: a mask's, a pattern's or a marker's content (SV6) ----

        /// <summary>
        /// <paramref name="parent"/>'s children painted into <paramref name="into"/> through <paramref name="device"/>, as
        /// the scene paints its own nodes but read on the spot: shapes, text, groups (their opacity folded into their
        /// shapes), uses, images. Nested masks, markers and clips inside such content are left out.
        /// </summary>
        private void PaintSubtree(SvgScene scene, Element parent, Affine device, byte[] into, float opacity, int depth)
        {
            if (depth > 16)
                return;
            for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
                PaintElement(scene, child, device, into, opacity, depth);
        }

        private void PaintElement(SvgScene scene, Element child, Affine device, byte[] into, float opacity, int depth)
        {
            if (child.Namespace != ElementNamespace.Svg || child.Style is not { } style || SvgScene.IsNotRendered(style))
                return;
            string tag = child.Document.Atoms.Name(child.Tag).ToLowerInvariant();
            if (tag is "defs" or "clippath" or "mask" or "marker" or "pattern" or "lineargradient" or "radialgradient" or "symbol" or "title" or "desc")
                return;
            SvgNode node = scene.Transient(child);
            Affine own = device.Then(node.Local);
            float alpha = opacity * Math.Clamp(style.Opacity.Number, 0, 1);
            if (tag == "use")
            {
                if (SvgScene.Referenced(child) is { } target && depth < 16)
                {
                    float x = scene.Length(child, "x", true), y = scene.Length(child, "y", false);
                    PaintElement(scene, target, own.Then(Affine.Translation(x, y)), into, alpha, depth + 1);
                }
                return;
            }
            if (tag == "image")
            {
                PaintImage(node, device.Then(node.Local), into, alpha);
                return;
            }
            if (node.Kind == SvgNodeKind.Group)
            {
                PaintSubtree(scene, child, own, into, alpha, depth + 1);
                return;
            }
            SvgPaint paint = SvgPaint.Of(style, child);
            if (!paint.Visible)
                return;
            if (node.Kind == SvgNodeKind.Text)
            {
                PaintText(node, own, alpha, into, scene.Diagonal, scene.Scale, paint);
                return;
            }
            float fill = paint.FillAlpha * alpha, strokeWidth = StrokeWidth(paint.StrokeWidth, scene.Diagonal, scene.Scale);
            float stroke = strokeWidth > 0 ? paint.StrokeAlpha * alpha : 0;
            if (fill > 0 && Begin(into, paint.Fill, paint.FillServer, paint.Color, fill, node, own))
            {
                _path.Fill(node.Verbs, node.Points, own);
                _path.Cover(node.EvenOdd, _coverTo);
            }
            if (stroke > 0 && Begin(into, paint.Stroke, paint.StrokeServer, paint.Color, stroke, node, own))
            {
                _path.Stroke(node.Verbs, node.Points, own, new StrokeStyle(strokeWidth, node.Cap, node.Join, node.MiterLimit, node.Dashes, node.DashOffset));
                _path.Cover(false, _coverTo);
            }
        }

        private byte[] _maskCanvas = [];

        /// <summary>
        /// <paramref name="node"/>'s mask (CSS Masking 1 §7.2): its content painted through the element's transform (in the
        /// box's units for maskContentUnits="objectBoundingBox"), inside the mask's region (x, y, width and height, by
        /// default 10% around the box), its luminance times its alpha multiplied into the mask array.
        /// </summary>
        private void LuminanceMask(SvgScene scene, SvgNode node, Affine device)
        {
            Element mask = node.Mask;
            AtomTable atoms = mask.Document.Atoms;
            int size = _width * _height * 4;
            if (_maskCanvas.Length < size)
                _maskCanvas = new byte[size];
            for (int y = _clip.Y; y < _clip.Bottom; y++)
                Array.Clear(_maskCanvas, (y * _width + _clip.X) * 4, _clip.Width * 4);
            bool userRegion = SvgGradient.Attribute(mask, atoms, "maskUnits") == "userSpaceOnUse";
            bool boxContent = SvgGradient.Attribute(mask, atoms, "maskContentUnits") == "objectBoundingBox";
            float F(string name, float fallback) => SvgGradient.Attribute(mask, atoms, name) is string v
                ? userRegion ? scene.Length(mask, name, name is "x" or "width") : Fraction(v) : fallback;
            (float rx, float ry, float rw, float rh) = (F("x", -0.1f), F("y", -0.1f), F("width", 1.2f), F("height", 1.2f));
            if (!userRegion)
                (rx, ry, rw, rh) = (node.BoxX + rx * node.BoxWidth, node.BoxY + ry * node.BoxHeight, rw * node.BoxWidth, rh * node.BoxHeight);
            Affine content = boxContent ? device.Then(new Affine(node.BoxWidth, 0, 0, node.BoxHeight, node.BoxX, node.BoxY)) : device;
            PaintSubtree(scene, mask, content, _maskCanvas, 1, 0);
            // The region as a clip: coverage of its rectangle through the element's transform.
            var path = new SvgPath();
            path.AddRect(rx, ry, rw, rh, 0, 0);
            float[] keep = (float[])_mask.Clone();
            for (int y = _clip.Y; y < _clip.Bottom; y++)
                Array.Clear(_mask, y * _width + _clip.X, _clip.Width);
            _path.Begin(_width, _height);
            _path.Clip(_clip);
            _path.Fill(path.Verbs.ToArray(), path.Points.ToArray(), device);
            (_maskSink.Mask, _maskSink.Width) = (_mask, _width);
            _path.Cover(false, _maskSink);
            for (int y = _clip.Y; y < _clip.Bottom; y++)
            {
                for (int x = _clip.X; x < _clip.Right; x++)
                {
                    int p = y * _width + x;
                    int at = p * 4;
                    // Premultiplied, so the weighted sum is luminance times alpha (sRGB weights, mask-type: luminance).
                    float luminance = (0.2125f * _maskCanvas[at] + 0.7154f * _maskCanvas[at + 1] + 0.0721f * _maskCanvas[at + 2]) / 255;
                    _mask[p] = keep[p] * _mask[p] * luminance;
                }
            }

            static float Fraction(string value)
            {
                value = value.Trim();
                bool percent = value.EndsWith('%');
                return float.TryParse(percent ? value[..^1] : value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float n) ? percent ? n / 100 : n : 0;
            }
        }

        private readonly ImageSink _image = new ImageSink();

        /// <summary>
        /// An <c>image</c>'s picture in its rectangle, fitted by its <c>preserveAspectRatio</c> (meet or slice, aligned; none
        /// stretches), sampled bilinearly through the inverse of its device transform, slice clipped to the rectangle.
        /// </summary>
        private void PaintImage(SvgNode node, Affine own, byte[] target, float alpha)
        {
            if (node.Picture is not { } picture || picture.Rgba.Length == 0 || !node.HasBox || alpha <= 0)
                return;
            AtomTable atoms = node.Element.Document.Atoms;
            SvgAspect aspect = SvgParser.AspectRatio(SvgGradient.Attribute(node.Element, atoms, "preserveAspectRatio"));
            float sx = node.BoxWidth / picture.Width, sy = node.BoxHeight / picture.Height, tx = 0, ty = 0;
            if (!aspect.None)
            {
                sx = sy = aspect.Slice ? MathF.Max(sx, sy) : MathF.Min(sx, sy);
                tx = (node.BoxWidth - picture.Width * sx) * aspect.AlignX / 2;
                ty = (node.BoxHeight - picture.Height * sy) * aspect.AlignY / 2;
            }
            Affine placed = own.Then(new Affine(sx, 0, 0, sy, node.BoxX + tx, node.BoxY + ty));
            float det = placed.A * placed.D - placed.B * placed.C;
            if (det == 0 || !float.IsFinite(det))
                return;
            ShapesPainted++;
            // The picture's own rectangle, inside the element's for slice.
            float left = MathF.Max(0, -tx / sx), top = MathF.Max(0, -ty / sy);
            float right = MathF.Min(picture.Width, (node.BoxWidth - tx) / sx), bottom = MathF.Min(picture.Height, (node.BoxHeight - ty) / sy);
            (_image.Canvas, _image.Width, _image.Alpha, _image.Picture, _image.ToPicture) = (target, _width, alpha, picture, placed.Inverse());
            (_image.Left, _image.Top, _image.Right, _image.Bottom) = (left, top, right, bottom);
            _path.Begin(_width, _height);
            _path.Clip(_clip);
            var path = new SvgPath();
            path.AddRect(left, top, right - left, bottom - top, 0, 0);
            _path.Fill(path.Verbs.ToArray(), path.Points.ToArray(), placed);
            _path.Cover(false, _image);
        }

        /// <summary>A pattern's tile, premultiplied, sampled bilinearly and repeated both ways, painted source-over where a path covers.</summary>
        private sealed class PatternSink : ICoverageSink
        {
            public byte[] Canvas, Tile;
            public int Width, TileWidth, TileHeight;
            public float Alpha;
            public Affine ToTile;

            public void Row(int y, int x0, ReadOnlySpan<float> coverage)
            {
                int line = y * Width * 4;
                for (int i = 0; i < coverage.Length; i++)
                {
                    (float px, float py) = ToTile.Apply(x0 + i + 0.5f, y + 0.5f);
                    px -= 0.5f;
                    py -= 0.5f;
                    float fx = px - MathF.Floor(px), fy = py - MathF.Floor(py);
                    int ix = Wrap((int)MathF.Floor(px), TileWidth), iy = Wrap((int)MathF.Floor(py), TileHeight);
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int sx = (k & 1) == 0 ? ix : ix + 1 == TileWidth ? 0 : ix + 1, sy = (k >> 1) == 0 ? iy : iy + 1 == TileHeight ? 0 : iy + 1;
                        float w = ((k & 1) == 0 ? 1 - fx : fx) * ((k >> 1) == 0 ? 1 - fy : fy);
                        int at = (sy * TileWidth + sx) * 4;
                        (r, g, b, a) = (r + Tile[at] * w, g + Tile[at + 1] * w, b + Tile[at + 2] * w, a + Tile[at + 3] * w);
                    }
                    float c = Alpha * coverage[i], keep = 1 - a / 255 * c;
                    int to = line + (x0 + i) * 4;
                    Canvas[to] = (byte)(r * c + Canvas[to] * keep + 0.5f);
                    Canvas[to + 1] = (byte)(g * c + Canvas[to + 1] * keep + 0.5f);
                    Canvas[to + 2] = (byte)(b * c + Canvas[to + 2] * keep + 0.5f);
                    Canvas[to + 3] = (byte)(a * c + Canvas[to + 3] * keep + 0.5f);
                }
            }
            private static int Wrap(int i, int n) => (i % n + n) % n;
        }

        /// <summary>
        /// A picture's pixels, straight RGBA sampled bilinearly and premultiplied, painted source-over where a path covers;
        /// samples kept inside the part of the picture drawn, as Chromium's source rectangle keeps them for slice.
        /// </summary>
        private sealed class ImageSink : ICoverageSink
        {
            public byte[] Canvas;
            public int Width;
            public float Alpha;
            public DecodedImage Picture;
            public Affine ToPicture;
            public float Left, Top, Right, Bottom;

            public void Row(int y, int x0, ReadOnlySpan<float> coverage)
            {
                int line = y * Width * 4, pw = Picture.Width, ph = Picture.Height;
                byte[] rgba = Picture.Rgba;
                for (int i = 0; i < coverage.Length; i++)
                {
                    (float px, float py) = ToPicture.Apply(x0 + i + 0.5f, y + 0.5f);
                    px = Math.Clamp(px, Left + 0.5f, MathF.Max(Left + 0.5f, Right - 0.5f)) - 0.5f;
                    py = Math.Clamp(py, Top + 0.5f, MathF.Max(Top + 0.5f, Bottom - 0.5f)) - 0.5f;
                    int ix = (int)MathF.Floor(px), iy = (int)MathF.Floor(py);
                    float fx = px - ix, fy = py - iy;
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int sx = Math.Clamp(ix + (k & 1), 0, pw - 1), sy = Math.Clamp(iy + (k >> 1), 0, ph - 1);
                        float w = ((k & 1) == 0 ? 1 - fx : fx) * ((k >> 1) == 0 ? 1 - fy : fy);
                        int at = (sy * pw + sx) * 4;
                        float sa = rgba[at + 3] / 255f * w;
                        (r, g, b, a) = (r + rgba[at] * sa, g + rgba[at + 1] * sa, b + rgba[at + 2] * sa, a + sa);
                    }
                    float c = Alpha * coverage[i], keep = 1 - a * c;
                    int to = line + (x0 + i) * 4;
                    Canvas[to] = (byte)(r * c + Canvas[to] * keep + 0.5f);
                    Canvas[to + 1] = (byte)(g * c + Canvas[to + 1] * keep + 0.5f);
                    Canvas[to + 2] = (byte)(b * c + Canvas[to + 2] * keep + 0.5f);
                    Canvas[to + 3] = (byte)(255 * a * c + Canvas[to + 3] * keep + 0.5f);
                }
            }
        }

        /// <summary>
        /// A shape's markers (SVG 2 §11.6) at its vertices: each marker's content through a translation to the vertex, its
        /// orientation (an angle, or auto along the path, auto-start-reverse turning the first), a scale by the stroke width
        /// for markerUnits="strokeWidth", its viewBox fitted into markerWidth × markerHeight (3 × 3) and its refX and refY at
        /// the vertex; clipped to its viewport unless its overflow is visible.
        /// </summary>
        private void PaintMarkers(SvgScene scene, SvgNode node, Affine own, byte[] into, float strokeWidth)
        {
            var vertices = SvgMarkers.Vertices(node.Verbs, node.Points);
            for (int v = 0; v < vertices.Count; v++)
            {
                Element marker = v == 0 ? node.MarkerStart : v == vertices.Count - 1 ? node.MarkerEnd : node.MarkerMid;
                if (marker == null)
                    continue;
                (float x, float y, float angle) = vertices[v];
                if (SvgMarkers.Placement(scene, marker, x, y, angle, v == 0, strokeWidth) is not var (transform, viewport) )
                    continue;
                Affine m = own.Then(transform);
                byte[] target = into;
                if (viewport is var (vx, vy, vw, vh) && MarkerLayer() is byte[] layer)
                {
                    PaintSubtree(scene, marker, m, layer, 1, 0);
                    // The marker's viewport as a clip: its layer composited through the rectangle's coverage.
                    EnsureMask();
                    for (int yy = _clip.Y; yy < _clip.Bottom; yy++)
                        Array.Clear(_mask, yy * _width + _clip.X, _clip.Width);
                    var path = new SvgPath();
                    path.AddRect(vx, vy, vw, vh, 0, 0);
                    _path.Begin(_width, _height);
                    _path.Clip(_clip);
                    _path.Fill(path.Verbs.ToArray(), path.Points.ToArray(), m);
                    (_maskSink.Mask, _maskSink.Width) = (_mask, _width);
                    _path.Cover(false, _maskSink);
                    Composite(layer, target, 1, _mask);
                }
                else
                    PaintSubtree(scene, marker, m, target, 1, 0);
            }
        }

        private byte[] _markerLayer = [];

        /// <summary>A cleared layer apart from the groups' own, which may all be open.</summary>
        private byte[] MarkerLayer()
        {
            if (_markerLayer.Length < _width * _height * 4)
                _markerLayer = new byte[_width * _height * 4];
            else
                Clear(_markerLayer);
            return _markerLayer;
        }

        private float[] EnsureMask()
        {
            if (_mask.Length < _width * _height)
                _mask = new float[_width * _height];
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
