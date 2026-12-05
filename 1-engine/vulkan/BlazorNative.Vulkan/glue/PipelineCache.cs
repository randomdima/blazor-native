using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace BlazorNative.Vulkan.Glue;

/// <summary>
/// The device's one <see cref="VkPipelineCache"/>, which every pipeline is created through (Performance-Plan.md P27), and
/// the file format it is kept in between runs: an envelope (<see cref="Magic"/>, version, the payload's length and hash)
/// around what <c>vkGetPipelineCacheData</c> gave.
/// </summary>
/// <remarks>
/// Bytes that are not this device's are dropped before the driver sees them: a wrong envelope, a payload cut short or
/// changed (its hash), or a Vulkan header of another vendor, device or driver build (<c>pipelineCacheUUID</c>). Vulkan
/// checks the header too, but a driver that crashes on a bad payload would break every launch.
/// </remarks>
internal sealed unsafe class PipelineCache : IDisposable
{
    /// <summary>"BNPC" read as a little-endian word.</summary>
    public const uint Magic = 0x4350_4E42;
    public const uint Version = 1;

    /// <summary>The envelope: magic, version (32 bits each), payload length and hash (64 bits each).</summary>
    public const int EnvelopeSize = 24;

    /// <summary>VkPipelineCacheHeaderVersionOne's size: headerSize, headerVersion, vendorID, deviceID, pipelineCacheUUID[16].</summary>
    public const int VulkanHeaderSize = 32;

    /// <summary>A file larger than this is not read: no pipeline cache of the renderer's few pipelines comes near it.</summary>
    public const int MaxBytes = 64 << 20;

    private readonly Gpu _gpu;
    private nuint _savedSize;

    /// <summary>
    /// A cache on <paramref name="gpu"/>, from <paramref name="stored"/> (<see cref="Wrap"/>'s bytes, null for none) where
    /// they are this device's; else empty, with the reason they were dropped in <see cref="Dropped"/>.
    /// </summary>
    public PipelineCache(Gpu gpu, byte[] stored)
    {
        _gpu = gpu;
        if (stored != null)
        {
            Dropped = Check(stored, gpu.VendorId, gpu.DeviceId, gpu.PipelineCacheUuid, out ReadOnlySpan<byte> payload);
            if (Dropped == null && Create(payload) is { } loaded)
            {
                Handle = loaded;
                LoadedBytes = payload.Length;
                _savedSize = (nuint)payload.Length;
                return;
            }
            Dropped ??= "the driver refused it";
        }
        Handle = Create(default) ?? throw new VulkanFailure("vkCreatePipelineCache failed", VkResult.ErrorInitializationFailed);
    }

    public VkPipelineCache Handle { get; }

    /// <summary>Bytes of pipeline data the cache started with; 0 when it started empty.</summary>
    public int LoadedBytes { get; }

    /// <summary>Why the stored bytes were not used; null when they were, or there were none.</summary>
    public string Dropped { get; }

    /// <summary>Pipelines created through the cache since it was loaded or last saved.</summary>
    public int CreatedSinceSave { get; private set; }

    /// <summary>Pipelines created through the cache, and the time their creation took, in <see cref="Stopwatch"/> ticks.</summary>
    public int Created { get; private set; }
    public long CreateTicks { get; private set; }

    public void Counted(long ticks)
    {
        Created++;
        CreatedSinceSave++;
        CreateTicks += ticks;
    }

    private VkPipelineCache? Create(ReadOnlySpan<byte> initial)
    {
        fixed (byte* data = initial)
        {
            var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)initial.Length, pInitialData = data };
            VkPipelineCache cache;
            return _gpu.Api.vkCreatePipelineCache(&info, null, &cache) == VkResult.Success ? cache : null;
        }
    }

    /// <summary>
    /// The cache's data in its envelope when it gained entries since it was loaded or last saved; null when it did not (no
    /// pipeline was created, or each was already in it).
    /// </summary>
    public byte[] TakeChanged()
    {
        if (CreatedSinceSave == 0)
            return null;
        CreatedSinceSave = 0;
        nuint size;
        Gpu.Check(_gpu.Api.vkGetPipelineCacheData(Handle, &size, null), "vkGetPipelineCacheData");
        if (size == _savedSize || size > MaxBytes - EnvelopeSize)
            return null;
        var bytes = new byte[EnvelopeSize + (int)size];
        fixed (byte* data = &bytes[EnvelopeSize])
        {
            VkResult result = _gpu.Api.vkGetPipelineCacheData(Handle, &size, data);
            if (result != VkResult.Success)                      // Incomplete: it grew between the calls, which one thread cannot do
                throw new VulkanFailure("vkGetPipelineCacheData failed: " + result, result);
        }
        _savedSize = size;
        Wrap(bytes);
        return bytes;
    }

    /// <summary>Writes the envelope into <paramref name="bytes"/>' first <see cref="EnvelopeSize"/> bytes, for the payload after them.</summary>
    internal static void Wrap(Span<byte> bytes)
    {
        ReadOnlySpan<byte> payload = bytes[EnvelopeSize..];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], Version);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], (ulong)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], Hash(payload));
    }

    /// <summary>
    /// Why <paramref name="stored"/> cannot be this device's cache, or null with its Vulkan data in <paramref name="payload"/>:
    /// the envelope is whole and its hash matches, and the Vulkan header (VkPipelineCacheHeaderVersionOne, least significant
    /// byte first whatever the host) names this vendor, device and <c>pipelineCacheUUID</c>.
    /// </summary>
    internal static string Check(ReadOnlySpan<byte> stored, uint vendorId, uint deviceId, ReadOnlySpan<byte> uuid, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (stored.Length < EnvelopeSize || BinaryPrimitives.ReadUInt32LittleEndian(stored) != Magic)
            return "not a pipeline cache file";
        if (BinaryPrimitives.ReadUInt32LittleEndian(stored[4..]) != Version)
            return "another version of the file";
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(stored[8..]);
        if (length != (ulong)(stored.Length - EnvelopeSize))
            return "truncated";
        ReadOnlySpan<byte> data = stored[EnvelopeSize..];
        if (Hash(data) != BinaryPrimitives.ReadUInt64LittleEndian(stored[16..]))
            return "corrupt";
        if (data.Length < VulkanHeaderSize)
            return "no Vulkan header";
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (headerSize < VulkanHeaderSize || headerSize > data.Length || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != (uint)VkPipelineCacheHeaderVersion.One)
            return "not a Vulkan pipeline cache";
        uint vendor = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]), device = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (vendor != vendorId || device != deviceId)
            return $"another device's ({vendor:x4}:{device:x4})";
        if (!data.Slice(16, 16).SequenceEqual(uuid))
            return "another driver's";
        payload = data;
        return null;
    }

    /// <summary>FNV-1a over 64-bit words, then the tail's bytes: finds a changed or cut payload, not an attacker's.</summary>
    internal static ulong Hash(ReadOnlySpan<byte> data)
    {
        const ulong Prime = 0x100000001B3;
        ulong hash = 0xCBF29CE484222325 ^ (ulong)data.Length;
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong word in words)
            hash = (hash ^ word) * Prime;
        foreach (byte b in data[(words.Length * 8)..])
            hash = (hash ^ b) * Prime;
        return hash;
    }

    public void Dispose() => _gpu.Api.vkDestroyPipelineCache(Handle, null);
}
