using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using BlazorNative.Vulkan.Glue;
using Vortice.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// Live images (Mirror-Plan.md N7, Embedding-Requirements ER37): pixels a producer sets from any thread, shown by an
/// <c>img</c> naming them (<c>bn-live:NAME</c>) in a page drawn on lavapipe; uploaded again only for a new version, the
/// page laid out again only for a new size, a name not registered drawing nothing. GPU frames (N8, ER38): images a
/// producer renders on its own submissions, sampled in place once their fence signalled and released once the frames
/// that read them finished.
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

    /// <summary>
    /// A page's inline svgs upload through staging they share (Memory-Plan.md ME14), where each held 64 KiB of its own a frame
    /// slot, and what a large drawing needed goes once no frame has for a while.
    /// </summary>
    [Fact]
    public void ManySvgsShareTheirStaging()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        string icons = string.Concat(Enumerable.Range(0, 40).Select(i => $"<svg width=\"10\" height=\"10\" style=\"position: absolute; left: 0; top: {i % 4}px\"><rect id=\"r{i}\" width=\"10\" height=\"10\" fill=\"#0000ff\"></rect></svg>"));
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("svgs.html", $"<!DOCTYPE html><html><body style=\"margin: 0\">{icons}<svg id=\"large\" width=\"600\" height=\"400\"><rect id=\"big\" width=\"600\" height=\"400\" fill=\"#00ff00\"></rect></svg></body></html>",
            text, new GlyphCache(text));
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        int fill = page.Document.Atoms.Intern("fill");
        page.Render(renderer, Width, Height);
        uint[] pixels = Draw(target, renderer);
        Assert.Equal((0x0000FFu, 0x00FF00u), (pixels[0], pixels[Width - 1]));
        Assert.Equal(41, renderer.LiveUploads);
        Assert.InRange(renderer.LiveStagingBytes, 600 * 400 * 4, 600 * 400 * 4 + 2 * 64 * 1024);

        for (int frame = 0; frame < 60; frame++)
        {
            page.Document.GetElementById("r39")!.SetAttribute(fill, frame % 2 == 0 ? "#ff0000" : "#0000ff");
            page.Render(renderer, Width, Height);
            pixels = Draw(target, renderer);
            Assert.Equal(frame % 2 == 0 ? 0xFF0000u : 0x0000FFu, pixels[5 * Width]);
        }
        Assert.InRange(renderer.LiveStagingBytes, 1, 3 * 64 * 1024);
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

    // ---- GPU frames (Mirror-Plan.md N8, Embedding-Requirements ER38) ----

    /// <summary>
    /// A producer's images on the renderer's device, each filled by its own submission, which signals the fence its frame
    /// names: what a host hands over after importing another device's swapchain images and fences.
    /// </summary>
    private sealed unsafe class Producer : IDisposable
    {
        private readonly Gpu _gpu;
        private readonly GpuImage[] _images;
        private readonly CommandRecorder[] _recorders;
        private readonly GpuBuffer[] _staging;
        private readonly VkFence[] _fences;

        public Producer(UiDevice device, int count, int width, int height)
        {
            _gpu = device.Gpu;
            (Width, Height) = (width, height);
            _images = new GpuImage[count];
            _recorders = new CommandRecorder[count];
            _staging = new GpuBuffer[count];
            _fences = new VkFence[count];
            for (int i = 0; i < count; i++)
            {
                _images[i] = new GpuImage(_gpu, new VkExtent2D(width, height), VkFormat.B8G8R8A8Unorm, VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst | VkImageUsageFlags.TransferSrc, VkImageAspectFlags.Color);
                _recorders[i] = _gpu.CreateRecorder();
                _staging[i] = _gpu.CreateBuffer((ulong)(width * height * 4), hostVisible: true, VkBufferUsageFlags.TransferSrc);
                var info = new VkFenceCreateInfo();
                VkFence fence;
                Gpu.Check(_gpu.Api.vkCreateFence(&info, null, &fence), "vkCreateFence");
                _fences[i] = fence;
            }
        }

        public int Width { get; }
        public int Height { get; }

        /// <summary>Records image <paramref name="index"/>'s rendering of <paramref name="colour"/>, left in <paramref name="layout"/>; submitted by <see cref="Submit"/>.</summary>
        public LiveGpuFrame Prepare(int index, Func<int, int, uint> colour, LiveGpuLayout layout = LiveGpuLayout.ShaderReadOnly)
        {
            Span<byte> rows = new Span<byte>(_staging[index].Mapped, Width * Height * 4);
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    uint rgb = colour(x, y);
                    int at = (y * Width + x) * 4;
                    (rows[at], rows[at + 1], rows[at + 2], rows[at + 3]) = ((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16), 0);
                }
            }
            VkFence fence = _fences[index];
            Gpu.Check(_gpu.Api.vkResetFences(1, &fence), "vkResetFences");
            CommandRecorder recorder = _recorders[index];
            recorder.Begin();
            VkImage image = _images[index].Image;
            Barriers.Image(_gpu, recorder.Buffer, image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
            var region = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageExtent = new VkExtent3D(Width, Height, 1),
            };
            _gpu.Api.vkCmdCopyBufferToImage(recorder.Buffer, _staging[index].Buffer, image, VkImageLayout.TransferDstOptimal, 1, &region);
            Barriers.Image(_gpu, recorder.Buffer, image, VkImageLayout.TransferDstOptimal, (VkImageLayout)layout,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.None);
            recorder.End();
            return new LiveGpuFrame(_gpu.Device.Handle, image.Handle, Width, Height, fence.Handle, LiveGpuFormat.B8G8R8X8, layout);
        }

        /// <summary>Submits image <paramref name="index"/>'s rendering, signalling its fence, and waits for it.</summary>
        public void Submit(int index)
        {
            VkCommandBuffer buffer = _recorders[index].Buffer;
            var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &buffer };
            VkFence fence = _fences[index];
            Gpu.Check(_gpu.Api.vkQueueSubmit(_gpu.Queue, 1, &submit, fence), "vkQueueSubmit");
            Gpu.Check(_gpu.Api.vkWaitForFences(1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        }

        public LiveGpuFrame Render(int index, Func<int, int, uint> colour, LiveGpuLayout layout = LiveGpuLayout.ShaderReadOnly)
        {
            LiveGpuFrame frame = Prepare(index, colour, layout);
            Submit(index);
            return frame;
        }

        public void Dispose()
        {
            _gpu.Api.vkDeviceWaitIdle();
            for (int i = 0; i < _images.Length; i++)
            {
                _images[i].Dispose();
                _recorders[i].Dispose();
                _staging[i].Dispose();
                _gpu.Api.vkDestroyFence(_fences[i], null);
            }
        }
    }

    private static uint Solid(uint colour, int x, int y) => colour;

    /// <summary>
    /// A frame given as an image on the GPU is not read before its fence signalled: until then the page is laid out at its
    /// size and draws nothing there. Once it signalled the image is sampled in place, opaque, with nothing uploaded, and
    /// drawn again without being taken again; the page names the device its frames are made in.
    /// </summary>
    [Fact]
    public void AGpuFrameIsSampledInPlaceOnlyOnceItsFenceSignalled()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        int devices = 0;
        page.DeviceChanged += () => devices++;
        LiveImage live = page.LiveImages.Register("tab");
        var released = new List<ulong>();
        live.Released += frame => released.Add(frame.Image);
        using var producer = new Producer(device, 1, 4, 3);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);

        LiveGpuFrame frame = producer.Prepare(0, Pattern);
        Assert.Equal(1, live.SetFrame(frame));
        Assert.True(live.OnGpu);
        Assert.True(page.Render(renderer, Width, Height));
        Assert.Same(device, page.Device);
        Assert.Equal(1, devices);
        Assert.Equal((4, 3), Box(page));                                // laid out at the frame's size before it is read
        AssertDrawn(Draw(target, renderer), 0, 0, Pattern);            // its fence not signalled: nothing read
        Assert.Equal(0, renderer.GpuFramesTaken);
        Assert.True(renderer.LiveImagesWaiting);
        Assert.False(page.Render(renderer, Width, Height));

        producer.Submit(0);
        Assert.True(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 4, 3, Pattern);
        Assert.Equal(1, renderer.GpuFramesTaken);
        Assert.Equal(0, renderer.LiveUploads);                         // sampled in place: nothing copied
        Assert.False(renderer.LiveImagesWaiting);
        Assert.False(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 4, 3, Pattern);
        Assert.Equal(1, renderer.GpuFramesTaken);
        Assert.Empty(released);                                         // still shown: still the engine's
        Assert.Equal(1, devices);
        Assert.Equal(0, page.Diagnostics.Count);
    }

    /// <summary>
    /// A producer cycling two images, each given again once released: every frame drawn is the one given, each image
    /// released once before it comes back, and once warm nothing is allocated per frame (Design.md §3.2).
    /// </summary>
    [Fact]
    public void GpuFramesCycleThroughTheirImagesWithoutAllocating()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        const int Frames = 60, Warm = 10;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        int releases = 0;
        live.Released += _ => releases++;
        using var producer = new Producer(device, 2, 4, 3);
        LiveGpuFrame[] frames = [producer.Render(0, (x, y) => Solid(0x00FF00, x, y)), producer.Render(1, (x, y) => Solid(0x0000FF, x, y))];
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        long warm = 0;
        for (int i = 0; i < Frames; i++)
        {
            if (i == Warm)
                warm = GC.GetAllocatedBytesForCurrentThread();
            // Asserts only on failure: xUnit's allocate.
            if (releases != Math.Max(i - 1, 0))                         // the frame before the one shown, once it finished
                Assert.Fail($"{releases} releases before frame {i}");
            live.SetFrame(frames[i % 2]);
            if (!page.Render(renderer, Width, Height))
                Assert.Fail($"frame {i} not a change");
            uint pixel = target.Render(renderer)[0] & 0xFFFFFF;
            if (pixel != (i % 2 == 0 ? 0x00FF00u : 0x0000FFu))
                Assert.Fail($"frame {i} drew #{pixel:x6}");
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - warm);
        Assert.Equal(0, renderer.LiveUploads);
    }

    /// <summary>
    /// Releases follow the reads, not the order frames were given. A is shown by a frame the GPU has not been said to
    /// finish; B, given and replaced by C before any frame took it, is released at once, unread, before A; C is then shown
    /// and A is held until the frame that read it is reported finished, after C was shown. Unregistered, C is released once
    /// its last read finished, and a frame given to an image no longer registered is released at once.
    /// </summary>
    [Fact]
    public void AGpuFrameIsReleasedOnceTheFramesThatReadItFinishedInTheOrderTheyFinish()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        var released = new List<ulong>();
        live.Released += frame => released.Add(frame.Image);
        using var producer = new Producer(device, 3, 4, 3);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new OffscreenTarget(device.Gpu, new VkExtent2D(Width, Height), UiDevice.Format);
        using CommandRecorder first = device.Gpu.CreateRecorder(), second = device.Gpu.CreateRecorder();

        int Record(CommandRecorder recorder, bool readBack = false)
        {
            recorder.Begin();
            int number = target.Record(recorder.Buffer, renderer, readBack);
            recorder.End();
            recorder.Submit();
            return number;
        }

        LiveGpuFrame a = producer.Render(0, (x, y) => Solid(0x00FF00, x, y));
        live.SetFrame(a);
        page.Render(renderer, Width, Height);
        int readA = Record(first);                                      // in flight, as far as the renderer knows

        LiveGpuFrame b = producer.Render(1, (x, y) => Solid(0x0000FF, x, y));
        LiveGpuFrame c = producer.Render(2, Pattern, LiveGpuLayout.TransferSource);
        live.SetFrame(b);
        Assert.Empty(released);
        live.SetFrame(c);
        Assert.Equal([b.Image], released);                              // replaced before any frame took it: released unread

        Assert.True(page.Render(renderer, Width, Height));
        int readC = Record(second, readBack: true);                    // C shown, moved from TRANSFER_SRC to be sampled
        Assert.Equal([b.Image], released);                              // A's frame not reported finished: A held
        Assert.True(renderer.LiveImagesWaiting);

        first.Wait();
        renderer.Finished(readA);
        Assert.Equal([b.Image, a.Image], released);                     // after the newer B's release, and after C was shown
        second.Wait();
        renderer.Finished(readC);
        Assert.Equal(2, released.Count);                                // C is shown: still the engine's
        uint[] pixels = target.Pixels.As<uint>()[..(Width * Height)].ToArray();
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        AssertDrawn(pixels, 4, 3, Pattern);
        Assert.Equal(2, renderer.GpuFramesTaken);

        Assert.True(page.LiveImages.Unregister("tab"));
        page.Render(renderer, Width, Height);
        int last = Record(first);
        first.Wait();
        renderer.Finished(last);
        Assert.Equal([b.Image, a.Image, c.Image], released);
        Assert.False(renderer.LiveImagesWaiting);
        LiveGpuFrame late = producer.Render(0, Pattern);
        live.SetFrame(late);
        Assert.Equal(4, released.Count);                                // no longer registered: released at once
        Assert.Equal(2, renderer.GpuFramesReleased);
    }

    /// <summary>
    /// Rows and GPU frames take turns behind one name: rows after a GPU frame are uploaded whole and the GPU frame released
    /// once the frame that drew the rows finished; a GPU frame after rows is sampled with nothing uploaded. A frame of
    /// another device (one lost since) is taken and released unread, the frame shown before it kept.
    /// </summary>
    [Fact]
    public void RowsAndGpuFramesTakeTurnsAndAnotherDevicesFrameIsReleasedUnread()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        var released = new List<ulong>();
        live.Released += frame => released.Add(frame.Image);
        using var producer = new Producer(device, 2, 4, 3);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);

        LiveGpuFrame a = producer.Render(0, (x, y) => Solid(0x00FF00, x, y), LiveGpuLayout.General);
        live.SetFrame(a);
        page.Render(renderer, Width, Height);
        AssertDrawn(Draw(target, renderer), 4, 3, (x, y) => 0x00FF00);

        live.SetFrame(Frame(4, 3, Pattern, out int stride), 4, 3, stride, new PixelRect(0, 0, 1, 1));
        Assert.False(live.OnGpu);
        Assert.True(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 4, 3, Pattern);
        Assert.Equal(4 * 3 * 4, renderer.LiveBytesUploaded);           // after a GPU frame, rows are taken whole
        Assert.Equal([a.Image], released);

        LiveGpuFrame b = producer.Render(1, (x, y) => Solid(0x0000FF, x, y));
        live.SetFrame(b);
        Assert.True(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 4, 3, (x, y) => 0x0000FF);
        Assert.Equal(1, renderer.LiveUploads);

        var foreign = new LiveGpuFrame(1234, 77, 4, 3);
        live.SetFrame(foreign);
        Assert.True(page.Render(renderer, Width, Height));
        AssertDrawn(Draw(target, renderer), 4, 3, (x, y) => 0x0000FF);
        Assert.Equal([a.Image, 77UL], released);
        Assert.False(page.Render(renderer, Width, Height));

        Assert.Throws<ArgumentException>(() => live.SetFrame(new LiveGpuFrame(0, 77, 4, 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => live.SetFrame(new LiveGpuFrame(1, 77, 0, 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => live.SetFrame(new LiveGpuFrame(1, 77, 4, 3, Format: (LiveGpuFormat)50)));
    }

    /// <summary>
    /// Through a screen, its presenter says which frames finished: an off-screen screen's present waits for the frame
    /// before, so the frame it replaces is released while it presents; a GPU frame no longer drawn is released once the
    /// screen is asked (<see cref="UiScreen.CollectFinished"/>), with no frame drawn.
    /// </summary>
    [Fact]
    public void AScreensPresenterReleasesTheGpuFramesItsFramesFinishedReading()
    {
        if (RenderDevice.Get() is null)
            return;
        using UiDevice device = UiDevice.Create("live-image-tests", UiSurface.Offscreen(), "llvmpipe");      // a device of the headless platform's surface
        UiPage page = Page();
        LiveImage live = page.LiveImages.Register("tab");
        var released = new List<ulong>();
        live.Released += frame => released.Add(frame.Image);
        using var producer = new Producer(device, 2, 4, 3);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using UiScreen screen = UiScreen.TryCreate(device, renderer, UiSurface.Offscreen(), mailbox: false, Width, Height, out string reason)!;
        Assert.Null(reason);

        LiveGpuFrame a = producer.Render(0, Pattern);
        live.SetFrame(a);
        page.Render(renderer, Width, Height);
        screen.Present();
        LiveGpuFrame b = producer.Render(1, Pattern);
        live.SetFrame(b);
        Assert.True(page.Render(renderer, Width, Height));
        screen.Present();                                               // waits for A's frame, then shows B
        Assert.Equal([a.Image], released);

        Assert.True(page.LiveImages.Unregister("tab"));
        Assert.True(page.Render(renderer, Width, Height));             // B no longer drawn, its frame not known finished
        Assert.Equal([a.Image], released);
        Assert.True(renderer.LiveImagesWaiting);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (released.Count == 1 && waited.ElapsedMilliseconds < 5000)
            screen.CollectFinished();
        Assert.Equal([a.Image, b.Image], released);
        Assert.False(renderer.LiveImagesWaiting);
    }
}
