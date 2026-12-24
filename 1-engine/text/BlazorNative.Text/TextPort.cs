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
    /// (<see cref="FontScope"/>). A document's chains and faces are held by its scope and known here weakly, so they go with
    /// it (Memory-Plan.md ME13): a font id is never given again, a face id only once its face is gone.
    /// </remarks>
    public sealed class TextPort : ITextPort
    {
        /// <summary>A glyph id from a face other than its chain's primary is <c>(face + 1) &lt;&lt; FaceShift | glyph</c>.</summary>
        public const int FaceShift = 16;

        private const int GlyphMask = (1 << FaceShift) - 1;

        private readonly FontSet _fonts;
        private readonly List<Held<Chain>> _chains = new List<Held<Chain>>();
        private readonly Dictionary<ChainKey, int> _chainIds = new Dictionary<ChainKey, int>();
        private readonly List<Held<Font>> _faces = new List<Held<Font>>();
        private readonly Dictionary<int, int> _faceIds = new Dictionary<int, int>();        // by Font.Id
        private readonly Stack<int> _freeFaces = new Stack<int>();
        private int _reclaimAt = 256;
        private readonly Dictionary<(int CodePoint, int Weight, bool Italic), int> _fallbacks = new Dictionary<(int, int, bool), int>();
        private readonly List<ShapedGlyph> _shaped = new List<ShapedGlyph>(), _merged = new List<ShapedGlyph>(), _segment = new List<ShapedGlyph>();
        private readonly List<Font> _chainFaces = new List<Font>();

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

        // Documents' @font-face files by location and URL, while a document holds them, so another shares its faces and their glyphs.
        private readonly Dictionary<string, WeakReference<Font>> _loaded = new Dictionary<string, WeakReference<Font>>();
        private int _forgetAt = 64;

        /// <summary>The document face loaded from <paramref name="key"/>; null when no document holds one.</summary>
        internal Font Loaded(string key) => _loaded.TryGetValue(key, out WeakReference<Font> held) && held.TryGetTarget(out Font font) ? font : null;

        /// <summary>Shares <paramref name="font"/> (null: nothing) under <paramref name="key"/> while a document holds it.</summary>
        internal Font Loaded(string key, Font font)
        {
            if (font == null)
                return null;
            _loaded[key] = new WeakReference<Font>(font);
            if (_loaded.Count >= _forgetAt)
            {
                foreach ((string other, WeakReference<Font> held) in _loaded)
                {
                    if (!held.TryGetTarget(out _))
                        _loaded.Remove(other);
                }
                _forgetAt = Math.Max(64, 2 * _loaded.Count);
            }
            return font;
        }

        /// <summary>What the port keeps itself, or what a document's scope keeps.</summary>
        private readonly struct Held<T>(T item, bool document) where T : class
        {
            private readonly T _own = document ? null : item;
            private readonly WeakReference<T> _documents = document ? new WeakReference<T>(item) : null;

            /// <summary>The item; null once the document that held it is gone.</summary>
            public T Item => _own ?? (_documents.TryGetTarget(out T item) ? item : null);
        }

        /// <summary>A face of a chain: one of the port's, or a document's, which may not be loaded.</summary>
        private readonly record struct ChainFace(Font Font, DocumentFace Document);

        /// <summary>A chain: its faces in order, the primary among them, the style it was matched for, and the face found per character.</summary>
        private sealed class Chain(ChainFace[] faces, Font primary, int primaryAt, int weight, bool italic)
        {
            public readonly ChainFace[] Faces = faces;
            public readonly Font Primary = primary;
            public readonly int Weight = weight;
            public readonly bool Italic = italic;
            public readonly Dictionary<int, int> FaceOf = new Dictionary<int, int>();
            public readonly Dictionary<float, FontMetrics> Metrics = new Dictionary<float, FontMetrics>();

            /// <summary>Every character the primary has is drawn from it: no face goes before it, and its <c>unicode-range</c> leaves none out.</summary>
            public readonly bool PrimaryServesAll = primaryAt == 0 && faces[0].Document?.Rule.UnicodeRange == null;
        }

        private Chain ChainOf(int font) => _chains[font].Item ?? throw new InvalidOperationException("a font of a document that is gone");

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
        public Font Font(int id) => ChainOf(id).Primary;

        /// <summary>The font and plain glyph of a glyph id of font <paramref name="font"/>'s runs; null when the document they were shaped for is gone.</summary>
        public Font Face(int font, int glyph, out int plain)
        {
            plain = glyph & GlyphMask;
            if (_chains[font].Item is not { } chain)
                return null;
            return glyph >> FaceShift == 0 ? chain.Primary : _faces[(glyph >> FaceShift) - 1].Item;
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
            return _matched[key] = Match(families, weight, italic, [], null);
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
        /// The chain for a family list: each family's best faces, from the <paramref name="document"/>'s <c>@font-face</c> faces
        /// where it defines the family (they hide the port's of that name), else the port's; the default face when none has
        /// one. A chain with a document's face is added to <paramref name="held"/>, which keeps it.
        /// </summary>
        internal int Match(Css.FontFamily[] families, int weight, bool italic, ReadOnlySpan<DocumentFace> document, List<object> held)
        {
            _chainFaces.Clear();
            List<ChainFace> faces = null;
            foreach (Css.FontFamily family in families)
            {
                if (HasFamily(document, family.Name))
                {
                    faces ??= new List<ChainFace>();
                    AddOwn(faces);
                    AddBest(document, family.Name, weight, italic, faces);
                }
                else
                    _fonts.AddBest(_fonts.Resolve(family.Name), weight, italic, _chainFaces);
            }
            if (faces != null)
            {
                AddOwn(faces);
                Chain chain = Primary(faces, weight, italic);
                if (faces.Exists(static f => f.Document is { Failed: true }))
                    return Match(families, weight, italic, document, held);     // without it, another of its family may serve
                held.Add(chain);
                _chains.Add(new Held<Chain>(chain, document: true));
                return _chains.Count - 1;
            }
            if (_chainFaces.Count == 0)
                _chainFaces.Add(_fonts.Default(weight, italic).Font);
            return Chained([.. _chainFaces], weight, italic);
        }

        /// <summary>Moves the port's faces matched so far (<see cref="_chainFaces"/>) into <paramref name="faces"/>.</summary>
        private void AddOwn(List<ChainFace> faces)
        {
            foreach (Font font in _chainFaces)
                faces.Add(new ChainFace(font, null));
            _chainFaces.Clear();
        }

        private static bool HasFamily(ReadOnlySpan<DocumentFace> document, string family)
        {
            foreach (DocumentFace face in document)
            {
                if (!face.Failed && face.Rule.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Adds <paramref name="family"/>'s best faces for the style, later rules first: one, or those of the same descriptors,
        /// which serve as one (each character from the first that has it, CSS Fonts 4 §4.6). A face known to have no source
        /// that loads defines nothing, so the next best serves.
        /// </summary>
        private static void AddBest(ReadOnlySpan<DocumentFace> document, string family, int weight, bool italic, List<ChainFace> faces)
        {
            Css.CssFontFace best = null;
            foreach (DocumentFace face in document)
            {
                if (Defines(face) && (best == null || Better(face.Rule, best)))
                    best = face.Rule;
            }
            for (int i = document.Length - 1; i >= 0; i--)
            {
                if (Defines(document[i]) && !Better(best, document[i].Rule))
                    faces.Add(new ChainFace(null, document[i]));
            }

            bool Defines(DocumentFace face) => !face.Failed && face.Rule.Family.Equals(family, StringComparison.OrdinalIgnoreCase);

            bool Better(Css.CssFontFace candidate, Css.CssFontFace current)
                => FontSet.Better(candidate.Italic, candidate.MinWeight, candidate.MaxWeight, current.Italic, current.MinWeight, current.MaxWeight, weight, italic);
        }

        /// <summary>
        /// The chain of <paramref name="faces"/> with its primary: CSS Fonts 4 §5's first available font, the first in whose
        /// <c>unicode-range</c> the space is, loaded for it, whether it has a glyph for it or not.
        /// </summary>
        private Chain Primary(List<ChainFace> faces, int weight, bool italic)
        {
            for (int i = 0; i < faces.Count; i++)
            {
                Font font = faces[i].Font ?? (faces[i].Document.Rule.Covers(' ') ? faces[i].Document.Get() : null);
                if (font != null)
                    return new Chain([.. faces], font, i, weight, italic);
            }
            Font last = _fonts.Default(weight, italic).Font;
            faces.Add(new ChainFace(last, null));
            return new Chain([.. faces], last, faces.Count - 1, weight, italic);
        }

        private int Chained(Font[] faces, int weight, bool italic)
        {
            var key = new ChainKey(faces, weight, italic);
            if (_chainIds.TryGetValue(key, out int id))
                return id;
            _chains.Add(new Held<Chain>(new Chain(Array.ConvertAll(faces, static f => new ChainFace(f, null)), faces[0], 0, weight, italic), document: false));
            return _chainIds[key] = _chains.Count - 1;
        }

        private int FaceId(Font font, bool document)
        {
            if (_faceIds.TryGetValue(font.Id, out int id))
                return id;
            if (_faces.Count >= _reclaimAt && _freeFaces.Count == 0)
                ReclaimFaces();
            if (_freeFaces.TryPop(out id))
                _faces[id] = new Held<Font>(font, document);
            else
            {
                if (_faces.Count >= MaxFaces)
                    throw new InvalidOperationException("more faces than glyph ids can name");
                id = _faces.Count;
                _faces.Add(new Held<Font>(font, document));
            }
            return _faceIds[font.Id] = id;
        }

        private const int MaxFaces = (int.MaxValue >> FaceShift) - 1;

        /// <summary>Frees the ids of faces whose documents are gone; only their chains' runs named them.</summary>
        private void ReclaimFaces()
        {
            foreach ((int font, int id) in _faceIds)
            {
                if (_faces[id].Item != null)
                    continue;
                _faceIds.Remove(font);
                _freeFaces.Push(id);
            }
            _reclaimAt = Math.Min(MaxFaces, Math.Max(256, 2 * _faceIds.Count));
        }

        /// <summary>
        /// Ascent, descent and line gap rounded to whole pixels, as Chromium's SimpleFontData rounds Skia's metrics; a
        /// descent rounded down takes a pixel from the ascent, so the glyphs below the baseline fit (found by probing).
        /// </summary>
        public FontMetrics Metrics(int font, float size)
        {
            Chain chain = ChainOf(font);
            if (chain.Metrics.TryGetValue(size, out FontMetrics known))
                return known;
            return chain.Metrics[size] = ComputeMetrics(chain.Primary, size);
        }

        private static FontMetrics ComputeMetrics(Font f, float size)
        {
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
            Font f = Font(font);
            return $"{f.FamilyName} {f.Weight}{(f.IsItalic ? " italic" : "")}";
        }

        /// <summary>A glyph of the primary by its id; one of another face as <c>id/PostScriptName</c>, whatever the face's id.</summary>
        public string GlyphName(int font, int glyph)
            => glyph >> FaceShift == 0 ? glyph.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{glyph & GlyphMask}/{Face(font, glyph, out _).PostScriptName}";

        /// <summary>Shapes the run; it allocates nothing.</summary>
        /// <remarks>
        /// Not cached here: layout keeps the runs it shapes, by font, size and text, bounded by its passes (Memory-Plan.md ME7).
        /// A shaped glyph's offset is dropped: layout places glyphs by their advances alone. Only a font whose kerning moves
        /// glyphs off their pens has offsets (<see cref="Kerning.Places"/>), and the vendored ones have none (Tech-Debt S93).
        /// </remarks>
        public void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs)
        {
            Chain chain = ChainOf(font);
            Shaper.Shape(chain.Primary, text, _shaped);
            List<ShapedGlyph> shaped = FallBack(chain, text) ? _merged : _shaped;
            glyphs.Clear();
            float scale = size / chain.Primary.UnitsPerEm;
            foreach (ShapedGlyph glyph in shaped)
            {
                float glyphScale = glyph.Glyph >> FaceShift == 0 ? scale : size / _faces[(glyph.Glyph >> FaceShift) - 1].Item.UnitsPerEm;
                glyphs.Add(new TextGlyph(glyph.Glyph, glyph.Cluster, glyph.Advance * glyphScale));
            }
        }

        /// <summary>
        /// Puts into <see cref="_merged"/> the primary's glyphs with each run of characters it lacks shaped again in the face
        /// found for them, as Chromium shapes a run in its first font and the ranges left as .notdef in the next; false when
        /// the primary has every character that falls back. Text waiting for a face in its block period keeps the advances
        /// of the face it is laid out in, and no ink.
        /// </summary>
        private bool FallBack(Chain chain, ReadOnlySpan<char> text)
        {
            int count = _shaped.Count, first = 0;
            while (first < count && FaceAt(first, text) < 0)
                first++;
            if (first == count)
                return false;
            _merged.Clear();
            for (int i = 0; i < first; i++)
                _merged.Add(_shaped[i]);
            for (int i = first; i < count;)
            {
                ShapedGlyph glyph = _shaped[i];
                int found = FaceAt(i, text);
                if (found < 0)
                {
                    _merged.Add(glyph);
                    i++;
                    continue;
                }
                int end = i + 1;
                while (end < count && FaceAt(end, text) == found)
                    end++;
                int start = glyph.Cluster, stop = end < count ? _shaped[end].Cluster : text.Length, face = found & ~Unseen;
                Font font = face == PrimaryFace ? chain.Primary : _faces[face].Item;
                Shaper.Shape(font, text[start..stop], _segment);
                foreach (ShapedGlyph part in _segment)
                {
                    int id = face == PrimaryFace ? part.Glyph : (face + 1) << FaceShift | part.Glyph, advance = part.Advance;
                    if ((found & Unseen) != 0)
                        (id, advance) = Blank(font, advance);
                    _merged.Add(part with { Glyph = id, Advance = advance, Cluster = part.Cluster + start });
                }
                i = end;
            }
            return true;

            int FaceAt(int at, ReadOnlySpan<char> text)
                => _shaped[at].Glyph != 0 && chain.PrimaryServesAll ? -1 : FaceFor(chain, CodePointAt(text, _shaped[at].Cluster));
        }

        /// <summary>In a face <see cref="FaceFor"/> finds: the text is not seen yet.</summary>
        private const int Unseen = 1 << 30;

        /// <summary>The chain's primary, where a face must be named because its text is <see cref="Unseen"/>.</summary>
        private const int PrimaryFace = Unseen - 1;

        /// <summary>The port's own space, no ink, and <paramref name="advance"/> of <paramref name="font"/> in its units.</summary>
        private (int Glyph, int Advance) Blank(Font font, int advance)
        {
            Font blank = _fonts.Default(400, false).Font;
            return ((FaceId(blank, document: false) + 1) << FaceShift | blank.GlyphFor(' '), (int)Math.Round((double)advance * blank.UnitsPerEm / font.UnitsPerEm));
        }

        private static int CodePointAt(ReadOnlySpan<char> text, int index)
            => char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? char.ConvertToUtf32(text[index], text[index + 1]) : text[index];

        /// <summary>
        /// The face id for a character: the first of the chain with it in its <c>unicode-range</c> and its glyphs, a document's
        /// loaded for it, else the set's fallback; -1 for the primary, its .notdef where nothing has it. With
        /// <see cref="Unseen"/> while a face before the one found is in its block period. Found once per chain and character.
        /// </summary>
        private int FaceFor(Chain chain, int codePoint)
        {
            if (chain.FaceOf.TryGetValue(codePoint, out int face))
                return face;
            face = -1;
            if (FallsBack(codePoint))
            {
                bool found = false, unseen = false;
                for (int i = 0; i < chain.Faces.Length && !found; i++)
                {
                    (Font font, DocumentFace document) = chain.Faces[i];
                    if (document != null)
                    {
                        if (!document.Rule.Covers(codePoint))
                            continue;
                        font = document.Get();
                        unseen |= font == null && document.Hidden;
                    }
                    if (font == null || font.GlyphFor(codePoint) == 0)
                        continue;
                    found = true;
                    if (font != chain.Primary)
                        face = FaceId(font, document != null);
                }
                if (!found)
                    face = FallbackFace(codePoint, chain.Weight, chain.Italic);
                if (unseen)
                    face = Unseen | (face < 0 ? PrimaryFace : face);
            }
            return chain.FaceOf[codePoint] = face;
        }

        /// <summary>The set's best face with the character, else the system's, by slant and weight; -1 for none. Found once per character and style.</summary>
        private int FallbackFace(int codePoint, int weight, bool italic)
        {
            if (_fallbacks.TryGetValue((codePoint, weight, italic), out int face))
                return face;
            Font font = _fonts.Covering(codePoint, weight, italic)?.Font ?? SystemFallback?.Find(codePoint, weight, italic);
            return _fallbacks[(codePoint, weight, italic)] = font == null ? -1 : FaceId(font, document: false);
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

        /// <summary>The run's break opportunities, not cached here: layout keeps them by text (Memory-Plan.md ME7).</summary>
        public void FindBreaks(ReadOnlySpan<char> text, List<BreakOpportunity> breaks) => LineBreaker.FindBreaks(text, breaks);

        public ITextPort ForDocument(IReadOnlyList<Css.CssStyleSheet> sheets, string location, Images.IResourcePort resources, Diagnostics diagnostics)
            => FontScope.Load(this, sheets, location, resources, diagnostics);
    }
}
