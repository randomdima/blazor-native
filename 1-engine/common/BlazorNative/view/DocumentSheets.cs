using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;

namespace BlazorNative
{
    /// <summary>
    /// A document's style sheets, followed: the user agent's, then those its <c>style</c> and <c>link rel="stylesheet"</c>
    /// elements give (each under its <c>media</c> attribute), in tree order, in the head or the body as HTML applies them (Web-Pages-Plan.md WE11), each with its
    /// <c>@import</c>s first (<see cref="DocumentLoader.AddSheet"/>). <see cref="Refresh"/> reads them again when the sheet
    /// elements changed (Tech-Debt E16) or the port's content behind a loaded sheet did (<see cref="HostedResources"/>,
    /// Mirror-Plan.md N3), loading only what changed.
    /// </summary>
    /// <remarks>
    /// <see cref="List"/> is the list a <see cref="Style.StyleEngine"/> is made with; after a <see cref="Refresh"/> that
    /// returns true the engine is told (<see cref="Style.StyleEngine.SheetsChanged"/>), which <see cref="DocumentView"/>
    /// does for a view that follows its sheets, its faces then read again (<see cref="DocumentView.RefreshSheets"/>). A link
    /// whose sheet was parsed ahead (<see cref="DocumentLoader.PrepareSheets"/>) is taken parsed.
    /// </remarks>
    public sealed class DocumentSheets
    {
        private readonly Document _document;
        private readonly AtomTable _atoms;
        private readonly Diagnostics _diagnostics;
        private readonly string _sourceName;
        private readonly List<ElementSheet> _sheets = new List<ElementSheet>();
        private readonly List<Element> _elements = new List<Element>();
        private int _version, _elementsVersion = -1;

        /// <summary>
        /// A <c>style</c> or <c>link rel="stylesheet"</c> of the document: its text or URL when read, the sheets it gave (imports
        /// first), their content's versions then, and the locations it named that were still on their way (<see cref="FetchedResources"/>).
        /// </summary>
        private sealed class ElementSheet(Element element, string key, string media, CssStyleSheet[] sheets, int[] versions, string[] pending)
        {
            public readonly Element Element = element;
            public readonly string Key = key;
            public readonly string Media = media;
            public readonly CssStyleSheet[] Sheets = sheets;
            public readonly int[] Versions = versions;
            public readonly string[] Pending = pending;
        }

        /// <summary>
        /// The sheets <paramref name="document"/>'s head names, read through <paramref name="resources"/> relative to
        /// <paramref name="baseLocation"/>; its style elements' diagnostics named <paramref name="sourceName"/>.
        /// </summary>
        public DocumentSheets(Document document, string baseLocation, string sourceName, IResourcePort resources, Diagnostics diagnostics)
        {
            (_document, _atoms, _diagnostics, _sourceName) = (document, document.Atoms, diagnostics, sourceName);
            (BaseLocation, Resources) = (baseLocation, resources);
            List = [UserAgentStyleSheet.Parse(_atoms, diagnostics, document.Scripting)];
            _version = resources.Version;
            Read();
        }

        /// <summary>The sheets in cascade order: the user agent's, then the document's.</summary>
        public List<CssStyleSheet> List { get; }

        public string BaseLocation { get; }
        public IResourcePort Resources { get; }

        /// <summary>
        /// The document's <c>style</c> and <c>link</c> elements in tree order, looked for again only when one entered or left
        /// its tree (<see cref="Document.SheetElementsVersion"/>); a link that is not a sheet yet is kept, as its <c>rel</c> may change.
        /// </summary>
        private List<Element> Elements()
        {
            if (_elementsVersion == _document.SheetElementsVersion)
                return _elements;
            _elementsVersion = _document.SheetElementsVersion;
            _elements.Clear();
            for (Node node = _document.FirstChild; node != null; node = FlatTree.NextInShadow(node, _document))
            {
                if (node is Element { Tag: KnownAtoms.Style or KnownAtoms.Link } element)
                    _elements.Add(element);
            }
            return _elements;
        }

        /// <summary>
        /// Reads the sheets again where the sheet elements or the content behind a loaded sheet changed; whether
        /// <see cref="List"/> changed. Allocates nothing while neither did: a look at the sheet elements and the port's version.
        /// </summary>
        public bool Refresh()
        {
            int version = Resources.Version;
            bool contentChanged = version != _version;
            _version = version;
            if (!ElementsChanged() && !(contentChanged && ContentChanged()))
                return false;
            Read();
            return true;
        }

        private static bool GivesSheet(Element element)
            => element.Tag == KnownAtoms.Style || SheetKey(element) != null;

        /// <summary>A sheet element's key, its text or its URL; null for an element that gives no sheet.</summary>
        private static string SheetKey(Element element)
        {
            if (element.Tag == KnownAtoms.Style)
                return element.FirstChild switch
                {
                    null => string.Empty,
                    TextNode { NextSibling: null } only => only.Data,
                    _ => element.TextContent,
                };
            return element.Tag == KnownAtoms.Link && element.GetAttribute(KnownAtoms.Rel) == "stylesheet" ? element.GetAttribute(KnownAtoms.Href) : null;
        }

        /// <summary>Whether <see cref="SheetKey"/> would give <paramref name="key"/>, read without joining a style element's texts: every update asks.</summary>
        private static bool HasKey(Element element, string key)
        {
            if (element.Tag != KnownAtoms.Style || element.FirstChild is not TextNode { NextSibling: not null })
                return SheetKey(element) == key;
            ReadOnlySpan<char> rest = key;
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is not TextNode text)
                    return SheetKey(element) == key;
                if (!rest.StartsWith(text.Data, StringComparison.Ordinal))
                    return false;
                rest = rest[text.Data.Length..];
            }
            return rest.IsEmpty;
        }

        private static bool SameSheet(ElementSheet sheet, Element element, string key, string media)
            => sheet.Element.Tag == element.Tag && sheet.Key == key && sheet.Media == media;

        /// <summary>A sheet element's <c>media</c> attribute: its sheet applies only while it matches (a <c>print</c> sheet never).</summary>
        private static string MediaOf(Element element) => element.GetAttribute("media");

        private bool ElementsChanged()
        {
            int seen = 0;
            foreach (Element element in Elements())
            {
                if (seen < _sheets.Count && _sheets[seen].Element == element && HasKey(element, _sheets[seen].Key))
                {
                    if (_sheets[seen].Media != MediaOf(element))
                        return true;
                    seen++;
                }
                else if (GivesSheet(element))
                    return true;
            }
            return seen != _sheets.Count;
        }

        private bool ContentChanged()
        {
            foreach (ElementSheet sheet in _sheets)
            {
                if (Stale(sheet))
                    return true;
            }
            return false;
        }

        private bool Stale(ElementSheet sheet)
        {
            for (int i = 0; i < sheet.Sheets.Length; i++)
            {
                if (sheet.Sheets[i].Location is { } location && Resources.VersionOf(location) != sheet.Versions[i])
                    return true;
            }
            foreach (string location in sheet.Pending)
            {
                if (Resources.VersionOf(location) != 0)
                    return true;                                // it arrived, or failed
            }
            return false;
        }

        /// <summary>The sheets read again: those of elements unchanged since, whose content did not change, kept; the others loaded.</summary>
        private void Read()
        {
            ElementSheet[] previous = [.. _sheets];
            _sheets.Clear();
            List.RemoveRange(1, List.Count - 1);
            var loaded = new List<CssStyleSheet>();
            var pending = new List<string>();
            foreach (Element element in Elements())
            {
                if (SheetKey(element) is not { } key)
                    continue;
                string mediaText = MediaOf(element);
                ElementSheet sheet = Array.Find(previous, p => p.Element == element && p.Key == key && p.Media == mediaText && !Stale(p));
                // Another element of the same kind naming the same text or URL with the same media shares its sheets (Memory-Plan.md
                // ME8: a page may link one sheet several times). The rule index still counts each occurrence at its own place.
                ElementSheet same = sheet ?? _sheets.Find(s => SameSheet(s, element, key, mediaText)) ?? Array.Find(previous, p => SameSheet(p, element, key, mediaText) && !Stale(p));
                if (sheet == null && same != null)
                    sheet = new ElementSheet(element, key, mediaText, same.Sheets, same.Versions, same.Pending);
                if (sheet == null)
                {
                    loaded.Clear();
                    pending.Clear();
                    CssMedia media = CssMedia.ParseList(mediaText, _sourceName, _diagnostics);
                    if (element.Tag == KnownAtoms.Style)
                        DocumentLoader.AddSheet(CssStyleSheet.Parse(key, _sourceName, CssOrigin.Author, _atoms, _diagnostics, BaseLocation, media), Resources, _atoms, _diagnostics, loaded, pending);
                    else
                        DocumentLoader.LoadSheet(key, BaseLocation, Resources, _atoms, _diagnostics, loaded, pending, media);
                    sheet = new ElementSheet(element, key, mediaText, [.. loaded], [.. loaded.ConvertAll(s => s.Location is { } at ? Resources.VersionOf(at) : 0)], [.. pending]);
                }
                _sheets.Add(sheet);
                List.AddRange(sheet.Sheets);
            }
            DropBytes();
        }

        /// <summary>
        /// The linked and imported sheets' bytes are let go once every sheet is read (Memory-Plan.md ME16): while one is on
        /// its way, its arrival reads its element's sheets again, those it shares with others too.
        /// </summary>
        private void DropBytes()
        {
            if (Resources is not FetchedResources fetched || _sheets.Exists(s => s.Pending.Length > 0))
                return;
            foreach (ElementSheet sheet in _sheets)
            {
                // A style element's own sheet, the last of its, is located at the document, whose bytes are not a sheet's.
                int fetchedSheets = sheet.Element.Tag == KnownAtoms.Style ? sheet.Sheets.Length - 1 : sheet.Sheets.Length;
                for (int i = 0; i < fetchedSheets; i++)
                    fetched.DropSheet(sheet.Sheets[i].Location, sheet.Sheets[i]);
            }
        }
    }
}
