using System.Diagnostics;
using System.Globalization;
using BlazorNative.Vulkan;

namespace BlazorNative.Platform.Headless;

/// <summary>
/// No window (Cross-Platform-Plan.md §9, 2026-12-04): the host draws each frame off screen through Vulkan, on any device,
/// into an image of the window's size (<see cref="UiSurfaceKind.Offscreen"/>), at most <see cref="FramesPerSecond"/> times a
/// second, and takes no input. It stops as a window's close does: on SIGINT or SIGTERM, or when the run's time is up. So an
/// app runs its whole loop (device, renderer, frames, exit) where no window may open: tests and gates.
/// </summary>
/// <remarks>
/// The size is the page's (its bn-viewport, else 1280×800 CSS px) unless <see cref="SizeVariable"/> sets one, at the ratio
/// <see cref="UiPlatform.RatioVariable"/> forces, else 1; <see cref="Open"/> prints what it took. With
/// <see cref="FrameVariable"/> naming a file, the last frame is written there as a PNG when the screen closes.
/// </remarks>
public sealed class HeadlessPlatform : UiPlatform
{
    /// <summary>The variable that sets the window's size in CSS px, as <c>WIDTHxHEIGHT</c>.</summary>
    public const string SizeVariable = "BLAZOR_NATIVE_HEADLESS_SIZE";

    /// <summary>The variable that names a PNG file the last frame is written to.</summary>
    public const string FrameVariable = "BLAZOR_NATIVE_HEADLESS_PNG";

    /// <summary>The timer's rate in place of a display's: a frame is drawn no sooner than this many a second after the last.</summary>
    public const int FramesPerSecond = 60;

    private static readonly double s_frameMilliseconds = 1000.0 / FramesPerSecond;

    private UiSurface _surface = UiSurface.Offscreen();
    private (int Width, int Height) _size;
    private float _ratio = 1;
    private string _app, _framePath;

    /// <summary>The PNG file for the last frame in place of <see cref="FrameVariable"/>'s, which is process-wide: a test's.</summary>
    internal string FramePath { get; init; }

    /// <summary>When the last frame was presented, in <see cref="Stopwatch"/> ticks; -1 when none waits for the timer.</summary>
    private long _presentedAt = -1;

    public override string Name => "Headless";
    public override UiSurface Surface => _surface;
    public override (int Width, int Height) Size => _size;
    public override float DeviceScale => _ratio;
    public override bool PacesFrames => true;

    public override int FrameWaitMilliseconds
        => _presentedAt < 0 ? 0 : (int)Math.Ceiling(Math.Max(0, s_frameMilliseconds - Stopwatch.GetElapsedTime(_presentedAt).TotalMilliseconds));

    public override void Presenting() => _presentedAt = Stopwatch.GetTimestamp();

    public override void Presented(bool shown)
    {
        if (!shown)
            _presentedAt = -1;
    }

    /// <summary>No input ever comes: the host waits for the stop request instead.</summary>
    public override bool Wait(int milliseconds, IUiInputSink input) => false;

    public override IReadOnlyList<UiRequirement> Check() => [UiRequirement.Met("a display", "none needed: headless, drawn off screen")];

    public override string Open(string app, int width, int height)
    {
        string size = Environment.GetEnvironmentVariable(SizeVariable);
        if (size is { Length: > 0 } && !TryParseSize(size, out width, out height))
            return $"{SizeVariable} is \"{size}\", not a size in CSS px";
        _ratio = ForcedRatio ?? 1;
        _size = (Math.Max(1, (int)MathF.Round(width * _ratio)), Math.Max(1, (int)MathF.Round(height * _ratio)));
        _app = app;
        if ((FramePath ?? Environment.GetEnvironmentVariable(FrameVariable)) is { Length: > 0 } path)
        {
            _framePath = Path.GetFullPath(path);
            _surface = UiSurface.Offscreen(WriteFrame);
        }
        StopOnSignals();
        string ratio = _ratio.ToString("0.###", CultureInfo.InvariantCulture);
        Console.WriteLine($"{app}: headless: {width}x{height} CSS px{(size is { Length: > 0 } ? $" ({SizeVariable})" : "")} at ratio {ratio}{(ForcedRatio != null ? $" ({RatioVariable})" : "")}, " +
            $"drawn off screen at most {FramesPerSecond} times a second, no input{(_framePath != null ? $"; the last frame to {_framePath}" : "")}");
        return null;
    }

    public override string OpenFix(string reason) => $"set {SizeVariable} to the width and height in CSS px, such as 1280x800, or unset it";

    /// <summary>A size as <c>WIDTHxHEIGHT</c>, each side from 1 to 16384.</summary>
    internal static bool TryParseSize(string text, out int width, out int height)
    {
        width = height = 0;
        string[] sides = text.Trim().Split('x');
        return sides.Length == 2
            && int.TryParse(sides[0], NumberStyles.None, CultureInfo.InvariantCulture, out width) && width is >= 1 and <= 16384
            && int.TryParse(sides[1], NumberStyles.None, CultureInfo.InvariantCulture, out height) && height is >= 1 and <= 16384;
    }

    private void WriteFrame(ReadOnlySpan<uint> pixels, int width, int height)
    {
        try
        {
            PngFile.Write(_framePath, pixels, width, height);
            Console.WriteLine($"{_app}: the last frame, {width}x{height}, written to {_framePath}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"{_app}: the last frame could not be written to {_framePath}: {e.Message}");
        }
    }
}
