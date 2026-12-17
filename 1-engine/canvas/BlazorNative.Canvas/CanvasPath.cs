using System;
using BlazorNative.Images;
using BlazorNative.Paint;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// A canvas path (HTML §4.12.5.1.6's <c>CanvasPath</c>, the 2D context's current path and <c>Path2D</c>): subpaths of
    /// lines and Bézier curves, arcs and ellipses added as cubic curves, each point carried through <see cref="Transform"/>
    /// as it is added. The context's own path is kept in device px (its transform the context's at each call); a
    /// <c>Path2D</c>'s in its own units (the identity), placed by the context's transform when drawn.
    /// </summary>
    /// <remarks>A call with an argument that is not finite adds nothing, as the standard says.</remarks>
    public sealed class CanvasPath
    {
        private SvgVerb[] _verbs = new SvgVerb[16];
        private float[] _points = new float[32];
        private int _verbCount, _pointCount;
        private bool _open;                                 // a subpath is begun: there is a last point
        private float _lastX, _lastY, _startX, _startY;     // in the path's space

        /// <summary>Applied to the points of each call as they are added.</summary>
        public Affine Transform { get; set; } = Affine.Identity;

        internal ReadOnlySpan<SvgVerb> Verbs => _verbs.AsSpan(0, _verbCount);

        internal ReadOnlySpan<float> Points => _points.AsSpan(0, _pointCount);

        public bool IsEmpty => _verbCount == 0;

        /// <summary>Empties the path (the context's <c>beginPath</c>).</summary>
        public void Clear()
        {
            (_verbCount, _pointCount, _open) = (0, 0, false);
        }

        /// <summary>
        /// <c>new Path2D(d)</c>: SVG path data as the engine's SVG images read it (SVG 2 §9.3); what follows an error is
        /// dropped, as SVG says.
        /// </summary>
        public static CanvasPath FromSvg(string data)
        {
            var svg = new SvgPath();
            svg.AddPathData(data ?? "");
            var path = new CanvasPath();
            var parsed = new CanvasPath();
            foreach (SvgVerb verb in svg.Verbs)
                parsed.AddVerb(verb);
            parsed.Reserve(svg.Points.Count);
            svg.Points.CopyTo(parsed._points);
            parsed._pointCount = svg.Points.Count;
            path.Append(parsed, Affine.Identity);
            return path;
        }

        /// <summary>A copy of the path, its points in this path's space, carried through <paramref name="m"/>.</summary>
        public CanvasPath Copy(Affine m)
        {
            var copy = new CanvasPath();
            copy.Append(this, m);
            return copy;
        }

        /// <summary>The last point in user units (the inverse of <see cref="Transform"/>), or false when no subpath is begun.</summary>
        public bool TryGetLastPoint(out float x, out float y)
        {
            (x, y) = Transform.Inverse().Apply(_lastX, _lastY);
            return _open;
        }

        public void MoveTo(float x, float y)
        {
            if (!Finite(x, y))
                return;
            (float px, float py) = Transform.Apply(x, y);
            Move(px, py);
        }

        public void LineTo(float x, float y)
        {
            if (!Finite(x, y))
                return;
            (float px, float py) = Transform.Apply(x, y);
            if (!_open)
                Move(px, py);
            else
                Line(px, py);
        }

        public void QuadraticCurveTo(float cx, float cy, float x, float y)
        {
            if (!Finite(cx, cy) || !Finite(x, y))
                return;
            (float pcx, float pcy) = Transform.Apply(cx, cy);
            (float px, float py) = Transform.Apply(x, y);
            if (!_open)
                Move(pcx, pcy);
            Add(SvgVerb.Quadratic, pcx, pcy, px, py);
            (_lastX, _lastY) = (px, py);
        }

        public void BezierCurveTo(float c1x, float c1y, float c2x, float c2y, float x, float y)
        {
            if (!Finite(c1x, c1y) || !Finite(c2x, c2y) || !Finite(x, y))
                return;
            (float a, float b) = Transform.Apply(c1x, c1y);
            (float c, float d) = Transform.Apply(c2x, c2y);
            (float px, float py) = Transform.Apply(x, y);
            if (!_open)
                Move(a, b);
            Add(SvgVerb.Cubic, a, b, c, d, px, py);
            (_lastX, _lastY) = (px, py);
        }

        /// <summary>Closes the subpath; the next segment starts a new one at its start.</summary>
        public void ClosePath()
        {
            if (!_open)
                return;
            AddVerb(SvgVerb.Close);
            (_lastX, _lastY) = (_startX, _startY);
        }

        /// <summary><c>rect()</c>: a closed subpath of the rectangle's four corners, a new subpath begun at its origin.</summary>
        public void Rect(float x, float y, float width, float height)
        {
            if (!Finite(x, y) || !Finite(width, height))
                return;
            MoveTo(x, y);
            LineTo(x + width, y);
            LineTo(x + width, y + height);
            LineTo(x, y + height);
            ClosePath();
        }

        /// <summary>
        /// <c>roundRect()</c> (HTML §4.12.5.1.6): the rectangle with its corners rounded by <paramref name="radii"/>, each a
        /// horizontal and a vertical radius, upper-left, upper-right, lower-right, lower-left, scaled down together where
        /// two would overlap; a negative width or height mirrors them.
        /// </summary>
        public void RoundRect(float x, float y, float width, float height, ReadOnlySpan<(float X, float Y)> radii)
        {
            if (!Finite(x, y) || !Finite(width, height) || radii.Length != 4)
                return;
            (float X, float Y) ul = radii[0], ur = radii[1], lr = radii[2], ll = radii[3];
            if (width < 0)
            {
                (x, width) = (x + width, -width);
                (ul, ur, ll, lr) = (ur, ul, lr, ll);
            }
            if (height < 0)
            {
                (y, height) = (y + height, -height);
                (ul, ll, ur, lr) = (ll, ul, lr, ur);
            }
            float scale = 1;
            if (ul.X + ur.X > width && ul.X + ur.X > 0) scale = MathF.Min(scale, width / (ul.X + ur.X));
            if (ll.X + lr.X > width && ll.X + lr.X > 0) scale = MathF.Min(scale, width / (ll.X + lr.X));
            if (ul.Y + ll.Y > height && ul.Y + ll.Y > 0) scale = MathF.Min(scale, height / (ul.Y + ll.Y));
            if (ur.Y + lr.Y > height && ur.Y + lr.Y > 0) scale = MathF.Min(scale, height / (ur.Y + lr.Y));
            ul = (ul.X * scale, ul.Y * scale);
            ur = (ur.X * scale, ur.Y * scale);
            lr = (lr.X * scale, lr.Y * scale);
            ll = (ll.X * scale, ll.Y * scale);
            MoveTo(x + ul.X, y);
            LineTo(x + width - ur.X, y);
            Corner(x + width - ur.X, y + ur.Y, ur.X, ur.Y, -MathF.PI / 2);
            LineTo(x + width, y + height - lr.Y);
            Corner(x + width - lr.X, y + height - lr.Y, lr.X, lr.Y, 0);
            LineTo(x + ll.X, y + height);
            Corner(x + ll.X, y + height - ll.Y, ll.X, ll.Y, MathF.PI / 2);
            LineTo(x, y + ul.Y);
            Corner(x + ul.X, y + ul.Y, ul.X, ul.Y, MathF.PI);
            ClosePath();
            MoveTo(x, y);
        }

        /// <summary>A quarter of an ellipse about (<paramref name="cx"/>, <paramref name="cy"/>), clockwise from <paramref name="from"/>.</summary>
        private void Corner(float cx, float cy, float rx, float ry, float from)
        {
            if (rx > 0 && ry > 0)
                Segments(cx, cy, rx, ry, 0, from, MathF.PI / 2);
        }

        /// <summary><c>arc()</c>: <see cref="Ellipse"/> with equal radii.</summary>
        /// <returns>False for a negative radius (the binding's <c>IndexSizeError</c>).</returns>
        public bool Arc(float x, float y, float radius, float startAngle, float endAngle, bool anticlockwise)
            => Ellipse(x, y, radius, radius, 0, startAngle, endAngle, anticlockwise);

        /// <summary>
        /// <c>ellipse()</c> (HTML §4.12.5.1.6): a line from the last point to the arc's start where a subpath is begun, then
        /// the arc, swept as the standard (and Chromium) settle its angles: a whole turn at most.
        /// </summary>
        /// <returns>False for a negative radius (the binding's <c>IndexSizeError</c>).</returns>
        public bool Ellipse(float x, float y, float radiusX, float radiusY, float rotation, float startAngle, float endAngle, bool anticlockwise)
        {
            if (!Finite(x, y) || !Finite(radiusX, radiusY) || !Finite(rotation, startAngle) || !float.IsFinite(endAngle))
                return true;
            if (radiusX < 0 || radiusY < 0)
                return false;
            const float Turn = 2 * MathF.PI;
            float start = startAngle % Turn;
            if (start < 0)
                start += Turn;
            float end = endAngle + (start - startAngle);
            if (!anticlockwise && end - start >= Turn)
                end = start + Turn;
            else if (anticlockwise && start - end >= Turn)
                end = start - Turn;
            else if (!anticlockwise && start > end)
                end = start + (Turn - (start - end) % Turn);
            else if (anticlockwise && start < end)
                end = start - (Turn - (end - start) % Turn);
            (float sin, float cos) = MathF.SinCos(rotation);
            (float s0, float c0) = MathF.SinCos(start);
            float sx = x + radiusX * c0 * cos - radiusY * s0 * sin, sy = y + radiusX * c0 * sin + radiusY * s0 * cos;
            LineTo(sx, sy);
            if (radiusX == 0 || radiusY == 0)
            {
                (float s1, float c1) = MathF.SinCos(end);
                LineTo(x + radiusX * c1 * cos - radiusY * s1 * sin, y + radiusX * c1 * sin + radiusY * s1 * cos);
                return true;
            }
            Segments(x, y, radiusX, radiusY, rotation, start, end - start);
            return true;
        }

        /// <summary>The arc as cubic curves of a quarter turn at most, from the last point (its start).</summary>
        private void Segments(float cx, float cy, float rx, float ry, float rotation, float from, float sweep)
        {
            int n = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(sweep) / (MathF.PI / 2) - 1e-4f));
            float step = sweep / n, k = 4f / 3 * MathF.Tan(step / 4);
            (float sin, float cos) = MathF.SinCos(rotation);
            (float X, float Y) At(float ex, float ey) => (cx + ex * cos - ey * sin, cy + ex * sin + ey * cos);
            float a = from;
            for (int i = 0; i < n; i++)
            {
                float b = a + step;
                (float sa, float ca) = MathF.SinCos(a);
                (float sb, float cb) = MathF.SinCos(b);
                (float x1, float y1) = At(rx * (ca - k * sa), ry * (sa + k * ca));
                (float x2, float y2) = At(rx * (cb + k * sb), ry * (sb - k * cb));
                (float x3, float y3) = At(rx * cb, ry * sb);
                BezierCurveTo(x1, y1, x2, y2, x3, y3);
                a = b;
            }
        }

        /// <summary>
        /// <c>arcTo()</c> (HTML §4.12.5.1.6): the arc of radius <paramref name="radius"/> tangent to the lines from the last
        /// point through (x1, y1) to (x2, y2), joined by a line from the last point; a line to (x1, y1) where the points do not
        /// make a corner.
        /// </summary>
        /// <returns>False for a negative radius (the binding's <c>IndexSizeError</c>).</returns>
        public bool ArcTo(float x1, float y1, float x2, float y2, float radius)
        {
            if (!Finite(x1, y1) || !Finite(x2, y2) || !float.IsFinite(radius))
                return true;
            if (radius < 0)
                return false;
            if (!_open)
                MoveTo(x1, y1);
            TryGetLastPoint(out float x0, out float y0);
            float d0x = x0 - x1, d0y = y0 - y1, d2x = x2 - x1, d2y = y2 - y1;
            float l0 = MathF.Sqrt(d0x * d0x + d0y * d0y), l2 = MathF.Sqrt(d2x * d2x + d2y * d2y);
            float cross = d0x * d2y - d0y * d2x;
            if (l0 == 0 || l2 == 0 || radius == 0 || MathF.Abs(cross) <= 1e-6f * l0 * l2)
            {
                LineTo(x1, y1);
                return true;
            }
            float cosAngle = (d0x * d2x + d0y * d2y) / (l0 * l2);
            float half = MathF.Acos(Math.Clamp(cosAngle, -1, 1)) / 2;
            float reach = radius / MathF.Tan(half);
            float t0x = x1 + d0x / l0 * reach, t0y = y1 + d0y / l0 * reach;
            float t2x = x1 + d2x / l2 * reach, t2y = y1 + d2y / l2 * reach;
            // The centre lies along the bisector, radius / sin(half) from the corner.
            float bx = d0x / l0 + d2x / l2, by = d0y / l0 + d2y / l2, bl = MathF.Sqrt(bx * bx + by * by);
            float centre = radius / MathF.Sin(half);
            float cx = x1 + bx / bl * centre, cy = y1 + by / bl * centre;
            float a0 = MathF.Atan2(t0y - cy, t0x - cx), a1 = MathF.Atan2(t2y - cy, t2x - cx);
            LineTo(t0x, t0y);
            float sweep = a1 - a0;
            bool anticlockwise = cross > 0;
            if (anticlockwise && sweep > 0)
                sweep -= 2 * MathF.PI;
            else if (!anticlockwise && sweep < 0)
                sweep += 2 * MathF.PI;
            Segments(cx, cy, radius, radius, 0, a0, sweep);
            return true;
        }

        /// <summary><c>addPath()</c>: <paramref name="path"/>'s subpaths, carried through <paramref name="m"/> and then this path's transform.</summary>
        public void AddPath(CanvasPath path, Affine m) => Append(path, Transform.Then(m));

        private void Append(CanvasPath path, Affine m)
        {
            ReadOnlySpan<float> p = path.Points;
            int at = 0;
            foreach (SvgVerb verb in path.Verbs)
            {
                switch (verb)
                {
                    case SvgVerb.Move:
                    {
                        (float x, float y) = m.Apply(p[at], p[at + 1]);
                        Move(x, y);
                        at += 2;
                        break;
                    }
                    case SvgVerb.Line:
                    {
                        (float x, float y) = m.Apply(p[at], p[at + 1]);
                        if (!_open)
                            Move(x, y);
                        else
                            Line(x, y);
                        at += 2;
                        break;
                    }
                    case SvgVerb.Quadratic:
                    {
                        (float cx, float cy) = m.Apply(p[at], p[at + 1]);
                        (float x, float y) = m.Apply(p[at + 2], p[at + 3]);
                        if (!_open)
                            Move(cx, cy);
                        Add(SvgVerb.Quadratic, cx, cy, x, y);
                        (_lastX, _lastY) = (x, y);
                        at += 4;
                        break;
                    }
                    case SvgVerb.Cubic:
                    {
                        (float ax, float ay) = m.Apply(p[at], p[at + 1]);
                        (float bx, float by) = m.Apply(p[at + 2], p[at + 3]);
                        (float x, float y) = m.Apply(p[at + 4], p[at + 5]);
                        if (!_open)
                            Move(ax, ay);
                        Add(SvgVerb.Cubic, ax, ay, bx, by, x, y);
                        (_lastX, _lastY) = (x, y);
                        at += 6;
                        break;
                    }
                    case SvgVerb.Close:
                        ClosePath();
                        break;
                }
            }
        }

        /// <summary>The bounds of the path's points (control points included) in its space; empty for an empty path.</summary>
        internal (float Left, float Top, float Right, float Bottom) Bounds()
        {
            if (_pointCount == 0)
                return (0, 0, 0, 0);
            float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;
            for (int i = 0; i < _pointCount; i += 2)
            {
                left = MathF.Min(left, _points[i]);
                right = MathF.Max(right, _points[i]);
                top = MathF.Min(top, _points[i + 1]);
                bottom = MathF.Max(bottom, _points[i + 1]);
            }
            return (left, top, right, bottom);
        }

        private void Move(float x, float y)
        {
            Add(SvgVerb.Move, x, y);
            (_lastX, _lastY, _startX, _startY, _open) = (x, y, x, y, true);
        }

        private void Line(float x, float y)
        {
            Add(SvgVerb.Line, x, y);
            (_lastX, _lastY) = (x, y);
        }

        private void Add(SvgVerb verb, float a, float b)
        {
            AddVerb(verb);
            Reserve(2);
            _points[_pointCount++] = a;
            _points[_pointCount++] = b;
        }

        private void Add(SvgVerb verb, float a, float b, float c, float d)
        {
            AddVerb(verb);
            Reserve(4);
            (_points[_pointCount], _points[_pointCount + 1], _points[_pointCount + 2], _points[_pointCount + 3]) = (a, b, c, d);
            _pointCount += 4;
        }

        private void Add(SvgVerb verb, float a, float b, float c, float d, float e, float f)
        {
            AddVerb(verb);
            Reserve(6);
            (_points[_pointCount], _points[_pointCount + 1], _points[_pointCount + 2], _points[_pointCount + 3]) = (a, b, c, d);
            (_points[_pointCount + 4], _points[_pointCount + 5]) = (e, f);
            _pointCount += 6;
        }

        private void AddVerb(SvgVerb verb)
        {
            if (_verbCount == _verbs.Length)
                Array.Resize(ref _verbs, _verbs.Length * 2);
            _verbs[_verbCount++] = verb;
        }

        private void Reserve(int count)
        {
            if (_pointCount + count > _points.Length)
                Array.Resize(ref _points, Math.Max(_points.Length * 2, _pointCount + count));
        }

        private static bool Finite(float a, float b) => float.IsFinite(a) && float.IsFinite(b);
    }
}
