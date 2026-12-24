using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Images;
using BlazorNative.Layout;

namespace BlazorNative.Text
{
    /// <summary>
    /// A document's text port: the process's <see cref="TextPort"/> with the document's <c>@font-face</c> faces (CSS Fonts 4
    /// §4), which serve the families they name in this document alone. Ids, metrics, shaping and breaks are the port's, so a
    /// glyph cache over the port draws every document's text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A face loads when text first needs it (Memory-Plan.md ME13): a character of its <c>unicode-range</c>, in a style its
    /// rule is the best of its family for, that no family before has. It loads through an <see cref="IResourcePort"/>, each
    /// URL relative to its sheet's <see cref="CssStyleSheet.Location"/> (the document's for a style element). A source whose
    /// <c>format()</c> is not TrueType or OpenType is passed over unread, one that fails to load or that the reader refuses
    /// (CFF outlines, WOFF) is reported and the next tried, as CSS Fonts 4 §4.3 says; <c>local()</c> names one of the port's
    /// faces.
    /// </para>
    /// <para>
    /// Over an <see cref="IResourcePort.Asynchronous"/> port the text is laid out in the next face meanwhile, unseen during
    /// the face's block period (<c>font-display</c>). A scope's matches hold what its faces were when it was made; once
    /// <see cref="FacesDueMilliseconds"/> is 0, <see cref="ForDocument"/> gives the next scope.
    /// </para>
    /// <para>
    /// The scope is what keeps its faces: they go with the document, and one another document loaded from the same URL is
    /// shared while either lives.
    /// </para>
    /// </remarks>
    public sealed class FontScope : ITextPort
    {
        private readonly TextPort _port;
        private readonly DocumentFaces _state;
        private readonly int _revision;
        private readonly DocumentFace[] _faces;
        private readonly Dictionary<(FontFamily[], int, bool), int> _matched = new Dictionary<(FontFamily[], int, bool), int>(new TextPort.MatchKeyComparer());
        private readonly List<object> _chains = new List<object>();     // what the port knows only weakly

        private FontScope(TextPort port, DocumentFaces state, DocumentFace[] faces) => (_port, _state, _revision, _faces) = (port, state, state.Revision, faces);

        /// <summary>The document's faces that text has needed and that are in, by the family each <c>@font-face</c> named.</summary>
        public IReadOnlyList<FontFace> Faces
        {
            get
            {
                var loaded = new List<FontFace>();
                foreach (DocumentFace face in _faces)
                {
                    if (face.Face is { } known)
                        loaded.Add(known);
                }
                return loaded;
            }
        }

        /// <summary>
        /// The port for a document with <paramref name="sheets"/>: <paramref name="port"/> itself when none has an
        /// <c>@font-face</c>, else a scope over their rules. Nothing is loaded yet; what later does not load is reported in
        /// <paramref name="diagnostics"/>.
        /// </summary>
        public static ITextPort Load(TextPort port, IReadOnlyList<CssStyleSheet> sheets, string documentLocation, IResourcePort resources, Diagnostics diagnostics)
            => Make(new DocumentFaces(port, documentLocation, resources, diagnostics), sheets, []);

        private static ITextPort Make(DocumentFaces state, IReadOnlyList<CssStyleSheet> sheets, DocumentFace[] known)
        {
            List<DocumentFace> faces = null;
            int at = 0;                                     // rules mostly stay where they were
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssFontFace rule in sheet.FontFaces)
                {
                    string location = sheet.Location ?? state.Location;
                    DocumentFace face = at < known.Length && known[at].IsFor(rule, location) ? known[at] : System.Array.Find(known, f => f.IsFor(rule, location));
                    (faces ??= new List<DocumentFace>()).Add(face ?? new DocumentFace(state, rule, location));
                    at++;
                }
            }
            return faces == null ? state.Port : new FontScope(state.Port, state, faces.ToArray());
        }

        public int MatchFont(FontFamily[] families, int weight, bool italic)
        {
            var key = (families, weight, italic);
            if (_matched.TryGetValue(key, out int known))
                return known;
            return _matched[key] = _port.Match(families, weight, italic, _faces, _chains);
        }

        public FontMetrics Metrics(int font, float size) => _port.Metrics(font, size);

        public string FontName(int font) => _port.FontName(font);

        public string GlyphName(int font, int glyph) => _port.GlyphName(font, glyph);

        public void Shape(int font, float size, System.ReadOnlySpan<char> text, List<TextGlyph> glyphs) => _port.Shape(font, size, text, glyphs);

        public void FindBreaks(System.ReadOnlySpan<char> text, List<BreakOpportunity> breaks) => _port.FindBreaks(text, breaks);

        public bool GlyphOutline(int font, int glyph, float size, List<GlyphOutlineStep> steps) => _port.GlyphOutline(font, glyph, size, steps);

        public int FacesDueMilliseconds => _state.DueMilliseconds;

        /// <summary>The scope for <paramref name="sheets"/> now: the faces they still define keep what was loaded.</summary>
        public ITextPort ForDocument(IReadOnlyList<CssStyleSheet> sheets, string location, IResourcePort resources, Diagnostics diagnostics)
        {
            if (resources != _state.Resources || location != _state.Location)
                return Load(_port, sheets, location, resources, diagnostics);       // another document's
            if (_state.DueMilliseconds == 0)
                _state.Advance();
            return Make(_state, sheets, _faces);
        }

        /// <summary>Whether <paramref name="obj"/> is a scope of the same document with the same faces, in order, as far along: its text would not change.</summary>
        public override bool Equals(object obj)
            => obj is FontScope other && other._state == _state && other._revision == _revision && System.MemoryExtensions.SequenceEqual<DocumentFace>(other._faces, _faces);

        public override int GetHashCode() => System.HashCode.Combine(_state, _revision, _faces.Length);
    }
}
