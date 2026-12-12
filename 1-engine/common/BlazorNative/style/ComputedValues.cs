using System;
using System.Globalization;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>
    /// Computed values as CSSOM serializes them (Browser-Requirements.md WR27, CSSOM §9 <c>getComputedStyle</c>): a longhand
    /// of <see cref="Element.Style"/> as text, lengths in CSS px (the style holds device px), colours as <c>rgb()</c> or
    /// <c>rgba()</c>, keywords by name. Not yet: the used values of the layout-dependent properties (<c>width</c> of an
    /// <c>auto</c> box is <c>auto</c>, not its px), and shorthands.
    /// </summary>
    public static class ComputedValues
    {
        /// <summary>The value of <paramref name="property"/> for <paramref name="element"/>; empty for a name the engine does not know, a shorthand, or an element not styled yet.</summary>
        public static string Get(Element element, string property, float deviceScale)
        {
            int index = CssProperties.FindLonghand(property);
            if (index < 0 || element.Style is not { } style)
                return string.Empty;
            return Serialize(style[(CssProperty)index], element.Document.Atoms, deviceScale);
        }

        /// <summary>The longhands the engine knows, in its order: what a computed style declaration lists.</summary>
        public static string[] Names()
        {
            var names = new string[CssProperties.Count];
            for (int i = 0; i < names.Length; i++)
                names[i] = CssProperties.Name((CssProperty)i);
            return names;
        }

        public static string Serialize(CssValue value, AtomTable atoms, float deviceScale)
        {
            switch (value.Kind)
            {
                case CssValueKind.Keyword:
                    return atoms.Name(value.Keyword);
                case CssValueKind.Length:
                    return Number(value.Unit == CssUnit.Px ? value.Number / deviceScale : value.Number) + (value.Unit == CssUnit.Px ? "px" : value.Unit.ToString().ToLowerInvariant());
                case CssValueKind.Percentage:
                    return Number(value.Number) + "%";
                case CssValueKind.Number:
                    return Number(value.Number);
                case CssValueKind.Time:
                    return Number(value.Number) + "s";
                case CssValueKind.Color:
                    uint rgba = value.Rgba;
                    uint r = rgba >> 24, g = rgba >> 16 & 0xFF, b = rgba >> 8 & 0xFF, a = rgba & 0xFF;
                    return a == 255
                        ? string.Create(CultureInfo.InvariantCulture, $"rgb({r}, {g}, {b})")
                        : string.Create(CultureInfo.InvariantCulture, $"rgba({r}, {g}, {b}, {Number(MathF.Round(a / 255f, 3))})");
                case CssValueKind.FontFamilies when value.Data is FontFamily[] families:
                    var text = new StringBuilder();
                    foreach (FontFamily family in families)
                    {
                        if (text.Length > 0)
                            text.Append(", ");
                        text.Append(family.Generic != AtomTable.None ? atoms.Name(family.Generic) : family.Name.Contains(' ') ? "\"" + family.Name + "\"" : family.Name);
                    }
                    return text.ToString();
                case CssValueKind.None or CssValueKind.Initial or CssValueKind.Inherit or CssValueKind.Unset:
                    return string.Empty;
                default:
                    return value.Data?.ToString() ?? string.Empty;
            }
        }

        private static string Number(double n) => Math.Round(n, 4).ToString("0.####", CultureInfo.InvariantCulture);
    }
}
