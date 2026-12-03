using BlazorNative.Images;
using BlazorNative.Paint;
using BlazorNative.Text;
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

    /// <summary>The same device kept to Vulkan 1.1: a render pass and 1.1's barriers. Asked for only once <see cref="Get"/> has a device.</summary>
    public static readonly Lazy<UiDevice> Vulkan11 = new(() => UiDevice.Create("ui-tests", surface: null, preferredDevice: "llvmpipe", vulkan13: false));

    /// <summary>The glyph cache of the vendored fonts, shared by the frames drawn here.</summary>
    public static readonly Lazy<GlyphCache> Glyphs = new(() => new GlyphCache((TextPort)TextPorts.Vendored));

    /// <summary>The view's frame on the device (its <see cref="DocumentView.FrameList"/>), as 0xRRGGBB.</summary>
    public static uint[] Frame(UiDevice device, DocumentView view) => Frame(device, view, out _);

    /// <summary><paramref name="list"/>'s frame, alpha kept; its transforms moving as <paramref name="movesAs"/>'s, a renderer of a list with the same transforms.</summary>
    public static uint[] Frame(UiDevice device, DisplayList list, ImageStore images, UiRenderer movesAs = null) => Frame(device, list, images, out _, alpha: true, movesAs: movesAs);

    /// <param name="quads">The renderer's quad count for the frame.</param>
    /// <param name="alpha">Keeps each pixel's alpha, which the references lack.</param>
    /// <param name="strips">Draws rounded rings as strips (<see cref="UiRenderer.DrawsRingsAsStrips"/>), the default; false draws them whole.</param>
    public static uint[] Frame(UiDevice device, DocumentView view, out int quads, bool alpha = false, bool strips = true)
        => Frame(device, view.FrameList, view.Layout.Images, out quads, alpha, strips);

    private static uint[] Frame(UiDevice device, DisplayList list, ImageStore images, out int quads, bool alpha = false, bool strips = true, UiRenderer movesAs = null)
    {
        using var renderer = new UiRenderer(device, Glyphs.Value, images) { DrawsRingsAsStrips = strips };
        if (movesAs != null)
            renderer.MoveAs(movesAs);
        renderer.SetDisplayList(list);
        using var offscreen = new UiOffscreen(device, list.Width, list.Height);
        uint[] pixels = offscreen.Render(renderer).ToArray();
        quads = renderer.QuadCount;
        if (alpha)
            return pixels;
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        return pixels;
    }
}
