using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative
{
    /// <summary>
    /// Documents loaded through a resource port into views: the markup parsed, the sheets its head names (style elements
    /// and linked sheets, in order) after the user agent's, its images decoded; and its frames' documents loaded the same
    /// way, relative to it (Mirror-Plan.md N1).
    /// </summary>
    public static class DocumentLoader
    {
        /// <summary>
        /// A view of <paramref name="markup"/> as the document at <paramref name="location"/>: what it links resolves
        /// beside it through <paramref name="resources"/>, its frames' sources too (<see cref="Resolver"/>). Null, with the
        /// parser's errors in <paramref name="diagnostics"/>, for markup the strict parser refuses (Design.md §3.5).
        /// </summary>
        /// <remarks>Its images are decoded and its <c>@font-face</c> faces loaded before it returns, as U1's pages are (UI-Engine-Plan.md §4.10).</remarks>
        public static DocumentView Load(string location, string markup, ITextPort text, IResourcePort resources, Diagnostics diagnostics)
        {
            var atoms = new AtomTable();
            string name = Path.GetFileName(location);
            Document document = MarkupParser.Parse(markup, name, atoms, diagnostics);
            if (document == null)
                return null;
            var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
            Element head = document.DocumentElement?.FirstElementChild;
            for (Element element = head?.Tag == KnownAtoms.Head ? head.FirstElementChild : null; element != null; element = element.NextElementSibling)
            {
                if (element.Tag == KnownAtoms.Style && element.FirstChild is TextNode css)
                    AddSheet(CssStyleSheet.Parse(css.Data, name, CssOrigin.Author, atoms, diagnostics, location), resources, atoms, diagnostics, sheets);
                else if (element.Tag == KnownAtoms.Link && element.GetAttribute(KnownAtoms.Rel) == "stylesheet" && element.GetAttribute(KnownAtoms.Href) is { } href)
                    LoadSheet(href, location, resources, atoms, diagnostics, sheets);
            }
            var images = new ImageStore();
            images.LoadAsync(document, location, resources, diagnostics).GetAwaiter().GetResult();
            var view = new DocumentView(document, new StyleEngine(atoms, sheets, DefaultWidth, DefaultHeight, diagnostics), new LayoutEngine(text.ForDocument(sheets, location, resources, diagnostics), diagnostics) { Images = images });
            view.Frames.Resolver = Resolver(location, text, resources, diagnostics);
            return view;
        }

        // A frame's default object size (HTML §15.4.1): the viewport a nested document is styled at until its first update.
        private const float DefaultWidth = 300, DefaultHeight = 150;

        /// <summary>
        /// Resolves a frame's source relative to the document at <paramref name="location"/>: the document it names, loaded
        /// through <paramref name="resources"/> (<see cref="Load"/>); a fragment or query is not part of what is loaded. Null,
        /// with a warning, for a source that cannot be read.
        /// </summary>
        public static FrameResolver Resolver(string location, ITextPort text, IResourcePort resources, Diagnostics diagnostics)
            => (frame, source) =>
            {
                int end = source.AsSpan().IndexOfAny('#', '?');
                string url = end >= 0 ? source[..end] : source;
                if (url.Length == 0 || Text(resources, url, location, diagnostics) is not { } markup)
                    return null;
                return Load(resources.Locate(url, location), markup, text, resources, diagnostics);
            };

        /// <summary>
        /// The stylesheet <paramref name="href"/> names relative to <paramref name="location"/>, read through
        /// <paramref name="resources"/>, added to <paramref name="sheets"/> after the sheets it imports (<see cref="AddSheet"/>);
        /// its <see cref="CssStyleSheet.Location"/> is where it was read. One that cannot be read is reported and left out.
        /// </summary>
        public static void LoadSheet(string href, string location, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets)
            => LoadSheet(href, location, resources, atoms, diagnostics, sheets, 0);

        /// <summary>
        /// <paramref name="sheet"/> added to <paramref name="sheets"/> after the sheets its <c>@import</c>s name, relative to its
        /// <see cref="CssStyleSheet.Location"/>, in order, each loaded with its own imports first (CSS Cascade 4 §2), as the
        /// scoped CSS bundle of a Blazor app imports its libraries' (Hosting-Model-Plan.md HM3).
        /// </summary>
        public static void AddSheet(CssStyleSheet sheet, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets)
            => AddSheet(sheet, resources, atoms, diagnostics, sheets, 0);

        // Imports nested deeper are a cycle, which CSS leaves out: deeper ones are reported and ignored.
        private const int MaxImportDepth = 16;

        private static void LoadSheet(string href, string location, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets, int depth)
        {
            if (Text(resources, href, location, diagnostics) is not { } text)
                return;
            string at = resources.Locate(href, location);
            CssStyleSheet sheet = CssStyleSheet.Parse(text, Path.GetFileName(at), CssOrigin.Author, atoms, diagnostics, at);
            AddSheet(sheet, resources, atoms, diagnostics, sheets, depth);
        }

        private static void AddSheet(CssStyleSheet sheet, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets, int depth)
        {
            foreach (string import in sheet.Imports)
            {
                if (depth < MaxImportDepth)
                    LoadSheet(import, sheet.Location, resources, atoms, diagnostics, sheets, depth + 1);
                else
                    diagnostics.Warn(new SourceLocation(sheet.Location ?? sheet.Source, 0, 0), $"@import {import}: imports nested {MaxImportDepth} deep (a cycle?); ignored");
            }
            sheets.Add(sheet);
        }

        private static string Text(IResourcePort resources, string url, string location, Diagnostics diagnostics)
        {
            try
            {
                string text = Encoding.UTF8.GetString(resources.Load(url, location));
                return text.StartsWith('﻿') ? text[1..] : text;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
            {
                diagnostics.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"{url}: {e.Message}");
                return null;
            }
        }
    }
}
