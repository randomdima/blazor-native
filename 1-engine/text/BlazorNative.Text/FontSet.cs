using System;
using System.Collections.Generic;
using System.IO;

namespace BlazorNative.Text
{
    /// <summary>
    /// A face of a <see cref="FontSet"/>: the font, its family name, the weights it serves (one, or an <c>@font-face</c>'s
    /// range) and whether it is italic.
    /// </summary>
    public sealed class FontFace(Font font, string family, int weight, bool italic, int maxWeight = 0)
    {
        public Font Font { get; } = font;
        public string Family { get; } = family;

        /// <summary>The lightest weight it serves; <see cref="MaxWeight"/> the heaviest.</summary>
        public int Weight { get; } = weight;
        public int MaxWeight { get; } = Math.Max(weight, maxWeight);
        public bool Italic { get; } = italic;

        public override string ToString() => $"{Family} {Weight}{(MaxWeight != Weight ? $"-{MaxWeight}" : "")}{(Italic ? " italic" : "")}";
    }

    /// <summary>
    /// The fonts the engine knows, and the choice of one for a style (UI-Engine-Plan.md §4.6): CSS Fonts §5.2's matching,
    /// the family list in order, generic families mapped to the vendored faces, then style, then weight.
    /// </summary>
    public sealed class FontSet
    {
        private readonly List<FontFace> _faces = new List<FontFace>();

        /// <summary>The families the generic ones stand for: the vendored faces (UI-Engine-Plan.md §4.6).</summary>
        public string SansSerif { get; set; } = "Liberation Sans";
        public string Monospace { get; set; } = "Liberation Mono";

        public IReadOnlyList<FontFace> Faces => _faces;

        /// <summary>Every TrueType file in <paramref name="directory"/>; a file the reader refuses is reported in <paramref name="errors"/> and skipped.</summary>
        public static FontSet Load(string directory, List<string> errors)
        {
            var set = new FontSet();
            foreach (string path in Directory.GetFiles(directory, "*.ttf"))
            {
                Font font = Font.Load(File.ReadAllBytes(path), out string error);
                if (font == null)
                {
                    errors?.Add($"{Path.GetFileName(path)}: {error}");
                    continue;
                }
                set.Add(font);
            }
            set._faces.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
            return set;
        }

        /// <summary>The font as a face of its own family, weight and slant.</summary>
        public FontFace Add(Font font) => Add(new FontFace(font, font.FamilyName, font.Weight, font.IsItalic));

        public FontFace Add(FontFace face)
        {
            _faces.Add(face);
            return face;
        }

        /// <summary>
        /// The face for <paramref name="families"/> (names, or the generic serif, sans-serif, monospace, system-ui, cursive
        /// and fantasy), <paramref name="weight"/> and italic: the first family with a face, its best face by style then
        /// weight; the sans-serif family when none has one.
        /// </summary>
        public FontFace Match(ReadOnlySpan<string> families, int weight, bool italic)
        {
            foreach (string family in families)
            {
                FontFace face = BestOf(Resolve(family), weight, italic);
                if (face != null)
                    return face;
            }
            return Default(weight, italic);
        }

        /// <summary>The sans-serif family's best face, else the first; null in an empty set.</summary>
        public FontFace Default(int weight, bool italic) => BestOf(SansSerif, weight, italic) ?? (_faces.Count > 0 ? _faces[0] : null);

        /// <summary>A family name with the generic families mapped to theirs.</summary>
        public string Resolve(string family) => family.ToLowerInvariant() switch
        {
            "monospace" => Monospace,
            "sans-serif" or "serif" or "system-ui" or "cursive" or "fantasy" => SansSerif,
            _ => family,
        };

        private FontFace BestOf(string family, int weight, bool italic)
        {
            FontFace best = null;
            foreach (FontFace face in _faces)
            {
                if (!face.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (best == null || Better(face, best, weight, italic))
                    best = face;
            }
            return best;
        }

        /// <summary>
        /// Adds the fonts of <paramref name="family"/>'s best faces for the style to <paramref name="fonts"/>, later faces
        /// first: one face, or the faces an app's <c>@font-face</c> rules give the same descriptors, which serve as one
        /// (each character from the first that has it, CSS Fonts 4 §4.6). False when the set has no face of the family.
        /// </summary>
        public bool AddBest(string family, int weight, bool italic, List<Font> fonts)
        {
            FontFace best = BestOf(family, weight, italic);
            if (best == null)
                return false;
            for (int i = _faces.Count - 1; i >= 0; i--)
            {
                FontFace face = _faces[i];
                if (face.Family.Equals(family, StringComparison.OrdinalIgnoreCase) && !Better(best, face, weight, italic) && !fonts.Contains(face.Font))
                    fonts.Add(face.Font);
            }
            return true;
        }

        /// <summary>The best face for the style among those with a glyph for <paramref name="codePoint"/>, in set order on a tie; null when none has one.</summary>
        public FontFace Covering(int codePoint, int weight, bool italic)
        {
            FontFace best = null;
            foreach (FontFace face in _faces)
            {
                if (face.Font.GlyphFor(codePoint) != 0 && (best == null || Better(face, best, weight, italic)))
                    best = face;
            }
            return best;
        }

        /// <summary>The face whose full or PostScript name is <paramref name="name"/> (<c>local()</c>), or null.</summary>
        public FontFace Local(string name)
        {
            foreach (FontFace face in _faces)
            {
                if (face.Font.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) || face.Font.PostScriptName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return face;
            }
            return null;
        }

        /// <summary>Style first (the asked-for slant), then CSS Fonts §5.2's weight order.</summary>
        internal static bool Better(FontFace candidate, FontFace current, int weight, bool italic)
            => Better(candidate.Italic, candidate.Weight, candidate.MaxWeight, current.Italic, current.Weight, current.MaxWeight, weight, italic);

        internal static bool Better(bool candidateItalic, int candidateMin, int candidateMax, bool currentItalic, int currentMin, int currentMax, int weight, bool italic)
        {
            bool candidateStyle = candidateItalic == italic, currentStyle = currentItalic == italic;
            if (candidateStyle != currentStyle)
                return candidateStyle;
            return WeightRank(candidateMin, candidateMax, weight) < WeightRank(currentMin, currentMax, weight);
        }

        /// <summary>A range serves the weights inside it exactly, and the others as its nearer end (CSS Fonts 4 §5.2).</summary>
        private static int WeightRank(int min, int max, int desired)
            => desired >= min && desired <= max ? 0 : WeightRank(desired < min ? min : max, desired);

        /// <summary>
        /// How well <paramref name="available"/> serves <paramref name="desired"/>, lower being better: 400 tries 500 next,
        /// 500 tries 400; then lighter weights descending for desired weights up to 500, heavier ascending above it.
        /// </summary>
        private static int WeightRank(int available, int desired)
        {
            if (available == desired)
                return 0;
            if (desired is >= 400 and <= 500)
            {
                if (available >= desired && available <= 500)
                    return 1 + available - desired;
                if (available < desired)
                    return 1000 + desired - available;
                return 2000 + available - desired;
            }
            if (desired < 400)
                return available < desired ? 1000 + desired - available : 2000 + available - desired;
            return available > desired ? 1000 + available - desired : 2000 + desired - available;
        }
    }
}
