using System;
using System.Collections.Generic;
using System.Threading;
using BlazorNative.Css;

namespace BlazorNative.Images
{
    /// <summary>
    /// A pointer image the host gives (Mirror-Plan.md N9): 0xAARRGGBB pixels with straight alpha, rows top down, the hot
    /// spot the pixel that points, drawn for device pixel ratio <see cref="Scale"/>. Immutable, so a platform may keep and
    /// convert one instance once.
    /// </summary>
    /// <remarks>
    /// The ratio is the producer's, as Wayland's buffer scale and Windows' per-monitor cursors have it: an app draws its
    /// shape crisply at the ratio it renders at, and the platform scales it to the display's as it scales its keyword
    /// cursors. A platform shows sizes up to its own limit and makes a larger image smaller.
    /// </remarks>
    public sealed class CursorImage
    {
        /// <summary>The largest side accepted, in device px (Chromium takes CSS cursors up to 128 CSS px, at ratio 2 256).</summary>
        public const int MaxSize = 256;

        private readonly uint[] _pixels;

        /// <param name="scale">The device pixel ratio the pixels were drawn for: 1 for one pixel per CSS px, 2 for four.</param>
        public CursorImage(int width, int height, int hotX, int hotY, ReadOnlySpan<uint> pixels, float scale = 1)
        {
            if (!(scale > 0) || float.IsInfinity(scale))
                throw new ArgumentOutOfRangeException(nameof(scale), scale, "a cursor's ratio is positive");
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaxSize);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxSize);
            if ((uint)hotX >= (uint)width || (uint)hotY >= (uint)height)
                throw new ArgumentOutOfRangeException(nameof(hotX), "the hot spot is outside the image");
            if (pixels.Length != width * height)
                throw new ArgumentException($"{width}x{height} needs {width * height} pixels, not {pixels.Length}", nameof(pixels));
            (Width, Height, HotX, HotY, Scale) = (width, height, hotX, hotY, scale);
            _pixels = pixels.ToArray();
        }

        private CursorImage(CursorImage shape, int hotX, int hotY)
        {
            (Width, Height, HotX, HotY, Scale) = (shape.Width, shape.Height, hotX, hotY, shape.Scale);
            _pixels = shape._pixels;
        }

        private CursorImage() => (_pixels, Scale) = ([], 1);

        /// <summary>No pointer drawn: what the platform shows for <c>cursor: none</c>.</summary>
        public static CursorImage Hidden { get; } = new CursorImage();

        public int Width { get; }
        public int Height { get; }
        public int HotX { get; }
        public int HotY { get; }
        public ReadOnlySpan<uint> Pixels => _pixels;

        /// <summary>The device pixel ratio the pixels were drawn for.</summary>
        public float Scale { get; }

        /// <summary>
        /// This shape with the hot spot a page wrote after its URL (<c>url(…) x y</c>), in the image's CSS px: times
        /// <see cref="Scale"/>, clamped into the image. This instance when that is its own hot spot.
        /// </summary>
        public CursorImage WithHotSpot(float x, float y)
        {
            if (this == Hidden)
                return this;
            int hotX = Math.Clamp((int)MathF.Round(x * Scale), 0, Width - 1), hotY = Math.Clamp((int)MathF.Round(y * Scale), 0, Height - 1);
            return hotX == HotX && hotY == HotY ? this : new CursorImage(this, hotX, hotY);
        }
    }

    /// <summary>
    /// A page's cursor images (Mirror-Plan.md N9, Embedding-Requirements ER39): pointer shapes the host sets by name from
    /// its own services (<c>UiPage.CursorImages</c>), never its components, shown where an element's <c>cursor</c> names
    /// one in the engine's scheme, <c>cursor: url(bn-cursor:NAME), auto</c> (<see cref="Url"/>). Set and removed from any
    /// thread; each change wakes the page, whose input shows the new shape at once if the pointer is over such an element.
    /// </summary>
    /// <remarks>
    /// The hot spot is the image's own unless the page writes one after the URL, as CSS UI 4 §5.1 has it for a cursor file
    /// that defines one. A name not set, or removed, falls to the next image and then to the keyword, as an image that fails
    /// to load does; so does any URL outside the scheme, and in a browser (a web build, the web mirror's viewers) every one
    /// falls to the keyword. Any document of the page resolves the names, its frames' included.
    /// </remarks>
    public sealed class CursorImages
    {
        /// <summary>The URL scheme cursor images are named in.</summary>
        public const string Scheme = "bn-cursor";

        private const string Prefix = Scheme + ":";

        private readonly Dictionary<string, CursorImage> _byUrl = new Dictionary<string, CursorImage>(StringComparer.Ordinal);
        private readonly Lock _lock = new Lock();
        private readonly Action _wake;
        private int _version;

        /// <param name="wake">Called from the setting thread after each change: wakes the page's loop (<c>UiPage.Wake</c>).</param>
        public CursorImages(Action wake = null) => _wake = wake;

        /// <summary>The URL a <c>cursor</c> names cursor image <paramref name="name"/> by: <c>bn-cursor:NAME</c>.</summary>
        /// <exception cref="ArgumentException">A name empty, longer than 128 characters, or of characters other than ASCII letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.</exception>
        public static string Url(string name)
        {
            LiveImages.CheckName(name, "a cursor image");
            return Prefix + name;
        }

        /// <summary>
        /// Shows <paramref name="image"/> wherever the page names <paramref name="name"/> from now on, replacing any image set
        /// before; <see cref="CursorImage.Hidden"/> hides the pointer there.
        /// </summary>
        public void Set(string name, CursorImage image)
        {
            ArgumentNullException.ThrowIfNull(image);
            string url = Url(name);
            lock (_lock)
            {
                _byUrl[url] = image;
                _version++;
            }
            _wake?.Invoke();
        }

        /// <summary>Removes cursor image <paramref name="name"/>: where the page names it, its next image or keyword shows. False when none was set.</summary>
        public bool Remove(string name)
        {
            string url = Url(name);
            lock (_lock)
            {
                if (!_byUrl.Remove(url))
                    return false;
                _version++;
            }
            _wake?.Invoke();
            return true;
        }

        /// <summary>The image set at <paramref name="url"/> (<c>bn-cursor:NAME</c>); null when none is.</summary>
        public CursorImage Find(string url)
        {
            lock (_lock)
                return _byUrl.GetValueOrDefault(url);
        }

        /// <summary>Grows with each change: what a page resolved before is stale when it moved.</summary>
        public int Version => Volatile.Read(ref _version);

        /// <summary>
        /// The image a <c>cursor</c>'s <paramref name="list"/> shows: the first it names that is set, with the page's hot spot
        /// if it wrote one; null when none is, and its keyword shows.
        /// </summary>
        public CursorImage Resolve(CursorList list)
        {
            if (list == null)
                return null;
            foreach (CursorUrl url in list.Images)
            {
                if (!url.Url.StartsWith(Prefix, StringComparison.Ordinal) || Find(url.Url) is not { } image)
                    continue;
                return url.HasHotSpot ? image.WithHotSpot(url.HotX, url.HotY) : image;
            }
            return null;
        }
    }
}
