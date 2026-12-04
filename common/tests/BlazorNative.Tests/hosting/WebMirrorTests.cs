using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using BlazorNative.Tests.Components;
using BlazorNative.Text;
using BlazorNative.WebMirror;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.Tests;

/// <summary>
/// The web mirror (Web-Mirror-Plan.md WM1): a Blazor app registered with it serves its window document on the loopback;
/// viewers over real WebSockets get the document on joining and each change after, one mirror message per WebSocket
/// message, decoded here by the engine's applier; the server refuses what it must. Off screen at 800×600.
/// </summary>
[Collection(TextPorts.Collection)]
public class WebMirrorTests
{
    private const string HostPage = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <title>Hosted</title>
            <base href="/" />
            <style>#blazor-error-ui { display: none; }</style>
            <script type="importmap"></script>
        </head>
        <body>
            <div id="app"><div class="loading-progress-text">Loading</div></div>
            <script src="_framework/blazor.webassembly.js"></script>
        </body>
        </html>
        """;

    private const int Width = 800, Height = 600;

    /// <summary>The app with the mirror registered at its startup, driven as the host's loop drives it.</summary>
    private sealed class MirroredApp : IDisposable
    {
        public readonly BlazorNativeHost Host;
        public readonly WebMirrorService Mirror;
        public string Url;

        public MirroredApp(string start = "counter", Action<WebMirrorOptions> limits = null)
        {
            BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
            builder.HostPageMarkup = HostPage;
            builder.StartPath = start;
            builder.RootComponents.Add<HostedRoutes>("#app");
            builder.RootComponents.Add<HeadOutlet>("head::after");
            builder.Services.AddWebMirror(options =>
            {
                options.Address = IPAddress.Loopback;
                options.Started = url => Url = url;
                limits?.Invoke(options);
            });
            Host = builder.Build();
            var text = (TextPort)TextPorts.Vendored;
            Host.Start(text, new GlyphCache(text));
            Mirror = Host.Services.GetRequiredService<WebMirrorService>();
            for (int i = 0; i < 3; i++)
                Frame();                                        // settled: FocusOnNavigate's focus after the first layout
        }

        public Document Document => Host.Page.Document;

        public int Port => new Uri(Url).Port;

        /// <summary>A pass of the host's loop: its work, the viewers' events (the page's BeforeUpdate), the update, then the mirror (its AfterUpdate).</summary>
        public void Frame()
        {
            Host.Pump();
            Mirror.Receive();
            Host.Page.View.Update(Width, Height);
            Mirror.Flush();
        }

        public void Click(string id)
        {
            Layout.LayoutRect box = Host.Page.View.Layout.BoxOf(Document.GetElementById(id));
            int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
            Host.Page.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            Host.Page.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
        }

        public void Dispose() => Host.Dispose();
    }

    /// <summary>A viewer over a real WebSocket, its messages applied by the engine's applier to a document of its own.</summary>
    private sealed class SocketViewer : IDisposable
    {
        private readonly Action _frame;
        private readonly MirrorChannel _into;
        public readonly ClientWebSocket Socket = new ClientWebSocket();
        public readonly MirrorApplier Applier;

        public SocketViewer(MirroredApp app) : this(app.Port, app.Frame)
        {
        }

        /// <param name="frame">A pass of the app's loop.</param>
        /// <param name="framePath">The path a viewer's frame shows, for a view's mirror (Web-Mirror-Plan.md WM5); null for the viewer's page.</param>
        public SocketViewer(int port, Action frame, string framePath = null)
        {
            _frame = frame;
            (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
            (_into, Applier) = (guest, new MirrorApplier(host, TextPorts.Vendored));
            Socket.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
            string query = framePath == null ? "" : "?frame=" + Uri.EscapeDataString(framePath);
            Socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{MirrorHttpServer.SocketPath}{query}"), CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <summary>The next WebSocket message, the app's loop run until it comes: one whole mirror message.</summary>
        public byte[] Next()
        {
            Task<byte[]> receiving = Receive(Socket);
            var clock = Stopwatch.StartNew();
            while (!receiving.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                _frame();
                Thread.Sleep(2);
            }
            Assert.True(receiving.IsCompleted, "no message within 10 s");
            return receiving.Result;
        }

        /// <summary>The next message, applied; the viewer's document as text.</summary>
        public string Apply()
        {
            Send(Next());
            return MirrorTests.Describe(Applier.Document);
        }

        /// <summary>A message from the viewer to the app.</summary>
        public void Post(byte[] message)
            => Socket.SendAsync(message, WebSocketMessageType.Binary, true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

        public void Send(byte[] message)
        {
            Assert.Equal(MirrorMessage.Batch, MirrorEncoding.KindOf(message));
            _into.Send(message);
            Applier.Apply();
        }

        /// <summary>Messages applied as they come until <paramref name="done"/>, within 10 s.</summary>
        public void ApplyUntil(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "not within 10 s");
                Send(Next());
            }
        }

        /// <summary>What the applier sent for the events its document dispatched, forwarded to the app; how many messages.</summary>
        public int Forward()
        {
            int forwarded = 0;
            while (_into.TryReceive(out byte[] message))
            {
                Post(message);
                forwarded++;
            }
            return forwarded;
        }

        public void Dispose() => Socket.Dispose();
    }

    private static byte[] Wait(Task<byte[]> task) => task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

    private static async Task<byte[]> Receive(WebSocket socket)
    {
        var buffer = new byte[1 << 16];
        using var message = new MemoryStream();
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer, CancellationToken.None);
            if (part.MessageType == WebSocketMessageType.Close)
                return null;
            Assert.Equal(WebSocketMessageType.Binary, part.MessageType);
            message.Write(buffer, 0, part.Count);
        }
        while (!part.EndOfMessage);
        return message.ToArray();
    }

    [Fact]
    public void AViewerGetsTheDocumentAsItStandsThenEachChange()
    {
        using var app = new MirroredApp();
        Assert.Equal($"http://127.0.0.1:{app.Port}/", app.Url);
        using var viewer = new SocketViewer(app);
        Assert.Equal(MirrorTests.Describe(app.Document), viewer.Apply());
        Assert.Equal("https://blazor-native.invalid/counter", viewer.Applier.Url);
        Assert.Equal(1, app.Mirror.Viewers);

        app.Click("increment");
        Assert.Equal(MirrorTests.Describe(app.Document), viewer.Apply());
        Assert.Equal("Current count: 1", viewer.Applier.Document.GetElementById("count").TextContent);
    }

    [Fact]
    public void ALateViewerJoinsEqualAndBothFollowAfter()
    {
        using var app = new MirroredApp();
        using var first = new SocketViewer(app);
        first.Apply();
        app.Click("increment");
        first.Apply();

        using var late = new SocketViewer(app);
        Assert.Equal(MirrorTests.Describe(app.Document), late.Apply());
        Assert.Equal("Current count: 1", late.Applier.Document.GetElementById("count").TextContent);

        app.Click("increment");
        Assert.Equal(MirrorTests.Describe(app.Document), first.Apply());
        Assert.Equal(MirrorTests.Describe(app.Document), late.Apply());
        Assert.Equal("Current count: 2", late.Applier.Document.GetElementById("count").TextContent);
        Assert.Equal(2, app.Mirror.Viewers);
    }

    /// <summary>
    /// A viewer's click crosses as the encoding's event and runs the app's handler natively; the answer comes to every
    /// viewer, the clicker's after the acknowledgement of its event. One naming a node released since is dropped.
    /// </summary>
    [Fact]
    public void AViewersClickRunsTheAppsHandlerAndEveryViewerSeesIt()
    {
        using var app = new MirroredApp();
        using var clicker = new SocketViewer(app);
        using var other = new SocketViewer(app);
        clicker.Apply();
        other.Apply();
        int button = app.Document.GetElementById("increment").FeedId;
        clicker.Post(Click(seen: 1, sequence: 1, button));
        byte[] answer = clicker.Next();
        Assert.Contains((byte)32, answer.AsSpan(10, 2).ToArray());          // Acknowledge, before the records
        clicker.Send(answer);
        Assert.Equal("Current count: 1", app.Document.GetElementById("count").TextContent);
        Assert.Equal(MirrorTests.Describe(app.Document), MirrorTests.Describe(clicker.Applier.Document));
        Assert.Equal(MirrorTests.Describe(app.Document), other.Apply());

        clicker.Post(Click(seen: 1, sequence: 2, 99_999));
        clicker.Next();                                                     // its acknowledgement alone
        Assert.Equal("Current count: 1", app.Document.GetElementById("count").TextContent);
    }

    /// <summary>The viewer's messages applied until one carries calls for it (focus, blur, scrolling into view): those calls.</summary>
    private static List<string> NextCalls(SocketViewer viewer)
    {
        for (int i = 0; i < 10; i++)
        {
            byte[] message = viewer.Next();
            viewer.Send(message);
            if (MirrorFanOutTests.Calls(message) is { Count: > 0 } calls)
                return calls;
        }
        Assert.Fail("no calls in 10 messages");
        return null;
    }

    /// <summary>
    /// The app's calls go to every viewer (Web-Mirror-Plan.md WM2): Blazor's <c>FocusAsync</c>, the engine's scroll into view,
    /// and <c>FocusOnNavigate</c>'s focus of the heading after a viewer's navigation, without scrolling.
    /// </summary>
    [Fact]
    public void TheAppsFocusAndScrollCallsReachEveryViewer()
    {
        using var app = new MirroredApp("form");
        using var first = new SocketViewer(app);
        using var second = new SocketViewer(app);
        first.Apply();
        second.Apply();
        int name = app.Document.GetElementById("name").FeedId, far = app.Document.GetElementById("far").FeedId;
        app.Click("focus");
        Assert.Equal([$"Focus {name} 0"], NextCalls(first));
        Assert.Equal([$"Focus {name} 0"], NextCalls(second));
        Assert.Same(app.Document.GetElementById("name"), app.Host.Page.Interaction.Focused);

        app.Click("scroll");
        Assert.Equal([$"ScrollIntoView {far} 1"], NextCalls(first));
        Assert.Equal([$"ScrollIntoView {far} 1"], NextCalls(second));

        first.Post(Click(first.Applier.LastBatch, 1, app.Document.GetElementById("nav-counter").FeedId));     // the viewer follows a link
        List<string> calls = NextCalls(first);
        Element heading = app.Document.GetElementById("counter");
        Assert.Equal([$"Focus {heading.FeedId} 1"], calls);
        Assert.Equal("-1", heading.GetAttribute("tabindex"));
        Assert.Equal(MirrorTests.Describe(app.Document), MirrorTests.Describe(first.Applier.Document));
    }

    /// <summary>
    /// A viewer's typing reaches the app with its caret, and every other viewer with both; a details its browser opened is
    /// open natively and for the others, and the app's own opening and closing reaches every viewer.
    /// </summary>
    [Fact]
    public void AViewersControlStateReachesTheAppAndEveryViewer()
    {
        using var app = new MirroredApp("form");
        using var typist = new SocketViewer(app);
        using var other = new SocketViewer(app);
        typist.Apply();
        other.Apply();
        Element field = app.Document.GetElementById("name"), more = app.Document.GetElementById("more");
        typist.Post(Event(typist.Applier.LastBatch, 1, field.FeedId, "input", w =>
        {
            w.Byte(1);
            w.String("Jane Doe");
            w.UInt(8);
            w.UInt(4);
        }));
        typist.Apply();
        Assert.Equal(("Jane Doe", 8, 4), (field.Control.Value, field.Control.Anchor, field.Control.Focus));
        Assert.Equal("Jane Doe", app.Document.GetElementById("shown").TextContent);
        other.Apply();
        FormControl seen = other.Applier.Document.GetElementById("name").Control;
        Assert.Equal(("Jane Doe", 8, 4), (seen.Value, seen.Anchor, seen.Focus));

        typist.Post(Event(typist.Applier.LastBatch, 2, more.FeedId, "toggle", w =>
        {
            w.Byte(2);
            w.Byte(1);
        }));
        typist.Apply();
        Assert.Equal("", more.GetAttribute("open"));
        Assert.Equal(MirrorTests.Describe(app.Document), other.Apply());

        app.Click("toggle");                                    // the app's open: true, as the viewer left it
        app.Click("toggle");
        Assert.Null(more.GetAttribute("open"));
        Assert.Equal(MirrorTests.Describe(app.Document), other.Apply());
        Assert.Null(other.Applier.Document.GetElementById("more").GetAttribute("open"));
    }

    /// <summary>An events message of one primary click (or another <paramref name="type"/>) on <paramref name="target"/>, as the viewer's applier writes it.</summary>
    private static byte[] Click(int seen, int sequence, int target, string type = "click") => Event(seen, sequence, target, type);

    /// <summary>An events message of one event of <paramref name="type"/> on <paramref name="target"/>, with the target's state as <paramref name="state"/> writes it (none without).</summary>
    /// <param name="box">The target's box in the viewer (x, y, width, height), the point being (10, 10); null for none.</param>
    internal static byte[] Event(int seen, int sequence, int target, string type, Action<MirrorWriter> state = null, float[] box = null)
    {
        var writer = new MirrorWriter();
        writer.Begin(MirrorMessage.Events);
        writer.UInt(seen);
        writer.Op(MirrorOp.Event);
        writer.UInt(sequence);
        writer.UInt(target);
        writer.String(type);
        writer.Float(10);
        writer.Float(10);
        for (int i = 0; i < 4; i++)
            writer.Float(box?[i] ?? 0);                         // all 0: no box, the point as it is
        writer.Int(0);
        writer.Utf8([]);
        writer.UInt(0);
        writer.UInt(0);
        writer.Int(0);
        writer.Int(0);
        writer.Byte(0);
        if (state is null)
            writer.Byte(0);
        else
            state(writer);
        return writer.Message.ToArray();
    }

    /// <summary>A viewer's Navigate message, as the applier script sends it for Back and Forward.</summary>
    private static byte[] Navigate(string url)
    {
        var writer = new MirrorWriter();
        writer.Begin(MirrorMessage.Navigate);
        writer.String(url);
        return writer.Message.ToArray();
    }

    private const string App = "https://blazor-native.invalid/";

    /// <summary>
    /// The window's document carries what it listens to as event attributes (WM3), written for what rendered before the
    /// mirror was attached too: a viewer keeps them as marks and sends only what is listened to. The root listens to clicks
    /// (links), not to the history's keys, which a browser takes itself. The document as text leaves them out.
    /// </summary>
    [Fact]
    public void TheWindowsDocumentSaysWhatItListensToAndAViewerSendsOnlyThat()
    {
        using var app = new MirroredApp();
        Assert.Null(app.Document.GetElementById("increment").GetAttribute("onclick"));      // none until a viewer joins
        Assert.Null(app.Document.DocumentElement.GetAttribute("onclick"));
        using var viewer = new SocketViewer(app);
        viewer.Apply();
        Assert.Equal("", app.Document.GetElementById("increment").GetAttribute("onclick"));
        Assert.Equal("", app.Document.DocumentElement.GetAttribute("onclick"));
        Assert.Null(app.Document.DocumentElement.GetAttribute("onkeydown"));
        Assert.DoesNotContain("onclick", DomText.Of(app.Document));
        Element button = viewer.Applier.Document.GetElementById("increment");
        Assert.Null(button.GetAttribute("onclick"));

        var dispatcher = new EventDispatcher();
        dispatcher.Dispatch(UiEventType.PointerMove, button, 5, 5);
        dispatcher.Dispatch(UiEventType.Wheel, button, 5, 5, deltaY: 1);
        Assert.Equal(0, viewer.Forward());
        dispatcher.Dispatch(UiEventType.Click, button, 5, 5, Interaction.PrimaryButton);
        Assert.Equal(1, viewer.Forward());
        viewer.ApplyUntil(() => viewer.Applier.Document.GetElementById("count").TextContent == "Current count: 1");
        Assert.Equal("Current count: 1", app.Document.GetElementById("count").TextContent);
    }

    /// <summary>
    /// A component's <c>@onclick:preventDefault</c> reaches the viewer as a mark, which prevents the default there; a click
    /// on the held link runs its handler natively and navigates nowhere, and the held box stays unchecked on both sides.
    /// </summary>
    [Fact]
    public void AHeldLinkRunsItsHandlerAndNavigatesNowhere()
    {
        using var app = new MirroredApp("held");
        using var viewer = new SocketViewer(app);
        viewer.Apply();
        Element box = viewer.Applier.Document.GetElementById("held-box");
        Assert.False(new EventDispatcher().Dispatch(UiEventType.Click, box, 5, 5, Interaction.PrimaryButton));
        Assert.Equal(1, viewer.Forward());
        viewer.ApplyUntil(() => viewer.Applier.Document.GetElementById("held-clicks").TextContent == "1");

        viewer.Post(Click(viewer.Applier.LastBatch, 2, app.Document.GetElementById("held-link").FeedId));
        viewer.ApplyUntil(() => viewer.Applier.Document.GetElementById("held-clicks").TextContent == "2");
        for (int i = 0; i < 5; i++)
            app.Frame();
        Assert.Equal(App + "held", app.Host.Navigation.Address);
        Assert.False(app.Document.GetElementById("held-box").Control.Checked);
        Assert.False(box.Control.Checked);
    }

    /// <summary>
    /// A viewer's link moves the app; its Back and Forward (Navigate messages) step through the app's own history when
    /// the entry that way has that URL, else navigate there; a URL outside the app is dropped, and the viewer is still told
    /// where the app is. A click on a node the navigation removed is dropped.
    /// </summary>
    [Fact]
    public void AViewersLinkBackAndForwardMoveTheApp()
    {
        using var app = new MirroredApp();
        using var viewer = new SocketViewer(app);
        viewer.Apply();
        int button = app.Document.GetElementById("increment").FeedId;
        viewer.Post(Click(1, 1, app.Document.GetElementById("nav-home").FeedId));
        viewer.ApplyUntil(() => viewer.Applier.Url == App);
        Assert.NotNull(viewer.Applier.Document.GetElementById("home"));

        viewer.Post(Navigate(App + "counter"));
        viewer.ApplyUntil(() => viewer.Applier.Url == App + "counter");
        Assert.Equal((0, 2), (app.Host.Navigation.HistoryIndex, app.Host.Navigation.History.Count));
        viewer.Post(Navigate(App));
        viewer.ApplyUntil(() => viewer.Applier.Url == App);
        Assert.Equal((1, 2), (app.Host.Navigation.HistoryIndex, app.Host.Navigation.History.Count));

        string before = MirrorTests.Describe(app.Document);
        viewer.Post(Click(1, 2, button));
        viewer.Post(Navigate("https://elsewhere.invalid/"));
        viewer.ApplyUntil(() => viewer.Applier.EventsAnswered == 2);
        for (int i = 0; i < 5; i++)
            app.Frame();
        Assert.Equal(before, MirrorTests.Describe(app.Document));
        Assert.Equal((App, 2), (app.Host.Navigation.Address, app.Host.Navigation.History.Count));

        viewer.Post(Navigate(App + "weather"));
        viewer.ApplyUntil(() => viewer.Applier.Url == App + "weather");
        Assert.Equal((2, 3), (app.Host.Navigation.HistoryIndex, app.Host.Navigation.History.Count));
        viewer.ApplyUntil(() => MirrorTests.Describe(app.Document) == MirrorTests.Describe(viewer.Applier.Document));
    }

    /// <summary>
    /// A host's view mirrored to a viewer's frame (Web-Mirror-Plan.md WM5), over a connection of its own named by the
    /// frame's path: the frame gets the view's nested document, which now marks what its guest listens to; the frame's
    /// click reaches the guest, and its answer the frame; the host's frame moving to another route takes the guest and the
    /// frame there; the view closing closes the frame's connection. A frame of a path no view holds gets nothing.
    /// </summary>
    [Fact]
    public void AViewIsMirroredToAViewersFrameOverItsOwnConnection()
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.HostPageMarkup = """
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } iframe { display: block; border: 0; width: 800px; height: 600px; }</style></head>
            <body><iframe id="view" src="/apps/routes/counter"></iframe></body></html>
            """;
        builder.Views.Add("routes", _ =>
        {
            BlazorNativeHostBuilder guest = BlazorNativeHostBuilder.CreateDefault();
            guest.HostPageMarkup = HostPage;
            guest.RootComponents.Add<HostedRoutes>("#app");
            guest.RootComponents.Add<HeadOutlet>("head::after");
            using BlazorNativeHost app = guest.Build();
            return app.Run();
        });
        string url = null;
        builder.Services.AddWebMirror(options =>
        {
            options.Address = IPAddress.Loopback;
            options.Started = started => url = started;
        });
        using BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        void Frame()
        {
            host.Pump();
            host.Page.BeforeUpdate?.Invoke();
            host.Page.Refresh();
            host.Page.View.Update(Width, Height);
            host.Page.AfterUpdate?.Invoke();
        }
        var views = (BlazorNativeViews)host.Services.GetService(typeof(BlazorNativeViews));
        const string Routes = BlazorNativeHost.Origin + "apps/routes/";
        var clock = Stopwatch.StartNew();
        while (views["routes"] is not { Url: Routes + "counter" } || views["routes"].Applier.Document.GetElementById("increment") == null)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the view did not open");
            Frame();
            Thread.Sleep(5);
        }
        UiView view = views["routes"];
        int port = new Uri(url).Port;

        using var nowhere = new SocketViewer(port, Frame, "/apps/elsewhere/");
        Task<byte[]> nothing = Receive(nowhere.Socket);
        using var frame = new SocketViewer(port, Frame, "/apps/routes/counter");
        Assert.Equal(MirrorTests.Describe(view.Applier.Document), frame.Apply());
        Assert.Equal(Routes + "counter", frame.Applier.Url);
        Element increment = view.Applier.Document.GetElementById("increment");
        Assert.Equal("", increment.GetAttribute("onclick"));                // the marks its frame sends by, written once a frame asked
        Assert.Null(host.Page.Document.GetElementById("increment"));

        frame.Post(Click(1, 1, increment.FeedId));
        frame.ApplyUntil(() => frame.Applier.Document.GetElementById("count")?.TextContent == "Current count: 1");
        frame.ApplyUntil(() => MirrorTests.Describe(view.Applier.Document) == MirrorTests.Describe(frame.Applier.Document));
        Assert.Equal(1, frame.Applier.EventsAnswered);

        host.Page.Document.GetElementById("view").SetAttribute("src", "/apps/routes/");
        frame.ApplyUntil(() => frame.Applier.Url == Routes && frame.Applier.Document.GetElementById("home") != null);
        frame.ApplyUntil(() => MirrorTests.Describe(view.Applier.Document) == MirrorTests.Describe(frame.Applier.Document));
        Assert.False(nothing.IsCompleted, "a frame of a path no view holds was sent something");

        // Back at the counter: its new button marked as it arrives, and its click counts from the frame.
        host.Page.Document.GetElementById("view").SetAttribute("src", "/apps/routes/counter");
        frame.ApplyUntil(() => frame.Applier.Url == Routes + "counter" && frame.Applier.Document.GetElementById("increment") != null);
        increment = view.Applier.Document.GetElementById("increment");
        Assert.Equal("", increment.GetAttribute("onclick"));
        frame.Post(Click(frame.Applier.LastBatch, 2, increment.FeedId));
        frame.ApplyUntil(() => frame.Applier.Document.GetElementById("count")?.TextContent == "Current count: 1");

        view.Close();
        byte[] message;
        do
            message = frame.Next();
        while (message != null && MirrorEncoding.KindOf(message) == MirrorMessage.Batch);
        Assert.Equal(MirrorMessage.Close, MirrorEncoding.KindOf(message));
    }

    [Theory]
    [InlineData("/_blazor-native/mirror", null)]
    [InlineData("/_blazor-native/mirror?frame=%2Fapps%2Fcounter%2Fweather", "/apps/counter/weather")]
    [InlineData("/_blazor-native/mirror?x=1&frame=/apps/a/", "/apps/a/")]
    [InlineData("/_blazor-native/mirror?frame=%2Fapps%2F..%2Fsecret", null)]
    [InlineData("/_blazor-native/mirror?frame=apps", null)]
    public void AFramesPathIsReadFromItsSocketsQuery(string target, string path)
        => Assert.Equal(path, MirrorHttpServer.FrameOf(Request.Parse($"GET {target} HTTP/1.1")));

    /// <summary>An event of a type the engine does not raise is dropped; a malformed message closes its viewer's connection alone.</summary>
    [Fact]
    public void AnUnknownEventIsDroppedAndAMalformedMessageClosesOnlyItsViewer()
    {
        using var app = new MirroredApp();
        using var broken = new SocketViewer(app);
        using var other = new SocketViewer(app);
        broken.Apply();
        other.Apply();
        int button = app.Document.GetElementById("increment").FeedId;
        other.Post(Click(1, 1, button, "submit"));
        other.Next();                                                       // its acknowledgement alone
        Assert.Equal("Current count: 0", app.Document.GetElementById("count").TextContent);

        broken.Post([0x42, 0x4E, 0x4D, 0x52, 3, 0, (byte)MirrorMessage.Events, 0, 0x80]);
        Assert.Equal(MirrorMessage.Close, MirrorEncoding.KindOf(broken.Next()));

        // A Navigate of 13 bytes whose URL length is 0x80000000 (Tech-Debt W54, os.net's Desktop-Plan DN1): its viewer alone.
        using var overflowing = new SocketViewer(app);
        overflowing.Apply();
        overflowing.Post([0x42, 0x4E, 0x4D, 0x52, 4, 0, (byte)MirrorMessage.Navigate, 0, 0x80, 0x80, 0x80, 0x80, 0x08]);
        Assert.Equal(MirrorMessage.Close, MirrorEncoding.KindOf(overflowing.Next()));
        other.Post(Click(1, 2, button));
        other.ApplyUntil(() => other.Applier.Document.GetElementById("count").TextContent == "Current count: 1");
        Assert.Null(Wait(Receive(broken.Socket)));                          // then the WebSocket's close
        var clock = Stopwatch.StartNew();
        while (app.Mirror.Viewers > 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
            app.Frame();
        Assert.Equal(1, app.Mirror.Viewers);
    }

    [Fact]
    public void TheAppClosingTellsItsViewersAndTheFeedGoesOffWhenTheyLeave()
    {
        var app = new MirroredApp();
        var viewer = new SocketViewer(app);
        viewer.Apply();
        Assert.NotNull(app.Document.Feed);
        app.Mirror.Dispose();
        Assert.Null(app.Document.Feed);
        byte[] close = Wait(Receive(viewer.Socket));
        Assert.Equal(MirrorMessage.Close, MirrorEncoding.KindOf(close));
        Assert.Null(Wait(Receive(viewer.Socket)));                      // then the WebSocket's close
        viewer.Dispose();
        app.Dispose();

        using var again = new MirroredApp();
        var leaving = new SocketViewer(again);
        leaving.Apply();
        Wait(leaving.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ContinueWith(_ => (byte[])null));
        var clock = Stopwatch.StartNew();
        while (again.Mirror.Viewers > 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            again.Frame();
            Thread.Sleep(2);
        }
        Assert.Equal(0, again.Mirror.Viewers);
        Assert.Null(again.Document.Feed);
        leaving.Dispose();
    }

    [Fact]
    public void WithNoViewerTheMirrorCostsNoAllocationPerFrame()
    {
        using var app = new MirroredApp();
        Assert.Null(app.Document.Feed);
        for (int i = 0; i < 10; i++)
            app.Mirror.Flush();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            app.Mirror.Flush();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private const string UpgradeHeaders = "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n";

    /// <summary>A viewer that upgrades and then never reads, its receive window a few KB: a stalled tab.</summary>
    private static Socket Stalled(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        socket.Connect(IPAddress.Loopback, port);
        socket.Send(Encoding.ASCII.GetBytes(Get(port, MirrorHttpServer.SocketPath, extra: UpgradeHeaders + $"Origin: http://127.0.0.1:{port}\r\n")));
        var head = new byte[256];
        int read = socket.Receive(head);
        Assert.StartsWith("HTTP/1.1 101", Encoding.ASCII.GetString(head, 0, read));
        return socket;
    }

    /// <summary>Each frame's flood: <paramref name="count"/> elements' attribute rewritten with a KB of text.</summary>
    private static Action<int> Flood(MirroredApp app, int count)
    {
        Element body = app.Document.GetElementById("app")!.Parent as Element, flood = app.Document.CreateElement("div");
        body.AppendChild(flood);
        for (int i = 0; i < count; i++)
            flood.AppendChild(app.Document.CreateElement("span"));
        string kilobyte = new string('x', 1024);
        return frame =>
        {
            for (Element span = flood.FirstElementChild; span != null; span = span.NextElementSibling)
                span.SetAttribute("data-flood", kilobyte + frame);
        };
    }

    /// <summary>
    /// A stalled viewer under a flood (WM4): the app's frames never wait on it, its queue never passes the limit by more
    /// than a message, and once past it the viewer is dropped and its queue freed; a viewer reading beside it stays equal.
    /// </summary>
    [Fact]
    public void AStalledViewerNeitherBlocksTheAppNorGrowsPastItsLimit()
    {
        const int Limit = 256 << 10;
        using var app = new MirroredApp(limits: options => options.MaxQueuedBytes = Limit);
        using var reading = new SocketViewer(app);
        reading.Apply();
        var received = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        Task reader = Task.Run(async () =>
        {
            while (await Receive(reading.Socket) is { } message)
                received.Enqueue(message);
        });
        ViewerConnection[] before = app.Mirror.Server.Connections;
        using Socket stalled = Stalled(app.Port);
        while (app.Mirror.Viewers < 2)
            app.Frame();
        ViewerConnection connection = app.Mirror.Server.Connections.Except(before).Single();

        Action<int> flood = Flood(app, 32);
        long most = 0;
        double slowest = 0;
        int frames = 0;
        for (; frames < 4000 && connection.Ended == null; frames++)
        {
            flood(frames);
            long start = Stopwatch.GetTimestamp();
            app.Frame();
            slowest = Math.Max(slowest, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            most = Math.Max(most, connection.Queued);
            Assert.True(connection.Queued <= Limit + 64 * 1024, $"{connection.Queued} B queued");
        }
        Assert.NotNull(connection.Ended);
        Assert.Contains("not keeping up", connection.Ended);
        var clock = Stopwatch.StartNew();
        while (app.Mirror.Viewers > 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
            app.Frame();
        Assert.Equal(1, app.Mirror.Viewers);
        Assert.True(slowest < 250, $"a frame took {slowest} ms");
        Console.WriteLine($"WM4 stalled viewer: dropped after {frames} frames of ~33 KB, at most {most} B queued; slowest frame {slowest:F1} ms");

        while (MirrorTests.Describe(reading.Applier.Document) != MirrorTests.Describe(app.Document))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the reading viewer did not catch up");
            app.Frame();
            while (received.TryDequeue(out byte[] message))
                reading.Send(message);
        }
    }

    /// <summary>
    /// A viewer whose messages the app does not take (it does not draw: minimised, suspended) is closed once they pass the
    /// limit, not queued without bound (Tech-Debt W56, os.net's Desktop-Plan DN3); the app takes the rest and runs on.
    /// </summary>
    [Fact]
    public void AViewersMessagesTheAppDoesNotTakeAreBoundedByItsLimit()
    {
        const int Limit = 16 << 10;
        using var app = new MirroredApp(limits: options => options.MaxQueuedBytes = Limit);
        using var viewer = new SocketViewer(app);
        viewer.Apply();
        ViewerConnection connection = app.Mirror.Server.Connections.Single();
        int field = app.Document.GetElementById("increment").FeedId;
        string kilobytes = new string('x', 2048);
        for (int sequence = 1; sequence <= 20; sequence++)
        {
            try
            {
                viewer.Post(Event(1, sequence, field, "input", w =>
                {
                    w.Byte(1);
                    w.String(kilobytes);
                    w.UInt(0);
                    w.UInt(0);
                }));
            }
            catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException)
            {
                break;                                                      // closed by the server meanwhile
            }
        }
        var clock = Stopwatch.StartNew();
        while (connection.Ended == null && clock.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(5);
        Assert.Equal($"more than {Limit} B of its messages wait for the app", connection.Ended);
        Assert.InRange(connection.Unread, Limit - 4096, Limit);
        while (app.Mirror.Viewers > 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
            app.Frame();
        Assert.Equal(0, app.Mirror.Viewers);
        Assert.Equal(0, connection.Unread);
    }

    /// <summary>
    /// A viewer whose socket drops (WM4): the app lets it go, keeps changing, and the same viewer connecting again gets
    /// the document as it stands, equal, with where the app's history is.
    /// </summary>
    [Fact]
    public void AViewerConnectingAgainGetsAnEqualDocument()
    {
        using var app = new MirroredApp();
        var viewer = new SocketViewer(app);
        viewer.Apply();
        viewer.Socket.Abort();
        app.Click("increment");
        var clock = Stopwatch.StartNew();
        while (app.Mirror.Viewers > 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
            app.Frame();
        Assert.Equal(0, app.Mirror.Viewers);
        Assert.Null(app.Document.Feed);
        viewer.Dispose();
        app.Click("increment");
        app.Frame();

        using var again = new SocketViewer(app);
        Assert.Equal(MirrorTests.Describe(app.Document), again.Apply());
        Assert.Equal("Current count: 2", again.Applier.Document.GetElementById("count").TextContent);
        Assert.Equal((App + "counter", 0), (again.Applier.Url, again.Applier.HistoryIndex));
    }

    /// <summary>
    /// The limits close the offending connection alone (WM4): a viewer past the most allowed is refused (503), one sending
    /// too many messages a second or too large a message is closed with the reason, and the others' clicks still count.
    /// </summary>
    [Fact]
    public void LimitsCloseOnlyTheOffendingConnection()
    {
        using var app = new MirroredApp(limits: options =>
        {
            options.MaxViewers = 2;
            options.MaxMessagesPerSecond = 20;
            options.MaxMessageBytes = 4096;
        });
        int port = app.Port;
        using var flooding = new SocketViewer(app);
        using var other = new SocketViewer(app);
        flooding.Apply();
        other.Apply();
        int button = app.Document.GetElementById("increment").FeedId;
        string upgrade = Get(port, MirrorHttpServer.SocketPath, extra: UpgradeHeaders + $"Origin: http://127.0.0.1:{port}\r\n");
        Assert.Equal(503, Raw(port, upgrade).Status);

        for (int i = 1; i <= 30; i++)
            flooding.Post(Click(1, i, 99_999));
        Assert.Contains("more than 20 messages a second", CloseReason(flooding));
        other.Post(Click(1, 1, button));
        other.ApplyUntil(() => other.Applier.Document.GetElementById("count").TextContent == "Current count: 1");

        var clock = Stopwatch.StartNew();
        while (app.Mirror.Viewers > 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
            app.Frame();
        using var large = new SocketViewer(app);                // a place again
        large.Apply();
        large.Post(new byte[5000]);
        Assert.Contains("a message over 4096 B", CloseReason(large));
        other.Post(Click(other.Applier.LastBatch, 2, button));
        other.ApplyUntil(() => other.Applier.Document.GetElementById("count").TextContent == "Current count: 2");
    }

    /// <summary>The reason of the close message the viewer gets next, the batches before it read past.</summary>
    private static string CloseReason(SocketViewer viewer)
    {
        for (int i = 0; i < 50; i++)
        {
            byte[] message = viewer.Next();
            if (MirrorEncoding.KindOf(message) == MirrorMessage.Close)
            {
                var reader = new MirrorReader(message, out _);
                return reader.String();
            }
        }
        Assert.Fail("no close message in 50");
        return null;
    }

    /// <summary>
    /// The viewer's history follows the app's (WM4): each Location carries the app's history index, a push, a replace and
    /// a step alike; a Back the app answers later (a handler awaiting) is answered only once it settled, whether the app
    /// went or stayed, so the viewer is never told the old URL first. A fragment link moves the address and scrolls the
    /// viewer to its element.
    /// </summary>
    [Fact]
    public void TheViewersHistoryFollowsTheAppsAndAPendingBackIsAnsweredOnceSettled()
    {
        HostedPending.Answer = new TaskCompletionSource<bool>();
        using var app = new MirroredApp();
        using var viewer = new SocketViewer(app);
        viewer.Apply();
        Assert.Equal((App + "counter", 0), (viewer.Applier.Url, viewer.Applier.HistoryIndex));
        viewer.Post(Navigate(App + "pending"));
        viewer.ApplyUntil(() => viewer.Applier.Url == App + "pending");
        Assert.Equal(1, viewer.Applier.HistoryIndex);

        viewer.Post(Navigate(App + "counter"));                 // its Back, which the page's handler answers later
        Task<byte[]> next = Receive(viewer.Socket);
        for (int i = 0; i < 50; i++)
        {
            app.Frame();
            Thread.Sleep(2);
        }
        Assert.False(next.IsCompleted, "the viewer was told something while the app was still deciding");
        Assert.True(app.Host.Navigation.Navigating);
        HostedPending.Answer.SetResult(false);
        var clock = Stopwatch.StartNew();
        while (!next.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
            app.Frame();
        Assert.Equal(["Location " + App + "pending", "History 1"], MirrorFanOutTests.Locations(Wait(next)));
        viewer.Send(Wait(next));
        Assert.False(app.Host.Navigation.Navigating);

        HostedPending.Answer = new TaskCompletionSource<bool>();
        HostedPending.Answer.SetResult(true);
        viewer.Post(Navigate(App + "counter"));
        viewer.ApplyUntil(() => viewer.Applier.Url == App + "counter");
        Assert.Equal((0, 2), (viewer.Applier.HistoryIndex, app.Host.Navigation.History.Count));
    }

    /// <summary>
    /// A link to a fragment of the page clicked in a viewer (WM4): the app adds an entry and targets the element, the
    /// viewer's address shows the fragment with the app's history index, and the viewer is scrolled to the element.
    /// </summary>
    [Fact]
    public void AFragmentLinkMovesTheAddressAndScrollsTheViewer()
    {
        using var app = new MirroredApp("");
        using var viewer = new SocketViewer(app);
        viewer.Apply();
        Assert.Equal((App, 0), (viewer.Applier.Url, viewer.Applier.HistoryIndex));
        viewer.Post(Click(1, 1, app.Document.GetElementById("fragment").FeedId));
        var calls = new List<string>();
        for (int i = 0; i < 10 && (viewer.Applier.Url != App + "#end" || calls.Count == 0); i++)
        {
            byte[] message = viewer.Next();
            viewer.Send(message);
            calls.AddRange(MirrorFanOutTests.Calls(message));
        }
        Assert.Equal((App + "#end", 1), (viewer.Applier.Url, viewer.Applier.HistoryIndex));
        Assert.Equal([$"ScrollIntoView {app.Document.GetElementById("end").FeedId} 1"], calls);
    }

    /// <summary>A raw request's status line and headers, and its body.</summary>
    private static (int Status, string Head, string Body) Raw(int port, string request)
    {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using NetworkStream stream = client.GetStream();
        stream.ReadTimeout = 5000;
        stream.Write(Encoding.ASCII.GetBytes(request));
        var received = new MemoryStream();
        var buffer = new byte[4096];
        int end;
        while ((end = received.GetBuffer().AsSpan(0, (int)received.Length).IndexOf("\r\n\r\n"u8)) < 0)
        {
            int read = stream.Read(buffer);
            if (read == 0)
                break;
            received.Write(buffer, 0, read);
        }
        Assert.True(end >= 0, "no response head");
        string head = Encoding.ASCII.GetString(received.GetBuffer(), 0, end);
        int status = int.Parse(head.Split(' ')[1]);
        if (status == 101)
            return (status, head, "");
        int length = int.Parse(head.Split("\r\n").First(line => line.StartsWith("Content-Length:", StringComparison.Ordinal))["Content-Length:".Length..]);
        while (received.Length < end + 4 + length)
        {
            int read = stream.Read(buffer);
            if (read == 0)
                break;
            received.Write(buffer, 0, read);
        }
        return (status, head, Encoding.UTF8.GetString(received.GetBuffer(), end + 4, (int)received.Length - end - 4));
    }

    private static string Get(int port, string target, string host = null, string extra = "")
        => $"GET {target} HTTP/1.1\r\nHost: {host ?? $"127.0.0.1:{port}"}\r\n{extra}\r\n";

    [Fact]
    public void TheServerRefusesWhatItMust()
    {
        using var app = new MirroredApp();
        int port = app.Port;

        (int status, string head, string body) = Raw(port, Get(port, "/counter"));
        Assert.Equal(200, status);
        Assert.DoesNotContain("Set-Cookie", head);
        Assert.Contains("Content-Security-Policy: script-src 'self'", head);
        Assert.Contains("frame-ancestors 'self'", head);                 // a view's frame in the viewer's page (WM5), and nothing else
        Assert.Contains("<script src=\"/_content/BlazorNative.WebMirror/mirror.js\" defer></script>", body);
        Assert.DoesNotContain("blazor.webassembly.js", body);
        Assert.DoesNotContain("importmap", body);
        Assert.Equal(200, Raw(port, Get(port, "/_content/BlazorNative.WebMirror/mirror.js")).Status);
        // Any host name: whoever binds wider chooses who reaches it (user, 2026-12-04).
        Assert.Equal(200, Raw(port, Get(port, "/", host: $"192.0.2.1:{port}")).Status);

        // Leaving the app's files, however spelled.
        foreach (string path in (string[])["/../../etc/passwd", "/%2e%2e/%2e%2e/etc/passwd", "/..%2f..%2fetc%2fpasswd", "/css/..%5c..%5cpasswd", "/./index.html", "/a%00b"])
            Assert.Equal(400, Raw(port, Get(port, path)).Status);
        Assert.Equal(404, Raw(port, Get(port, "/no-such-sheet.css")).Status);
        Assert.Equal(400, Raw(port, Get(port, $"http://127.0.0.1:{port}/")).Status);
        Assert.Equal(405, Raw(port, $"POST / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 0\r\n\r\n").Status);
    }

    /// <summary>A WebSocket whose <c>Origin</c> is not <c>http://</c> and its <c>Host</c>: another site in a viewer's browser cannot drive the app.</summary>
    [Fact]
    public void TheWebSocketRefusesAnotherOrigin()
    {
        using var app = new MirroredApp();
        int port = app.Port;
        string upgrade = "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n";
        string socket = MirrorHttpServer.SocketPath;
        Assert.Equal(403, Raw(port, Get(port, socket, extra: upgrade + "Origin: http://attacker.example\r\n")).Status);
        Assert.Equal(403, Raw(port, Get(port, socket, extra: upgrade + $"Origin: http://localhost:{port}\r\n")).Status);
        Assert.Equal(403, Raw(port, Get(port, socket, extra: upgrade + $"Origin: https://127.0.0.1:{port}\r\n")).Status);
        Assert.Equal(403, Raw(port, Get(port, socket, extra: upgrade)).Status);
        Assert.Equal(403, Raw(port, $"GET {socket} HTTP/1.1\r\n{upgrade}Origin: http://\r\n\r\n").Status);
        (int status, string head, _) = Raw(port, Get(port, socket, extra: upgrade + $"Origin: http://127.0.0.1:{port}\r\n"));
        Assert.Equal(101, status);
        Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", head);    // RFC 6455 §1.3's example
        Assert.Equal(101, Raw(port, Get(port, socket, host: $"192.0.2.1:{port}", extra: upgrade + $"Origin: http://192.0.2.1:{port}\r\n")).Status);
    }

    [Fact]
    public void TheViewerPageIsTheHostPageWithoutScriptsAndWithTheApplier()
    {
        string page = ViewerPage.Of(HostPage, "/");
        Assert.DoesNotContain("blazor.webassembly.js", page);
        Assert.DoesNotContain("importmap", page);
        Assert.Contains("<title>Hosted</title>", page);
        Assert.Contains("<script src=\"/_content/BlazorNative.WebMirror/mirror.js\" defer></script></head>", page);
        Assert.Equal(1, page.Split("<script").Length - 1);

        string whole = ViewerPage.Of(null, "/tools/notes/");
        Assert.Contains("<base href=\"/tools/notes/\" />", whole);
        Assert.Contains("<script src=\"/tools/notes/_content/BlazorNative.WebMirror/mirror.js\" defer></script>", whole);
    }

    [Fact]
    public void TheDocumentAsTextQuotesAsJsonStringifyDoes()
    {
        Assert.Equal("\"a\\\"b\\\\c\\n\\t\\u0001é😀\\ud800<>&\"", DomText.Json(new StringBuilder(), "a\"b\\c\n\t\u0001é😀\ud800<>&").ToString());
        Document document = Parsing.MarkupParser.Parse("<!DOCTYPE html><html><head></head><body><p class=\"x\" title=\"a&quot;b\">One<!-- c --></p></body></html>", "t.html", new AtomTable(), new Diagnostics())!;
        Assert.Equal("<html>\n  <head>\n  <body>\n    <p class=\"x\" title=\"a\\\"b\">\n      \"One\"\n      <!--\" c \"-->\n", DomText.Of(document));
    }

    [Theory]
    [InlineData("on", true, null, 0)]
    [InlineData(" ON ", true, null, 0)]
    [InlineData("8123", true, null, 8123)]
    [InlineData("127.0.0.1:8123", true, "127.0.0.1", 8123)]
    [InlineData("0.0.0.0:0", true, "0.0.0.0", 0)]
    [InlineData("[::1]:8123", true, "::1", 8123)]
    [InlineData("[::]:8123", true, "::", 8123)]
    [InlineData("80", false, null, 0)]
    [InlineData("70000", false, null, 0)]
    [InlineData("::1:8123", false, null, 0)]
    [InlineData("[127.0.0.1]:8123", false, null, 0)]
    [InlineData("[::1]", false, null, 0)]
    [InlineData("example.org:8123", false, null, 0)]
    [InlineData("127.0.0.1:", false, null, 0)]
    [InlineData("yes", false, null, 0)]
    public void TheVariableNamesAnAddressAndPort(string value, bool valid, string address, int port)
    {
        Assert.Equal(valid, WebMirrorService.TryEndpointOf(value, out IPAddress parsed, out int parsedPort));
        Assert.Equal(address, parsed?.ToString());
        Assert.Equal(port, parsedPort);
    }

    /// <summary>Whoever runs an app that registers the mirror decides: the variable turns it off, or replaces what it names.</summary>
    [Theory]
    [InlineData(null, false, "127.0.0.1", 5000)]
    [InlineData("", false, "127.0.0.1", 5000)]
    [InlineData("off", true, null, 0)]
    [InlineData(" OFF ", true, null, 0)]
    [InlineData("0", true, null, 0)]
    [InlineData("no", true, null, 0)]
    [InlineData("on", false, "127.0.0.1", 5000)]
    [InlineData("8123", false, "127.0.0.1", 8123)]
    [InlineData("0.0.0.0:0", false, "0.0.0.0", 0)]
    [InlineData("[::]:8123", false, "::", 8123)]
    [InlineData("yes", false, "127.0.0.1", 5000)]
    public void TheVariableWinsOverTheStartupsOptions(string value, bool off, string address, int port)
    {
        (bool isOff, IPAddress endpoint, int endpointPort) = WebMirrorService.EndpointOf(value, new WebMirrorOptions { Address = IPAddress.Loopback, Port = 5000 });
        Assert.Equal(off, isOff);
        Assert.Equal(address, endpoint?.ToString());
        Assert.Equal(port, endpointPort);
    }

    /// <summary>A companion the app runs on without: a port it cannot listen on leaves the mirror off, not the app stopped.</summary>
    [Fact]
    public void APortTakenLeavesTheMirrorOffAndTheAppRunning()
    {
        var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        try
        {
            using var app = new MirroredApp(limits: options => options.Port = ((IPEndPoint)taken.LocalEndpoint).Port);
            Assert.Null(app.Url);
            Assert.Null(app.Mirror.Url);
            Assert.Empty(app.Mirror.Urls);
            Assert.Equal(0, app.Mirror.Viewers);
            Assert.NotNull(app.Document.GetElementById("increment"));
        }
        finally
        {
            taken.Stop();
        }
    }

    /// <summary>
    /// The server's start survives a runtime's networking (Tech-Debt W59, os.net's Desktop-Plan DN7): an interface listing
    /// that throws whatever it throws leaves the loopback's URL alone, and a dual-mode socket that cannot be made falls back
    /// to IPv4's any address.
    /// </summary>
    [Fact]
    public void AListingOrDualModeThatFailsStillServes()
    {
        Assert.Equal([IPAddress.Loopback], MirrorHttpServer.AddressesToOpen(IPAddress.Any, () => throw new InvalidOperationException("no listing here")));
        Assert.Equal([IPAddress.Loopback], MirrorHttpServer.AddressesToOpen(IPAddress.IPv6Any, () => throw new NullReferenceException()));
        Assert.Contains(IPAddress.Loopback, MirrorHttpServer.AddressesToOpen(IPAddress.Any, null));

        TcpListener listener = MirrorHttpServer.Listen(null, 0, _ => throw new PlatformNotSupportedException("no dual mode"));
        try
        {
            Assert.Equal(IPAddress.Any, ((IPEndPoint)listener.LocalEndpoint).Address);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// One failed accept does not end the server (Tech-Debt W57, os.net's Desktop-Plan DN4): a connection reset before it
    /// was taken, or a passing lack of descriptors, and the next connection is served.
    /// </summary>
    [Fact]
    public void AFailedAcceptLeavesTheServerAccepting()
    {
        using var stopping = new CancellationTokenSource();
        int calls = 0;
        var served = new List<TcpClient>();
        var failures = new List<SocketError>();
        using var client = new TcpClient();
        Task loop = MirrorHttpServer.AcceptLoop(async cancel =>
        {
            switch (++calls)
            {
                case 1:
                    throw new SocketException((int)SocketError.ConnectionReset);
                case 2:
                    throw new SocketException((int)SocketError.TooManyOpenSockets);
                case 3:
                    return client;
                default:
                    await Task.Delay(Timeout.Infinite, cancel);
                    return null;
            }
        }, served.Add, e => failures.Add(e.SocketErrorCode), stopping.Token);
        var clock = Stopwatch.StartNew();
        while (served.Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(5);
        Assert.Equal([client], served);
        Assert.Equal([SocketError.ConnectionReset, SocketError.TooManyOpenSockets], failures);
        Assert.False(loop.IsCompleted);
        stopping.Cancel();
        Assert.True(((IAsyncResult)loop).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)), "the loop did not stop");
    }

    /// <summary>A stream whose writes never complete: a client that sends its request and never reads.</summary>
    private sealed class NeverRead : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default)
            => await Task.Delay(Timeout.Infinite, cancel);
    }

    /// <summary>
    /// A response is written within the request's timeout (Tech-Debt W57, os.net's Desktop-Plan DN4), so clients that never
    /// read cannot hold every request slot.
    /// </summary>
    [Fact]
    public void AResponseNobodyReadsTimesOut()
    {
        Response response = Response.Ok("text/plain; charset=utf-8", new byte[1 << 20]);
        var clock = Stopwatch.StartNew();
        Task writing = MirrorHttpServer.Write(new NeverRead(), response, body: true, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.True(((IAsyncResult)writing).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)), "the write did not end");
        Assert.True(writing.IsCanceled || writing.Exception?.InnerException is OperationCanceledException, $"{writing.Status}");
        Assert.InRange(clock.ElapsedMilliseconds, 150, 5000);
    }

    /// <summary>
    /// The URLs follow the machine's addresses (os.net's desktop starts before DHCP answers, and its mirror listed the
    /// loopback alone for good): an address that comes after the start is listed after the next update, and
    /// <see cref="WebMirrorService.Changed"/> raised once.
    /// </summary>
    [Fact]
    public void TheUrlsFollowAnAddressThatComesAfterTheStart()
    {
        IPAddress[] machine = [];
        using var app = new MirroredApp(limits: options => (options.Address, options.MachineAddresses) = (null, () => machine));
        Assert.Equal([app.Url], app.Mirror.Urls);
        int changed = 0;
        app.Mirror.Changed += () => changed++;

        machine = [IPAddress.Parse("192.0.2.7")];
        app.Mirror.Server.RefreshUrls();                       // as the network's change event, or the poll, calls it
        app.Frame();
        Assert.Equal(1, changed);
        Assert.Equal([app.Url, $"http://192.0.2.7:{app.Port}{new Uri(app.Url).AbsolutePath}"], app.Mirror.Urls);
        app.Mirror.Server.RefreshUrls();
        app.Frame();
        Assert.Equal(1, changed);

        machine = [];
        app.Mirror.Server.RefreshUrls();
        app.Frame();
        Assert.Equal(2, changed);
        Assert.Equal([app.Url], app.Mirror.Urls);
    }

    /// <summary>Where the runtime raises no network change event (subscribing fails, however it fails), the addresses are polled.</summary>
    [Fact]
    public void AddressesArePolledWhereNoChangeEventIsRaised()
    {
        int calls = 0;
        using (MirrorHttpServer.FollowAddresses(() => Interlocked.Increment(ref calls), TimeSpan.FromMilliseconds(20), _ => throw new EntryPointNotFoundException("no listener")))
        {
            var clock = Stopwatch.StartNew();
            while (Volatile.Read(ref calls) < 2 && clock.Elapsed < TimeSpan.FromSeconds(10))
                Thread.Sleep(5);
            Assert.True(Volatile.Read(ref calls) >= 2, "the listing was not polled");
        }

        System.Net.NetworkInformation.NetworkAddressChangedEventHandler subscribed = null;
        bool unsubscribed = false;
        calls = 0;
        using (MirrorHttpServer.FollowAddresses(() => calls++, TimeSpan.FromMilliseconds(20), handler => { subscribed = handler; return () => unsubscribed = true; }))
        {
            Thread.Sleep(100);
            Assert.Equal(0, calls);                             // not polled
            subscribed!(null, EventArgs.Empty);
            Assert.Equal(1, calls);
        }
        Assert.True(unsubscribed);
    }

    [Fact]
    public void TheMirrorSaysWhereItServesAndWhenItsViewersChange()
    {
        using var app = new MirroredApp();
        Assert.Equal(new[] { app.Url }, app.Mirror.Urls);
        Assert.Null(app.Mirror.WebAppUrl);
        var seen = new List<int>();
        app.Mirror.Changed += () => seen.Add(app.Mirror.Viewers);
        app.Frame();
        Assert.Empty(seen);

        using (var viewer = new SocketViewer(app))
        {
            viewer.Apply();
            Assert.Equal(new[] { 1 }, seen);
            app.Frame();
            Assert.Equal(new[] { 1 }, seen);
            Wait(viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ContinueWith(_ => (byte[])null));
        }
        var clock = Stopwatch.StartNew();
        while (app.Mirror.Viewers > 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            app.Frame();
            Thread.Sleep(2);
        }
        Assert.Equal(new[] { 1, 0 }, seen);
    }

    /// <summary>
    /// A published WebAssembly build served beside the mirror (<see cref="WebMirrorOptions.WebAppFolder"/>): its files
    /// read-only under its path with no policy of the mirror's, its host page's base made that path, its routes the host
    /// page; the app's own pages and files as before.
    /// </summary>
    [Fact]
    public void AWebAppIsServedBesideTheMirror()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bn-web-app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "_framework"));
        File.WriteAllText(Path.Combine(folder, "index.html"), "<!DOCTYPE html><html><head><base href=\"/\" /></head><body><div id=\"app\"></div><script src=\"_framework/blazor.webassembly.js\"></script></body></html>");
        File.WriteAllBytes(Path.Combine(folder, "_framework", "dotnet.native.wasm"), [0, 0x61, 0x73, 0x6d]);
        try
        {
            using var app = new MirroredApp(limits: options => options.WebAppFolder = folder);
            int port = app.Port;
            Assert.Equal($"http://127.0.0.1:{port}/web/", app.Mirror.WebAppUrl);

            (int status, string head, string body) = Raw(port, Get(port, "/web"));
            Assert.Equal(301, status);
            Assert.Contains("Location: /web/", head);
            foreach (string page in (string[])["/web/", "/web/counter", "/web/index.html"])
            {
                (status, head, body) = Raw(port, Get(port, page));
                Assert.Equal(200, status);
                Assert.Contains("Content-Type: text/html; charset=utf-8", head);
                Assert.DoesNotContain("Content-Security-Policy", head);
                Assert.Contains("<base href=\"/web/\" />", body);
                Assert.Contains("_framework/blazor.webassembly.js", body);
            }
            (status, head, _) = Raw(port, Get(port, "/web/_framework/dotnet.native.wasm"));
            Assert.Equal(200, status);
            Assert.Contains("Content-Type: application/wasm", head);
            Assert.Equal(404, Raw(port, Get(port, "/web/_framework/missing.js")).Status);
            Assert.Equal(400, Raw(port, Get(port, "/web/%2e%2e/%2e%2e/etc/passwd")).Status);
            Assert.Equal(404, Raw(port, Get(port, "/web//tmp/elsewhere.txt")).Status);

            (status, _, body) = Raw(port, Get(port, "/"));
            Assert.Equal(200, status);
            Assert.Contains("mirror.js", body);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
