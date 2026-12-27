using System.Runtime.CompilerServices;
using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using BlazorNative.Vulkan.Glue;
using Vortice.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// The textures of live images that are gone (Memory-Plan.md ME18): an inline svg's or a canvas's goes with its element
/// once no frame in flight reads it, and the renderer keeps nothing of its source. Drawn on lavapipe.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed unsafe class LiveImageReleaseTests
{
    private const int Width = 40, Height = 20, Count = 24;

    private static uint Colour(int i) => (uint)(0x40 + i * 7) << 16 | (uint)(0xF0 - i * 9) << 8 | (uint)(i * 5);

    private static string Drawings(string kind) => string.Concat(Enumerable.Range(0, Count).Select(i => kind == "canvas"
        ? $"<canvas id=\"i{i}\" width=\"40\" height=\"20\" style=\"display: none\"></canvas>"
        : $"<svg id=\"i{i}\" width=\"40\" height=\"20\" style=\"display: none\"><rect width=\"40\" height=\"20\" fill=\"#{Colour(i):x6}\"></rect></svg>"));

    private static UiPage Page(string body, IResourcePort port = null)
    {
        var text = (TextPort)TextPorts.Vendored;
        Document document = MarkupParser.Parse($"<!DOCTYPE html><html><head><style>body {{ margin: 0; }} iframe {{ border: 0; display: block; }}</style></head><body>{body}</body></html>", "page.html", new AtomTable(), new Diagnostics())!;
        return new UiPage("page.html", document, port ?? new Pngs(), text, new GlyphCache(text));
    }

    private static void Remove(Element element) => element.Parent!.RemoveChild(element);

    /// <summary>Drawing <paramref name="i"/> shown, the one before it removed.</summary>
    private static void Show(Document document, int i)
    {
        if (i > 0 && document.GetElementById($"i{i - 1}") is { } last)
            Remove(last);
        Element element = document.GetElementById($"i{i}")!;
        if (element.Tag == KnownAtoms.Canvas)
        {
            var rows = new byte[Width * Height * 4];
            for (int p = 0; p < rows.Length; p += 4)
                (rows[p], rows[p + 1], rows[p + 2], rows[p + 3]) = ((byte)(Colour(i) >> 16), (byte)(Colour(i) >> 8), (byte)Colour(i), 255);
            CanvasImage.Of(element).Image.SetFrame(rows, Width, Height, Width * 4);
        }
        element.SetAttribute(KnownAtoms.Style, "display: block");
    }

    private static uint Drawn(UiOffscreen target, UiRenderer renderer) => target.Render(renderer)[5 * Width + 5] & 0xFFFFFF;

    [Theory]
    [InlineData("svg")]
    [InlineData("canvas")]
    public void AGoneDrawingsTextureGoesWithIt(string kind)
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page(Drawings(kind));
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        for (int i = 0; i < Count; i++)
        {
            Show(page.Document, i);
            page.Render(renderer, Width, Height);
            Assert.Equal(Colour(i), Drawn(target, renderer));
            Assert.InRange(renderer.TextureCount, 1, 4);                // its own, and those a slot's round may still read
        }
        // The last one goes from a page that draws no further frame.
        Remove(page.Document.GetElementById($"i{Count - 1}")!);
        page.Render(renderer, Width, Height);
        renderer.FreeReleased();
        Assert.Equal(0u, (uint)renderer.TextureCount);
        Assert.Equal(0xFFFFFFu, Drawn(target, renderer));
    }

    /// <summary>The renderer held each gone image's source, its pixels with it.</summary>
    [Fact]
    public void AGoneSvgsSceneIsCollected()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page(Drawings("svg"));
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        List<WeakReference> gone = ShowAll();
        for (int i = 0; i < 3 && gone.Exists(g => g.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        // The last removed may still be named by what the last pass left in its scratch.
        Assert.InRange(gone.Count(g => g.IsAlive), 0, 1);

        [MethodImpl(MethodImplOptions.NoInlining)]
        List<WeakReference> ShowAll()
        {
            var sources = new List<WeakReference>();
            for (int i = 0; i < Count; i++)
            {
                Show(page.Document, i);
                page.Render(renderer, Width, Height);
                target.Render(renderer);
                if (i < Count - 1)
                    sources.Add(new WeakReference(SvgScene.Find(page.Document.GetElementById($"i{i}")!)!.Image));
            }
            return sources;
        }
    }

    /// <summary>Frames in flight still read the drawing the next one replaced: each shows its own, and all but the last are freed once their fences signal.</summary>
    [Theory]
    [InlineData("svg")]
    [InlineData("canvas")]
    public void ATextureOutlivesTheFramesInFlightThatReadIt(string kind)
    {
        if (RenderDevice.Get() is null)
            return;
        var gpu = new Gpu("live-image-release", ["VK_KHR_surface", "VK_EXT_headless_surface"], ScreenPresenter.DeviceExtensions, "llvmpipe");
        using var device = new UiDevice(gpu, null);
        var info = new VkHeadlessSurfaceCreateInfoEXT();
        VkSurfaceKHR surface;
        Gpu.Check(gpu.InstanceApi.vkCreateHeadlessSurfaceEXT(&info, null, &surface), "vkCreateHeadlessSurfaceEXT");
        using ScreenPresenter presenter = ScreenPresenter.TryCreate(gpu, surface, UiDevice.Format, false, new VkExtent2D(Width, Height), out string reason);
        Assert.True(presenter != null, reason);
        UiPage page = Page(Drawings(kind));
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using GpuBuffer pixels = gpu.CreateBuffer(Width * Height * 4, hostVisible: true);
        for (int i = 0; i < Count; i++)
        {
            Show(page.Document, i);
            page.Render(renderer, Width, Height);
            renderer.FreeReleased();
            bool reads = i % 4 == 3;
            Assert.True(presenter.Present(renderer, reads ? pixels : null).Drawn);
            if (reads)
                Assert.Equal(Colour(i), pixels.As<uint>()[5 * Width + 5] & 0xFFFFFF);
            Assert.InRange(renderer.TextureCount, 1, 4);
        }
        Gpu.Check(gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
        presenter.CollectFinished(renderer);
        Assert.Equal(1, renderer.TextureCount);
    }

    /// <summary>A frame's drawings are adopted by its host's store, whose renderer lets go of them too.</summary>
    [Fact]
    public void AFramesGoneDrawingLeavesItsHostsRenderer()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs { Pages = { ["frame.html"] = $"<!DOCTYPE html><html><head><style>body {{ margin: 0; }}</style></head><body>{Drawings("svg")}</body></html>" } };
        UiPage page = Page("""<iframe id="f" src="frame.html" width="40" height="20"></iframe>""", port);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        Document nested = page.View.Frames.ViewOf(page.Document.GetElementById("f")!)!.Document;
        for (int i = 0; i < Count; i++)
        {
            Show(nested, i);
            page.Render(renderer, Width, Height);
            Assert.Equal(Colour(i), Drawn(target, renderer));
            Assert.InRange(renderer.TextureCount, 1, 4);
        }
        Remove(page.Document.GetElementById("f")!);
        page.Render(renderer, Width, Height);
        renderer.FreeReleased();
        Assert.Equal(0, renderer.TextureCount);
    }

    /// <summary>Drawings that come and go while nothing is drawn (a hidden window, a tab not shown) reach no texture; the next frame shows the last.</summary>
    [Fact]
    public void DrawingsNeverDrawnTakeNoTexture()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page(Drawings("svg"));
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        for (int i = 0; i < 5; i++)
        {
            Show(page.Document, i);
            page.Render(renderer, Width, Height);
        }
        Assert.Equal((0, 0), (renderer.TextureCount, renderer.LiveUploads));
        Assert.Equal(Colour(4), Drawn(target, renderer));
        Assert.Equal((1, 1), (renderer.TextureCount, renderer.LiveUploads));
    }

    /// <summary>An image released after the batches that name it were built is left out of a frame drawn from them, and is no change to look for.</summary>
    [Fact]
    public void ADrawingReleasedAfterTheBuildIsLeftOutOfTheFrame()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs { Pages = { ["frame.html"] = $"<!DOCTYPE html><html><head><style>body {{ margin: 0; }}</style></head><body>{Drawings("svg")}</body></html>" } };
        UiPage page = Page("""<iframe id="f" src="frame.html" width="40" height="20"></iframe>""", port);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        Show(page.View.Frames.ViewOf(page.Document.GetElementById("f")!)!.Document, 0);
        page.Render(renderer, Width, Height);
        Assert.Equal(Colour(0), Drawn(target, renderer));
        page.Images.ForgetAdoptedExcept([]);
        Assert.False(renderer.LiveImagesChanged);
        Assert.False(renderer.LiveImagesWaiting);
        Assert.Equal(Colour(0), Drawn(target, renderer));               // its texture is there until the renderer looks
        renderer.FreeReleased();
        Assert.Equal(0xFFFFFFu, Drawn(target, renderer));
        Assert.Equal(0, renderer.TextureCount);
    }

    /// <summary>A lost device's renderer is replaced by another over the same images: the drawings shown are uploaded again, and go as before.</summary>
    [Fact]
    public void ARendererMadeAnewDrawsAndLetsGoAsTheFirstDid()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page(Drawings("svg"));
        using var target = new UiOffscreen(device, Width, Height);
        for (int round = 0; round < 3; round++)
        {
            using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
            page.Render(renderer, Width, Height);
            if (round > 0)
                Assert.Equal(Colour(round * 4 - 1), Drawn(target, renderer));
            for (int i = round * 4; i < round * 4 + 4; i++)
            {
                Show(page.Document, i);
                page.Render(renderer, Width, Height);
                Assert.Equal(Colour(i), Drawn(target, renderer));
            }
            renderer.FreeReleased();
            Assert.InRange(renderer.TextureCount, 1, 4);
        }
    }

    /// <summary>An unregistered live image's texture goes, and its id with its source, though its <c>img</c> stays.</summary>
    [Fact]
    public void AnUnregisteredLiveImagesTextureGoes()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page("""<img src="bn-live:tab" style="display: block">""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        for (int i = 0; i < 8; i++)
        {
            LiveImage live = page.LiveImages.Register("tab");
            live.SetFrame(new byte[Width * Height * 4], Width, Height, Width * 4);
            page.Render(renderer, Width, Height);
            Assert.Equal(0u, Drawn(target, renderer));
            Assert.True(page.LiveImages.Unregister("tab"));
            page.Render(renderer, Width, Height);
            renderer.FreeReleased();
            Assert.Equal(0, renderer.TextureCount);
            Assert.DoesNotContain(Enumerable.Range(0, page.Images.Count), id => page.Images[id].Live != null);
            Assert.Equal(0xFFFFFFu, Drawn(target, renderer));
        }
    }
}
