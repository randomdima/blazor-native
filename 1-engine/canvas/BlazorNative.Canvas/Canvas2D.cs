using System;
using System.Collections.Generic;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// A canvas's 2D context (HTML §4.12.5.1, <c>CanvasRenderingContext2D</c>) as a C# model over its <see cref="CanvasBitmap"/>:
    /// the drawing state and its stack, the current path, and the drawing operations, rasterised on the CPU. A binding to
    /// script keeps what the standard says about argument conversion; everything after it is here.
    /// </summary>
    /// <remarks>
    /// Not drawn yet: shadows and filters (kept in the state, read back, ignored when drawing: Tech-Debt E41). Text runs left
    /// to right only.
    /// </remarks>
    public sealed class Canvas2D
    {
        /// <summary>The drawing state (§4.12.5.1.2): what <see cref="Save"/> keeps and <see cref="Restore"/> puts back.</summary>
        private sealed class State
        {
            public Affine Transform = Affine.Identity;
            public float[] Clip;                                // a coverage per pixel, replaced (never changed) by clip(); null for none
            public CanvasPaint Fill = CanvasColor.Black, Stroke = CanvasColor.Black;
            public float GlobalAlpha = 1;
            public CanvasComposite Composite;
            public bool Smoothing = true;
            public string SmoothingQuality = "low";
            public float LineWidth = 1, MiterLimit = 10, DashOffset;
            public CanvasLineCap Cap;
            public CanvasLineJoin Join;
            public float[] Dash = [];
            public CanvasFont Font = CanvasFont.Default;
            public CanvasTextAlign Align;
            public CanvasTextBaseline Baseline;
            public float ShadowOffsetX, ShadowOffsetY, ShadowBlur;
            public uint ShadowColor;
            public string Filter = "none", Direction = "inherit", LetterSpacing = "0px", WordSpacing = "0px", FontKerning = "auto";
            public string FontStretch = "normal", FontVariantCaps = "normal", TextRendering = "auto", Lang = "inherit";

            public State Copy() => (State)MemberwiseClone();
        }

        private readonly CanvasBitmap _bitmap;
        private readonly CanvasPath _path = new CanvasPath();
        private readonly CanvasRaster _raster = new CanvasRaster();
        private readonly CanvasPath _rect = new CanvasPath();
        private readonly Stack<State> _saved = new Stack<State>();
        private State _state = new State();

        public Canvas2D(CanvasBitmap bitmap) => _bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));

        public CanvasBitmap Bitmap => _bitmap;

        /// <summary>The fonts text is shaped and drawn in: the document's text port; null draws no text and measures it empty.</summary>
        public Func<ITextPort> Fonts { get; set; }

        // ---- state ----

        public void Save() => _saved.Push(_state.Copy());

        public void Restore()
        {
            if (_saved.Count > 0)
                _state = _saved.Pop();
        }

        /// <summary><c>reset()</c> (§4.12.5.1.3): the bitmap cleared, the path emptied, the stack and the state back to their defaults.</summary>
        public void Reset()
        {
            Array.Clear(_bitmap.Data);
            _bitmap.Changed(0, 0, _bitmap.Width, _bitmap.Height);
            ResetState();
        }

        /// <summary>The path, the stack and the state back to their defaults, the pixels kept: what setting a canvas's size does beside clearing them.</summary>
        public void ResetState()
        {
            _path.Clear();
            _saved.Clear();
            _state = new State();
        }

        // ---- transforms ----

        /// <summary>The current transform, from user units to bitmap pixels.</summary>
        public Affine Transform => _state.Transform;

        public void Scale(float x, float y)
        {
            if (Finite(x, y))
                _state.Transform = _state.Transform.Then(Affine.Scaling(x, y));
        }

        /// <summary>A clockwise turn by <paramref name="angle"/> radians.</summary>
        public void Rotate(float angle)
        {
            if (!float.IsFinite(angle))
                return;
            (float sin, float cos) = MathF.SinCos(angle);
            _state.Transform = _state.Transform.Then(new Affine(cos, sin, -sin, cos, 0, 0));
        }

        public void Translate(float x, float y)
        {
            if (Finite(x, y))
                _state.Transform = _state.Transform.Then(Affine.Translation(x, y));
        }

        /// <summary><c>transform(a, b, c, d, e, f)</c>: multiplies the current transform.</summary>
        public void TransformBy(float a, float b, float c, float d, float e, float f)
        {
            if (Finite(a, b) && Finite(c, d) && Finite(e, f))
                _state.Transform = _state.Transform.Then(new Affine(a, b, c, d, e, f));
        }

        public void SetTransform(float a, float b, float c, float d, float e, float f)
        {
            if (Finite(a, b) && Finite(c, d) && Finite(e, f))
                _state.Transform = new Affine(a, b, c, d, e, f);
        }

        public void ResetTransform() => _state.Transform = Affine.Identity;

        // ---- styles ----

        public CanvasPaint FillStyle { get => _state.Fill; set => _state.Fill = value ?? _state.Fill; }
        public CanvasPaint StrokeStyle { get => _state.Stroke; set => _state.Stroke = value ?? _state.Stroke; }

        /// <summary>In [0, 1]; a value outside it, or not finite, is ignored.</summary>
        public float GlobalAlpha
        {
            get => _state.GlobalAlpha;
            set
            {
                if (value >= 0 && value <= 1)
                    _state.GlobalAlpha = value;
            }
        }

        public CanvasComposite GlobalCompositeOperation { get => _state.Composite; set => _state.Composite = value; }
        public bool ImageSmoothingEnabled { get => _state.Smoothing; set => _state.Smoothing = value; }
        public string ImageSmoothingQuality { get => _state.SmoothingQuality; set => _state.SmoothingQuality = value; }

        /// <summary>Positive and finite; anything else is ignored.</summary>
        public float LineWidth
        {
            get => _state.LineWidth;
            set
            {
                if (value > 0 && float.IsFinite(value))
                    _state.LineWidth = value;
            }
        }

        public float MiterLimit
        {
            get => _state.MiterLimit;
            set
            {
                if (value > 0 && float.IsFinite(value))
                    _state.MiterLimit = value;
            }
        }

        public CanvasLineCap LineCap { get => _state.Cap; set => _state.Cap = value; }
        public CanvasLineJoin LineJoin { get => _state.Join; set => _state.Join = value; }

        /// <summary>
        /// <c>setLineDash()</c>: ignored when a value is negative or not finite; an odd count is taken twice (§4.12.5.1.4).
        /// </summary>
        public void SetLineDash(ReadOnlySpan<float> segments)
        {
            foreach (float s in segments)
            {
                if (!(s >= 0) || !float.IsFinite(s))
                    return;
            }
            _state.Dash = segments.Length % 2 == 1 ? [.. segments, .. segments] : segments.ToArray();
        }

        public float[] LineDash => (float[])_state.Dash.Clone();

        public float LineDashOffset
        {
            get => _state.DashOffset;
            set
            {
                if (float.IsFinite(value))
                    _state.DashOffset = value;
            }
        }

        public CanvasFont Font { get => _state.Font; set => _state.Font = value ?? _state.Font; }
        public CanvasTextAlign TextAlign { get => _state.Align; set => _state.Align = value; }
        public CanvasTextBaseline TextBaseline { get => _state.Baseline; set => _state.Baseline = value; }

        // Kept in the state and read back; not drawn (Tech-Debt E41).
        public float ShadowOffsetX { get => _state.ShadowOffsetX; set => _state.ShadowOffsetX = float.IsFinite(value) ? value : _state.ShadowOffsetX; }
        public float ShadowOffsetY { get => _state.ShadowOffsetY; set => _state.ShadowOffsetY = float.IsFinite(value) ? value : _state.ShadowOffsetY; }
        public float ShadowBlur { get => _state.ShadowBlur; set => _state.ShadowBlur = value >= 0 && float.IsFinite(value) ? value : _state.ShadowBlur; }
        public uint ShadowColor { get => _state.ShadowColor; set => _state.ShadowColor = value; }
        public string Filter { get => _state.Filter; set => _state.Filter = value; }

        // Text settings kept in the state and read back; drawing does not use them yet.
        public string Direction { get => _state.Direction; set => _state.Direction = value; }
        public string LetterSpacing { get => _state.LetterSpacing; set => _state.LetterSpacing = value; }
        public string WordSpacing { get => _state.WordSpacing; set => _state.WordSpacing = value; }
        public string FontKerning { get => _state.FontKerning; set => _state.FontKerning = value; }
        public string FontStretch { get => _state.FontStretch; set => _state.FontStretch = value; }
        public string FontVariantCaps { get => _state.FontVariantCaps; set => _state.FontVariantCaps = value; }
        public string TextRendering { get => _state.TextRendering; set => _state.TextRendering = value; }
        public string Lang { get => _state.Lang; set => _state.Lang = value; }

        // ---- the current path ----

        /// <summary>The current path, in bitmap pixels: points added through it are carried by the current transform.</summary>
        public CanvasPath Path
        {
            get
            {
                _path.Transform = _state.Transform;
                return _path;
            }
        }

        public void BeginPath() => _path.Clear();

        // ---- drawing ----

        /// <summary><c>fill()</c>: the current path, or <paramref name="path"/> under the current transform, filled.</summary>
        public void Fill(CanvasPath path = null, bool evenOdd = false)
        {
            Begin();
            if (path == null)
                _raster.Path.Fill(_path.Verbs, _path.Points, Affine.Identity);
            else
                _raster.Path.Fill(path.Verbs, path.Points, _state.Transform);
            Draw(evenOdd, _state.Fill);
        }

        /// <summary><c>stroke()</c>: the current path, or <paramref name="path"/>, stroked in user units under the current transform.</summary>
        public void Stroke(CanvasPath path = null)
        {
            if (!TryUserPath(path, out CanvasPath user))
                return;
            Begin();
            _raster.Path.Stroke(user.Verbs, user.Points, _state.Transform, LineStyle());
            Draw(false, _state.Stroke);
        }

        /// <summary><c>clip()</c>: the clip region becomes its intersection with the path's inside (§4.12.5.1.15).</summary>
        public void Clip(CanvasPath path = null, bool evenOdd = false)
        {
            int width = _bitmap.Width, height = _bitmap.Height;
            var mask = new float[width * height];
            var gather = new MaskSink { Mask = mask, Width = width };
            _raster.Begin(_bitmap);
            if (path == null)
                _raster.Path.Fill(_path.Verbs, _path.Points, Affine.Identity);
            else
                _raster.Path.Fill(path.Verbs, path.Points, _state.Transform);
            _raster.Path.Cover(evenOdd, gather);
            if (_state.Clip is { } previous)
            {
                for (int i = 0; i < mask.Length; i++)
                    mask[i] *= previous[i];
            }
            _state.Clip = mask;
        }

        private sealed class MaskSink : ICoverageSink
        {
            public float[] Mask;
            public int Width;

            public void Row(int y, int x0, ReadOnlySpan<float> coverage) => coverage.CopyTo(Mask.AsSpan(y * Width + x0));
        }

        /// <summary><c>isPointInPath()</c>: whether (x, y), in bitmap pixels, is inside the path (<paramref name="path"/> under the current transform).</summary>
        public bool IsPointInPath(CanvasPath path, float x, float y, bool evenOdd = false)
        {
            if (!Finite(x, y))
                return false;
            var winding = new WindingTest(x, y, evenOdd);
            PathRasterizer.Flatten((path ?? _path).Verbs, (path ?? _path).Points, path == null ? Affine.Identity : _state.Transform, PathRasterizer.Tolerance, winding.Point);
            return winding.Inside();
        }

        /// <summary><c>isPointInStroke()</c>: whether (x, y), in bitmap pixels, is inside the path's stroke with the current line styles.</summary>
        public bool IsPointInStroke(CanvasPath path, float x, float y)
        {
            if (!Finite(x, y) || !TryUserPath(path, out CanvasPath user))
                return false;
            var probe = new PathRasterizer();
            probe.Begin(1, int.MaxValue);
            probe.Stroke(user.Verbs, user.Points, _state.Transform, LineStyle());
            return probe.Contains(x, y);
        }

        /// <summary>The path to stroke in user units: the current path brought back from pixels, or <paramref name="path"/> as it is.</summary>
        private bool TryUserPath(CanvasPath path, out CanvasPath user)
        {
            if (path != null)
            {
                user = path;
                return true;
            }
            Affine m = _state.Transform;
            user = null;
            if (MathF.Abs(m.A * m.D - m.B * m.C) < 1e-12f)
                return false;                                   // a transform with no inverse strokes nothing
            user = _path.Copy(m.Inverse());
            return true;
        }

        private StrokeStyle LineStyle()
        {
            var cap = _state.Cap switch { CanvasLineCap.Round => SvgLineCap.Round, CanvasLineCap.Square => SvgLineCap.Square, _ => SvgLineCap.Butt };
            var join = _state.Join switch { CanvasLineJoin.Round => SvgLineJoin.Round, CanvasLineJoin.Bevel => SvgLineJoin.Bevel, _ => SvgLineJoin.Miter };
            float[] dash = _state.Dash.Length > 0 && Array.Exists(_state.Dash, d => d > 0) ? _state.Dash : null;
            return new StrokeStyle(_state.LineWidth, cap, join, _state.MiterLimit, dash, _state.DashOffset);
        }

        public void FillRect(float x, float y, float width, float height)
        {
            if (!Finite(x, y) || !Finite(width, height) || width == 0 || height == 0)
                return;
            BeginRect(x, y, width, height);
            Draw(false, _state.Fill);
        }

        public void StrokeRect(float x, float y, float width, float height)
        {
            if (!Finite(x, y) || !Finite(width, height))
                return;
            var rect = new CanvasPath();
            if (width == 0 && height == 0)
                return;
            if (width == 0 || height == 0)
            {
                // A line: stroked with its caps as a path of one segment would be (§4.12.5.1.13).
                rect.MoveTo(x, y);
                rect.LineTo(x + width, y + height);
            }
            else
                rect.Rect(x, y, width, height);
            Begin();
            _raster.Path.Stroke(rect.Verbs, rect.Points, _state.Transform, LineStyle());
            Draw(false, _state.Stroke);
        }

        /// <summary><c>clearRect()</c>: the rectangle's pixels, inside the clip, become transparent black.</summary>
        public void ClearRect(float x, float y, float width, float height)
        {
            if (!Finite(x, y) || !Finite(width, height) || width == 0 || height == 0)
                return;
            BeginRect(x, y, width, height);
            _raster.Draw(_bitmap, false, CanvasColor.Black, Affine.Identity, 1, CanvasComposite.DestinationOut, _state.Clip);
        }

        /// <summary>
        /// Starts a shape of a rectangle in user units: covered exactly when the transform only scales and moves (the
        /// commonest drawing), else through its path.
        /// </summary>
        private void BeginRect(float x, float y, float width, float height)
        {
            Affine m = _state.Transform;
            if (m.B == 0 && m.C == 0)
            {
                (float x0, float y0) = m.Apply(x, y);
                (float x1, float y1) = m.Apply(x + width, y + height);
                _raster.BeginRect(_bitmap, x0, y0, x1, y1);
                return;
            }
            _rect.Clear();
            _rect.Rect(x, y, width, height);
            Begin();
            _raster.Path.Fill(_rect.Verbs, _rect.Points, m);
        }

        // ---- text ----

        public void FillText(string text, float x, float y, float? maxWidth = null) => Text(text, x, y, maxWidth, stroke: false);

        public void StrokeText(string text, float x, float y, float? maxWidth = null) => Text(text, x, y, maxWidth, stroke: true);

        private void Text(string text, float x, float y, float? maxWidth, bool stroke)
        {
            if (text == null || !Finite(x, y) || maxWidth is { } max && !(max > 0) || Fonts?.Invoke() is not { } port)
                return;
            float size = _state.Font.Size;
            CanvasText.Run run = CanvasText.Shape(port, _state.Font, text);
            if (run.Glyphs.Count == 0)
                return;
            float scaleX = maxWidth is { } limit && run.Width > limit ? limit / run.Width : 1;
            float originX = x - CanvasText.AlignShift(run.Width, _state.Align) * scaleX;
            float originY = y + CanvasText.BaselineShift(run, size, _state.Baseline);
            var outlines = new CanvasPath();
            Begin();
            if (stroke)
            {
                CanvasText.AddOutlines(port, run, size, originX, originY, scaleX, Affine.Identity, outlines);
                _raster.Path.Stroke(outlines.Verbs, outlines.Points, _state.Transform, LineStyle());
                Draw(false, _state.Stroke);
            }
            else
            {
                CanvasText.AddOutlines(port, run, size, originX, originY, scaleX, _state.Transform, outlines);
                _raster.Path.Fill(outlines.Verbs, outlines.Points, Affine.Identity);
                Draw(false, _state.Fill);
            }
        }

        /// <summary><c>measureText()</c> in the current font, alignment and baseline; empty metrics without fonts.</summary>
        public CanvasTextMetrics MeasureText(string text)
        {
            if (text == null || Fonts?.Invoke() is not { } port)
                return default;
            CanvasText.Run run = CanvasText.Shape(port, _state.Font, text);
            return CanvasText.Measure(port, run, _state.Font.Size, _state.Align, _state.Baseline);
        }

        // ---- images ----

        /// <summary>
        /// <c>drawImage()</c> (§4.12.5.1.14): the source rectangle of <paramref name="image"/> drawn into the destination
        /// rectangle under the current transform, smoothed as <see cref="ImageSmoothingEnabled"/> says. Nothing for an empty
        /// rectangle; a source rectangle reaching outside the image is cut to it, the destination with it.
        /// </summary>
        public void DrawImage(CanvasImageSource image, float sx, float sy, float sw, float sh, float dx, float dy, float dw, float dh)
        {
            if (image == null || !Finite(sx, sy) || !Finite(sw, sh) || !Finite(dx, dy) || !Finite(dw, dh))
                return;
            if (sw < 0)
                (sx, sw) = (sx + sw, -sw);
            if (sh < 0)
                (sy, sh) = (sy + sh, -sh);
            if (dw < 0)
                (dx, dw) = (dx + dw, -dw);
            if (dh < 0)
                (dy, dh) = (dy + dh, -dh);
            if (sw == 0 || sh == 0 || dw == 0 || dh == 0)
                return;
            // The source cut to the image, the destination by the same proportion.
            float scaleX = dw / sw, scaleY = dh / sh;
            float left = MathF.Max(sx, 0), top = MathF.Max(sy, 0), right = MathF.Min(sx + sw, image.Width), bottom = MathF.Min(sy + sh, image.Height);
            if (right <= left || bottom <= top)
                return;
            dx += (left - sx) * scaleX;
            dy += (top - sy) * scaleY;
            (sx, sy, sw, sh, dw, dh) = (left, top, right - left, bottom - top, (right - left) * scaleX, (bottom - top) * scaleY);
            var paint = new ImagePaint
            {
                Image = image, Smooth = _state.Smoothing,
                SourceX = sx, SourceY = sy, SourceWidth = sw, SourceHeight = sh,
                DestinationX = dx, DestinationY = dy, DestinationWidth = dw, DestinationHeight = dh,
            };
            BeginRect(dx, dy, dw, dh);
            Draw(false, paint);
        }

        // ---- the raster ----

        private void Begin() => _raster.Begin(_bitmap);

        private void Draw(bool evenOdd, CanvasPaint paint)
        {
            if (paint is CanvasPattern pattern)
                pattern.Smooth = _state.Smoothing;
            Affine m = _state.Transform;
            Affine inverse = MathF.Abs(m.A * m.D - m.B * m.C) < 1e-12f ? Affine.Identity : m.Inverse();
            _raster.Draw(_bitmap, evenOdd, paint, inverse, _state.GlobalAlpha, _state.Composite, _state.Clip);
        }

        private static bool Finite(float a, float b) => float.IsFinite(a) && float.IsFinite(b);

        /// <summary>The winding of a path about a point, flattened, for <see cref="IsPointInPath"/>.</summary>
        private sealed class WindingTest(float x, float y, bool evenOdd)
        {
            private float _startX, _startY, _lastX, _lastY;
            private bool _open;
            private int _winding;

            public void Point(float px, float py, bool start)
            {
                if (_open && (start || float.IsNaN(px)))
                {
                    Edge(_lastX, _lastY, _startX, _startY);
                    _open = false;
                }
                if (float.IsNaN(px))
                    return;
                if (start)
                    (_startX, _startY, _open) = (px, py, true);
                else
                    Edge(_lastX, _lastY, px, py);
                (_lastX, _lastY) = (px, py);
            }

            private void Edge(float x0, float y0, float x1, float y1)
            {
                if (y0 <= y && y1 > y && (x1 - x0) * (y - y0) - (x - x0) * (y1 - y0) > 0)
                    _winding++;
                else if (y0 > y && y1 <= y && (x1 - x0) * (y - y0) - (x - x0) * (y1 - y0) < 0)
                    _winding--;
            }

            public bool Inside()
            {
                if (_open)
                    Edge(_lastX, _lastY, _startX, _startY);
                _open = false;
                return evenOdd ? (_winding & 1) != 0 : _winding != 0;
            }
        }
    }
}
