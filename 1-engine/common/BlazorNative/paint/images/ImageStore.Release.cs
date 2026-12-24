using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Style;

namespace BlazorNative.Images
{
    public sealed partial class ImageStore
    {
        /// <summary>How long an image nothing shows is kept: a carousel's next round finds it decoded.</summary>
        public const int KeepUnusedMilliseconds = 30_000;

        /// <summary>
        /// Pixels of unused images kept that long at most (32 MiB); past it the longest unused go once unused for
        /// <see cref="KeepUnusedAtLeastMilliseconds"/>.
        /// </summary>
        public const long MaxUnusedBytes = 32 << 20;

        /// <summary>An unused image is kept this long however many there are: a quick swap back does not decode again.</summary>
        public const int KeepUnusedAtLeastMilliseconds = 2_000;

        /// <summary>
        /// Pixels of backgrounds no box has that stay however long unused (4 MiB, the smallest images): a hovered button's icon would be missing
        /// for a frame at each hover while it is decoded again.
        /// </summary>
        public const long MaxUnusedBackgroundBytes = 4 << 20;

        private const int SweepMilliseconds = 1_000;

        /// <summary>Milliseconds from any origin; a test's own.</summary>
        internal Func<long> Clock { get; set; } = static () => Environment.TickCount64;

        private readonly Dictionary<int, long> _unusedSince = new Dictionary<int, long>();
        private readonly HashSet<int> _used = new HashSet<int>();
        private readonly HashSet<int> _backgroundIds = new HashSet<int>();
        private readonly List<(long Order, long Since, int Id, string Source)> _unused = new List<(long, long, int, string)>();
        private bool _changedSinceSweep;
        private long _sweepAt, _releaseAt = long.MaxValue;

        /// <summary>
        /// On the UI thread, after an update: releases the images nothing has shown for a while (Memory-Plan.md ME12), their
        /// pixels, the renderer's textures (<see cref="TakeReleased"/>) and the port's bytes (<see cref="IResourcePort.Forget"/>);
        /// one shown again is loaded again, under a new id. An image is used while an <c>img</c> in the document names it,
        /// laid out or not, or a box under <paramref name="root"/> has it as a background or mask, in view or not. Only a
        /// store that follows its document releases: another could not load again.
        /// </summary>
        /// <remarks>
        /// Looks once a second at most, and only after an update that changed something or when an unused image's time is up.
        /// A host updates its page a few times a second though nothing happens (<c>UiHost</c>'s idle wait), so nothing wakes it.
        /// </remarks>
        internal void ReleaseUnused(LayoutBox root, bool changed)
        {
            if (_resources == null || _bySource.Count == 0)
                return;
            _changedSinceSweep |= changed;
            long now = Clock();
            if (now < (_changedSinceSweep ? _sweepAt : _releaseAt))
                return;
            Sweep(root, now);
            _changedSinceSweep = false;
            _sweepAt = now + SweepMilliseconds;
        }

        private void Sweep(LayoutBox root, long now)
        {
            FindUsed(root);
            _unused.Clear();
            long unusedBytes = 0, backgroundBytes = 0;
            foreach ((string source, int id) in _bySource)
            {
                if (_used.Contains(id))
                {
                    _unusedSince.Remove(id);
                    continue;
                }
                if (!_unusedSince.TryGetValue(id, out long since))
                    _unusedSince.Add(id, since = now);
                bool background = _backgroundIds.Contains(id);
                long bytes = Bytes(id);
                (background ? ref backgroundBytes : ref unusedBytes) += bytes;
                _unused.Add((background ? -bytes : since, since, id, source));      // the longest unused first; of backgrounds the largest, so icons stay
            }
            _unused.Sort(static (a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Id.CompareTo(b.Id));
            bool released = false;
            _releaseAt = long.MaxValue;
            foreach ((long _, long since, int id, string source) in _unused)
            {
                ref long bytes = ref unusedBytes;
                if (_backgroundIds.Contains(id))
                {
                    if (backgroundBytes <= MaxUnusedBackgroundBytes)
                        continue;
                    bytes = ref backgroundBytes;
                }
                long until = since + (bytes > MaxUnusedBytes ? KeepUnusedAtLeastMilliseconds : KeepUnusedMilliseconds);
                bytes -= Bytes(id);                         // gone or going: those after it are held to what is left
                if (now < until)
                {
                    _releaseAt = Math.Min(_releaseAt, until);
                    continue;
                }
                _bySource.Remove(source);
                _unusedSince.Remove(id);
                Release(id);
                if (!DataUrl.Is(source))
                    _resources.Forget(source, _location);
                released = true;
            }
            _unused.Clear();
            if (released)
                ForgetReleased();
        }

        /// <summary>Drops what names a released id: elements (removed, or whose <c>src</c> changed while they had no box), backgrounds, rasters.</summary>
        private void ForgetReleased()
        {
            foreach ((Element element, int id) in _ids)
            {
                if (id >= 0 && _images[id] == Released)
                {
                    _ids.Remove(element);
                    _sourceOf.Remove(element);
                }
            }
            if (_backgrounds != null)
            {
                foreach (((string, string) key, int id) in _backgrounds)
                {
                    if (id >= 0 && _images[id] == Released)
                        _backgrounds.Remove(key);
                }
            }
            ForgetReleasedRasters();
        }

        /// <summary>Releases the rasters made of released images.</summary>
        private void ForgetReleasedRasters()
        {
            foreach (((int Image, int, int) key, int raster) in _rasters)
            {
                if (_images[key.Image] != Released)
                    continue;
                _rasters.Remove(key);
                _rastersOf.Remove(key.Image);
                Release(raster);
            }
        }

        /// <summary>What an image holds: its pixels, the bytes it can be decoded from again, its rasters.</summary>
        private long Bytes(int id)
        {
            long bytes = _images[id].Rgba.Length + (_images[id].Encoded?.Length ?? 0);
            if (_rastersOf.TryGetValue(id, out List<int> rasters))
            {
                foreach (int raster in rasters)
                    bytes += _images[raster].Rgba.Length;
            }
            return bytes;
        }

        /// <summary>The images in use, into <c>_used</c>, the backgrounds among the others into <c>_backgroundIds</c>; the backgrounds' bytes.</summary>
        private long FindUsed(LayoutBox root)
        {
            _used.Clear();
            _backgroundIds.Clear();
            foreach ((Element element, int id) in _ids)
            {
                if (id >= 0 && !_used.Contains(id) && element.IsConnected && _sourceOf[element] == element.GetAttribute(KnownAtoms.Src))
                    _used.Add(id);
            }
            long bytes = 0;
            if (_backgrounds == null)
                return bytes;
            foreach (int id in _backgrounds.Values)
            {
                if (id >= 0 && !_used.Contains(id) && _backgroundIds.Add(id))
                    bytes += Bytes(id);
            }
            if (bytes > MaxUnusedBackgroundBytes && root != null)
                FindBackgrounds(root);
            return bytes;
        }

        private void FindBackgrounds(LayoutBox box)
        {
            if (box.Style is { } style)
            {
                FindBackgrounds(style.BackgroundImage);
                FindBackgrounds(style.MaskImage);
            }
            foreach (LayoutBox child in box.Children)
                FindBackgrounds(child);
        }

        private void FindBackgrounds(in CssValue images)
        {
            if (images.Kind == CssValueKind.Url && images.Data is CssUrl url && _backgrounds.TryGetValue((url.Url, url.Base), out int id))
                _used.Add(id);
            else if (images.Kind == CssValueKind.List)
            {
                foreach (CssValue layer in ((ValueList)images.Data).Items)
                    FindBackgrounds(layer);
            }
        }
    }
}
