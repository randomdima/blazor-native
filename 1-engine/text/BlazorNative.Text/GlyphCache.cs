using System;
using BlazorNative.Paint;

namespace BlazorNative.Text
{
    /// <summary>The glyph port over a <see cref="GlyphAtlas"/>, for the fonts of a <see cref="TextPort"/>.</summary>
    public sealed class GlyphCache(TextPort text, GlyphAtlas atlas) : IGlyphCache
    {
        public GlyphCache(TextPort text) : this(text, new GlyphAtlas())
        {
        }

        public int PageSize => atlas.PageSize;
        public int PageCount => atlas.PageCount;
        public int Generation => atlas.Generation;
        public int LeftOut => atlas.LeftOut;

        public bool Grows
        {
            get => atlas.Grows;
            set => atlas.Grows = value;
        }

        public bool TryGet(int font, int glyph, float size, int subpixel, out GlyphSprite sprite)
        {
            return Sprite(atlas.Get(text.Font(font), glyph, size, (float)subpixel / PlacedGlyph.SubpixelSteps), out sprite);
        }

        public bool TryGet(int font, int glyph, float size, Affine matrix, int subpixelX, int subpixelY, out GlyphSprite sprite)
            => Sprite(atlas.Get(text.Font(font), glyph, size, matrix.A, matrix.B, matrix.C, matrix.D, subpixelX, subpixelY), out sprite);

        private static bool Sprite(AtlasEntry? entry, out GlyphSprite sprite)
        {
            if (entry is not AtlasEntry e)
            {
                sprite = default;
                return false;
            }
            sprite = new GlyphSprite(e.Page, e.X, e.Y, e.Width, e.Height, e.Left, e.Top);
            return true;
        }

        public ReadOnlySpan<byte> Page(int page) => atlas.Page(page);

        public Paint.PixelRect TakeDirty(int page)
        {
            Text.PixelRect dirty = atlas.TakeDirty(page);
            return new Paint.PixelRect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
        }
    }
}
