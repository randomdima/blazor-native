using System;
using BlazorNative.Vulkan.Glue;
using Vortice.Vulkan;

namespace BlazorNative.Vulkan
{
    /// <summary>The renderer's Vulkan device: an instance and a graphics queue (with the screen's extensions when it presents).</summary>
    public sealed class UiDevice : IDisposable
    {
        /// <summary>What the renderer draws into: the off-screen targets' and the screen's format, blended in its own (sRGB) space.</summary>
        /// <remarks>Android's swapchains need not offer B8G8R8A8; its compatibility definition requires R8G8B8A8.</remarks>
        public static VkFormat Format => OperatingSystem.IsAndroid() ? VkFormat.R8G8B8A8Unorm : VkFormat.B8G8R8A8Unorm;

        internal UiDevice(Gpu gpu, UiSurface surface)
        {
            Gpu = gpu;
            Surface = surface;
        }

        internal Gpu Gpu { get; }

        /// <summary>The kind of surface the device can present to; null for one that only renders off the screen.</summary>
        public UiSurface Surface { get; }
        public bool CanPresent => Surface != null;
        public string Name => Gpu.Name;

        /// <summary>
        /// The device's Vulkan handles, for a host that makes GPU frames of its live images in it (<see cref="Images.LiveGpuFrame"/>,
        /// Mirror-Plan.md N8): it imports its producer's images and fences into <see cref="Handle"/>, usable on
        /// <see cref="QueueFamily"/>. The renderer owns the device; a host never destroys it or submits to its queue.
        /// </summary>
        public VkInstance Instance => Gpu.Instance;
        public VkPhysicalDevice PhysicalDevice => Gpu.PhysicalDevice;
        public VkDevice Handle => Gpu.Device;
        public uint QueueFamily => Gpu.QueueFamily;

        /// <summary>Draws with Vulkan 1.3's dynamic rendering and synchronization2; else with 1.1's render pass and barriers.</summary>
        public bool Vulkan13 => Gpu.Vulkan13;

        /// <summary>Its screens can wait until a present is shown (VK_KHR_present_id and VK_KHR_present_wait, where offered: Tech-Debt S64).</summary>
        public bool PresentWait => Gpu.PresentWait;

        /// <summary>A device for <paramref name="application"/>; with <paramref name="screen"/>, one that can present to the display.</summary>
        public static UiDevice Create(string application, bool screen, string preferredDevice = null)
            => Create(application, screen ? UiSurface.Screen : null, preferredDevice);

        /// <summary>A device for <paramref name="application"/> that can present to <paramref name="surface"/>'s kind; with none, off the screen only.</summary>
        /// <param name="preferredDevice">Part of a device's name to prefer: llvmpipe (lavapipe) renders the same frames on any host.</param>
        /// <param name="vulkan13">False draws as on a Vulkan 1.1 device: tests of that path.</param>
        /// <exception cref="VulkanException">No Vulkan, or no device that draws.</exception>
        /// <param name="pipelineStore">Where the device's pipeline cache is kept between runs (<see cref="PipelineCacheReport"/>); null: nowhere, each run compiles its pipelines.</param>
        public static UiDevice Create(string application, UiSurface surface, string preferredDevice = null, bool vulkan13 = true, IUiPipelineStore pipelineStore = null)
        {
            try
            {
                var device = new UiDevice(new Gpu(application, surface?.InstanceExtensions, surface?.DeviceExtensions, preferredDevice, vulkan13), surface);
                try
                {
                    device.OpenPipelineCache(pipelineStore);
                }
                catch
                {
                    device.Dispose();
                    throw;
                }
                return device;
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
            catch (InvalidOperationException e)
            {
                throw new VulkanException(e.Message, VkResult.ErrorInitializationFailed);   // no device, or none with a graphics queue
            }
        }

        private IUiPipelineStore _pipelineStore;

        /// <summary>A stored pipeline cache larger than this is not read: no cache of the renderer's few pipelines comes near it.</summary>
        public const int PipelineCacheMaxBytes = PipelineCache.MaxBytes;

        /// <summary>The key of this device's cache in its store: one per vendor and device, so each GPU of a machine keeps its own.</summary>
        internal string PipelineCacheKey => $"pipelines-{Gpu.VendorId:x4}-{Gpu.DeviceId:x4}";

        /// <summary>What became of the stored pipeline cache at startup (loaded, none yet, dropped and why), for the app's log; null without a store.</summary>
        public string PipelineCacheReport { get; private set; }

        /// <summary>Pipelines created on the device, and the milliseconds their creation took (a cache hit's or a compile's).</summary>
        public int PipelinesCreated => Gpu.Pipelines?.Created ?? 0;
        public double PipelineMilliseconds => Gpu.Pipelines == null ? 0 : Gpu.Pipelines.CreateTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        /// <summary>Bytes of pipeline data the cache started with; 0 when it started empty.</summary>
        public int PipelineCacheLoadedBytes => Gpu.Pipelines?.LoadedBytes ?? 0;

        private void OpenPipelineCache(IUiPipelineStore store)
        {
            _pipelineStore = store;
            byte[] stored = null;
            string where = null;
            if (store != null)
            {
                try
                {
                    where = store.Describe(PipelineCacheKey);
                    stored = store.Load(PipelineCacheKey);
                }
                catch (Exception e)                                 // a store's failure must not stop the app: it starts without a cache
                {
                    PipelineCacheReport = $"the pipeline cache could not be read from {where}: {e.Message}";
                    _pipelineStore = null;
                }
            }
            PipelineCache cache = Gpu.OpenPipelineCache(stored);
            if (_pipelineStore == null)
                return;
            PipelineCacheReport = cache.Dropped != null ? $"the pipeline cache at {where} was dropped ({cache.Dropped}): its pipelines are compiled again"
                : cache.LoadedBytes > 0 ? $"the pipeline cache: {Kib(cache.LoadedBytes)} loaded from {where}"
                : $"the pipeline cache: none yet at {where}";
        }

        /// <summary>
        /// Saves the pipeline cache to its store when it gained entries since it was loaded or last saved: after the first frame
        /// and at exit (Performance-Plan.md P27). What was saved, for the app's log; null when nothing was (no store, nothing new).
        /// Never throws: a cache that cannot be saved is reported, and the next run compiles again.
        /// </summary>
        /// <param name="reportUnchanged">Reports the pipelines' time also when nothing was saved (at exit).</param>
        /// <remarks>Not on a lost device: its cache may hold what the loss left half made.</remarks>
        public string SavePipelineCache(bool reportUnchanged = false)
        {
            if (Gpu.Pipelines == null)
                return null;
            if (_pipelineStore == null)
                return reportUnchanged && PipelinesCreated > 0 ? $"{PipelinesCreated} pipelines made in {PipelineMilliseconds:F1} ms, no pipeline cache kept" : null;
            string where = null;
            try
            {
                where = _pipelineStore.Describe(PipelineCacheKey);
                byte[] bytes = Gpu.Pipelines.TakeChanged();
                string made = $"{PipelinesCreated} pipelines made in {PipelineMilliseconds:F1} ms";
                if (bytes == null)
                    return reportUnchanged ? $"the pipeline cache: {made}, none new" : null;
                return _pipelineStore.Save(PipelineCacheKey, bytes) ? $"the pipeline cache: {made}; {Kib(bytes.Length)} saved to {where}"
                    : $"the pipeline cache: {made}; it could not be saved to {where}";
            }
            catch (Exception e)
            {
                return $"the pipeline cache could not be saved to {where}: {e.Message}";
            }
        }

        private static string Kib(int bytes) => $"{(bytes + 1023) / 1024} KiB";

        public void Dispose() => Gpu.Dispose();
    }

    /// <summary>A failed Vulkan call; <see cref="DeviceLost"/> when the GPU went away and everything must be made anew.</summary>
    public sealed class VulkanException(string message, VkResult result) : Exception(message)
    {
        public VkResult Result => result;
        public bool DeviceLost => result == VkResult.ErrorDeviceLost;
    }

    /// <summary>Frames rendered into an image off the screen and read back: references, tests, the harness.</summary>
    public sealed class UiOffscreen : IDisposable
    {
        private readonly OffscreenTarget _target;
        private readonly CommandRecorder _recorder;

        public UiOffscreen(UiDevice device, int width, int height)
        {
            _target = new OffscreenTarget(device.Gpu, new VkExtent2D(width, height), UiDevice.Format);
            _recorder = device.Gpu.CreateRecorder();
        }

        public int Width => (int)_target.Extent.width;
        public int Height => (int)_target.Extent.height;

        /// <summary>Renders the renderer's display list and waits; the frame as words of <see cref="UiDevice.Format"/>'s bytes, <see cref="Width"/> per row.</summary>
        public ReadOnlySpan<uint> Render(UiRenderer renderer)
        {
            try
            {
                renderer.ReadGpuTime();
                _recorder.Begin();
                int frame = _target.Record(_recorder.Buffer, renderer, readBack: true);
                _recorder.End();
                _recorder.SubmitAndWait();
                renderer.Finished(frame);
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
            return _target.Pixels.As<uint>()[..(Width * Height)];
        }

        public void Dispose()
        {
            _recorder.Dispose();
            _target.Dispose();
        }
    }

    /// <summary>
    /// The screen: a surface (VK_KHR_display's display, or a window's) through a swapchain (UI-Engine-Plan.md §4.9), or with
    /// <see cref="UiSurfaceKind.Offscreen"/> an image that is drawn and never shown. A frame is presented only when asked, so
    /// an unchanged page costs no submission; a new screen size shows as <see cref="Resized"/>.
    /// </summary>
    public sealed class UiScreen : IDisposable
    {
        private readonly Gpu _gpu;
        private readonly IPresenter _presenter;
        private readonly UiRenderer _renderer;
        private GpuBuffer _readBack;

        private UiScreen(Gpu gpu, IPresenter presenter, UiRenderer renderer)
        {
            _gpu = gpu;
            _presenter = presenter;
            _renderer = renderer;
        }

        /// <summary>
        /// The screen on <paramref name="surface"/> for <paramref name="renderer"/>, or null with the reason. A window's
        /// surface starts at <paramref name="width"/> by <paramref name="height"/> (<see cref="Resize"/> follows it).
        /// <paramref name="translucent"/>: the compositor blends the frames' alpha, where it can (<see cref="Translucent"/>).
        /// </summary>
        public static UiScreen TryCreate(UiDevice device, UiRenderer renderer, UiSurface surface, bool mailbox, int width, int height, out string reason, bool translucent = false)
        {
            if (device.Surface?.Kind != surface.Kind)
            {
                reason = $"the device was made without the {surface.Kind} surface's extensions";
                return null;
            }
            try
            {
                if (surface.Kind == UiSurfaceKind.Offscreen)
                {
                    reason = null;
                    return new UiScreen(device.Gpu, new OffscreenPresenter(device.Gpu, UiDevice.Format, new VkExtent2D(width, height), surface.LastFrame), renderer);
                }
                VkSurfaceKHR handle = surface.Create(device.Gpu, out reason, out UiDisplay display);
                if (handle == VkSurfaceKHR.Null)
                    return null;
                ScreenPresenter presenter = ScreenPresenter.TryCreate(device.Gpu, handle, UiDevice.Format, mailbox, new VkExtent2D(width, height), out reason, translucent);
                return presenter == null ? null : new UiScreen(device.Gpu, presenter, renderer) { Display = display };
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        public int Width => (int)_presenter.Extent.width;
        public int Height => (int)_presenter.Extent.height;

        /// <summary>The display a VK_KHR_display screen shows on, with the mode chosen (HiDPI-Plan.md H4); null for a window's.</summary>
        public UiDisplay Display { get; private init; }

        /// <summary>The compositor blends the frames' (premultiplied) alpha with what is behind the window.</summary>
        public bool Translucent => _presenter.Translucent;

        /// <summary>The window's new size, for a surface that leaves it to the swapchain; taken at the next <see cref="CheckResized"/> or present.</summary>
        public void Resize(int width, int height) => _presenter.RequestedExtent = new VkExtent2D(width, height);

        /// <summary>Whether the last present reached the surface: not when the swapchain had to be made anew instead.</summary>
        public bool LastShown { get; private set; }

        /// <summary>Whether the last present read its frame back: not where the swapchain's images cannot be copied from.</summary>
        public bool FrameRead { get; private set; }

        /// <summary>The frame the last present read back, as words of <see cref="UiDevice.Format"/>'s bytes, <see cref="Width"/> per row.</summary>
        public ReadOnlySpan<uint> Frame => FrameRead ? _readBack.As<uint>()[..(Width * Height)] : default;

        /// <summary>The screen wants another size: the swapchain was made anew, and the page should be laid out again at it.</summary>
        public bool Resized { get; private set; }

        private bool _recreatedInPresent;

        /// <summary>The last present's wait for a swapchain image, in milliseconds (the screen's pace, not work).</summary>
        public double LastAcquireMilliseconds { get; private set; }

        /// <summary>
        /// Presents a frame of the renderer's display list; returns the app thread's milliseconds of work for it (recording,
        /// submitting, presenting; the wait for an image is <see cref="LastAcquireMilliseconds"/>). With
        /// <paramref name="readBack"/>, also copies the swapchain image into <see cref="Frame"/> and waits for it.
        /// </summary>
        public double Present(bool readBack = false)
        {
            try
            {
                ulong bytes = _presenter.Extent.width * _presenter.Extent.height * 4;
                if (readBack && (_readBack == null || _readBack.Size < bytes))
                {
                    _readBack?.Dispose();
                    _readBack = _gpu.CreateBuffer(bytes, hostVisible: true);
                }
                ScreenPresenter.FrameTimes times = _presenter.Present(_renderer, readBack ? _readBack : null);
                FrameRead = readBack && times.Drawn && _presenter.CanReadBack;
                LastShown = times.Shown;
                Resized = times.Recreated;
                _recreatedInPresent |= times.Recreated;
                LastAcquireMilliseconds = times.Acquire;
                return times.Record + times.Submit + times.Present;
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        /// <summary>The device can wait until a present is shown (VK_KHR_present_id and VK_KHR_present_wait, Tech-Debt S64).</summary>
        public bool PresentWait => _presenter.PresentWait;

        /// <summary>
        /// Waits until the last present is shown, at most <paramref name="timeoutMilliseconds"/>, so the next frame is drawn
        /// as late as it can be and shown at the next refresh (<see cref="PresentWait"/>; without it, returns at once). Waits
        /// once per present: a frame after one already waited for does not wait. The milliseconds waited.
        /// </summary>
        public double WaitForShown(int timeoutMilliseconds)
        {
            try
            {
                return _presenter.WaitForShown(timeoutMilliseconds);
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        /// <summary>
        /// Tells the renderer which of its frames the GPU finished, without waiting, so the GPU frames of live images they
        /// read are released (Mirror-Plan.md N8). A host's loop calls it each pass while
        /// <see cref="UiRenderer.LiveImagesWaiting"/>; nothing is asked of the GPU while the renderer holds no GPU frame.
        /// </summary>
        public void CollectFinished()
        {
            if (!_renderer.HoldsGpuFrames)
                return;
            try
            {
                _presenter.CollectFinished(_renderer);
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        /// <summary>Starts measuring the time from each present to its showing, on a thread of its own; false where the device cannot (<see cref="PresentWait"/>).</summary>
        public bool MeasureShown() => _presenter.MeasureShown();

        /// <summary>Moves the times from present to shown measured since the last call into <paramref name="into"/>, in milliseconds: one per refresh that showed a frame.</summary>
        public void TakeShown(System.Collections.Generic.List<double> into) => _presenter.TakeShown(into);

        /// <summary>
        /// Whether the display's size changed since the last check: a present made the swapchain anew (it was out of date), or
        /// the surface's size differs from it, which makes it anew now. The surface is asked only after a <see cref="Resize"/>
        /// to another size, or every quarter second: cheap to call every pass.
        /// </summary>
        public bool CheckResized()
        {
            try
            {
                Resized = _presenter.SurfaceChanged() | _recreatedInPresent;
                _recreatedInPresent = false;
                return Resized;
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        public void Dispose()
        {
            try
            {
                _presenter.Dispose();
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
            finally
            {
                _readBack?.Dispose();
            }
        }
    }
}
