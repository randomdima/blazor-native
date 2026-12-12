using System.Collections.Frozen;
using System.Linq;

namespace BlazorNative.Html
{
    /// <summary>
    /// The case fix-ups of SVG and MathML names (WHATWG HTML §13.2.6.1, §13.2.6.5): the tokenizer lower-cases every name,
    /// and these restore SVG's mixed case and MathML's <c>definitionURL</c>. Namespaced attributes (<c>xlink:href</c>,
    /// <c>xml:lang</c>, <c>xmlns:xlink</c>) keep their qualified name as the attribute's atom; <see cref="NamespacedAttribute"/>
    /// says what namespace that stands for.
    /// </summary>
    internal static class ForeignNames
    {
        private static readonly FrozenDictionary<string, string> SvgAttributes = Pairs(
            "attributeName", "attributeType", "baseFrequency", "baseProfile", "calcMode", "clipPathUnits", "diffuseConstant", "edgeMode",
            "filterUnits", "glyphRef", "gradientTransform", "gradientUnits", "kernelMatrix", "kernelUnitLength", "keyPoints", "keySplines",
            "keyTimes", "lengthAdjust", "limitingConeAngle", "markerHeight", "markerUnits", "markerWidth", "maskContentUnits", "maskUnits",
            "numOctaves", "pathLength", "patternContentUnits", "patternTransform", "patternUnits", "pointsAtX", "pointsAtY", "pointsAtZ",
            "preserveAlpha", "preserveAspectRatio", "primitiveUnits", "refX", "refY", "repeatCount", "repeatDur", "requiredExtensions",
            "requiredFeatures", "specularConstant", "specularExponent", "spreadMethod", "startOffset", "stdDeviation", "stitchTiles",
            "surfaceScale", "systemLanguage", "tableValues", "targetX", "targetY", "textLength", "viewBox", "viewTarget", "xChannelSelector",
            "yChannelSelector", "zoomAndPan");

        private static readonly FrozenDictionary<string, string> SvgTags = Pairs(
            "altGlyph", "altGlyphDef", "altGlyphItem", "animateColor", "animateMotion", "animateTransform", "clipPath", "feBlend",
            "feColorMatrix", "feComponentTransfer", "feComposite", "feConvolveMatrix", "feDiffuseLighting", "feDisplacementMap",
            "feDistantLight", "feDropShadow", "feFlood", "feFuncA", "feFuncB", "feFuncG", "feFuncR", "feGaussianBlur", "feImage", "feMerge",
            "feMergeNode", "feMorphology", "feOffset", "fePointLight", "feSpecularLighting", "feSpotLight", "feTile", "feTurbulence",
            "foreignObject", "glyphRef", "linearGradient", "radialGradient", "textPath");

        private static FrozenDictionary<string, string> Pairs(params string[] names)
            => names.ToFrozenDictionary(name => name.ToLowerInvariant(), name => name);

        public static int AdjustSvgTagName(int tag, AtomTable atoms)
            => SvgTags.TryGetValue(atoms.Name(tag), out string adjusted) ? atoms.Intern(adjusted) : tag;

        public static void AdjustSvgAttributes(HtmlToken token, AtomTable atoms)
        {
            for (int i = 0; i < token.AttributeCount; i++)
            {
                if (SvgAttributes.TryGetValue(atoms.Name(token.AttributeNames[i]), out string adjusted))
                    token.AttributeNames[i] = atoms.Intern(adjusted);
            }
        }

        public static void AdjustMathMLAttributes(HtmlToken token, AtomTable atoms)
        {
            for (int i = 0; i < token.AttributeCount; i++)
            {
                if (atoms.Name(token.AttributeNames[i]) == "definitionurl")
                    token.AttributeNames[i] = atoms.Intern("definitionURL");
            }
        }

        /// <summary>
        /// The namespace and local name a foreign element's attribute named <paramref name="qualifiedName"/> stands for when
        /// it is one of the adjusted foreign attributes (§13.2.6.1); null for any other.
        /// </summary>
        public static (string Prefix, string LocalName)? NamespacedAttribute(string qualifiedName) => qualifiedName switch
        {
            "xlink:actuate" or "xlink:arcrole" or "xlink:href" or "xlink:role" or "xlink:show" or "xlink:title" or "xlink:type" => ("xlink", qualifiedName[6..]),
            "xml:lang" or "xml:space" => ("xml", qualifiedName[4..]),
            "xmlns" => ("xmlns", "xmlns"),
            "xmlns:xlink" => ("xmlns", "xlink"),
            _ => null,
        };
    }
}
