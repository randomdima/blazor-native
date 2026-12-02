using System.Text.Json;
using BlazorNative.Text;

namespace BlazorNative.Tests;

/// <summary>Glyph masks against FreeType's unhinted smooth rasteriser (1-engine/text/tests/masks.json): boxes exactly, coverage within a level or two.</summary>
public class RasterizerTests
{
    [Fact]
    public void MasksAgreeWithFreeType()
    {
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("1-engine/text/tests/masks.json")));
        var rasterizer = new GlyphRasterizer();
        var mismatches = new List<string>();
        int pixels = 0, maxDifference = 0, over4 = 0;
        long totalDifference = 0;
        foreach (JsonProperty file in reference.RootElement.GetProperty("fonts").EnumerateObject())
        {
            Font font = Font.Load(File.ReadAllBytes(Repository.Path("1-engine/text/fonts", file.Name)), out _)!;
            foreach (JsonElement entry in file.Value.EnumerateArray())
            {
                int size = entry.GetProperty("size").GetInt32(), glyph = entry.GetProperty("glyph").GetInt32();
                string where = $"{file.Name} {size}px U+{entry.GetProperty("char").GetInt32():X4}";
                string[] rows = entry.GetProperty("rows").EnumerateArray().Select(r => r.GetString()!).ToArray();
                int width = entry.GetProperty("width").GetInt32(), left = entry.GetProperty("left").GetInt32(), top = entry.GetProperty("top").GetInt32();
                GlyphMask mask = rasterizer.Rasterize(font, glyph, size);
                if (mask == null || mask.Width != width || mask.Height != rows.Length || mask.Left != left || mask.Top != top)
                {
                    mismatches.Add($"{where}: box {mask?.Left},{mask?.Top} {mask?.Width}x{mask?.Height}, FreeType {left},{top} {width}x{rows.Length}");
                    continue;
                }
                for (int y = 0; y < rows.Length; y++)
                {
                    byte[] theirs = Convert.FromHexString(rows[y]);
                    for (int x = 0; x < width; x++)
                    {
                        int difference = Math.Abs(theirs[x] - mask.Coverage[y * width + x]);
                        maxDifference = Math.Max(maxDifference, difference);
                        if (difference > 4)
                            over4++;
                        totalDifference += difference;
                        pixels++;
                    }
                }
            }
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(20)));
        double mean = (double)totalDifference / pixels;
        // FreeType's own flattening and fixed-point areas move a few curve pixels by up to 16/255, which no one can see.
        Assert.True(mean < 0.5 && over4 <= pixels / 200 && maxDifference <= 16,
            $"coverage differs by up to {maxDifference}/255, {mean:F3} on average, {over4} of {pixels} pixels by more than 4");
    }

    /// <summary>
    /// A mask under a linear map is the outline transformed, then rasterised: under the identity the upright mask exactly;
    /// turned a quarter clockwise (y down), the upright mask turned, its box too; moved a subpixel step down, the same ink.
    /// </summary>
    [Fact]
    public void MasksUnderAMatrixAreTheOutlineTransformed()
    {
        Font font = Font.Load(File.ReadAllBytes(Repository.Path("1-engine/text/fonts", "LiberationSans-Regular.ttf")), out _)!;
        int glyph = font.GlyphFor('F');
        var rasterizer = new GlyphRasterizer();
        GlyphMask upright = rasterizer.Rasterize(font, glyph, 20, 0.25f);
        GlyphMask identity = rasterizer.Rasterize(font, glyph, 20, 0.25f, 0, (1, 0, 0, 1));
        Assert.Equal((upright.Left, upright.Top, upright.Width, upright.Height), (identity.Left, identity.Top, identity.Width, identity.Height));
        Assert.Equal(upright.Coverage, identity.Coverage);

        upright = rasterizer.Rasterize(font, glyph, 20);
        GlyphMask turned = rasterizer.Rasterize(font, glyph, 20, 0, 0, (0, 1, -1, 0));       // (x, y) to (-y, x)
        Assert.Equal((upright.Height, upright.Width), (turned.Width, turned.Height));
        Assert.Equal((upright.Top - upright.Height, -upright.Left), (turned.Left, turned.Top));
        for (int y = 0; y < upright.Height; y++)
        {
            for (int x = 0; x < upright.Width; x++)
                Assert.InRange(turned.Coverage[x * turned.Width + turned.Width - 1 - y] - upright.Coverage[y * upright.Width + x], -2, 2);
        }

        GlyphMask lower = rasterizer.Rasterize(font, glyph, 20, 0, 0.5f, (1, 0, 0, 1));
        Assert.InRange(lower.Coverage.Sum(c => (int)c) - upright.Coverage.Sum(c => (int)c), -2 * 255, 2 * 255);
        Assert.True(lower.Height == upright.Height + 1 && lower.Top == upright.Top, $"{lower.Top} {lower.Height}");
    }
}
