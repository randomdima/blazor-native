using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// Live images (Mirror-Plan.md N7, Embedding-Requirements ER37): pixels a producer sets from any thread, shown by an
/// <c>img</c> naming them (<c>bn-live:NAME</c>) in a page drawn on lavapipe; uploaded again only for a new version, the
/// page laid out again only for a new size, a name not registered drawing nothing.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed class LiveImageTests
{
    private const int Width = 32, Height = 16;
    private const uint Background = 0xFF0000;

    private static UiPage Page(string name = "tab")
    {
        var text = (TextPort)TextPorts.Vendored;
        return new UiPage("live.html", $"<!DOCTYPE html><html><body style=\"margin: 0; background: #ff0000\"><img id=\"live\" src=\"bn-live:{name}\" style=\"display: block\"></body></html>",
            text, new GlyphCache(text));
    }

    /// <summary>
    /// A frame's rows, B8G8R8X8 with the X byte 0 (an opaque image must not read it as alpha), padded past each row so the
    /// stride is not the row's width; pixel (x, y) is <paramref name="colour"/>'s.
    /// </summary>
    private static byte[] Frame(int width, int height, Func<int, int, uint> colour, out int stride)
    {
        stride = width * 4 + 12;
        var rows = new byte[stride * height];
        Fill(rows, width, height, stride, colour);
        return rows;
    }

    private static void Fill(byte[] rows, int width, int height, int stride, Func<int, int, uint> colour)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                uint rgb = colour(x, y);
                int at = y * stride + x * 4;
                (rows[at], rows[at + 1], rows[at + 2], rows[at + 3]) = ((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16), 0);
            }
        }
    }

    private static uint Pattern(int x, int y) => (uint)((x * 0x30 & 0xFF) << 16 | (y * 0x40 & 0xFF) << 8 | 0x80);

    private static uint[] Draw(UiOffscreen target, UiRenderer renderer)
    {
        uint[] pixels = target.Render(renderer).ToArray();
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        return pixels;
    }

    private static (int Width, int Height) Box(UiPage page)
    {
        Assert.True(page.View.TryGetClientRect(page.Document.GetElementById("live")!, out LayoutRect rect));
        return (rect.Width / LayoutUnits.PerPixel, rect.Height / LayoutUnits.PerPixel);
    }

    private static void AssertDrawn(uint[] pixels, int width, int height, Func<int, int, uint> colour)
    {
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
                Assert.True((x < width && y < height ? colour(x, y) : Background) == pixels[y * Width + x], $"pixel {x},{y}: #{pixels[y * Width + x]:x6}");
        }
    }

    [Fact]
    public void ALiveImagesFrameIsDrawnOpaqueAtItsSizeInDevicePixels()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        Assert.Equal("bn-live:tab", live.Url);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        AssertDrawn(Draw(target, renderer), 0, 0, Pattern);              // no frame yet: nothing drawn
        Assert.Equal((0, 0), Box(page));

        byte[] rows = Frame(4, 3, Pattern, out int stride);
        Assert.Equal(1, live.SetFrame(rows, 4, 3, stride));
        Assert.True(page.Render(renderer, Width, Height));
        Assert.Equal((4, 3), Box(page));
        AssertDrawn(Draw(target, renderer), 4, 3, Pattern);
        Assert.Equal(1, renderer.LiveUploads);
        Assert.Equal(0, page.Diagnostics.Count);
    }

    /// <summary>At a ratio a live image's natural size is still its frame's in device px: half as many CSS px at 2.</summary>
    [Fact]
    public void AtARatioTheNaturalSizeIsTheFramesDevicePixels()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        page.DeviceScale = 2;
        LiveImage live = page.LiveImages.Register("tab");
        live.SetFrame(Frame(8, 6, Pattern, out int stride), 8, 6, stride);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        Assert.Equal((8, 6), Box(page));                                // device px: 4 × 3 CSS px
        AssertDrawn(Draw(target, renderer), 8, 6, Pattern);            // one texel to a device pixel
    }

    [Fact]
    public void ANewVersionIsUploadedWithoutALayoutAndOnlyItsChangedRectangle()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        byte[] rows = Frame(4, 3, Pattern, out int stride);
        live.SetFrame(rows, 4, 3, stride);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        Draw(target, renderer);
        long whole = renderer.LiveBytesUploaded;
        Assert.Equal(4 * 3 * 4, whole);

        static uint Second(int x, int y) => x == 2 && y == 1 ? 0x00FF00u : Pattern(x, y);
        Fill(rows, 4, 3, stride, Second);
        Assert.Equal(2, live.SetFrame(rows, 4, 3, stride, new PixelRect(2, 1, 1, 1)));
        Assert.True(page.Render(renderer, Width, Height));
        Assert.Equal(0, page.View.LayoutMilliseconds);                 // the same size: nothing laid out
        AssertDrawn(Draw(target, renderer), 4, 3, Second);
        Assert.Equal(whole + 4, renderer.LiveBytesUploaded);           // the one pixel that changed

        // Two versions between frames: the union of what changed is uploaded, once.
        static uint Third(int x, int y) => (x, y) is (0, 0) or (3, 2) ? 0x0000FFu : Second(x, y);
        Fill(rows, 4, 3, stride, Third);
        live.SetFrame(rows, 4, 3, stride, new PixelRect(0, 0, 1, 1));
        live.SetFrame(rows, 4, 3, stride, new PixelRect(3, 2, 1, 1));
        Assert.True(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 4, 3, Third);
        Assert.Equal(3, renderer.LiveUploads);
        Assert.Equal(whole + 4 + 4 * 3 * 4, renderer.LiveBytesUploaded);
    }

    [Fact]
    public void AnUnchangedVersionIsNeitherAChangeNorUploadedAgain()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        live.SetFrame(Frame(4, 3, Pattern, out int stride), 4, 3, stride);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        Assert.True(page.Render(renderer, Width, Height));
        Draw(target, renderer);
        Assert.False(page.Render(renderer, Width, Height));
        Assert.False(renderer.LiveImagesChanged);
        AssertDrawn(Draw(target, renderer), 4, 3, Pattern);             // drawn again from its texture
        Assert.Equal(1, renderer.LiveUploads);
    }

    [Fact]
    public void ANewSizeLaysThePageOutAgainAndUploadsTheWholeFrame()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        live.SetFrame(Frame(4, 3, Pattern, out int stride), 4, 3, stride);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        Draw(target, renderer);

        static uint Bigger(int x, int y) => (uint)(0x102030 + x * 0x010000 + y * 0x000100);
        byte[] bigger = Frame(9, 7, Bigger, out int biggerStride);
        live.SetFrame(bigger, 9, 7, biggerStride, new PixelRect(0, 0, 1, 1));     // a new size is taken whole
        Assert.True(page.Render(renderer, Width, Height));
        Assert.True(page.View.LayoutMilliseconds > 0);
        Assert.Equal((9, 7), Box(page));
        AssertDrawn(Draw(target, renderer), 9, 7, Bigger);
        Assert.Equal(4 * 3 * 4 + 9 * 7 * 4, renderer.LiveBytesUploaded);

        // Smaller again, for a few frames: the retired textures freed once no frame in flight reads them.
        live.SetFrame(Frame(2, 2, Pattern, out int smallStride), 2, 2, smallStride);
        page.Render(renderer, Width, Height);
        for (int i = 0; i < 4; i++)
            AssertDrawn(Draw(target, renderer), 2, 2, Pattern);
        Assert.Equal((2, 2), Box(page));
    }

    [Fact]
    public void AnUnknownNameDrawsNothingUntilRegisteredAndNothingOnceRemoved()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page("later");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        AssertDrawn(Draw(target, renderer), 0, 0, Pattern);
        Assert.Equal(0, page.Diagnostics.Count);                                 // not loaded through the resource port, not reported

        LiveImage live = page.LiveImages.Register("later");
        live.SetFrame(Frame(5, 4, Pattern, out int stride), 5, 4, stride);
        Assert.True(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 5, 4, Pattern);

        Assert.True(page.LiveImages.Unregister("later"));
        Assert.False(live.Registered);
        Assert.True(page.Render(renderer, Width, Height));
        for (int i = 0; i < 4; i++)                                     // past the slots that held its texture
            AssertDrawn(Draw(target, renderer), 0, 0, Pattern);
        Assert.Equal((0, 0), Box(page));
        Assert.False(page.LiveImages.Unregister("later"));
        Assert.Throws<InvalidOperationException>(() => { page.LiveImages.Register("x"); page.LiveImages.Register("x"); });
        Assert.Throws<ArgumentException>(() => page.LiveImages.Register("a b"));
        Assert.Equal(0, page.Diagnostics.Count);
    }

    /// <summary>
    /// A producer sets frames on its own thread while the UI thread renders: every frame drawn is one whole frame the
    /// producer set (the copy is under the image's lock, so no frame is torn), in order, and the last one set is the last
    /// drawn. Once warm, neither thread allocates per frame (Design.md §3.2).
    /// </summary>
    [Fact]
    public void AProducerThreadSetsFramesWhileTheUiThreadRenders()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        const int FrameWidth = 24, FrameHeight = 12, Drawn = 120, Warm = 20;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        // Each frame one colour, its version's 24 bits: a pixel names the frame it came from.
        byte[] rows = Frame(FrameWidth, FrameHeight, (_, _) => 1, out int stride);
        live.SetFrame(rows, FrameWidth, FrameHeight, stride);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        page.Render(renderer, Width, Height);
        target.Render(renderer);

        long producerAllocated = -1;
        bool stop = false;
        var producer = new Thread(() =>
        {
            long before = 0;
            for (int version = 2; !Volatile.Read(ref stop); version++)
            {
                if (version == 100)
                    before = GC.GetAllocatedBytesForCurrentThread();
                for (int y = 0; y < FrameHeight; y++)
                {
                    for (int x = 0; x < FrameWidth; x++)
                    {
                        int at = y * stride + x * 4;
                        (rows[at], rows[at + 1], rows[at + 2]) = ((byte)version, (byte)(version >> 8), (byte)(version >> 16));
                    }
                }
                if (live.SetFrame(rows, FrameWidth, FrameHeight, stride) != version)
                    return;                                             // producerAllocated stays -1: the test fails
            }
            producerAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        });
        producer.Start();
        int drawn = 0, last = 1;
        long warm = 0;
        while (drawn < Drawn)
        {
            if (drawn == Warm)
                warm = GC.GetAllocatedBytesForCurrentThread();
            if (!page.Render(renderer, Width, Height))
                continue;
            ReadOnlySpan<uint> pixels = target.Render(renderer);
            int version = (int)(pixels[0] & 0xFFFFFF);
            for (int y = 0; y < FrameHeight; y++)
            {
                for (int x = 0; x < FrameWidth; x++)
                {
                    if ((pixels[y * Width + x] & 0xFFFFFF) != version)
                        Assert.Fail($"a torn frame: version {pixels[y * Width + x] & 0xFFFFFF} at {x},{y}, {version} at 0,0");
                }
            }
            if (version < last || version > live.Version)
                Assert.Fail($"version {version} drawn after {last}, {live.Version} the latest");
            last = version;
            drawn++;
        }
        long uiAllocated = GC.GetAllocatedBytesForCurrentThread() - warm;
        Volatile.Write(ref stop, true);
        producer.Join();
        Assert.True(page.Render(renderer, Width, Height) || last == live.Version);
        Assert.Equal(live.Version, (int)(target.Render(renderer)[0] & 0xFFFFFF));          // the last frame set is the last drawn
        Assert.False(page.Render(renderer, Width, Height));
        Assert.True(live.Version > 100, $"{live.Version} frames set");
        Assert.Equal(0, producerAllocated);
        Assert.Equal(0, uiAllocated);
    }

    /// <summary>A producer's frames wake the page's loop once until the page takes them, so a burst costs one wake.</summary>
    [Fact]
    public void FramesWakeTheLoopOnceUntilTaken()
    {
        int woken = 0;
        var images = new LiveImages(() => Interlocked.Increment(ref woken));
        LiveImage live = images.Register("tab");
        Assert.Equal(1, woken);
        Assert.True(images.TakePending());
        byte[] rows = new byte[16];
        for (int i = 0; i < 3; i++)
            live.SetFrame(rows, 2, 2, 8);
        Assert.Equal(2, woken);
        Assert.True(images.Pending);
        Assert.True(images.TakePending());
        Assert.False(images.Pending);
        live.SetFrame(rows, 2, 2, 8);
        Assert.Equal(3, woken);
        Assert.Throws<ArgumentException>(() => live.SetFrame(rows, 2, 3, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => live.SetFrame(rows, 2, 2, 7));
        images.TakePending();
        images.Unregister("tab");
        images.TakePending();
        live.SetFrame(rows, 2, 2, 8);                                   // still taken, shown nowhere, no wake
        Assert.Equal(4, woken);
        Assert.False(images.Pending);
    }
}
