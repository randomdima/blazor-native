using System.Text;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// One frame whose upright glyphs need more masks than the atlas holds (Tech-Debt S79): the build after the atlas started
/// again grows it past its pages rather than start it again, so the build ends; past the growth's bound, the glyphs that
/// do not fit are left out of that frame and counted.
/// </summary>
[Collection(TextPorts.Collection)]
public class AtlasOverflowTests(ITestOutputHelper output)
{
    private const int Width = 400, Height = 300;

    /// <summary>Lines of the alphabet in both cases at <paramref name="sizes"/> pixel sizes from 9 px up, each a mask per glyph and size.</summary>
    private static string Page(int sizes)
    {
        var html = new StringBuilder("<!DOCTYPE html><html><head><style>body { margin: 0; font-family: sans-serif; line-height: 1; } p { margin: 0; }</style></head><body>");
        for (int i = 0; i < sizes; i++)
            html.Append($"<p style=\"font-size: {9 + i}px\">abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ</p>");
        return html.Append("</body></html>").ToString();
    }

    /// <summary>Builds the view's instances, bounded in time: false when the build did not end.</summary>
    private static bool Built(UiRenderer renderer, DocumentView view)
    {
        renderer.SetDisplayList(view.List);
        return Task.Run(renderer.BuildInstances).Wait(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void AFrameNeedingMoreMasksThanTheAtlasHoldsGrowsItAndDrawsAll()
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        (_, DocumentView view) = MarkupPage.Load(Page(12));
        view.Update(Width, Height);
        var atlas = new GlyphAtlas(pageSize: 256, maxPages: 1);
        using var renderer = new UiRenderer(device, new GlyphCache((TextPort)TextPorts.Vendored, atlas));
        Assert.True(Built(renderer, view), "the build does not end");
        Assert.True(atlas.PageCount > atlas.MaxPages, $"{atlas.PageCount} pages: the frame was meant to need more than {atlas.MaxPages}");
        Assert.Equal(1, atlas.Generation);
        Assert.Equal(0, renderer.GlyphsLeftOut);
        using var target = new UiOffscreen(device, Width, Height);
        uint[] drawn = target.Render(renderer).ToArray();
        Assert.Equal(RenderDevice.Frame(device, view.List, view.Layout.Images), drawn);

        // Drawn again: the grown atlas holds the frame's masks, and is not started again.
        renderer.SetDisplayList(view.List);
        Assert.Equal(drawn, target.Render(renderer).ToArray());
        Assert.Equal(1, atlas.Generation);
    }

    [Fact]
    public void PastTheGrowthsBoundTheGlyphsThatDoNotFitAreLeftOut()
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        (_, DocumentView view) = MarkupPage.Load(Page(16));
        view.Update(Width, Height);
        var atlas = new GlyphAtlas(pageSize: 64, maxPages: 1);
        using var renderer = new UiRenderer(device, new GlyphCache((TextPort)TextPorts.Vendored, atlas));
        Assert.True(Built(renderer, view), "the build does not end");
        Assert.Equal(GlyphAtlas.GrowthFactor * atlas.MaxPages, atlas.PageCount);
        Assert.True(renderer.GlyphsLeftOut > 0);
        Assert.True(renderer.GlyphCount > 0);
        output.WriteLine($"{renderer.GlyphCount} glyphs drawn, {renderer.GlyphsLeftOut} left out, {atlas.GlyphCount} masks in {atlas.PageCount} pages");
        using var target = new UiOffscreen(device, Width, Height);
        target.Render(renderer);
    }

    /// <summary>Text whose masks are larger than an atlas page is left out of the frame and counted, and the frame still draws.</summary>
    [Fact]
    public void GlyphsLargerThanAPageAreLeftOut()
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        (_, DocumentView view) = MarkupPage.Load("<!DOCTYPE html><html><body style=\"margin: 0; font-family: sans-serif\"><p style=\"font-size: 12px\">small</p><p style=\"font-size: 150px\">W</p></body></html>");
        view.Update(Width, Height);
        var atlas = new GlyphAtlas(pageSize: 64, maxPages: 1);
        using var renderer = new UiRenderer(device, new GlyphCache((TextPort)TextPorts.Vendored, atlas));
        Assert.True(Built(renderer, view), "the build does not end");
        Assert.Equal(1, renderer.GlyphsLeftOut);
        Assert.Equal(5, renderer.GlyphCount);
        using var target = new UiOffscreen(device, Width, Height);
        target.Render(renderer);
    }
}

