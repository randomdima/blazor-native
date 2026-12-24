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
            => Found(text.Face(font, glyph, out int plain) is { } face ? atlas.Get(face, plain, size, subpixel) : null, out sprite);

        public bool TryGet(int font, int glyph, float size, Affine matrix, int subpixelX, int subpixelY, out GlyphSprite sprite)
            => Found(text.Face(font, glyph, out int plain) is { } face ? atlas.Get(face, plain, size, matrix.A, matrix.B, matrix.C, matrix.D, subpixelX, subpixelY) : null, out sprite);

        private static bool Found(GlyphSprite? entry, out GlyphSprite sprite)
        {
            sprite = entry.GetValueOrDefault();
            return entry.HasValue;
        }

        public ReadOnlySpan<byte> Page(int page) => atlas.Page(page);

        public PixelRect TakeDirty(int page) => atlas.TakeDirty(page);
    }
}
