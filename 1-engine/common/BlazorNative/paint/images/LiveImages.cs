using System;
using System.Collections.Generic;
using System.Threading;
using BlazorNative.Dom;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>
    /// A page's live images (Mirror-Plan.md N7, Embedding-Requirements ER37): pixels another producer writes, shown by an
    /// <c>img</c> whose <c>src</c> names one in the engine's own scheme, <c>bn-live:NAME</c> (<see cref="Url"/>). The host
    /// registers each by name through its own services (<c>UiPage.LiveImages</c>), never its components; a producer sets
    /// frames from any thread (<see cref="LiveImage.SetFrame(ReadOnlySpan{byte}, int, int, int, PixelRect)"/>), and the page
    /// is woken to draw them.
    /// </summary>
    /// <remarks>
    /// An <c>img</c> naming a name not registered draws nothing, without a diagnostic, and shows the image once it is
    /// registered and has a frame; unregistering it draws nothing again. The scheme resolves only in the engine: in a
    /// browser (a web build, the web mirror's viewers) nothing loads it. Only the page's own document resolves it: a
    /// nested document's or a guest view's <c>img</c> draws nothing.
    /// </remarks>
    public sealed class LiveImages
    {
        /// <summary>The URL scheme live images are named in.</summary>
        public const string Scheme = "bn-live";

        private const string Prefix = Scheme + ":";
        private const int MaxNameLength = 128;

        private readonly Dictionary<string, LiveImage> _byUrl = new Dictionary<string, LiveImage>(StringComparer.Ordinal);
        private readonly Lock _lock = new Lock();
        private readonly Action _wake;
        private int _registrations, _pending;

        /// <param name="wake">Called from the producer's thread when a frame arrives and none was pending: wakes the page's loop (<c>UiPage.Wake</c>).</param>
        public LiveImages(Action wake = null) => _wake = wake;

        /// <summary>The URL an <c>img</c> shows live image <paramref name="name"/> by: <c>bn-live:NAME</c>.</summary>
        /// <exception cref="ArgumentException">A name empty, longer than 128 characters, or of characters other than ASCII letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.</exception>
        public static string Url(string name)
        {
            CheckName(name, "a live image");
            return Prefix + name;
        }

        /// <summary>A name in an engine scheme (<c>bn-live:</c>, <c>bn-cursor:</c>): 1 to 128 ASCII letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.</summary>
        internal static void CheckName(string name, string what)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                throw new ArgumentException($"{what}'s name is 1 to 128 characters", nameof(name));
            foreach (char c in name)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                    throw new ArgumentException($"{what}'s name is ASCII letters, digits, '-', '_' and '.': '{name}'", nameof(name));
            }
        }

        /// <summary>Whether <paramref name="url"/> is in the live images' scheme, registered or not.</summary>
        public static bool IsLive(string url) => url != null && url.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>A new live image named <paramref name="name"/>, without a frame until one is set.</summary>
        /// <exception cref="InvalidOperationException">The name is registered already.</exception>
        public LiveImage Register(string name)
        {
            string url = Url(name);
            var image = new LiveImage(this, name, url);
            lock (_lock)
            {
                if (!_byUrl.TryAdd(url, image))
                    throw new InvalidOperationException($"a live image named '{name}' is registered already");
                _registrations++;
            }
            Changed();
            return image;
        }

        /// <summary>
        /// Removes live image <paramref name="name"/>: an <c>img</c> naming it draws nothing from the next frame, and a GPU
        /// frame no renderer took yet is released now. False when none was registered.
        /// </summary>
        public bool Unregister(string name)
        {
            string url = Url(name);
            LiveImage image;
            lock (_lock)
            {
                if (!_byUrl.Remove(url, out image))
                    return false;
                image.Registered = false;
                _registrations++;
            }
            image.ReleasePending();
            Changed();
            return true;
        }

        /// <summary>The live image registered at <paramref name="url"/> (<c>bn-live:NAME</c>); null when none is.</summary>
        public LiveImage Find(string url)
        {
            lock (_lock)
                return _byUrl.GetValueOrDefault(url);
        }

        /// <summary>Grows with each registration and removal: the page resolves its live <c>img</c>s again when it changed.</summary>
        public int Registrations => Volatile.Read(ref _registrations);

        /// <summary>Whether a frame or a registration arrived since the page last took them (<see cref="TakePending"/>): the host's loop draws soon.</summary>
        public bool Pending => Volatile.Read(ref _pending) != 0;

        /// <summary>On the UI thread, before an update: whether anything arrived since the last call.</summary>
        public bool TakePending() => Interlocked.Exchange(ref _pending, 0) != 0;

        /// <summary>A frame or registration arrived: the page is woken once until it takes it.</summary>
        internal void Changed()
        {
            if (Interlocked.Exchange(ref _pending, 1) == 0)
                _wake?.Invoke();
        }
    }

    /// <summary>
    /// What a renderer copies a live image's changed pixels into (<see cref="LiveImage.Read"/>): rows of
    /// <paramref name="changed"/>'s width, in the image's format, one after another.
    /// </summary>
    public interface ILiveImageTarget
    {
        /// <summary>
        /// Room for <paramref name="changed"/>'s rows of an image of <paramref name="width"/> × <paramref name="height"/>;
        /// the target may widen <paramref name="changed"/> (to the whole image, for a texture made anew).
        /// </summary>
        Span<byte> Rows(int width, int height, ref PixelRect changed);
    }

    /// <summary>The rows of a live image's frames (<see cref="LiveImage.Format"/>): four bytes a pixel.</summary>
    public enum LiveFrameFormat : byte
    {
        /// <summary>Blue, green, red and one byte ignored: opaque (<see cref="LiveImages"/>' frames).</summary>
        B8G8R8X8,

        /// <summary>Red, green, blue and alpha, the colours premultiplied by alpha: translucent (a canvas's, <see cref="CanvasImage"/>).</summary>
        PremultipliedRgba,
    }

    /// <summary>A GPU frame's pixel format (<see cref="LiveGpuFrame"/>): four bytes a pixel, the fourth ignored. The values are <c>VkFormat</c>'s.</summary>
    public enum LiveGpuFormat
    {
        /// <summary><c>VK_FORMAT_B8G8R8A8_UNORM</c>, alpha ignored: the rows' format.</summary>
        B8G8R8X8 = 44,

        /// <summary><c>VK_FORMAT_R8G8B8A8_UNORM</c>, alpha ignored.</summary>
        R8G8B8X8 = 37,
    }

    /// <summary>The layout a GPU frame's image is in once its fence signalled (<see cref="LiveGpuFrame"/>). The values are <c>VkImageLayout</c>'s.</summary>
    public enum LiveGpuLayout
    {
        General = 1,
        ColorAttachment = 2,
        ShaderReadOnly = 5,
        TransferSource = 6,
        PresentSource = 1000001002,
    }

    /// <summary>
    /// A live image's frame as an image on the GPU (Mirror-Plan.md N8, Embedding-Requirements ER38), sampled in place by the
    /// renderer: no copy. Handles are the renderer's device's (<see cref="Device"/>, a <c>VkDevice</c>): a host whose
    /// producer renders on another device imports the producer's memory and fence into it first.
    /// </summary>
    /// <param name="Device">The <c>VkDevice</c> <paramref name="Image"/> and <paramref name="AcquireFence"/> belong to. A renderer on another device takes the frame and releases it unread.</param>
    /// <param name="Image">A 2D <c>VkImage</c> of one level and one layer, made with <c>VK_IMAGE_USAGE_SAMPLED_BIT</c>, usable on the renderer's queue family.</param>
    /// <param name="AcquireFence">A <c>VkFence</c> the producer's rendering of the image signals; the renderer reads the image only once it has. 0: ready now.</param>
    /// <param name="Layout">The image's layout once the fence signalled. Sampled in place when <see cref="LiveGpuLayout.General"/> or <see cref="LiveGpuLayout.ShaderReadOnly"/>; otherwise the renderer moves it to <c>SHADER_READ_ONLY_OPTIMAL</c>, its content kept, and it is released in that layout.</param>
    public readonly record struct LiveGpuFrame(nint Device, ulong Image, int Width, int Height, ulong AcquireFence = 0,
        LiveGpuFormat Format = LiveGpuFormat.B8G8R8X8, LiveGpuLayout Layout = LiveGpuLayout.ShaderReadOnly);

    /// <summary>
    /// One live image (<see cref="LiveImages"/>): the latest frame a producer set, kept in the engine's own buffer, and its
    /// version. Its natural size is its frame's size in device px, so at a device pixel ratio of 2 a 1280 × 800 frame is
    /// 640 × 400 CSS px, drawn one texel to a device pixel; CSS sizes the <c>img</c> as any other.
    /// </summary>
    /// <remarks>
    /// <para>Frames are B8G8R8X8: four bytes a pixel, blue, green, red and one ignored (a little-endian <c>0xXXRRGGBB</c>
    /// word, Vulkan's <c>B8G8R8A8</c> with alpha ignored); the image is opaque. A canvas's (<see cref="CanvasImage"/>) are
    /// <see cref="LiveFrameFormat.PremultipliedRgba"/> instead, and translucent.</para>
    /// <para>Setting a frame copies the changed rectangle into the engine's buffer under the image's lock, which a renderer
    /// holds only while it copies the rectangles changed since its upload into its staging; the producer never waits for a
    /// frame, a layout or the GPU. The buffer is allocated when the frame grows past it, never per frame.</para>
    /// <para>A frame may instead be an image on the GPU (<see cref="SetFrame(in LiveGpuFrame)"/>, Mirror-Plan.md N8),
    /// sampled in place and given back through <see cref="Released"/>. The newest wins: a GPU frame no renderer took yet is
    /// released, unread, when another frame replaces it. A renderer takes the newest once its fence signalled, and releases
    /// each frame it took once the GPU finished every frame of its own that read it, in whatever order those finish.</para>
    /// </remarks>
    public sealed class LiveImage
    {
        /// <summary>The longest side a frame may have, in pixels.</summary>
        public const int MaxSide = 16384;

        private const int BytesPerPixel = 4;

        private readonly LiveImages _owner;                         // null for a canvas's, which marks its element instead
        private readonly Lock _lock = new Lock();
        private byte[] _pixels = [];                                // _width × _height, rows packed
        private int _width, _height, _version;
        private long _size;                                         // _width << 32 | _height, read without the lock
        private int _changedSince;                                  // the version a reader last took; _changed is what changed after it
        private PixelRect _changed;
        private volatile bool _registered = true;
        private volatile bool _onGpu;                               // the latest frame is a GPU frame, not _pixels
        private LiveGpuFrame _pending;                              // the newest GPU frame no renderer took; _pendingVersion 0 for none
        private int _pendingVersion;

        internal LiveImage(LiveImages owner, string name, string url, LiveFrameFormat format = LiveFrameFormat.B8G8R8X8)
            => (_owner, Name, Url, Format) = (owner, name, url, format);

        /// <summary>The layout of the rows <see cref="SetFrame(ReadOnlySpan{byte}, int, int, int, PixelRect)"/> takes and <see cref="Read"/> gives.</summary>
        public LiveFrameFormat Format { get; }

        public string Name { get; }

        /// <summary>What an <c>img</c>'s <c>src</c> names it by: <c>bn-live:NAME</c>.</summary>
        public string Url { get; }

        /// <summary>False once unregistered: its frames are still taken, and shown nowhere.</summary>
        public bool Registered
        {
            get => _registered;
            internal set => _registered = value;
        }

        /// <summary>The latest frame's version: 0 before the first, then one more with each frame set.</summary>
        public int Version => Volatile.Read(ref _version);

        /// <summary>The latest frame's size in pixels; 0 × 0 before the first.</summary>
        public (int Width, int Height) Size
        {
            get
            {
                long size = Volatile.Read(ref _size);
                return ((int)(size >> 32), (int)size);
            }
        }

        /// <summary>A whole new frame (<see cref="SetFrame(ReadOnlySpan{byte}, int, int, int, PixelRect)"/>); its version.</summary>
        public int SetFrame(ReadOnlySpan<byte> rows, int width, int height, int stride)
            => SetFrame(rows, width, height, stride, new PixelRect(0, 0, width, height));

        /// <summary>
        /// From any thread: the frame in <paramref name="rows"/> (in its <see cref="Format"/>, <paramref name="stride"/> bytes from one row to
        /// the next) is shown from the page's next frame; only <paramref name="changed"/> differs from the frame before,
        /// so only it is copied and uploaded. A frame of another size is taken whole and lays the page out again. Returns
        /// its version.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">A side outside 1 to <see cref="MaxSide"/>, or a stride under a row's bytes.</exception>
        /// <exception cref="ArgumentException"><paramref name="rows"/> is shorter than the frame.</exception>
        public int SetFrame(ReadOnlySpan<byte> rows, int width, int height, int stride, PixelRect changed)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaxSide);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxSide);
            ArgumentOutOfRangeException.ThrowIfLessThan(stride, width * BytesPerPixel);
            if (rows.Length < (long)(height - 1) * stride + width * BytesPerPixel)
                throw new ArgumentException($"{rows.Length} bytes are fewer than a {width} × {height} frame's rows of stride {stride}", nameof(rows));
            int version;
            LiveGpuFrame replaced;
            int replacedVersion;
            lock (_lock)
            {
                (replaced, replacedVersion) = TakePendingLocked();
                PixelRect whole = new PixelRect(0, 0, width, height);
                if (width != _width || height != _height || _onGpu)
                {
                    int bytes = width * height * BytesPerPixel;
                    if (_pixels.Length < bytes)
                        _pixels = new byte[bytes];
                    (_width, _height) = (width, height);
                    Volatile.Write(ref _size, (long)width << 32 | (uint)height);
                    // After GPU frames the buffer holds an older frame: these rows are taken whole.
                    changed = whole;
                    _onGpu = false;
                }
                else
                    changed = Intersect(changed, whole);
                int rowBytes = changed.Width * BytesPerPixel;
                Span<byte> pixels = _pixels;
                for (int y = changed.Y; y < changed.Bottom; y++)
                    rows.Slice(y * stride + changed.X * BytesPerPixel, rowBytes).CopyTo(pixels.Slice((y * width + changed.X) * BytesPerPixel));
                _changed = Union(_changed, changed);
                version = _version + 1;
                Volatile.Write(ref _version, version);
            }
            if (replacedVersion != 0)
                Released?.Invoke(replaced);
            if (_registered)
                _owner?.Changed();
            return version;
        }

        /// <summary>
        /// For a producer on the renderer's own thread (an inline svg's scene): the buffer of <paramref name="width"/> ×
        /// <paramref name="height"/> packed rows it draws its next frame into, holding the frame before where that was of this
        /// size; then <see cref="Drawn"/>. It keeps no pixels of its own (Memory-Plan.md ME14).
        /// </summary>
        internal byte[] Draw(int width, int height)
        {
            lock (_lock)
            {
                int bytes = width * height * BytesPerPixel;
                if (_pixels.Length < bytes)
                    _pixels = new byte[bytes];
                return _pixels;
            }
        }

        /// <summary>The frame drawn into <see cref="Draw"/>'s buffer is shown; only <paramref name="changed"/> differs from the one before, unless the size does.</summary>
        internal void Drawn(int width, int height, PixelRect changed)
        {
            lock (_lock)
            {
                if (width != _width || height != _height)
                {
                    (_width, _height) = (width, height);
                    Volatile.Write(ref _size, (long)width << 32 | (uint)height);
                    changed = new PixelRect(0, 0, width, height);
                }
                _changed = Union(_changed, changed);
                Volatile.Write(ref _version, _version + 1);
            }
        }

        /// <summary>
        /// From any thread: <paramref name="frame"/>, an image on the GPU, is shown from the first frame the page draws once
        /// its fence signalled, sampled in place. The image is the engine's until <see cref="Released"/> gives it back. A GPU
        /// frame given before and not yet taken by a renderer is released now; to an image no longer registered,
        /// <paramref name="frame"/> itself is. Returns its version.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">A side outside 1 to <see cref="MaxSide"/>, or a format not of <see cref="LiveGpuFormat"/>.</exception>
        /// <exception cref="ArgumentException">No device or no image.</exception>
        public int SetFrame(in LiveGpuFrame frame)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(frame.Width, 1, nameof(frame));
            ArgumentOutOfRangeException.ThrowIfLessThan(frame.Height, 1, nameof(frame));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(frame.Width, MaxSide, nameof(frame));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(frame.Height, MaxSide, nameof(frame));
            if (frame.Format is not (LiveGpuFormat.B8G8R8X8 or LiveGpuFormat.R8G8B8X8))
                throw new ArgumentOutOfRangeException(nameof(frame), frame.Format, "a GPU frame's format is B8G8R8X8 or R8G8B8X8");
            if (frame.Device == 0 || frame.Image == 0)
                throw new ArgumentException("a GPU frame names its device and its image", nameof(frame));
            int version;
            bool registered;
            LiveGpuFrame replaced;
            int replacedVersion;
            lock (_lock)
            {
                // Read under the lock: Unregister clears it, then releases what is pending under the lock.
                registered = _registered;
                (replaced, replacedVersion) = TakePendingLocked();
                (_width, _height) = (frame.Width, frame.Height);
                Volatile.Write(ref _size, (long)frame.Width << 32 | (uint)frame.Height);
                _onGpu = true;
                (_changedSince, _changed) = (0, default);
                version = _version + 1;
                if (registered)
                    (_pending, _pendingVersion) = (frame, version);
                Volatile.Write(ref _version, version);
            }
            if (replacedVersion != 0)
                Released?.Invoke(replaced);
            if (registered)
                _owner?.Changed();
            else
                Released?.Invoke(frame);
            return version;
        }

        /// <summary>
        /// A GPU frame given back (<see cref="SetFrame(in LiveGpuFrame)"/>): the engine reads it no more, and its producer
        /// may render into the image again. Raised on the renderer's thread once the GPU finished the last of the renderer's
        /// frames that read it, which may come after a newer frame's release; on the thread of a <c>SetFrame</c> or
        /// <c>Unregister</c> that replaced or dropped a frame no renderer took. A handler is quick and never throws.
        /// </summary>
        public event Action<LiveGpuFrame> Released;

        /// <summary>Whether the latest frame is a GPU frame (<see cref="SetFrame(in LiveGpuFrame)"/>): a renderer takes it by <see cref="TakeGpuFrame"/>, not by <see cref="Read"/>.</summary>
        public bool OnGpu => _onGpu;

        /// <summary>For a renderer: the newest GPU frame no renderer took yet, and its version; 0 when there is none.</summary>
        public int PendingGpuFrame(out LiveGpuFrame frame)
        {
            lock (_lock)
            {
                frame = _pending;
                return _pendingVersion;
            }
        }

        /// <summary>
        /// For a renderer, once the frame's fence signalled: takes GPU frame <paramref name="version"/>
        /// (<see cref="PendingGpuFrame"/>), which the renderer then releases (<see cref="Release"/>). False when a newer frame
        /// replaced it meanwhile, which released it.
        /// </summary>
        public bool TakeGpuFrame(int version)
        {
            lock (_lock)
            {
                if (version == 0 || version != _pendingVersion)
                    return false;
                (_pending, _pendingVersion) = (default, 0);
                return true;
            }
        }

        /// <summary>For a renderer: gives back a GPU frame it took (<see cref="Released"/>).</summary>
        public void Release(in LiveGpuFrame frame) => Released?.Invoke(frame);

        /// <summary>Releases a GPU frame no renderer took: the image was unregistered.</summary>
        internal void ReleasePending()
        {
            LiveGpuFrame frame;
            int version;
            lock (_lock)
                (frame, version) = TakePendingLocked();
            if (version != 0)
                Released?.Invoke(frame);
        }

        private (LiveGpuFrame Frame, int Version) TakePendingLocked()
        {
            (LiveGpuFrame frame, int version) = (_pending, _pendingVersion);
            (_pending, _pendingVersion) = (default, 0);
            return (frame, version);
        }

        /// <summary>
        /// For a renderer, on its thread: when the frame is newer than <paramref name="uploaded"/> (a version this image
        /// gave), copies into <paramref name="target"/> what changed since, the whole frame when <paramref name="uploaded"/>
        /// is not the version last read (another reader's, or none). Returns the latest version; 0 while there is no frame.
        /// Copies nothing while the latest frame is on the GPU (<see cref="OnGpu"/>).
        /// </summary>
        public int Read(int uploaded, ILiveImageTarget target)
        {
            lock (_lock)
            {
                if (_version == 0 || _version == uploaded || _onGpu)
                    return _version;
                PixelRect changed = uploaded != 0 && uploaded == _changedSince ? _changed : new PixelRect(0, 0, _width, _height);
                Span<byte> into = target.Rows(_width, _height, ref changed);
                int rowBytes = changed.Width * BytesPerPixel;
                ReadOnlySpan<byte> pixels = _pixels;
                for (int row = 0; row < changed.Height; row++)
                    pixels.Slice(((changed.Y + row) * _width + changed.X) * BytesPerPixel, rowBytes).CopyTo(into.Slice(row * rowBytes));
                (_changedSince, _changed) = (_version, default);
                return _version;
            }
        }

        private static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y), right = Math.Min(a.Right, b.Right), bottom = Math.Min(a.Bottom, b.Bottom);
            return right > x && bottom > y ? new PixelRect(x, y, right - x, bottom - y) : default;
        }

        private static PixelRect Union(PixelRect a, PixelRect b)
        {
            if (a.Width <= 0 || a.Height <= 0)
                return b;
            if (b.Width <= 0 || b.Height <= 0)
                return a;
            int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
            return new PixelRect(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
        }
    }
    /// <summary>
    /// The bitmap a <c>canvas</c> element shows (Web-Pages-Plan.md WE23, Browser-Requirements WR45): a translucent live image
    /// (<see cref="LiveFrameFormat.PremultipliedRgba"/>) its producer, a 2D context, presents frames into. The element is a
    /// replaced box sized by its <c>width</c> and <c>height</c> attributes (300 × 150 by default) in CSS px, drawing the
    /// latest frame stretched to its content box; without a frame it shows nothing, as a canvas no context drew.
    /// </summary>
    /// <remarks>
    /// The producer draws into its own pixels and calls <see cref="Invalidate"/>, which marks the element for paint; the
    /// document then calls <see cref="Present"/> on its thread before its next update, and the producer sets its frame there,
    /// so many drawing calls between two frames cost one copy of what they changed. Only the element's own document draws
    /// it: a mirrored view of the document (Mirror-Plan.md N5) carries no canvas pixels (Tech-Debt E40).
    /// </remarks>
    public sealed class CanvasImage
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Element, CanvasImage> ByElement = new System.Runtime.CompilerServices.ConditionalWeakTable<Element, CanvasImage>();

        private int _pending;

        private CanvasImage(Element element)
        {
            Element = element;
            Image = new LiveImage(null, "canvas", "", LiveFrameFormat.PremultipliedRgba);
        }

        /// <summary>The canvas image of <paramref name="canvas"/>, made the first time a producer asks.</summary>
        public static CanvasImage Of(Element canvas)
        {
            ArgumentNullException.ThrowIfNull(canvas);
            return ByElement.GetValue(canvas, static e => new CanvasImage(e));
        }

        /// <summary>The canvas image of <paramref name="canvas"/> if a producer made one; null otherwise.</summary>
        public static CanvasImage Find(Element canvas) => canvas != null && ByElement.TryGetValue(canvas, out CanvasImage image) ? image : null;

        public Element Element { get; }

        /// <summary>The frames shown: premultiplied RGBA, the canvas's bitmap at its size in pixels.</summary>
        public LiveImage Image { get; }

        /// <summary>
        /// The producer's: called on the document's thread before an update after <see cref="Invalidate"/>, to set the frame
        /// (<see cref="LiveImage.SetFrame(ReadOnlySpan{byte}, int, int, int, PixelRect)"/>) from what it drew.
        /// </summary>
        public Action Presenting { get; set; }

        /// <summary>From the producer after drawing: the element is painted again, its frame presented first. Cheap when repeated before then.</summary>
        public void Invalidate()
        {
            if (Interlocked.Exchange(ref _pending, 1) == 0)
                Element.MarkDirty(NodeFlags.PaintDirty);
        }

        /// <summary>From the producer when its bitmap changed size: the element is laid out again.</summary>
        public void Resized()
        {
            Interlocked.Exchange(ref _pending, 1);
            Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
        }

        /// <summary>Whether the producer drew since its last frame.</summary>
        public bool Pending => Volatile.Read(ref _pending) != 0;

        /// <summary>On the document's thread before an update: the producer sets its frame if it drew since the last.</summary>
        public void Present()
        {
            if (Interlocked.Exchange(ref _pending, 0) != 0)
                Presenting?.Invoke();
        }
    }
}
