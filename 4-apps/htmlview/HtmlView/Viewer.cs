using System.Diagnostics;
using System.Text;
using BlazorNative;
using BlazorNative.App;
using BlazorNative.Platform;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace HtmlView;

/// <summary>htmlview's viewer (Program.cs gives its options); a measuring host adds its own through <see cref="ViewerHooks"/>.</summary>
public static class Viewer
{
    private const string Options = "PATH [SECONDS] [--size WxH] [--offscreen] [--ratio R] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N] [--mailbox]";

    /// <summary>Shows or renders the page <paramref name="args"/> name; returns the process's exit code.</summary>
    public static int Run(string app, string[] args, ViewerHooks hooks = null)
    {
        UiStartup.Mark("runtime");
        ViewerOptions options = ViewerOptions.Parse(args, out string error);
        if (options == null)
        {
            Console.WriteLine($"{app}: {error}; usage: {app} {Options}{(hooks?.Usage != null ? " " + hooks.Usage : "")}");
            return 2;
        }
        if (options.Frames > 0)
            PerformanceDiagnostics.EnableUnlessConfigured();            // they report bytes and counters; BLAZOR_NATIVE_DIAGNOSTICS=0 measures without
        if (!File.Exists(options.Path))
        {
            Console.WriteLine($"{app}: {options.Path}: no such file");
            return 2;
        }
        if (!Directory.Exists(options.Fonts))
        {
            Console.WriteLine($"{app}: no fonts at {options.Fonts} (--fonts DIR)");
            return 2;
        }
        UiSystemCheck.Begin(display: !options.Offscreen);

        var clock = Stopwatch.StartNew();
        var text = TextPort.Load(options.Fonts);
        UiStartup.Mark("fonts");
        var page = new UiPage(options.Path, text, new GlyphCache(text));
        hooks?.Loaded?.Invoke(page);
        page.DeviceScale = options.Ratio;
        UiStartup.Mark("page");
        foreach (Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{app}: {diagnostic}");
        Console.WriteLine($"{app}: {options.Path}: {page.Diagnostics.Errors} errors, {page.Diagnostics.Count - page.Diagnostics.Errors} warnings, loaded in {clock.Elapsed.TotalMilliseconds:F1} ms");
        if (options.Check && page.Diagnostics.Errors > 0)
            return 1;

        UiSystemCheck.Result check = UiSystemCheck.Run(app, display: !options.Offscreen);
        if (!check.Vulkan)
            return 3;
        UiStartup.Mark("check");
        string noDisplay = options.Offscreen ? "asked for" : "the display's requirements are missing";
        (int windowWidth, int windowHeight) = options.Size ?? UiHost.WindowSize(page);
        UiRequirement noWindow = null;
        using UiPlatform platform = options.Offscreen || !check.Display ? null : UiHost.OpenPlatform(app, windowWidth, windowHeight, out noWindow);
        if (platform != null)
            UiStartup.Mark("window");
        else if (noWindow != null)
        {
            UiSystemCheck.Report(app, noWindow with { State = UiRequirementState.Warning });     // it draws off screen instead
            noDisplay = noWindow.Found;
        }
        CancellationToken stopping = options.Hold || platform == null ? CancellationToken.None : platform.Stopping;
        // A lost device is made anew once, from the page as it is; a second loss gives the screen back to the console.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return Show(app, page, options, hooks, platform, noDisplay, stopping);
            }
            catch (VulkanException e) when (e.DeviceLost && attempt == 0)
            {
                Console.WriteLine($"{app}: the GPU device was lost: starting again");
            }
            catch (VulkanException e)
            {
                UiSystemCheck.Report(app, UiSystemCheck.DeviceFailure(e));
                return 3;
            }
        }
    }

    private static int Show(string app, UiPage page, ViewerOptions options, ViewerHooks hooks, UiPlatform platform, string reason, CancellationToken stopping)
    {
        using UiDevice device = UiDevice.Create(app, platform?.Surface, options.Device);
        UiStartup.Mark("device");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        UiStartup.Mark("renderer");
        using UiScreen screen = platform == null ? null : UiHost.OpenScreen(platform, device, renderer, options.Mailbox, out reason);
        if (screen == null)
        {
            (int width, int height) = UiPage.DeviceSize(options.Size ?? page.Viewport ?? (1280, 800), options.Ratio);
            Console.WriteLine($"{app}: off screen ({reason}): {width}x{height}{(options.Ratio != 1 ? $" device px at ratio {options.Ratio:0.###}" : "")} on {device.Name}");
            page.Render(renderer, width, height, app);
            UiStartup.Mark("update");
            using var target = new UiOffscreen(device, width, height);
            UiStartup.Mark("target");
            long started = Stopwatch.GetTimestamp();
            ReadOnlySpan<uint> frame = target.Render(renderer);
            Console.WriteLine($"{app}: frame drawn in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms (record, submit, wait)");
            UiStartup.FirstFrame(app, "frame");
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
                Console.WriteLine($"{app}: off screen over {options.Frames} frames: {Stopwatch.GetElapsedTime(start).TotalMilliseconds / options.Frames:F3} ms each (instances, record, submit, wait), " +
                    $"{(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / options.Frames} B allocated per frame");
                Console.WriteLine($"{app}:   GPU per frame: {gpu.Summary()}");
                UiPage.MeasureGpuByKind(renderer, () => target.Render(renderer), options.Frames, app);
            }
            hooks?.Measure?.Invoke(page, renderer, width, height, () => { long t = Stopwatch.GetTimestamp(); target.Render(renderer); return Stopwatch.GetElapsedTime(t).TotalMilliseconds; });
            if (options.Dump != null)
            {
                Ppm.Write(options.Dump, frame, width, height);
                Console.WriteLine($"{app}: frame written to {options.Dump}");
            }
            return 0;
        }

        UiStartup.Mark("swapchain");
        UiHost.Show(app, platform, device, renderer, screen, page, options.Seconds, stopping, readBack: options.Dump != null, afterFirstFrame: shown =>
        {
            if (options.Frames > 0)
            {
                shown.MeasureFrames(renderer, screen, options.Frames, app);
                UiPage.MeasureGpuByKind(renderer, () => screen.Present(), options.Frames, app);
            }
            hooks?.Measure?.Invoke(shown, renderer, screen.Width, screen.Height, () => screen.Present());
            if (options.Dump != null && screen.FrameRead)
            {
                Ppm.Write(options.Dump, screen.Frame, screen.Width, screen.Height);
                Console.WriteLine($"{app}: frame written to {options.Dump}");
            }
        });
        return 0;
    }
}

/// <summary>What a measuring host (common/tests/perf/PageBench) adds to <see cref="Viewer"/>.</summary>
public sealed class ViewerHooks
{
    /// <summary>The host's options, for the usage line.</summary>
    public string Usage { get; init; }

    /// <summary>The page just loaded, before its first update.</summary>
    public Action<UiPage> Loaded { get; init; }

    /// <summary>
    /// After the first frame (and <c>--frames</c>' measurement): the page, its renderer, the frame's device size, and a
    /// function that draws a frame and returns its milliseconds.
    /// </summary>
    public Action<UiPage, UiRenderer, int, int, Func<double>> Measure { get; init; }
}

internal sealed class ViewerOptions
{
    public string Path;
    public int Seconds, Frames;
    public (int Width, int Height)? Size;
    public float Ratio = 1;
    public bool Offscreen, Check, Hold, Mailbox;
    public string Dump, Device;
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
