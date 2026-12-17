using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BlazorNative.Css;

namespace BlazorNative.Canvas
{
    /// <summary><c>globalCompositeOperation</c>'s values (Compositing and Blending 1 §9.1.4 and §10).</summary>
    public enum CanvasComposite : byte
    {
        SourceOver, SourceIn, SourceOut, SourceAtop, DestinationOver, DestinationIn, DestinationOut, DestinationAtop,
        Lighter, Copy, Xor,
        Multiply, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn, HardLight, SoftLight, Difference, Exclusion,
        Hue, Saturation, Color, Luminosity,
    }

    public enum CanvasLineCap : byte { Butt, Round, Square }

    public enum CanvasLineJoin : byte { Miter, Round, Bevel }

    public enum CanvasTextAlign : byte { Start, End, Left, Right, Center }

    public enum CanvasTextBaseline : byte { Alphabetic, Top, Hanging, Middle, Ideographic, Bottom }

    /// <summary>The canvas's values as script spells them: keywords both ways, and colours parsed and serialized.</summary>
    public static class CanvasNames
    {
        private static readonly string[] Composites =
        [
            "source-over", "source-in", "source-out", "source-atop", "destination-over", "destination-in", "destination-out", "destination-atop",
            "lighter", "copy", "xor",
            "multiply", "screen", "overlay", "darken", "lighten", "color-dodge", "color-burn", "hard-light", "soft-light", "difference", "exclusion",
            "hue", "saturation", "color", "luminosity",
        ];

        public static string Name(CanvasComposite composite) => Composites[(int)composite];

        /// <summary>The operator named <paramref name="name"/> exactly (case-sensitive, as the standard says); false for any other, which script ignores.</summary>
        public static bool TryParse(string name, out CanvasComposite composite)
        {
            int index = Array.IndexOf(Composites, name);
            composite = (CanvasComposite)Math.Max(index, 0);
            return index >= 0;
        }

        private static readonly Dictionary<string, uint?> Colors = new Dictionary<string, uint?>(StringComparer.Ordinal);
        private static readonly AtomTable ColorAtoms = new AtomTable();

        /// <summary>
        /// A CSS colour (CSS Color 4, as the engine parses <c>color</c>) as straight 0xRRGGBBAA; <c>currentcolor</c> is
        /// black, a canvas's colour outside a styled element. False for text that is not a colour, which script ignores.
        /// </summary>
        public static bool TryParseColor(string text, out uint rgba)
        {
            rgba = 0;
            if (text == null)
                return false;
            uint? parsed;
            lock (Colors)
            {
                if (!Colors.TryGetValue(text, out parsed))
                {
                    parsed = ParseColor(text);
                    if (Colors.Count > 1024)
                        Colors.Clear();
                    Colors[text] = parsed;
                }
            }
            rgba = parsed ?? 0;
            return parsed != null;
        }

        private static uint? ParseColor(string text)
        {
            if (text.Contains(';') || text.Contains('!'))
                return null;
            // light-dark() takes the light colour: the context does not know its element's colour scheme (Tech-Debt E41).
            CssDeclaration[] declarations = CssStyleSheet.ParseForElement("color:" + text, "canvas", ColorAtoms, dark: false);
            if (declarations.Length != 1)
                return null;
            CssValue value = declarations[0].Value;
            return value.Kind == CssValueKind.Color ? value.Rgba : value.IsKeyword(CssKeywords.Currentcolor) ? 0x000000FF : null;
        }

        /// <summary>A colour as the canvas serializes it (HTML §4.12.5.1.10): <c>#rrggbb</c> when opaque, else <c>rgba(r, g, b, a)</c>.</summary>
        public static string Serialize(uint rgba)
        {
            uint alpha = rgba & 0xFF;
            if (alpha == 255)
                return $"#{rgba >> 8:x6}";
            return string.Create(CultureInfo.InvariantCulture, $"rgba({rgba >> 24}, {rgba >> 16 & 0xFF}, {rgba >> 8 & 0xFF}, {Alpha(alpha)})");
        }

        /// <summary>An 8-bit alpha as CSS serializes it: the fewest decimals (two, else three) that give the same byte back.</summary>
        private static string Alpha(uint alpha)
        {
            if (alpha == 0)
                return "0";
            double two = Math.Round(alpha / 255.0, 2);
            double value = (uint)Math.Round(two * 255) == alpha ? two : Math.Round(alpha / 255.0, 3);
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// A canvas's font (HTML §4.12.5.1.5): the CSS <c>font</c> shorthand parsed by the engine, sized in px; relative sizes
    /// against the default 10 px, as for a canvas outside a styled element.
    /// </summary>
    public sealed class CanvasFont
    {
        public static readonly CanvasFont Default = new CanvasFont([new FontFamily("sans-serif", CssKeywords.SansSerif)], 400, false, 10);

        private static readonly AtomTable Atoms = new AtomTable();
        private static readonly Dictionary<string, CanvasFont> Parsed = new Dictionary<string, CanvasFont>(StringComparer.Ordinal);

        private CanvasFont(FontFamily[] families, int weight, bool italic, float size)
        {
            (Families, Weight, Italic, Size) = (families, weight, italic, size);
            Text = Serialize();
        }

        public FontFamily[] Families { get; }
        public int Weight { get; }
        public bool Italic { get; }

        /// <summary>The size in CSS px.</summary>
        public float Size { get; }

        /// <summary>The font as <c>ctx.font</c> reads back.</summary>
        public string Text { get; }

        /// <summary>The font <paramref name="text"/> names; false for text that is not a <c>font</c> value (or a system font), which script ignores.</summary>
        public static bool TryParse(string text, out CanvasFont font)
        {
            font = null;
            if (string.IsNullOrWhiteSpace(text) || text.Contains(';') || text.Contains('!') || text.Contains("var(", StringComparison.OrdinalIgnoreCase))
                return false;
            lock (Parsed)
            {
                if (Parsed.TryGetValue(text, out font))
                    return font != null;
                font = Parse(text);
                if (Parsed.Count > 256)
                    Parsed.Clear();
                Parsed[text] = font;
                return font != null;
            }
        }

        // The absolute units the engine's CSS lacks (Tech-Debt E42), as px: canvases are given "10pt Arial" often enough.
        private static readonly System.Text.RegularExpressions.Regex AbsoluteSize = new System.Text.RegularExpressions.Regex(
            @"(?<![\w.-])(\d*\.?\d+)(pt|pc|in|cm|mm|q)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static string InPixels(string text) => AbsoluteSize.Replace(text, m =>
        {
            double number = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            double perUnit = m.Groups[2].Value.ToLowerInvariant() switch
            {
                "pt" => 96.0 / 72, "pc" => 16, "in" => 96, "cm" => 96 / 2.54, "mm" => 96 / 25.4, _ => 96 / 101.6,
            };
            return (number * perUnit).ToString("0.####", CultureInfo.InvariantCulture) + "px";
        });

        private static CanvasFont Parse(string text)
        {
            CssDeclaration[] declarations = CssStyleSheet.ParseStyleAttribute("font:" + InPixels(text), "canvas", Atoms, new Diagnostics());
            if (declarations.Length == 0)
                return null;
            FontFamily[] families = null;
            int weight = 400;
            bool italic = false;
            float size = -1;
            foreach (CssDeclaration declaration in declarations)
            {
                CssValue value = declaration.Value;
                switch (declaration.Property)
                {
                    case CssProperty.FontFamily:
                        families = value.Data as FontFamily[];
                        break;
                    case CssProperty.FontStyle:
                        italic = value.IsKeyword(CssKeywords.Italic) || value.IsKeyword(CssKeywords.Oblique);
                        break;
                    case CssProperty.FontWeight:
                        weight = value.Kind == CssValueKind.Number ? (int)value.Number
                            : value.IsKeyword(CssKeywords.Bold) || value.IsKeyword(CssKeywords.Bolder) ? 700
                            : value.IsKeyword(CssKeywords.Lighter) ? 100 : 400;
                        break;
                    case CssProperty.FontSize:
                        size = SizeOf(value);
                        break;
                }
            }
            return families is { Length: > 0 } && size >= 0 ? new CanvasFont(families, weight, italic, size) : null;
        }

        /// <summary>A font size in px: lengths as computed, em and percentages of 10 px, keywords as Chromium's medium of 16 px scales them.</summary>
        private static float SizeOf(CssValue value)
        {
            const float Base = 10;
            if (value.Kind == CssValueKind.Percentage)
                return Base * value.Number / 100;
            if (value.Kind == CssValueKind.Length)
                return value.Unit is CssUnit.Px ? value.Number : value.Unit is CssUnit.Ch or CssUnit.Ex ? value.Number * Base / 2 : value.Number * Base;
            if (value.Kind != CssValueKind.Keyword)
                return -1;
            return KeywordSize(value.Keyword);
        }

        private static float KeywordSize(int keyword)
        {
            string name = CssKeywordsName(keyword);
            return name switch
            {
                "xx-small" => 9, "x-small" => 10, "small" => 13, "medium" => 16, "large" => 18, "x-large" => 24, "xx-large" => 32, "xxx-large" => 48,
                "larger" => 12, "smaller" => 8.33f,
                _ => -1,
            };
        }

        private static string CssKeywordsName(int keyword)
        {
            lock (Atoms)
                return Atoms.Name(keyword);
        }

        private string Serialize()
        {
            var text = new StringBuilder();
            if (Italic)
                text.Append("italic ");
            if (Weight == 700)
                text.Append("bold ");
            else if (Weight != 400)
                text.Append(Weight.ToString(CultureInfo.InvariantCulture)).Append(' ');
            text.Append(Size.ToString("0.###", CultureInfo.InvariantCulture)).Append("px ");
            for (int i = 0; i < Families.Length; i++)
            {
                if (i > 0)
                    text.Append(", ");
                string name = Families[i].Name;
                bool quote = !Families[i].IsGeneric && name.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_");
                text.Append(quote ? '"' + name + '"' : name);
            }
            return text.ToString();
        }
    }
}
