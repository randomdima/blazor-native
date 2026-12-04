using BlazorNative.Dom;
using BlazorNative.Mirror;

namespace BlazorNative.Tests;

/// <summary>
/// One document mirrored to many viewers (Web-Mirror-Plan.md WM1): the feed's description of a document as it stands, the
/// fan-out's batches to viewers joining and leaving at any point, each viewer's own sequence and names, and nothing on
/// with no viewer.
/// </summary>
[Collection(TextPorts.Collection)]
public class MirrorFanOutTests
{
    /// <summary>A viewer as a browser would be: its messages applied to a document of its own by the engine's applier.</summary>
    private sealed class Viewer
    {
        private readonly MirrorChannel _from;
        public readonly MirrorApplier Applier;
        public readonly MirrorViewer Handle;
        public readonly List<byte[]> Messages = [];

        public Viewer(MirrorFanOut fanOut)
        {
            (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
            _from = guest;
            Applier = new MirrorApplier(host, TextPorts.Vendored);
            Handle = fanOut.Add(message =>
            {
                Messages.Add(message);
                _from.Send(message);
            });
        }

        public string Apply()
        {
            Applier.Apply();
            return MirrorTests.Describe(Applier.Document);
        }
    }

    [Fact]
    public void ADescriptionAfterATakeRebuildsTheDocumentWithItsIds()
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            Document document = MutationFeedTests.Parse();
            var editor = new MutationFeedTests.Editor(document, random);
            using MutationFeed feed = MutationFeed.Subscribe(document);
            for (int i = random.Next(0, 200); i > 0; i--)
                editor.Step();
            editor.Step();
            Assert.Throws<InvalidOperationException>(() => feed.Describe());
            feed.Take();
            var replica = new FeedReplica(feed);
            replica.Apply(feed.Describe());
            Assert.Equal(0, feed.Pending);
            Assert.Equal(feed.KnownNodes, replica.Known);
            Assert.Equal(FeedReplica.Describe(document), FeedReplica.Describe(replica.Document));
        }
    }

    /// <summary>
    /// Random edits with up to three viewers joining and leaving at random flushes: after every flush each viewer's document
    /// equals the original, a joiner's from its first batch on; the feed is on exactly while a viewer is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryViewerFollowsTheDocumentWhenEverItJoins(bool perViewer)
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            Document document = MutationFeedTests.Parse();
            var editor = new MutationFeedTests.Editor(document, random);
            using var fanOut = new MirrorFanOut(document) { EncodesPerViewer = perViewer };
            var viewers = new List<Viewer>();
            for (int step = 0; step < 300; step++)
            {
                editor.Step();
                if (random.Next(6) != 0)
                    continue;
                if (viewers.Count < 3 && random.Next(3) == 0)
                    viewers.Add(new Viewer(fanOut));
                else if (viewers.Count > 0 && random.Next(5) == 0)
                {
                    Viewer gone = viewers[random.Next(viewers.Count)];
                    viewers.Remove(gone);
                    fanOut.Remove(gone.Handle);
                    gone.Applier.Close();
                }
                fanOut.SetLocation($"https://app.invalid/step/{step / 50}", "https://app.invalid/");
                fanOut.Flush();
                Assert.Equal(viewers.Count > 0, fanOut.Subscribed);
                Assert.Equal(viewers.Count > 0, document.Feed != null);
                string expected = MirrorTests.Describe(document);
                foreach (Viewer viewer in viewers)
                {
                    string actual = viewer.Apply();
                    if (expected != actual)
                        Assert.Fail($"seed {seed}, step {step}: a viewer's document differs\nexpected:\n{expected}\nactual:\n{actual}");
                    Assert.Equal($"https://app.invalid/step/{step / 50}", viewer.Applier.Url);
                }
            }
        }
    }

    /// <summary>
    /// Each viewer is a connection of its own: batches from 1, every name defined before its use in its own stream; viewers
    /// in step get the same records, encoded once, after their own headers.
    /// </summary>
    [Fact]
    public void EachViewerHasItsOwnSequenceAndNamesAndViewersInStepShareTheRecords()
    {
        Document document = MutationFeedTests.Parse();
        using var fanOut = new MirrorFanOut(document);
        var first = new Viewer(fanOut);
        fanOut.Flush();
        Element body = document.DocumentElement!;
        body.AppendChild(document.CreateElement("section"));
        fanOut.Flush();
        var late = new Viewer(fanOut);
        fanOut.Flush();
        Assert.Equal(2, first.Handle.Batches);
        Assert.Equal(1, late.Handle.Batches);
        Assert.Equal(MirrorTests.Describe(document), late.Apply());

        Element aside = document.CreateElement("aside");
        aside.SetAttribute("data-new-name", "x");
        body.AppendChild(aside);
        fanOut.Flush();
        Assert.Equal(3, first.Handle.Batches);
        Assert.Equal(2, late.Handle.Batches);
        byte[] a = first.Messages[^1], b = late.Messages[^1];
        // Header (8 bytes), the sequence (one byte here), the flags; then the same records, aside and data-new-name defined in them.
        Assert.Equal(3, a[8]);
        Assert.Equal(2, b[8]);
        Assert.Equal(a.AsSpan(10).ToArray(), b.AsSpan(10).ToArray());
        Assert.Equal(MirrorTests.Describe(document), first.Apply());
        Assert.Equal(MirrorTests.Describe(document), late.Apply());

        fanOut.Flush();
        Assert.Equal(3, first.Handle.Batches);                  // nothing changed: nothing sent
    }

    /// <summary>
    /// A viewer's Navigate (Web-Mirror-Plan.md WM3) is raised for the app, and that viewer's next batch says where the app
    /// is though nothing changed; the other viewer gets nothing. One from a viewer not yet sent the document, or with no
    /// URL, is dropped; another kind of message is refused.
    /// </summary>
    [Fact]
    public void AViewersNavigationIsRaisedAndAnsweredWithWhereTheAppIs()
    {
        Document document = MutationFeedTests.Parse();
        using var fanOut = new MirrorFanOut(document);
        var asked = new List<string>();
        fanOut.NavigationRequested += asked.Add;
        fanOut.SetLocation("https://app.invalid/now", "https://app.invalid/");
        var navigating = new Viewer(fanOut);
        var other = new Viewer(fanOut);
        Assert.Equal(0, fanOut.Receive(navigating.Handle, Navigate("https://app.invalid/before")));
        fanOut.Flush();
        navigating.Apply();
        other.Apply();

        Assert.Equal(1, fanOut.Receive(navigating.Handle, Navigate("https://app.invalid/before")));
        Assert.Equal(0, fanOut.Receive(navigating.Handle, Navigate(null)));
        Assert.Equal(["https://app.invalid/before"], asked);
        fanOut.Flush();
        Assert.Equal(2, navigating.Handle.Batches);
        Assert.Equal(1, other.Handle.Batches);
        navigating.Apply();
        Assert.Equal("https://app.invalid/now", navigating.Applier.Url);
        Assert.Throws<MirrorFormatException>(() => fanOut.Receive(navigating.Handle, MirrorEncoding.Close("no")));
    }

    private static byte[] Navigate(string url)
    {
        var writer = new MirrorWriter();
        writer.Begin(MirrorMessage.Navigate);
        writer.String(url);
        return writer.Message.ToArray();
    }

    /// <summary>A batch's calls for its receiver (focus, blur, scrolling into view), in order, as <c>"Focus ID FLAG"</c>, <c>"Blur ID"</c>; its records read past.</summary>
    internal static List<string> Calls(byte[] batch)
    {
        var calls = new List<string>();
        var reader = new MirrorReader(batch, out MirrorMessage kind);
        Assert.Equal(MirrorMessage.Batch, kind);
        reader.UInt();
        reader.Byte();
        while (!reader.End)
        {
            MirrorOp op = reader.Op();
            switch (op)
            {
                case MirrorOp.DefineName: reader.String(); break;
                case MirrorOp.CreateElement or MirrorOp.RemoveAttribute or MirrorOp.ChooseOption: reader.Id(); reader.Id(); break;
                case MirrorOp.CreateText or MirrorOp.CreateComment or MirrorOp.SetText or MirrorOp.SetValue: reader.Id(); reader.String(); break;
                case MirrorOp.Insert or MirrorOp.Select: reader.Id(); reader.Id(); reader.Id(); break;
                case MirrorOp.SetAttribute: reader.Id(); reader.Id(); reader.String(); break;
                case MirrorOp.Remove or MirrorOp.Check or MirrorOp.Uncheck or MirrorOp.Release or MirrorOp.Acknowledge or MirrorOp.Measure: reader.Id(); break;
                case MirrorOp.Location: reader.String(); reader.String(); break;
                case MirrorOp.Focus or MirrorOp.ScrollIntoView: calls.Add($"{op} {reader.Id()} {reader.Byte()}"); break;
                case MirrorOp.Blur: calls.Add($"{op} {reader.Id()}"); break;
                default: Assert.Fail($"an unknown record {op}"); break;
            }
        }
        return calls;
    }

    /// <summary>
    /// The app's focus, blur and scroll calls go to every viewer after the batch's records (Web-Mirror-Plan.md WM2), a
    /// joiner's too; one on an element out of the document by then is left out, and none is kept with no viewer.
    /// </summary>
    [Fact]
    public void TheAppsCallsFollowTheRecordsToEveryViewer()
    {
        Document document = MutationFeedTests.Parse();
        using var fanOut = new MirrorFanOut(document);
        fanOut.Focus(document.DocumentElement!, preventScroll: false);     // no viewer: not kept
        var first = new Viewer(fanOut);
        fanOut.Flush();
        Assert.Empty(Calls(first.Messages[^1]));

        Element body = document.DocumentElement!, field = document.CreateElement("input"), gone = document.CreateElement("p");
        body.AppendChild(field);
        body.AppendChild(gone);
        fanOut.Flush();
        body.RemoveChild(gone);
        var late = new Viewer(fanOut);
        fanOut.Focus(field, preventScroll: true);
        fanOut.Focus(gone, preventScroll: false);
        fanOut.ScrollIntoView(field, alignToTop: false);
        fanOut.Blur(field);
        fanOut.Flush();
        int id = field.FeedId;
        Assert.Equal([$"Focus {id} 1", $"ScrollIntoView {id} 0", $"Blur {id}"], Calls(first.Messages[^1]));
        Assert.Equal([$"Focus {id} 1", $"ScrollIntoView {id} 0", $"Blur {id}"], Calls(late.Messages[^1]));
        Assert.Equal(MirrorTests.Describe(document), first.Apply());
        Assert.Equal(MirrorTests.Describe(document), late.Apply());

        int sent = first.Messages.Count;
        fanOut.Flush();
        Assert.All(first.Messages.Skip(sent), message => Assert.Empty(Calls(message)));   // sent once
    }

    [Fact]
    public void WithNoViewerTheFeedIsOffAndAFlushDoesNothing()
    {
        Document document = MutationFeedTests.Parse();
        using var fanOut = new MirrorFanOut(document);
        fanOut.Flush();
        Assert.False(fanOut.Subscribed);
        Assert.Null(document.Feed);
        var viewer = new Viewer(fanOut);
        Assert.False(fanOut.Subscribed);                        // on at the next flush, not before
        fanOut.Flush();
        Assert.True(fanOut.Subscribed);
        fanOut.Remove(viewer.Handle);
        Assert.False(fanOut.Subscribed);
        Assert.Null(document.Feed);
        Assert.Equal(0, document.DocumentElement!.FeedId);
        for (int i = 0; i < 10; i++)
            fanOut.Flush();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            fanOut.Flush();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1, viewer.Handle.Batches);

        var again = new Viewer(fanOut);                         // the feed on again: a new connection from nothing
        fanOut.Flush();
        Assert.Equal(MirrorTests.Describe(document), again.Apply());
    }
}
