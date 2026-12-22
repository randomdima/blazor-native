using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    /// and linked sheets, in order) after the user agent's, followed as they change (<see cref="DocumentSheets"/>), its
    /// images decoded; and its frames' documents loaded the same way, relative to it (Mirror-Plan.md N1).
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
            Document document = MarkupParser.Parse(markup, Path.GetFileName(location), new AtomTable(), diagnostics);
            return document == null ? null : Load(location, document, text, resources, diagnostics);
        }

        /// <summary>
        /// <see cref="Load(string, string, ITextPort, IResourcePort, Diagnostics)"/> for a document already parsed, by
        /// whichever parser (a web page by the HTML parser, Browser-Requirements.md WR1).
        /// </summary>
        public static DocumentView Load(string location, Document document, ITextPort text, IResourcePort resources, Diagnostics diagnostics)
        {
            ArgumentNullException.ThrowIfNull(document);
            AtomTable atoms = document.Atoms;
            string name = Path.GetFileName(location);
            var sheets = new DocumentSheets(document, location, name, resources, diagnostics);
            var images = new ImageStore();
            images.LoadAsync(document, location, resources, diagnostics).GetAwaiter().GetResult();
            var view = new DocumentView(document, new StyleEngine(atoms, sheets.List, DefaultWidth, DefaultHeight, diagnostics),
                new LayoutEngine(text.ForDocument(sheets.List, location, resources, diagnostics), diagnostics) { Images = images }) { Sheets = sheets };
            view.Frames.Resolver = Resolver(location, text, resources, diagnostics);
            return view;
        }

        /// <summary>
        /// <see cref="Load"/> over an asynchronous port (Browser-Requirements.md WR11, WR12), the document shown before its
        /// images arrive: what blocks rendering in a browser is awaited (the document's sheets, their imports, the TrueType and
        /// OpenType sources of their <c>@font-face</c>s as their <c>font-display</c> says, <see cref="FaceFetches"/>), then the
        /// view is made, a face not waited for swapped in when it arrives, its images fetched and placed as they arrive (<see cref="ImageStore.Follow"/>), and sheets a later change links read when they arrive. Null, with the
        /// parser's errors, for markup the strict parser refuses. A port that is not <see cref="IResourcePort.Asynchronous"/>
        /// loads as <see cref="Load"/> does.
        /// </summary>
        /// <remarks>
        /// The view reads through <paramref name="resources"/> when it is a <see cref="FetchedResources"/>, else through one
        /// made over it (its <see cref="DocumentSheets.Resources"/>): the host cancels it when the document goes. Its
        /// <see cref="ImageStore.Arrived"/> and the port's <see cref="FetchedResources.Arrived"/> are the host's to wake on;
        /// a frame showing the view passes on its host's (<see cref="DocumentFrames"/>).
        /// </remarks>
        public static Task<DocumentView> LoadAsync(string location, string markup, ITextPort text, IResourcePort resources, Diagnostics diagnostics, CancellationToken cancellation = default)
        {
            if (!resources.Asynchronous)
                return Task.FromResult(Load(location, markup, text, resources, diagnostics));
            Document document = MarkupParser.Parse(markup, Path.GetFileName(location), new AtomTable(), diagnostics);
            return document == null ? Task.FromResult<DocumentView>(null) : LoadAsync(location, document, text, resources, diagnostics, cancellation);
        }

        /// <summary>
        /// <see cref="LoadAsync(string, string, ITextPort, IResourcePort, Diagnostics, CancellationToken)"/> for a document
        /// already parsed, or being parsed (the HTML parser's, Browser-Requirements.md WR2): the sheets awaited are those
        /// it names now; a sheet element the parser adds later is read when it arrives, as any change to the document's
        /// sheets is (<see cref="DocumentSheets"/>).
        /// </summary>
        public static async Task<DocumentView> LoadAsync(string location, Document document, ITextPort text, IResourcePort resources, Diagnostics diagnostics, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(document);
            if (!resources.Asynchronous)
                return Load(location, document, text, resources, diagnostics);
            AtomTable atoms = document.Atoms;
            string name = Path.GetFileName(location);
            FetchedResources fetched = resources as FetchedResources ?? new FetchedResources(resources);
            var sheets = new DocumentSheets(document, location, name, fetched, diagnostics);
            // Read again after the fetches settle, and once more at the end: a fetch the sheets began may have ended before
            // the first look at Pending, and a read may begin more (an import).
            do
            {
                while (fetched.Pending > 0)
                    await fetched.WhenSettled().WaitAsync(cancellation).ConfigureAwait(false);
            }
            while (sheets.Refresh() || fetched.Pending > 0);
            // A first pass over the faces begins their fetches (a source still on its way counts as one that failed), the second reads them.
            Task swapped = null;
            if (HasFontFaces(sheets.List))
            {
                text.ForDocument(sheets.List, location, fetched, new Diagnostics());
                (Task blocking, Task shortBlock, swapped) = FaceFetches(sheets.List, location, fetched);
                await blocking.WaitAsync(cancellation).ConfigureAwait(false);
                await Task.WhenAny(shortBlock, Task.Delay(ShortBlockPeriod, cancellation)).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
            }
            var images = new ImageStore();
            int facesVersion = fetched.Version;
            var view = new DocumentView(document, new StyleEngine(atoms, sheets.List, DefaultWidth, DefaultHeight, diagnostics),
                new LayoutEngine(text.ForDocument(sheets.List, location, fetched, diagnostics), diagnostics) { Images = images }) { Sheets = sheets };
            view.FacesRead(facesVersion, swapped);
            images.Follow(document, location, fetched, diagnostics);
            fetched.Arrived = () => images.Arrived?.Invoke();
            // The faces drawn with a fallback meanwhile are swapped in together, at the update the host makes when told.
            _ = swapped?.ContinueWith(static (_, f) => ((FetchedResources)f).Arrived?.Invoke(), fetched, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            view.Frames.Resolver = Resolver(location, text, fetched, diagnostics);
            return view;
        }

        // CSS Fonts 4 §4.9 recommends 100 ms or less for a short block period; Chromium waits 100 ms.
        private static readonly TimeSpan ShortBlockPeriod = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// The fetches of the faces' sources by how long the first view waits for them (CSS Fonts 4 §4.9): all of an
        /// <c>auto</c> or <c>block</c> face's; a <c>fallback</c> or <c>optional</c> face's for a short block period; none of a
        /// <c>swap</c> face's. Each task completes when its fetches have ended, arrived or failed.
        /// </summary>
        /// <remarks>
        /// A <c>fallback</c> or <c>optional</c> face that arrives later is swapped in as a <c>swap</c> face is: neither the
        /// end of a swap period nor <c>optional</c>'s "not at all" is kept (Tech-Debt E53).
        /// </remarks>
        private static (Task Blocking, Task ShortBlock, Task Swapped) FaceFetches(List<CssStyleSheet> sheets, string location, FetchedResources fetched)
        {
            List<Task> blocking = null, shortBlock = null, later = null;
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssFontFace face in sheet.FontFaces)
                {
                    foreach (CssFontSource source in face.Sources)
                    {
                        if (source.IsLocal || DataUrl.Is(source.Url) || source.Format is not (null or "truetype" or "opentype"))
                            continue;                   // what the text port reads (FontScope)
                        Task fetch = fetched.FetchAsync(source.Url, sheet.Location ?? location, ResourceDestination.Font, CancellationToken.None);
                        switch (face.Display)
                        {
                            case FontDisplay.Swap:
                                (later ??= []).Add(fetch);
                                break;
                            case FontDisplay.Fallback or FontDisplay.Optional:
                                (shortBlock ??= []).Add(fetch);
                                (later ??= []).Add(fetch);
                                break;
                            default:
                                (blocking ??= []).Add(fetch);
                                break;
                        }
                    }
                }
            }
            return (Ended(blocking), Ended(shortBlock), later == null ? null : Ended(later));
        }

        /// <summary>Completes once every task has, whether it succeeded or not.</summary>
        private static Task Ended(List<Task> tasks)
            => tasks == null ? Task.CompletedTask : Task.WhenAll(tasks).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        /// <summary>
        /// Follows <paramref name="document"/> while it is parsed and after: each <c>link rel="stylesheet"</c> without a
        /// <c>media</c> that enters its tree has its sheet fetched and parsed on the thread pool at once
        /// (<see cref="FetchedResources.PrepareSheet"/>), so that <see cref="LoadAsync(string, Document, ITextPort, IResourcePort, Diagnostics, CancellationToken)"/>
        /// over <paramref name="resources"/>, and the view's later reads, take it parsed; those in the tree now too.
        /// </summary>
        /// <remarks>
        /// Called, and the document changed, on the thread that uses its <see cref="Document.Atoms"/> (a browser's parser and
        /// scripts), which are shared while a sheet is parsed. A browser's parser meets a page's sheets before most of its
        /// scripts; parsing them meanwhile is what keeps a large sheet off the way to the first view (Web-Pages-Plan.md WE32).
        /// </remarks>
        public static void PrepareSheets(Document document, string location, FetchedResources resources)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(resources);
            document.LinkConnected = link => PrepareSheet(link, location, resources);
            for (Node node = document.FirstChild; node != null; node = FlatTree.NextInShadow(node, document))
            {
                if (node is Element { Tag: KnownAtoms.Link } link)
                    PrepareSheet(link, location, resources);
            }
        }

        private static void PrepareSheet(Element link, string location, FetchedResources resources)
        {
            if (link.GetAttribute(KnownAtoms.Rel) == "stylesheet" && link.GetAttribute(KnownAtoms.Href) is { Length: > 0 } href
                && link.GetAttribute("media") == null && link.IsConnected)
                resources.PrepareSheet(href, location, link.Document.Atoms);
        }

        private static bool HasFontFaces(List<CssStyleSheet> sheets)
        {
            foreach (CssStyleSheet sheet in sheets)
            {
                if (sheet.FontFaces.Length > 0)
                    return true;
            }
            return false;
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
            => LoadSheet(href, location, resources, atoms, diagnostics, sheets, 0, null);

        /// <summary>
        /// <see cref="LoadSheet(string, string, IResourcePort, AtomTable, Diagnostics, List{CssStyleSheet})"/>, the locations
        /// still on their way (<see cref="FetchedResources"/>) added to <paramref name="pending"/>; the sheet's own rules
        /// apply under <paramref name="media"/> (its link's <c>media</c>), its imports' as they are (Tech-Debt E37).
        /// </summary>
        internal static void LoadSheet(string href, string location, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets, List<string> pending, CssMedia media = null)
            => LoadSheet(href, location, resources, atoms, diagnostics, sheets, 0, pending, media);

        /// <summary>
        /// <paramref name="sheet"/> added to <paramref name="sheets"/> after the sheets its <c>@import</c>s name, relative to its
        /// <see cref="CssStyleSheet.Location"/>, in order, each loaded with its own imports first (CSS Cascade 4 §2), as the
        /// scoped CSS bundle of a Blazor app imports its libraries' (Hosting-Model-Plan.md HM3).
        /// </summary>
        public static void AddSheet(CssStyleSheet sheet, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets)
            => AddSheet(sheet, resources, atoms, diagnostics, sheets, 0, null);

        internal static void AddSheet(CssStyleSheet sheet, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets, List<string> pending)
            => AddSheet(sheet, resources, atoms, diagnostics, sheets, 0, pending);

        // Imports nested deeper are a cycle, which CSS leaves out: deeper ones are reported and ignored.
        private const int MaxImportDepth = 16;

        private static void LoadSheet(string href, string location, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets, int depth, List<string> pending, CssMedia media = null)
        {
            if (depth == 0 && media == null && resources is FetchedResources fetched && !DataUrl.Is(href)
                && fetched.TakeSheet(resources.Locate(href, location), diagnostics, out CssStyleSheet prepared))
            {
                AddSheet(prepared, resources, atoms, diagnostics, sheets, depth, pending);
                return;
            }
            if (Text(resources, href, location, diagnostics, pending) is not { } text)
                return;
            string at = resources.Locate(href, location);
            CssStyleSheet sheet = CssStyleSheet.Parse(text, Path.GetFileName(at), CssOrigin.Author, atoms, diagnostics, at, media);
            AddSheet(sheet, resources, atoms, diagnostics, sheets, depth, pending);
        }

        private static void AddSheet(CssStyleSheet sheet, IResourcePort resources, AtomTable atoms, Diagnostics diagnostics, List<CssStyleSheet> sheets, int depth, List<string> pending)
        {
            foreach (string import in sheet.Imports)
            {
                if (depth < MaxImportDepth)
                    LoadSheet(import, sheet.Location, resources, atoms, diagnostics, sheets, depth + 1, pending);
                else
                    diagnostics.Warn(new SourceLocation(sheet.Location ?? sheet.Source, 0, 0), $"@import {import}: imports nested {MaxImportDepth} deep (a cycle?); ignored");
            }
            sheets.Add(sheet);
        }

        /// <summary>A sheet's or a document's bytes as text: UTF-8, a byte order mark dropped.</summary>
        internal static string Decode(byte[] bytes)
        {
            string text = Encoding.UTF8.GetString(bytes);
            return text.StartsWith('﻿') ? text[1..] : text;
        }

        private static string Text(IResourcePort resources, string url, string location, Diagnostics diagnostics, List<string> pending = null)
        {
            try
            {
                return Decode(resources.Load(url, location));
            }
            catch (ResourcePendingException e)
            {
                pending?.Add(e.Location);       // not a failure: read again when it arrives
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
            {
                diagnostics.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"{url}: {e.Message}");
                return null;
            }
        }
    }
}
