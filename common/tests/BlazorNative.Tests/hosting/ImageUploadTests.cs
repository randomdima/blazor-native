using System.Runtime.InteropServices;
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
/// Images uploaded by the frame that first draws them (Performance-Plan.md P29), not by a submission of their own the UI
/// thread waits for. Drawn on lavapipe, submissions and waits counted at the device's entry points.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed unsafe class ImageUploadTests
{
    private const int Width = 100, Height = 50;
    private const string Small = "40x40/", Large = "400x300/";

    private static nint _submit, _wait;
    private static int _submits, _waits;

    [UnmanagedCallersOnly]
    private static VkResult CountedSubmit(nint queue, uint count, nint submits, ulong fence)
    {
        _submits++;
        return ((delegate* unmanaged<nint, uint, nint, ulong, VkResult>)_submit)(queue, count, submits, fence);
    }

    [UnmanagedCallersOnly]
    private static VkResult CountedWait(nint device, uint count, nint fences, uint all, ulong timeout)
    {
        _waits++;
        return ((delegate* unmanaged<nint, uint, nint, uint, ulong, VkResult>)_wait)(device, count, fences, all, timeout);
    }

    private static nint Replace(UiDevice device, string name, nint function)
    {
        object api = device.Gpu.Api;
        var field = api.GetType().GetField(name + "_ptr")!;
        nint before = (nint)((PFN_vkVoidFunction)field.GetValue(api)!).Value;
        field.SetValue(api, new PFN_vkVoidFunction((delegate* unmanaged<void>)function));
        return before;
    }

    private static UiPage Page(string image, int count = 1)
    {
        var text = (TextPort)TextPorts.Vendored;
        string images = string.Concat(Enumerable.Range(0, count).Select(i => $"<img id=\"i{i}\" src=\"{image}{i}.png\" style=\"position: absolute; left: {i * 10}px; top: 0\">"));
        Document document = MarkupParser.Parse($"<!DOCTYPE html><html><head><style>body {{ margin: 0; }}</style></head><body>{images}</body></html>", "page.html", new AtomTable(), new Diagnostics())!;
        return new UiPage("page.html", document, new Pngs(), text, new GlyphCache(text));
    }

    private static void Show(UiPage page, UiRenderer renderer)
    {
        for (int i = 0; i < 3000; i++)
        {
            page.Render(renderer, Width, Height);
            if (!page.Loading)
                return;
            Thread.Sleep(2);
        }
        Assert.Fail("an image did not arrive");
    }

    private static uint Red(int n) => (uint)Pngs.Red(n) << 16;

    private static ScreenPresenter Presenter(Gpu gpu)
    {
        var info = new VkHeadlessSurfaceCreateInfoEXT();
        VkSurfaceKHR surface;
        Gpu.Check(gpu.InstanceApi.vkCreateHeadlessSurfaceEXT(&info, null, &surface), "vkCreateHeadlessSurfaceEXT");
        ScreenPresenter presenter = ScreenPresenter.TryCreate(gpu, surface, UiDevice.Format, false, new VkExtent2D(Width, Height), out string reason);
        Assert.True(presenter != null, reason);
        return presenter;
    }

    /// <summary>Building the instances of new images submits nothing and waits for nothing, and the one submission of their frame shows them.</summary>
    [Theory]
    [InlineData(Small, true)]
    [InlineData(Large, true)]
    [InlineData(Small, false)]
    [InlineData(Large, false)]
    public void NewImagesAreUploadedByTheFrameThatDrawsThem(string size, bool vulkan13)
    {
        if (RenderDevice.Get() is null)
            return;
        using UiDevice device = UiDevice.Create("image-upload", surface: null, preferredDevice: "llvmpipe", vulkan13: vulkan13);
        UiPage page = Page(size, count: 4);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        _submit = Replace(device, "vkQueueSubmit", (nint)(delegate* unmanaged<nint, uint, nint, ulong, VkResult>)&CountedSubmit);
        _wait = Replace(device, "vkWaitForFences", (nint)(delegate* unmanaged<nint, uint, nint, uint, ulong, VkResult>)&CountedWait);
        (_submits, _waits) = (0, 0);

        Show(page, renderer);
        Assert.Equal((0, 0, 0), (_submits, _waits, renderer.ImageUploads));
        uint[] pixels = target.Render(renderer).ToArray();
        Assert.Equal((1, 1, 4), (_submits, _waits, renderer.ImageUploads));
        for (int i = 0; i < 4; i++)
            Assert.Equal(Red(i), pixels[i * 10] & 0xFFFFFF);

        Assert.Equal(Red(0), target.Render(renderer)[0] & 0xFFFFFF);
        Assert.Equal(4, renderer.ImageUploads);                 // once an image
        Assert.Equal(0, renderer.RetiredStagingCount);
    }

    /// <summary>
    /// Frames in flight, each the first to show another image: every one shows its own, and a large upload's staging outlives
    /// the frame that copies from it only until its fence signals.
    /// </summary>
    [Theory]
    [InlineData(Small)]
    [InlineData(Large)]
    public void EachFrameInFlightShowsItsOwnNewImage(string size)
    {
        if (RenderDevice.Get() is null)
            return;
        var gpu = new Gpu("image-upload", ["VK_KHR_surface", "VK_EXT_headless_surface"], ScreenPresenter.DeviceExtensions, "llvmpipe");
        using var device = new UiDevice(gpu, null);
        using ScreenPresenter presenter = Presenter(gpu);
        UiPage page = Page(size);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using GpuBuffer pixels = gpu.CreateBuffer(Width * Height * 4, hostVisible: true);
        Element img = page.Document.GetElementById("i0")!;
        for (int i = 0; i < 24; i++)
        {
            img.SetAttribute(KnownAtoms.Src, $"{size}{i}.png");
            Show(page, renderer);
            bool reads = i % 4 == 3;
            Assert.True(presenter.Present(renderer, reads ? pixels : null).Drawn);
            if (reads)
                Assert.Equal(Red(i), pixels.As<uint>()[0] & 0xFFFFFF);
            Assert.InRange(renderer.RetiredStagingCount, 0, 3);
        }
        Assert.Equal(24, renderer.ImageUploads);
        Gpu.Check(gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
        presenter.CollectFinished(renderer);
        Assert.False(renderer.LiveImagesWaiting);
        Assert.Equal(0, renderer.RetiredStagingCount);
    }

    /// <summary>A page built and never drawn (a hidden window's) uploads nothing; drawn later, it shows the image of its last build.</summary>
    [Fact]
    public void ImagesOfFramesNeverDrawnAreNotUploaded()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page(Large);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        Element img = page.Document.GetElementById("i0")!;
        for (int i = 0; i < 5; i++)
        {
            img.SetAttribute(KnownAtoms.Src, $"{Large}{i}.png");
            Show(page, renderer);
        }
        Assert.Equal((0, 0), (renderer.ImageUploads, renderer.TextureCount));
        Assert.Equal(Red(4), target.Render(renderer)[0] & 0xFFFFFF);
        Assert.Equal((1, 1), (renderer.ImageUploads, renderer.TextureCount));
    }

    /// <summary>Pixels dropped between the build and the frame (Memory-Plan.md ME15) leave that image out, not the others.</summary>
    [Fact]
    public void AnImageWhosePixelsWentBeforeItsFrameIsLeftOut()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page(Small, count: 2);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, Width, Height);
        Show(page, renderer);
        DecodedImage first = Enumerable.Range(0, page.Images.Count).Select(i => page.Images[i]).First(image => image.Rgba.Length > 0 && image.Rgba[0] == Pngs.Red(0));
        first.Rgba = [];
        uint[] pixels = target.Render(renderer).ToArray();
        Assert.Equal((0xFFFFFFu, Red(1)), (pixels[0] & 0xFFFFFF, pixels[10] & 0xFFFFFF));
        Assert.Equal(1, renderer.ImageUploads);
    }

    /// <summary>Another document's images before the first one's were ever drawn.</summary>
    [Fact]
    public void AnotherDocumentsImagesReplaceThoseNotYetUploaded()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage first = Page(Large, count: 3), second = Page(Small);
        using var renderer = new UiRenderer(device, first.Glyphs, first.Images);
        using var target = new UiOffscreen(device, Width, Height);
        Show(first, renderer);
        renderer.SetImages(second.Images);
        second.Render(renderer, Width, Height);
        Show(second, renderer);
        Assert.Equal(Red(0), target.Render(renderer)[0] & 0xFFFFFF);
        Assert.Equal(1, renderer.ImageUploads);
    }
}
