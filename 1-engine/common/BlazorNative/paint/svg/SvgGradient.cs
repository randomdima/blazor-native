using System;
using System.Collections.Generic;
using System.Globalization;
using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>
    /// A <c>linearGradient</c> or <c>radialGradient</c> as a fill or stroke's paint server (SVG 2 §14.2), resolved from its
    /// element: its attributes and stops, each taken from the gradients its <c>href</c> chain names where its own element
    /// has none; colours interpolated unpremultiplied in sRGB and kept as a table of premultiplied colours.
    /// </summary>
    /// <remarks>
    /// A stop's colour and opacity are read from its attributes and its style attribute (they become CSS properties with
    /// the stroke and text ones). A radial gradient's focal radius (<c>fr</c>) is taken as 0.
    /// </remarks>
    internal sealed class SvgGradient : SvgPaintServer
    {
        private const int Steps = 256;

        public bool Radial, UserSpace;
        public Affine Transform = Affine.Identity;
        public float X1, Y1, X2 = 1, Y2, Cx = 0.5f, Cy = 0.5f, R = 0.5f, Fx = float.NaN, Fy = float.NaN;
        /// <summary>pad 0, reflect 1, repeat 2.</summary>
        public byte Spread;
        /// <summary>Premultiplied RGBA at <see cref="Steps"/> places from 0 to 1, as 4 floats each.</summary>
        public float[] Table;
        /// <summary>With a single stop, or none: the paint is that colour, or nothing (SVG 2 §14.2.4).</summary>
        public int StopCount;

        public override bool Paints => StopCount > 0;

        /// <summary>The gradient <paramref name="element"/> is; null for any other element.</summary>
        public static new SvgGradient Resolve(Element element)
        {
            AtomTable atoms = element.Document.Atoms;
            string tag = atoms.Name(element.Tag).ToLowerInvariant();        // the strict parser keeps names lower case
            if (tag is not ("lineargradient" or "radialgradient"))
                return null;
            var g = new SvgGradient { Radial = tag == "radialgradient" };
            var chain = new List<Element>();
            for (Element e = element; e != null && chain.Count < 16 && !chain.Contains(e); e = Linked(e))
                chain.Add(e);
            string Attr(string name)
            {
                foreach (Element e in chain)
                {
                    if (Attribute(e, e.Document.Atoms, name) is string v)
                        return v;
                }
                return null;
            }
            g.UserSpace = Attr("gradientUnits") == "userSpaceOnUse";
            if (Attr("gradientTransform") is string list && SvgParser.Transform(list) is Affine t)
                g.Transform = t;
            g.Spread = Attr("spreadMethod") switch { "reflect" => 1, "repeat" => 2, _ => 0 };
            float L(string name, float fallback) => Attr(name) is string v ? Coordinate(v, g.UserSpace) : fallback;
            if (g.Radial)
            {
                (g.Cx, g.Cy, g.R) = (L("cx", 0.5f), L("cy", 0.5f), L("r", 0.5f));
                (g.Fx, g.Fy) = (L("fx", g.Cx), L("fy", g.Cy));
            }
            else
                (g.X1, g.Y1, g.X2, g.Y2) = (L("x1", 0), L("y1", 0), L("x2", 1), L("y2", 0));
            foreach (Element e in chain)
            {
                if (HasStops(e))
                {
                    g.Stops(e);
                    break;
                }
            }
            return g;
        }

        private static Element Linked(Element gradient)
        {
            AtomTable atoms = gradient.Document.Atoms;
            string href = Attribute(gradient, atoms, "href") ?? Attribute(gradient, atoms, "xlink:href");
            return href is { Length: > 1 } && href[0] == '#' ? gradient.Document.GetElementById(href[1..]) is { Namespace: ElementNamespace.Svg } e
                && atoms.Name(e.Tag).ToLowerInvariant() is "lineargradient" or "radialgradient" ? e : null : null;
        }

        private static bool HasStops(Element e)
        {
            for (Element c = e.FirstElementChild; c != null; c = c.NextElementSibling)
            {
                if (c.Document.Atoms.Name(c.Tag) == "stop")
                    return true;
            }
            return false;
        }

        /// <summary>A length in user units for userSpaceOnUse, a fraction of the box (a number or a percentage) for objectBoundingBox.</summary>
        internal static float Coordinate(string value, bool userSpace)
        {
            value = value.Trim();
            if (!userSpace)
            {
                bool percent = value.EndsWith('%');
                return float.TryParse(percent ? value[..^1] : value, NumberStyles.Float, CultureInfo.InvariantCulture, out float n) ? percent ? n / 100 : n : 0;
            }
            return SvgParser.Length(value, 100, out _);
        }

        private void Stops(Element gradient)
        {
            var stops = new List<(float Offset, float R, float G, float B, float A)>();
            float last = 0;
            for (Element c = gradient.FirstElementChild; c != null; c = c.NextElementSibling)
            {
                AtomTable atoms = c.Document.Atoms;
                if (atoms.Name(c.Tag) != "stop")
                    continue;
                string offsetText = Attribute(c, atoms, "offset")?.Trim() ?? "0";
                bool percent = offsetText.EndsWith('%');
                float offset = float.TryParse(percent ? offsetText[..^1] : offsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out float o) ? percent ? o / 100 : o : 0;
                offset = Math.Clamp(offset, 0, 1);
                last = offset = Math.Max(offset, last);             // offsets never go back (SVG 2 §14.2.3)
                string color = Attribute(c, atoms, "stop-color"), opacity = Attribute(c, atoms, "stop-opacity");
                if (Attribute(c, atoms, "style") is string style)
                {
                    foreach (string declaration in style.Split(';'))
                    {
                        int colon = declaration.IndexOf(':');
                        if (colon <= 0)
                            continue;
                        string name = declaration[..colon].Trim(), value = declaration[(colon + 1)..].Trim();
                        if (name == "stop-color")
                            color = value;
                        else if (name == "stop-opacity")
                            opacity = value;
                    }
                }
                uint rgba = color != null && SvgParser.Color(color) is uint parsed ? parsed : 0x000000FF;
                if (color is "currentColor" or "currentcolor" && c.Style is { } cs)
                    rgba = cs.Color.Rgba;
                float a = (rgba & 0xFF) / 255f * (opacity != null && float.TryParse(opacity.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out float op)
                    ? Math.Clamp(opacity.EndsWith('%') ? op / 100 : op, 0, 1) : 1);
                stops.Add((offset, rgba >> 24, rgba >> 16 & 0xFF, rgba >> 8 & 0xFF, a));
            }
            StopCount = stops.Count;
            if (stops.Count == 0)
                return;
            Table = new float[Steps * 4];
            for (int i = 0; i < Steps; i++)
            {
                float t = i / (float)(Steps - 1);
                int k = 0;
                while (k < stops.Count - 1 && stops[k + 1].Offset < t)
                    k++;
                var s0 = stops[k];
                var s1 = k + 1 < stops.Count ? stops[k + 1] : s0;
                float f = t <= s0.Offset ? 0 : s1.Offset > s0.Offset ? Math.Clamp((t - s0.Offset) / (s1.Offset - s0.Offset), 0, 1) : 1;
                float a = s0.A + (s1.A - s0.A) * f;
                Table[i * 4] = (s0.R + (s1.R - s0.R) * f) * a;
                Table[i * 4 + 1] = (s0.G + (s1.G - s0.G) * f) * a;
                Table[i * 4 + 2] = (s0.B + (s1.B - s0.B) * f) * a;
                Table[i * 4 + 3] = 255 * a;
            }
        }

        /// <summary>
        /// From device px to the gradient's own space: the inverse of <paramref name="device"/> (the shape's user space to
        /// device px), the bounding box's (for objectBoundingBox) and the gradient's transform. Null when the box is empty, so
        /// the paint is none.
        /// </summary>
        public Affine? DeviceToGradient(Affine device, float boxX, float boxY, float boxWidth, float boxHeight)
        {
            Affine m = device;
            if (!UserSpace)
            {
                if (!(boxWidth > 0) || !(boxHeight > 0))
                    return null;
                m = m.Then(new Affine(boxWidth, 0, 0, boxHeight, boxX, boxY));
            }
            m = m.Then(Transform);
            float det = m.A * m.D - m.B * m.C;
            return det == 0 || !float.IsFinite(det) ? null : m.Inverse();
        }

        /// <summary>The gradient's parameter at a point of its own space, its spread applied: 0 to 1.</summary>
        public float At(float x, float y)
        {
            float t;
            if (!Radial)
            {
                float dx = X2 - X1, dy = Y2 - Y1, length = dx * dx + dy * dy;
                t = length > 0 ? ((x - X1) * dx + (y - Y1) * dy) / length : 0;
            }
            else
            {
                float fx = float.IsNaN(Fx) ? Cx : Fx, fy = float.IsNaN(Fy) ? Cy : Fy;
                float ddx = Cx - fx, ddy = Cy - fy;
                float distance = MathF.Sqrt(ddx * ddx + ddy * ddy);
                if (distance > R * 0.99f && distance > 0)
                {
                    // A focal point outside the circle is moved onto it (SVG 1.1 §13.2.3).
                    float k = R * 0.99f / distance;
                    (fx, fy) = (Cx - ddx * k, Cy - ddy * k);
                    (ddx, ddy) = (Cx - fx, Cy - fy);
                }
                float qx = x - fx, qy = y - fy;
                float a = ddx * ddx + ddy * ddy - R * R, qd = qx * ddx + qy * ddy, qq = qx * qx + qy * qy;
                if (MathF.Abs(a) < 1e-12f)
                    t = qd != 0 ? qq / (2 * qd) : 0;
                else
                {
                    float discriminant = qd * qd - a * qq;
                    t = discriminant >= 0 ? (qd - MathF.Sqrt(discriminant)) / a : 0;
                }
            }
            return Spread switch
            {
                1 => Reflect(t),
                2 => t - MathF.Floor(t),
                _ => Math.Clamp(t, 0, 1),
            };

            static float Reflect(float t)
            {
                float m = t - 2 * MathF.Floor(t / 2);
                return m > 1 ? 2 - m : m;
            }
        }

        internal static string Attribute(Element element, AtomTable atoms, string name)
        {
            int atom = atoms.Find(name);
            if (atom == AtomTable.None && name != name.ToLowerInvariant())
                atom = atoms.Find(name.ToLowerInvariant());
            return atom == AtomTable.None ? null : element.GetAttribute(atom);
        }

        /// <summary>A gradient's colours painted source-over where a path covers, each pixel's from its place in the gradient.</summary>
        internal sealed class Sink : ICoverageSink
        {
            public byte[] Canvas;
            public int Width;
            public float Alpha;
            public SvgGradient Gradient;
            public Affine ToGradient;

            public void Row(int y, int x0, ReadOnlySpan<float> coverage)
            {
                int line = y * Width * 4;
                float[] table = Gradient.Table;
                for (int i = 0; i < coverage.Length; i++)
                {
                    (float gx, float gy) = ToGradient.Apply(x0 + i + 0.5f, y + 0.5f);
                    int step = (int)(Gradient.At(gx, gy) * (Steps - 1) + 0.5f) * 4;
                    float c = Alpha * coverage[i];
                    float a = table[step + 3] / 255 * c, keep = 1 - a;
                    int at = line + (x0 + i) * 4;
                    Canvas[at] = (byte)(table[step] * c + Canvas[at] * keep + 0.5f);
                    Canvas[at + 1] = (byte)(table[step + 1] * c + Canvas[at + 1] * keep + 0.5f);
                    Canvas[at + 2] = (byte)(table[step + 2] * c + Canvas[at + 2] * keep + 0.5f);
                    Canvas[at + 3] = (byte)(255 * a + Canvas[at + 3] * keep + 0.5f);
                }
            }
        }
    }
}
