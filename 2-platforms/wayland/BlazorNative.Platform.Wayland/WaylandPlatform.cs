using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BlazorNative.Paint;
using BlazorNative.Vulkan;

namespace BlazorNative.Platform.Wayland;

/// <summary>
/// A Wayland window (Cross-Platform-Plan.md X1): an xdg-shell toplevel whose <c>wl_surface</c> Vulkan presents to, sized by
/// the compositor's configures; the first seat's pointer and keyboard (keymaps through xkbcommon, repeat done here from
/// <c>repeat_info</c>); cursor shapes where cursor-shape-v1 is offered; server-side decorations where xdg-decoration is,
/// else <see cref="DrawsNoFrame"/> and the app draws them, moving and resizing through xdg_toplevel. Presented with
/// MAILBOX and paced by frame callbacks (<see cref="FrameWaitMilliseconds"/>); nothing is drawn while the compositor says
/// the window is suspended (<see cref="UiWindowState.Suspended"/>).
/// At the output's scale (HiDPI-Plan.md H3): wp_fractional_scale_v1's preferred scale with a wp_viewport whose destination
/// is the logical size, else an integer one (<c>wl_surface.preferred_buffer_scale</c>, else the outputs entered), and the
/// buffer that many device px. The protocol's logical px are converted here; the host sees device px only.
/// The seat's selection is the clipboard (<see cref="WaylandClipboard"/>), a paste's pipe polled with the display.
/// Every event is dispatched on the UI thread, inside <see cref="Wait"/> (or <see cref="Open"/>'s round trips); listeners
/// reach the one platform of the process through a static.
/// </summary>
public sealed unsafe class WaylandPlatform : UiPlatform
{
    private static WaylandPlatform s_current;

    /// <summary>
    /// Globals (by interface name) and events to act as if the compositor did not offer, comma-separated, for running the
    /// fallbacks on a compositor that has the better ones: <c>wp_fractional_scale_manager_v1</c>, <c>wp_viewporter</c>,
    /// <c>wl_surface.preferred_buffer_scale</c>.
    /// </summary>
    public const string IgnoreVariable = "BLAZOR_NATIVE_WAYLAND_IGNORE";

    private void* _display, _registry, _compositor, _wmBase, _seat, _shapeManager, _decorationManager, _viewporter, _fractionalManager, _dataManager;
    private void* _surface, _xdgSurface, _toplevel, _decoration, _pointer, _keyboard, _shapeDevice, _viewport, _fractional;
    private int _fd;
    /// <summary>An eventfd polled with the display's, which <see cref="WakeWait"/> makes readable; -1 when there is none.</summary>
    private int _wakeFd = -1;
    private UiSurface _uiSurface;
    /// <summary>The window's geometry in logical px: what the compositor configured, or chose at opening; the next configure's; the largest it would show.</summary>
    private (int Width, int Height) _logical, _pending, _bounds;
    private bool _configured, _lost, _serverFrame;
    private UiWindowState _state = UiWindowState.Active, _pendingState;
    // What was last sent, in logical px.
    private (int X, int Y, int Width, int Height, int Grab) _geometry;
    private (int Width, int Height) _minimum;
    private PixelRect? _opaque;
    private uint _pressSerial;
    /// <summary>The serial of the last key, button or keyboard focus: a copy names it to take the selection.</summary>
    private uint _inputSerial;
    private WaylandClipboard _clipboard;
    private IUiInputSink _sink;

    private readonly HashSet<string> _ignored = new HashSet<string>(
        (Environment.GetEnvironmentVariable(IgnoreVariable) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    /// <summary>The scale in 120ths (<see cref="SurfaceScale"/>), from what is known; its sources, 0 for unknown; the integer scale last sent without a viewport.</summary>
    private int _scale = SurfaceScale.One, _forcedScale, _fractionalScale, _preferredBufferScale, _bufferScale = 1;
    /// <summary>
    /// The scale of the last buffer presented, 0 before the first: input is converted at it, as the page it reaches was laid
    /// out for it, and the pointer is delivered again when it changes.
    /// </summary>
    private int _presentedScale;
    private bool _redeliverPointer;
    private ViewportDestination _destination;
    private readonly Dictionary<uint, nint> _outputs = new Dictionary<uint, nint>();       // by global name
    private readonly Dictionary<nint, int> _outputScales = new Dictionary<nint, int>();
    private readonly List<nint> _entered = new List<nint>();

    private static WlInterface* s_callbackInterface;
    private readonly FramePacer _pacer = new FramePacer();
    private void* _frameCallback;

    /// <summary>The pointer's position in logical <c>wl_fixed</c> (1/256 px), converted to device px when delivered.</summary>
    private int _pointerX, _pointerY;
    private bool _inside;
    private uint _enterSerial;
    private UiCursor _cursor;
    private int _discreteX, _discreteY;
    private bool _hasDiscrete;
    private double _axisX, _axisY;
    private uint _axisTime;

    private XkbKeyboard _xkb;
    private readonly HashSet<uint> _held = new HashSet<uint>();        // keys down, released to the page when the keyboard leaves
    private readonly KeyRepeat _repeat = new KeyRepeat();

    public override string Name => "Wayland";

    private PipelineCacheFolder _pipelines;

    /// <summary>The user's cache folder for the app (<see cref="PipelineCacheFolder.ForUser"/>), from <see cref="Open"/> on.</summary>
    public override IUiPipelineStore PipelineStore => _pipelines;

    public override UiSurface Surface => _uiSurface;

    /// <summary>The seat's selection (<see cref="WaylandClipboard"/>) where the compositor offers <c>wl_data_device_manager</c>.</summary>
    public override UiClipboard Clipboard => _clipboard;

    public override (int Width, int Height) Size => (SurfaceScale.Device(_logical.Width, _scale), SurfaceScale.Device(_logical.Height, _scale));

    /// <summary>The compositor's preferred scale for the surface, or <see cref="UiPlatform.ForcedRatio"/>; whole without a viewport.</summary>
    public override float DeviceScale => _scale / (float)SurfaceScale.One;

    /// <remarks>
    /// The viewport's destination (else the buffer scale) is double-buffered surface state: sent here, on the thread that
    /// presents, it is in the commit Mesa makes inside vkQueuePresentKHR with this buffer (Engineering-Notes.md, Platforms).
    /// At scale 1 nothing is sent, as before there was a viewport.
    /// </remarks>
    public override void PresentingBuffer(int width, int height)
    {
        if (_surface == null || width <= 0 || height <= 0)
            return;
        if (_viewport != null)
        {
            if (_destination.Next((width, height), _logical, _scale, out (int Width, int Height) destination))
                Wl.Request(_viewport, 2, null, [destination.Width, destination.Height]);     // set_destination
        }
        else if (_scale / SurfaceScale.One != _bufferScale)
        {
            _bufferScale = _scale / SurfaceScale.One;
            Wl.Request(_surface, 8, null, [_bufferScale]);                                  // set_buffer_scale
        }
        if (_scale != _presentedScale)
        {
            _redeliverPointer = _presentedScale != 0;
            _presentedScale = _scale;
        }
    }

    /// <summary>
    /// Mesa's FIFO waits for the compositor's frame callbacks where the compositor has no fifo-v1, and a hidden window gets
    /// none: MAILBOX never blocks. Frames are paced by frame callbacks of the platform's own instead (<see cref="Presenting"/>).
    /// </summary>
    public override bool PrefersMailbox => true;

    public override bool PacesFrames => true;

    /// <summary>Until the frame callback asked for with the last frame comes, or <see cref="FramePacer.FallbackMilliseconds"/> pass without it.</summary>
    public override int FrameWaitMilliseconds => _pacer.Wait(Environment.TickCount64);

    /// <remarks>
    /// Mesa's WSI attaches and commits the surface inside vkQueuePresentKHR, through its own wrapper of this
    /// <c>wl_surface</c>; a <c>frame</c> request sent here, on the same thread just before, is in that commit's state
    /// (Engineering-Notes.md, Platforms).
    /// </remarks>
    public override void Presenting()
    {
        if (_surface == null || !_pacer.Presenting(Environment.TickCount64))
            return;
        _frameCallback = Wl.Request(_surface, 3, s_callbackInterface, [0]);     // frame
        Listen(_frameCallback, s_frameListener);
    }

    public override void Presented(bool shown)
    {
        if (!shown)
            _pacer.NotShown();
    }

    private int InputScale => _presentedScale != 0 ? _presentedScale : _scale;

    private (int X, int Y) PointerDevice => (SurfaceScale.DevicePoint(_pointerX, InputScale), SurfaceScale.DevicePoint(_pointerY, InputScale));

    /// <summary>A device length the host gave, in logical px; the window's own size is its configured one, whatever the scale.</summary>
    private int Logical(int device, int deviceWindow, int logicalWindow) => device == deviceWindow ? logicalWindow : SurfaceScale.Logical(device, _scale);

    private int Logical(int device) => SurfaceScale.Logical(device, _scale);

    /// <summary>The scale from what is known: forced, else the fractional one, else the integer one, else the outputs entered.</summary>
    private void UpdateScale()
    {
        int outputs = 1;
        foreach (nint output in _entered)
            outputs = Math.Max(outputs, _outputScales.GetValueOrDefault(output, 1));
        int scale = _forcedScale > 0 ? _forcedScale : _fractionalScale > 0 ? _fractionalScale
            : SurfaceScale.One * (_preferredBufferScale > 0 ? _preferredBufferScale : outputs);
        if (_viewport == null)
            scale = Math.Max(1, (scale + SurfaceScale.One - 1) / SurfaceScale.One) * SurfaceScale.One;     // set_buffer_scale takes whole ones
        _scale = scale;
    }

    public override bool DrawsNoFrame => !_serverFrame;

    public override UiWindowState State => _state;

    public override IReadOnlyList<UiRequirement> Check()
    {
        LinuxPackages.Family family = LinuxPackages.Current;
        string display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "";
        string socket = Path.IsPathRooted(display) ? display : Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "/run/user", display);
        return
        [
            File.Exists(socket) ? UiRequirement.Met("a Wayland session", display)
                : new UiRequirement("a Wayland session", UiRequirementState.Missing, $"WAYLAND_DISPLAY is {display}, but {socket} is not there",
                    family == LinuxPackages.Family.Flatpak ? LinuxPackages.FlatpakSocket("wayland") : "run the app from a terminal of the desktop session"),
            LinuxPackages.Library("libwayland-client", "libwayland-client.so.0", "wayland-client", null, family),
            XkbCommon.Requirement("it reads the keyboard layout", family),
        ];
    }

    public override string OpenFix(string reason)
        => _display != null ? "run the app in a desktop session whose compositor shows windows (xdg-shell: GNOME, KDE Plasma, Sway and most others)"
            : LinuxPackages.Current == LinuxPackages.Family.Flatpak ? LinuxPackages.FlatpakSocket("wayland")
            : "run the app from a terminal of the desktop session, whose WAYLAND_DISPLAY names its compositor's socket";

    public override string Open(string app, int width, int height)
    {
        _display = Wl.DisplayConnect(null);
        if (_display == null)
            return $"no display: cannot connect to the Wayland display {Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")}";
        s_current = this;
        s_callbackInterface = Wl.Core("wl_callback");
        _fd = Wl.DisplayGetFd(_display);
        _wakeFd = Libc.EventFd(0, Libc.EfdCloexec | Libc.EfdNonblock);
        _logical = (width, height);
        _forcedScale = ForcedRatio is { } forced ? SurfaceScale.Of(forced) : 0;
        _registry = Wl.Request(_display, 1, Wl.Core("wl_registry"), [0]);
        Listen(_registry, s_registryListener);
        Wl.DisplayRoundtrip(_display);
        if (_compositor == null || _wmBase == null)
            return "no display: the Wayland compositor offers no wl_compositor or xdg_wm_base";
        Listen(_wmBase, s_wmBaseListener);
        if (_dataManager != null && _seat != null)
            _clipboard = new WaylandClipboard(_display, _dataManager, _seat, () => _inputSerial);
        _surface = Wl.Request(_compositor, 0, Wl.Core("wl_surface"), [0]);
        Listen(_surface, s_surfaceListener);
        if (_viewporter != null)
        {
            _viewport = Wl.Request(_viewporter, 1, Protocols.Viewport, [0, (long)_surface]);
            if (_fractionalManager != null)
            {
                _fractional = Wl.Request(_fractionalManager, 1, Protocols.FractionalScale, [0, (long)_surface]);
                Listen(_fractional, s_fractionalListener);
            }
        }
        UpdateScale();
        _xdgSurface = Wl.Request(_wmBase, 2, Protocols.XdgSurface, [0, (long)_surface]);
        Listen(_xdgSurface, s_xdgSurfaceListener);
        _toplevel = Wl.Request(_xdgSurface, 1, Protocols.XdgToplevel, [0]);
        Listen(_toplevel, s_toplevelListener);
        Title = app;
        _pipelines = PipelineCacheFolder.ForUser(app);
        RequestString(_toplevel, 2, app);                   // set_title
        RequestString(_toplevel, 3, app);                   // set_app_id
        if (_decorationManager != null)
        {
            _decoration = Wl.Request(_decorationManager, 1, Protocols.ToplevelDecoration, [0, (long)_toplevel]);
            Listen(_decoration, s_decorationListener);
            Wl.Request(_decoration, 1, null, [2]);          // set_mode(server_side)
            _serverFrame = true;                            // until its configure says otherwise
        }
        Wl.Request(_surface, 6, null, []);                  // commit, without a buffer: asks for the first configure
        for (int i = 0; i < 8 && !_configured && Wl.DisplayGetError(_display) == 0; i++)
            Wl.DisplayRoundtrip(_display);
        if (!_configured)
            return "no display: the Wayland compositor did not configure the window";
        _uiSurface = UiSurface.Wayland((nint)_display, (nint)_surface);
        StopOnSignals();
        return null;
    }

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        _sink = input;
        if (_redeliverPointer && _inside)
        {
            // The page is laid out at a new ratio and still: what is under the pointer is found at its position converted anew.
            (int x, int y) = PointerDevice;
            input.Taken(Stopwatch.GetTimestamp());
            input.PointerMove(x, y);
        }
        _redeliverPointer = false;
        int timeout = _repeat.Wait(milliseconds, Environment.TickCount64);
        int clipboardFd = _clipboard?.PendingFd ?? -1;
        if (_clipboard != null)
            timeout = _clipboard.Wait(timeout, Environment.TickCount64);
        bool dispatched = false;
        while (Wl.DisplayPrepareRead(_display) != 0)
            dispatched |= Wl.DisplayDispatchPending(_display) > 0;
        Wl.DisplayFlush(_display);
        Libc.PollFd* polls = stackalloc Libc.PollFd[3];
        polls[0] = new Libc.PollFd { Fd = _fd, Events = Libc.PollIn };
        polls[1] = new Libc.PollFd { Fd = _wakeFd, Events = Libc.PollIn };       // poll ignores a negative fd
        polls[2] = new Libc.PollFd { Fd = clipboardFd, Events = Libc.PollIn };
        Libc.Poll(polls, 3, dispatched ? 0 : timeout);
        if ((polls[0].Revents & Libc.PollIn) != 0)
            Wl.DisplayReadEvents(_display);
        else
            Wl.DisplayCancelRead(_display);
        if ((polls[1].Revents & Libc.PollIn) != 0)
        {
            ulong count;
            Libc.Read(_wakeFd, &count, sizeof(ulong));
        }
        Wl.DisplayDispatchPending(_display);
        if (clipboardFd >= 0)
            _clipboard.Poll(polls[2].Revents, Environment.TickCount64);       // a paste completes here, on the UI thread
        Repeat();
        if (!_lost && Wl.DisplayGetError(_display) != 0)
        {
            _lost = true;
            Console.WriteLine($"wayland: the connection to the compositor failed (error {Wl.DisplayGetError(_display)}): stopping");
            RequestStop();
        }
        _sink = null;
        return true;
    }

    public override void SetTitle(string title)
    {
        base.SetTitle(title);
        if (_toplevel != null)
            RequestString(_toplevel, 2, Title);             // set_title
    }

    public override void SetWindowGeometry(int x, int y, int width, int height, int grab)
    {
        (int deviceWidth, int deviceHeight) = Size;
        (x, y, width, height, grab) = (Logical(x), Logical(y), Logical(width, deviceWidth, _logical.Width), Logical(height, deviceHeight, _logical.Height), Logical(grab));
        if (_geometry == (x, y, width, height, grab) || width <= 0 || height <= 0)
            return;
        _geometry = (x, y, width, height, grab);
        Wl.Request(_xdgSurface, 3, null, [x, y, width, height]);
        void* region = Wl.Request(_compositor, 1, Wl.Core("wl_region"), [0]);    // create_region
        Wl.Request(region, 1, null, [x - grab, y - grab, width + 2 * grab, height + 2 * grab]);    // add
        Wl.Request(_surface, 5, null, [(long)region]);                            // set_input_region
        Wl.Destroy(region, 0);
    }

    /// <remarks>
    /// Without it Mutter takes the translucent swapchain's surface as see-through everywhere: what lies under the window is
    /// painted and keeps its frame callbacks, and is never suspended (Performance-Plan.md P16). Sent, like the input region, before
    /// the present's commit, which applies it. In logical px rounded inward: a logical px claimed is wholly opaque.
    /// </remarks>
    public override void SetOpaqueRegion(PixelRect? rect)
    {
        if (rect is { } device)
        {
            int left = SurfaceScale.LogicalCeiling(device.X, _scale), top = SurfaceScale.LogicalCeiling(device.Y, _scale);
            int right = SurfaceScale.LogicalFloor(device.X + device.Width, _scale), bottom = SurfaceScale.LogicalFloor(device.Y + device.Height, _scale);
            rect = right > left && bottom > top ? new PixelRect(left, top, right - left, bottom - top) : null;
        }
        if (_surface == null || _opaque == rect)                                   // a new surface has none
            return;
        _opaque = rect;
        if (rect is not { } r)
        {
            Wl.Request(_surface, 4, null, [0]);                                    // set_opaque_region(null): none
            return;
        }
        void* region = Wl.Request(_compositor, 1, Wl.Core("wl_region"), [0]);    // create_region
        Wl.Request(region, 1, null, [r.X, r.Y, r.Width, r.Height]);              // add
        Wl.Request(_surface, 4, null, [(long)region]);                            // set_opaque_region
        Wl.Destroy(region, 0);
    }

    public override void SetMinimumSize(int width, int height)
    {
        (width, height) = (Logical(width), Logical(height));
        if (_minimum == (width, height))
            return;
        _minimum = (width, height);
        Wl.Request(_toplevel, 8, null, [width, height]);
    }

    public override void BeginMove() => Wl.Request(_toplevel, 5, null, [(long)_seat, _pressSerial]);

    public override void BeginResize(UiEdges edges) => Wl.Request(_toplevel, 6, null, [(long)_seat, _pressSerial, (long)edges]);

    public override void Minimize() => Wl.Request(_toplevel, 13, null, []);

    public override void SetMaximized(bool maximized) => Wl.Request(_toplevel, maximized ? 9u : 10u, null, []);

    public override void ShowWindowMenu(int x, int y) => Wl.Request(_toplevel, 4, null, [(long)_seat, _pressSerial, Logical(x), Logical(y)]);

    public override void SetCursor(UiCursor cursor)
    {
        _cursor = cursor;
        ApplyCursor();
    }

    private void ApplyCursor()
    {
        if (!_inside || _pointer == null)
            return;
        uint shape = WaylandKeys.ShapeOf(_cursor);
        if (shape == 0)
            Wl.Request(_pointer, 0, null, [_enterSerial, 0, 0, 0]);     // set_cursor(serial, no surface): hidden
        else if (_shapeDevice != null)
            Wl.Request(_shapeDevice, 1, null, [_enterSerial, shape]);
    }

    public override void Dispose()
    {
        if (_display != null)
        {
            if (_frameCallback != null)
                Wl.ProxyDestroy(_frameCallback);
            _frameCallback = null;
            _clipboard?.Dispose();
            _clipboard = null;
            Wl.Destroy(_fractional, 0);
            Wl.Destroy(_viewport, 0);
            foreach (nint output in _outputs.Values)
                ReleaseOutput((void*)output);
            _outputs.Clear();
            Wl.Destroy(_shapeDevice, 0);
            Wl.Destroy(_decoration, 0);
            Wl.Destroy(_toplevel, 0);
            Wl.Destroy(_xdgSurface, 0);
            Wl.Destroy(_surface, 0);
            Wl.DisplayFlush(_display);
            Wl.DisplayDisconnect(_display);
            _display = null;
        }
        _xkb?.Dispose();
        _xkb = null;
        if (s_current == this)
            s_current = null;
        base.Dispose();                                     // first: no signal wakes the wait once its fd is closed
        if (_wakeFd >= 0)
            Libc.Close(_wakeFd);
        _wakeFd = -1;
    }

    protected override void WakeWait()
    {
        ulong one = 1;
        if (_wakeFd >= 0)
            Libc.Write(_wakeFd, &one, sizeof(ulong));
    }

    private static void RequestString(void* proxy, uint opcode, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* chars = bytes)
            Wl.Request(proxy, opcode, null, [(long)chars]);
    }

    private static void Listen(void* proxy, void** listener) => Wl.ProxyAddListener(proxy, listener, null);

    private static void** Listener(params void*[] functions)
    {
        var table = (void**)NativeMemory.Alloc((nuint)(sizeof(void*) * functions.Length));
        for (int i = 0; i < functions.Length; i++)
            table[i] = functions[i];
        return table;
    }

    private static void* Bind(void* registry, uint name, WlInterface* type, uint version)
        => Wl.Request(registry, 0, type, [name, (long)type->Name, version, 0], version);

    private void Global(uint name, string type, uint version)
    {
        if (_ignored.Contains(type))
            return;
        switch (type)
        {
            case "wl_compositor":
                _compositor = Bind(_registry, name, Wl.Core("wl_compositor"), Math.Min(version, 6));    // 6: preferred_buffer_scale
                break;
            case "wl_output" when version >= 2:                                                       // 2: scale
                void* output = Bind(_registry, name, Wl.Core("wl_output"), Math.Min(version, 4));
                _outputs[name] = (nint)output;
                Listen(output, s_outputListener);
                break;
            case "wp_viewporter":
                _viewporter = Bind(_registry, name, Protocols.Viewporter, 1);
                break;
            case "wp_fractional_scale_manager_v1":
                _fractionalManager = Bind(_registry, name, Protocols.FractionalScaleManager, 1);
                break;
            case "xdg_wm_base":
                _wmBase = Bind(_registry, name, Protocols.XdgWmBase, Math.Min(version, WaylandKeys.XdgShellVersion));
                break;
            case "wl_seat" when _seat == null:
                _seat = Bind(_registry, name, Wl.Core("wl_seat"), Math.Min(version, 5));
                Listen(_seat, s_seatListener);
                break;
            case "wp_cursor_shape_manager_v1":
                _shapeManager = Bind(_registry, name, Protocols.CursorShapeManager, 1);
                break;
            case "wl_data_device_manager":
                _dataManager = Bind(_registry, name, Wl.Core("wl_data_device_manager"), Math.Min(version, 3));
                break;
            case "zxdg_decoration_manager_v1":
                _decorationManager = Bind(_registry, name, Protocols.DecorationManager, 1);
                break;
        }
    }

    private void GlobalRemoved(uint name)
    {
        if (!_outputs.Remove(name, out nint output))
            return;
        _entered.Remove(output);
        _outputScales.Remove(output);
        ReleaseOutput((void*)output);
        UpdateScale();
    }

    private static void ReleaseOutput(void* output)
    {
        if (Wl.ProxyGetVersion(output) >= 3)
            Wl.Destroy(output, 0);                                  // release
        else
            Wl.ProxyDestroy(output);
    }

    private void Capabilities(uint capabilities)
    {
        if ((capabilities & 1) != 0 && _pointer == null)
        {
            _pointer = Wl.Request(_seat, 0, Wl.Core("wl_pointer"), [0]);
            Listen(_pointer, s_pointerListener);
            if (_shapeManager != null)
                _shapeDevice = Wl.Request(_shapeManager, 1, Protocols.CursorShapeDevice, [0, (long)_pointer]);
        }
        if ((capabilities & 2) != 0 && _keyboard == null)
        {
            _keyboard = Wl.Request(_seat, 1, Wl.Core("wl_keyboard"), [0]);
            Listen(_keyboard, s_keyboardListener);
        }
    }

    private void Keymap(uint format, int fd, uint size)
    {
        try
        {
            if (format != Xkb.KeymapFormatTextV1)
                return;
            void* text = Libc.Mmap(null, size, Libc.ProtRead, Libc.MapPrivate, fd, 0);
            if (text == (void*)-1)
                return;
            XkbKeyboard keyboard = XkbKeyboard.FromText((byte*)text);
            Libc.Munmap(text, size);
            if (keyboard == null)
                return;
            _xkb?.Dispose();
            _xkb = keyboard;
        }
        finally
        {
            Libc.Close(fd);
        }
    }

    /// <summary>A key by its XKB keycode (evdev's plus 8), as the keymap's current state reads it.</summary>
    private void DeliverKey(uint keycode, bool down, long happened)
    {
        if (_sink == null)
            return;
        (UiKey key, UiModifiers modifiers, int text) = _xkb.Translate(keycode, down);
        _sink.Taken(happened);
        _sink.Key(key, modifiers, text, down);
    }

    private void Key(uint key, bool pressed, uint time)
    {
        if (_xkb == null)
            return;
        uint keycode = key + 8;
        if (pressed)
            _held.Add(keycode);
        else
            _held.Remove(keycode);
        DeliverKey(keycode, pressed, EventTime(time));
        if (pressed)
            _repeat.Pressed(keycode, _xkb.Repeats(keycode), Environment.TickCount64);
        else
            _repeat.Released(keycode);
    }

    private void Repeat()
    {
        if (_repeat.Due(Environment.TickCount64))
            DeliverKey(_repeat.Key, down: true, Stopwatch.GetTimestamp());
    }

    /// <summary>When an event with Wayland's time happened, in <see cref="Stopwatch"/> ticks (Tech-Debt W7).</summary>
    private static long EventTime(uint time) => WaylandKeys.TimestampOf(time, Stopwatch.GetTimestamp(), Stopwatch.Frequency);

    private void PointerFrame()
    {
        int notchesX, notchesY;
        if (_hasDiscrete)
            (notchesX, notchesY) = (_discreteX, _discreteY);
        else
        {
            notchesX = (int)(_axisX / WaylandKeys.AxisPerNotch);
            notchesY = (int)(_axisY / WaylandKeys.AxisPerNotch);
        }
        if (notchesX != 0 || notchesY != 0)
        {
            (int x, int y) = PointerDevice;
            _sink?.Taken(EventTime(_axisTime));
            _sink?.Wheel(notchesX, notchesY, x, y);
            // Smooth scrolling keeps what is short of a notch for the next frame; a wheel's notches are whole.
            _axisX = _hasDiscrete ? 0 : _axisX - notchesX * WaylandKeys.AxisPerNotch;
            _axisY = _hasDiscrete ? 0 : _axisY - notchesY * WaylandKeys.AxisPerNotch;
        }
        (_discreteX, _discreteY, _hasDiscrete) = (0, 0, false);
    }

    private static readonly void** s_registryListener = Listener(
        (delegate* unmanaged<void*, void*, uint, byte*, uint, void>)&OnGlobal,
        (delegate* unmanaged<void*, void*, uint, void>)&OnGlobalRemove);

    private static readonly void** s_wmBaseListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnPing);

    private static readonly void** s_xdgSurfaceListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnSurfaceConfigure);

    private static readonly void** s_toplevelListener = Listener(
        (delegate* unmanaged<void*, void*, int, int, WlArray*, void>)&OnToplevelConfigure,
        (delegate* unmanaged<void*, void*, void>)&OnClose,
        (delegate* unmanaged<void*, void*, int, int, void>)&OnConfigureBounds,
        (delegate* unmanaged<void*, void*, WlArray*, void>)&OnWmCapabilities);

    private static readonly void** s_decorationListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnDecorationConfigure);

    private static readonly void** s_seatListener = Listener(
        (delegate* unmanaged<void*, void*, uint, void>)&OnCapabilities,
        (delegate* unmanaged<void*, void*, byte*, void>)&OnSeatName);

    private static readonly void** s_pointerListener = Listener(
        (delegate* unmanaged<void*, void*, uint, void*, int, int, void>)&OnPointerEnter,
        (delegate* unmanaged<void*, void*, uint, void*, void>)&OnPointerLeave,
        (delegate* unmanaged<void*, void*, uint, int, int, void>)&OnPointerMotion,
        (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnPointerButton,
        (delegate* unmanaged<void*, void*, uint, uint, int, void>)&OnPointerAxis,
        (delegate* unmanaged<void*, void*, void>)&OnPointerFrame,
        (delegate* unmanaged<void*, void*, uint, void>)&OnPointerAxisSource,
        (delegate* unmanaged<void*, void*, uint, uint, void>)&OnPointerAxisStop,
        (delegate* unmanaged<void*, void*, uint, int, void>)&OnPointerAxisDiscrete);

    private static readonly void** s_frameListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnFrameDone);

    private static readonly void** s_surfaceListener = Listener(
        (delegate* unmanaged<void*, void*, void*, void>)&OnSurfaceEnter,
        (delegate* unmanaged<void*, void*, void*, void>)&OnSurfaceLeave,
        (delegate* unmanaged<void*, void*, int, void>)&OnPreferredBufferScale,
        (delegate* unmanaged<void*, void*, uint, void>)&OnPreferredBufferTransform);

    private static readonly void** s_outputListener = Listener(
        (delegate* unmanaged<void*, void*, int, int, int, int, int, byte*, byte*, int, void>)&OnOutputGeometry,
        (delegate* unmanaged<void*, void*, uint, int, int, int, void>)&OnOutputMode,
        (delegate* unmanaged<void*, void*, void>)&OnOutputDone,
        (delegate* unmanaged<void*, void*, int, void>)&OnOutputScale,
        (delegate* unmanaged<void*, void*, byte*, void>)&OnOutputName,
        (delegate* unmanaged<void*, void*, byte*, void>)&OnOutputDescription);

    private static readonly void** s_fractionalListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnPreferredScale);

    private static readonly void** s_keyboardListener = Listener(
        (delegate* unmanaged<void*, void*, uint, int, uint, void>)&OnKeymap,
        (delegate* unmanaged<void*, void*, uint, void*, WlArray*, void>)&OnKeyboardEnter,
        (delegate* unmanaged<void*, void*, uint, void*, void>)&OnKeyboardLeave,
        (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnKey,
        (delegate* unmanaged<void*, void*, uint, uint, uint, uint, uint, void>)&OnModifiers,
        (delegate* unmanaged<void*, void*, int, int, void>)&OnRepeatInfo);

    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, void* registry, uint name, byte* type, uint version)
        => s_current?.Global(name, Marshal.PtrToStringUTF8((nint)type), version);

    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(void* data, void* registry, uint name) => s_current?.GlobalRemoved(name);

    [UnmanagedCallersOnly]
    private static void OnSurfaceEnter(void* data, void* surface, void* output)
    {
        if (s_current is not { } platform || output == null || platform._entered.Contains((nint)output))
            return;
        platform._entered.Add((nint)output);
        platform.UpdateScale();
    }

    [UnmanagedCallersOnly]
    private static void OnSurfaceLeave(void* data, void* surface, void* output)
    {
        if (s_current is not { } platform || !platform._entered.Remove((nint)output))
            return;
        platform.UpdateScale();
    }

    [UnmanagedCallersOnly]
    private static void OnPreferredBufferScale(void* data, void* surface, int factor)
    {
        if (s_current is not { } platform || factor < 1 || platform._ignored.Contains("wl_surface.preferred_buffer_scale"))
            return;
        platform._preferredBufferScale = factor;
        platform.UpdateScale();
    }

    [UnmanagedCallersOnly]
    private static void OnPreferredBufferTransform(void* data, void* surface, uint transform)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnOutputGeometry(void* data, void* output, int x, int y, int widthMm, int heightMm, int subpixel, byte* make, byte* model, int transform)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnOutputMode(void* data, void* output, uint flags, int width, int height, int refresh)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnOutputDone(void* data, void* output)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnOutputScale(void* data, void* output, int factor)
    {
        if (s_current is not { } platform || factor < 1)
            return;
        platform._outputScales[(nint)output] = factor;
        platform.UpdateScale();
    }

    [UnmanagedCallersOnly]
    private static void OnOutputName(void* data, void* output, byte* name)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnOutputDescription(void* data, void* output, byte* description)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPreferredScale(void* data, void* fractional, uint scale)
    {
        if (s_current is not { } platform || scale == 0)
            return;
        platform._fractionalScale = (int)scale;
        platform.UpdateScale();
    }

    [UnmanagedCallersOnly]
    private static void OnPing(void* data, void* wmBase, uint serial) => Wl.Request(wmBase, 3, null, [serial]);

    [UnmanagedCallersOnly]
    private static void OnSurfaceConfigure(void* data, void* xdgSurface, uint serial)
    {
        Wl.Request(xdgSurface, 4, null, [serial]);          // ack_configure
        if (s_current is not { } platform)
            return;
        if (platform._pending.Width > 0 && platform._pending.Height > 0)
            platform._logical = platform._pending;
        else if (!platform._configured && platform._bounds.Width > 0 && platform._bounds.Height > 0)
            platform._logical = (Math.Min(platform._logical.Width, platform._bounds.Width), Math.Min(platform._logical.Height, platform._bounds.Height));
        platform._state = platform._pendingState;
        platform._configured = true;
    }

    [UnmanagedCallersOnly]
    private static void OnToplevelConfigure(void* data, void* toplevel, int width, int height, WlArray* states)
    {
        if (s_current is not { } platform)
            return;
        platform._pending = (width, height);                // 0×0: the client chooses (it keeps its size)
        UiWindowState state = UiWindowState.None;
        for (uint* value = (uint*)states->Data, end = (uint*)((byte*)states->Data + states->Size); value < end; value++)
            state |= WaylandKeys.StateOf(*value);
        platform._pendingState = state;
    }

    [UnmanagedCallersOnly]
    private static void OnConfigureBounds(void* data, void* toplevel, int width, int height)
    {
        if (s_current != null)
            s_current._bounds = (width, height);            // 0×0: unknown
    }

    [UnmanagedCallersOnly]
    private static void OnWmCapabilities(void* data, void* toplevel, WlArray* capabilities)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnFrameDone(void* data, void* callback, uint time)
    {
        Wl.ProxyDestroy(callback);                          // the compositor destroys its side with the event
        if (s_current is not { } platform || callback != platform._frameCallback)
            return;
        platform._frameCallback = null;
        platform._pacer.Signalled();
    }

    [UnmanagedCallersOnly]
    private static void OnClose(void* data, void* toplevel) => s_current?.RequestStop();

    [UnmanagedCallersOnly]
    private static void OnDecorationConfigure(void* data, void* decoration, uint mode)
    {
        if (s_current != null)
            s_current._serverFrame = mode == 2;
    }

    [UnmanagedCallersOnly]
    private static void OnCapabilities(void* data, void* seat, uint capabilities) => s_current?.Capabilities(capabilities);

    [UnmanagedCallersOnly]
    private static void OnSeatName(void* data, void* seat, byte* name)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerEnter(void* data, void* pointer, uint serial, void* surface, int x, int y)
    {
        if (s_current is not { } platform)
            return;
        (platform._inside, platform._enterSerial, platform._pointerX, platform._pointerY) = (true, serial, x, y);
        platform.ApplyCursor();
        (int deviceX, int deviceY) = platform.PointerDevice;
        platform._sink?.Taken(Stopwatch.GetTimestamp());
        platform._sink?.PointerMove(deviceX, deviceY);
    }

    [UnmanagedCallersOnly]
    private static void OnPointerLeave(void* data, void* pointer, uint serial, void* surface)
    {
        if (s_current is not { } platform)
            return;
        platform._inside = false;
        platform._sink?.PointerLeave();
    }

    [UnmanagedCallersOnly]
    private static void OnPointerMotion(void* data, void* pointer, uint time, int x, int y)
    {
        if (s_current is not { } platform)
            return;
        (platform._pointerX, platform._pointerY) = (x, y);
        (int deviceX, int deviceY) = platform.PointerDevice;
        platform._sink?.Taken(EventTime(time));
        platform._sink?.PointerMove(deviceX, deviceY);
    }

    [UnmanagedCallersOnly]
    private static void OnPointerButton(void* data, void* pointer, uint serial, uint time, uint button, uint state)
    {
        int dom = WaylandKeys.ButtonOf(button);
        if (s_current is not { } platform || dom < 0)
            return;
        if (state == 1)
            platform._pressSerial = serial;                 // a move or resize the press starts names it
        platform._inputSerial = serial;
        (int x, int y) = platform.PointerDevice;
        platform._sink?.Taken(EventTime(time));
        platform._sink?.PointerButton(dom, state == 1, x, y);
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxis(void* data, void* pointer, uint time, uint axis, int value)
    {
        if (s_current is not { } platform)
            return;
        platform._axisTime = time;
        if (axis == 0)
            platform._axisY += value / 256.0;
        else
            platform._axisX += value / 256.0;
        if (Wl.ProxyGetVersion(pointer) < 5)
            platform.PointerFrame();                        // no frames before version 5: each axis event stands alone
    }

    [UnmanagedCallersOnly]
    private static void OnPointerFrame(void* data, void* pointer) => s_current?.PointerFrame();

    [UnmanagedCallersOnly]
    private static void OnPointerAxisSource(void* data, void* pointer, uint source)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxisStop(void* data, void* pointer, uint time, uint axis)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxisDiscrete(void* data, void* pointer, uint axis, int discrete)
    {
        if (s_current is not { } platform)
            return;
        platform._hasDiscrete = true;
        if (axis == 0)
            platform._discreteY += discrete;
        else
            platform._discreteX += discrete;
    }

    [UnmanagedCallersOnly]
    private static void OnKeymap(void* data, void* keyboard, uint format, int fd, uint size)
    {
        if (s_current != null)
            s_current.Keymap(format, fd, size);
        else
            Libc.Close(fd);
    }

    [UnmanagedCallersOnly]
    private static void OnKeyboardEnter(void* data, void* keyboard, uint serial, void* surface, WlArray* keys)
    {
        if (s_current != null)
            s_current._inputSerial = serial;
    }

    [UnmanagedCallersOnly]
    private static void OnKeyboardLeave(void* data, void* keyboard, uint serial, void* surface)
    {
        if (s_current == null)
            return;
        s_current._repeat.Stop();
        // Keys still down when the keyboard leaves are released to the page: it would not hear of them again.
        foreach (uint keycode in s_current._held)
            s_current.DeliverKey(keycode, down: false, Stopwatch.GetTimestamp());
        s_current._held.Clear();
    }

    [UnmanagedCallersOnly]
    private static void OnKey(void* data, void* keyboard, uint serial, uint time, uint key, uint state)
    {
        if (s_current is not { } platform)
            return;
        platform._inputSerial = serial;                     // before the key is delivered: a copy it makes names it
        platform.Key(key, state == 1, time);
    }

    [UnmanagedCallersOnly]
    private static void OnModifiers(void* data, void* keyboard, uint serial, uint depressed, uint latched, uint locked, uint group)
    {
        s_current?._xkb?.UpdateMask(depressed, latched, locked, group);
    }

    [UnmanagedCallersOnly]
    private static void OnRepeatInfo(void* data, void* keyboard, int rate, int delay)
    {
        s_current?._repeat.Configure(rate, delay);
    }
}
