using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Mirror;

namespace BlazorNative.WebMirror;

/// <summary>
/// A native app's window document, live in browsers (Web-Mirror-Plan.md WM1): a server, on every interface unless
/// <see cref="WebMirrorOptions.Address"/> says otherwise, serves the viewer page and a WebSocket per viewer; each viewer gets the document as it stands when it joins, then
/// every change after a settled render, control state included, applied in its browser by the applier script; the app's
/// focus and scroll calls are repeated in each viewer (WM2). A viewer's events come back where the document listens,
/// with the target's control state, and are dispatched natively before the next update; its Back and Forward navigate
/// the app (WM3). A shell's views, frames whose documents are other apps (Mirror-Plan.md N6), are each mirrored to the
/// viewers' frames that show them, over a connection of their own (<see cref="FrameMirror"/>, WM5).
/// </summary>
/// <remarks>
/// <para>
/// Started by <see cref="WebMirrorServices.AddWebMirror"/>, or by <c>BLAZOR_NATIVE_WEB_MIRROR</c> for an app that does not
/// register it (<c>on</c>, a port, or <c>address:port</c>); for one that does, the variable's <c>off</c>, port or address
/// wins over its options. With no viewer it costs one check after each update, and the document's feed is
/// off; from the first viewer's join on, the app writes its elements' event attributes into the document
/// (<see cref="UiAppPage.MarkEvents"/>), one attribute per handler and flag as they render, and they stay after the last
/// viewer leaves.
/// </para>
/// <para>
/// The UI thread owns the document and the fan-out: viewers join and leave on the server's threads and are taken in after
/// the page's next update (<see cref="UiPage.AfterUpdate"/>), which a join wakes. Messages go to each viewer's queue and
/// its own sending task, so a slow or gone viewer never blocks the app; the queue is bounded, and a viewer too far behind
/// is dropped and reconnects for a fresh snapshot (WM4, <see cref="WebMirrorOptions.MaxQueuedBytes"/>).
/// </para>
/// </remarks>
public sealed class WebMirrorService : IUiPageCompanion
{
    /// <summary>The variable that names a file the document is written to as text after each batch the viewers are sent (the web mirror's proof, <c>hosting-templates.cs</c>).</summary>
    internal const string DomVariable = "BLAZOR_NATIVE_WEB_MIRROR_DOM";

    private readonly WebMirrorOptions _options;
    private readonly ConcurrentQueue<ViewerConnection> _joins = new ConcurrentQueue<ViewerConnection>(), _leaves = new ConcurrentQueue<ViewerConnection>();
    private readonly ConcurrentQueue<(ViewerConnection, byte[])> _events = new ConcurrentQueue<(ViewerConnection, byte[])>();
    private UiAppPage _app;
    private MirrorFanOut _fanOut;
    private MirrorHttpServer _server;
    private readonly List<ViewerConnection> _waiting = new List<ViewerConnection>();   // frames whose view is not open
    private readonly List<FrameMirror> _frames = new List<FrameMirror>();
    private string _domFile, _domWritten;
    private int _viewers;
    private bool _eventsMarked, _disposed;

    private const string Variable = "BLAZOR_NATIVE_WEB_MIRROR";

    /// <summary>The mirror as <c>BLAZOR_NATIVE_WEB_MIRROR</c> asks for it: <c>on</c>, a port, or <c>address:port</c> (<c>[address]:port</c> for IPv6).</summary>
    public WebMirrorService() : this(new WebMirrorOptions())
    {
    }

    /// <summary>The mirror with <paramref name="options"/>, unless <c>BLAZOR_NATIVE_WEB_MIRROR</c> says otherwise (<see cref="WebMirrorServices"/>).</summary>
    public WebMirrorService(WebMirrorOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        (_off, _address, _port) = EndpointOf(Environment.GetEnvironmentVariable(Variable), options);
    }

    private readonly bool _off;
    private readonly IPAddress _address;
    private readonly int _port;

    /// <summary>The viewers' URL once attached: the app's base on the server, the loopback's when bound to every interface; null while it serves nothing.</summary>
    public string Url { get; private set; }

    /// <summary>
    /// Every URL a viewer can open once attached (<see cref="Url"/> first; bound to every interface, this machine's other
    /// IPv4 addresses too, followed as they change: an address that comes after the start is listed after the next update,
    /// and <see cref="Changed"/> raised); empty while it serves nothing.
    /// </summary>
    public IReadOnlyList<string> Urls { get; private set; } = [];

    /// <summary>The URL of <see cref="WebMirrorOptions.WebAppFolder"/> beside <see cref="Url"/>; null when none is served.</summary>
    public string WebAppUrl { get; private set; }

    /// <summary>The viewers connected now, as of the last update.</summary>
    public int Viewers => _viewers;

    /// <summary>Raised on the UI thread once the mirror serves (<see cref="Urls"/>), after each update in which <see cref="Viewers"/> changed, and when <see cref="Urls"/> changed.</summary>
    public event Action Changed;

    /// <summary>The fan-out, for measuring; null before <see cref="Attach"/>.</summary>
    internal MirrorFanOut FanOut => _fanOut;

    internal MirrorHttpServer Server => _server;

    /// <summary>The variable over <paramref name="options"/>: off, or the address and port it names in place of theirs.</summary>
    internal static (bool Off, IPAddress Address, int Port) EndpointOf(string value, WebMirrorOptions options)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (false, options.Address, options.Port);
        if (value.Trim().ToLowerInvariant() is "0" or "off" or "false" or "no")
            return (true, null, 0);
        if (!TryEndpointOf(value, out IPAddress address, out int port))
        {
            Console.WriteLine($"{Variable}={value} is not on, off, a port from 1024, or address:port ([address]:port for IPv6): serving as the app's startup says");
            return (false, options.Address, options.Port);
        }
        bool on = value.Trim().Equals("on", StringComparison.OrdinalIgnoreCase);
        return (false, address ?? options.Address, on ? options.Port : port);
    }

    /// <summary>
    /// The variable's value as an address and port: <c>on</c> (every interface, a free port), a port, or
    /// <c>address:port</c>, an IPv6 address in brackets; a port is 0 (a free one) or from 1024 to 65535. False, with null
    /// and 0, for anything else.
    /// </summary>
    internal static bool TryEndpointOf(string value, out IPAddress address, out int port)
    {
        (address, port) = (null, 0);
        value = value?.Trim() ?? "";
        if (value.Equals("on", StringComparison.OrdinalIgnoreCase))
            return true;
        int colon = value.LastIndexOf(':');
        IPAddress named = null;
        if (colon >= 0)
        {
            string host = value[..colon];
            bool bracketed = host.Length > 2 && host[0] == '[' && host[^1] == ']';
            if (!IPAddress.TryParse(bracketed ? host[1..^1] : host, out named) || bracketed != (named.AddressFamily == AddressFamily.InterNetworkV6))
                return false;
        }
        if (!int.TryParse(value.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is not (0 or >= 1024 and <= 65535))
            return false;
        (address, port) = (named, number);
        return true;
    }

    public void Attach(UiAppPage app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (_app != null)
            throw new InvalidOperationException("the web mirror is attached to a page already");
        _app = app;
        if (_off)
        {
            Console.WriteLine($"{app.Name}: web mirror off ({Variable}={Environment.GetEnvironmentVariable(Variable)})");
            return;
        }
        try
        {
            _server = new MirrorHttpServer(app, _options, _address, _port, Joined, Left, Received);
        }
        catch (Exception e) when (e is SocketException or PlatformNotSupportedException)
        {
            // A companion: the app runs on without it (the port taken, a runtime without sockets).
            Console.WriteLine($"{app.Name}: web mirror off: it could not listen on {_address?.ToString() ?? "every interface"} port {_port}: {e.Message}");
            return;
        }
        _fanOut = new MirrorFanOut(app.Page.Document) { View = app.Page.View };
        _fanOut.NavigationRequested += url => _app.Navigate?.Invoke(url);
        _domFile = Environment.GetEnvironmentVariable(DomVariable) is { Length: > 0 } dom ? Path.GetFullPath(dom) : null;
        app.Page.BeforeUpdate += Receive;
        app.Page.AfterUpdate += Flush;
        app.Page.Interaction.Called += Called;
        Urls = _server.Urls;
        Url = Urls[0];
        if (_server.WebAppPath != null)
            WebAppUrl = new Uri(new Uri(Url), _server.WebAppPath).AbsoluteUri;
        _server.UrlsChanged += UrlsChanged;
        if (_options.Started != null)
            _options.Started(Url);
        else
        {
            Announce();
            if (WebAppUrl != null)
                Console.WriteLine($"{app.Name}: the WebAssembly build at {WebAppUrl}");
        }
        Changed?.Invoke();
    }

    private void Announce()
        => Console.WriteLine($"{_app.Name}: web mirror at {string.Join(" and ", Urls)} (no authentication: anyone who can reach port {_server.Port} can see and drive the app)");

    private int _urlsChanged;

    private void UrlsChanged()
    {
        Volatile.Write(ref _urlsChanged, 1);
        _app.Page.Wake();
    }

    /// <summary>On the UI thread: the server's new <see cref="Urls"/> taken, the line printed again where the start printed it, <see cref="Changed"/> raised.</summary>
    private void TakeUrls()
    {
        if (Interlocked.Exchange(ref _urlsChanged, 0) == 0)
            return;
        IReadOnlyList<string> urls = _server.Urls;
        if (urls.SequenceEqual(Urls))
            return;
        Urls = urls;
        if (_options.Started == null)
            Announce();
        Changed?.Invoke();
    }

    private void Joined(ViewerConnection viewer)
    {
        _joins.Enqueue(viewer);
        _app.Page.Wake();
    }

    private void Left(ViewerConnection viewer)
    {
        _leaves.Enqueue(viewer);
        _app.Page.Wake();
    }

    /// <summary>
    /// On the UI thread after each update: viewers that left dropped, those that joined added, then what changed sent, each
    /// joiner's first batch the document as it stands. Nothing to do and nothing allocated with no viewer, once the count
    /// says so: the last viewer may have been dropped by <see cref="Receive"/>, before this update.
    /// </summary>
    public void Flush()
    {
        if (_fanOut == null)
            return;
        TakeUrls();
        if (_joins.IsEmpty && _leaves.IsEmpty && _fanOut.Viewers == 0 && _viewers == 0 && _frames.Count == 0 && _waiting.Count == 0)
            return;
        TakeViewers();
        int viewers = _viewers;
        _viewers = _fanOut.Viewers;
        SetLocation();
        _fanOut.Flush();
        if (_domFile != null && _viewers > 0)
            _domWritten = WriteDocument(_app.Page.Document, _domFile, _domWritten);
        FlushFrames();
        if (_viewers != viewers)
            Changed?.Invoke();
    }

    /// <summary>Frames waiting for their view given it once it is open; each view's changes sent to its frames; a closed view's frames told.</summary>
    private void FlushFrames()
    {
        for (int i = 0; i < _waiting.Count; i++)
        {
            ViewerConnection frame = _waiting[i];
            if (_app.Views?.Find(frame.Frame) is not { State: MirrorState.Open, Document: not null } applier)
                continue;
            _waiting.RemoveAt(i--);
            FrameMirror view = _frames.Find(open => open.Applier == applier);
            if (view == null)
                _frames.Add(view = new FrameMirror(applier));
            frame.FanOut = view.FanOut;
            frame.Viewer = view.FanOut.Add(frame.Send);
            view.Connections.Add(frame);
            Console.WriteLine($"{_app.Name}: web mirror: a viewer's frame of {frame.Frame} joined");
        }
        for (int i = _frames.Count - 1; i >= 0; i--)
        {
            FrameMirror view = _frames[i];
            if (view.Open)
            {
                view.Flush();
                if (_domFile != null)
                    view.Written = WriteDocument(view.FanOut.Document, DomFileOf(view.Applier), view.Written);
                continue;
            }
            foreach (ViewerConnection frame in view.Connections)
            {
                (frame.Viewer, frame.FanOut) = (null, null);
                frame.Close("the view closed");
            }
            view.Dispose();
            _frames.RemoveAt(i);
        }
    }

    /// <summary>Where a view's document is written as text: beside <see cref="DomVariable"/>'s file, named by the view's path (<c>dom.apps-counter.txt</c>).</summary>
    private string DomFileOf(MirrorApplier view)
        => Path.Combine(Path.GetDirectoryName(_domFile), $"{Path.GetFileNameWithoutExtension(_domFile)}.{new Uri(view.Location).AbsolutePath.Trim('/').Replace('/', '-')}{Path.GetExtension(_domFile)}");

    /// <summary>
    /// On the UI thread before each update: the viewers' events, dispatched on their targets as a native event's listeners
    /// see them, so what they render is in this frame. A malformed message closes its viewer's connection only.
    /// </summary>
    public void Receive()
    {
        if (_fanOut == null || _events.IsEmpty)
            return;
        TakeViewers();
        SetLocation();
        while (_events.TryDequeue(out (ViewerConnection From, byte[] Message) received))
        {
            received.From.Taken(received.Message);
            if (received.From.Viewer == null)
                continue;
            try
            {
                received.From.FanOut.Receive(received.From.Viewer, received.Message);
            }
            catch (MirrorFormatException e)
            {
                Console.WriteLine($"{_app.Name}: web mirror: a viewer's message was refused, its connection closed: {e.Message}");
                received.From.Close(e.Message);
            }
        }
    }

    private void SetLocation()
        => _fanOut.SetLocation(_app.Location(), _app.Assets.BaseAddress, _app.HistoryIndex?.Invoke() ?? -1, _app.Navigating?.Invoke() != true);

    /// <summary>The app's focus, blur and scroll calls on the window's document, repeated in every viewer (Web-Mirror-Plan.md §4); viewers' own focus otherwise stays theirs.</summary>
    private void Called(UiCall call, Element element, bool flag) => Forward(_fanOut, call, element, flag);

    internal static void Forward(MirrorFanOut fanOut, UiCall call, Element element, bool flag)
    {
        switch (call)
        {
            case UiCall.Focus:
                fanOut.Focus(element, preventScroll: flag);
                break;
            case UiCall.Blur:
                fanOut.Blur(element);
                break;
            case UiCall.ScrollIntoView:
                fanOut.ScrollIntoView(element, alignToTop: flag);
                break;
        }
    }

    private void Received(ViewerConnection viewer, byte[] message)
    {
        _events.Enqueue((viewer, message));
        _app.Page.Wake();
    }

    /// <summary>Viewers that left dropped, those that joined added.</summary>
    private void TakeViewers()
    {
        while (_leaves.TryDequeue(out ViewerConnection gone))
        {
            _waiting.Remove(gone);
            if (gone.Viewer == null)
                continue;
            gone.FanOut.Remove(gone.Viewer);
            if (gone.Frame != null)
                Left(_frames.Find(view => view.FanOut == gone.FanOut), gone);
            else
                Console.WriteLine($"{_app.Name}: web mirror: a viewer left ({_fanOut.Viewers} now)");
            (gone.Viewer, gone.FanOut) = (null, null);
        }
        while (_joins.TryDequeue(out ViewerConnection joined))
        {
            if (joined.Closed)
                continue;
            if (joined.Frame != null)
            {
                _waiting.Add(joined);                               // given its view at the flush, once the view is open
                continue;
            }
            if (!_eventsMarked)
            {
                // Before the fan-out's first take, so the joiner's document has them; they stay once written.
                _eventsMarked = true;
                _app.MarkEvents?.Invoke();
            }
            joined.FanOut = _fanOut;
            joined.Viewer = _fanOut.Add(joined.Send);
            Console.WriteLine($"{_app.Name}: web mirror: a viewer joined ({_fanOut.Viewers} now)");
        }
    }

    /// <summary>A frame's connection gone: the view's mirror dropped with its last frame.</summary>
    private void Left(FrameMirror view, ViewerConnection frame)
    {
        if (view == null)
            return;
        view.Connections.Remove(frame);
        if (view.Connections.Count > 0)
            return;
        view.Dispose();
        _frames.Remove(view);
    }

    /// <summary><paramref name="document"/> as text to <paramref name="file"/> unless it is <paramref name="written"/>: written whole, then moved over the last. What was written.</summary>
    private string WriteDocument(Document document, string file, string written)
    {
        string text = DomText.Of(document);
        if (text == written)
            return written;
        try
        {
            string partial = file + ".partial";
            File.WriteAllText(partial, text);
            File.Move(partial, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"{_app.Name}: web mirror: the document could not be written to {file}: {e.Message}");
        }
        return text;
    }

    /// <summary>Stops serving: each viewer is told the app closed, the server and the feed stop.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_app != null)
        {
            _app.Page.BeforeUpdate -= Receive;
            _app.Page.AfterUpdate -= Flush;
            _app.Page.Interaction.Called -= Called;
        }
        _server?.Dispose();
        foreach (FrameMirror view in _frames)
            view.Dispose();
        _frames.Clear();
        _fanOut?.Dispose();
    }
}
