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
/// the app (WM3).
/// </summary>
/// <remarks>
/// <para>
/// Started by <see cref="WebMirrorServices.AddWebMirror"/>, or by <c>BLAZOR_NATIVE_WEB_MIRROR</c> for an app that does not
/// register it (<c>on</c>, a port, or <c>address:port</c>). With no viewer it costs one check after each update, and the document's feed is
/// off; the app writes its elements' event attributes into the document from the start (<see cref="UiAppPage.MarkEvents"/>),
/// one attribute per handler and flag as they render.
/// </para>
/// <para>
/// The UI thread owns the document and the fan-out: viewers join and leave on the server's threads and are taken in after
/// the page's next update (<see cref="UiPage.AfterUpdate"/>), which a join wakes. Messages go to each viewer's queue and
/// its own sending task, so a slow or gone viewer never blocks the app.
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
    private string _domFile, _domWritten;
    private int _viewers;
    private bool _disposed;

    private const string Variable = "BLAZOR_NATIVE_WEB_MIRROR";

    /// <summary>The mirror as <c>BLAZOR_NATIVE_WEB_MIRROR</c> asks for it: <c>on</c>, a port, or <c>address:port</c> (<c>[address]:port</c> for IPv6).</summary>
    public WebMirrorService() : this(OptionsOf(Environment.GetEnvironmentVariable(Variable)))
    {
    }

    public WebMirrorService(WebMirrorOptions options) => _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>The viewers' URL once attached: the app's base on the server, the loopback's when bound to every interface.</summary>
    public string Url { get; private set; }

    /// <summary>The viewers connected now, as of the last update.</summary>
    public int Viewers => _viewers;

    /// <summary>The fan-out, for measuring; null before <see cref="Attach"/>.</summary>
    internal MirrorFanOut FanOut => _fanOut;

    internal MirrorHttpServer Server => _server;

    private static WebMirrorOptions OptionsOf(string value)
    {
        if (!TryEndpointOf(value, out IPAddress address, out int port))
            Console.WriteLine($"{Variable}={value} is not on, a port from 1024, or address:port ([address]:port for IPv6): serving on every interface at a free port");
        return new WebMirrorOptions { Address = address, Port = port };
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
        _fanOut = new MirrorFanOut(app.Page.Document);
        _fanOut.NavigationRequested += url => _app.Navigate?.Invoke(url);
        app.MarkEvents?.Invoke();
        _server = new MirrorHttpServer(app, _options.Address, _options.Port, Joined, Left, Received);
        _domFile = Environment.GetEnvironmentVariable(DomVariable) is { Length: > 0 } dom ? Path.GetFullPath(dom) : null;
        app.Page.BeforeUpdate += Receive;
        app.Page.AfterUpdate += Flush;
        app.Page.Interaction.Called += Called;
        Url = _server.Urls[0];
        if (_options.Started != null)
            _options.Started(Url);
        else
            Console.WriteLine($"{app.Name}: web mirror at {string.Join(" and ", _server.Urls)} (no authentication: anyone who can reach port {_server.Port} can see and drive the app)");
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
    /// joiner's first batch the document as it stands. Nothing to do and nothing allocated with no viewer.
    /// </summary>
    public void Flush()
    {
        if (_fanOut == null || _joins.IsEmpty && _leaves.IsEmpty && _fanOut.Viewers == 0)
            return;
        TakeViewers();
        _viewers = _fanOut.Viewers;
        _fanOut.SetLocation(_app.Location(), _app.Assets.BaseAddress);
        _fanOut.Flush();
        if (_domFile != null && _viewers > 0)
            WriteDocument();
    }

    /// <summary>
    /// On the UI thread before each update: the viewers' events, dispatched on their targets as a native event's listeners
    /// see them, so what they render is in this frame. A malformed message closes its viewer's connection only.
    /// </summary>
    public void Receive()
    {
        if (_fanOut == null || _events.IsEmpty)
            return;
        TakeViewers();
        _fanOut.SetLocation(_app.Location(), _app.Assets.BaseAddress);
        while (_events.TryDequeue(out (ViewerConnection From, byte[] Message) received))
        {
            if (received.From.Viewer == null)
                continue;
            try
            {
                _fanOut.Receive(received.From.Viewer, received.Message);
            }
            catch (MirrorFormatException e)
            {
                Console.WriteLine($"{_app.Name}: web mirror: a viewer's message was refused, its connection closed: {e.Message}");
                received.From.Close(e.Message);
            }
        }
    }

    /// <summary>The app's focus, blur and scroll calls on the window's document, repeated in every viewer (Web-Mirror-Plan.md §4); viewers' own focus otherwise stays theirs.</summary>
    private void Called(UiCall call, Element element, bool flag)
    {
        switch (call)
        {
            case UiCall.Focus:
                _fanOut.Focus(element, preventScroll: flag);
                break;
            case UiCall.Blur:
                _fanOut.Blur(element);
                break;
            case UiCall.ScrollIntoView:
                _fanOut.ScrollIntoView(element, alignToTop: flag);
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
            if (gone.Viewer == null)
                continue;
            _fanOut.Remove(gone.Viewer);
            gone.Viewer = null;
            Console.WriteLine($"{_app.Name}: web mirror: a viewer left ({_fanOut.Viewers} now)");
        }
        while (_joins.TryDequeue(out ViewerConnection joined))
        {
            if (joined.Closed)
                continue;
            joined.Viewer = _fanOut.Add(joined.Send);
            Console.WriteLine($"{_app.Name}: web mirror: a viewer joined ({_fanOut.Viewers} now)");
        }
    }

    /// <summary>The document as text where <see cref="DomVariable"/> names, when it changed: written whole, then moved over the last.</summary>
    private void WriteDocument()
    {
        string text = DomText.Of(_app.Page.Document);
        if (text == _domWritten)
            return;
        _domWritten = text;
        try
        {
            string partial = _domFile + ".partial";
            File.WriteAllText(partial, text);
            File.Move(partial, _domFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"{_app.Name}: web mirror: the document could not be written to {_domFile}: {e.Message}");
        }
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
        _fanOut?.Dispose();
    }
}
