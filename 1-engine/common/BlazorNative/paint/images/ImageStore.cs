using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BlazorNative.Dom;

namespace BlazorNative.Images
{
    /// <summary>The resource port (UI-Engine-Plan.md §4.10): bytes by URL, relative to a document's location. U1 serves files.</summary>
    public interface IResourcePort
    {
        /// <summary>The resource's bytes; an exception (FileNotFoundException, IOException) when there are none.</summary>
        byte[] Load(string url, string documentLocation);

        /// <summary>Where <paramref name="url"/> is, relative to <paramref name="documentLocation"/>: the location of a document loaded from it, which its own relative URLs are relative to.</summary>
        string Locate(string url, string documentLocation) => url;

        /// <summary>
        /// Grows whenever content the port serves changes (Mirror-Plan.md N3, <see cref="BlazorNative.HostedResources"/>); 0
        /// for a port whose content never does. Read once a frame by every document that follows its sheets.
        /// </summary>
        int Version => 0;

        /// <summary>The version of the content at <paramref name="location"/> (a <see cref="Locate"/>'s result): it differs once that content changed.</summary>
        int VersionOf(string location) => 0;

        /// <summary>
        /// Whether the port loads over time, a network's (Browser-Requirements.md WR11): the engine then fetches through
        /// <see cref="FetchAsync"/> and shows a document before its images arrive (<see cref="DocumentLoader.LoadAsync"/>).
        /// False: <see cref="Load"/> is quick (files, an app's assets) and documents load whole, as before.
        /// </summary>
        bool Asynchronous => false;

        /// <summary>
        /// The resource, its response's metadata with it: returns at once, completes when its bytes have arrived, on any
        /// thread; fails with an <see cref="IOException"/> when there are none (a refused HTTP status included). By default
        /// <see cref="Load"/> on the thread pool.
        /// </summary>
        /// <param name="destination">What the engine wants it for: a port may order its requests by it (WR14).</param>
        Task<ResourceResponse> FetchAsync(string url, string documentLocation, ResourceDestination destination, CancellationToken cancellation)
            => Task.Run(() => new ResourceResponse(Locate(url, documentLocation), Load(url, documentLocation)), cancellation);

        /// <summary>The document shows the image at <paramref name="url"/> no more: a port that kept its bytes may let them go. Shown again, it is asked for again.</summary>
        void Forget(string url, string documentLocation)
        {
        }
    }

    /// <summary>file: URLs and plain paths, relative to the document's directory.</summary>
    public sealed class FileResources : IResourcePort
    {
        public byte[] Load(string url, string documentLocation) => File.ReadAllBytes(Locate(url, documentLocation));

        public string Locate(string url, string documentLocation)
        {
            string path = url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(url).LocalPath : Uri.UnescapeDataString(url);
            if (!Path.IsPathRooted(path) && documentLocation != null)
                path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(documentLocation)) ?? "", path);
            return path;
        }
    }

    /// <summary>
    /// A document's images (UI-Engine-Plan.md §4.10): each <c>img</c>'s source loaded through the resource port, or read
    /// from its <c>data:</c> URL, and decoded off the UI thread by the decoder its bytes ask for (PNG; SVG since
    /// Hosting-Model-Plan.md HM5). Layout reads an image's intrinsic size through its element; paint and the renderer refer
    /// to it by id, never by object, and the renderer draws a vector image through <see cref="SizedFor"/>.
    /// </summary>
    /// <remarks>
    /// Loaded with <c>follow</c>, the store follows the document (Hosting-Model-Plan.md HM3, Tech-Debt E16): an <c>img</c>
    /// layout asks for that it has not seen, or whose <c>src</c> changed, is loaded through the same port, and
    /// <see cref="TakeArrived"/> places it once decoded; one nothing shows any more is released after a while
    /// (<see cref="ReleaseUnused"/>). Ids only grow, so the renderer's textures stay valid.
    /// </remarks>
    public sealed partial class ImageStore
    {
        /// <summary>An element's id while its image is decoded.</summary>
        private const int Loading = -2;

        private readonly List<DecodedImage> _images = new List<DecodedImage>();
        private readonly Dictionary<Element, int> _ids = new Dictionary<Element, int>();
        private readonly Dictionary<string, int> _bySource = new Dictionary<string, int>();
        private Dictionary<(ImageStore Store, int Id), int> _adopted;
        private Dictionary<ImageStore, int> _adoptedFrom;           // each store adopted from, and its _releases when last swept
        private int _releases;                                      // grows whenever an id stops holding its image
        private readonly Dictionary<Element, string> _sourceOf = new Dictionary<Element, string>();     // the src each element's id is for
        private readonly List<(Element Element, string Source, Task<DecodedImage> Decoding)> _loading = new List<(Element, string, Task<DecodedImage>)>();
        private readonly Dictionary<string, Task<DecodedImage>> _decoding = new Dictionary<string, Task<DecodedImage>>();
        private IResourcePort _resources;                   // set while following the document
        private Document _document;                         // what an arrived background repaints
        private string _location;
        private Diagnostics _diagnostics;
        private int _pruneAt = 64;

        // Live images (Mirror-Plan.md N7): the registry the document's live img's resolve through, the id given to each
        // image seen, and the elements naming one (registered or not), laid out again when what they name changes.
        private LiveImages _live;
        private readonly Dictionary<LiveImage, int> _liveIds = new Dictionary<LiveImage, int>();
        private readonly HashSet<Element> _liveElements = new HashSet<Element>();
        private int _seenRegistrations;

        // Canvases (Web-Pages-Plan.md WE23): the id given to each laid-out canvas element's image, presented before updates.
        private readonly Dictionary<CanvasImage, int> _canvasIds = new Dictionary<CanvasImage, int>();
        private List<CanvasImage> _canvasesGone;

        // Inline svgs (SVG-Plan.md SV2): the id given to each laid-out scene's drawing, drawn when the renderer sizes it.
        private readonly Dictionary<SvgScene, int> _sceneIds = new Dictionary<SvgScene, int>();

        public int Count => _images.Count;

        /// <summary>
        /// The live images an <c>img</c> whose <c>src</c> is in their scheme (<c>bn-live:NAME</c>) shows; null for none, when
        /// such an <c>img</c> draws nothing. Set before the first layout.
        /// </summary>
        public LiveImages Live
        {
            get => _live;
            set => (_live, _seenRegistrations) = (value, value?.Registrations ?? 0);
        }

        /// <summary>The decoded image of id <paramref name="id"/>.</summary>
        public DecodedImage this[int id] => _images[id];

        /// <summary>
        /// Image <paramref name="id"/> of <paramref name="other"/> as an image of this store, added the first time it is asked
        /// for: a nested document's images, drawn by a renderer that has the host document's store (Mirror-Plan.md N1).
        /// -1 for an id <paramref name="other"/> does not have.
        /// </summary>
        public int Adopt(ImageStore other, int id)
        {
            if (other == this)
                return id;
            if (other == null || (uint)id >= (uint)other.Count)
                return -1;
            _adopted ??= new Dictionary<(ImageStore, int), int>();
            if (!_adopted.TryGetValue((other, id), out int own))
            {
                own = _images.Count;
                _images.Add(other[id]);
                _adopted.Add((other, id), own);
                (_adoptedFrom ??= new Dictionary<ImageStore, int>()).TryAdd(other, other._releases);
            }
            return own;
        }

        /// <summary>Whether a store this one adopted from has released an id since <see cref="ForgetAdoptedExcept"/> last ran.</summary>
        internal bool SourcesReleased
        {
            get
            {
                if (_adoptedFrom == null)
                    return false;
                foreach ((ImageStore store, int seen) in _adoptedFrom)
                {
                    if (store._releases != seen)
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Forgets what was adopted from stores not in <paramref name="kept"/>, or from an id its store has since released,
        /// and the rasters made of it: the frames whose documents they belong to are gone or show another. Their ids draw
        /// nothing from now on (ids only grow) and the renderer frees their textures (<see cref="TakeReleased"/>).
        /// </summary>
        /// <remarks>
        /// Without it the host's store held every store its frames ever showed, and through each its document: a browser's
        /// left pages, their scripts and compiled code included (blazor-native-browser Tech-Debt J38). An adoption of an
        /// adoption is forgotten by its released source id: the browser chrome's store kept the images its page had adopted
        /// from frames the page had left, each inline svg's scene holding its document and realm (41 of 80 realms alive in
        /// a Speedometer run, Memory-Plan §9).
        /// </remarks>
        public void ForgetAdoptedExcept(HashSet<ImageStore> kept)
        {
            if (_adopted is not { Count: > 0 })
            {
                _adoptedFrom?.Clear();
                return;
            }
            List<(ImageStore, int)> gone = null;
            foreach (((ImageStore Store, int Id) key, int own) in _adopted)
            {
                if (!kept.Contains(key.Store) || !ReferenceEquals(key.Store._images[key.Id], _images[own]))
                    (gone ??= new List<(ImageStore, int)>()).Add(key);
            }
            NoteSourcesSwept(kept);
            if (gone == null)
                return;
            foreach ((ImageStore, int) key in gone)
            {
                _adopted.Remove(key, out int own);
                Release(own);
            }
            ForgetReleasedRasters();
        }

        private void NoteSourcesSwept(HashSet<ImageStore> kept)
        {
            List<ImageStore> left = null;
            foreach (ImageStore store in _adoptedFrom.Keys)
            {
                if (!kept.Contains(store))
                    (left ??= new List<ImageStore>()).Add(store);
            }
            if (left != null)
            {
                foreach (ImageStore store in left)
                    _adoptedFrom.Remove(store);
            }
            foreach (ImageStore store in kept)
            {
                if (_adoptedFrom.ContainsKey(store))
                    _adoptedFrom[store] = store._releases;
            }
        }

        /// <summary>What a released id holds: nothing to draw.</summary>
        private static readonly DecodedImage Released = new DecodedImage(0, 0, []);
        private List<int> _released;

        private void Release(int id)
        {
            _images[id] = Released;
            _redecodable.Remove(id);
            _releases++;
            (_released ??= new List<int>()).Add(id);
        }

        /// <summary>For the renderer: moves the ids released since the last call (a gone canvas or inline svg, a live image unregistered, an adoption forgotten, an image unused for a while) into <paramref name="ids"/>, whose textures it frees.</summary>
        public bool TakeReleased(List<int> ids)
        {
            if (_released is not { Count: > 0 } released)
                return false;
            ids.AddRange(released);
            released.Clear();
            return true;
        }

        /// <summary>The image <paramref name="element"/> shows, decoded: its id; false when it has none (no source, still loading, or broken).</summary>
        /// <remarks>While the store follows the document, an element not seen, or whose <c>src</c> changed, begins loading here.</remarks>
        public bool TryGet(Element element, out int id, out DecodedImage image)
        {
            if (element != null && element.Tag == KnownAtoms.Canvas && element.Namespace == ElementNamespace.Html)
                return TryGetCanvas(element, out id, out image);
            if (element != null && LiveImages.IsLive(element.GetAttribute(KnownAtoms.Src)))
                return TryGetLive(element, out id, out image);
            if (element != null && _resources != null && (!_sourceOf.TryGetValue(element, out string loaded) || loaded != element.GetAttribute(KnownAtoms.Src)))
                Begin(element);
            if (element != null && _ids.TryGetValue(element, out id) && id >= 0)
            {
                image = _images[id];
                return true;
            }
            (id, image) = (-1, null);
            return false;
        }

        /// <summary>
        /// A live <c>img</c>'s image: the live image it names, with its size as of the last <see cref="FollowLive"/> (0 × 0
        /// before its first frame); false for a name not registered. Never loaded through the resource port.
        /// </summary>
        private bool TryGetLive(Element element, out int id, out DecodedImage image)
        {
            _liveElements.Add(element);
            if (_live?.Find(element.GetAttribute(KnownAtoms.Src)) is not { } live)
            {
                (id, image) = (-1, null);
                return false;
            }
            if (!_liveIds.TryGetValue(live, out id))
            {
                (int width, int height) = live.Size;
                id = _images.Count;
                _images.Add(new DecodedImage(width, height, []) { Live = live });
                _liveIds.Add(live, id);
            }
            image = _images[id];
            return true;
        }

        /// <summary>
        /// A canvas element's image (<see cref="CanvasImage"/>), its latest frame presented first; false for a canvas no
        /// producer drew, which shows nothing. Its size is its frame's, 0 × 0 before the first.
        /// </summary>
        private bool TryGetCanvas(Element element, out int id, out DecodedImage image)
        {
            if (CanvasImage.Find(element) is not { } canvas)
            {
                (id, image) = (-1, null);
                return false;
            }
            canvas.Present();
            if (!_canvasIds.TryGetValue(canvas, out id))
            {
                id = _images.Count;
                _images.Add(new DecodedImage(0, 0, []) { Live = canvas.Image });
                _canvasIds.Add(canvas, id);
            }
            image = _images[id];
            (image.Width, image.Height) = canvas.Image.Size;
            return true;
        }

        /// <summary>
        /// On the document's thread, before an update: each laid-out canvas whose producer drew since its last frame
        /// presents it (<see cref="CanvasImage.Present"/>), so the frame's renderer uploads it. A canvas no longer in the
        /// document is forgotten, its frame's pixels released; laid out again, it is given a new id.
        /// </summary>
        public void PresentCanvases()
        {
            if (_canvasIds.Count == 0)
            {
                ForgetScenes();
                return;
            }
            foreach ((CanvasImage canvas, int id) in _canvasIds)
            {
                if (!canvas.Element.IsConnected)
                {
                    (_canvasesGone ??= new List<CanvasImage>()).Add(canvas);
                    continue;
                }
                if (!canvas.Pending)
                    continue;
                canvas.Present();
                (_images[id].Width, _images[id].Height) = canvas.Image.Size;
            }
            ForgetScenes();
            if (_canvasesGone is not { Count: > 0 } gone)
                return;
            foreach (CanvasImage canvas in gone)
            {
                Release(_canvasIds[canvas]);
                _canvasIds.Remove(canvas);
            }
            gone.Clear();
        }

        /// <summary>The drawings of svgs no longer in the document are forgotten, their pixels released; laid out again, a scene is given a new id.</summary>
        private void ForgetScenes()
        {
            if (_sceneIds.Count == 0)
                return;
            List<SvgScene> gone = null;
            foreach ((SvgScene scene, int id) in _sceneIds)
            {
                if (!scene.Root.IsConnected)
                    (gone ??= new List<SvgScene>()).Add(scene);
            }
            if (gone == null)
                return;
            foreach (SvgScene scene in gone)
            {
                _sceneIds.Remove(scene, out int id);
                Release(id);
            }
        }

        /// <summary>
        /// On the UI thread, before an update: live images registered or removed since the last call mark every live
        /// <c>img</c> for layout, to be resolved again; a live image whose frame changed size takes the new size and marks
        /// the <c>img</c>s naming it. A frame of the same size marks nothing: the renderer uploads it (ER37). Whether any
        /// element was marked.
        /// </summary>
        public bool FollowLive()
        {
            if (_live == null)
                return false;
            bool marked = false;
            int registrations = _live.Registrations;
            if (registrations != _seenRegistrations)
            {
                _seenRegistrations = registrations;
                List<LiveImage> gone = null;
                foreach ((LiveImage live, int _) in _liveIds)
                {
                    if (!live.Registered)
                        (gone ??= new List<LiveImage>()).Add(live);
                }
                if (gone != null)
                {
                    foreach (LiveImage live in gone)
                    {
                        _liveIds.Remove(live, out int id);
                        Release(id);
                    }
                }
                _liveElements.RemoveWhere(e => !e.IsConnected);
                foreach (Element element in _liveElements)
                    element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                marked = _liveElements.Count > 0;
            }
            foreach ((LiveImage live, int id) in _liveIds)
            {
                DecodedImage image = _images[id];
                (int width, int height) = live.Size;
                if (image.Width == width && image.Height == height)
                    continue;
                (image.Width, image.Height) = (width, height);
                foreach (Element element in _liveElements)
                {
                    if (element.GetAttribute(KnownAtoms.Src) == live.Url)
                    {
                        element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                        marked = true;
                    }
                }
            }
            return marked;
        }

        /// <summary>Images begun since the load, or being decoded again, and not yet placed (<see cref="TakeArrived"/>).</summary>
        public int Pending => _loading.Count + (_backgroundLoads?.Count ?? 0) + _decodingAgain.Count;

        /// <summary>
        /// On the UI thread, before an update: places the images begun since the load whose decoding ended, each element
        /// marked for layout (a broken one reported); whether any was.
        /// </summary>
        public bool TakeArrived()
        {
            bool placed = _decodingAgain.Count > 0 && TakePixels();
            for (int i = _loading.Count - 1; i >= 0; i--)
            {
                (Element element, string source, Task<DecodedImage> decoding) = _loading[i];
                if (!decoding.IsCompleted)
                    continue;
                _loading.RemoveAt(i);
                if (_decoding.TryGetValue(source, out Task<DecodedImage> shared) && shared == decoding)
                {
                    _decoding.Remove(source);
                    _arrivals.Remove(source);
                }
                if (!_sourceOf.TryGetValue(element, out string current) || current != source)
                    continue;                                       // its src changed meanwhile: that load places it
                if (decoding.IsCompletedSuccessfully)
                    _ids[element] = Add(source, decoding.Result);
                else
                {
                    _ids[element] = -1;
                    _diagnostics?.Warn(new SourceLocation(_location ?? "(document)", 0, 0), $"image {Shorten(source)}: {decoding.Exception?.InnerException?.Message}");
                }
                element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                placed = true;
            }
            if (_backgroundLoads != null && TakeArrivedBackgrounds())
                placed = true;
            return placed;
        }

        /// <summary>Backgrounds fetched over an asynchronous port that ended: their ids set, the document repainted (a background sizes no box).</summary>
        private bool TakeArrivedBackgrounds()
        {
            bool placed = false;
            for (int i = _backgroundLoads.Count - 1; i >= 0; i--)
            {
                ((string Url, string Base) key, string source, Task<DecodedImage> decoding) = _backgroundLoads[i];
                if (!decoding.IsCompleted)
                    continue;
                _backgroundLoads.RemoveAt(i);
                if (decoding.IsCompletedSuccessfully)
                    _backgrounds[key] = Add(source, decoding.Result);
                else
                {
                    _backgrounds[key] = -1;
                    _backgroundsFrom.Diagnostics?.Warn(new SourceLocation(key.Base ?? _backgroundsFrom.Location ?? "(document)", 0, 0), $"background image {Shorten(key.Url)}: {decoding.Exception?.InnerException?.Message}");
                }
                placed = true;
            }
            if (placed)
                _document?.DocumentElement?.MarkDirty(NodeFlags.PaintDirty);
            return placed;
        }

        /// <summary>Begins loading <paramref name="element"/>'s source; one decoded already is taken at once.</summary>
        private void Begin(Element element)
        {
            if (_ids.Count >= _pruneAt)
                Prune();
            string source = element.GetAttribute(KnownAtoms.Src);
            _sourceOf[element] = source;
            if (string.IsNullOrEmpty(source))
                _ids[element] = -1;
            else if (_bySource.TryGetValue(source, out int id))
                _ids[element] = id;
            else
            {
                if (!_decoding.TryGetValue(source, out Task<DecodedImage> decoding))
                    _decoding[source] = decoding = Start(source, _location, _resources, _arrivals[source] = new Arrival());
                _ids[element] = Loading;
                _loading.Add((element, source, decoding));
            }
        }

        /// <summary>
        /// Loads and decodes <paramref name="source"/> on the thread pool: through <see cref="IResourcePort.FetchAsync"/>
        /// over an asynchronous port, else <see cref="IResourcePort.Load"/>; <see cref="Arrived"/> is called when it ends.
        /// An image whose <paramref name="arrival"/> is far from the viewport by then is not decoded yet.
        /// </summary>
        private Task<DecodedImage> Start(string source, string location, IResourcePort resources, Arrival arrival = null)
        {
            Task<DecodedImage> decoding = resources.Asynchronous && !DataUrl.Is(source)
                ? FetchAsync(source, location, resources, arrival)
                : Task.Run(() => DecodeKeeping(BytesOf(source, location, resources), arrival is { Far: true }));
            decoding.ContinueWith(static (_, store) => ((ImageStore)store).Arrived?.Invoke(), this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return decoding;
        }

        private static async Task<DecodedImage> FetchAsync(string url, string location, IResourcePort resources, Arrival arrival)
        {
            ResourceResponse response = await resources.FetchAsync(url, location, ResourceDestination.Image, CancellationToken.None).ConfigureAwait(false);
            return await Task.Run(() => DecodeKeeping(response.Body, arrival is { Far: true })).ConfigureAwait(false);
        }

        /// <summary>
        /// Called on the thread pool when an image begun after the load (<see cref="TakeArrived"/>'s) ends, decoded or
        /// broken: the host draws again soon (Browser-Requirements.md WR12). A frame's document takes its host's.
        /// </summary>
        public Action Arrived { get; set; }

        /// <summary>Whether the store follows its document (<see cref="Follow"/>, or <see cref="LoadAsync"/> with <c>follow</c>).</summary>
        public bool Following => _resources != null;

        /// <summary>
        /// Follows <paramref name="document"/> without waiting for its images (Browser-Requirements.md WR12): each
        /// <c>img</c>'s load begins now, through <paramref name="resources"/>, and is placed by <see cref="TakeArrived"/>
        /// when it ends, as those met later are; a background over an <see cref="IResourcePort.Asynchronous"/> port is
        /// fetched the first time paint asks for it and drawn once it arrived.
        /// </summary>
        public void Follow(Document document, string location, IResourcePort resources, Diagnostics diagnostics)
        {
            _backgroundsFrom = (resources, location, diagnostics);
            (_resources, _location, _diagnostics, _document) = (resources ?? throw new ArgumentNullException(nameof(resources)), location, diagnostics, document);
            Collect(document.DocumentElement);

            void Collect(Element element)
            {
                for (; element != null; element = element.NextElementSibling)
                {
                    if (element.Tag == KnownAtoms.Img && !LiveImages.IsLive(element.GetAttribute(KnownAtoms.Src)))
                        Begin(element);
                    Collect(element.FirstElementChild);
                }
            }
        }

        /// <summary>Forgets the elements no longer in a document, so removed images do not keep their elements alive.</summary>
        private void Prune()
        {
            var gone = new List<Element>();
            foreach ((Element element, int id) in _ids)
            {
                if (id != Loading && !element.IsConnected)
                    gone.Add(element);
            }
            foreach (Element element in gone)
            {
                _ids.Remove(element);
                _sourceOf.Remove(element);
            }
            _pruneAt = Math.Max(64, 2 * _ids.Count);
        }

        /// <summary>
        /// The id of the image decoded from <paramref name="source"/>, added when the store has none of that source yet:
        /// how an image other than an <c>img</c>'s joins the store (a background, Hosting-Model-Plan.md HM4), drawn by an
        /// image command with that id, its rasters made as for an <c>img</c>'s.
        /// </summary>
        public int Add(string source, DecodedImage image)
        {
            if (!_bySource.TryGetValue(source, out int id))
            {
                id = _images.Count;
                _images.Add(image);
                _bySource[source] = id;
                if (image.Encoded != null)
                    _redecodable.Add(id, new Redecodable { NearAt = Clock() });
            }
            return id;
        }

        /// <summary>
        /// Loads and decodes every <c>img</c> of <paramref name="document"/> on the thread pool (with
        /// <paramref name="follow"/>, reads its size: the first view decodes those near it, and waits); the task completes
        /// when all are done, each image's problem reported in <paramref name="diagnostics"/>. The store and the diagnostics are
        /// not to be read until it has (U1 waits for it before the first layout).
        /// </summary>
        /// <param name="follow">Whether images met later load too, through <paramref name="resources"/> (the class's remarks).</param>
        public async Task LoadAsync(Document document, string location, IResourcePort resources, Diagnostics diagnostics, bool follow = false)
        {
            _backgroundsFrom = (resources, location, diagnostics);
            _document ??= document;
            var pending = new List<(Element Element, string Source, Task<DecodedImage> Decoding)>();
            var sources = new Dictionary<string, Task<DecodedImage>>();
            Collect(document.DocumentElement);
            foreach ((Element element, string source, Task<DecodedImage> decoding) in pending)
            {
                _sourceOf[element] = source;
                try
                {
                    DecodedImage image = await decoding.ConfigureAwait(false);
                    if (!_bySource.ContainsKey(source))
                    {
                        foreach (string skipped in image.Vector?.Skipped ?? [])
                            diagnostics.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"image {Shorten(source)}: SVG {skipped} not drawn (outside the engine's subset)");
                    }
                    _ids[element] = Add(source, image);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or UriFormatException)
                {
                    _ids[element] = -1;
                    diagnostics.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"image {Shorten(source)}: {e.Message}");
                }
            }
            if (follow)
                (_resources, _location, _diagnostics, _waitsForPixels) = (resources, location, diagnostics, true);

            void Collect(Element element)
            {
                for (; element != null; element = element.NextElementSibling)
                {
                    string source = element.Tag == KnownAtoms.Img ? element.GetAttribute(KnownAtoms.Src) : null;
                    if (!string.IsNullOrEmpty(source) && !LiveImages.IsLive(source))
                    {
                        if (!sources.TryGetValue(source, out Task<DecodedImage> decoding))
                            sources[source] = decoding = Task.Run(() => follow ? DecodeKeeping(BytesOf(source, location, resources), sizeOnly: true) : Load(source, location, resources));
                        pending.Add((element, source, decoding));
                    }
                    Collect(element.FirstElementChild);
                }
            }
        }

        // What background images load through, whether or not the store follows its document: the resource port and location
        // LoadAsync was given, and where their problems go.
        private (IResourcePort Resources, string Location, Diagnostics Diagnostics) _backgroundsFrom;
        private Dictionary<(string Url, string Base), int> _backgrounds;
        private List<((string Url, string Base) Key, string Source, Task<DecodedImage> Decoding)> _backgroundLoads;

        /// <summary>
        /// The id of the image a background's <c>url()</c> names (Hosting-Model-Plan.md HM4), relative to
        /// <paramref name="baseLocation"/> (its sheet's), else to the document's: loaded through the resource port
        /// <see cref="LoadAsync"/> was given and decoded the first time it is asked for, on the caller's thread, then kept.
        /// -1 when it does not load, reported once; a store never given a port loads only <c>data:</c> URLs. Over an
        /// <see cref="IResourcePort.Asynchronous"/> port, while the store follows its document, it is fetched and decoded on the pool instead, -1 until
        /// <see cref="TakeArrived"/> places it and repaints the document (Browser-Requirements.md WR12).
        /// </summary>
        public int Background(string url, string baseLocation)
        {
            _backgrounds ??= new Dictionary<(string, string), int>();
            if (_backgrounds.TryGetValue((url, baseLocation), out int id))
                return id;
            if (LiveImages.IsLive(url))
                return _backgrounds[(url, baseLocation)] = -1;          // a live image shows in an img only (Mirror-Plan.md N7)
            (IResourcePort resources, string documentLocation, Diagnostics diagnostics) = _backgroundsFrom;
            string location = baseLocation ?? documentLocation;
            try
            {
                if (!DataUrl.Is(url) && resources == null)
                    throw new IOException("no resource port to load it through");
                string source = DataUrl.Is(url) ? url : resources.Locate(url, location);
                bool known = _bySource.ContainsKey(source);
                if (!known && !DataUrl.Is(url) && resources.Asynchronous && Following)
                {
                    (_backgroundLoads ??= new List<((string, string), string, Task<DecodedImage>)>()).Add(((url, baseLocation), source, Start(url, location, resources)));
                    return _backgrounds[(url, baseLocation)] = Loading;
                }
                DecodedImage image = known ? null : Following ? DecodeKeeping(BytesOf(url, location, resources), sizeOnly: false) : Load(url, location, resources);
                foreach (string skipped in image?.Vector?.Skipped ?? [])
                    diagnostics?.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"image {Shorten(url)}: SVG {skipped} not drawn (outside the engine's subset)");
                id = known ? _bySource[source] : Add(source, image);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or UriFormatException)
            {
                id = -1;
                diagnostics?.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"background image {Shorten(url)}: {e.Message}");
            }
            _backgrounds[(url, baseLocation)] = id;
            return id;
        }

        /// <summary>
        /// The id of an inline <c>svg</c>'s drawing (SVG-Plan.md SV2): a live image its scene sets frames on, drawn at the
        /// size the renderer asks for (<see cref="SizedFor"/>); 0 × 0 until then.
        /// </summary>
        public int SceneImage(SvgScene scene)
        {
            if (!_sceneIds.TryGetValue(scene, out int id))
            {
                id = _images.Count;
                _images.Add(new DecodedImage(0, 0, []) { Live = scene.Image, Scene = scene });
                _sceneIds.Add(scene, id);
            }
            return id;
        }

        /// <summary>A source as a diagnostic names it: a data: URL cut short.</summary>
        private static string Shorten(string source) => source.Length > 64 && DataUrl.Is(source) ? source[..64] + "…" : source;

        /// <summary>
        /// The decoder the bytes ask for: PNG, JPEG, WebP and GIF by their signatures, SVG by its markup (Hosting-Model-Plan.md
        /// HM5), whatever type the server named, as browsers sniff images.
        /// </summary>
        public static DecodedImage Decode(byte[] bytes)
        {
            if (PngDecoder.Recognises(bytes))
                return PngDecoder.Decode(bytes);
            if (JpegDecoder.Recognises(bytes))
                return JpegDecoder.Decode(bytes);
            if (WebPDecoder.Recognises(bytes))
                return WebPDecoder.Decode(bytes);
            if (GifDecoder.Recognises(bytes))
                return GifDecoder.Decode(bytes);
            if (SvgDocument.Recognises(bytes))
            {
                SvgDocument vector = SvgDocument.Parse(bytes);
                (int width, int height) = vector.NaturalSize;
                return new DecodedImage(width, height, Array.Empty<byte>()) { Vector = vector };
            }
            throw new InvalidDataException("not an image format the engine decodes (PNG, JPEG, WebP, GIF, SVG)");
        }

        /// <summary>The image at <paramref name="url"/>: a <c>data:</c> URL's own bytes, anything else through the resource port.</summary>
        public static DecodedImage Load(string url, string documentLocation, IResourcePort resources)
            => Decode(BytesOf(url, documentLocation, resources));

        private static byte[] BytesOf(string url, string documentLocation, IResourcePort resources)
            => DataUrl.Is(url) ? DataUrl.Decode(url, out _) : resources.Load(url, documentLocation);

        /// <summary>Rasters of one vector image kept at most; past them a new size is drawn from the nearest one, scaled.</summary>
        public const int MaxRastersPerImage = 8;

        /// <summary>A raster's pixels at most (64 MiB of RGBA): a larger one is made smaller and scaled up when drawn.</summary>
        public const int MaxRasterPixels = 1 << 24;

        private readonly Dictionary<(int Image, int Width, int Height), int> _rasters = new Dictionary<(int, int, int), int>();
        private readonly Dictionary<int, List<int>> _rastersOf = new Dictionary<int, List<int>>();
        private SvgRasterizer _rasterizer;
        private SvgScenePainter _scenePainter;

        /// <summary>
        /// The id to draw image <paramref name="id"/> by into <paramref name="width"/> × <paramref name="height"/> device px:
        /// the image's own for a raster; for a vector one, a raster of it at that size, made on first use and kept, so a
        /// change of size or of device pixel ratio rasterises again and a repaint does not. -1 when nothing is to be drawn.
        /// </summary>
        public int SizedFor(int id, int width, int height)
        {
            if (id >= 0 && _images[id].Scene is SvgScene scene)
            {
                scene.Render(width, height, _scenePainter ??= new SvgScenePainter());
                (_images[id].Width, _images[id].Height) = scene.Image.Size;
                return id;
            }
            if (id < 0 || _images[id].Vector is not SvgDocument vector)
                return id;
            if (width <= 0 || height <= 0)
                return -1;
            if (_rasters.TryGetValue((id, width, height), out int raster))
                return raster;
            if (!_rastersOf.TryGetValue(id, out List<int> made))
                _rastersOf[id] = made = new List<int>();
            if (made.Count >= MaxRastersPerImage)
                return Nearest(made, width, height);
            (int w, int h) = (width, height);
            if ((long)w * h > MaxRasterPixels)
            {
                double shrink = Math.Sqrt((double)MaxRasterPixels / ((long)w * h));
                (w, h) = (Math.Max(1, (int)(w * shrink)), Math.Max(1, (int)(h * shrink)));
            }
            raster = _images.Count;
            _images.Add((_rasterizer ??= new SvgRasterizer()).Rasterize(vector, w, h));
            made.Add(raster);
            _rasters[(id, width, height)] = raster;
            return raster;
        }

        private int Nearest(List<int> rasters, int width, int height)
        {
            int best = rasters[0];
            long bestDistance = long.MaxValue;
            foreach (int raster in rasters)
            {
                long distance = Math.Abs((long)_images[raster].Width - width) + Math.Abs((long)_images[raster].Height - height);
                if (distance < bestDistance)
                    (best, bestDistance) = (raster, distance);
            }
            return best;
        }
    }
}
