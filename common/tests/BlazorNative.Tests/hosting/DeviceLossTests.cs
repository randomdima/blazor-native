using System.Runtime.InteropServices;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using BlazorNative.Vulkan.Glue;
using Vortice.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The screen and the renderer when Vulkan calls fail: a lost device, a failed recording, images replaced. The screen
/// presents to VK_EXT_headless_surface on lavapipe; a failure is simulated by pointing a Vortice entry point
/// (<c>VkDeviceApi.vk…_ptr</c>, a read-only field set by reflection) at a function returning the error.
/// </summary>
[Collection(TextPorts.Collection)]
public unsafe class DeviceLossTests(ITestOutputHelper output)
{
    private const int Width = 64, Height = 48;

    /// <summary>A device on lavapipe that presents to a headless surface, and a screen on it; null without a device, when none is required.</summary>
    private (UiDevice Device, ScreenPresenter Presenter)? Open()
    {
        if (RenderDevice.Get(output) is null)
            return null;
        var gpu = new Gpu("device-loss", ["VK_KHR_surface", "VK_EXT_headless_surface"], ScreenPresenter.DeviceExtensions, "llvmpipe");
        var device = new UiDevice(gpu, null);
        var info = new VkHeadlessSurfaceCreateInfoEXT();
        VkSurfaceKHR surface;
        Gpu.Check(gpu.InstanceApi.vkCreateHeadlessSurfaceEXT(&info, null, &surface), "vkCreateHeadlessSurfaceEXT");
        ScreenPresenter presenter = ScreenPresenter.TryCreate(gpu, surface, UiDevice.Format, false, new VkExtent2D(Width, Height), out string reason);
        Assert.True(presenter != null, reason);
        return (device, presenter);
    }

    private static UiRenderer Renderer(UiDevice device)
    {
        (_, DocumentView view) = MarkupPage.Load("<!DOCTYPE html><html><body style=\"margin: 0; background: #369; font-family: sans-serif\">lost</body></html>");
        view.Update(Width, Height);
        var renderer = new UiRenderer(device, new GlyphCache((TextPort)TextPorts.Vendored));
        renderer.SetDisplayList(view.List);
        return renderer;
    }

    /// <summary>Points <paramref name="api"/>'s entry point <paramref name="name"/> (without "_ptr") at <paramref name="function"/>; the one it replaced.</summary>
    private static nint Replace(object api, string name, nint function)
    {
        var field = api.GetType().GetField(name + "_ptr")!;
        nint before = (nint)((PFN_vkVoidFunction)field.GetValue(api)!).Value;
        field.SetValue(api, new PFN_vkVoidFunction((delegate* unmanaged<void>)function));
        return before;
    }

    [UnmanagedCallersOnly]
    private static VkResult LostWaitIdle(nint device) => VkResult.ErrorDeviceLost;

    [UnmanagedCallersOnly]
    private static VkResult LostWaitForFences(nint device, uint count, nint fences, uint all, ulong timeout) => VkResult.ErrorDeviceLost;

    private static nint _destroySwapchain, _destroySurface;
    private static int _swapchainsDestroyed, _surfacesDestroyed;

    [UnmanagedCallersOnly]
    private static void CountedDestroySwapchain(nint device, ulong swapchain, nint allocator)
    {
        _swapchainsDestroyed++;
        ((delegate* unmanaged<nint, ulong, nint, void>)_destroySwapchain)(device, swapchain, allocator);
    }

    [UnmanagedCallersOnly]
    private static void CountedDestroySurface(nint instance, ulong surface, nint allocator)
    {
        _surfacesDestroyed++;
        ((delegate* unmanaged<nint, ulong, nint, void>)_destroySurface)(instance, surface, allocator);
    }

    /// <summary>
    /// A device lost while presenting (Review-Plan A7): the present fails with VK_ERROR_DEVICE_LOST, and disposing the
    /// screen and the renderer still destroys what they made, from the swapchain to the surface, where it threw out of the
    /// swapchain's wait.
    /// </summary>
    [Fact]
    public void ALostDeviceStillDisposesTheScreenAndTheRenderer()
    {
        if (Open() is not var (device, presenter))
            return;
        using (device)
        {
            UiRenderer renderer = Renderer(device);
            Assert.True(presenter.Present(renderer).Drawn);
            Gpu.Check(device.Gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");     // the frame done: nothing in flight is destroyed

            Replace(device.Gpu.Api, "vkDeviceWaitIdle", (nint)(delegate* unmanaged<nint, VkResult>)&LostWaitIdle);
            Replace(device.Gpu.Api, "vkWaitForFences", (nint)(delegate* unmanaged<nint, uint, nint, uint, ulong, VkResult>)&LostWaitForFences);
            _destroySwapchain = Replace(device.Gpu.Api, "vkDestroySwapchainKHR", (nint)(delegate* unmanaged<nint, ulong, nint, void>)&CountedDestroySwapchain);
            _destroySurface = Replace(device.Gpu.InstanceApi, "vkDestroySurfaceKHR", (nint)(delegate* unmanaged<nint, ulong, nint, void>)&CountedDestroySurface);
            (_swapchainsDestroyed, _surfacesDestroyed) = (0, 0);

            VulkanFailure lost = Assert.Throws<VulkanFailure>(() => presenter.Present(renderer));
            Assert.Equal(VkResult.ErrorDeviceLost, lost.Result);
            presenter.Dispose();
            renderer.Dispose();
            Assert.Equal((1, 1), (_swapchainsDestroyed, _surfacesDestroyed));
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult FailingBegin(nint commands, nint info) => VkResult.ErrorOutOfHostMemory;

    /// <summary>
    /// A frame whose recording fails leaves its slot's fence signalled, so the frames after it draw: it was reset before
    /// the recording, and the slot's next frame waited on it for ever.
    /// </summary>
    [Fact]
    public void AFrameFailedWhileRecordingDoesNotStopTheNext()
    {
        if (Open() is not var (device, presenter))
            return;
        using (device)
        using (presenter)
        using (UiRenderer renderer = Renderer(device))
        {
            Assert.True(presenter.Present(renderer).Drawn);
            nint begin = Replace(device.Gpu.Api, "vkBeginCommandBuffer", (nint)(delegate* unmanaged<nint, nint, VkResult>)&FailingBegin);
            Assert.Equal(VkResult.ErrorOutOfHostMemory, Assert.Throws<VulkanFailure>(() => presenter.Present(renderer)).Result);
            Replace(device.Gpu.Api, "vkBeginCommandBuffer", begin);
            Assert.True(Finishes(() =>
            {
                for (int i = 0; i < 4; i++)
                    presenter.Present(renderer);
            }), "the frames after the failed one do not finish");
        }
    }

    /// <summary>
    /// The host's device lost while a page is shown (Review-Plan A8): its second device's renderer draws the page from its
    /// display list. The page had not changed, so its update gave the new renderer nothing, and the window stayed blank until
    /// input came.
    /// </summary>
    [Fact]
    public void AfterALostDeviceTheNextRendererDrawsThePage()
    {
        if (RenderDevice.Get(output) is null)
            return;
        var text = (TextPort)TextPorts.Vendored;
        var page = new App.UiPage("lost.html", "<!DOCTYPE html><html><body style=\"margin: 0; background: #336699\"></body></html>", text, new GlyphCache(text));
        var frames = new List<uint>();
        int code = App.UiHost.WithDevice("device-loss", null, page, "llvmpipe", (device, renderer) =>
        {
            page.Render(renderer, Width, Height);
            using var target = new UiOffscreen(device, Width, Height);
            frames.Add(target.Render(renderer)[0] & 0xFFFFFF);
            if (frames.Count == 1)
                throw new VulkanException("the device was lost (simulated)", VkResult.ErrorDeviceLost);
            return 0;
        });
        Assert.Equal(0, code);
        Assert.Equal([0x336699u, 0x336699u], frames);
    }

    /// <summary>Whether <paramref name="frames"/> ends within 20 s: a frame waiting on a fence nothing signals never does.</summary>
    private static bool Finishes(Action frames) => Task.Run(frames).Wait(TimeSpan.FromSeconds(20));

    [Fact]
    public void TheHeadlessSwapchainCanBeReadBack()
    {
        if (Open() is not var (device, presenter))
            return;
        using (device)
        using (presenter)
        using (UiRenderer renderer = Renderer(device))
        {
            Assert.True(presenter.CanReadBack, "lavapipe's headless surface supports TRANSFER_SRC");
            using GpuBuffer pixels = device.Gpu.CreateBuffer(Width * Height * 4, hostVisible: true);
            Assert.True(presenter.Present(renderer, pixels).Drawn);
            Assert.Equal(0x336699u, pixels.As<uint>()[0] & 0xFFFFFF);       // the body's background, as B8G8R8A8
        }
    }

    /// <summary>
    /// Another document's images given to a renderer whose list is unchanged: the next frame builds its batches anew
    /// against them, where it drew with the textures just destroyed (KeyNotFoundException).
    /// </summary>
    [Fact]
    public void NewImagesRebuildTheBatches()
    {
        if (RenderDevice.Get(output) is not { } device)
            return;
        (_, LayoutEngine first) = ReferencePages.Layout("07-images");
        (_, LayoutEngine second) = ReferencePages.Layout("07-images");
        var list = new DisplayList();
        new Painter(first).Paint(list);
        using var renderer = new UiRenderer(device, RenderDevice.Glyphs.Value, first.Images);
        renderer.SetDisplayList(list);
        using var target = new UiOffscreen(device, list.Width, list.Height);
        uint[] before = target.Render(renderer).ToArray();
        Assert.True(renderer.ImageCount > 0);
        renderer.SetImages(second.Images);
        Assert.Equal(before, target.Render(renderer).ToArray());
    }
}
