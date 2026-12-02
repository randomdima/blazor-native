using System;
using System.Collections.Generic;
using System.IO;

namespace BlazorNative.Text
{
    /// <summary>A face of a <see cref="FontSet"/>: the font, its family name, weight and whether it is italic.</summary>
    public sealed class FontFace(Font font, string family, int weight, bool italic)
    {
        public Font Font { get; } = font;
        public string Family { get; } = family;
        public int Weight { get; } = weight;
        public bool Italic { get; } = italic;

        public override string ToString() => $"{Family} {Weight}{(Italic ? " italic" : "")}";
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

        public FontFace Add(Font font)
        {
            var face = new FontFace(font, font.FamilyName, font.Weight, font.IsItalic);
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
            return BestOf(SansSerif, weight, italic) ?? (_faces.Count > 0 ? _faces[0] : null);
        }

        private string Resolve(string family) => family.ToLowerInvariant() switch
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

        /// <summary>Style first (the asked-for slant), then CSS Fonts §5.2's weight order.</summary>
        private static bool Better(FontFace candidate, FontFace current, int weight, bool italic)
        {
            bool candidateStyle = candidate.Italic == italic, currentStyle = current.Italic == italic;
            if (candidateStyle != currentStyle)
                return candidateStyle;
            return WeightRank(candidate.Weight, weight) < WeightRank(current.Weight, weight);
        }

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
