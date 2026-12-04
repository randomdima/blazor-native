using System.Diagnostics;
using System.Globalization;
using BlazorNative.Vulkan;

namespace BlazorNative.Platform.Headless;

/// <summary>
/// No window (Cross-Platform-Plan.md §9, 2026-12-04): the host draws each frame off screen through Vulkan, on any device,
/// into an image of the window's size (<see cref="UiSurfaceKind.Offscreen"/>), at most <see cref="FramesPerSecond"/> times a
/// second, and takes no input but a script's. It stops as a window's close does: on SIGINT or SIGTERM, or when the run's
/// time is up. So an app runs its whole loop (device, renderer, frames, exit) where no window may open: tests and gates.
/// </summary>
/// <remarks>
/// The size is the page's (its bn-viewport, else 1280×800 CSS px) unless <see cref="SizeVariable"/> sets one, at the ratio
/// <see cref="UiPlatform.RatioVariable"/> forces, else 1; <see cref="Open"/> prints what it took. With
/// <see cref="FrameVariable"/> naming a file, the last frame is written there as a PNG when the screen closes. With
/// <see cref="InputVariable"/>, its steps are delivered after the first frame, as a pointer would deliver them.
/// </remarks>
public sealed class HeadlessPlatform : UiPlatform
{
    /// <summary>The variable that sets the window's size in CSS px, as <c>WIDTHxHEIGHT</c>.</summary>
    public const string SizeVariable = "BLAZOR_NATIVE_HEADLESS_SIZE";

    /// <summary>The variable that names a PNG file the last frame is written to.</summary>
    public const string FrameVariable = "BLAZOR_NATIVE_HEADLESS_PNG";

    /// <summary>
    /// The variable that scripts input (Hosting-Model-Plan.md HM9): steps separated by <c>;</c>, run in order from the first
    /// frame on: <c>wait MS</c> waits that long, <c>click X,Y</c> clicks the primary button at a point in CSS px. Each click
    /// is reported (<c>APP: headless: clicked at X,Y</c>), so a test knows when to look.
    /// </summary>
    public const string InputVariable = "BLAZOR_NATIVE_HEADLESS_INPUT";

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

    /// <summary>The script's steps (<see cref="InputVariable"/>), in order; none without one.</summary>
    private HeadlessStep[] _steps = [];
    private int _step;

    /// <summary>When the next step is due, in <see cref="Stopwatch"/> ticks; -1 until the first frame was presented.</summary>
    private long _stepDue = -1;

    /// <summary>The script in place of <see cref="InputVariable"/>'s, which is process-wide: a test's.</summary>
    internal string Input { get; init; }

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
        else if (_stepDue < 0)
            _stepDue = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// The script's steps that are due, delivered to <paramref name="input"/>; false when none was (no other input ever
    /// comes: the host then waits for the stop request, or the timer, instead).
    /// </summary>
    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        bool delivered = false;
        while (_stepDue >= 0 && _step < _steps.Length && Stopwatch.GetTimestamp() >= _stepDue)
        {
            HeadlessStep step = _steps[_step++];
            if (!step.Click)
            {
                _stepDue = Stopwatch.GetTimestamp() + (long)(step.WaitMilliseconds * (Stopwatch.Frequency / 1000.0));
                continue;
            }
            int x = (int)MathF.Round(step.X * _ratio), y = (int)MathF.Round(step.Y * _ratio);
            input.Taken(Stopwatch.GetTimestamp());
            input.PointerMove(x, y);
            input.PointerButton(Interaction.PrimaryButton, down: true, x, y);
            input.PointerButton(Interaction.PrimaryButton, down: false, x, y);
            Console.WriteLine($"{_app}: headless: clicked at {Css(step.X)},{Css(step.Y)}");
            delivered = true;
        }
        return delivered;

        static string Css(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    public override IReadOnlyList<UiRequirement> Check() => [UiRequirement.Met("a display", "none needed: headless, drawn off screen")];

    public override string Open(string app, int width, int height)
    {
        string size = Environment.GetEnvironmentVariable(SizeVariable);
        if (size is { Length: > 0 } && !TryParseSize(size, out width, out height))
            return $"{SizeVariable} is \"{size}\", not a size in CSS px";
        _ratio = ForcedRatio ?? 1;
        _size = (Math.Max(1, (int)MathF.Round(width * _ratio)), Math.Max(1, (int)MathF.Round(height * _ratio)));
        string script = Input ?? Environment.GetEnvironmentVariable(InputVariable);
        if (script is { Length: > 0 } && !HeadlessStep.TryParse(script, out _steps))
            return $"{InputVariable} is \"{script}\", not steps such as \"wait 500; click 120,48\"";
        _app = app;
        if ((FramePath ?? Environment.GetEnvironmentVariable(FrameVariable)) is { Length: > 0 } path)
        {
            _framePath = Path.GetFullPath(path);
            _surface = UiSurface.Offscreen(WriteFrame);
        }
        StopOnSignals();
        string ratio = _ratio.ToString("0.###", CultureInfo.InvariantCulture);
        Console.WriteLine($"{app}: headless: {width}x{height} CSS px{(size is { Length: > 0 } ? $" ({SizeVariable})" : "")} at ratio {ratio}{(ForcedRatio != null ? $" ({RatioVariable})" : "")}, " +
            $"drawn off screen at most {FramesPerSecond} times a second, {(_steps.Length > 0 ? $"input by script ({_steps.Length} steps)" : "no input")}" +
            $"{(_framePath != null ? $"; the last frame to {_framePath}" : "")}");
        return null;
    }

    public override string OpenFix(string reason) => reason.StartsWith(InputVariable, StringComparison.Ordinal)
        ? $"write {InputVariable} as steps separated by ';', each \"wait MS\" or \"click X,Y\" in CSS px, or unset it"
        : $"set {SizeVariable} to the width and height in CSS px, such as 1280x800, or unset it";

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

/// <summary>A step of <see cref="HeadlessPlatform.InputVariable"/>'s script: a wait in milliseconds, or a click at a point in CSS px.</summary>
internal readonly record struct HeadlessStep(bool Click, int WaitMilliseconds, float X, float Y)
{
    /// <summary>Steps separated by <c>;</c>: <c>wait MS</c> (0 to 600,000) or <c>click X,Y</c> (finite, not negative).</summary>
    public static bool TryParse(string script, out HeadlessStep[] steps)
    {
        var parsed = new List<HeadlessStep>();
        steps = [];
        foreach (string text in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is ["wait", string ms] && int.TryParse(ms, NumberStyles.None, CultureInfo.InvariantCulture, out int wait) && wait <= 600_000)
                parsed.Add(new HeadlessStep(false, wait, 0, 0));
            else if (words is ["click", string point] && point.Split(',') is [string xs, string ys]
                && float.TryParse(xs, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float x) && float.IsFinite(x)
                && float.TryParse(ys, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float y) && float.IsFinite(y))
                parsed.Add(new HeadlessStep(true, 0, x, y));
            else
                return false;
        }
        steps = [.. parsed];
        return true;
    }
}
