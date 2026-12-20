using System;
using System.Collections.Generic;
using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>Where a shape's markers go (SVG 2 §11.6): its vertices and their directions, and each marker's transform.</summary>
    internal static class SvgMarkers
    {
        /// <summary>
        /// The path's vertices in order with their angles in degrees: the start along its first segment, the end along its
        /// last, a vertex between along the bisector of the segments in and out (a closing segment counted).
        /// </summary>
        public static List<(float X, float Y, float Angle)> Vertices(SvgVerb[] verbs, float[] p)
        {
            var points = new List<(float X, float Y)>();
            int at = 0;
            float startX = 0, startY = 0;
            foreach (SvgVerb verb in verbs)
            {
                switch (verb)
                {
                    case SvgVerb.Move:
                        (startX, startY) = (p[at], p[at + 1]);
                        points.Add((p[at], p[at + 1]));
                        at += 2;
                        break;
                    case SvgVerb.Line:
                        points.Add((p[at], p[at + 1]));
                        at += 2;
                        break;
                    case SvgVerb.Quadratic:
                        points.Add((p[at + 2], p[at + 3]));
                        at += 4;
                        break;
                    case SvgVerb.Cubic:
                        points.Add((p[at + 4], p[at + 5]));
                        at += 6;
                        break;
                    case SvgVerb.Close:
                        points.Add((startX, startY));
                        break;
                }
            }
            var result = new List<(float, float, float)>(points.Count);
            for (int i = 0; i < points.Count; i++)
            {
                float? into = i > 0 ? Direction(points[i - 1], points[i]) : null, outOf = i < points.Count - 1 ? Direction(points[i], points[i + 1]) : null;
                float angle = (into, outOf) switch
                {
                    (float a, float b) => Bisect(a, b),
                    (float a, null) => a,
                    (null, float b) => b,
                    _ => 0,
                };
                result.Add((points[i].X, points[i].Y, angle));
            }
            return result;

            static float Direction((float X, float Y) a, (float X, float Y) b) => MathF.Atan2(b.Y - a.Y, b.X - a.X) * 180 / MathF.PI;

            static float Bisect(float a, float b)
            {
                float d = b - a;
                if (d > 180)
                    d -= 360;
                else if (d < -180)
                    d += 360;
                return a + d / 2;
            }
        }

        /// <summary>
        /// A marker's transform at a vertex, from its content's units to the shape's, and its viewport in its content's units
        /// when it clips to it (overflow not visible, its default); null when its size is not positive.
        /// </summary>
        public static (Affine Transform, (float X, float Y, float Width, float Height)? Viewport)? Placement(SvgScene scene, Element marker, float x, float y, float angle, bool start, float strokeWidth)
        {
            AtomTable atoms = marker.Document.Atoms;
            string A(string name) => SvgGradient.Attribute(marker, atoms, name);
            float width = A("markerWidth") is string w ? SvgParser.Length(w, 100, out _) : 3, height = A("markerHeight") is string h ? SvgParser.Length(h, 100, out _) : 3;
            if (!(width > 0) || !(height > 0))
                return null;
            string orient = A("orient")?.Trim();
            float rotation = orient switch
            {
                "auto" => angle,
                "auto-start-reverse" => start ? angle + 180 : angle,
                _ => float.TryParse(orient?.TrimEnd('d', 'e', 'g'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float degrees) ? degrees : 0,
            };
            float scale = A("markerUnits") == "userSpaceOnUse" ? 1 : strokeWidth;
            Affine viewBox = Affine.Identity;
            if (SvgParser.ViewBox(A("viewBox")) is var (bx, by, bw, bh))
            {
                float sx = width / bw, sy = height / bh, tx = 0, ty = 0;
                SvgAspect aspect = SvgParser.AspectRatio(A("preserveAspectRatio"));
                if (!aspect.None)
                {
                    sx = sy = aspect.Slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
                    tx = (width - bw * sx) * aspect.AlignX / 2;
                    ty = (height - bh * sy) * aspect.AlignY / 2;
                }
                viewBox = new Affine(sx, 0, 0, sy, tx - bx * sx, ty - by * sy);
            }
            float refX = A("refX") is string rx ? SvgParser.Length(rx, 100, out _) : 0, refY = A("refY") is string ry ? SvgParser.Length(ry, 100, out _) : 0;
            (float px, float py) = viewBox.Apply(refX, refY);
            Affine transform = Affine.Translation(x, y).Then(Affine.Rotation(rotation)).Then(Affine.Scaling(scale, scale))
                .Then(Affine.Translation(-px, -py)).Then(viewBox);
            bool clips = A("overflow") is not ("visible" or "auto");     // Chromium's sheet makes a marker's overflow hidden
            float det = viewBox.A * viewBox.D - viewBox.B * viewBox.C;
            if (!clips || det == 0)
                return (transform, null);
            Affine back = viewBox.Inverse();
            (float x0, float y0) = back.Apply(0, 0);
            (float x1, float y1) = back.Apply(width, height);
            return (transform, (MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Abs(x1 - x0), MathF.Abs(y1 - y0)));
        }
    }
}
