namespace BlazorNative.Platform.Wayland;

/// <summary>What evdev buttons (linux/input-event-codes.h), cursors, window states and event times mean to Wayland; keysyms are <see cref="Keysyms"/>.</summary>
internal static class WaylandKeys
{
    /// <summary>The highest xdg-shell version understood: 6 adds the <c>suspended</c> state, 7 the constrained ones (ignored).</summary>
    public const uint XdgShellVersion = 7;

    /// <summary>A window state of <c>xdg_toplevel.configure</c>'s list as the engine's; None for one it does not use (constrained edges).</summary>
    public static UiWindowState StateOf(uint state) => state switch
    {
        1 => UiWindowState.Maximized,
        2 => UiWindowState.Fullscreen,
        4 => UiWindowState.Active,
        >= 5 and <= 8 => UiWindowState.Tiled,
        9 => UiWindowState.Suspended,
        _ => UiWindowState.None,                            // 3 resizing, 10-13 constrained
    };

    /// <summary>The DOM's number for an evdev button (BTN_LEFT…); -1 for one the engine has none for.</summary>
    public static int ButtonOf(uint button) => button switch
    {
        0x110 => 0,                                         // BTN_LEFT
        0x112 => 1,                                         // BTN_MIDDLE
        0x111 => 2,                                         // BTN_RIGHT
        0x113 => 3,                                         // BTN_SIDE: back
        0x114 => 4,                                         // BTN_EXTRA: forward
        _ => -1,
    };

    /// <summary>cursor-shape-v1's <c>wp_cursor_shape_device_v1.shape</c> for a cursor; 0 for none (hidden).</summary>
    public static uint ShapeOf(UiCursor cursor) => cursor switch
    {
        UiCursor.None => 0,
        UiCursor.Help => 3,
        UiCursor.Pointer => 4,
        UiCursor.Progress => 5,
        UiCursor.Wait => 6,
        UiCursor.Crosshair => 8,
        UiCursor.Text => 9,
        UiCursor.Move => 13,
        UiCursor.NotAllowed => 15,
        UiCursor.Grab => 16,
        UiCursor.Grabbing => 17,
        UiCursor.EwResize => 26,
        UiCursor.NsResize => 27,
        UiCursor.NeswResize => 28,
        UiCursor.NwseResize => 29,
        _ => 1,
    };

    /// <summary>Wayland's axis values per wheel notch (the compositor's for a wheel; smooth scrolling accumulates them).</summary>
    public const double AxisPerNotch = 10;

    /// <summary>How old an event's time may say it is before it is taken for another clock than ours: then the event is dated when dispatched.</summary>
    public const int MaxEventAgeMilliseconds = 1000;

    /// <summary>
    /// When an input event with Wayland's <paramref name="eventMilliseconds"/> happened, in <see cref="System.Diagnostics.Stopwatch"/>
    /// ticks (<paramref name="frequency"/> a second), given <paramref name="now"/> in them; <paramref name="now"/> when its
    /// time is in the future or older than <see cref="MaxEventAgeMilliseconds"/>.
    /// </summary>
    /// <remarks>
    /// The protocol leaves the times' base undefined; compositors (Mutter, KWin, wlroots) take CLOCK_MONOTONIC in
    /// milliseconds, which <see cref="System.Diagnostics.Stopwatch"/> reads on Linux. The times are 32-bit, so they wrap
    /// every 49.7 days: the age is taken modulo 2³².
    /// </remarks>
    public static long TimestampOf(uint eventMilliseconds, long now, long frequency)
    {
        long ticksPerMillisecond = frequency / 1000;
        uint age = unchecked((uint)(now / ticksPerMillisecond) - eventMilliseconds);
        return age <= MaxEventAgeMilliseconds ? now - age * ticksPerMillisecond : now;
    }
}
