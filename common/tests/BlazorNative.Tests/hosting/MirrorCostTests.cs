using System.Diagnostics;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// What mirroring costs (Mirror-Plan.md N5; ER33, ER34, ER36), off screen, the figures written to the test's output: a
/// batch of tens of edits encoded and applied, an event's crossing each way, a layout change in UiDemo's view from the
/// batch's arrival to the frame, and the memory a view holds against the same page in a window. Bounds are loose; the
/// figures in Mirror-Plan §9 are Release runs.
/// </summary>
[Collection(TextPorts.Collection)]
public class MirrorCostTests(ITestOutputHelper output)
{
    private static double Median(List<double> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    [Fact]
    public void ABatchOfTensOfEditsAndAnEventCrossInUnderTheirBudgets()
    {
        var demo = new MirroredDemo();
        Document guest = demo.Guest.Renderer.Document;
        List<Element> stats = Tree.Elements(guest.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass("meterpct")).ToList();
        List<Element> bars = Tree.Elements(guest.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass("bar")).ToList();
        Assert.NotEmpty(stats);
        MirrorGuest mirror = demo.Guest.Mirror;
        MirrorApplier applier = demo.Host.Applier;
        var encode = new List<double>();
        var apply = new List<double>();
        int edits = 0;
        for (int round = 0; round < 60; round++)
        {
            edits = 0;
            foreach (Element stat in stats)
            {
                ((TextNode)stat.FirstChild!).Data = $"{round}%";
                stat.SetAttribute("title", round.ToString());
                edits += 2;
            }
            foreach (Element bar in bars)                                       // the bars' heights, as a refresh sets them
            {
                bar.SetAttribute("style", $"height: {(round * 7 + edits) % 100}%");
                edits++;
            }
            long start = Stopwatch.GetTimestamp();
            mirror.Flush();
            encode.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            start = Stopwatch.GetTimestamp();
            applier.Apply();
            apply.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            demo.Host.FrameUpdate();
        }
        double encoded = Median(encode), applied = Median(apply);
        output.WriteLine($"ER34 batch: {edits} edits, encode {encoded * 1000:F1} us, apply {applied * 1000:F1} us (medians of 60)");
        Assert.True(encoded + applied < 1, $"{encoded + applied} ms");

    }

    [Fact]
    public void AnEventCrossesEachWayInUnderItsBudget()
    {
        var diagnostics = new Diagnostics();
        Document guest = Parsing.MarkupParser.Parse("""
            <!DOCTYPE html><html><head><style>html, body { margin: 0; } button { display: block; width: 100px; height: 40px; }</style></head>
            <body><button id="b" onpointermove="">B</button></body></html>
            """, "guest.html", new AtomTable(), diagnostics)!;
        int seen = 0;
        guest.GetElementById("b").AddEventListener(UiEventType.PointerMove, _ => seen++);
        var host = new MirrorHost();
        var mirror = new MirrorGuest(guest, host.GuestChannel);
        host.Settle(() => mirror.Receive() > 0 | mirror.Flush());
        Interaction nested = host.Nested;
        var withMirror = new List<double>();
        var back = new List<double>();
        for (int round = 0; round < 200; round++)
        {
            long start = Stopwatch.GetTimestamp();
            host.Interaction.PointerMove(50, 10 + round % 20);                   // hit test, dispatch, the root's listener encoding and sending
            withMirror.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            start = Stopwatch.GetTimestamp();
            mirror.Receive();                                                   // decoding, the id checked, the listener run
            back.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            mirror.Flush();                                                     // its acknowledgement
            host.FrameUpdate();
        }
        Assert.True(seen >= 200);
        output.WriteLine($"ER34 event: the host's move over the nested button with its sending {Median(withMirror) * 1000:F1} us; the guest's receiving and dispatch {Median(back) * 1000:F1} us (medians of 200)");
        Assert.True(Median(back) < 0.5, $"{Median(back)} ms");
    }

    [Fact]
    public void ALayoutChangeInAViewReachesTheFrameWithinItsBudget()
    {
        var demo = new MirroredDemo();
        var frames = new List<double>();
        for (int round = 0; round < 20; round++)
        {
            demo.Interaction.PointerMove(1, 1);
            (int x, int y) = demo.Centre(demo.Id("refresh"));
            demo.Interaction.PointerMove(x, y);
            demo.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            demo.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
            demo.Guest.PumpMirrored();                                          // the guest answers: a batch waits for the host
            long start = Stopwatch.GetTimestamp();
            demo.Host.FrameUpdate();                                            // applied, laid out, painted, composed
            frames.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.Equal(ViewChange.LaidOut, demo.View.LastChange);
            demo.Settle();
        }
        output.WriteLine($"ER33: a refresh of UiDemo's dashboard from its batch's arrival to the host's frame {Median(frames):F3} ms (median of 20; max {frames.Max():F3})");
        Assert.True(Median(frames) < 8, $"{Median(frames)} ms");
    }

    [Fact]
    public void AnIdleViewCostsTheHostNoAllocationPerFrame()
    {
        var demo = new MirroredDemo();
        for (int i = 0; i < 10; i++)
            demo.Host.FrameUpdate();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            demo.Host.FrameUpdate();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);      // ER35, with a view open
        Assert.Equal(0, demo.Guest.Mirror.Receive());                          // and nothing sent to the guest
    }

    [Fact]
    public void AViewHoldsTwoDocumentsWhereAWindowHoldsOne()
    {
        long Live()
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return GC.GetTotalMemory(forceFullCollection: true);
        }
        long before = Live();
        var window = new Demo();
        window.Frame();
        long windowed = Live() - before;
        GC.KeepAlive(window);
        window.Dispose();
        window = null;
        before = Live();
        var view = new MirroredDemo();
        long viewed = Live() - before;
        GC.KeepAlive(view);
        output.WriteLine($"ER36: UiDemo's dashboard in a window {windowed / 1024} KiB; as a view {viewed / 1024} KiB (the guest's document and renderer, the host's nested document and view)");
        Assert.True(viewed > windowed / 2);
    }
}
