using System.Diagnostics;
using System.Text;
using BlazorNative;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Platform;
using BlazorNative.Style;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using BlazorNative.App;

// htmlview PATH [SECONDS] [--size WxH] [--offscreen] [--ratio R] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N] [--changes N [--target ID]] [--whole] [--mailbox]:
// shows a markup file full screen (UI-Engine-Plan.md §4.11), drawing a frame only when something changed: the page, or
// the screen's size. SECONDS (before or after PATH) 0, the default, runs until the app is stopped; --hold ignores the
// stop request. Off screen (--offscreen, or no screen) it renders one frame at --size, or at the page's bn-viewport.
// --ratio R draws off screen at device pixel ratio R (HiDPI-Plan.md H1): the size stays in CSS px, the frame is R times
// as many device px (rounded half up, as Chromium's), and the page's lengths are zoomed by R.
// --dump writes the first frame as a binary PPM. --check fails when the page has errors. --fonts defaults to the app's
// fonts directory. --device prefers a Vulkan device by name (llvmpipe: lavapipe). --frames N measures
// steady frames: the page painted and presented N more times, with what each costs the app thread and allocates, and the
// GPU's time per frame, whole and by kind of command. --changes N measures a paint-only and a layout change N times each,
// and a text change when the element's first child is text, with each stage's cost and the GPU's, on the element with id
// --target ID (default: the one under the viewport's middle), scrolled into view first. --whole paints what the viewport
// cannot show too, as before Performance-Plan.md P15, for comparing. --frames and --changes turn the engine's
// diagnostics on (PerformanceDiagnostics) unless they are set either way.
// On the screen it reports each click with the element under it (Input-Plan.md I5).
const string App = "htmlview";
UiStartup.Mark("runtime");
ViewerOptions options = ViewerOptions.Parse(args, out string error);
if (options == null)
{
    Console.WriteLine($"{App}: {error}; usage: {App} PATH [SECONDS] [--size WxH] [--offscreen] [--ratio R] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N] [--changes N [--target ID]] [--whole] [--mailbox]");
    return 2;
}
if (options.Frames > 0 || options.Changes > 0)
    PerformanceDiagnostics.EnableUnlessConfigured();                // they report bytes and counters; BLAZOR_NATIVE_DIAGNOSTICS=0 measures without
if (!File.Exists(options.Path))
{
    Console.WriteLine($"{App}: {options.Path}: no such file");
    return 2;
}
if (!Directory.Exists(options.Fonts))
{
    Console.WriteLine($"{App}: no fonts at {options.Fonts} (--fonts DIR)");
    return 2;
}
UiSystemCheck.Begin(display: !options.Offscreen);

var clock = Stopwatch.StartNew();
var text = TextPort.Load(options.Fonts);
UiStartup.Mark("fonts");
var page = new UiPage(options.Path, text, new GlyphCache(text));
page.View.Culls = !options.Whole;
page.DeviceScale = options.Ratio;
UiStartup.Mark("page");
foreach (Diagnostic diagnostic in page.Diagnostics)
    Console.WriteLine($"{App}: {diagnostic}");
Console.WriteLine($"{App}: {options.Path}: {page.Diagnostics.Errors} errors, {page.Diagnostics.Count - page.Diagnostics.Errors} warnings, loaded in {clock.Elapsed.TotalMilliseconds:F1} ms");
if (options.Check && page.Diagnostics.Errors > 0)
    return 1;

UiSystemCheck.Result check = UiSystemCheck.Run(App, display: !options.Offscreen);
if (!check.Vulkan)
    return 3;
UiStartup.Mark("check");
string noDisplay = options.Offscreen ? "asked for" : "the display's requirements are missing";
(int windowWidth, int windowHeight) = options.Size ?? UiHost.WindowSize(page);
UiRequirement noWindow = null;
using UiPlatform platform = options.Offscreen || !check.Display ? null : UiHost.OpenPlatform(App, windowWidth, windowHeight, out noWindow);
if (platform != null)
    UiStartup.Mark("window");
else if (noWindow != null)
{
    UiSystemCheck.Report(App, noWindow with { State = UiRequirementState.Warning });     // it draws off screen instead
    noDisplay = noWindow.Found;
}
CancellationToken stopping = options.Hold || platform == null ? CancellationToken.None : platform.Stopping;
// A lost device is made anew once, from the page as it is; a second loss gives the screen back to the console.
for (int attempt = 0; ; attempt++)
{
    try
    {
        return Show(page, options, platform, noDisplay, stopping);
    }
    catch (VulkanException e) when (e.DeviceLost && attempt == 0)
    {
        Console.WriteLine($"{App}: the GPU device was lost: starting again");
    }
    catch (VulkanException e)
    {
        UiSystemCheck.Report(App, UiSystemCheck.DeviceFailure(e));
        return 3;
    }
}

static int Show(UiPage page, ViewerOptions options, UiPlatform platform, string reason, CancellationToken stopping)
{
    using UiDevice device = UiDevice.Create(App, platform?.Surface, options.Device);
    UiStartup.Mark("device");
    using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
    UiStartup.Mark("renderer");
    using UiScreen screen = platform == null ? null : UiHost.OpenScreen(platform, device, renderer, options.Mailbox, out reason);
    if (screen == null)
    {
        (int width, int height) = UiPage.DeviceSize(options.Size ?? page.Viewport ?? (1280, 800), options.Ratio);
        Console.WriteLine($"{App}: off screen ({reason}): {width}x{height}{(options.Ratio != 1 ? $" device px at ratio {options.Ratio:0.###}" : "")} on {device.Name}");
        page.Render(renderer, width, height, App);
        UiStartup.Mark("update");
        using var target = new UiOffscreen(device, width, height);
        UiStartup.Mark("target");
        long started = Stopwatch.GetTimestamp();
        ReadOnlySpan<uint> frame = target.Render(renderer);
        Console.WriteLine($"{App}: frame drawn in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms (record, submit, wait)");
        UiStartup.FirstFrame(App, "frame");
        if (options.Frames > 0)
        {
            var gpu = new GpuTimes(renderer, options.Frames);
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < options.Frames; i++)
            {
                renderer.SetDisplayList(page.List);
                target.Render(renderer);
                gpu.Take();
            }
            Console.WriteLine($"{App}: off screen over {options.Frames} frames: {Stopwatch.GetElapsedTime(start).TotalMilliseconds / options.Frames:F3} ms each (instances, record, submit, wait), " +
                $"{(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / options.Frames} B allocated per frame");
            Console.WriteLine($"{App}:   GPU per frame: {gpu.Summary()}");
            UiPage.MeasureGpuByKind(renderer, () => target.Render(renderer), options.Frames, App);
        }
        if (options.Changes > 0)
            page.MeasureChanges(renderer, width, height, () => { long t = Stopwatch.GetTimestamp(); target.Render(renderer); return Stopwatch.GetElapsedTime(t).TotalMilliseconds; }, options.Changes, options.Target, App);
        if (options.Dump != null)
        {
            Ppm.Write(options.Dump, frame, width, height);
            Console.WriteLine($"{App}: frame written to {options.Dump}");
        }
        return 0;
    }

    UiStartup.Mark("swapchain");
    UiHost.Show(App, platform, device, renderer, screen, page, options.Seconds, stopping, readBack: options.Dump != null, afterFirstFrame: shown =>
    {
        if (options.Frames > 0)
        {
            shown.MeasureFrames(renderer, screen, options.Frames, App);
            UiPage.MeasureGpuByKind(renderer, () => screen.Present(), options.Frames, App);
        }
        if (options.Changes > 0)
            shown.MeasureChanges(renderer, screen.Width, screen.Height, () => screen.Present(), options.Changes, options.Target, App);
        if (options.Dump != null && screen.FrameRead)
        {
            Ppm.Write(options.Dump, screen.Frame, screen.Width, screen.Height);
            Console.WriteLine($"{App}: frame written to {options.Dump}");
        }
    });
    return 0;
}

internal sealed class ViewerOptions
{
    public string Path;
    public int Seconds, Frames, Changes;
    public (int Width, int Height)? Size;
    public float Ratio = 1;
    public bool Offscreen, Check, Hold, Mailbox, Whole;
    public string Dump, Device, Target;
    public string Fonts = UiHost.DefaultFonts;

    public static ViewerOptions Parse(string[] args, out string error)
    {
        error = null;
        var options = new ViewerOptions();
        bool seconds = false;
        for (int i = 0; i < args.Length; i++)
        {
            string value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--offscreen":
                    options.Offscreen = true;
                    break;
                case "--check":
                    options.Check = true;
                    break;
                case "--hold":
                    options.Hold = true;
                    break;
                case "--mailbox":
                    options.Mailbox = true;
                    break;
                case "--whole":
                    options.Whole = true;
                    break;
                case "--size" when UiPage.ParseSize(value) is { } size:
                    options.Size = size;
                    i++;
                    break;
                case "--ratio" when float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ratio) && ratio > 0 && float.IsFinite(ratio):
                    options.Ratio = ratio;
                    options.Offscreen = true;                   // a window's ratio is its output's (HiDPI-Plan.md H3)
                    i++;
                    break;
                case "--dump" when value != null:
                    options.Dump = value;
                    i++;
                    break;
                case "--fonts" when value != null:
                    options.Fonts = value;
                    i++;
                    break;
                case "--frames" when int.TryParse(value, out int frames) && frames > 0:
                    options.Frames = frames;
                    i++;
                    break;
                case "--changes" when int.TryParse(value, out int changes) && changes > 0:
                    options.Changes = changes;
                    i++;
                    break;
                case "--target" when value != null:
                    options.Target = value;
                    i++;
                    break;
                case "--device" when value != null:
                    options.Device = value;
                    i++;
                    break;
                default:
                    if (!seconds && int.TryParse(args[i], out int count) && count >= 0)
                    {
                        options.Seconds = count;
                        seconds = true;
                        break;
                    }
                    if (options.Path == null && !args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        options.Path = args[i];
                        break;
                    }
                    error = "unexpected argument '" + args[i] + "'";
                    return null;
            }
        }
        if (options.Path == null)
            error = "no file";
        return options.Path == null ? null : options;
    }
}

/// <summary>A frame (B8G8R8A8 words) as a binary PPM, as the samples dump theirs for the GPU harness.</summary>
internal static class Ppm
{
    public static void Write(string path, ReadOnlySpan<uint> pixels, int width, int height)
    {
        string directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        byte[] header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        // One write: the FAT driver writes through, so many small writes would each cost a disk round trip.
        var file = new byte[header.Length + width * height * 3];
        header.CopyTo(file, 0);
        int at = header.Length;
        foreach (uint pixel in pixels[..(width * height)])
        {
            file[at++] = (byte)(pixel >> 16);
            file[at++] = (byte)(pixel >> 8);
            file[at++] = (byte)pixel;
        }
        File.WriteAllBytes(path, file);
    }
}
