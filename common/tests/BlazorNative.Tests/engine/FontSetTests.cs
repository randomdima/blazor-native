using BlazorNative.Paint;
using BlazorNative.Text;

namespace BlazorNative.Tests;

/// <summary>Font matching (CSS Fonts §5.2) over the vendored faces, and atlas packing.</summary>
public class FontSetTests
{
    private static FontSet Load()
    {
        var errors = new List<string>();
        FontSet set = FontSet.Load(Repository.Fonts(), errors);
        Assert.Empty(errors);
        return set;
    }

    [Fact]
    public void FacesKnowTheirFamilyWeightAndStyle()
    {
        Assert.Equal(["Liberation Mono 400", "Liberation Sans 400", "Liberation Sans 400 italic", "Liberation Sans 700", "Liberation Sans 700 italic", "Noto Sans Symbols 2 400"], Load().Faces.Select(f => f.ToString()));
    }

    [Theory]
    [InlineData(new[] { "Liberation Sans" }, 400, false, "Liberation Sans 400")]
    [InlineData(new[] { "sans-serif" }, 700, false, "Liberation Sans 700")]
    [InlineData(new[] { "sans-serif" }, 600, false, "Liberation Sans 700")]          // above 500: heavier first
    [InlineData(new[] { "sans-serif" }, 500, false, "Liberation Sans 400")]          // 500 falls back to 400
    [InlineData(new[] { "sans-serif" }, 300, false, "Liberation Sans 400")]          // lighter first, none: heavier
    [InlineData(new[] { "sans-serif" }, 700, true, "Liberation Sans 700 italic")]
    [InlineData(new[] { "sans-serif" }, 600, true, "Liberation Sans 700 italic")]
    [InlineData(new[] { "Missing", "monospace" }, 400, false, "Liberation Mono 400")]
    [InlineData(new[] { "monospace" }, 700, true, "Liberation Mono 400")]            // no bold or italic Mono yet: the nearest (style before weight)
    [InlineData(new[] { "Nowhere" }, 400, false, "Liberation Sans 400")]             // nothing matches: sans-serif
    public void MatchingFollowsCssFonts(string[] families, int weight, bool italic, string expected)
        => Assert.Equal(expected, Load().Match(families, weight, italic).ToString());

    [Fact]
    public void TheAtlasPacksGlyphsWithoutOverlapAndReusesThem()
    {
        FontSet set = Load();
        var atlas = new GlyphAtlas(pageSize: 128, maxPages: 3);
        var placed = new List<GlyphSprite>();
        foreach (FontFace face in set.Faces)
        {
            foreach (char c in "The quick brown fox jumps over the lazy dog 0123456789")
            {
                GlyphSprite? entry = atlas.Get(face.Font, face.Font.GlyphFor(c), 16, 1);
                if (c == ' ')
                {
                    Assert.Null(entry);
                    continue;
                }
                Assert.NotNull(entry);
                Assert.Equal(entry, atlas.Get(face.Font, face.Font.GlyphFor(c), 16, 1));         // cached
                if (!placed.Contains(entry.Value))
                    placed.Add(entry.Value);
            }
        }
        Assert.Equal(0, atlas.Generation);
        foreach (GlyphSprite a in placed)
        {
            Assert.True(a.X >= 0 && a.Y >= 0 && a.X + a.Width <= 128 && a.Y + a.Height <= 128);
            foreach (GlyphSprite b in placed)
            {
                if (a.Equals(b) || a.Page != b.Page)
                    continue;
                bool apart = a.X + a.Width <= b.X || b.X + b.Width <= a.X || a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y;
                Assert.True(apart, $"{a} overlaps {b}");
            }
        }
        Assert.True(atlas.TakeDirty(0).Width > 0);
        Assert.Equal(0, atlas.TakeDirty(0).Width);
    }

    /// <summary>
    /// A growing atlas (Tech-Debt S79) adds pages past its maximum to a bound, then leaves glyphs out without starting again;
    /// once it no longer grows, the next glyph without room starts it again at one page.
    /// </summary>
    [Fact]
    public void AGrowingAtlasAddsPagesToItsBoundAndThenLeavesGlyphsOut()
    {
        Font font = Load().Match(["sans-serif"], 400, false).Font;
        var atlas = new GlyphAtlas(pageSize: 64, maxPages: 1) { Grows = true };
        int given = 0;
        for (int size = 9; size < 40; size++)
        {
            foreach (char c in "abcdefghijklmnopqrstuvwxyz")
                given += atlas.Get(font, font.GlyphFor(c), size, 0) != null ? 1 : 0;
        }
        Assert.Equal(0, atlas.Generation);
        Assert.Equal(GlyphAtlas.GrowthFactor, atlas.PageCount);
        Assert.Equal(given, atlas.GlyphCount);
        Assert.Equal(31 * 26 - given, atlas.LeftOut);
        Assert.True(atlas.LeftOut > 0);

        atlas.Grows = false;
        Assert.NotNull(atlas.Get(font, font.GlyphFor('W'), 60, 0));
        Assert.Equal(1, atlas.Generation);
        Assert.Equal(1, atlas.PageCount);
    }

    /// <summary>A mask larger than a page is left out and counted, each time it is asked for, and the atlas is not started again.</summary>
    [Fact]
    public void AMaskLargerThanAPageIsLeftOutAndCounted()
    {
        Font font = Load().Match(["sans-serif"], 400, false).Font;
        var atlas = new GlyphAtlas(pageSize: 64, maxPages: 1);
        Assert.NotNull(atlas.Get(font, font.GlyphFor('a'), 16, 0));
        Assert.Null(atlas.Get(font, font.GlyphFor('W'), 120, 0));
        Assert.Equal(1, atlas.LeftOut);
        Assert.Null(atlas.Get(font, font.GlyphFor('W'), 120, 0));
        Assert.Equal(2, atlas.LeftOut);
        Assert.Equal(0, atlas.Generation);
        Assert.NotNull(atlas.Get(font, font.GlyphFor('a'), 16, 0));
    }
}
