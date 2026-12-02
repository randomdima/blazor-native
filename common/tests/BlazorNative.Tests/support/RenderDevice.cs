using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// The off-screen device the render tests share, on lavapipe, made once. A test without it fails, as one that draws
/// nothing proves nothing; with BLAZOR_NATIVE_REQUIRE_VULKAN=0 it passes instead and says why (a machine without Vulkan).
/// </summary>
internal static class RenderDevice
{
    private static readonly Lazy<(UiDevice Device, string Problem)> Made = new(() =>
    {
        try
        {
            return (UiDevice.Create("ui-tests", screen: false, preferredDevice: "llvmpipe"), null);
        }
        catch (Exception e) when (e is VulkanException or DllNotFoundException or InvalidOperationException)
        {
            return (null, e.Message);
        }
    });

    public static bool Required => Environment.GetEnvironmentVariable("BLAZOR_NATIVE_REQUIRE_VULKAN") != "0";

    /// <summary>The device, or null when there is none and none is required: the caller then returns, passing.</summary>
    public static UiDevice Get(ITestOutputHelper output = null)
    {
        (UiDevice device, string problem) = Made.Value;
        if (device == null)
            Unavailable(output, problem);
        return device;
    }

    /// <summary>Reports a device that could not be made: a failure, unless none is required.</summary>
    public static void Unavailable(ITestOutputHelper output, string problem)
    {
        if (Required)
            Assert.Fail($"no Vulkan device: {problem} (BLAZOR_NATIVE_REQUIRE_VULKAN=0 lets the render tests pass without one)");
        output?.WriteLine($"no Vulkan: {problem}");
    }
}
