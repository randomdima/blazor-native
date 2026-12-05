using System.Buffers.Binary;
using BlazorNative.App;
using BlazorNative.Layout;
using BlazorNative.Platform;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using BlazorNative.Vulkan.Glue;
using Vortice.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The persistent pipeline cache (Performance-Plan.md P27): its file's envelope and Vulkan header checked before the driver
/// sees them, a stored cache loaded by the next device, and a corrupt, truncated or foreign one dropped while startup
/// goes on. On lavapipe, whose cache data is its header alone (Engineering-Notes.md), so a round trip proves the bytes
/// come back, not that compiles are skipped; that was measured on RADV (§9, P27 result).
/// </summary>
[Collection(TextPorts.Collection)]
public class PipelineCacheTests(ITestOutputHelper output)
{
    private const uint Vendor = 0x1002, DeviceId = 0x7550;
    private static readonly byte[] Uuid = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];

    /// <summary>A store in memory that counts its calls; <see cref="Fails"/> makes every call throw, as a broken one might.</summary>
    private sealed class MemoryStore : IUiPipelineStore
    {
        public readonly Dictionary<string, byte[]> Bytes = new Dictionary<string, byte[]>();
        public int Loads, Saves;
        public bool Fails;

        public byte[] Load(string key)
        {
            Loads++;
            if (Fails)
                throw new IOException("the store is broken");
            return Bytes.GetValueOrDefault(key);
        }

        public bool Save(string key, ReadOnlySpan<byte> bytes)
        {
            Saves++;
            if (Fails)
                throw new IOException("the store is broken");
            Bytes[key] = bytes.ToArray();
            return true;
        }

        public string Describe(string key) => "memory:" + key;

        public byte[] Only => Assert.Single(Bytes).Value;
    }

    /// <summary>A file as a device of <see cref="Vendor"/>, <see cref="DeviceId"/> and <see cref="Uuid"/> saves it, with <paramref name="extra"/> bytes of pipelines.</summary>
    private static byte[] Stored(uint vendor = Vendor, uint device = DeviceId, byte[] uuid = null, int extra = 40, uint headerSize = PipelineCache.VulkanHeaderSize)
    {
        var bytes = new byte[PipelineCache.EnvelopeSize + PipelineCache.VulkanHeaderSize + extra];
        Span<byte> header = bytes.AsSpan(PipelineCache.EnvelopeSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header, headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], vendor);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], device);
        (uuid ?? Uuid).CopyTo(header[16..]);
        for (int i = PipelineCache.VulkanHeaderSize; i < header.Length; i++)
            header[i] = (byte)(i * 7);
        PipelineCache.Wrap(bytes);
        return bytes;
    }

    private static string Check(byte[] stored) => PipelineCache.Check(stored, Vendor, DeviceId, Uuid, out _);

    [Fact]
    public void ThisDevicesCacheIsAccepted()
    {
        byte[] stored = Stored();
        Assert.Null(PipelineCache.Check(stored, Vendor, DeviceId, Uuid, out ReadOnlySpan<byte> payload));
        Assert.Equal(stored.Length - PipelineCache.EnvelopeSize, payload.Length);
    }

    [Fact]
    public void ABadFileIsDroppedBeforeTheDriverSeesIt()
    {
        byte[] good = Stored();
        Assert.Equal("not a pipeline cache file", Check([]));
        Assert.Equal("not a pipeline cache file", Check(good[..10]));
        byte[] magic = [.. good];
        magic[0] ^= 1;
        Assert.Equal("not a pipeline cache file", Check(magic));
        byte[] version = [.. good];
        version[4] = 2;
        Assert.Equal("another version of the file", Check(version));
        Assert.Equal("truncated", Check(good[..^1]));
        Assert.Equal("truncated", Check(good[..(PipelineCache.EnvelopeSize + 8)]));
        Assert.Equal("truncated", Check([.. good, 0]));
        byte[] corrupt = [.. good];
        corrupt[^3] ^= 0x10;
        Assert.Equal("corrupt", Check(corrupt));
        byte[] headerless = good[..(PipelineCache.EnvelopeSize + 20)];
        PipelineCache.Wrap(headerless);
        Assert.Equal("no Vulkan header", Check(headerless));
        Assert.Equal("not a Vulkan pipeline cache", Check(Stored(headerSize: 16)));
        Assert.Equal("not a Vulkan pipeline cache", Check(Stored(headerSize: 4096)));
    }

    [Fact]
    public void AnotherDevicesOrDriversCacheIsDropped()
    {
        Assert.Equal("another device's (10de:7550)", Check(Stored(vendor: 0x10DE)));
        Assert.Equal("another device's (1002:7551)", Check(Stored(device: 0x7551)));
        byte[] uuid = [.. Uuid];
        uuid[15] ^= 1;
        Assert.Equal("another driver's", Check(Stored(uuid: uuid)));
    }

    private static UiDevice Device(IUiPipelineStore store) => UiDevice.Create("pipeline-cache", surface: null, preferredDevice: "llvmpipe", pipelineStore: store);

    /// <summary>A frame with boxes and text on <paramref name="device"/>, which makes its pipelines; its body's colour.</summary>
    private static uint Draw(UiDevice device)
    {
        (_, DocumentView view) = MarkupPage.Load("<!DOCTYPE html><html><body style=\"margin: 0; background: #336699; font-family: sans-serif\"><p style=\"border: 2px dashed red\">cached</p></body></html>");
        return RenderDevice.Frame(device, view)[0];
    }

    /// <summary>
    /// The first device has no cache and saves one once it made its pipelines; the next loads it, and draws the same, and
    /// having gained nothing saves nothing.
    /// </summary>
    [Fact]
    public void ACacheSavedByOneDeviceIsLoadedByTheNext()
    {
        if (RenderDevice.Get(output) is null)
            return;
        var store = new MemoryStore();
        using (UiDevice first = Device(store))
        {
            Assert.Equal("the pipeline cache: none yet at memory:" + first.PipelineCacheKey, first.PipelineCacheReport);
            Assert.Null(first.SavePipelineCache());                         // no pipeline made yet
            Assert.Equal(0x336699u, Draw(first));
            Assert.True(first.PipelinesCreated > 0);
            Assert.StartsWith("the pipeline cache: ", first.SavePipelineCache());
            Assert.Equal(1, store.Saves);
            Assert.Null(first.SavePipelineCache());                         // nothing new since
        }
        byte[] saved = store.Only;
        output.WriteLine($"lavapipe's cache: {saved.Length} bytes");
        using (UiDevice next = Device(store))
        {
            Assert.StartsWith("the pipeline cache: ", next.PipelineCacheReport);
            Assert.Contains(" loaded from memory:", next.PipelineCacheReport);
            Assert.Equal(saved.Length - PipelineCache.EnvelopeSize, next.PipelineCacheLoadedBytes);
            Assert.Equal(0x336699u, Draw(next));
            string unchanged = next.SavePipelineCache(reportUnchanged: true);
            Assert.StartsWith($"the pipeline cache: {next.PipelinesCreated} pipelines made in ", unchanged);
            Assert.EndsWith(", none new", unchanged);
            Assert.Equal(1, store.Saves);
        }
    }

    /// <summary>The device's own saved file, spoilt as <paramref name="spoil"/> says: the next device drops it, draws, and saves a good one over it.</summary>
    [Theory]
    [InlineData("corrupt", "corrupt")]
    [InlineData("truncated", "truncated")]
    [InlineData("header", "truncated")]
    [InlineData("garbage", "not a pipeline cache file")]
    [InlineData("vendor", "another device's")]
    [InlineData("device", "another device's")]
    [InlineData("uuid", "another driver's")]
    public void ABadCacheIsDroppedAndStartupGoesOn(string spoil, string reason)
    {
        if (RenderDevice.Get(output) is null)
            return;
        var store = new MemoryStore();
        using (UiDevice first = Device(store))
        {
            Draw(first);
            first.SavePipelineCache();
        }
        (string key, byte[] good) = Assert.Single(store.Bytes);
        byte[] bad = [.. good];
        Span<byte> header = bad.AsSpan(PipelineCache.EnvelopeSize);
        switch (spoil)
        {
            case "corrupt":
                bad[^1] ^= 0xFF;
                break;
            case "truncated":
                bad = bad[..^1];
                break;
            case "header":
                bad = bad[..(PipelineCache.EnvelopeSize + 12)];
                break;
            case "garbage":
                new Random(27).NextBytes(bad);
                break;
            case "vendor":
            case "device":
                BinaryPrimitives.WriteUInt32LittleEndian(header[(spoil == "vendor" ? 8 : 12)..], 0xBEEF);
                PipelineCache.Wrap(bad);                                    // a whole file of another device
                break;
            case "uuid":
                header[16] ^= 1;
                PipelineCache.Wrap(bad);
                break;
        }
        store.Bytes[key] = bad;
        using UiDevice next = Device(store);
        Assert.Contains($"was dropped ({reason}", next.PipelineCacheReport);
        Assert.Equal(0, next.PipelineCacheLoadedBytes);
        Assert.Equal(0x336699u, Draw(next));
        Assert.NotNull(next.SavePipelineCache());
        Assert.Equal(good, store.Bytes[key]);
    }

    /// <summary>
    /// A file whose envelope and header are this device's but whose pipelines are noise goes to the driver, which must cope:
    /// lavapipe ignores what it cannot read. Startup goes on whatever it did with it.
    /// </summary>
    [Fact]
    public void NoiseUnderAGoodHeaderDoesNotStopStartup()
    {
        if (RenderDevice.Get(output) is null)
            return;
        var store = new MemoryStore();
        using (UiDevice first = Device(store))
        {
            Draw(first);
            first.SavePipelineCache();
        }
        (string key, byte[] good) = Assert.Single(store.Bytes);
        var noise = new byte[4096];
        new Random(27).NextBytes(noise);
        byte[] bad = [.. good, .. noise];
        PipelineCache.Wrap(bad);
        store.Bytes[key] = bad;
        using UiDevice next = Device(store);
        output.WriteLine(next.PipelineCacheReport);
        Assert.Equal(0x336699u, Draw(next));
    }

    [Fact]
    public void AStoreThatFailsLeavesTheDeviceWithoutOne()
    {
        if (RenderDevice.Get(output) is null)
            return;
        var store = new MemoryStore { Fails = true };
        using UiDevice device = Device(store);
        Assert.StartsWith("the pipeline cache could not be read from memory:", device.PipelineCacheReport);
        Assert.Equal(0x336699u, Draw(device));
        Assert.Null(device.SavePipelineCache());
        Assert.Equal(0, store.Saves);
    }

    /// <summary>A platform with nowhere to keep the cache (os.net's may be one): the device makes its pipelines all the same.</summary>
    [Fact]
    public void NoStoreIsAValidAnswer()
    {
        if (RenderDevice.Get(output) is null)
            return;
        using UiDevice device = Device(null);
        Assert.Null(device.PipelineCacheReport);
        Assert.Equal(0x336699u, Draw(device));
        Assert.True(device.PipelinesCreated > 0);
        Assert.Null(device.SavePipelineCache());
        Assert.EndsWith("no pipeline cache kept", device.SavePipelineCache(reportUnchanged: true));
    }

    private sealed class StorePlatform(IUiPipelineStore store) : UiPlatform
    {
        public override string Name => "Store";
        public override UiSurface Surface => null;
        public override IUiPipelineStore PipelineStore => store;
        public override bool Wait(int milliseconds, IUiInputSink input) => false;
        public override string Open(string app, int width, int height) => null;
    }

    /// <summary>
    /// The host's device lost after it made its pipelines: the lost device's cache is not saved; the next device loads from the
    /// store again and saves when the app ends.
    /// </summary>
    [Fact]
    public void ALostDevicesCacheIsNotSavedAndTheNextDeviceLoadsAgain()
    {
        if (RenderDevice.Get(output) is null)
            return;
        var store = new MemoryStore();
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("lost.html", "<!DOCTYPE html><html><body style=\"margin: 0; background: #336699\"></body></html>", text, new GlyphCache(text));
        using var platform = new StorePlatform(store);
        int attempts = 0;
        int code = UiHost.WithDevice("pipeline-cache", platform, page, "llvmpipe", (device, renderer) =>
        {
            page.Render(renderer, 32, 32);
            using var target = new UiOffscreen(device, 32, 32);
            target.Render(renderer);
            Assert.True(device.PipelinesCreated > 0);
            Assert.Equal(attempts + 1, store.Loads);
            Assert.Equal(0, store.Saves);
            if (attempts++ == 0)
                throw new VulkanException("the device was lost (simulated)", VkResult.ErrorDeviceLost);
            return 0;
        });
        Assert.Equal(0, code);
        Assert.Equal(2, store.Loads);
        Assert.Equal(1, store.Saves);
    }

    [Fact]
    public void TheUsersCacheFolderFollowsXdg()
    {
        static Func<string, string> Variables(params (string Name, string Value)[] set) => name => set.FirstOrDefault(v => v.Name == name).Value;
        if (OperatingSystem.IsWindows())
            return;
        Assert.Equal("/x/cache/blazor-native/demo", PipelineCacheFolder.ForUser("demo", Variables(("XDG_CACHE_HOME", "/x/cache"), ("HOME", "/home/jane"))).Folder);
        Assert.Equal("/home/jane/.cache/blazor-native/demo", PipelineCacheFolder.ForUser("demo", Variables(("HOME", "/home/jane"))).Folder);
        Assert.Equal("/home/jane/.cache/blazor-native/demo", PipelineCacheFolder.ForUser("demo", Variables(("XDG_CACHE_HOME", "relative"), ("HOME", "/home/jane"))).Folder);
        Assert.Equal("/home/jane/.cache/blazor-native/a_b", PipelineCacheFolder.ForUser("a/b", Variables(("HOME", "/home/jane"))).Folder);
        Assert.Equal("/home/jane/.cache/blazor-native/app", PipelineCacheFolder.ForUser("..", Variables(("HOME", "/home/jane"))).Folder);
        Assert.Null(PipelineCacheFolder.ForUser("demo", Variables()));
        Assert.Null(PipelineCacheFolder.ForUser("demo", Variables((PipelineCacheFolder.Variable, "None"), ("HOME", "/home/jane"))));
        Assert.Equal("/elsewhere", PipelineCacheFolder.ForUser("demo", Variables((PipelineCacheFolder.Variable, "/elsewhere"), ("HOME", "/home/jane"))).Folder);
    }

    /// <summary>A folder store saves by a file renamed into place: the folder made on the first save, nothing left beside the file, a second save replacing it.</summary>
    [Fact]
    public void AFolderStoreReplacesItsFileWhole()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("bn-pipeline-cache-");
        try
        {
            var store = new PipelineCacheFolder(Path.Combine(root.FullName, "app"));
            Assert.Null(store.Load("pipelines-1002-7550"));
            Assert.True(store.Save("pipelines-1002-7550", [1, 2, 3]));
            Assert.True(store.Save("pipelines-1002-7550", [4, 5]));
            Assert.Equal([4, 5], store.Load("pipelines-1002-7550"));
            Assert.Equal([Path.Combine(root.FullName, "app", "pipelines-1002-7550.bin")], Directory.GetFiles(Path.Combine(root.FullName, "app")));
            Assert.Equal(Path.Combine(root.FullName, "app", "pipelines-1002-7550.bin"), store.Describe("pipelines-1002-7550"));
            File.WriteAllText(Path.Combine(root.FullName, "file"), "");
            Assert.False(new PipelineCacheFolder(Path.Combine(root.FullName, "file", "app")).Save("k", [1]));     // a file where the folder would be
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
