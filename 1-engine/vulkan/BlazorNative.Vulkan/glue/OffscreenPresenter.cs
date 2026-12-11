using System;
using Vortice.Vulkan;

namespace BlazorNative.Vulkan.Glue;

/// <summary>What <see cref="UiScreen"/> presents through: a swapchain on a surface, or an image off the screen.</summary>
internal interface IPresenter : IDisposable
{
    VkExtent2D Extent { get; }
    VkExtent2D RequestedExtent { get; set; }
    bool CanReadBack { get; }
    bool Translucent { get; }
    bool PresentWait { get; }
    ScreenPresenter.FrameTimes Present(UiRenderer renderer, GpuBuffer readBack = null);
    bool SurfaceChanged();
    double WaitForShown(int timeoutMilliseconds);
    bool MeasureShown();
    void TakeShown(System.Collections.Generic.List<double> into);

    /// <summary>Tells <paramref name="renderer"/> which of its frames the GPU finished, without waiting (<see cref="UiRenderer.Finished"/>).</summary>
    void CollectFinished(UiRenderer renderer);
}

/// <summary>
/// A screen with no surface (<see cref="UiSurfaceKind.Offscreen"/>, the headless platform): each frame is drawn into one
/// image of the requested extent and submitted, never shown. One frame in flight: a present waits for the one before it.
/// On dispose the last frame is read back for the surface's <see cref="UiSurface.LastFrame"/>, if it has one.
/// </summary>
internal sealed class OffscreenPresenter : IPresenter
{
    private readonly Gpu _gpu;
    private readonly VkFormat _format;
    private readonly CommandRecorder _recorder;
    private readonly Framebuffers _framebuffers;
    private readonly UiFrameSink _lastFrame;
    private GpuImage _image;
    private bool _submitted;
    private UiRenderer _renderer;
    private int _recorded;                              // the renderer's number of the frame submitted

    /// <summary>How the last frame left the image; null before the first, and after a new image.</summary>
    private ImageWrite? _written;

    public OffscreenPresenter(Gpu gpu, VkFormat format, VkExtent2D requested, UiFrameSink lastFrame)
    {
        _gpu = gpu;
        _format = format;
        _lastFrame = lastFrame;
        _recorder = gpu.CreateRecorder();
        _framebuffers = new Framebuffers(gpu);
        RequestedExtent = requested;
        CreateImage();
    }

    public VkExtent2D Extent { get; private set; }
    public VkExtent2D RequestedExtent { get; set; }
    public bool CanReadBack => true;
    public bool Translucent => false;
    public bool PresentWait => false;

    private void CreateImage()
    {
        WaitForFrame();
        _framebuffers.Drop();
        _image?.Dispose();
        _image = null;
        _written = null;
        Extent = RequestedExtent;
        if (Extent.width > 0 && Extent.height > 0)
            _image = new GpuImage(_gpu, Extent, _format, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc, VkImageAspectFlags.Color);
    }

    private void WaitForFrame()
    {
        if (_submitted)
        {
            _recorder.Wait();
            _renderer?.Finished(_recorded);
        }
        _submitted = false;
    }

    public void CollectFinished(UiRenderer renderer)
    {
        if (_submitted && renderer == _renderer && _recorder.Done)
            renderer.Finished(_recorded);
    }

    public ScreenPresenter.FrameTimes Present(UiRenderer renderer, GpuBuffer readBack = null)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_image == null)
            return new ScreenPresenter.FrameTimes(start, 0, 0, 0, 0, Recreated: false, Drawn: false, Shown: false);
        WaitForFrame();
        renderer.ReadGpuTime();
        long ready = System.Diagnostics.Stopwatch.GetTimestamp();
        _recorder.Begin();
        _renderer = renderer;
        _recorded = renderer.Record(_recorder.Buffer, _image.Image, _image.View, _framebuffers.For(renderer.RenderPass, 0, 1, _image.View, Extent), Extent);
        _written = ImageWrite.ColourAttachment;
        if (readBack != null)
        {
            Barriers.ReadBack(_gpu, _recorder.Buffer, _image.Image, ImageWrite.ColourAttachment, Extent, readBack);
            _written = new ImageWrite(VkImageLayout.TransferSrcOptimal, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
        }
        _recorder.End();
        long recorded = System.Diagnostics.Stopwatch.GetTimestamp();
        _recorder.Submit();
        _submitted = true;
        long submitted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (readBack != null)
            WaitForFrame();
        static double Milliseconds(long from, long to) => (to - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return new ScreenPresenter.FrameTimes(ready, Milliseconds(start, ready), Milliseconds(ready, recorded), Milliseconds(recorded, submitted), 0, Recreated: false);
    }

    /// <summary>Whether the requested extent differs from the image's; makes the image anew at it if so.</summary>
    public bool SurfaceChanged()
    {
        if (RequestedExtent.width == Extent.width && RequestedExtent.height == Extent.height)
            return false;
        CreateImage();
        return true;
    }

    public double WaitForShown(int timeoutMilliseconds) => 0;

    public bool MeasureShown() => false;

    public void TakeShown(System.Collections.Generic.List<double> into)
    {
    }

    /// <summary>Reads the last frame back for <see cref="_lastFrame"/>, once the GPU finished it.</summary>
    private void DeliverLastFrame()
    {
        if (_lastFrame == null || _image == null || _written is not { } written)
            return;
        WaitForFrame();
        using GpuBuffer pixels = _gpu.CreateBuffer((ulong)Extent.width * Extent.height * 4, hostVisible: true);
        _recorder.Begin();
        Barriers.ReadBack(_gpu, _recorder.Buffer, _image.Image, written, Extent, pixels);
        _recorder.End();
        _recorder.SubmitAndWait();
        _lastFrame(pixels.As<uint>()[..(int)(Extent.width * Extent.height)], (int)Extent.width, (int)Extent.height);
    }

    /// <summary>Destroys everything it made, the device lost or not; the last frame goes to the sink only while the device lives.</summary>
    public void Dispose()
    {
        try
        {
            DeliverLastFrame();
        }
        catch (VulkanFailure)
        {
            // A lost device has no frame to give; the loss itself is reported by whatever met it first.
        }
        finally
        {
            _gpu.Api.vkDeviceWaitIdle();
            _framebuffers.Drop();
            _image?.Dispose();
            _recorder.Dispose();
        }
    }
}
