using System;
using System.Collections.Generic;
using System.IO;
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
    /// Faces load through an <see cref="IResourcePort"/>, each URL relative to its sheet's <see cref="CssStyleSheet.Location"/>
    /// (the document's for a style element), before the first layout. A source whose <c>format()</c> is not TrueType or
    /// OpenType is passed over unread, one that fails to load or that the reader refuses (CFF outlines, WOFF) is reported and
    /// the next tried, as CSS Fonts 4 §4.3 says; <c>local()</c> names one of the port's faces. A file is read once per port.
    /// </remarks>
    public sealed class FontScope : ITextPort
    {
        private readonly TextPort _port;
        private readonly FontSet _faces;
        private readonly Dictionary<(FontFamily[], int, bool), int> _matched = new Dictionary<(FontFamily[], int, bool), int>(new TextPort.MatchKeyComparer());

        private FontScope(TextPort port, FontSet faces) => (_port, _faces) = (port, faces);

        /// <summary>The document's faces, by the family each <c>@font-face</c> named.</summary>
        public IReadOnlyList<FontFace> Faces => _faces.Faces;

        /// <summary>
        /// The port for a document with <paramref name="sheets"/>: <paramref name="port"/> itself when none has an
        /// <c>@font-face</c>, else a scope with each rule's first source that loads; what did not load is reported.
        /// </summary>
        public static ITextPort Load(TextPort port, IReadOnlyList<CssStyleSheet> sheets, string documentLocation, IResourcePort resources, Diagnostics diagnostics)
        {
            FontSet faces = null;
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssFontFace rule in sheet.FontFaces)
                {
                    Font font = LoadFirst(port, rule, sheet.Location ?? documentLocation, resources, diagnostics);
                    if (font != null)
                        (faces ??= new FontSet()).Add(new FontFace(font, rule.Family, rule.MinWeight, rule.Italic, rule.MaxWeight));
                }
            }
            return faces == null ? port : new FontScope(port, faces);
        }

        private static Font LoadFirst(TextPort port, CssFontFace rule, string location, IResourcePort resources, Diagnostics diagnostics)
        {
            bool pending = false;
            foreach (CssFontSource source in rule.Sources)
            {
                if (source.IsLocal)
                {
                    if (port.Fonts.Local(source.Local) is { } local)
                        return local.Font;
                    continue;
                }
                if (source.Format is not (null or "truetype" or "opentype"))
                    continue;
                string key = location + "\n" + source.Url;
                if (port.LoadedFaces.TryGetValue(key, out Font known))
                    return known;
                string error;
                try
                {
                    Font font = Font.Load(resources.Load(source.Url, location), out error);
                    if (font != null)
                        return port.LoadedFaces[key] = font;
                }
                catch (ResourcePendingException)
                {
                    pending = true;                 // read again when it arrives (DocumentView.RefreshFaces)
                    continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
                {
                    error = e.Message;
                }
                diagnostics.Warn(rule.Location, $"@font-face '{rule.Family}': {source.Url}: {error.TrimEnd('.')}; the next source is tried");
            }
            if (!pending)
                diagnostics.Warn(rule.Location, $"@font-face '{rule.Family}': no source loaded; the family is not defined");
            return null;
        }

        public int MatchFont(FontFamily[] families, int weight, bool italic)
        {
            var key = (families, weight, italic);
            if (_matched.TryGetValue(key, out int known))
                return known;
            return _matched[key] = _port.Match(families, weight, italic, _faces);
        }

        public FontMetrics Metrics(int font, float size) => _port.Metrics(font, size);

        public string FontName(int font) => _port.FontName(font);

        public string GlyphName(int font, int glyph) => _port.GlyphName(font, glyph);

        public void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs) => _port.Shape(font, size, text, glyphs);

        public void FindBreaks(ReadOnlySpan<char> text, List<BreakOpportunity> breaks) => _port.FindBreaks(text, breaks);

        public bool GlyphOutline(int font, int glyph, float size, List<GlyphOutlineStep> steps) => _port.GlyphOutline(font, glyph, size, steps);

        public ITextPort ForDocument(IReadOnlyList<CssStyleSheet> sheets, string location, IResourcePort resources, Diagnostics diagnostics)
            => Load(_port, sheets, location, resources, diagnostics);

        /// <summary>Whether <paramref name="obj"/> is a scope over the same port with the same faces, in order: a document's faces did not change.</summary>
        public override bool Equals(object obj)
        {
            if (obj is not FontScope other || other._port != _port || other._faces.Faces.Count != _faces.Faces.Count)
                return false;
            for (int i = 0; i < _faces.Faces.Count; i++)
            {
                FontFace a = _faces.Faces[i], b = other._faces.Faces[i];
                if (a.Font != b.Font || a.Family != b.Family || a.Weight != b.Weight || a.MaxWeight != b.MaxWeight || a.Italic != b.Italic)
                    return false;
            }
            return true;
        }

        public override int GetHashCode() => HashCode.Combine(_port, _faces.Faces.Count);
    }
}
