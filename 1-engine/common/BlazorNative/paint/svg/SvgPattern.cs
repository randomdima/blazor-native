using System.Collections.Generic;
using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>What a <c>url()</c> fill or stroke names (SVG 2 §14): a gradient or a pattern.</summary>
    internal abstract class SvgPaintServer
    {
        /// <summary>False when the server paints nothing at all: a gradient without stops, a pattern tile of no area.</summary>
        public abstract bool Paints { get; }

        /// <summary>The server <paramref name="element"/> is; null for an element that is none.</summary>
        public static SvgPaintServer Resolve(Element element)
            => (SvgPaintServer)SvgGradient.Resolve(element) ?? SvgPattern.Resolve(element);
    }

    /// <summary>
    /// A <c>pattern</c> as a paint server (SVG 2 §14.3): its tile's rectangle, transform and viewBox, each taken from the
    /// patterns its <c>href</c> chain names where its own element has none, and its content from the first of the chain
    /// with children.
    /// </summary>
    /// <remarks>Percentages of a userSpaceOnUse tile are taken against 100 px, as a gradient's are.</remarks>
    internal sealed class SvgPattern : SvgPaintServer
    {
        public bool UserSpaceTile, BoxContent;
        public Affine Transform = Affine.Identity;
        public float X, Y, Width, Height;
        public (float X, float Y, float Width, float Height)? ViewBox;
        public SvgAspect Aspect = SvgAspect.Default;
        /// <summary>The element whose children are the tile's content; null when the chain has none.</summary>
        public Element Content;

        public override bool Paints => Width > 0 && Height > 0;

        public static new SvgPattern Resolve(Element element)
        {
            if (!IsPattern(element))
                return null;
            var chain = new List<Element>();
            for (Element e = element; e != null && chain.Count < 16 && !chain.Contains(e); e = Linked(e))
                chain.Add(e);
            string Attr(string name)
            {
                foreach (Element e in chain)
                {
                    if (SvgGradient.Attribute(e, e.Document.Atoms, name) is string v)
                        return v;
                }
                return null;
            }
            var p = new SvgPattern
            {
                UserSpaceTile = Attr("patternUnits") == "userSpaceOnUse",
                BoxContent = Attr("patternContentUnits") == "objectBoundingBox",
                ViewBox = SvgParser.ViewBox(Attr("viewBox")),
                Aspect = SvgParser.AspectRatio(Attr("preserveAspectRatio")),
            };
            if (Attr("patternTransform") is string list && SvgParser.Transform(list) is Affine t)
                p.Transform = t;
            float L(string name) => Attr(name) is string v ? SvgGradient.Coordinate(v, p.UserSpaceTile) : 0;
            (p.X, p.Y, p.Width, p.Height) = (L("x"), L("y"), L("width"), L("height"));
            foreach (Element e in chain)
            {
                if (e.FirstElementChild != null)
                {
                    p.Content = e;
                    break;
                }
            }
            return p;
        }

        /// <summary>The tile's rectangle in the painted element's user space: in its box's units unless userSpaceOnUse.</summary>
        public (float X, float Y, float Width, float Height) Tile(float boxX, float boxY, float boxWidth, float boxHeight)
            => UserSpaceTile ? (X, Y, Width, Height) : (boxX + X * boxWidth, boxY + Y * boxHeight, Width * boxWidth, Height * boxHeight);

        /// <summary>From the tile's space (its origin at the tile's corner) to its content's: the viewBox fitted, else the box's units.</summary>
        public Affine ContentTransform(float tileWidth, float tileHeight, float boxWidth, float boxHeight)
        {
            if (ViewBox is var (bx, by, bw, bh) && bw > 0 && bh > 0)
            {
                float sx = tileWidth / bw, sy = tileHeight / bh, tx = 0, ty = 0;
                if (!Aspect.None)
                {
                    sx = sy = Aspect.Slice ? System.Math.Max(sx, sy) : System.Math.Min(sx, sy);
                    tx = (tileWidth - bw * sx) * Aspect.AlignX / 2;
                    ty = (tileHeight - bh * sy) * Aspect.AlignY / 2;
                }
                return new Affine(sx, 0, 0, sy, tx - bx * sx, ty - by * sy);
            }
            return BoxContent ? new Affine(boxWidth, 0, 0, boxHeight, 0, 0) : Affine.Identity;
        }

        private static bool IsPattern(Element element)
            => element.Namespace == ElementNamespace.Svg && element.Document.Atoms.Name(element.Tag).ToLowerInvariant() == "pattern";

        private static Element Linked(Element pattern)
        {
            AtomTable atoms = pattern.Document.Atoms;
            string href = SvgGradient.Attribute(pattern, atoms, "href") ?? SvgGradient.Attribute(pattern, atoms, "xlink:href");
            return href is { Length: > 1 } && href[0] == '#' && pattern.Document.GetElementById(href[1..]) is { } e && IsPattern(e) ? e : null;
        }
    }
}
