using System.Diagnostics;
using System.Net.WebSockets;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using BlazorNative.WebMirror;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// What the web mirror's fan-out costs (Web-Mirror-Plan.md WM1, §7's choice of one encoding or one per viewer; WM4), on
/// UiDemo's dashboard in a window's document: a batch of N5's 56 edits flushed to 1, 2 and 8 viewers, encoded once for all
/// or once per viewer, and a viewer's first batch; the frame's time while the dashboard floods, with no viewer, one keeping
/// up and one stalled, and the stalled one's queue over time. Figures in the test's output; bounds are loose.
/// </summary>
[Collection(TextPorts.Collection)]
public class WebMirrorCostTests(ITestOutputHelper output)
{
    private static double Median(List<double> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    /// <summary>The dashboard's flood: N5's 56 edits, the meters' texts and titles and the bars' heights, for round <paramref name="round"/>.</summary>
    private static Action<int> Edits(Demo demo)
    {
        List<Element> stats = demo.Class("meterpct").ToList();
        List<Element> bars = demo.Class("bar").ToList();
        Assert.NotEmpty(stats);
        return round =>
        {
            int edits = 0;
            foreach (Element stat in stats)
            {
                ((TextNode)stat.FirstChild!).Data = $"{round}%";
                stat.SetAttribute("title", round.ToString());
                edits += 2;
            }
            foreach (Element bar in bars)
            {
                bar.SetAttribute("style", $"height: {(round * 7 + edits) % 100}%");
                edits++;
            }
        };
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(8, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(8, true)]
    public void ABatchOfTensOfEditsReachesItsViewersWithinTheBudget(int viewers, bool perViewer)
    {
        using var demo = new Demo();
        Document document = demo.Document;
        Action<int> edit = Edits(demo);
        using var fanOut = new MirrorFanOut(document) { EncodesPerViewer = perViewer };
        var sinks = new List<MirrorViewer>();
        long bytes = 0;
        for (int i = 0; i < viewers; i++)
            sinks.Add(fanOut.Add(message => bytes += message.Length));
        long start = Stopwatch.GetTimestamp();
        fanOut.Flush();
        double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long firstBytes = bytes / viewers;
        var flushes = new List<double>();
        bytes = 0;
        for (int round = 0; round < 60; round++)
        {
            edit(round);
            start = Stopwatch.GetTimestamp();
            fanOut.Flush();
            flushes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        double flush = Median(flushes);
        output.WriteLine($"{(perViewer ? "per viewer" : "shared")}, {viewers} viewer(s): 56 edits flushed in {flush * 1000:F1} us (median of 60), " +
            $"{bytes / 60 / viewers} B a viewer a batch; first batch {firstBytes} B in {first:F2} ms ({document.Atoms.Count} atoms)");
        Assert.All(sinks, viewer => Assert.Equal(61, viewer.Batches));
        Assert.True(flush < 1, $"{flush} ms");
    }

    /// <summary>A socket whose peer never reads nor writes: every read and write waits until cancelled.</summary>
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => new ValueTask(Task.Delay(Timeout.Infinite, cancellationToken));

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// The dashboard flooding at a batch a frame (WM4): the frame (the edits, the view brought up to date, the fan-out's
    /// flush) with no viewer, one viewer keeping up, and one whose socket is never read; the stalled one's queue grows to
    /// the limit, then it is dropped and its memory freed.
    /// </summary>
    [Fact]
    public void AFloodWithAStalledViewerLeavesTheFrameAlone()
    {
        using var demo = new Demo();
        Action<int> edit = Edits(demo);
        using var fanOut = new MirrorFanOut(demo.Document);
        int round = 0;
        List<double> Frames(int count, Action after = null)
        {
            var times = new List<double>();
            for (int i = 0; i < count; i++)
            {
                long start = Stopwatch.GetTimestamp();
                edit(round++);
                demo.View.Update(demo.Width, demo.Height);
                fanOut.Flush();
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                after?.Invoke();
            }
            return times;
        }
        string Figures(List<double> times)
        {
            double median = Median(times), slowest = times[^1], p99 = times[(int)(times.Count * 0.99)];
            return $"median {median * 1000:F0} us, 99th {p99 * 1000:F0} us, slowest {slowest * 1000:F0} us";
        }
        Frames(3000);                                           // the frame's cost settles over the first thousands (tiered JIT)
        List<double> none = Frames(1200);
        output.WriteLine($"no viewer: {Figures(none)}");

        MirrorViewer keeping = fanOut.Add(_ => { });
        Frames(1);
        output.WriteLine($"a viewer keeping up: {Figures(Frames(1200))}");
        fanOut.Remove(keeping);

        // What the flood itself keeps (each round's new texts as atoms), against which the stalled viewer's is told apart.
        const int Control = 5000;
        long heap = GC.GetTotalMemory(true);
        Frames(Control);
        double kept = (GC.GetTotalMemory(true) - heap) / (double)Control;

        var options = new WebMirrorOptions();
        using var stopping = new CancellationTokenSource();
        var connection = new ViewerConnection(WebSocket.CreateFromStream(new StalledStream(), new WebSocketCreationOptions { IsServer = true }), options, (_, _) => { });
        Task running = connection.Run(stopping.Token);
        heap = GC.GetTotalMemory(true);
        MirrorViewer stalled = fanOut.Add(connection.Send);
        Frames(1);
        var times = new List<double>();
        var queued = new List<string>();
        long peak = 0;
        int frames = 1;
        while (connection.Ended == null && frames < 20_000)
        {
            times.AddRange(Frames(1));
            frames++;
            peak = Math.Max(peak, connection.Queued);
            if (frames % 1500 == 0)
                queued.Add($"{frames}: {connection.Queued / 1024} KB queued, heap +{(GC.GetTotalMemory(true) - heap - (long)(kept * frames)) / 1024} KB");
        }
        Assert.NotNull(connection.Ended);
        var clock = Stopwatch.StartNew();
        while (!running.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(10);
        Assert.True(running.IsCompleted, "the dropped viewer's connection did not end");
        fanOut.Remove(stalled);
        output.WriteLine($"a stalled viewer: {Figures(times)}; dropped after {frames} frames ({frames / 60.0:F0} s at 60 fps), at most {peak / 1024} KB queued ({connection.Ended})");
        output.WriteLine($"  its queue over time: {string.Join("; ", queued)}");
        long after = GC.GetTotalMemory(true) - heap - (long)(kept * frames);
        output.WriteLine($"  once dropped: heap {after / 1024:+0;-0} KB against before it joined (the flood's own {kept:F0} B a frame taken off)");
        Assert.True(peak <= options.MaxQueuedBytes, $"{peak} B queued");
        Assert.True(after < options.MaxQueuedBytes / 4, $"{after} B kept after the drop");
        Assert.True(Median(times) < 2 * Median(none) + 0.5, "a stalled viewer slows the frame");
    }
}
