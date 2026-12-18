using BlazorNative.App;
using BlazorNative.Platform;
using BlazorNative.Platform.Wayland;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// Frames paced by the display's signal (Performance-Plan.md P8, Tech-Debt W9): a frame waits for the signal its
/// predecessor asked for, or for the fallback when none comes (a hidden window), so the loop draws at the display's rate
/// and never blocks. And Wayland's event times as the host's timestamps (W7).
/// </summary>
[Collection(TextPorts.Collection)]
public class PacingTests
{
    [Fact]
    public void AFrameWaitsForItsSignalOrTheFallbackAndAsksForOneSignalAtATime()
    {
        var pacer = new FramePacer();
        Assert.Equal(0, pacer.Wait(0));
        Assert.True(pacer.Presenting(10));                      // ask the display
        Assert.Equal(FramePacer.FallbackMilliseconds, pacer.Wait(10));
        Assert.Equal(FramePacer.FallbackMilliseconds - 8, pacer.Wait(18));
        pacer.Signalled();
        Assert.Equal(0, pacer.Wait(19));

        Assert.True(pacer.Presenting(20));
        Assert.Equal(0, pacer.Wait(20 + FramePacer.FallbackMilliseconds));     // no signal: drawn on the fallback
        Assert.False(pacer.Presenting(120));                    // the request still outstanding serves
        Assert.True(pacer.SignalOutstanding);
        Assert.Equal(FramePacer.FallbackMilliseconds - 5, pacer.Wait(125));
        pacer.Signalled();
        Assert.False(pacer.SignalOutstanding);

        Assert.True(pacer.Presenting(300));
        pacer.NotShown();                                       // the swapchain was made anew: nothing to wait for
        Assert.Equal(0, pacer.Wait(300));
        Assert.False(pacer.Presenting(301));                    // the request rides on the next frame shown
        Assert.Equal(FramePacer.FallbackMilliseconds, pacer.Wait(301));
    }

    /// <summary>
    /// The host's loop (<see cref="UiHost.PassWait(UiPlatform, DocumentView, int, bool, bool, int)"/>, then
    /// <see cref="UiHost.MayDraw"/>) on a fake clock, a running animation, a frame costing 1 ms, a 120 Hz display that
    /// signals at the vertical blank after each frame while it is shown, and none for a second while it is hidden. A pass's
    /// wait ends early when the signal comes, as the platform's poll does.
    /// </summary>
    [Fact]
    public void AnAnimationDrawsAtTheDisplaysRateAndAtTheFallbackWhileHidden()
    {
        Loop loop = RunLoop(paced: true, animated: true, inputEvery: 0);
        Assert.InRange(loop.Shown, 230, 242);                   // 2 s at 120 Hz
        Assert.InRange(loop.Hidden, 9, 11);                     // 1 s at the fallback
        Assert.True(loop.LongestWait <= FramePacer.FallbackMilliseconds, $"a pass waited {loop.LongestWait} ms");

        Loop unpaced = RunLoop(paced: false, animated: true, inputEvery: 0);    // the host before P8: a frame per frame's cost
        Assert.True(unpaced.Shown > 4 * loop.Shown, $"unpaced {unpaced.Shown} frames");
    }

    /// <summary>
    /// The same loop with no animation, woken by a pointer that moves every 2 ms and changes a hover style each time (the
    /// case P1 measured at 244-287 frames a second on Wayland): every move reaches the page, frames come at the display's rate.
    /// </summary>
    [Fact]
    public void InputChangingThePageEveryPassIsTakenAtOnceAndDrawnAtTheDisplaysRate()
    {
        Loop loop = RunLoop(paced: true, animated: false, inputEvery: 2);
        Assert.Equal(1749, loop.Inputs);                        // every 2 ms of 3.5 s
        Assert.InRange(loop.Shown, 230, 242);
        Assert.InRange(loop.Hidden, 9, 11);

        Loop unpaced = RunLoop(paced: false, animated: false, inputEvery: 2);
        Assert.True(unpaced.Shown > 3 * loop.Shown, $"unpaced {unpaced.Shown} frames");
    }

    /// <summary>
    /// The same loop, the window suspended for the hidden second (P14): no frame, not even the fallback's, and no animation
    /// sampled, but every pass runs the page's queued work and waits as an idle page does. The configure that shows it
    /// again ends the wait, and the first frame comes at once with the animation where its clock has it (the opacity of a
    /// 2 s fade at 3 s, not where it was hidden).
    /// </summary>
    [Fact]
    public void ASuspendedWindowDrawsNothingAndOnResumeDrawsTheAnimationAtItsTime()
    {
        Loop loop = RunLoop(paced: true, animated: true, inputEvery: 0, suspends: true);
        Assert.InRange(loop.Shown, 230, 242);
        Assert.Equal(0, loop.Hidden);
        Assert.InRange(loop.HiddenPasses, 4, 5);                // the idle wait, 250 ms
        Assert.Equal(loop.HiddenPasses, loop.QueuedRuns);
        Assert.Equal(3000, loop.FirstResumedAt);
        Assert.Equal(0.5f, loop.FirstResumedOpacity, 3);
        Assert.InRange(loop.Resumed, 58, 61);                   // 0.5 s at 120 Hz
    }

    /// <summary>
    /// A static page, suspended for the hidden second while a pointer moves over it every 2 ms (P14): every move reaches the
    /// page and nothing is drawn; on resume one frame, at once, shows the last move's hover style.
    /// </summary>
    [Fact]
    public void InputToASuspendedWindowIsTakenAndItsFirstFrameOnResumeShowsIt()
    {
        Loop loop = RunLoop(paced: true, animated: false, inputEvery: 2, suspends: true, inputWhileHiddenOnly: true);
        Assert.Equal(499, loop.Inputs);                         // odd: the page ends hovered, not as it was
        Assert.Equal(0, loop.Hidden);
        Assert.Equal(loop.HiddenPasses, loop.QueuedRuns);
        Assert.Equal(1, loop.Resumed);
        Assert.Equal(3000, loop.FirstResumedAt);
        Assert.Equal(0x0000FFFFu, loop.FirstResumedColor);
    }

    [Fact]
    public void XdgToplevelStatesBecomeTheWindowsStatesWithSuspendedAndTheConstrainedOnesIgnored()
    {
        UiWindowState state = UiWindowState.None;
        foreach (uint value in new uint[] { 1, 3, 4, 5, 9, 10, 13 })
            state |= WaylandKeys.StateOf(value);
        Assert.Equal(UiWindowState.Maximized | UiWindowState.Active | UiWindowState.Tiled | UiWindowState.Suspended, state);
        Assert.Equal(UiWindowState.Fullscreen, WaylandKeys.StateOf(2));
        Assert.True(WaylandKeys.XdgShellVersion >= 6, "suspended is xdg-shell 6's");
    }

    /// <summary>
    /// A pass while the display has not taken the last frame draws nothing but runs the page's queued work (the browser's
    /// Speedometer-Plan SM4: a timer that fired while a frame was drawn woke the loop, whose next pass skipped it, and the
    /// work then waited for the idle wait's 250 ms). Once the display has taken the frame, the pass draws and runs no such work.
    /// </summary>
    [Fact]
    public void QueuedWorkRunsWhileTheDisplayHasNotTakenTheLastFrame()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", "<!DOCTYPE html><html><head></head><body><p>x</p></body></html>", text, new GlyphCache(text));
        var display = new FakeDisplay(paced: true) { Now = 1000 };
        int runs = 0;
        page.WithoutFrame = () => runs++;
        Assert.True(UiHost.MayDraw(display, page));
        Assert.Equal(0, runs);
        display.Pacer.Presenting(display.Now);
        display.Now += 2;
        Assert.False(UiHost.MayDraw(display, page));
        Assert.Equal(1, runs);
        display.Pacer.Signalled();
        Assert.True(UiHost.MayDraw(display, page));
        Assert.Equal(1, runs);
    }

    /// <summary>A display for the loop: a <see cref="FramePacer"/> on the loop's clock, and the window's state as the test sets it.</summary>
    private sealed class FakeDisplay(bool paced) : UiPlatform
    {
        public readonly FramePacer Pacer = new FramePacer();
        public long Now;
        public UiWindowState WindowState = UiWindowState.Active;

        public override string Name => "Fake";
        public override UiSurface Surface => null;
        public override UiWindowState State => WindowState;
        public override int FrameWaitMilliseconds => paced ? Pacer.Wait(Now) : 0;
        public override bool Wait(int milliseconds, IUiInputSink input) => false;
        public override string Open(string app, int width, int height) => null;
    }

    private readonly record struct Loop(int Shown, int Hidden, int Resumed, int LongestWait, int Inputs, int HiddenPasses, int QueuedRuns,
        long FirstResumedAt, float FirstResumedOpacity, uint FirstResumedColor);

    /// <summary>Shown for 2 s, hidden (or <paramref name="suspends"/>) for 1 s, shown again for 0.5 s.</summary>
    private static Loop RunLoop(bool paced, bool animated, int inputEvery, bool suspends = false, bool inputWhileHiddenOnly = false)
    {
        const long HiddenFrom = 2000, ShownAgainAt = 3000, End = 3500;
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", """
            <!DOCTYPE html>
            <html><head><style>
            @keyframes spin { to { transform: rotate(360deg) } }
            @keyframes fade { from { opacity: 0 } to { opacity: 1 } }
            #spin { width: 40px; height: 40px; background-color: #ff0000; }
            #spin.animated { animation: spin 2s linear infinite, fade 2s linear infinite; }
            #spin.hover { background-color: #0000ff; }
            </style></head>
            <body><div id="spin"></div></body></html>
            """, text, new GlyphCache(text));
        var display = new FakeDisplay(paced);
        DocumentView view = page.View;
        view.Animations.Clock = () => display.Now;
        Dom.Element spin = page.Document.GetElementById("spin")!;
        spin.SetAttribute("class", animated ? "animated" : "");
        view.Update(400, 300);
        int queuedRuns = 0;
        page.WithoutFrame = () => queuedRuns += Hidden(display.Now) ? 1 : 0;
        bool Hidden(long at) => at >= HiddenFrom && at < ShownAgainAt;
        long signalAt = long.MaxValue, nextInput = inputEvery <= 0 ? long.MaxValue : inputWhileHiddenOnly ? HiddenFrom + inputEvery : inputEvery;
        int shown = 0, hidden = 0, resumed = 0, longestWait = 0, inputs = 0, hiddenPasses = 0, passes = 0;
        long firstResumedAt = -1;
        float firstResumedOpacity = -1;
        uint firstResumedColor = 0;
        while (display.Now < End && passes++ < 100_000)
        {
            long now = display.Now;
            display.WindowState = suspends && Hidden(now) ? UiWindowState.Active | UiWindowState.Suspended : UiWindowState.Active;
            int wait = UiHost.PassWait(display, view, blink: -1, hasScreen: true, wantsFrame: false);
            longestWait = Math.Max(longestWait, wait);
            // A signal asked for while hidden comes at the first vertical blank shown; the configures that suspend the window
            // and show it again end the wait, as any event does.
            long signal = !display.Pacer.SignalOutstanding ? long.MaxValue : Hidden(signalAt) ? ShownAgainAt : signalAt;
            long configure = !suspends ? long.MaxValue : now < HiddenFrom ? HiddenFrom : Hidden(now) ? ShownAgainAt : long.MaxValue;
            long next = Math.Min(Math.Min(signal, nextInput), Math.Min(configure, now + wait));
            display.Now = now = Math.Max(now, next);
            if (next == signal)
                display.Pacer.Signalled();
            else if (next == nextInput)
            {
                nextInput = inputWhileHiddenOnly && !Hidden(nextInput + inputEvery) ? long.MaxValue : nextInput + inputEvery;
                spin.SetAttribute("class", (animated ? "animated" : "") + (++inputs % 2 == 1 ? " hover" : ""));
            }
            display.WindowState = suspends && Hidden(now) ? UiWindowState.Active | UiWindowState.Suspended : UiWindowState.Active;
            if (Hidden(now))
                hiddenPasses++;
            if (!UiHost.MayDraw(display, page))
                continue;
            if (view.Update(400, 300) == ViewChange.None)
                continue;
            if (display.Pacer.Presenting(now))
                signalAt = ((now * 120 / 1000 + 1) * 1000 + 119) / 120;     // the next vertical blank, rounded up
            if (!paced)
                display.Pacer.Signalled();
            if (now < HiddenFrom)
                shown++;
            else if (Hidden(now))
                hidden++;
            else if (resumed++ == 0)
                (firstResumedAt, firstResumedOpacity, firstResumedColor) = (now, spin.Style!.Opacity.Number, spin.Style.BackgroundColor.Rgba);
            display.Now = now + 1;
        }
        Assert.True(display.Now >= End, $"the loop spun: {passes} passes left the clock at {display.Now} ms");
        return new Loop(shown, hidden, resumed, longestWait, inputs, hiddenPasses, queuedRuns, firstResumedAt, firstResumedOpacity, firstResumedColor);
    }

    [Fact]
    public void WaylandEventTimesBecomeStopwatchTicksAcrossTheWrapAndElseTheDispatchTime()
    {
        const long Frequency = 1_000_000_000;                   // Stopwatch's on Linux: CLOCK_MONOTONIC in ns
        long now = 9_856_439_250_000;                           // 9,856,439 ms and a quarter
        Assert.Equal(now - 12_000_000, WaylandKeys.TimestampOf(9_856_427, now, Frequency));
        Assert.Equal(now, WaylandKeys.TimestampOf(9_856_439, now, Frequency));
        Assert.Equal(now, WaylandKeys.TimestampOf(9_856_440, now, Frequency));       // ahead of us: another clock
        Assert.Equal(now, WaylandKeys.TimestampOf(9_856_439 - WaylandKeys.MaxEventAgeMilliseconds - 1, now, Frequency));
        Assert.Equal(now, WaylandKeys.TimestampOf(1234, now, Frequency));

        long wrapped = (1L << 32) * 1_000_000 + 3_000_000;      // 3 ms past the 32-bit wrap of the milliseconds
        Assert.Equal(wrapped - 8_000_000, WaylandKeys.TimestampOf(uint.MaxValue - 4, wrapped, Frequency));
    }
}
