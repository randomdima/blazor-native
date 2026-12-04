using System.Diagnostics;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// What the web mirror's fan-out costs (Web-Mirror-Plan.md WM1, §7's choice of one encoding or one per viewer), on
/// UiDemo's dashboard in a window's document: a batch of N5's 56 edits flushed to 1 and 2 viewers, encoded once for all
/// or once per viewer, and a viewer's first batch. Figures in the test's output; bounds are loose.
/// </summary>
[Collection(TextPorts.Collection)]
public class WebMirrorCostTests(ITestOutputHelper output)
{
    private static double Median(List<double> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void ABatchOfTensOfEditsReachesItsViewersWithinTheBudget(int viewers, bool perViewer)
    {
        using var demo = new Demo();
        Document document = demo.Document;
        List<Element> stats = demo.Class("meterpct").ToList();
        List<Element> bars = demo.Class("bar").ToList();
        Assert.NotEmpty(stats);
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
        int edits = 0;
        bytes = 0;
        for (int round = 0; round < 60; round++)
        {
            edits = 0;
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
            start = Stopwatch.GetTimestamp();
            fanOut.Flush();
            flushes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        double flush = Median(flushes);
        output.WriteLine($"WM1 {(perViewer ? "per viewer" : "shared")}, {viewers} viewer(s): {edits} edits flushed in {flush * 1000:F1} us (median of 60), " +
            $"{bytes / 60 / viewers} B a viewer a batch; first batch {firstBytes} B in {first:F2} ms ({document.Atoms.Count} atoms)");
        Assert.All(sinks, viewer => Assert.Equal(61, viewer.Batches));
        Assert.True(flush < 1, $"{flush} ms");
    }
}
