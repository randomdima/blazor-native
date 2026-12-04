using System.Collections.Concurrent;
using System.Globalization;
using BlazorNative.App;
using BlazorNative.Mirror;

namespace BlazorNative.WebMirror;

/// <summary>
/// A native app's window document, live in browsers on this machine (Web-Mirror-Plan.md WM1): a server on the loopback
/// serves the viewer page and a WebSocket per viewer; each viewer gets the document as it stands when it joins, then
/// every change after a settled render, applied in its browser by the applier script. A viewer's clicks, a control's input
/// and change with its state, and keys to its focused element come back as events, dispatched natively before the next
/// update (WM3's first part).
/// </summary>
/// <remarks>
/// <para>
/// Started by <see cref="WebMirrorServices.AddWebMirror"/>, or by <c>BLAZOR_NATIVE_WEB_MIRROR</c> for an app that does not
/// register it (<c>on</c>, or the port). With no viewer it costs one check after each update, and the document's feed is
/// off.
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

    /// <summary>The mirror as <c>BLAZOR_NATIVE_WEB_MIRROR</c> asks for it: on a free port, or the one it names.</summary>
    public WebMirrorService() : this(new WebMirrorOptions { Port = PortOf(Environment.GetEnvironmentVariable("BLAZOR_NATIVE_WEB_MIRROR")) })
    {
    }

    public WebMirrorService(WebMirrorOptions options) => _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>The viewers' URL with its token, once attached: the app's base on the loopback server.</summary>
    public string Url { get; private set; }

    /// <summary>The viewers connected now, as of the last update.</summary>
    public int Viewers => _viewers;

    /// <summary>The fan-out, for measuring; null before <see cref="Attach"/>.</summary>
    internal MirrorFanOut FanOut => _fanOut;

    internal MirrorHttpServer Server => _server;

    /// <summary>A port from the variable's value: a number from 1024 to 65535, else 0 (a free one).</summary>
    internal static int PortOf(string value)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1024 and <= 65535 ? port : 0;

    public void Attach(UiAppPage app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (_app != null)
            throw new InvalidOperationException("the web mirror is attached to a page already");
        _app = app;
        _fanOut = new MirrorFanOut(app.Page.Document);
        _server = new MirrorHttpServer(app, _options.Port, Joined, Left, Received);
        _domFile = Environment.GetEnvironmentVariable(DomVariable) is { Length: > 0 } dom ? Path.GetFullPath(dom) : null;
        app.Page.BeforeUpdate += Receive;
        app.Page.AfterUpdate += Flush;
        Url = _server.ViewerUrl;
        if (_options.Started != null)
            _options.Started(Url);
        else
            Console.WriteLine($"{app.Name}: web mirror at {Url} (loopback only; whoever has the URL sees the app)");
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
        }
        _server?.Dispose();
        _fanOut?.Dispose();
    }
}
