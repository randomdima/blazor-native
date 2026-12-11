using System;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace BlazorNative.Vulkan.Glue;

/// <summary>
/// Plain Vulkan through an unmodified binding (Vortice.Vulkan): an instance, the first physical device with a graphics
/// queue, a device with one queue, and the helpers the renderer and the screen share. Nothing here knows it runs on os.net.
/// </summary>
internal sealed unsafe class Gpu : IDisposable
{
    public readonly VkInstance Instance;
    public readonly VkInstanceApi InstanceApi;
    public readonly VkPhysicalDevice PhysicalDevice;
    public readonly VkDevice Device;
    public readonly VkDeviceApi Api;
    public readonly VkQueue Queue;
    public readonly uint QueueFamily;
    public readonly string Name;

    /// <summary>What a pipeline cache's header must name to be this device's (VkPipelineCacheHeaderVersionOne).</summary>
    public readonly uint VendorId, DeviceId;
    public readonly byte[] PipelineCacheUuid = new byte[16];

    /// <summary>The cache every pipeline is created through (<see cref="OpenPipelineCache"/>); null until opened.</summary>
    public PipelineCache Pipelines { get; private set; }

    /// <summary>
    /// Vulkan 1.3's dynamic rendering and synchronization2 are there (enabled on a graphics device); else 1.1's render passes
    /// and barriers stand in (<see cref="Barriers"/>, <see cref="GraphicsPipelines"/>).
    /// </summary>
    public readonly bool Vulkan13;

    /// <summary>
    /// VK_KHR_present_id and VK_KHR_present_wait are enabled with their features: presents carry ids, and a frame can wait
    /// until the one before it is shown (<see cref="ScreenPresenter.WaitForShown"/>, Tech-Debt S64). Only on a device made to
    /// present (VK_KHR_swapchain asked for) that offers both.
    /// </summary>
    public readonly bool PresentWait;

    /// <summary>The device extensions <see cref="PresentWait"/> enables beside the ones asked for.</summary>
    public static readonly string[] PresentWaitExtensions = ["VK_KHR_present_id", "VK_KHR_present_wait"];

    /// <summary>The queue's timestamps: how many bits count (0: it has none) and nanoseconds per tick.</summary>
    public readonly uint TimestampValidBits;
    public readonly float TimestampPeriod;
    private readonly VkPhysicalDeviceMemoryProperties _memory;

    /// <param name="instanceExtensions">Instance extensions to enable (a surface's).</param>
    /// <param name="deviceExtensions">Device extensions to enable (VK_KHR_swapchain).</param>
    /// <param name="preferredDevice">Part of the name of the device to use when there is one (llvmpipe: lavapipe, for reproducible frames).</param>
    /// <param name="vulkan13">False keeps to Vulkan 1.1 on a newer device: tests of that path.</param>
    public Gpu(string application, string[] instanceExtensions = null, string[] deviceExtensions = null, string preferredDevice = null, bool vulkan13 = true)
    {
        Check(vkInitialize(), "vkInitialize");
        using (var extensions = new VkStringArray(instanceExtensions ?? []))
        fixed (byte* name = System.Text.Encoding.UTF8.GetBytes(application + "\0"))
        {
            var app = new VkApplicationInfo { pApplicationName = name, applicationVersion = new VkVersion(1, 0, 0), apiVersion = VkVersion.Version_1_3 };
            var info = new VkInstanceCreateInfo { pApplicationInfo = &app, enabledExtensionCount = extensions.Length, ppEnabledExtensionNames = extensions };
            Check(vkCreateInstance(&info, out Instance), "vkCreateInstance");
        }
        InstanceApi = GetApi(Instance);

        try
        {
            uint count = 0;
            Check(InstanceApi.vkEnumeratePhysicalDevices(&count, null), "vkEnumeratePhysicalDevices");
            if (count == 0)
                throw new InvalidOperationException("no Vulkan physical device");
            VkPhysicalDevice* devices = stackalloc VkPhysicalDevice[(int)count];
            Check(InstanceApi.vkEnumeratePhysicalDevices(&count, devices), "vkEnumeratePhysicalDevices");
            PhysicalDevice = Pick(devices, count, VkQueueFlags.Graphics, preferredDevice, out QueueFamily);

            VkPhysicalDeviceProperties properties;
            InstanceApi.vkGetPhysicalDeviceProperties(PhysicalDevice, &properties);
            Name = Marshal.PtrToStringUTF8((nint)properties.deviceName) ?? "?";
            VendorId = properties.vendorID;
            DeviceId = properties.deviceID;
            new ReadOnlySpan<byte>(properties.pipelineCacheUUID, 16).CopyTo(PipelineCacheUuid);
            Vulkan13 = vulkan13 && properties.apiVersion >= VkVersion.Version_1_3;     // both features are required in 1.3
            TimestampPeriod = properties.limits.timestampPeriod;
            VkQueueFamilyProperties* families = stackalloc VkQueueFamilyProperties[16];
            uint familyCount = 16;
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, families);
            TimestampValidBits = QueueFamily < familyCount ? families[QueueFamily].timestampValidBits : 0;
            VkPhysicalDeviceMemoryProperties memory;
            InstanceApi.vkGetPhysicalDeviceMemoryProperties(PhysicalDevice, &memory);
            _memory = memory;

            float priority = 1;
            var queue = new VkDeviceQueueCreateInfo { queueFamilyIndex = QueueFamily, queueCount = 1, pQueuePriorities = &priority };
            deviceExtensions ??= [];
            PresentWait = Array.IndexOf(deviceExtensions, "VK_KHR_swapchain") >= 0 && OffersPresentWait();
            var presentWait = new VkPhysicalDevicePresentWaitFeaturesKHR { presentWait = true };
            var presentId = new VkPhysicalDevicePresentIdFeaturesKHR { pNext = &presentWait, presentId = true };
            var features13 = new VkPhysicalDeviceVulkan13Features { pNext = PresentWait ? &presentId : null, dynamicRendering = true, synchronization2 = true };
            using var enabled = new VkStringArray(PresentWait ? [.. deviceExtensions, .. PresentWaitExtensions] : deviceExtensions);
            var deviceInfo = new VkDeviceCreateInfo
            {
                pNext = Vulkan13 ? &features13 : PresentWait ? &presentId : null,
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queue,
                enabledExtensionCount = enabled.Length,
                ppEnabledExtensionNames = enabled,
            };
            VkDevice device;
            Check(InstanceApi.vkCreateDevice(PhysicalDevice, &deviceInfo, null, &device), "vkCreateDevice");
            Device = device;
        }
        catch
        {
            InstanceApi.vkDestroyInstance();
            throw;
        }
        Api = GetApi(Instance, Device);
        VkQueue handle;
        Api.vkGetDeviceQueue(QueueFamily, 0, &handle);
        Queue = handle;
    }

    /// <summary>The preferred device if there is one, else a discrete GPU, else the first device; its first queue family with <paramref name="needed"/>.</summary>
    private VkPhysicalDevice Pick(VkPhysicalDevice* devices, uint count, VkQueueFlags needed, string preferred, out uint family)
    {
        VkQueueFamilyProperties* list = stackalloc VkQueueFamilyProperties[16];
        for (int pass = preferred != null ? 0 : 1; pass < 3; pass++)
        {
            for (uint i = 0; i < count; i++)
            {
                VkPhysicalDeviceProperties properties;
                InstanceApi.vkGetPhysicalDeviceProperties(devices[i], &properties);
                if (pass == 0 && Marshal.PtrToStringUTF8((nint)properties.deviceName)?.Contains(preferred, StringComparison.OrdinalIgnoreCase) != true)
                    continue;
                if (pass == 1 && properties.deviceType != VkPhysicalDeviceType.DiscreteGpu)
                    continue;
                uint families = 16;
                InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(devices[i], &families, list);
                for (uint f = 0; f < families; f++)
                {
                    if ((list[f].queueFlags & needed) == needed)
                    {
                        family = f;
                        return devices[i];
                    }
                }
            }
        }
        throw new InvalidOperationException("no Vulkan device with a " + needed + " queue");
    }

    /// <summary>The physical device offers VK_KHR_present_id and VK_KHR_present_wait, and supports both features.</summary>
    private bool OffersPresentWait()
    {
        uint count = 0;
        Check(InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, null, &count, null), "vkEnumerateDeviceExtensionProperties");
        var offered = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* list = offered)
            Check(InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, null, &count, list), "vkEnumerateDeviceExtensionProperties");
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            fixed (VkExtensionProperties* extension = &offered[i])
                names[i] = Marshal.PtrToStringUTF8((nint)extension->extensionName);
        }
        if (!PresentWaitUsable(names, true, true))
            return false;
        var wait = new VkPhysicalDevicePresentWaitFeaturesKHR();
        var id = new VkPhysicalDevicePresentIdFeaturesKHR { pNext = &wait };
        var features = new VkPhysicalDeviceFeatures2 { pNext = &id };
        InstanceApi.vkGetPhysicalDeviceFeatures2(PhysicalDevice, &features);
        return PresentWaitUsable(names, id.presentId, wait.presentWait);
    }

    /// <summary>Both extensions of <see cref="PresentWaitExtensions"/> are among <paramref name="offered"/> and both features supported.</summary>
    internal static bool PresentWaitUsable(string[] offered, bool presentId, bool presentWait)
        => presentId && presentWait && Array.TrueForAll(PresentWaitExtensions, name => Array.IndexOf(offered, name) >= 0);

    public static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new VulkanFailure(what + " failed: " + result, result);
    }

    /// <summary>A memory type the buffer can use with <paramref name="wanted"/> properties, if any.</summary>
    public int MemoryType(uint bits, VkMemoryPropertyFlags wanted)
    {
        for (int i = 0; i < _memory.memoryTypeCount; i++)
        {
            if ((bits & (1u << i)) != 0 && (_memory.memoryTypes[i].propertyFlags & wanted) == wanted)
                return i;
        }
        return -1;
    }

    /// <summary>A storage (or vertex) buffer with its own memory: host-visible and mapped, or device-local.</summary>
    public GpuBuffer CreateBuffer(ulong size, bool hostVisible, VkBufferUsageFlags usage = VkBufferUsageFlags.StorageBuffer)
    {
        var info = new VkBufferCreateInfo
        {
            size = size,
            usage = usage | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
            sharingMode = VkSharingMode.Exclusive,
        };
        VkBuffer buffer;
        Check(Api.vkCreateBuffer(&info, null, &buffer), "vkCreateBuffer");
        VkMemoryRequirements requirements;
        Api.vkGetBufferMemoryRequirements(buffer, &requirements);
        // Host-visible memory the CPU reads back is cached if a type offers it: an uncached mapping reads at a fraction of the speed.
        VkMemoryPropertyFlags wanted = hostVisible ? VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent : VkMemoryPropertyFlags.DeviceLocal;
        int type = hostVisible ? MemoryType(requirements.memoryTypeBits, wanted | VkMemoryPropertyFlags.HostCached) : -1;
        if (type < 0)
            type = MemoryType(requirements.memoryTypeBits, wanted);
        if (type < 0)
            throw new InvalidOperationException("no memory type with " + wanted);
        var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
        VkDeviceMemory memory;
        Check(Api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
        Check(Api.vkBindBufferMemory(buffer, memory, 0), "vkBindBufferMemory");
        void* mapped = null;
        if (hostVisible)
            Check(Api.vkMapMemory(memory, 0, VK_WHOLE_SIZE, 0, &mapped), "vkMapMemory");
        return new GpuBuffer(this, buffer, memory, size, (byte*)mapped);
    }

    public CommandRecorder CreateRecorder() => new CommandRecorder(this);

    /// <summary>
    /// Opens the device's pipeline cache from <paramref name="stored"/> (null for none), before any pipeline is created; bytes
    /// that are not this device's are dropped (<see cref="PipelineCache.Dropped"/>).
    /// </summary>
    public PipelineCache OpenPipelineCache(byte[] stored)
    {
        if (Pipelines != null)
            throw new InvalidOperationException("the pipeline cache is already open");
        return Pipelines = new PipelineCache(this, stored);
    }

    public void Dispose()
    {
        Pipelines?.Dispose();
        Api.vkDestroyDevice();
        InstanceApi.vkDestroyInstance();
    }
}

/// <summary>A failed Vulkan call, with its result (VK_ERROR_DEVICE_LOST when the GPU went away).</summary>
internal sealed class VulkanFailure(string message, VkResult result) : Exception(message)
{
    public VkResult Result => result;
}

internal sealed unsafe class GpuBuffer(Gpu gpu, VkBuffer buffer, VkDeviceMemory memory, ulong size, byte* mapped) : IDisposable
{
    public VkBuffer Buffer => buffer;
    public ulong Size => size;
    public byte* Mapped => mapped;

    public Span<T> As<T>() where T : unmanaged => new Span<T>(mapped, (int)(size / (ulong)sizeof(T)));

    public void Dispose()
    {
        gpu.Api.vkDestroyBuffer(buffer, null);
        gpu.Api.vkFreeMemory(memory, null);
    }
}

/// <summary>An optimally tiled 2D image in device-local memory, with a view of its one level and its layers (an array view when <paramref name="layers"/> is not 1).</summary>
internal sealed unsafe class GpuImage : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkDeviceMemory _memory;

    /// <param name="opaque">The view reads alpha as 1, whatever the texels hold (a live image's X8, Mirror-Plan.md N7).</param>
    public GpuImage(Gpu gpu, VkExtent2D extent, VkFormat format, VkImageUsageFlags usage, VkImageAspectFlags aspect, int layers = 1, bool opaque = false)
    {
        _gpu = gpu;
        Extent = extent;
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(extent.width, extent.height, 1),
            mipLevels = 1,
            arrayLayers = (uint)layers,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        Gpu.Check(gpu.Api.vkCreateImage(&info, null, &image), "vkCreateImage");
        Image = image;
        VkMemoryRequirements requirements;
        gpu.Api.vkGetImageMemoryRequirements(image, &requirements);
        int type = gpu.MemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
        if (type < 0)
            throw new InvalidOperationException("no device-local memory for an image");
        var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
        VkDeviceMemory memory;
        Gpu.Check(gpu.Api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
        _memory = memory;
        Gpu.Check(gpu.Api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = layers == 1 ? VkImageViewType.Image2D : VkImageViewType.Image2DArray,
            format = format,
            components = opaque ? new VkComponentMapping { a = VkComponentSwizzle.One } : default,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, (uint)layers),
        };
        VkImageView view;
        Gpu.Check(gpu.Api.vkCreateImageView(&viewInfo, null, &view), "vkCreateImageView");
        View = view;
    }

    public VkImage Image { get; }
    public VkImageView View { get; }
    public VkExtent2D Extent { get; }

    public void Dispose()
    {
        _gpu.Api.vkDestroyImageView(View, null);
        _gpu.Api.vkDestroyImage(Image, null);
        _gpu.Api.vkFreeMemory(_memory, null);
    }
}

/// <summary>One command buffer and a fence: record, submit, wait; reusable without allocating.</summary>
internal sealed unsafe class CommandRecorder : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkCommandPool _pool;
    private readonly VkFence _fence;

    public CommandRecorder(Gpu gpu)
    {
        _gpu = gpu;
        var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = gpu.QueueFamily };
        VkCommandPool pool;
        Gpu.Check(gpu.Api.vkCreateCommandPool(&poolInfo, null, &pool), "vkCreateCommandPool");
        _pool = pool;
        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer buffer;
        Gpu.Check(gpu.Api.vkAllocateCommandBuffers(&allocate, &buffer), "vkAllocateCommandBuffers");
        Buffer = buffer;
        var fenceInfo = new VkFenceCreateInfo();
        VkFence fence;
        Gpu.Check(gpu.Api.vkCreateFence(&fenceInfo, null, &fence), "vkCreateFence");
        _fence = fence;
    }

    public VkCommandBuffer Buffer { get; }

    public void Begin()
    {
        var info = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Gpu.Check(_gpu.Api.vkBeginCommandBuffer(Buffer, &info), "vkBeginCommandBuffer");
    }

    public void End() => Gpu.Check(_gpu.Api.vkEndCommandBuffer(Buffer), "vkEndCommandBuffer");

    /// <summary>Submits the recording and waits for the GPU to finish it.</summary>
    public void SubmitAndWait()
    {
        Submit();
        Wait();
    }

    /// <summary>Submits the recording, signalling the recorder's fence.</summary>
    public void Submit()
    {
        VkCommandBuffer buffer = Buffer;
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &buffer };
        Gpu.Check(_gpu.Api.vkQueueSubmit(_gpu.Queue, 1, &submit, _fence), "vkQueueSubmit");
    }

    /// <summary>Whether the last submission finished, without waiting; its fence is left as it is.</summary>
    public bool Done
    {
        get
        {
            VkResult status = _gpu.Api.vkGetFenceStatus(_fence);
            if (status == VkResult.NotReady)
                return false;
            Gpu.Check(status, "vkGetFenceStatus");
            return true;
        }
    }

    /// <summary>Waits for the last submission and resets the fence.</summary>
    public void Wait()
    {
        VkFence fence = _fence;
        Gpu.Check(_gpu.Api.vkWaitForFences(1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        Gpu.Check(_gpu.Api.vkResetFences(1, &fence), "vkResetFences");
    }

    public void Dispose()
    {
        _gpu.Api.vkDestroyFence(_fence, null);
        _gpu.Api.vkDestroyCommandPool(_pool, null);
    }
}
