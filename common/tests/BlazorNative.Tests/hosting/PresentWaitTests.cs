using BlazorNative.App;
using BlazorNative.Vulkan.Glue;
using Vortice.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// Frames paced by present wait (Tech-Debt S64): the extensions taken only where both are offered with their features,
/// each present labelled with the next id of its swapchain and waited for once, and the host's choice between the
/// platform's own pacing, present wait and none.
/// </summary>
[Collection(TextPorts.Collection)]
public class PresentWaitTests(ITestOutputHelper output)
{
    [Fact]
    public void PresentWaitIsUsedOnlyWithBothExtensionsAndBothFeatures()
    {
        string[] both = ["VK_KHR_swapchain", "VK_KHR_present_id", "VK_KHR_present_wait"];
        Assert.True(Gpu.PresentWaitUsable(both, presentId: true, presentWait: true));
        Assert.False(Gpu.PresentWaitUsable(both, presentId: true, presentWait: false));
        Assert.False(Gpu.PresentWaitUsable(both, presentId: false, presentWait: true));
        Assert.False(Gpu.PresentWaitUsable(["VK_KHR_swapchain", "VK_KHR_present_id"], true, true));
        Assert.False(Gpu.PresentWaitUsable(["VK_KHR_swapchain", "VK_KHR_present_wait"], true, true));
        Assert.False(Gpu.PresentWaitUsable([], true, true));
    }

    [Fact]
    public void EachPresentThatReachesTheSurfaceTakesTheNextIdAndIsWaitedForOnce()
    {
        var ids = new PresentIds();
        Assert.Equal(1ul, ids.Next);
        Assert.False(ids.Pending);

        Assert.True(ids.Presented(VkResult.Success));
        Assert.Equal(1ul, ids.Last);
        Assert.True(ids.Pending);
        ids.WaitedFor();
        Assert.False(ids.Pending);

        Assert.True(ids.Presented(VkResult.SuboptimalKHR));     // reached the surface: the id is used
        Assert.False(ids.Presented(VkResult.ErrorOutOfDateKHR));    // did not: the next present takes it
        Assert.Equal(2ul, ids.Last);
        Assert.Equal(3ul, ids.Next);
        Assert.True(ids.Presented(VkResult.Success));
        Assert.True(ids.Pending);
        ids.WaitedFor();                                        // the last present covers the ones before it
        Assert.Equal(3ul, ids.Waited);
        Assert.False(ids.Pending);

        ids = default;                                          // a new swapchain counts from 1 again
        Assert.Equal(1ul, ids.Next);
        Assert.False(ids.Pending);
    }

    [Theory]
    [InlineData(true, true, null, "Display")]                // Wayland: frame callbacks, with or without present wait
    [InlineData(false, true, null, "Display")]
    [InlineData(true, false, null, "PresentWait")]           // os.net, Win32, X11, Android where the device offers it
    [InlineData(false, false, null, "None")]                 // and where it does not: as before
    [InlineData(true, true, "present-wait", "PresentWait")]
    [InlineData(false, true, "present-wait", "None")]
    [InlineData(true, false, " Display ", "None")]
    [InlineData(true, true, "none", "None")]
    [InlineData(true, false, "other", "PresentWait")]
    public void TheHostPacesByThePlatformElsePresentWaitElseNothing(bool presentWait, bool platformPaces, string chosen, string expected)
        => Assert.Equal(expected, UiHost.Pacing(presentWait, platformPaces, chosen).ToString());

    /// <summary>A device made to present, on lavapipe (which offers neither extension) and on the machine's first other GPU, at 1.3 and kept to 1.1.</summary>
    [Fact]
    public void ADeviceToPresentEnablesPresentWaitWhereOfferedAndIsMadeWithoutIt()
    {
        foreach (string preferred in new[] { "llvmpipe", null })
        {
            foreach (bool vulkan13 in new[] { true, false })
            {
                Gpu gpu;
                try
                {
                    gpu = new Gpu("ui-tests", ["VK_KHR_surface"], ScreenPresenter.DeviceExtensions, preferred, vulkan13);
                }
                catch (Exception e) when (e is VulkanFailure or DllNotFoundException or InvalidOperationException)
                {
                    // Lavapipe is the one device every run has; the machine's other GPU may be missing.
                    if (preferred != null)
                        RenderDevice.Unavailable(output, $"{preferred}: {e.Message}");
                    else
                        output.WriteLine($"no Vulkan device (default): {e.Message}");
                    continue;
                }
                using (gpu)
                {
                    output.WriteLine($"{gpu.Name}, Vulkan 1.3 {gpu.Vulkan13}: present wait {gpu.PresentWait}");
                    if (gpu.Name.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase))
                        Assert.False(gpu.PresentWait);
                }
            }
        }
        if (RenderDevice.Get(output) is { } offscreen)
            Assert.False(offscreen.PresentWait);                // not asked for without a swapchain
    }
}
