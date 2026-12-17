using System;
using System.Collections.Generic;
using BlazorNative.Layout;

namespace BlazorNative.Text
{
    /// <summary>The text port (UI-Engine-Plan.md §4.6) over a <see cref="FontSet"/>: matching, metrics, shaping and line breaks.</summary>
    /// <remarks>
    /// A font id is a chain of faces (Tech-Debt E6): the faces of a style's family list in order, the first its primary,
    /// whose metrics the text takes. A character the primary lacks comes from the first other face of the chain with it,
    /// else the set's best face with it, else the system's (<see cref="SystemFallback"/>). Such a glyph carries its face in
    /// its id (<see cref="FaceShift"/>), so layout and paint pass it through as any other and the glyph cache draws it from
    /// its face; ids are the port's, so every document of a process shares them, its <c>@font-face</c> faces too
    /// (<see cref="FontScope"/>).
    /// </remarks>
    public sealed class TextPort : ITextPort
    {
        /// <summary>A glyph id from a face other than its chain's primary is <c>(face + 1) &lt;&lt; FaceShift | glyph</c>.</summary>
        public const int FaceShift = 16;

        private const int GlyphMask = (1 << FaceShift) - 1;

        private readonly FontSet _fonts;
        private readonly List<Chain> _chains = new List<Chain>();
        private readonly Dictionary<ChainKey, int> _chainIds = new Dictionary<ChainKey, int>();
        private readonly List<Font> _faces = new List<Font>();
        private readonly Dictionary<Font, int> _faceIds = new Dictionary<Font, int>(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(int CodePoint, int Weight, bool Italic), int> _fallbacks = new Dictionary<(int, int, bool), int>();
        private readonly List<ShapedGlyph> _shaped = new List<ShapedGlyph>(), _merged = new List<ShapedGlyph>(), _segment = new List<ShapedGlyph>();
        private readonly List<BreakOpportunity> _breaks = new List<BreakOpportunity>();
        private readonly List<Font> _chainFaces = new List<Font>();
        private string[] _names = new string[8];

        public TextPort(FontSet fonts) => _fonts = fonts;

        public static TextPort Load(string directory)
        {
            var errors = new List<string>();
            FontSet fonts = FontSet.Load(directory, errors);
            if (errors.Count > 0)
                throw new InvalidOperationException("fonts the reader refuses: " + string.Join("; ", errors));
            return new TextPort(fonts);
        }

        /// <summary>The faces the port matches families against and falls back to.</summary>
        public FontSet Fonts => _fonts;

        /// <summary>The system's fonts, the last fallback; null (the default) for none, so text depends on the app's fonts alone.</summary>
        public SystemFonts SystemFallback { get; set; }

        /// <summary>Documents' <c>@font-face</c> files by location and URL, so a document loaded again shares its faces and their glyphs.</summary>
        internal Dictionary<string, Font> LoadedFaces { get; } = new Dictionary<string, Font>();

        /// <summary>A chain: its faces (the primary first, then the family list's others), their face ids, the style it was matched for, and the face found per character.</summary>
        private sealed class Chain(Font[] faces, int[] ids, int weight, bool italic)
        {
            public readonly Font[] Faces = faces;
            public readonly int[] Ids = ids;
            public readonly int Weight = weight;
            public readonly bool Italic = italic;
            public readonly Dictionary<int, int> FaceOf = new Dictionary<int, int>();
            public Font Primary => Faces[0];
        }

        private readonly record struct ChainKey(Font[] Faces, int Weight, bool Italic)
        {
            public bool Equals(ChainKey other)
                => Weight == other.Weight && Italic == other.Italic && Faces.AsSpan().SequenceEqual(other.Faces);

            public override int GetHashCode()
            {
                var hash = new HashCode();
                foreach (Font face in Faces)
                    hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(face));
                hash.Add(Weight);
                hash.Add(Italic);
                return hash.ToHashCode();
            }
        }

        /// <summary>The primary font of font id <paramref name="id"/>.</summary>
        public Font Font(int id) => _chains[id].Primary;

        /// <summary>The font and plain glyph of a glyph id of font <paramref name="font"/>'s runs.</summary>
        public Font Face(int font, int glyph, out int plain)
        {
            plain = glyph & GlyphMask;
            return glyph >> FaceShift == 0 ? _chains[font].Primary : _faces[(glyph >> FaceShift) - 1];
        }

        private readonly List<OutlineStep> _outline = new List<OutlineStep>();

        /// <summary>The glyph's outline in its face, scaled from font units to <paramref name="size"/> px, y turned down.</summary>
        public bool GlyphOutline(int font, int glyph, float size, List<Layout.GlyphOutlineStep> steps)
        {
            Font face = Face(font, glyph, out int plain);
            _outline.Clear();
            face.Outline(plain, _outline);
            float scale = size / face.UnitsPerEm;
            foreach (OutlineStep step in _outline)
            {
                var kind = step.Kind switch
                {
                    OutlineStepKind.Move => Layout.GlyphOutlineKind.Move,
                    OutlineStepKind.Line => Layout.GlyphOutlineKind.Line,
                    OutlineStepKind.Quadratic => Layout.GlyphOutlineKind.Quadratic,
                    _ => Layout.GlyphOutlineKind.Close,
                };
                steps.Add(new Layout.GlyphOutlineStep(kind, step.X * scale, -step.Y * scale, step.ControlX * scale, -step.ControlY * scale));
            }
            return true;
        }

        /// <summary>Matches by family list, weight and slant, remembered per list (computed styles share their lists, so a reference identifies one).</summary>
        public int MatchFont(Css.FontFamily[] families, int weight, bool italic)
        {
            var key = (families, weight, italic);
            if (_matched.TryGetValue(key, out int known))
                return known;
            return _matched[key] = Match(families, weight, italic, null);
        }

        private readonly Dictionary<(Css.FontFamily[], int, bool), int> _matched = new Dictionary<(Css.FontFamily[], int, bool), int>(new MatchKeyComparer());

        /// <summary>Family lists by reference: equal lists in different styles only cost a second match.</summary>
        internal sealed class MatchKeyComparer : IEqualityComparer<(Css.FontFamily[] Families, int Weight, bool Italic)>
        {
            public bool Equals((Css.FontFamily[] Families, int Weight, bool Italic) a, (Css.FontFamily[] Families, int Weight, bool Italic) b)
                => ReferenceEquals(a.Families, b.Families) && a.Weight == b.Weight && a.Italic == b.Italic;

            public int GetHashCode((Css.FontFamily[] Families, int Weight, bool Italic) key)
                => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Families), key.Weight, key.Italic);
        }

        /// <summary>
        /// The chain for a family list: each family's best faces, from <paramref name="document"/>'s <c>@font-face</c> faces
        /// where it defines the family (they hide the port's of that name), else the port's; the default face when none has one.
        /// </summary>
        internal int Match(Css.FontFamily[] families, int weight, bool italic, FontSet document)
        {
            if (_names.Length < families.Length)
                _names = new string[families.Length];
            for (int i = 0; i < families.Length; i++)
                _names[i] = families[i].Name;
            _chainFaces.Clear();
            foreach (string name in _names.AsSpan(0, families.Length))
            {
                if (document == null || !document.AddBest(name, weight, italic, _chainFaces))
                    _fonts.AddBest(_fonts.Resolve(name), weight, italic, _chainFaces);
            }
            if (_chainFaces.Count == 0)
                _chainFaces.Add(_fonts.Default(weight, italic).Font);
            return Chained([.. _chainFaces], weight, italic);
        }

        private int Chained(Font[] faces, int weight, bool italic)
        {
            var key = new ChainKey(faces, weight, italic);
            if (_chainIds.TryGetValue(key, out int id))
                return id;
            var ids = new int[faces.Length];
            for (int i = 0; i < faces.Length; i++)
                ids[i] = FaceId(faces[i]);
            _chains.Add(new Chain(faces, ids, weight, italic));
            return _chainIds[key] = _chains.Count - 1;
        }

        private int FaceId(Font font)
        {
            if (!_faceIds.TryGetValue(font, out int id))
            {
                if (_faces.Count >= (int.MaxValue >> FaceShift) - 1)
                    throw new InvalidOperationException("more faces than glyph ids can name");
                _faceIds[font] = id = _faces.Count;
                _faces.Add(font);
            }
            return id;
        }

        /// <summary>
        /// Ascent, descent and line gap rounded to whole pixels, as Chromium's SimpleFontData rounds Skia's metrics; a
        /// descent rounded down takes a pixel from the ascent, so the glyphs below the baseline fit (found by probing).
        /// </summary>
        public FontMetrics Metrics(int font, float size)
        {
            if (_metrics.TryGetValue((font, size), out FontMetrics known))
                return known;
            return _metrics[(font, size)] = ComputeMetrics(font, size);
        }

        private readonly Dictionary<(int, float), FontMetrics> _metrics = new Dictionary<(int, float), FontMetrics>();

        private FontMetrics ComputeMetrics(int font, float size)
        {
            Font f = _chains[font].Primary;
            float scale = size / f.UnitsPerEm;
            float ascent = MathF.Round(f.Ascender * scale), descent = -f.Descender * scale, roundedDescent = MathF.Round(descent);
            if (roundedDescent < descent && ascent >= 1)
            {
                ascent--;
                roundedDescent++;
            }
            return new FontMetrics(ascent, roundedDescent, MathF.Round(f.LineGap * scale)) { XHeight = f.XHeight * scale };
        }

        public string FontName(int font)
        {
            Font f = _chains[font].Primary;
            return $"{f.FamilyName} {f.Weight}{(f.IsItalic ? " italic" : "")}";
        }

        /// <summary>A glyph of the primary by its id; one of another face as <c>id/PostScriptName</c>, whatever the face's id.</summary>
        public string GlyphName(int font, int glyph)
            => glyph >> FaceShift == 0 ? glyph.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{glyph & GlyphMask}/{Face(font, glyph, out _).PostScriptName}";

        /// <summary>Shapes through a cache per font keyed by the text (a layout shapes the same runs every pass); a hit allocates nothing.</summary>
        /// <remarks>
        /// A shaped glyph's offset is dropped: layout places glyphs by their advances alone. Only a font whose kerning moves
        /// glyphs off their pens has offsets (<see cref="Kerning.Places"/>), and the vendored ones have none (Tech-Debt S93).
        /// </remarks>
        public void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs)
        {
            Chain chain = _chains[font];
            while (_shapeCaches.Count <= font)
                _shapeCaches.Add(new Dictionary<string, ShapedGlyph[]>());
            Dictionary<string, ShapedGlyph[]> cache = _shapeCaches[font];
            Dictionary<string, ShapedGlyph[]>.AlternateLookup<ReadOnlySpan<char>> lookup = cache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(text, out ShapedGlyph[] shaped))
            {
                Shaper.Shape(chain.Primary, text, _shaped);
                shaped = (FallBack(chain, text) ? _merged : _shaped).ToArray();
                if (cache.Count >= MaxCachedRuns)
                    cache.Clear();
                lookup[text] = shaped;
            }
            glyphs.Clear();
            float scale = size / chain.Primary.UnitsPerEm;
            foreach (ShapedGlyph glyph in shaped)
            {
                float glyphScale = glyph.Glyph >> FaceShift == 0 ? scale : size / _faces[(glyph.Glyph >> FaceShift) - 1].UnitsPerEm;
                glyphs.Add(new TextGlyph(glyph.Glyph, glyph.Cluster, glyph.Advance * glyphScale));
            }
        }

        /// <summary>
        /// Puts into <see cref="_merged"/> the primary's glyphs with each run of characters it lacks shaped again in the face
        /// found for them, as Chromium shapes a run in its first font and the ranges left as .notdef in the next; false when
        /// the primary has every character that falls back.
        /// </summary>
        private bool FallBack(Chain chain, ReadOnlySpan<char> text)
        {
            int count = _shaped.Count, first = 0;
            while (first < count && (_shaped[first].Glyph != 0 || FaceFor(chain, CodePointAt(text, _shaped[first].Cluster)) < 0))
                first++;
            if (first == count)
                return false;
            _merged.Clear();
            for (int i = 0; i < first; i++)
                _merged.Add(_shaped[i]);
            for (int i = first; i < count;)
            {
                ShapedGlyph glyph = _shaped[i];
                int face = glyph.Glyph == 0 ? FaceFor(chain, CodePointAt(text, glyph.Cluster)) : -1;
                if (face < 0)
                {
                    _merged.Add(glyph);
                    i++;
                    continue;
                }
                int end = i + 1;
                while (end < count && _shaped[end].Glyph == 0 && FaceFor(chain, CodePointAt(text, _shaped[end].Cluster)) == face)
                    end++;
                int start = glyph.Cluster, stop = end < count ? _shaped[end].Cluster : text.Length;
                Shaper.Shape(_faces[face], text[start..stop], _segment);
                foreach (ShapedGlyph part in _segment)
                    _merged.Add(part with { Glyph = (face + 1) << FaceShift | part.Glyph, Cluster = part.Cluster + start });
                i = end;
            }
            return true;
        }

        private static int CodePointAt(ReadOnlySpan<char> text, int index)
            => char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? char.ConvertToUtf32(text[index], text[index + 1]) : text[index];

        /// <summary>The face id for a character the chain's primary lacks, or -1 to keep the primary's .notdef; found once per chain and character.</summary>
        private int FaceFor(Chain chain, int codePoint)
        {
            if (chain.FaceOf.TryGetValue(codePoint, out int face))
                return face;
            face = -1;
            if (FallsBack(codePoint))
            {
                for (int i = 1; i < chain.Faces.Length && face < 0; i++)
                {
                    if (chain.Faces[i].GlyphFor(codePoint) != 0)
                        face = chain.Ids[i];
                }
                if (face < 0)
                    face = FallbackFace(codePoint, chain.Weight, chain.Italic);
            }
            return chain.FaceOf[codePoint] = face;
        }

        /// <summary>The set's best face with the character, else the system's, by slant and weight; -1 for none. Found once per character and style.</summary>
        private int FallbackFace(int codePoint, int weight, bool italic)
        {
            if (_fallbacks.TryGetValue((codePoint, weight, italic), out int face))
                return face;
            Font font = _fonts.Covering(codePoint, weight, italic)?.Font ?? SystemFallback?.Find(codePoint, weight, italic);
            return _fallbacks[(codePoint, weight, italic)] = font == null ? -1 : FaceId(font);
        }

        /// <summary>
        /// Whether a character missing from its font is looked for elsewhere: not controls, which draw nothing, nor the
        /// default ignorable characters (joiners, marks of direction, variation selectors), which no face is chosen for.
        /// </summary>
        private static bool FallsBack(int codePoint) => codePoint switch
        {
            < 0x20 or (>= 0x7F and < 0xA0) or 0xAD or 0x34F or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x206F)
                or (>= 0xFE00 and <= 0xFE0F) or 0xFEFF or (>= 0xE0000 and <= 0xE0FFF) => false,
            _ => true,
        };

        /// <summary>Runs kept per font; past this the cache starts again (a page's distinct runs number in the thousands).</summary>
        private const int MaxCachedRuns = 16384;

        private readonly List<Dictionary<string, ShapedGlyph[]>> _shapeCaches = new List<Dictionary<string, ShapedGlyph[]>>();

        /// <summary>Breaks through a cache keyed by the text, as <see cref="Shape"/>: they depend on nothing else.</summary>
        public void FindBreaks(ReadOnlySpan<char> text, List<BreakOpportunity> breaks)
        {
            Dictionary<string, BreakOpportunity[]>.AlternateLookup<ReadOnlySpan<char>> lookup = _breakCache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(text, out BreakOpportunity[] found))
            {
                LineBreaker.FindBreaks(text, _breaks);
                found = _breaks.ToArray();
                if (_breakCache.Count >= MaxCachedRuns)
                    _breakCache.Clear();
                lookup[text] = found;
            }
            breaks.Clear();
            breaks.AddRange(found);
        }

        private readonly Dictionary<string, BreakOpportunity[]> _breakCache = new Dictionary<string, BreakOpportunity[]>();

        public ITextPort ForDocument(IReadOnlyList<Css.CssStyleSheet> sheets, string location, Images.IResourcePort resources, Diagnostics diagnostics)
            => FontScope.Load(this, sheets, location, resources, diagnostics);
    }
}
