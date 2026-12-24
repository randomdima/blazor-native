using System.Runtime.InteropServices;
using BlazorNative.Platform;

namespace BlazorNative.Tests;

/// <summary>
/// The software Vulkan driver left out where a GPU's is there (Memory-Plan.md ME17): what the Vulkan loader finds in the
/// process's environment while the device is made, and after. Nothing here makes a device.
/// </summary>
[Collection(TextPorts.Collection)]                          // no other class that makes a device runs meanwhile
public sealed partial class SoftwareVulkanTests
{
    [LibraryImport("libc", EntryPoint = "getenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetEnv(string name);

    private static string Disabled => Marshal.PtrToStringUTF8(GetEnv("VK_LOADER_DRIVERS_DISABLE"));

    private static bool Applies => OperatingSystem.IsLinux() && Disabled == null
        && Environment.GetEnvironmentVariable("VK_DRIVER_FILES") == null && Environment.GetEnvironmentVariable("VK_ICD_FILENAMES") == null;

    [Fact]
    public void ADeviceIsMadeWithoutLavapipeAndTheEnvironmentPutBack()
    {
        if (!Applies)
            return;
        var seen = new List<string>();
        Assert.Equal(1, SoftwareVulkan.Avoid(null, () => { seen.Add(Disabled); return 1; }, _ => true));
        Assert.Equal(["*lvp*"], seen);
        Assert.Null(Disabled);
    }

    /// <summary>With no GPU's driver the loader finds none, and the software one is the fallback.</summary>
    [Fact]
    public void WithNoOtherDriverEveryOneIsTried()
    {
        if (!Applies)
            return;
        var seen = new List<string>();
        Assert.Equal(2, SoftwareVulkan.Avoid(null, () =>
        {
            seen.Add(Disabled);
            return seen.Count == 1 ? throw new InvalidOperationException("no Vulkan physical device") : 2;
        }, e => e is InvalidOperationException));
        Assert.Equal(["*lvp*", null], seen);

        Assert.Throws<IOException>(() => SoftwareVulkan.Avoid<int>(null, () => throw new IOException(), e => e is InvalidOperationException));
        Assert.Null(Disabled);
    }

    [Fact]
    public void ADeviceAskedForByNameIsLookedForAmongAll()
    {
        if (!Applies)
            return;
        Assert.Null(SoftwareVulkan.Avoid("llvmpipe", () => Disabled, _ => true));
    }
}
