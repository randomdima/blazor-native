using System;
using System.Collections.Generic;
using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>
    /// A <c>clipPath</c> as an element's clip (CSS Masking 1 §6): the union of its children's shapes, each through its own
    /// transform, under the clip path's transform and, for <c>clipPathUnits="objectBoundingBox"</c>, the clipped element's
    /// box; a child <c>use</c> takes its referenced shape. Each shape's <c>clip-rule</c> is read from its attributes.
    /// </summary>
    /// <remarks>Only shapes and uses of shapes clip; text in a clip path, and a clip path's own clip-path, are left out.</remarks>
    internal sealed class SvgClip
    {
        public readonly List<(SvgVerb[] Verbs, float[] Points, Affine Local, bool EvenOdd)> Shapes = new();
        public Affine Transform = Affine.Identity;
        public bool BoundingBox;

        /// <summary>The clip a <c>clip-path</c> value names (<c>url(#id)</c>, quoted or not), resolved; null for none or a reference to anything else.</summary>
        public static SvgClip Resolve(Element element, string value, Func<Element, (SvgVerb[] Verbs, float[] Points)> shapeOf)
        {
            if (value == null || element.Document is not { } document)
                return null;
            int hash = value.IndexOf('#'), close = value.IndexOf(')');
            if (!value.TrimStart().StartsWith("url(", StringComparison.OrdinalIgnoreCase) || hash < 0 || close < hash)
                return null;
            string id = value[(hash + 1)..close].Trim().TrimEnd('"', '\'');
            if (document.GetElementById(id) is not { Namespace: ElementNamespace.Svg } clip || clip.Document.Atoms.Name(clip.Tag).ToLowerInvariant() != "clippath")
                return null;
            AtomTable atoms = clip.Document.Atoms;
            var result = new SvgClip { BoundingBox = SvgGradient.Attribute(clip, atoms, "clipPathUnits") == "objectBoundingBox" };
            if (SvgGradient.Attribute(clip, atoms, "transform") is string list && SvgParser.Transform(list) is Affine t)
                result.Transform = t;
            for (Element child = clip.FirstElementChild; child != null; child = child.NextElementSibling)
            {
                if (child.Namespace != ElementNamespace.Svg || SvgScene.IsNotRendered(child.Style))
                    continue;
                Affine local = SvgGradient.Attribute(child, atoms, "transform") is string own && SvgParser.Transform(own) is Affine o ? o : Affine.Identity;
                Element shape = child;
                if (atoms.Name(child.Tag) == "use" && SvgScene.Referenced(child) is { } target)
                {
                    float x = SvgParser.Length(SvgGradient.Attribute(child, atoms, "x"), 100, out _), y = SvgParser.Length(SvgGradient.Attribute(child, atoms, "y"), 100, out _);
                    local = local.Then(Affine.Translation(x, y));
                    if (SvgGradient.Attribute(target, atoms, "transform") is string tl && SvgParser.Transform(tl) is Affine to)
                        local = local.Then(to);
                    shape = target;
                }
                (SvgVerb[] verbs, float[] points) = shapeOf(shape);
                if (verbs.Length == 0)
                    continue;
                string rule = SvgGradient.Attribute(child, atoms, "clip-rule") ?? SvgGradient.Attribute(clip, atoms, "clip-rule");
                result.Shapes.Add((verbs, points, local, rule == "evenodd"));
            }
            return result;
        }

        /// <summary>
        /// A nested svg's or symbol's viewport as its clip: the rectangle at <paramref name="x"/>, <paramref name="y"/> in
        /// its parent's user space, which its own transform <paramref name="local"/> (the viewBox's) is undone to reach.
        /// </summary>
        /// <remarks><paramref name="node"/> is the element's whole transform, a use's translation included, which the rectangle also moves by.</remarks>
        public static SvgClip Viewport(float x, float y, float width, float height, Affine viewport, Affine node)
        {
            var path = new SvgPath();
            path.AddRect(x, y, width, height, 0, 0);
            var clip = new SvgClip();
            float det = node.A * node.D - node.B * node.C;
            // From the element's space back to its parent's (undoing all of node), then forward by what node adds before the viewport.
            Affine local = det != 0 ? node.Inverse() : Affine.Identity;
            float dv = viewport.A * viewport.D - viewport.B * viewport.C;
            Affine before = dv != 0 ? node.Then(viewport.Inverse()) : Affine.Identity;
            clip.Shapes.Add((path.Verbs.ToArray(), path.Points.ToArray(), local.Then(before), false));
            return clip;
        }

        /// <summary>From the clip's shapes' space to device px: the clipped element's device transform, its box for objectBoundingBox, the clip's transform.</summary>
        public Affine ToDevice(Affine device, float boxX, float boxY, float boxWidth, float boxHeight)
        {
            Affine m = device;
            if (BoundingBox)
                m = m.Then(new Affine(boxWidth, 0, 0, boxHeight, boxX, boxY));
            return m.Then(Transform);
        }

        /// <summary>Coverage of the clip, a pixel at a time, into a mask: the union of its shapes' coverages.</summary>
        internal sealed class Sink : ICoverageSink
        {
            public float[] Mask;
            public int Width;

            public void Row(int y, int x0, ReadOnlySpan<float> coverage)
            {
                int line = y * Width + x0;
                for (int i = 0; i < coverage.Length; i++)
                {
                    float m = Mask[line + i];
                    Mask[line + i] = m + coverage[i] - m * coverage[i];
                }
            }
        }
    }
}
