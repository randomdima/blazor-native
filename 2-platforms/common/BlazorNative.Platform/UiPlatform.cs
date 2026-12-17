using System.Runtime.InteropServices;
using BlazorNative.Css;
using BlazorNative.Images;
using BlazorNative.Paint;
using BlazorNative.Vulkan;

namespace BlazorNative.Platform;

/// <summary>The pointer images a page can ask for: CSS <c>cursor</c>'s keywords the engine knows (CSS UI 4 §5.1), <c>auto</c> resolved.</summary>
public enum UiCursor
{
    Default,
    None,
    Pointer,
    Text,
    Move,
    NotAllowed,
    Grab,
    Grabbing,
    Wait,
    Progress,
    Crosshair,
    Help,
    EwResize,
    NsResize,
    NeswResize,
    NwseResize,
}

public static class UiCursors
{
    /// <summary>The cursor for a resolved <c>cursor</c> keyword (<see cref="Interaction.Cursor"/>); the default one for any other.</summary>
    public static UiCursor FromCss(int keyword) => keyword switch
    {
        CssKeywords.None => UiCursor.None,
        CssKeywords.Pointer => UiCursor.Pointer,
        CssKeywords.Text => UiCursor.Text,
        CssKeywords.Move => UiCursor.Move,
        CssKeywords.NotAllowed => UiCursor.NotAllowed,
        CssKeywords.Grab => UiCursor.Grab,
        CssKeywords.Grabbing => UiCursor.Grabbing,
        CssKeywords.Wait => UiCursor.Wait,
        CssKeywords.Progress => UiCursor.Progress,
        CssKeywords.Crosshair => UiCursor.Crosshair,
        CssKeywords.Help => UiCursor.Help,
        CssKeywords.EwResize => UiCursor.EwResize,
        CssKeywords.NsResize => UiCursor.NsResize,
        CssKeywords.NeswResize => UiCursor.NeswResize,
        CssKeywords.NwseResize => UiCursor.NwseResize,
        _ => UiCursor.Default,
    };
}

/// <summary>A window's state, as the system last configured it.</summary>
[Flags]
public enum UiWindowState
{
    None = 0,
    Maximized = 1,
    Fullscreen = 2,
    /// <summary>Snapped to a side of the screen: drawn without a shadow or rounded corners, as maximised.</summary>
    Tiled = 4,
    /// <summary>The window has the keyboard focus: its title bar is drawn as the focused one.</summary>
    Active = 8,
    /// <summary>
    /// The system shows none of the window and said so (xdg-shell's <c>suspended</c>: minimised, on another workspace): the
    /// host draws nothing until it is shown again (Performance-Plan.md P14).
    /// </summary>
    Suspended = 16,
}

/// <summary>The edges a resize drags, as flags; a corner is two (xdg-shell's resize_edge values are the same).</summary>
[Flags]
public enum UiEdges
{
    None = 0,
    Top = 1,
    Bottom = 2,
    Left = 4,
    Right = 8,
}

/// <summary>
/// Input as a platform delivers it during <see cref="UiPlatform.Wait"/>, on the UI thread, in the window's device px (the
/// screen's on os.net; <see cref="UiPlatform.DeviceScale"/>). Buttons are numbered as the DOM numbers them: 0 primary, 1
/// middle, 2 secondary, 3 back, 4 forward.
/// </summary>
public interface IUiInputSink
{
    /// <summary>When the input delivered next happened (else was taken), in <see cref="System.Diagnostics.Stopwatch"/> ticks: its latency's start.</summary>
    void Taken(long timestamp);

    void PointerMove(int x, int y);

    /// <summary>A button went down or up; <paramref name="click"/> false for a release that is no click (a dragged touch).</summary>
    void PointerButton(int button, bool down, int x, int y, bool click = true);

    /// <summary>The pointer events that follow come from a finger (<paramref name="touch"/>) or from a mouse.</summary>
    void PointerTouch(bool touch);

    /// <summary>Whether a touch at (x, y) moving that way may pan the content (CSS touch-action); else it drags as a pointer.</summary>
    bool TouchPans(int x, int y, bool horizontally);

    /// <summary>The pointer left the window.</summary>
    void PointerLeave();

    /// <summary>The system took the pointer (a touch became a scroll): what it pressed is released without a click.</summary>
    void PointerCancel();

    /// <summary>Wheel notches; positive is down and right.</summary>
    void Wheel(int notchesX, int notchesY, int x, int y);

    /// <summary>A finger dragged the content by pixels; positive scrolls down and right (the finger moved up and left).</summary>
    void Pan(int pixelsX, int pixelsY, int x, int y);

    /// <summary>A key went down (or repeats) or up; <paramref name="text"/> is the UTF-32 character it types without Control's mapping, 0 for none.</summary>
    /// <remarks>
    /// Every key the system gives the app is delivered, down and up: one that has no name and types nothing (Shift, F1) as
    /// <see cref="UiKey.Other"/> with text 0. Keys the system keeps (Android's Back and volume) are not delivered.
    /// </remarks>
    void Key(UiKey key, UiModifiers modifiers, int text, bool down);
}

/// <summary>
/// The platform an app's UI is shown on (Cross-Platform-Plan.md §4): the surface it presents to, the window's size, a
/// timed wait that delivers input, the cursor and the stop request. One per process, used on the UI thread only. The UI
/// host chooses it at startup, by name: os.net, else Windows, else Android, else a Wayland session, else an X server.
/// Each lives in an assembly of its own, so an image carries only its own; os.net's (BlazorNative.Platform.OsNet) ships
/// with os.net, the only one that knows os.net.
/// </summary>
/// <remarks>Sizes, points and rectangles crossing the seam are device px; only <see cref="Open"/>'s size is CSS px.</remarks>
public abstract class UiPlatform : IDisposable
{
    /// <summary>The AppContext data os.net sets for every app (its kernel's AppContext): present only there.</summary>
    public const string OsNetSystemData = "OsNet.System";

    /// <summary>Whether this process runs on os.net (<see cref="OsNetSystemData"/>).</summary>
    public static bool OnOsNet => AppContext.GetData(OsNetSystemData) != null;

    private readonly CancellationTokenSource _stop = new CancellationTokenSource();
    private PosixSignalRegistration[] _signals = [];

    public abstract string Name { get; }

    public abstract UiSurface Surface { get; }

    /// <summary>The window's size in device px; ignored for a surface sized by itself (<see cref="UiSurface.SizedBySurface"/>).</summary>
    public virtual (int Width, int Height) Size => (0, 0);

    /// <summary>
    /// The device pixel ratio: device px per CSS px, which are the system's logical px (HiDPI-Plan.md §4). <see cref="Size"/>,
    /// input and what the window frame sends are in device px, and the platform converts its own protocol's units. 1 on a
    /// platform not taught a ratio, whose pixels are then both. It may change while the window is open (another output).
    /// </summary>
    /// <remarks>
    /// On a <see cref="Display"/> (a surface sized by itself) it is by default <see cref="RatioVariable"/>'s, else the one
    /// the display's physical size suggests (<see cref="UiDisplay.Ratio"/>); a platform whose system has a setting of its
    /// own overrides it. A display's px are device px, so nothing at the seam converts there.
    /// </remarks>
    public virtual float DeviceScale => _displayScale;

    private UiDisplay _display;
    private float _displayScale = 1;

    /// <summary>
    /// The display a surface sized by itself shows on (VK_KHR_display: what it reports, the mode chosen); null for a window.
    /// The host sets it when the screen is open, before the first frame.
    /// </summary>
    public UiDisplay Display
    {
        get => _display;
        internal set
        {
            _display = value;
            _displayScale = DisplayScale(value, ForcedRatio);      // read once: the variable's read allocates
        }
    }

    /// <summary>The ratio on <paramref name="display"/>: <paramref name="forced"/> if any, else the display's own; 1 without a display.</summary>
    internal static float DisplayScale(UiDisplay display, float? forced) => display == null ? 1 : forced ?? display.Ratio;

    /// <summary>The variable that forces the device pixel ratio (<see cref="ForcedRatio"/>).</summary>
    public const string RatioVariable = "BLAZOR_NATIVE_RATIO";

    /// <summary>
    /// The ratio <see cref="RatioVariable"/> forces, in place of the system's, on a platform that knows one (HiDPI-Plan.md §7);
    /// null when it is unset or not a number in (0, 8].
    /// </summary>
    public static float? ForcedRatio
        => float.TryParse(Environment.GetEnvironmentVariable(RatioVariable), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ratio)
           && ratio > 0 && ratio <= 8 ? ratio : null;

    /// <summary>
    /// What pages' user-preference media features see by default (Mirror-Plan.md N3): the system's colour scheme, motion
    /// and contrast settings. The host reads it before each frame, so a platform that follows a setting live returns its
    /// new value; it must not allocate. By default the variables' (<see cref="ForcedPreferences"/>, read once), else
    /// light, no motion preference, no contrast preference.
    /// </summary>
    /// <remarks>No platform reads the system's own setting yet (Tech-Debt W34).</remarks>
    public virtual MediaPreferences Preferences => _preferences ??= ForcedPreferences(Environment.GetEnvironmentVariable);

    private MediaPreferences? _preferences;

    /// <summary>The variables that force the preferences (<see cref="ForcedPreferences"/>).</summary>
    public const string ColorSchemeVariable = "BLAZOR_NATIVE_COLOR_SCHEME", ReducedMotionVariable = "BLAZOR_NATIVE_REDUCED_MOTION", ContrastVariable = "BLAZOR_NATIVE_CONTRAST";

    /// <summary>
    /// The preferences the variables force, each as its media feature's keyword: <see cref="ColorSchemeVariable"/>
    /// <c>light</c> or <c>dark</c>, <see cref="ReducedMotionVariable"/> <c>reduce</c> or <c>no-preference</c>,
    /// <see cref="ContrastVariable"/> <c>more</c>, <c>less</c>, <c>custom</c> or <c>no-preference</c>; one unset or another
    /// word leaves its default.
    /// </summary>
    public static MediaPreferences ForcedPreferences(Func<string, string> variable)
    {
        static bool Is(string value, string keyword) => string.Equals(value?.Trim(), keyword, StringComparison.OrdinalIgnoreCase);
        string contrast = variable(ContrastVariable);
        return new MediaPreferences(
            Is(variable(ColorSchemeVariable), "dark") ? PreferredColorScheme.Dark : PreferredColorScheme.Light,
            Is(variable(ReducedMotionVariable), "reduce"),
            Is(contrast, "more") ? PreferredContrast.More : Is(contrast, "less") ? PreferredContrast.Less
            : Is(contrast, "custom") ? PreferredContrast.Custom : PreferredContrast.NoPreference);
    }

    /// <summary>Whether to present without waiting for the display (MAILBOX), so a hidden window never blocks the UI thread.</summary>
    public virtual bool PrefersMailbox => false;

    /// <summary>
    /// Whether the platform paces frames by the display's own signal (<see cref="FrameWaitMilliseconds"/>,
    /// <see cref="Presenting"/>, <see cref="Presented"/>: Wayland's frame callbacks). Else the host draws each frame once the
    /// one before it is shown, where the device can (VK_KHR_present_wait, Tech-Debt S64), or leaves it to the swapchain.
    /// </summary>
    public virtual bool PacesFrames => false;

    /// <summary>
    /// Milliseconds until the display can take another frame: the host draws none before, though it takes input. 0 when it
    /// can now, and always on a platform the present mode paces (the default).
    /// </summary>
    public virtual int FrameWaitMilliseconds => 0;

    /// <summary>
    /// The host is about to present a frame: a platform that paces by the display asks it here for its signal (Wayland's
    /// frame callback, which must be on the surface before the present commits it).
    /// </summary>
    public virtual void Presenting()
    {
    }

    /// <summary>
    /// The host is about to present a buffer of <paramref name="width"/> by <paramref name="height"/> device px, whatever the
    /// pacing, before <see cref="Presenting"/>: a platform whose surface's scale is state committed with the buffer (Wayland's
    /// viewport) sends it here, so it lands in the commit of the buffer it describes.
    /// </summary>
    public virtual void PresentingBuffer(int width, int height)
    {
    }

    /// <summary>The present after <see cref="Presenting"/> returned; <paramref name="shown"/> false when it showed nothing (the swapchain was made anew).</summary>
    public virtual void Presented(bool shown)
    {
    }

    /// <summary>The app is asked to stop: its window was closed, or it was signalled.</summary>
    public virtual CancellationToken Stopping => _stop.Token;

    /// <summary>
    /// Waits up to <paramref name="milliseconds"/> for input or window events, delivering what came to
    /// <paramref name="input"/>; false when there is nothing to wait on (the host waits for the stop request instead).
    /// </summary>
    public abstract bool Wait(int milliseconds, IUiInputSink input);

    /// <summary>The pointer's image from now on.</summary>
    public virtual void SetCursor(UiCursor cursor)
    {
    }

    /// <summary>
    /// The pointer's image from now on: a shape the host set (<see cref="CursorImages"/>, Mirror-Plan.md N9), never
    /// <see cref="CursorImage.Hidden"/>; <paramref name="fallback"/> is the keyword the page names after it.
    /// </summary>
    /// <remarks>
    /// The default shows <paramref name="fallback"/>, for a platform that shows only keyword cursors. One that shows images
    /// scales this one from its <see cref="CursorImage.Scale"/> to <see cref="DeviceScale"/>, as it scales its keyword
    /// cursors, and shows it again when the ratio changes.
    /// </remarks>
    public virtual void SetCursor(CursorImage image, UiCursor fallback) => SetCursor(fallback);

    /// <summary>
    /// Whether a text control has the focus: a platform with an on-screen keyboard shows it while one has, and again on
    /// <paramref name="reshow"/> (the control was tapped after the person put the keyboard away).
    /// </summary>
    public virtual void SetTextInput(bool active, bool reshow = false)
    {
    }

    /// <summary>
    /// Opens the platform's window for <paramref name="app"/> at about <paramref name="width"/> by <paramref name="height"/>
    /// CSS px (the system's logical px, before <see cref="DeviceScale"/>); the reason it cannot, else null.
    /// </summary>
    public abstract string Open(string app, int width, int height);

    /// <summary>How to fix the reason <see cref="Open"/> gave, asked before the platform is disposed; null when the platform names none.</summary>
    public virtual string OpenFix(string reason) => null;

    /// <summary>
    /// Where the device keeps its pipeline cache between runs (Performance-Plan.md P27), known once <see cref="Open"/> named
    /// the app; null (the default) for nowhere: the pipelines are compiled at every launch.
    /// </summary>
    public virtual IUiPipelineStore PipelineStore => null;

    /// <summary>What the platform needs from the machine before <see cref="Open"/> (its libraries, a session), as found now.</summary>
    public virtual IReadOnlyList<UiRequirement> Check() => [];

    /// <summary>
    /// The system's clipboard, shared with other apps, once <see cref="Open"/> succeeded; null where the platform reaches none,
    /// and copy and paste then stay in the process (<see cref="ProcessClipboard"/>). The host makes it
    /// <see cref="Interaction.Clipboard"/> (<see cref="UseClipboard"/>).
    /// </summary>
    public virtual UiClipboard Clipboard => null;

    /// <summary>Makes <see cref="Clipboard"/> the one copy and paste go through, until this platform is disposed; none leaves the process's.</summary>
    public void UseClipboard()
    {
        if (Clipboard is { } clipboard)
            Interaction.Clipboard = _usedClipboard = clipboard;
    }

    private UiClipboard _usedClipboard;

    /// <summary>The window's title.</summary>
    public string Title { get; protected set; } = "";

    /// <summary>Gives the window a new title; the frame the app draws (<see cref="DrawsNoFrame"/>) shows it at its next update.</summary>
    public virtual void SetTitle(string title) => Title = title ?? "";

    /// <summary>
    /// The system draws no frame around the window (GNOME's Wayland): the app draws its title bar and borders, and moves,
    /// resizes and minimises the window through the calls below. Its <see cref="Size"/> is then the frame's outside, and
    /// the surface may be larger by a shadow (<see cref="SetWindowGeometry"/>).
    /// </summary>
    public virtual bool DrawsNoFrame => false;

    public virtual UiWindowState State => UiWindowState.Active;

    /// <summary>
    /// The window is <see cref="UiWindowState.Suspended"/>: the host takes input and runs the page's queued work, but samples
    /// no animation and draws no frame, so a hidden window costs no frames, not even <see cref="FramePacer"/>'s fallback ones.
    /// </summary>
    public bool Suspended => (State & UiWindowState.Suspended) != 0;

    /// <summary>
    /// The window's rectangle in its surface, from the next frame presented on: what lies outside it is shadow, which the
    /// system does not snap. Only <paramref name="grab"/> pixels of the shadow around the window take the pointer (to resize
    /// it); beyond them it reaches the windows behind.
    /// </summary>
    public virtual void SetWindowGeometry(int x, int y, int width, int height, int grab)
    {
    }

    /// <summary>
    /// The surface's opaque part, from the next frame presented on: a rectangle whose every pixel the app draws opaque; null
    /// for none. A compositor hides and stops painting what lies wholly under it (Performance-Plan.md P16).
    /// </summary>
    /// <remarks>A claimed pixel that is not opaque may show whatever the compositor left unpainted behind it; one left out costs only occlusion.</remarks>
    public virtual void SetOpaqueRegion(PixelRect? rect)
    {
    }

    /// <summary>The smallest size the window may be resized to.</summary>
    public virtual void SetMinimumSize(int width, int height)
    {
    }

    /// <summary>The system moves the window with the pointer, from the press being delivered.</summary>
    public virtual void BeginMove()
    {
    }

    /// <summary>The system resizes the window by <paramref name="edges"/> with the pointer, from the press being delivered.</summary>
    public virtual void BeginResize(UiEdges edges)
    {
    }

    public virtual void Minimize()
    {
    }

    public virtual void SetMaximized(bool maximized)
    {
    }

    /// <summary>The system's menu for the window, at a point in the surface.</summary>
    public virtual void ShowWindowMenu(int x, int y)
    {
    }

    /// <summary>The app is asked to stop, as by the window's close.</summary>
    public void Close() => RequestStop();

    protected void RequestStop()
    {
        _stop.Cancel();
        WakeWait();
    }

    private readonly ManualResetEventSlim _woken = new ManualResetEventSlim();
    private WaitHandle[] _idleHandles;
    private CancellationToken _idleStopping;

    /// <summary>
    /// Ends the host's wait at once, or its next one, from any thread: work was queued for the UI thread (a component's
    /// continuation, a view's batch, Mirror-Plan.md N6). Ends a <see cref="Wait"/> in progress (<see cref="WakeWait"/>), and the
    /// host's <see cref="Idle"/> on a platform with nothing to wait on.
    /// </summary>
    public void Wake()
    {
        _woken.Set();
        WakeWait();
    }

    /// <summary>
    /// What the host waits on when <see cref="Wait"/> has nothing to wait on (no input comes: the headless platform): up to
    /// <paramref name="milliseconds"/>, until <paramref name="stopping"/> or <see cref="Wake"/>.
    /// </summary>
    public void Idle(int milliseconds, CancellationToken stopping)
    {
        if (_idleHandles == null || stopping != _idleStopping)
            (_idleHandles, _idleStopping) = ([stopping.WaitHandle, _woken.WaitHandle], stopping);
        WaitHandle.WaitAny(_idleHandles, milliseconds);
        _woken.Reset();                                         // what woke it was queued before: the pass that follows finds it
    }

    /// <summary>
    /// Ends a <see cref="Wait"/> in progress at once; called from any thread (a signal's). Without it a stop is seen at the
    /// wait's timeout.
    /// </summary>
    protected virtual void WakeWait()
    {
    }

    /// <summary>SIGINT and SIGTERM (on Windows, Ctrl+C and the console's close) stop the app as the window's close does.</summary>
    protected void StopOnSignals()
    {
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            RequestStop();
        }
        _signals = [PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop), PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop)];
    }

    public virtual void Dispose()
    {
        if (_usedClipboard != null && Interaction.Clipboard == _usedClipboard)
            Interaction.Clipboard = null;                       // the process's again: the system's goes with the connection
        _usedClipboard = null;
        foreach (PosixSignalRegistration signal in _signals)
            signal.Dispose();
        _stop.Dispose();                                        // not _woken: Wake may still come from another thread
    }
}
