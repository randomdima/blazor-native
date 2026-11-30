using BlazorNative.App;
using BlazorNative.Platform;
using BlazorNative.Platform.Wayland;
using BlazorNative.Text;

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
    /// The host's loop (<see cref="UiHost.PassWait"/>, then no frame while <see cref="UiPlatform.FrameWaitMilliseconds"/>)
    /// on a fake clock, a running animation, a frame costing 1 ms, a 120 Hz display that signals at the vertical blank
    /// after each frame while it is shown, and none for a second while it is hidden. A pass's wait ends early when the
    /// signal comes, as the platform's poll does.
    /// </summary>
    [Fact]
    public void AnAnimationDrawsAtTheDisplaysRateAndAtTheFallbackWhileHidden()
    {
        (int shown, int hidden, int longestWait, _) = RunLoop(paced: true, animated: true, inputEvery: 0);
        Assert.InRange(shown, 230, 242);                        // 2 s at 120 Hz
        Assert.InRange(hidden, 9, 11);                          // 1 s at the fallback
        Assert.True(longestWait <= FramePacer.FallbackMilliseconds, $"a pass waited {longestWait} ms");

        (int unpaced, _, _, _) = RunLoop(paced: false, animated: true, inputEvery: 0);     // the host before P8: a frame per frame's cost
        Assert.True(unpaced > 4 * shown, $"unpaced {unpaced} frames");
    }

    /// <summary>
    /// The same loop with no animation, woken by a pointer that moves every 2 ms and changes a hover style each time (the
    /// case P1 measured at 244-287 frames a second on Wayland): every move reaches the page, frames come at the display's rate.
    /// </summary>
    [Fact]
    public void InputChangingThePageEveryPassIsTakenAtOnceAndDrawnAtTheDisplaysRate()
    {
        (int shown, int hidden, _, int inputs) = RunLoop(paced: true, animated: false, inputEvery: 2);
        Assert.Equal(1500, inputs);
        Assert.InRange(shown, 230, 242);
        Assert.InRange(hidden, 9, 11);

        (int unpaced, _, _, _) = RunLoop(paced: false, animated: false, inputEvery: 2);
        Assert.True(unpaced > 3 * shown, $"unpaced {unpaced} frames");
    }

    private static (int Shown, int Hidden, int LongestWait, int Inputs) RunLoop(bool paced, bool animated, int inputEvery)
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", """
            <!DOCTYPE html>
            <html><head><style>
            @keyframes spin { to { transform: rotate(360deg) } }
            #spin { width: 40px; height: 40px; background-color: #ff0000; }
            #spin.animated { animation: spin 2s linear infinite; }
            #spin.hover { background-color: #0000ff; }
            </style></head>
            <body><div id="spin"></div></body></html>
            """, text, new GlyphCache(text));
        long now = 0;
        DocumentView view = page.View;
        view.Animations.Clock = () => now;
        Dom.Element spin = page.Document.GetElementById("spin")!;
        spin.SetAttribute("class", animated ? "animated" : "");
        view.Update(400, 300);
        var pacer = new FramePacer();
        long signalAt = long.MaxValue, nextInput = inputEvery > 0 ? inputEvery : long.MaxValue;
        int shown = 0, hidden = 0, longestWait = 0, inputs = 0, passes = 0;
        while (now < 3000 && passes++ < 100_000)
        {
            bool visible = now < 2000;
            int wait = UiHost.PassWait(view, blink: -1, visible: true, wantsFrame: false, paced ? pacer.Wait(now) : 0);
            longestWait = Math.Max(longestWait, wait);
            long wake = now + wait;
            if (visible && pacer.SignalOutstanding && signalAt <= Math.Min(wake, nextInput))
            {
                now = Math.Max(now, signalAt);
                pacer.Signalled();
            }
            else if (nextInput <= wake)
            {
                now = Math.Max(now, nextInput);
                nextInput += inputEvery;
                spin.SetAttribute("class", (animated ? "animated" : "") + (++inputs % 2 == 1 ? " hover" : ""));
            }
            else
                now = wake;
            if (paced && pacer.Wait(now) > 0)
                continue;
            if (view.Update(400, 300) == ViewChange.None)
                continue;
            if (pacer.Presenting(now))
                signalAt = ((now * 120 / 1000 + 1) * 1000 + 119) / 120;     // the next vertical blank, rounded up
            if (!paced)
                pacer.Signalled();
            _ = visible ? shown++ : hidden++;
            now += 1;
        }
        Assert.True(now >= 3000, $"the loop spun: {passes} passes left the clock at {now} ms");
        return (shown, hidden, longestWait, inputs);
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
