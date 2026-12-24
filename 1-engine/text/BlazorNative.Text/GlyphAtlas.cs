using System;
using System.Collections.Generic;
using BlazorNative.Paint;

namespace BlazorNative.Text
{
    /// <summary>
    /// Glyph masks packed into square 8-bit pages (UI-Engine-Plan.md §4.6, §4.9): shelves of similar heights, filled left
    /// to right, masks side by side (the shaders read a mask's texels only: glyph.frag bounds its bilinear taps). The
    /// renderer uploads each page's dirty rectangle and clears it. Masks are keyed by font, glyph, size and subpixel
    /// position, and a transformed glyph's also by the linear map it is rasterised under.
    /// </summary>
    /// <remarks>
    /// When every page is full the atlas starts again empty (<see cref="Generation"/> changes), and the renderer asks for
    /// the glyphs it draws anew: U1's pages hold far more glyphs than a screen shows, so this is rare, and simpler than
    /// evicting per glyph. While <see cref="Grows"/>, a full atlas adds pages instead, up to <see cref="GrowthFactor"/>
    /// times <see cref="MaxPages"/>, and past that gives a glyph no entry and counts it (<see cref="LeftOut"/>): one frame
    /// that needs more masks than the pages hold would otherwise start it again forever (Tech-Debt S79). The extra pages
    /// go when it next starts again. A mask larger than a page is never placed, and counted each time it is asked for.
    /// </remarks>
    public sealed class GlyphAtlas
    {
        /// <summary>Heights round up to multiples of this, so a shelf serves glyphs of nearly its height.</summary>
        private const int ShelfStep = 4;

        /// <summary>The entry of a mask larger than a page: rasterised once, then left out.</summary>
        private static readonly GlyphSprite TooLarge = new GlyphSprite(-1, 0, 0, 0, 0, 0, 0);

        private readonly List<byte[]> _pages = new List<byte[]>();
        private readonly List<PixelRect> _dirty = new List<PixelRect>();
        private readonly List<Shelf> _shelves = new List<Shelf>();
        private readonly Dictionary<GlyphKey, GlyphSprite> _entries = new Dictionary<GlyphKey, GlyphSprite>();
        private readonly GlyphRasterizer _rasterizer = new GlyphRasterizer();
        private int _nextShelfY;

        public GlyphAtlas(int pageSize = 1024, int maxPages = 4)
        {
            PageSize = pageSize;
            MaxPages = maxPages;
        }

        public int PageSize { get; }
        public int MaxPages { get; }
        public int PageCount => _pages.Count;
        public int GlyphCount => _entries.Count;

        /// <summary>Changes each time the atlas starts again empty: entries from before are gone.</summary>
        public int Generation { get; private set; }

        /// <summary>A full atlas adds pages, up to <see cref="GrowthFactor"/> times <see cref="MaxPages"/>, rather than start again.</summary>
        public bool Grows { get; set; }

        public const int GrowthFactor = 4;

        /// <summary>Glyphs given no entry, ever: a growing atlas had no room for them, or their mask is larger than a page.</summary>
        public int LeftOut { get; private set; }

        private sealed class Shelf(int page, int y, int height)
        {
            public int Page { get; } = page;
            public int Y { get; } = y;
            public int Height { get; } = height;
            public int NextX;
        }

        /// <summary>A glyph's mask: upright (the linear map's terms 0), or under a linear map in steps of <see cref="MatrixStep"/>.</summary>
        private readonly record struct GlyphKey(int Font, int Glyph, int SizeIn64ths, int Subpixel, int A = 0, int B = 0, int C = 0, int D = 0);

        /// <summary>Steps per unit of a linear map's terms in a mask's key: on a 100 px glyph, a step moves an outline 0.025 px at most.</summary>
        public const int MatrixStep = 4096;

        private const int Steps = PlacedGlyph.SubpixelSteps;

        public ReadOnlySpan<byte> Page(int page) => _pages[page];

        /// <summary>The page's area written since the renderer last took it, and now clean.</summary>
        public PixelRect TakeDirty(int page)
        {
            PixelRect dirty = _dirty[page];
            _dirty[page] = default;
            return dirty;
        }

        /// <summary>
        /// The glyph's entry, rasterised and packed on first use, its pen <paramref name="subpixel"/> steps of
        /// <see cref="PlacedGlyph.SubpixelSteps"/> right of a whole pixel; null for a glyph with no ink (a space) or left out.
        /// </summary>
        public GlyphSprite? Get(Font font, int glyph, float pixelsPerEm, int subpixel)
        {
            var key = new GlyphKey(font.Id, glyph, (int)MathF.Round(pixelsPerEm * 64), subpixel);
            if (_entries.TryGetValue(key, out GlyphSprite entry))
                return Known(entry);
            return Add(key, _rasterizer.Rasterize(font, glyph, pixelsPerEm, (float)subpixel / Steps));
        }

        /// <summary>
        /// The glyph's entry under the linear map (<paramref name="a"/>, <paramref name="b"/>, <paramref name="c"/>,
        /// <paramref name="d"/>), its terms rounded to <see cref="MatrixStep"/>ths, its pen <paramref name="subpixelX"/> and
        /// <paramref name="subpixelY"/> steps of <see cref="PlacedGlyph.SubpixelSteps"/> right of and below a whole pixel;
        /// null for a glyph with no ink or left out.
        /// </summary>
        public GlyphSprite? Get(Font font, int glyph, float pixelsPerEm, float a, float b, float c, float d, int subpixelX, int subpixelY)
        {
            var key = new GlyphKey(font.Id, glyph, (int)MathF.Round(pixelsPerEm * 64), subpixelX + subpixelY * Steps,
                Step(a), Step(b), Step(c), Step(d));
            if (_entries.TryGetValue(key, out GlyphSprite entry))
                return Known(entry);
            const float Unit = 1f / MatrixStep;
            return Add(key, _rasterizer.Rasterize(font, glyph, pixelsPerEm, (float)subpixelX / Steps, (float)subpixelY / Steps,
                (key.A * Unit, key.B * Unit, key.C * Unit, key.D * Unit)));

            static int Step(float term) => (int)MathF.Round(term * MatrixStep);
        }

        private GlyphSprite? Known(GlyphSprite entry)
        {
            if (entry.Page < 0)
                LeftOut++;
            return entry.Width == 0 ? null : entry;
        }

        private GlyphSprite? Add(GlyphKey key, GlyphMask mask)
        {
            if (mask == null)
            {
                _entries[key] = default;
                return null;
            }
            if (mask.Width > PageSize || ShelfHeight(mask.Height) > PageSize)
            {
                _entries[key] = TooLarge;
                LeftOut++;
                return null;
            }
            if (!TryPlace(mask.Width, mask.Height, out int page, out int x, out int y))
            {
                if (Grows)
                {
                    LeftOut++;
                    return null;
                }
                Reset();
                if (!TryPlace(mask.Width, mask.Height, out page, out x, out y))
                {
                    LeftOut++;                              // no page at all (MaxPages 0)
                    return null;
                }
            }
            byte[] pixels = _pages[page];
            for (int row = 0; row < mask.Height; row++)
                mask.Coverage.AsSpan(row * mask.Width, mask.Width).CopyTo(pixels.AsSpan((y + row) * PageSize + x));
            _dirty[page] = Union(_dirty[page], new PixelRect(x, y, mask.Width, mask.Height));
            var entry = new GlyphSprite(page, x, y, mask.Width, mask.Height, mask.Left, mask.Top);
            _entries[key] = entry;
            return entry;
        }

        private static int ShelfHeight(int height) => (height + ShelfStep - 1) / ShelfStep * ShelfStep;

        private static PixelRect Union(PixelRect a, PixelRect b)
        {
            if (a.Width <= 0 || a.Height <= 0)
                return b;
            int left = Math.Min(a.X, b.X), top = Math.Min(a.Y, b.Y);
            return new PixelRect(left, top, Math.Max(a.Right, b.Right) - left, Math.Max(a.Bottom, b.Bottom) - top);
        }

        /// <summary>The first shelf of the rounded height with room, else a new shelf on the current page, else a new page.</summary>
        private bool TryPlace(int width, int height, out int page, out int x, out int y)
        {
            int shelfHeight = ShelfHeight(height);
            foreach (Shelf shelf in _shelves)
            {
                if (shelf.Height == shelfHeight && shelf.NextX + width <= PageSize)
                {
                    (page, x, y) = (shelf.Page, shelf.NextX, shelf.Y);
                    shelf.NextX += width;
                    return true;
                }
            }
            if (_pages.Count == 0 || _nextShelfY + shelfHeight > PageSize)
            {
                if (_pages.Count >= (Grows ? GrowthFactor * MaxPages : MaxPages))
                {
                    (page, x, y) = (0, 0, 0);
                    return false;
                }
                _pages.Add(new byte[PageSize * PageSize]);
                _dirty.Add(default);
                _nextShelfY = 0;
            }
            var added = new Shelf(_pages.Count - 1, _nextShelfY, shelfHeight) { NextX = width };
            _shelves.Add(added);
            _nextShelfY += shelfHeight;
            (page, x, y) = (added.Page, 0, added.Y);
            return true;
        }

        private void Reset()
        {
            _entries.Clear();
            _shelves.Clear();
            _nextShelfY = 0;
            while (_pages.Count > 1)
            {
                _pages.RemoveAt(_pages.Count - 1);
                _dirty.RemoveAt(_dirty.Count - 1);
            }
            for (int page = 0; page < _pages.Count; page++)
            {
                Array.Clear(_pages[page]);
                _dirty[page] = new PixelRect(0, 0, PageSize, PageSize);
            }
            Generation++;
        }
    }
}
