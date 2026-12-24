using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Images
{
    // Pixels only near the viewport (Memory-Plan.md ME15): the encoded bytes stay, the pixels and textures come and go.
    public sealed partial class ImageStore
    {
        /// <summary>How far past the viewport, on every side, images are decoded, in CSS px: at least this, and at least two viewport heights.</summary>
        public const int AheadPixels = 1_600;

        /// <summary>How long an image stays decoded after it was last that near.</summary>
        public const int KeepFarMilliseconds = 10_000;

        /// <summary>Images of at most this many bytes of pixels (90 × 90) stay decoded wherever they are: icons cost little and are many.</summary>
        public const int AlwaysDecodedBytes = 32 << 10;

        private const int LookMilliseconds = 100;

        private static int s_pixelsDropped;

        /// <summary>
        /// Grows whenever a store drops an image's pixels: a renderer then frees the textures of those without
        /// (<see cref="DecodedImage.Rgba"/> empty). Process-wide, as an image is shared by the stores that adopted it.
        /// </summary>
        public static int PixelsDropped => Volatile.Read(ref s_pixelsDropped);

        /// <summary>An image whose pixels can be made again from its bytes (<see cref="DecodedImage.Encoded"/>).</summary>
        private sealed class Redecodable
        {
            public long NearAt;                             // when it was last near the viewport
            public int NearIn, DrawnIn;                     // the last look that found it near, the last paint that drew it
            public Task<DecodedImage> Decoding;
        }

        /// <summary>An <c>img</c>'s load on its way: whether every element naming it was far from the viewport at the last look.</summary>
        private sealed class Arrival
        {
            public volatile bool Far;
            public int NearIn;
        }

        private readonly Dictionary<int, Redecodable> _redecodable = new Dictionary<int, Redecodable>();
        private readonly Dictionary<string, Arrival> _arrivals = new Dictionary<string, Arrival>();
        private readonly HashSet<Element> _nearLoading = new HashSet<Element>();
        private readonly List<int> _decodingAgain = new List<int>();
        private int _paint, _look;
        private long _lookAt, _dropAt = long.MaxValue;
        private bool _paintedSinceLook, _drewMissing, _waitsForPixels;

        /// <summary>
        /// <paramref name="bytes"/> decoded, or with <paramref name="sizeOnly"/> its size alone where its headers give it;
        /// a raster larger than <see cref="AlwaysDecodedBytes"/> keeps the bytes to be decoded from again.
        /// </summary>
        private static DecodedImage DecodeKeeping(byte[] bytes, bool sizeOnly)
        {
            DecodedImage image = sizeOnly && ImageHeader.TryRead(bytes, out int width, out int height) && 4L * width * height > AlwaysDecodedBytes
                ? new DecodedImage(width, height, []) : Decode(bytes);
            if (image.Vector == null && 4L * image.Width * image.Height > AlwaysDecodedBytes)
                image.Encoded = bytes;
            return image;
        }

        /// <summary>The painter begins a list: what it draws from here is in view (<see cref="Drawn"/>).</summary>
        internal void BeginPaint() => _paint++;

        /// <summary>The list being painted draws image <paramref name="id"/>.</summary>
        internal void Drawn(int id)
        {
            if (!_redecodable.TryGetValue(id, out Redecodable image))
                return;
            image.DrawnIn = _paint;
            _drewMissing |= image.Decoding == null && _images[id].Rgba.Length == 0;
        }

        /// <summary>The walk near the viewport met an <c>img</c>'s box (<see cref="Painter.FindNearImages"/>).</summary>
        internal void Near(LayoutBox box)
        {
            if (box.ImageId >= 0)
                Near(box.ImageId);
            else if (box.Element != null)
                _nearLoading.Add(box.Element);
        }

        /// <summary>The walk near the viewport met a box with <paramref name="images"/> as its background or mask.</summary>
        internal void Near(CssValue images)
        {
            if (_backgrounds == null)
                return;
            if (images.Kind == CssValueKind.Url && images.Data is CssUrl url && _backgrounds.TryGetValue((url.Url, url.Base), out int id))
                Near(id);
            else if (images.Kind == CssValueKind.List)
            {
                foreach (CssValue layer in ((ValueList)images.Data).Items)
                    Near(layer);
            }
        }

        private void Near(int id)
        {
            if (_redecodable.TryGetValue(id, out Redecodable image))
                image.NearIn = _look;
        }

        /// <summary>
        /// On the UI thread, after an update: begins decoding the images without pixels that <paramref name="painter"/> drew
        /// or finds near the viewport, on the thread pool (<see cref="TakeArrived"/> places them), and drops the pixels of
        /// those far from it for <see cref="KeepFarMilliseconds"/>. An image no element or box uses any more is
        /// <see cref="ReleaseUnused"/>'s instead.
        /// </summary>
        /// <remarks>
        /// The boxes are walked ten times a second at most, only after a paint, and only near the viewport; an image drawn
        /// without its pixels (a jump past the margin) is looked at with that paint.
        /// </remarks>
        internal void FollowViewport(Paint.Painter painter, LayoutBox root, bool painted, int ahead)
        {
            bool first = _waitsForPixels;
            _waitsForPixels = false;
            if (_redecodable.Count == 0 && _arrivals.Count == 0)
                return;
            _paintedSinceLook |= painted;
            long now = Clock();
            bool looks = _paintedSinceLook && (_drewMissing || now >= _lookAt);
            if (!looks && now < _dropAt)
                return;
            if (looks)
            {
                _look++;
                _nearLoading.Clear();
                painter.FindNearImages(this, ahead);
                NoteArrivals();
                (_paintedSinceLook, _drewMissing, _lookAt) = (false, false, now + LookMilliseconds);
            }
            FollowNear(root, now);
            if (first && _decodingAgain.Count > 0)
                WaitForPixels();
        }

        private void NoteArrivals()
        {
            foreach ((Element element, string source, Task<DecodedImage> _) in _loading)
            {
                if (_nearLoading.Contains(element) && _arrivals.TryGetValue(source, out Arrival arrival))
                    arrival.NearIn = _look;
            }
            foreach (Arrival arrival in _arrivals.Values)
                arrival.Far = arrival.NearIn != _look;
            _nearLoading.Clear();
        }

        private void FollowNear(LayoutBox root, long now)
        {
            _dropAt = long.MaxValue;
            bool usedKnown = false, dropsBackgrounds = false;
            foreach ((int id, Redecodable image) in _redecodable)
            {
                DecodedImage decoded = _images[id];
                if (image.NearIn == _look || image.DrawnIn == _paint)
                {
                    image.NearAt = now;
                    if (decoded.Rgba.Length == 0 && image.Decoding == null)
                        DecodeAgain(id, image, decoded.Encoded);
                    continue;
                }
                if (decoded.Rgba.Length == 0)
                    continue;
                if (now >= image.NearAt + KeepFarMilliseconds)
                {
                    if (!usedKnown)
                        (usedKnown, dropsBackgrounds) = (true, FindUsed(root) > MaxUnusedBackgroundBytes);
                    if (_backgroundIds.Contains(id) ? dropsBackgrounds : _used.Contains(id))
                    {
                        decoded.Rgba = [];
                        Interlocked.Increment(ref s_pixelsDropped);
                        continue;
                    }
                    image.NearAt = now;                     // unused, or a background within its budget: not this look's to drop
                }
                _dropAt = Math.Min(_dropAt, image.NearAt + KeepFarMilliseconds);
            }
        }

        private void DecodeAgain(int id, Redecodable image, byte[] bytes)
        {
            image.Decoding = Task.Run(() => Decode(bytes));
            image.Decoding.ContinueWith(static (_, store) => ((ImageStore)store).Arrived?.Invoke(), this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _decodingAgain.Add(id);
        }

        /// <summary>The first view of a document loaded whole (<see cref="LoadAsync"/>) has its images: those near the viewport are waited for, once.</summary>
        private void WaitForPixels()
        {
            foreach (int id in _decodingAgain)
                _redecodable[id].Decoding.ContinueWith(static _ => { }, TaskContinuationOptions.ExecuteSynchronously).Wait();     // a failure is TakePixels' to report
            TakePixels(repaints: false);                    // the renderer has yet to read them
        }

        /// <summary>Places the pixels decoded again; whether any image was. One the last list drew without them repaints the document.</summary>
        private bool TakePixels(bool repaints = true)
        {
            bool placed = false;
            for (int i = _decodingAgain.Count - 1; i >= 0; i--)
            {
                int id = _decodingAgain[i];
                if (!_redecodable.TryGetValue(id, out Redecodable image))
                {
                    _decodingAgain.RemoveAt(i);             // released meanwhile
                    continue;
                }
                if (!image.Decoding.IsCompleted)
                    continue;
                _decodingAgain.RemoveAt(i);
                placed = true;
                if (image.Decoding.IsCompletedSuccessfully)
                {
                    _images[id].Rgba = image.Decoding.Result.Rgba;
                    if (repaints && image.DrawnIn == _paint)
                        _document?.DocumentElement?.MarkDirty(NodeFlags.PaintDirty);
                }
                else
                    Break(id, image.Decoding.Exception?.InnerException);
                image.Decoding = null;
            }
            return placed;
        }

        /// <summary>An image whose headers were sound and whose data is not: broken, as one that never decoded.</summary>
        private void Break(int id, Exception problem)
        {
            string source = null;
            foreach ((string of, int held) in _bySource)
            {
                if (held == id)
                    source = of;
            }
            foreach ((Element element, int held) in _ids)
            {
                if (held != id)
                    continue;
                _ids[element] = -1;
                element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            }
            if (_backgrounds != null)
            {
                foreach (((string, string) key, int held) in _backgrounds)
                {
                    if (held == id)
                        _backgrounds[key] = -1;
                }
                _document?.DocumentElement?.MarkDirty(NodeFlags.PaintDirty);
            }
            if (source != null)
                _bySource.Remove(source);
            _unusedSince.Remove(id);
            Release(id);
            _diagnostics?.Warn(new SourceLocation(_location ?? "(document)", 0, 0), $"image {Shorten(source ?? "")}: {problem?.Message}");
        }
    }
}
