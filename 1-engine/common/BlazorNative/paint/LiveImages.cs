using System;
using System.Collections.Generic;
using System.Threading;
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

        /// <summary>Removes live image <paramref name="name"/>: an <c>img</c> naming it draws nothing from the next frame. False when none was registered.</summary>
        public bool Unregister(string name)
        {
            string url = Url(name);
            lock (_lock)
            {
                if (!_byUrl.Remove(url, out LiveImage image))
                    return false;
                image.Registered = false;
                _registrations++;
            }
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
    /// <paramref name="changed"/>'s width, B8G8R8X8, one after another.
    /// </summary>
    public interface ILiveImageTarget
    {
        /// <summary>
        /// Room for <paramref name="changed"/>'s rows of an image of <paramref name="width"/> × <paramref name="height"/>;
        /// the target may widen <paramref name="changed"/> (to the whole image, for a texture made anew).
        /// </summary>
        Span<byte> Rows(int width, int height, ref PixelRect changed);
    }

    /// <summary>
    /// One live image (<see cref="LiveImages"/>): the latest frame a producer set, kept in the engine's own buffer, and its
    /// version. Its natural size is its frame's size in device px, so at a device pixel ratio of 2 a 1280 × 800 frame is
    /// 640 × 400 CSS px, drawn one texel to a device pixel; CSS sizes the <c>img</c> as any other.
    /// </summary>
    /// <remarks>
    /// <para>Frames are B8G8R8X8: four bytes a pixel, blue, green, red and one ignored (a little-endian <c>0xXXRRGGBB</c>
    /// word, Vulkan's <c>B8G8R8A8</c> with alpha ignored); the image is opaque.</para>
    /// <para>Setting a frame copies the changed rectangle into the engine's buffer under the image's lock, which a renderer
    /// holds only while it copies the rectangles changed since its upload into its staging; the producer never waits for a
    /// frame, a layout or the GPU. The buffer is allocated when the frame grows past it, never per frame.</para>
    /// <para>A source that hands the GPU's own image instead of rows (Mirror-Plan.md N8) is planned behind the same name and
    /// <c>img</c>.</para>
    /// </remarks>
    public sealed class LiveImage
    {
        /// <summary>The longest side a frame may have, in pixels.</summary>
        public const int MaxSide = 16384;

        private const int BytesPerPixel = 4;

        private readonly LiveImages _owner;
        private readonly Lock _lock = new Lock();
        private byte[] _pixels = [];                                // _width × _height, rows packed
        private int _width, _height, _version;
        private long _size;                                         // _width << 32 | _height, read without the lock
        private int _changedSince;                                  // the version a reader last took; _changed is what changed after it
        private PixelRect _changed;
        private volatile bool _registered = true;

        internal LiveImage(LiveImages owner, string name, string url) => (_owner, Name, Url) = (owner, name, url);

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
        /// From any thread: the frame in <paramref name="rows"/> (B8G8R8X8, <paramref name="stride"/> bytes from one row to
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
            lock (_lock)
            {
                PixelRect whole = new PixelRect(0, 0, width, height);
                if (width != _width || height != _height)
                {
                    int bytes = width * height * BytesPerPixel;
                    if (_pixels.Length < bytes)
                        _pixels = new byte[bytes];
                    (_width, _height) = (width, height);
                    Volatile.Write(ref _size, (long)width << 32 | (uint)height);
                    changed = whole;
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
            if (_registered)
                _owner.Changed();
            return version;
        }

        /// <summary>
        /// For a renderer, on its thread: when the frame is newer than <paramref name="uploaded"/> (a version this image
        /// gave), copies into <paramref name="target"/> what changed since, the whole frame when <paramref name="uploaded"/>
        /// is not the version last read (another reader's, or none). Returns the latest version; 0 while there is no frame.
        /// </summary>
        public int Read(int uploaded, ILiveImageTarget target)
        {
            lock (_lock)
            {
                if (_version == 0 || _version == uploaded)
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
}
