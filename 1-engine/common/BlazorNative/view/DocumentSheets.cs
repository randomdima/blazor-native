using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;

namespace BlazorNative
{
    /// <summary>
    /// A document's style sheets, followed: the user agent's, then those its head's <c>style</c> and
    /// <c>link rel="stylesheet"</c> elements give, in order, each with its <c>@import</c>s first (<see cref="DocumentLoader.AddSheet"/>).
    /// <see cref="Refresh"/> reads them again when the head's sheet elements changed (Tech-Debt E16) or the port's content
    /// behind a loaded sheet did (<see cref="HostedResources"/>, Mirror-Plan.md N3), loading only what changed.
    /// </summary>
    /// <remarks>
    /// <see cref="List"/> is the list a <see cref="Style.StyleEngine"/> is made with; after a <see cref="Refresh"/> that
    /// returns true the engine is told (<see cref="Style.StyleEngine.SheetsChanged"/>), which <see cref="DocumentView"/>
    /// does for a view that follows its sheets. A <c>@font-face</c> in a sheet read later is not loaded (fonts are read when
    /// the layout's text port is made).
    /// </remarks>
    public sealed class DocumentSheets
    {
        private readonly Document _document;
        private readonly AtomTable _atoms;
        private readonly Diagnostics _diagnostics;
        private readonly string _sourceName;
        private readonly List<HeadSheet> _head = new List<HeadSheet>();
        private int _version;

        /// <summary>
        /// A <c>style</c> or <c>link rel="stylesheet"</c> of the head: its text or URL when read, the sheets it gave (imports
        /// first), their content's versions then, and the locations it named that were still on their way (<see cref="FetchedResources"/>).
        /// </summary>
        private sealed class HeadSheet(Element element, string key, CssStyleSheet[] sheets, int[] versions, string[] pending)
        {
            public readonly Element Element = element;
            public readonly string Key = key;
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

        /// <summary>The sheets in cascade order: the user agent's, then the head's.</summary>
        public List<CssStyleSheet> List { get; }

        public string BaseLocation { get; }
        public IResourcePort Resources { get; }

        private Element Head => _document.DocumentElement?.FirstElementChild is { Tag: KnownAtoms.Head } head ? head : null;

        /// <summary>
        /// Reads the sheets again where the head's sheet elements or the content behind a loaded sheet changed; whether
        /// <see cref="List"/> changed. Allocates nothing while neither did: a look at the head's children and the port's version.
        /// </summary>
        public bool Refresh()
        {
            int version = Resources.Version;
            bool contentChanged = version != _version;
            _version = version;
            if (!HeadChanged() && !(contentChanged && ContentChanged()))
                return false;
            Read();
            return true;
        }

        /// <summary>A sheet element's key, its text or its URL; null for an element that gives no sheet.</summary>
        private static string SheetKey(Element element)
        {
            if (element.Tag == KnownAtoms.Style)
                return element.FirstChild is TextNode { NextSibling: null } only ? only.Data : element.TextContent;
            return element.Tag == KnownAtoms.Link && element.GetAttribute(KnownAtoms.Rel) == "stylesheet" ? element.GetAttribute(KnownAtoms.Href) : null;
        }

        private bool HeadChanged()
        {
            int seen = 0;
            for (Element element = Head?.FirstElementChild; element != null; element = element.NextElementSibling)
            {
                if (SheetKey(element) is not { } key)
                    continue;
                if (seen >= _head.Count || _head[seen].Element != element || _head[seen].Key != key)
                    return true;
                seen++;
            }
            return seen != _head.Count;
        }

        private bool ContentChanged()
        {
            foreach (HeadSheet sheet in _head)
            {
                if (Stale(sheet))
                    return true;
            }
            return false;
        }

        private bool Stale(HeadSheet sheet)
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

        /// <summary>The head's sheets read again: those of elements unchanged since, whose content did not change, kept; the others loaded.</summary>
        private void Read()
        {
            HeadSheet[] previous = [.. _head];
            _head.Clear();
            List.RemoveRange(1, List.Count - 1);
            var loaded = new List<CssStyleSheet>();
            var pending = new List<string>();
            for (Element element = Head?.FirstElementChild; element != null; element = element.NextElementSibling)
            {
                if (SheetKey(element) is not { } key)
                    continue;
                HeadSheet sheet = Array.Find(previous, p => p.Element == element && p.Key == key && !Stale(p));
                if (sheet == null)
                {
                    loaded.Clear();
                    pending.Clear();
                    if (element.Tag == KnownAtoms.Style)
                        DocumentLoader.AddSheet(CssStyleSheet.Parse(key, _sourceName, CssOrigin.Author, _atoms, _diagnostics, BaseLocation), Resources, _atoms, _diagnostics, loaded, pending);
                    else
                        DocumentLoader.LoadSheet(key, BaseLocation, Resources, _atoms, _diagnostics, loaded, pending);
                    sheet = new HeadSheet(element, key, [.. loaded], [.. loaded.ConvertAll(s => s.Location is { } at ? Resources.VersionOf(at) : 0)], [.. pending]);
                }
                _head.Add(sheet);
                List.AddRange(sheet.Sheets);
            }
        }
    }
}
