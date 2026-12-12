using BlazorNative.Dom;
using BlazorNative.Mirror;
using BlazorNative.Parsing;

namespace BlazorNative.Tests;

/// <summary>
/// The mirror and the applier on documents alone (Mirror-Plan.md N5; ER11–ER13, ER16, ER17, ER19): a guest document's
/// changes cross as bytes and apply to an equal nested document; events come back as data, stale ones dropped; declared
/// defaults are prevented in the host; the newer value wins and keeps the caret; a flooding guest is bounded and reported;
/// each end of a view's life; garbage and floods close the view alone.
/// </summary>
[Collection(TextPorts.Collection)]
public class MirrorTests
{
    private const string Guest = """
        <!DOCTYPE html>
        <html><head><style>
        html, body { margin: 0; }
        button { display: block; width: 100px; height: 40px; }
        input { display: block; width: 200px; }
        </style></head><body>
        <button id="b" onclick="">B</button>
        <input id="i" oninput="" />
        <p id="log"></p>
        </body></html>
        """;

    private static Document Parse(string markup)
    {
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, "guest.html", new AtomTable(), diagnostics);
        Assert.True(document != null, string.Join("\n", diagnostics));
        return document;
    }

    /// <summary>The document as <see cref="FeedReplica.Describe"/> gives it, without the event attributes, which the applier keeps as marks.</summary>
    internal static string Describe(Document document)
        => System.Text.RegularExpressions.Regex.Replace(FeedReplica.Describe(document), @" (on[a-z]+|__internal_(preventDefault|stopPropagation)_on[a-z]+)=""""", "");

    [Fact]
    public void RandomEditsCrossAsBytesToAnEqualDocument()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            Document document = MutationFeedTests.Parse();
            var editor = new MutationFeedTests.Editor(document, random);
            for (int i = random.Next(0, 3) * random.Next(0, 40); i > 0; i--)
                editor.Step();
            (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
            using var mirror = new MirrorGuest(document, guest);
            var applier = new MirrorApplier(host, TextPorts.Vendored);
            for (int step = 0; step < 300; step++)
            {
                editor.Step();
                if (random.Next(8) != 0)
                    continue;
                mirror.Flush();
                applier.Apply();
                string expected = Describe(document), actual = Describe(applier.Document);
                if (expected != actual)
                    Assert.Fail($"seed {seed}, step {step}: the nested document differs\nexpected:\n{expected}\nactual:\n{actual}");
            }
            Assert.NotEqual(document.Atoms, applier.Document.Atoms);
            applier.Close();
        }
    }

    [Fact]
    public void AVersionOutsideTheRangeIsRefusedWithAClearError()
    {
        byte[] message = [.. "BNMR"u8, 7, 0, 1, 0, 1, 0];
        var error = Assert.Throws<MirrorFormatException>(() => MirrorEncoding.KindOf(message));
        Assert.Equal("a mirror message of encoding version 7; this side reads versions 1 to 6", error.Message);
        Assert.Throws<MirrorFormatException>(() => MirrorEncoding.KindOf("<html>"u8));

        (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
        var applier = new MirrorApplier(host, TextPorts.Vendored);
        var troubles = new List<MirrorTrouble>();
        applier.Trouble += (_, trouble) => troubles.Add(trouble);
        guest.Send(message);
        applier.Apply();
        Assert.Equal(MirrorState.Closed, applier.State);
        Assert.Equal([MirrorTrouble.Refused], troubles);
        Assert.Equal("a batch was refused: a mirror message of encoding version 7; this side reads versions 1 to 6", applier.EndReason);
        Assert.Null(applier.Document);
    }

    /// <summary>A batch as a guest's would be, its records written by <paramref name="records"/>.</summary>
    private static byte[] Batch(Action<MirrorWriter> records)
    {
        var writer = new MirrorWriter();
        writer.Begin(MirrorMessage.Batch);
        writer.UInt(1);
        writer.Byte(0);
        records(writer);
        return writer.Message.ToArray();
    }

    private static void Define(MirrorWriter writer, string name)
    {
        writer.Op(MirrorOp.DefineName);
        writer.String(name);
    }

    private static void Create(MirrorWriter writer, uint id, int name)
    {
        writer.Op(MirrorOp.CreateElement);
        writer.UInt(id);
        writer.UInt(name);
    }

    /// <summary>
    /// Garbage from a guest (Tech-Debt W54, W55; os.net's Desktop-Plan DN1, DN2) closes its view and is reported, and
    /// <see cref="MirrorApplier.Apply"/> never throws: lengths and ids past <c>int.MaxValue</c>, ids never made, a reference
    /// node that is not the parent's child, names never defined, a record of another kind. The guest is told, the frame
    /// shows nothing, and the host's own focus stays.
    /// </summary>
    [Fact]
    public void GarbageFromAGuestClosesItsViewAndIsReportedNeverThrown()
    {
        var batches = new Dictionary<string, byte[]>
        {
            ["a string's length past int.MaxValue"] = Batch(w => { w.Op(MirrorOp.SetValue); w.UInt(1); w.UInt(0x80000000u); }),
            ["a string's length of uint.MaxValue"] = Batch(w => { w.Op(MirrorOp.SetValue); w.UInt(1); w.UInt(uint.MaxValue); }),
            ["an id past int.MaxValue"] = Batch(w => { Define(w, "div"); Create(w, 0x80000000u, 0); }),
            ["a value for an id never made"] = Batch(w => { w.Op(MirrorOp.SetValue); w.UInt(1_000_000); w.String("x"); }),
            ["a check of an id never made"] = Batch(w => { w.Op(MirrorOp.Check); w.UInt(1_000_000); }),
            ["an insert before a node not the parent's child"] = Batch(w =>
            {
                Define(w, "div");
                for (uint id = 900; id <= 902; id++)
                    Create(w, id, 0);
                w.Op(MirrorOp.Insert);
                w.UInt(900);
                w.UInt(901);
                w.UInt(902);
            }),
            ["a node inserted into itself"] = Batch(w => { Define(w, "div"); Create(w, 900, 0); w.Op(MirrorOp.Insert); w.UInt(900); w.UInt(900); w.UInt(0); }),
            ["a name never defined"] = Batch(w => Create(w, 900, 10_000)),
            ["an attribute on a text"] = Batch(w => { Define(w, "id"); w.Op(MirrorOp.CreateText); w.UInt(900); w.String("t"); w.Op(MirrorOp.SetAttribute); w.UInt(900); w.UInt(0); w.String("x"); }),
            ["a measure of an id never made"] = Batch(w => { w.Op(MirrorOp.Measure); w.UInt(1_000_000); }),
            ["a record of another kind"] = Batch(w => w.Byte(200)),
            ["a message of another kind"] = [.. "BNMR"u8, 4, 0, (byte)MirrorMessage.Frame, 0],
        };
        foreach ((string what, byte[] batch) in batches)
        {
            var host = new MirrorHost(before: """<button id="own">own</button>""");
            var guest = new Listening(host.GuestChannel);
            host.Settle(guest.Pump);
            host.Interaction.Focus(host.Document.GetElementById("own"), visible: true);
            var troubles = new List<MirrorTrouble>();
            host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
            host.GuestChannel.Send(batch);
            try
            {
                host.FrameUpdate();
            }
            catch (Exception e)
            {
                Assert.Fail($"{what}: {e.GetType().Name} escaped Apply: {e.Message}");
            }
            Assert.True(host.Applier.State == MirrorState.Closed, $"{what}: the view is {host.Applier.State}");
            Assert.True(troubles.SequenceEqual([MirrorTrouble.Refused]), $"{what}: reported {string.Join(", ", troubles)}");
            Assert.StartsWith("a batch was refused: ", host.Applier.EndReason);
            guest.Pump();
            Assert.True(guest.Mirror.Closed, what);
            Assert.Equal(host.Applier.EndReason, guest.Mirror.CloseReason);
            host.FrameUpdate();
            Assert.Null(host.View.Frames.ViewOf(host.Frame));
            Assert.Same(host.Document.GetElementById("own"), host.Interaction.Focused);
        }
    }

    /// <summary>
    /// What a guest may make is capped (Tech-Debt W56, Desktop-Plan DN3): an id past <see cref="MirrorApplier.MaxNodes"/>
    /// is refused before anything is allocated for it, and bytes queued past <see cref="MirrorApplier.MaxQueuedBytes"/> are
    /// refused as they are taken, whether the host draws (<see cref="MirrorApplier.Apply"/>) or not
    /// (<see cref="MirrorViews.Take"/>, a minimised or suspended host's pass).
    /// </summary>
    [Fact]
    public void WhatAGuestMayMakeAndQueueIsCapped()
    {
        (MirrorHost host, Listening guest) = Open();
        var troubles = new List<MirrorTrouble>();
        host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
        host.GuestChannel.Send(Batch(w => { Define(w, "div"); Create(w, 0x7FFFFFC0u, 0); }));
        long before = GC.GetAllocatedBytesForCurrentThread();
        host.FrameUpdate();
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20, $"{GC.GetAllocatedBytesForCurrentThread() - before} B allocated");
        Assert.Equal(MirrorState.Closed, host.Applier.State);
        Assert.Equal([MirrorTrouble.Refused], troubles);
        Assert.Equal($"a batch was refused: a batch makes node {0x7FFFFFC0}, past the most a view holds ({host.Applier.MaxNodes})", host.Applier.EndReason);

        (host, guest) = Open();
        troubles.Clear();
        host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
        host.Applier.MaxQueuedBytes = 256 << 10;
        var text = (TextNode)guest.Document.CreateText("");
        guest.Document.GetElementById("log").AppendChild(text);
        string big = new string('x', 20_000);
        for (int i = 0; i < 10; i++)
        {
            text.Data = big + i;
            guest.Mirror.Flush();
        }
        host.Views.Take();
        Assert.Equal(MirrorState.Open, host.Applier.State);
        Assert.Equal(10, host.Applier.QueuedBatches);
        for (int i = 0; i < 20; i++)
        {
            text.Data = big + i;
            guest.Mirror.Flush();
        }
        host.Views.Take();
        Assert.Equal(MirrorState.Closed, host.Applier.State);
        Assert.Equal([MirrorTrouble.Refused], troubles);
        Assert.Equal($"a batch was refused: the guest sent more than {256 << 10} B the host has not applied", host.Applier.EndReason);
        Assert.Equal(0, host.Applier.QueuedBytes);
    }

    /// <summary>
    /// A frame whose view stopped (Tech-Debt W56, Desktop-Plan DN3) is not opened again by the frame's next resolution, which
    /// would restart a guest that ends at once at the frame rate: it shows nothing until its <c>src</c> changes, or the host
    /// adds a view under its source again.
    /// </summary>
    [Fact]
    public void AFrameWhoseViewStoppedIsNotReopenedUntilAsked()
    {
        (MirrorHost host, Listening guest) = Open();
        int opened = 0;
        host.Views.Opening = _ => opened++;
        host.Applier.Trouble += (applier, _) => host.Views.Remove(MirrorHost.Source);
        guest.Mirror.Dispose();
        for (int i = 0; i < 5; i++)
            host.FrameUpdate();
        Assert.Equal(MirrorState.Ended, host.Applier.State);
        Assert.Equal(0, opened);
        Assert.Null(host.View.Frames.ViewOf(host.Frame));

        // Added again under its source: the frame shows the new view.
        (MirrorChannel hostEnd, MirrorChannel guestEnd) = MirrorChannel.CreatePair();
        var again = new MirrorApplier(hostEnd, TextPorts.Vendored);
        host.Views.Add(MirrorHost.Source, again);
        var second = new Listening(guestEnd);
        for (int i = 0; i < 10; i++)
        {
            host.FrameUpdate();
            second.Pump();
        }
        Assert.Same(again.View, host.View.Frames.ViewOf(host.Frame));

        // A src that changes resolves anew, through Opening.
        again.Close();
        host.Views.Remove(MirrorHost.Source);
        host.FrameUpdate();
        Assert.Equal(0, opened);
        host.Frame.SetAttribute("src", "/apps/other/");
        host.FrameUpdate();
        Assert.Equal(1, opened);
    }

    /// <summary>
    /// A guest answering every event, a little behind, under continuous input is not reported hung (Tech-Debt W58,
    /// Desktop-Plan DN5); one that answers nothing for the time is.
    /// </summary>
    [Fact]
    public void ContinuousInputAnsweredALittleBehindIsNotAHang()
    {
        (MirrorHost host, Listening guest) = Open();
        long now = 0;
        host.Applier.Clock = () => now;
        var troubles = new List<MirrorTrouble>();
        host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
        for (int i = 0; i < 200; i++)
        {
            now += 100;
            guest.Pump();                                                       // answers the click before this one
            host.Interaction.PointerDown(Interaction.PrimaryButton, 50, 20);
            host.Interaction.PointerUp(Interaction.PrimaryButton, 50, 20);
            host.FrameUpdate();
            Assert.True(host.Applier.EventsSent > host.Applier.EventsAnswered);
        }
        Assert.Empty(troubles);

        now += 4000;
        host.FrameUpdate();
        Assert.Empty(troubles);
        now += 2000;
        host.FrameUpdate();
        Assert.Equal([MirrorTrouble.Hung], troubles);
    }

    /// <summary>A guest of the page above with listeners of its own, and a log of what they saw.</summary>
    private sealed class Listening
    {
        public readonly Document Document = Parse(Guest);
        public readonly MirrorGuest Mirror;
        public readonly List<string> Seen = [];

        public Listening(MirrorChannel channel)
        {
            Mirror = new MirrorGuest(Document, channel);
            Document.GetElementById("b").AddEventListener(UiEventType.Click, e => Seen.Add($"click {e.X},{e.Y}"));
            Document.GetElementById("i").AddEventListener(UiEventType.Input, e => Seen.Add($"input {e.Target.Control.Value}"));
        }

        public bool Pump() => Mirror.Receive() > 0 | Mirror.Flush();
    }

    private static (MirrorHost Host, Listening Guest) Open()
    {
        var host = new MirrorHost();
        var guest = new Listening(host.GuestChannel);
        host.Settle(guest.Pump);
        Assert.NotNull(host.Applier.View);
        Assert.NotNull(host.Nested);
        return (host, guest);
    }

    [Fact]
    public void EventsCrossBackAndStaleOnesAreDropped()
    {
        (MirrorHost host, Listening guest) = Open();
        Assert.Equal(Describe(guest.Document), Describe(host.NestedDocument));
        Assert.Null(host.NestedDocument.GetElementById("b").GetAttribute("onclick"));        // a listener's mark, not an attribute

        host.Interaction.PointerMove(50, 20);
        host.Interaction.PointerDown(Interaction.PrimaryButton, 50, 20);
        host.Interaction.PointerUp(Interaction.PrimaryButton, 50, 20);
        host.Settle(guest.Pump);
        Assert.Equal(["click 50,20"], guest.Seen);

        // The guest removes the button; a click the host sends before it applies that batch names a released id.
        Element button = guest.Document.GetElementById("b");
        button.Parent.RemoveChild(button);
        guest.Mirror.Flush();
        host.Interaction.PointerDown(Interaction.PrimaryButton, 50, 20);
        host.Interaction.PointerUp(Interaction.PrimaryButton, 50, 20);
        guest.Pump();
        Assert.Equal(1, guest.Mirror.StaleEvents);
        Assert.Single(guest.Seen);
        host.Settle(guest.Pump);
        Assert.Null(host.NestedDocument.GetElementById("b"));
        Assert.Equal(Describe(guest.Document), Describe(host.NestedDocument));
    }

    [Fact]
    public void ADeclaredPreventDefaultActsInTheHostAtOnce()
    {
        (MirrorHost host, Listening guest) = Open();
        Element field = guest.Document.GetElementById("i");
        field.SetAttribute("onkeydown", "");
        field.SetAttribute("__internal_preventDefault_onkeydown", "");
        host.Settle(guest.Pump);
        Element nested = host.NestedDocument.GetElementById("i");
        host.Nested.Focus(nested, visible: true);
        host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, 'x');
        Assert.Equal("", nested.Control.Value);                                 // kept out before the guest saw anything

        field.RemoveAttribute("__internal_preventDefault_onkeydown");
        host.Settle(guest.Pump);
        host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, 'y');
        Assert.Equal("y", nested.Control.Value);
        host.Settle(guest.Pump);
        Assert.Equal("y", field.Control.Value);                                 // the input event carried it
        Assert.Contains("input y", guest.Seen);
    }

    [Fact]
    public void TypingWhileTheGuestRewritesTheValueKeepsTheCaretAndTheNewerValue()
    {
        (MirrorHost host, Listening guest) = Open();
        Element field = guest.Document.GetElementById("i");
        field.AddEventListener(UiEventType.Input, e => e.Target.Control.Value = e.Target.Control.Value.ToUpperInvariant());
        Element nested = host.NestedDocument.GetElementById("i");
        host.Nested.Focus(nested, visible: true);
        host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, 'a');
        host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, 'b');
        guest.Pump();                                                           // answers a and b: "AB"
        host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, 'c');           // typed before that answer arrives
        host.FrameUpdate();
        Assert.Equal("abc", nested.Control.Value);                              // the guest's "AB" is older than the c
        Assert.True(host.Applier.DroppedStates > 0);
        host.Settle(guest.Pump);
        Assert.Equal("ABC", nested.Control.Value);
        Assert.Equal((3, 3), (nested.Control.Anchor, nested.Control.Focus));

        host.Nested.Focus(nested, visible: true);
        nested.Control.SelectRange(1, 1);
        host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, 'x');            // "AxBC", the caret after x
        host.Settle(guest.Pump);
        Assert.Equal("AXBC", nested.Control.Value);
        Assert.Equal((2, 2), (nested.Control.Anchor, nested.Control.Focus));    // not moved to the end
        Assert.Equal("AXBC", field.Control.Value);
    }

    [Fact]
    public void AFloodingGuestIsBoundedPerFrameAndReported()
    {
        (MirrorHost host, Listening guest) = Open();
        host.Applier.MaxBytesPerFrame = 64 << 10;
        (host.Applier.FloodBytes, host.Applier.FloodFrames) = (256 << 10, 3);
        var troubles = new List<MirrorTrouble>();
        host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
        var text = (TextNode)guest.Document.CreateText("");
        guest.Document.GetElementById("log").AppendChild(text);
        string big = new string('x', 20_000);
        for (int i = 0; i < 200; i++)
        {
            text.Data = big + i;
            guest.Mirror.Flush();
        }
        int before = host.Applier.BatchesApplied;
        double worst = 0;
        for (int frame = 0; frame < 10; frame++)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            host.FrameUpdate();
            worst = Math.Max(worst, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.InRange(host.Applier.BatchesApplied - before, 1, 4 * (frame + 1));
        }
        Assert.Contains(MirrorTrouble.Flooding, troubles);
        Assert.True(worst < 50, $"a frame took {worst:F1} ms");
        host.Applier.Close("flooding");
        guest.Mirror.Receive();
        Assert.True(guest.Mirror.Closed);
        Assert.Equal("flooding", guest.Mirror.CloseReason);
    }

    [Fact]
    public void AViewEndsByEitherSideAndTheHostKeepsTheRest()
    {
        // The host closes: the guest is told; the frame shows nothing; the host's own button keeps its focus.
        var host = new MirrorHost(before: """<button id="own">own</button>""");
        var guest = new Listening(host.GuestChannel);
        host.Settle(guest.Pump);
        Element own = host.Document.GetElementById("own");
        host.Interaction.Focus(own, visible: true);
        host.Applier.Close();
        guest.Pump();
        Assert.True(guest.Mirror.Closed);
        host.FrameUpdate();
        Assert.Null(host.View.Frames.ViewOf(host.Frame));
        Assert.Same(own, host.Interaction.Focused);
        Assert.Null(host.Applier.Document);
        Assert.Equal(0, host.Applier.KnownNodes);

        // The guest closes, with its focus inside: the host is told, the focus leaves with the view.
        host = new MirrorHost();
        guest = new Listening(host.GuestChannel);
        host.Settle(guest.Pump);
        var troubles = new List<MirrorTrouble>();
        host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
        host.Nested.Focus(host.NestedDocument.GetElementById("i"), visible: true);
        Assert.Same(host.Frame, host.Interaction.Focused);
        guest.Mirror.Dispose();
        host.FrameUpdate();
        Assert.Equal(MirrorState.Ended, host.Applier.State);
        Assert.Equal("the guest closed", host.Applier.EndReason);
        Assert.Equal([MirrorTrouble.Ended], troubles);
        Assert.Null(host.Interaction.Focused);

        // The guest ends without a word: its end of the channel closes.
        host = new MirrorHost();
        guest = new Listening(host.GuestChannel);
        host.Settle(guest.Pump);
        host.GuestChannel.Close();
        host.FrameUpdate();
        Assert.Equal(MirrorState.Ended, host.Applier.State);
    }

    [Fact]
    public void AGuestThatStopsAnsweringIsReportedAndTheHostGoesOn()
    {
        (MirrorHost host, Listening guest) = Open();
        long now = 0;
        host.Applier.Clock = () => now;
        var troubles = new List<MirrorTrouble>();
        host.Applier.Trouble += (_, trouble) => troubles.Add(trouble);
        host.Interaction.PointerDown(Interaction.PrimaryButton, 50, 20);
        host.Interaction.PointerUp(Interaction.PrimaryButton, 50, 20);
        now = 1000;
        host.FrameUpdate();
        Assert.Empty(troubles);
        now = 6000;
        host.FrameUpdate();
        Assert.Equal([MirrorTrouble.Hung], troubles);
        guest.Pump();                                                           // it answers after all
        host.FrameUpdate();
        Assert.Equal(host.Applier.EventsSent, host.Applier.EventsAnswered);
        now = 20000;
        host.FrameUpdate();
        Assert.Single(troubles);
    }

    [Fact]
    public void AHostThatRestartsGetsTheWholeDocumentAgain()
    {
        (MirrorHost host, Listening guest) = Open();
        guest.Document.GetElementById("log").AppendChild(guest.Document.CreateText("before"));
        host.Settle(guest.Pump);
        host.Applier.Close("restarting");
        guest.Mirror.Receive();
        Assert.True(guest.Mirror.Closed);
        guest.Mirror.Dispose();

        var again = new MirrorHost();
        var mirror = new MirrorGuest(guest.Document, again.GuestChannel);
        guest.Document.GetElementById("log").AppendChild(guest.Document.CreateText(" after"));
        again.Settle(() => mirror.Receive() > 0 | mirror.Flush());
        Assert.Equal(Describe(guest.Document), Describe(again.NestedDocument));
        Assert.Equal("before after", again.NestedDocument.GetElementById("log").TextContent);
    }

    [Fact]
    public void AStyleTheGuestAddsLaterRestylesTheView()
    {
        (MirrorHost host, Listening guest) = Open();
        Element head = guest.Document.DocumentElement.FirstElementChild;
        Element style = guest.Document.CreateElement("style");
        style.AppendChild(guest.Document.CreateText("#log { width: 77px; }"));
        head.AppendChild(style);
        host.Settle(guest.Pump);
        Assert.Equal(77 * 64, host.Applier.View.Layout.BoxOf(host.NestedDocument.GetElementById("log")).Width);
    }

    [Fact]
    public void FocusAndMeasurementsGoThroughTheHost()
    {
        (MirrorHost host, Listening guest) = Open();
        Element field = guest.Document.GetElementById("i");
        Assert.False(guest.Mirror.TryGetBoundingClientRect(field, out _, out _, out _, out _));   // asked for: a frame late
        guest.Mirror.Focus(field);
        host.Settle(guest.Pump);
        Assert.Same(host.NestedDocument.GetElementById("i"), host.Interaction.InnermostFocused);
        Assert.True(guest.Mirror.TryGetBoundingClientRect(field, out float x, out float y, out float width, out _));
        Assert.Equal((0f, 40f), (x, y));
        Assert.True(width > 190, width.ToString());
        Assert.Equal((800f, 600f), (guest.Mirror.ViewportWidth, guest.Mirror.ViewportHeight));
    }

    // ---- frame documents a guest supplies (Mirror-Plan.md N10, Browser-Requirements.md WR44) ----

    private const string FrameGuest = """
        <!DOCTYPE html>
        <html><head><style>
        html, body { margin: 0; }
        iframe { display: block; border: 0; width: 400px; height: 300px; }
        </style></head><body><iframe id="f" src="page:1"></iframe></body></html>
        """;

    private const string PageAt = "https://pages.test/";

    private static readonly Dictionary<string, string> Pages = new Dictionary<string, string>
    {
        [PageAt + "page.css"] = "html, body { margin: 0; } p { margin: 0; height: 30px; } a { display: block; height: 20px; } img { display: block; }",
        [PageAt + "pic.svg"] = """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"><rect width="40" height="20" fill="red"/></svg>""",
    };

    private const string Page = """
        <!DOCTYPE html>
        <html><head><link rel="stylesheet" href="page.css" /></head>
        <body><p id="t" onclick="">One</p><a id="next" href="next.html">Next</a><img id="pic" src="pic.svg" /></body></html>
        """;

    /// <summary>A guest whose frame shows documents its resolver gives, each by the source it is asked for; the sources asked, in order.</summary>
    private sealed class FramingGuest
    {
        public readonly Document Document = Parse(FrameGuest);
        public readonly MirrorGuest Mirror;
        public readonly List<string> Asked = [];
        public readonly Dictionary<string, Document> Documents = [];
        public readonly MemoryResources Resources = new MemoryResources(Pages);
        public MirrorFrameResolver Nested;

        public FramingGuest(MirrorChannel channel, bool resolves = true)
        {
            Mirror = new MirrorGuest(Document, channel);
            if (resolves)
                Mirror.FrameResolver = Resolve;
        }

        /// <summary>The document a source names, made once: <c>page:N</c> the page above, a link's URL the page that link names.</summary>
        public Document For(string source)
        {
            if (!Documents.TryGetValue(source, out Document document))
                Documents[source] = document = Parse(source.EndsWith("next.html") ? "<!DOCTYPE html><html><head></head><body><p id=\"t\">Next page</p></body></html>" : Page);
            return document;
        }

        private MirrorFrameDocument Resolve(Element frame, string source)
        {
            Asked.Add(source);
            string location = source.StartsWith("page:") ? PageAt + "index.html" : source;
            return new MirrorFrameDocument(For(source), location, Resources) { FrameResolver = Nested };
        }

        public bool Pump() => Mirror.Receive() > 0 | Mirror.Flush();
    }

    private static (MirrorHost Host, FramingGuest Guest) OpenFraming(bool resolves = true)
    {
        var host = new MirrorHost();
        var guest = new FramingGuest(host.GuestChannel, resolves);
        host.Settle(guest.Pump);
        return (host, guest);
    }

    /// <summary>Host frames and guest pumps until <paramref name="done"/> (an image decoded on the pool takes its time), then settled.</summary>
    private static void SettleUntil(MirrorHost host, FramingGuest guest, Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > 10_000)
                Assert.Fail($"not within 10 s: {what}");
            host.FrameUpdate();
            guest.Pump();
            Thread.Sleep(1);
        }
        host.Settle(guest.Pump);
    }

    private static MirrorApplier FrameApplier(MirrorHost host) => Assert.Single(host.Applier.FrameDocuments);

    private static int HeightOf(MirrorApplier applier, string id) => applier.View.Layout.BoxOf(applier.Document.GetElementById(id)).Height / 64;

    [Fact]
    public void AGuestsFrameShowsTheDocumentItsResolverGivesStyledAndWithItsImage()
    {
        (MirrorHost host, FramingGuest guest) = OpenFraming();
        Assert.Equal(["page:1"], guest.Asked);
        MirrorApplier page = FrameApplier(host);
        Element frame = host.NestedDocument.GetElementById("f");
        Assert.Same(page.View, host.Applier.View.Frames.ViewOf(frame));
        Assert.Equal(Describe(guest.For("page:1")), Describe(page.Document));
        Assert.Equal(30, HeightOf(page, "t"));                                  // its linked sheet, pushed before its records
        SettleUntil(host, guest, () => HeightOf(page, "pic") == 20, "the image fetched and laid out");
        Assert.Equal(40, page.View.Layout.BoxOf(page.Document.GetElementById("pic")).Width / 64);
        Assert.True(page.Visible);

        // The guest keeps changing the document; the host follows.
        ((TextNode)guest.For("page:1").GetElementById("t").FirstChild).Data = "Two";
        host.Settle(guest.Pump);
        Assert.Equal("Two", page.Document.GetElementById("t").TextContent);
        Assert.Equal(Describe(guest.For("page:1")), Describe(page.Document));
        Assert.Equal(["page:1"], guest.Asked);
    }

    [Fact]
    public void EventsInAFrameDocumentReachTheGuestsDocument()
    {
        (MirrorHost host, FramingGuest guest) = OpenFraming();
        var seen = new List<string>();
        guest.For("page:1").GetElementById("t").AddEventListener(UiEventType.Click, e => seen.Add($"click {e.Target.GetAttribute("id")} {e.X},{e.Y}"));
        host.Interaction.PointerMove(10, 10);
        host.Interaction.PointerDown(Interaction.PrimaryButton, 10, 10);
        host.Interaction.PointerUp(Interaction.PrimaryButton, 10, 10);
        host.Settle(guest.Pump);
        Assert.Equal(["click t 10,10"], seen);
    }

    [Fact]
    public void ALinkFollowedInAFrameReachesTheGuestsResolverWhichShowsTheNextDocument()
    {
        (MirrorHost host, FramingGuest guest) = OpenFraming();
        MirrorApplier first = FrameApplier(host);
        host.Interaction.PointerMove(10, 40);                                   // the link, under the 30 px paragraph
        host.Interaction.PointerDown(Interaction.PrimaryButton, 10, 40);
        host.Interaction.PointerUp(Interaction.PrimaryButton, 10, 40);
        host.Settle(guest.Pump);
        Assert.Equal(["page:1", PageAt + "next.html"], guest.Asked);
        MirrorApplier next = FrameApplier(host);
        Assert.NotSame(first, next);
        Assert.Equal(MirrorState.Closed, first.State);
        Assert.Equal("Next page", next.Document.GetElementById("t").TextContent);
        Assert.Same(next.View, host.Applier.View.Frames.ViewOf(host.NestedDocument.GetElementById("f")));
        Assert.Equal("page:1", guest.Document.GetElementById("f").GetAttribute("src"));    // the frame's src stays, as a browser's
        Assert.Equal(1, guest.Mirror.FrameDocuments);
        MutationFeed.Subscribe(guest.For("page:1")).Dispose();                 // the first document's mirror let it go

        // A new src: the resolver is asked for it, and the frame shows what it gives.
        guest.Document.GetElementById("f").SetAttribute("src", "page:2");
        host.Settle(guest.Pump);
        Assert.Equal("page:2", guest.Asked[^1]);
        Assert.Equal(Describe(guest.For("page:2")), Describe(FrameApplier(host).Document));
        Assert.Equal(MirrorState.Closed, next.State);
    }

    [Fact]
    public void AResolverGivingTheSameDocumentKeepsItsLane()
    {
        (MirrorHost host, FramingGuest guest) = OpenFraming();
        MirrorApplier page = FrameApplier(host);
        guest.Mirror.FrameResolver = (frame, source) => new MirrorFrameDocument(guest.For("page:1"), PageAt + "index.html", guest.Resources);
        host.Interaction.PointerMove(10, 40);
        host.Interaction.PointerDown(Interaction.PrimaryButton, 10, 40);
        host.Interaction.PointerUp(Interaction.PrimaryButton, 10, 40);
        host.Settle(guest.Pump);
        Assert.Same(page, FrameApplier(host));
        Assert.Equal(MirrorState.Open, page.State);
        Assert.Same(page.View, host.Applier.View.Frames.ViewOf(host.NestedDocument.GetElementById("f")));
    }

    [Fact]
    public void AFrameDocumentsOwnFramesNest()
    {
        var host = new MirrorHost();
        var guest = new FramingGuest(host.GuestChannel);
        Document inner = Parse("<!DOCTYPE html><html><head></head><body><p id=\"deep\">Inner</p></body></html>");
        guest.Nested = (frame, source) => source == "inner.html" ? new MirrorFrameDocument(inner, PageAt + "inner.html", guest.Resources) : null;
        Element body = guest.For("page:1").GetElementById("t").Parent as Element;
        Element nested = guest.For("page:1").CreateElement("iframe");
        nested.SetAttribute("src", "inner.html");
        body.AppendChild(nested);
        host.Settle(guest.Pump);
        MirrorApplier page = FrameApplier(host);
        MirrorApplier deep = Assert.Single(page.FrameDocuments);
        Assert.Equal("Inner", deep.Document.GetElementById("deep").TextContent);
        Assert.True(deep.Visible);
    }

    [Fact]
    public void AGuestWithoutAResolverShowsNothingAndARemovedFrameClosesItsLane()
    {
        (MirrorHost host, FramingGuest guest) = OpenFraming(resolves: false);
        Assert.Empty(host.Applier.FrameDocuments);
        Assert.Null(host.Applier.View.Frames.ViewOf(host.NestedDocument.GetElementById("f")));

        (host, guest) = OpenFraming();
        MirrorApplier page = FrameApplier(host);
        Element frame = guest.Document.GetElementById("f");
        frame.Parent.RemoveChild(frame);
        host.Settle(guest.Pump);
        Assert.Empty(host.Applier.FrameDocuments);
        Assert.Equal(MirrorState.Closed, page.State);
        Assert.Equal(0, guest.Mirror.FrameDocuments);
        MutationFeed.Subscribe(guest.For("page:1")).Dispose();
    }

    [Fact]
    public void ClosingTheViewClosesItsFrameDocuments()
    {
        (MirrorHost host, FramingGuest guest) = OpenFraming();
        MirrorApplier page = FrameApplier(host);
        host.Applier.Close();
        guest.Pump();
        Assert.Equal(MirrorState.Closed, page.State);
        Assert.True(guest.Mirror.Closed);
        guest.Mirror.Dispose();
        MutationFeed.Subscribe(guest.For("page:1")).Dispose();
    }
}
