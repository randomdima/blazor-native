using System;

namespace BlazorNative.Paint
{
    /// <summary>Where a glyph's coverage mask lies in the cache's pages, and where it goes from the pen: <see cref="Left"/> px right, <see cref="Top"/> px up.</summary>
    public readonly record struct GlyphSprite(int Page, int X, int Y, int Width, int Height, int Left, int Top);

    /// <summary>
    /// The glyph port (UI-Engine-Plan.md §4.6, §4.9): coverage masks of a display list's glyphs, rasterised on first use
    /// into square 8-bit pages, which a renderer uploads as they change. Implemented by the text library.
    /// </summary>
    public interface IGlyphCache
    {
        /// <summary>
        /// The sprite of <paramref name="glyph"/> of text-port font <paramref name="font"/> at <paramref name="size"/> px,
        /// its pen <paramref name="subpixel"/> quarters of a pixel right of a whole pixel; false for a glyph with no ink.
        /// </summary>
        bool TryGet(int font, int glyph, float size, int subpixel, out GlyphSprite sprite);

        /// <summary>
        /// The sprite of the glyph at <paramref name="size"/> px under <paramref name="matrix"/>'s linear part (its
        /// translation ignored), its pen <paramref name="subpixelX"/> and <paramref name="subpixelY"/> quarters of a pixel
        /// right of and below a whole pixel: the outline transformed, then rasterised; false for a glyph with no ink.
        /// </summary>
        bool TryGet(int font, int glyph, float size, Affine matrix, int subpixelX, int subpixelY, out GlyphSprite sprite);

        int PageSize { get; }
        int PageCount { get; }

        /// <summary>Changes when the cache starts again empty: sprites from before are gone and every page is new.</summary>
        int Generation { get; }

        /// <summary>
        /// While set, a full cache adds pages, to a bound, rather than start again, and past the bound gives a glyph no sprite
        /// (counted in <see cref="LeftOut"/>). A renderer sets it for a build that follows the cache starting again, so a frame
        /// needing more masks than the cache holds ends (Tech-Debt S79).
        /// </summary>
        bool Grows { get; set; }

        /// <summary>Glyphs given no sprite, ever, as a growing cache had no room for them.</summary>
        int LeftOut { get; }

        ReadOnlySpan<byte> Page(int page);

        /// <summary>The page's area written since last taken (empty: Width 0), and now clean.</summary>
        PixelRect TakeDirty(int page);
    }
}
