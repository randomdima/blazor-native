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
    /// frame on: <c>wait MS</c> waits that long, <c>click X,Y [BUTTON]</c> clicks a button (the DOM's number: 0 the primary,
    /// 3 back, 4 forward; 0 when left out) at a point in CSS px, <c>down X,Y [BUTTON]</c>, <c>move X,Y</c> and
    /// <c>up X,Y [BUTTON]</c> press, move and release apart (a drag), <c>key [MODIFIER+]...KEY</c> presses and releases a key
    /// (<c>key Alt+ArrowLeft</c>; the engine's key names, or a character, which the key types: <c>key Control+a</c>,
    /// <c>key Shift+a</c> types A; modifiers Shift, Control, Alt, Meta), <c>type TEXT</c> types the rest of the step a
    /// character at a time to the focused element, <c>wheel X,Y NOTCHES</c> turns the wheel there (positive down). Each
    /// step but a wait is reported (<c>APP: headless: clicked at X,Y</c>, <c>APP: headless: down at X,Y</c>,
    /// <c>APP: headless: pressed KEY</c>, <c>APP: headless: typed "TEXT"</c>, <c>APP: headless: wheel N at X,Y</c>), so a
    /// test knows when to look.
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

    private PipelineCacheFolder _pipelines;

    /// <summary>The user's cache folder for the app (<see cref="PipelineCacheFolder.ForUser"/>), from <see cref="Open"/> on.</summary>
    public override IUiPipelineStore PipelineStore => _pipelines;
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
            if (step.Kind == HeadlessStepKind.Wait)
            {
                _stepDue = Stopwatch.GetTimestamp() + (long)(step.WaitMilliseconds * (Stopwatch.Frequency / 1000.0));
                continue;
            }
            input.Taken(Stopwatch.GetTimestamp());
            int x = (int)MathF.Round(step.X * _ratio), y = (int)MathF.Round(step.Y * _ratio);
            if (step.Kind == HeadlessStepKind.Type)
            {
                for (int i = 0; i < step.Text.Length; i += char.IsSurrogatePair(step.Text, i) ? 2 : 1)
                {
                    int character = char.ConvertToUtf32(step.Text, i);
                    UiKey key = character == ' ' ? UiKey.Space : UiKey.Other;
                    input.Key(key, UiModifiers.None, character, down: true);
                    input.Key(key, UiModifiers.None, character, down: false);
                }
                Console.WriteLine($"{_app}: headless: typed \"{step.Text}\"");
            }
            else if (step.Kind == HeadlessStepKind.Key)
            {
                input.Key(step.Key, step.Modifiers, step.Character, down: true);
                input.Key(step.Key, step.Modifiers, step.Character, down: false);
                string name = step.Key == UiKey.Other ? char.ConvertFromUtf32(step.Character) : step.Key.ToString();
                Console.WriteLine($"{_app}: headless: pressed {(step.Modifiers != UiModifiers.None ? step.Modifiers.ToString().Replace(", ", "+") + "+" : "")}{name}");
            }
            else if (step.Kind is HeadlessStepKind.Down or HeadlessStepKind.Move or HeadlessStepKind.Up)
            {
                input.PointerMove(x, y);
                if (step.Kind != HeadlessStepKind.Move)
                    input.PointerButton(step.Button, down: step.Kind == HeadlessStepKind.Down, x, y);
                Console.WriteLine($"{_app}: headless: {step.Kind.ToString().ToLowerInvariant()} at {Css(step.X)},{Css(step.Y)}");
            }
            else if (step.Kind == HeadlessStepKind.Wheel)
            {
                input.PointerMove(x, y);
                input.Wheel(0, step.Notches, x, y);
                Console.WriteLine($"{_app}: headless: wheel {step.Notches} at {Css(step.X)},{Css(step.Y)}");
            }
            else
            {
                input.PointerMove(x, y);
                input.PointerButton(step.Button, down: true, x, y);
                input.PointerButton(step.Button, down: false, x, y);
                Console.WriteLine($"{_app}: headless: clicked at {Css(step.X)},{Css(step.Y)}{(step.Button != Interaction.PrimaryButton ? $" with button {step.Button}" : "")}");
            }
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
            return $"{InputVariable} is \"{script}\", not steps such as \"wait 500; click 120,48; wheel 640,400 5; key Alt+ArrowLeft\"";
        _app = app;
        _pipelines = PipelineCacheFolder.ForUser(app);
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
        ? $"write {InputVariable} as steps separated by ';', each \"wait MS\", \"click X,Y [BUTTON]\", \"down X,Y [BUTTON]\", \"move X,Y\", \"up X,Y [BUTTON]\" or \"wheel X,Y NOTCHES\" in CSS px, \"key [MODIFIER+]KEY\" or \"type TEXT\", or unset it"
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

internal enum HeadlessStepKind : byte
{
    Wait,
    Click,
    Key,
    Wheel,
    Type,
    Down,
    Move,
    Up,
}

/// <summary>
/// A step of <see cref="HeadlessPlatform.InputVariable"/>'s script: a wait in milliseconds, a click, press, move or release
/// of a button or a wheel's notches at a point in CSS px, a key (with the character it types), or text typed.
/// </summary>
internal readonly record struct HeadlessStep(HeadlessStepKind Kind, int WaitMilliseconds, float X, float Y, int Button = 0, UiKey Key = UiKey.Other, UiModifiers Modifiers = UiModifiers.None, int Notches = 0, string Text = null, int Character = 0)
{
    /// <summary>
    /// Steps separated by <c>;</c>: <c>wait MS</c> (0 to 600,000), <c>click X,Y [BUTTON]</c> (finite, not negative; a button
    /// from 0 to 4), <c>down X,Y [BUTTON]</c> and <c>up X,Y [BUTTON]</c> as a click's, <c>move X,Y</c>,
    /// <c>wheel X,Y NOTCHES</c> (the point as a click's; notches a whole number, not 0), <c>key [MODIFIER+]KEY</c> (a named
    /// key, not <c>Other</c>, or one character, upper case with Shift), or <c>type TEXT</c> (not empty; spaces within it kept).
    /// </summary>
    public static bool TryParse(string script, out HeadlessStep[] steps)
    {
        var parsed = new List<HeadlessStep>();
        steps = [];
        foreach (string text in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is ["type", _, ..])
                parsed.Add(new HeadlessStep(HeadlessStepKind.Type, 0, 0, 0, Text: text["type".Length..].Trim()));
            else if (words is ["wait", string ms] && int.TryParse(ms, NumberStyles.None, CultureInfo.InvariantCulture, out int wait) && wait <= 600_000)
                parsed.Add(new HeadlessStep(HeadlessStepKind.Wait, wait, 0, 0));
            else if (words is ["click", string point, ..] && words.Length <= 3 && ParsePoint(point) is { } clickAt
                && ParseButton(words.Length == 3 ? words[2] : "0") is { } button)
                parsed.Add(new HeadlessStep(HeadlessStepKind.Click, 0, clickAt.X, clickAt.Y, button));
            else if (words is [("down" or "up") and string press, string pressPoint, ..] && words.Length <= 3 && ParsePoint(pressPoint) is { } pressAt
                && ParseButton(words.Length == 3 ? words[2] : "0") is { } pressButton)
                parsed.Add(new HeadlessStep(press == "down" ? HeadlessStepKind.Down : HeadlessStepKind.Up, 0, pressAt.X, pressAt.Y, pressButton));
            else if (words is ["move", string movePoint] && ParsePoint(movePoint) is { } moveAt)
                parsed.Add(new HeadlessStep(HeadlessStepKind.Move, 0, moveAt.X, moveAt.Y));
            else if (words is ["wheel", string at, string count] && ParsePoint(at) is { } wheelAt
                && int.TryParse(count, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int notches) && notches != 0)
                parsed.Add(new HeadlessStep(HeadlessStepKind.Wheel, 0, wheelAt.X, wheelAt.Y, Notches: notches));
            else if (words is ["key", string chord] && ParseKey(chord) is { } key)
                parsed.Add(new HeadlessStep(HeadlessStepKind.Key, 0, 0, 0, Key: key.Key, Modifiers: key.Modifiers, Character: key.Character));
            else
                return false;
        }
        steps = [.. parsed];
        return true;
    }

    private static (float X, float Y)? ParsePoint(string text)
        => text.Split(',') is [string xs, string ys]
           && float.TryParse(xs, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float x) && float.IsFinite(x)
           && float.TryParse(ys, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float y) && float.IsFinite(y) ? (x, y) : null;

    private static int? ParseButton(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int button) && button <= 4 ? button : null;

    private static (UiKey Key, UiModifiers Modifiers, int Character)? ParseKey(string chord)
    {
        // A trailing '+' is the plus key: "Control++".
        string[] parts = chord.EndsWith("++", StringComparison.Ordinal) ? [.. chord[..^2].Split('+'), "+"] : chord.Split('+');
        var modifiers = UiModifiers.None;
        foreach (string part in parts[..^1])
        {
            if (!Enum.TryParse(part, ignoreCase: false, out UiModifiers modifier) || modifier == UiModifiers.None || !Enum.IsDefined(modifier))
                return null;
            modifiers |= modifier;
        }
        string last = parts[^1];
        if (last.Length > 0 && char.ConvertToUtf32(last, 0) is int character && last.Length == char.ConvertFromUtf32(character).Length && character > ' ')
        {
            bool shift = (modifiers & UiModifiers.Shift) != 0;
            string typed = shift ? last.ToUpperInvariant() : last;
            return (UiKey.Other, modifiers, char.ConvertToUtf32(typed, 0));
        }
        return Enum.TryParse(last, ignoreCase: false, out UiKey key) && key != UiKey.Other && Enum.IsDefined(key) && !int.TryParse(last, out _)
            ? (key, modifiers, 0) : null;
    }
}
