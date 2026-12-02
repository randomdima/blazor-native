namespace BlazorNative.Platform;

/// <summary>
/// Paces frames by the display's own signal that it took the last one (Wayland's frame callbacks; Performance-Plan.md P8):
/// after a frame is presented, the next is drawn once the signal comes, or <see cref="FallbackMilliseconds"/> after the
/// present if it does not. A window whose signals stop (minimised, hidden, on another workspace) so still draws, at that
/// rate, and never blocks the UI thread, unless the platform says it is hidden (<see cref="UiPlatform.Suspended"/>, P14).
/// Times are milliseconds on one monotonic clock; used on the UI thread only.
/// </summary>
/// <remarks>
/// At most one signal is asked for at a time: a frame presented on the fallback reuses the one still outstanding, which
/// the display answers once it shows a frame again. So a hidden window holds one request, not one per frame.
/// </remarks>
public sealed class FramePacer
{
    /// <summary>
    /// How long a presented frame waits for the display's signal before the next is drawn anyway: well over a refresh at
    /// any rate a display runs at (30 Hz is 33 ms), so a shown window is paced by its display, and a hidden one draws ten
    /// frames a second at most.
    /// </summary>
    public const int FallbackMilliseconds = 100;

    private long _presentedAt = -1;

    /// <summary>A signal was asked for and has not come.</summary>
    public bool SignalOutstanding { get; private set; }

    /// <summary>
    /// A frame is about to be presented at <paramref name="now"/>; true when the platform must ask the display for a signal
    /// now (before the present commits it), false when one is still outstanding.
    /// </summary>
    public bool Presenting(long now)
    {
        _presentedAt = now;
        if (SignalOutstanding)
            return false;
        SignalOutstanding = true;
        return true;
    }

    /// <summary>
    /// The present after <see cref="Presenting"/> showed nothing (the swapchain was made anew): nothing waits for it. The
    /// signal asked for stays outstanding, and comes with the next frame shown.
    /// </summary>
    public void NotShown() => _presentedAt = -1;

    /// <summary>The display signalled: it took the last frame and can take another.</summary>
    public void Signalled()
    {
        SignalOutstanding = false;
        _presentedAt = -1;
    }

    /// <summary>Milliseconds from <paramref name="now"/> until the next frame may be drawn; 0 when it may be now.</summary>
    public int Wait(long now) => _presentedAt < 0 ? 0 : (int)Math.Clamp(_presentedAt + FallbackMilliseconds - now, 0, FallbackMilliseconds);
}
