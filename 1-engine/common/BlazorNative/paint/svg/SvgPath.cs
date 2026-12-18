using System;
using System.Collections.Generic;
using System.Globalization;

namespace BlazorNative.Images
{
    /// <summary>Numbers in SVG's attribute grammar: separated by white space and at most one comma, signs and points ending a number ("0-.5.5" is 0, -0.5, 0.5).</summary>
    internal ref struct SvgNumbers(ReadOnlySpan<char> text)
    {
        private readonly ReadOnlySpan<char> _text = text;
        private int _at;

        public bool AtEnd
        {
            get
            {
                SkipSeparators();
                return _at >= _text.Length;
            }
        }

        public char Peek()
        {
            SkipSeparators();
            return _at < _text.Length ? _text[_at] : '\0';
        }

        /// <summary>A command letter, if one is next.</summary>
        public bool Letter(out char letter)
        {
            SkipSpace();
            letter = _at < _text.Length && char.IsAsciiLetter(_text[_at]) && _text[_at] is not ('e' or 'E') ? _text[_at++] : '\0';
            return letter != '\0';
        }

        public bool Next(out float value)
        {
            value = 0;
            SkipSeparators();
            int start = _at;
            if (_at < _text.Length && _text[_at] is '+' or '-')
                _at++;
            int digits = Digits();
            if (_at < _text.Length && _text[_at] == '.')
            {
                _at++;
                digits += Digits();
            }
            if (digits == 0)
            {
                _at = start;
                return false;
            }
            if (_at < _text.Length && _text[_at] is 'e' or 'E')
            {
                int mark = _at++;
                if (_at < _text.Length && _text[_at] is '+' or '-')
                    _at++;
                if (Digits() == 0)
                    _at = mark;
            }
            if (!float.TryParse(_text[start.._at], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !float.IsFinite(value))
            {
                _at = start;
                return false;
            }
            return true;
        }

        /// <summary>An arc's flag: a lone 0 or 1, which needs no separator after it.</summary>
        public bool Flag(out bool value)
        {
            SkipSeparators();
            value = _at < _text.Length && _text[_at] == '1';
            if (_at < _text.Length && _text[_at] is '0' or '1')
            {
                _at++;
                return true;
            }
            return false;
        }

        private int Digits()
        {
            int start = _at;
            while (_at < _text.Length && char.IsAsciiDigit(_text[_at]))
                _at++;
            return _at - start;
        }

        private void SkipSpace()
        {
            while (_at < _text.Length && _text[_at] is ' ' or '\t' or '\r' or '\n' or '\f')
                _at++;
        }

        private void SkipSeparators()
        {
            SkipSpace();
            if (_at < _text.Length && _text[_at] == ',')
            {
                _at++;
                SkipSpace();
            }
        }
    }

    /// <summary>
    /// Paths as verbs and points, built from path data (SVG 1.1 §8.3: every command, absolute and relative, arcs as cubic
    /// Béziers of at most a quarter turn each) and from the basic shapes (SVG 2 §10), in their user units.
    /// </summary>
    internal sealed class SvgPath
    {
        public readonly List<SvgVerb> Verbs = new List<SvgVerb>();
        public readonly List<float> Points = new List<float>();

        /// <summary>The circle's cubic control distance for a quarter turn: 4/3·tan(π/8).</summary>
        private const float Kappa = 0.5522847498f;

        private float _x, _y, _startX, _startY;

        public void Truncate(int verbs, int points)
        {
            Verbs.RemoveRange(verbs, Verbs.Count - verbs);
            Points.RemoveRange(points, Points.Count - points);
        }

        public void Move(float x, float y)
        {
            Verbs.Add(SvgVerb.Move);
            Points.Add(x);
            Points.Add(y);
            (_x, _y, _startX, _startY) = (x, y, x, y);
        }

        public void Line(float x, float y)
        {
            Verbs.Add(SvgVerb.Line);
            Points.Add(x);
            Points.Add(y);
            (_x, _y) = (x, y);
        }

        private void Quadratic(float cx, float cy, float x, float y)
        {
            Verbs.Add(SvgVerb.Quadratic);
            Points.Add(cx);
            Points.Add(cy);
            Points.Add(x);
            Points.Add(y);
            (_x, _y) = (x, y);
        }

        private void Cubic(float c1x, float c1y, float c2x, float c2y, float x, float y)
        {
            Verbs.Add(SvgVerb.Cubic);
            Points.Add(c1x);
            Points.Add(c1y);
            Points.Add(c2x);
            Points.Add(c2y);
            Points.Add(x);
            Points.Add(y);
            (_x, _y) = (x, y);
        }

        /// <summary>A quadratic curve from the current point, as a glyph's outline gives it.</summary>
        public void QuadraticTo(float cx, float cy, float x, float y) => Quadratic(cx, cy, x, y);

        public void ClosePath() => Close();

        private void Close()
        {
            Verbs.Add(SvgVerb.Close);
            (_x, _y) = (_startX, _startY);
        }

        /// <summary>A rect (SVG 2 §10.2): nothing when a side is not positive; radii auto (NaN) take the other's, clamped to half the sides.</summary>
        public void AddRect(float x, float y, float width, float height, float rx, float ry)
        {
            if (!(width > 0) || !(height > 0))
                return;
            if (float.IsNaN(rx))
                rx = float.IsNaN(ry) ? 0 : ry;
            if (float.IsNaN(ry))
                ry = rx;
            rx = Math.Min(rx, width / 2);
            ry = Math.Min(ry, height / 2);
            if (rx <= 0 || ry <= 0)
            {
                Move(x, y);
                Line(x + width, y);
                Line(x + width, y + height);
                Line(x, y + height);
                Close();
                return;
            }
            float kx = rx * Kappa, ky = ry * Kappa, right = x + width, bottom = y + height;
            Move(x + rx, y);
            Line(right - rx, y);
            Cubic(right - rx + kx, y, right, y + ry - ky, right, y + ry);
            Line(right, bottom - ry);
            Cubic(right, bottom - ry + ky, right - rx + kx, bottom, right - rx, bottom);
            Line(x + rx, bottom);
            Cubic(x + rx - kx, bottom, x, bottom - ry + ky, x, bottom - ry);
            Line(x, y + ry);
            Cubic(x, y + ry - ky, x + rx - kx, y, x + rx, y);
            Close();
        }

        /// <summary>A circle or ellipse from (cx + rx, cy), clockwise on screen (SVG 2 §10.3); nothing when a radius is not positive.</summary>
        public void AddEllipse(float cx, float cy, float rx, float ry)
        {
            if (!(rx > 0) || !(ry > 0))
                return;
            float kx = rx * Kappa, ky = ry * Kappa;
            Move(cx + rx, cy);
            Cubic(cx + rx, cy + ky, cx + kx, cy + ry, cx, cy + ry);
            Cubic(cx - kx, cy + ry, cx - rx, cy + ky, cx - rx, cy);
            Cubic(cx - rx, cy - ky, cx - kx, cy - ry, cx, cy - ry);
            Cubic(cx + kx, cy - ry, cx + rx, cy - ky, cx + rx, cy);
            Close();
        }

        /// <summary>A polyline's or polygon's points; false when they stop at an error (or an odd count), drawn up to it.</summary>
        public bool AddPoints(string points, bool close)
        {
            var numbers = new SvgNumbers(points);
            bool first = true;
            while (numbers.Next(out float x))
            {
                if (!numbers.Next(out float y))
                    break;
                if (first)
                    Move(x, y);
                else
                    Line(x, y);
                first = false;
            }
            if (close && !first)
                Close();
            return numbers.AtEnd;
        }

        /// <summary>Path data (SVG 1.1 §8.3.9); false when it stops at an error, drawn up to it as SVG says.</summary>
        public bool AddPathData(string data)
        {
            var numbers = new SvgNumbers(data);
            char command = '\0';
            bool any = false;
            // A path's first m is relative to the origin, whatever was built before it.
            (_x, _y) = (0, 0);
            // The last control point, for S and T, and whether the segment before had one of that order.
            float controlX = 0, controlY = 0;
            char previous = '\0';
            while (true)
            {
                if (numbers.Letter(out char letter))
                    command = letter;
                else if (numbers.AtEnd)
                    return true;
                else if (command == '\0' || command is 'Z' or 'z')
                    return false;
                // After M, further pairs are lines (a relative m's relative ones).
                else if (command is 'M')
                    command = 'L';
                else if (command is 'm')
                    command = 'l';
                if (!any && command is not ('M' or 'm'))
                    return false;
                bool relative = char.IsAsciiLetterLower(command);
                float ox = relative ? _x : 0, oy = relative ? _y : 0;
                char upper = char.ToUpperInvariant(command);
                float a, b, c, d, e, f;
                switch (upper)
                {
                    case 'Z':
                        Close();
                        break;
                    case 'M':
                        if (!numbers.Next(out a) || !numbers.Next(out b))
                            return false;
                        Move(ox + a, oy + b);
                        any = true;
                        break;
                    case 'L':
                        if (!numbers.Next(out a) || !numbers.Next(out b))
                            return false;
                        Line(ox + a, oy + b);
                        break;
                    case 'H':
                        if (!numbers.Next(out a))
                            return false;
                        Line(ox + a, _y);
                        break;
                    case 'V':
                        if (!numbers.Next(out a))
                            return false;
                        Line(_x, oy + a);
                        break;
                    case 'C':
                        if (!numbers.Next(out a) || !numbers.Next(out b) || !numbers.Next(out c) || !numbers.Next(out d) || !numbers.Next(out e) || !numbers.Next(out f))
                            return false;
                        (controlX, controlY) = (ox + c, oy + d);
                        Cubic(ox + a, oy + b, ox + c, oy + d, ox + e, oy + f);
                        break;
                    case 'S':
                        if (!numbers.Next(out c) || !numbers.Next(out d) || !numbers.Next(out e) || !numbers.Next(out f))
                            return false;
                        (a, b) = previous is 'C' or 'S' ? (2 * _x - controlX, 2 * _y - controlY) : (_x, _y);
                        (controlX, controlY) = (ox + c, oy + d);
                        Cubic(a, b, ox + c, oy + d, ox + e, oy + f);
                        break;
                    case 'Q':
                        if (!numbers.Next(out a) || !numbers.Next(out b) || !numbers.Next(out c) || !numbers.Next(out d))
                            return false;
                        (controlX, controlY) = (ox + a, oy + b);
                        Quadratic(ox + a, oy + b, ox + c, oy + d);
                        break;
                    case 'T':
                        if (!numbers.Next(out c) || !numbers.Next(out d))
                            return false;
                        (controlX, controlY) = previous is 'Q' or 'T' ? (2 * _x - controlX, 2 * _y - controlY) : (_x, _y);
                        Quadratic(controlX, controlY, ox + c, oy + d);
                        break;
                    case 'A':
                        if (!numbers.Next(out a) || !numbers.Next(out b) || !numbers.Next(out c) || !numbers.Flag(out bool large) || !numbers.Flag(out bool sweep)
                            || !numbers.Next(out e) || !numbers.Next(out f))
                            return false;
                        Arc(a, b, c, large, sweep, ox + e, oy + f);
                        break;
                    default:
                        return false;
                }
                previous = upper;
            }
        }

        /// <summary>
        /// An elliptical arc to (x, y) as cubics (SVG 1.1 §F.6.5, F.6.6): a line when a radius is 0, nothing to the same
        /// point, radii scaled up when too small to reach.
        /// </summary>
        private void Arc(float rx, float ry, float degrees, bool large, bool sweep, float x, float y)
        {
            float x0 = _x, y0 = _y;
            if (x0 == x && y0 == y)
                return;
            rx = MathF.Abs(rx);
            ry = MathF.Abs(ry);
            if (rx == 0 || ry == 0)
            {
                Line(x, y);
                return;
            }
            double phi = degrees * Math.PI / 180, cos = Math.Cos(phi), sin = Math.Sin(phi);
            double dx = (x0 - x) / 2.0, dy = (y0 - y) / 2.0;
            double x1 = cos * dx + sin * dy, y1 = -sin * dx + cos * dy;
            double rxs = (double)rx * rx, rys = (double)ry * ry;
            double lambda = x1 * x1 / rxs + y1 * y1 / rys;
            if (lambda > 1)
            {
                double scale = Math.Sqrt(lambda);
                rx = (float)(rx * scale);
                ry = (float)(ry * scale);
                rxs = (double)rx * rx;
                rys = (double)ry * ry;
            }
            double numerator = rxs * rys - rxs * y1 * y1 - rys * x1 * x1, denominator = rxs * y1 * y1 + rys * x1 * x1;
            double root = Math.Sqrt(Math.Max(0, numerator / denominator)) * (large == sweep ? -1 : 1);
            double cx1 = root * rx * y1 / ry, cy1 = -root * ry * x1 / rx;
            double cx = cos * cx1 - sin * cy1 + (x0 + x) / 2.0, cy = sin * cx1 + cos * cy1 + (y0 + y) / 2.0;
            double start = Angle(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry);
            double delta = Angle((x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry);
            if (!sweep && delta > 0)
                delta -= 2 * Math.PI;
            else if (sweep && delta < 0)
                delta += 2 * Math.PI;
            int segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(delta) / (Math.PI / 2) - 1e-9));
            double step = delta / segments, k = 4.0 / 3 * Math.Tan(step / 4);
            for (int i = 0; i < segments; i++)
            {
                double t0 = start + i * step, t1 = t0 + step;
                (double c0, double s0, double c1, double s1) = (Math.Cos(t0), Math.Sin(t0), Math.Cos(t1), Math.Sin(t1));
                (double px, double py) Point(double ux, double uy) => (cx + rx * ux * cos - ry * uy * sin, cy + rx * ux * sin + ry * uy * cos);
                (double ax, double ay) = Point(c0 - k * s0, s0 + k * c0);
                (double bx, double by) = Point(c1 + k * s1, s1 - k * c1);
                (double ex, double ey) = i == segments - 1 ? (x, y) : Point(c1, s1);
                Cubic((float)ax, (float)ay, (float)bx, (float)by, (float)ex, (float)ey);
            }
        }

        private static double Angle(double ux, double uy, double vx, double vy)
        {
            double angle = Math.Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
            return angle;
        }
    }
}
