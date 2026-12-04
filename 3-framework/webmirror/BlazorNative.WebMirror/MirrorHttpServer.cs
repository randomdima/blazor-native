using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using BlazorNative.App;
using BlazorNative.Mirror;

namespace BlazorNative.WebMirror;

/// <summary>
/// The web mirror's server (Web-Mirror-Plan.md WM1): HTTP/1.1, GET and HEAD only, one request per connection; the viewer page and the app's static web assets under its base, read-only, and the files of
/// <see cref="WebMirrorOptions.WebAppFolder"/> under <see cref="WebAppPath"/>, read-only too; a WebSocket per viewer at
/// <see cref="SocketPath"/>, its mirror messages one binary message each.
/// </summary>
/// <remarks>
/// <para>
/// A small listener rather than <c>HttpListener</c> (§7): it binds a free port with no race (<c>HttpListener</c> takes
/// prefixes, so a free port must be guessed first), needs no URL reservation on Windows, runs under NativeAOT, and its
/// refusals are all here to read and test. <c>WebSocket.CreateFromStream</c> speaks the protocol after the upgrade.
/// </para>
/// <para>
/// No authentication (user, 2026-12-04): whoever can reach the port sees and drives the app; an app that needs more
/// brings its own login. The WebSocket needs an <c>Origin</c> equal to the page's (<c>http://</c> and the request's
/// <c>Host</c>), so another site open in a viewer's browser cannot drive the app. A path with a dot segment, a backslash
/// or a NUL is refused (400); assets are found only through <see cref="StaticWebAssets"/>, which keeps every file under
/// its roots.
/// </para>
/// <para>
/// Limits (WM4): at most <see cref="MaxRequests"/> requests served at once and <see cref="WebMirrorOptions.MaxViewers"/>
/// viewers (503 for another); each viewer's own in <see cref="ViewerConnection"/>. Over one, that connection closes,
/// never the app. A request is read, and its response written, within 10 s each, so clients that send nothing or read
/// nothing hold no slot longer; a failed accept is retried, never the end of the server.
/// </para>
/// </remarks>
internal sealed class MirrorHttpServer : IDisposable
{
    /// <summary>Where the viewers' WebSocket is, at the server's root whatever the app's base.</summary>
    public const string SocketPath = "/_blazor-native/mirror";

    /// <summary>The applier's URL under the app's base: the package's static web asset.</summary>
    public const string ApplierPath = "_content/BlazorNative.WebMirror/mirror.js";

    private const int MaxRequestBytes = 16 * 1024;
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The most requests served at once, viewers' WebSockets apart; another connection is closed unanswered.</summary>
    internal const int MaxRequests = 64;

    private readonly UiAppPage _app;
    private readonly WebMirrorOptions _options;
    private int _requests, _viewerSlots;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
    private readonly Action<ViewerConnection> _joined, _left;
    private readonly Action<ViewerConnection, byte[]> _received;
    private readonly string _basePath, _hostPagePath, _origin, _webAppFolder;
    private readonly byte[] _viewerPage;
    private readonly List<ViewerConnection> _connections = new List<ViewerConnection>();
    private readonly Task _accepting;

    /// <param name="options">The viewers' limits, and the web app served beside them.</param>
    /// <param name="address">Where to listen; null: every interface, IPv6 and IPv4.</param>
    /// <param name="port">0: a free one.</param>
    /// <param name="received">A viewer's whole message, on the connection's thread.</param>
    public MirrorHttpServer(UiAppPage app, WebMirrorOptions options, IPAddress address, int port, Action<ViewerConnection> joined, Action<ViewerConnection> left, Action<ViewerConnection, byte[]> received)
    {
        (_app, _options, _joined, _left, _received) = (app, options, joined, left, received);
        var appBase = new Uri(app.Assets.BaseAddress);
        _origin = appBase.GetLeftPart(UriPartial.Authority);
        _basePath = appBase.AbsolutePath;
        _hostPagePath = app.HostPageUrl is { } hostPage && Uri.TryCreate(hostPage, UriKind.Absolute, out Uri hostPageUri) ? hostPageUri.AbsolutePath : null;
        _viewerPage = Encoding.UTF8.GetBytes(ViewerPage.Of(app.HostPage, _basePath));
        (WebAppPath, _webAppFolder) = WebAppOf(options, _basePath, app.Name);
        _listener = Listen(address, port);
        var bound = (IPEndPoint)_listener.LocalEndpoint;
        (Port, _bound) = (bound.Port, bound.Address);
        _urls = UrlsNow();
        if (_bound.Equals(IPAddress.Any) || _bound.Equals(IPAddress.IPv6Any))
            _following = FollowAddresses(RefreshUrls, AddressPoll);
        _accepting = Task.Run(Accept);
    }

    /// <summary>How often the machine's addresses are listed where the runtime raises no change event.</summary>
    internal static readonly TimeSpan AddressPoll = TimeSpan.FromSeconds(3);

    public int Port { get; }

    /// <summary>Where <see cref="WebMirrorOptions.WebAppFolder"/> is served; null when none is.</summary>
    public string WebAppPath { get; }

    /// <summary>
    /// The viewers' URLs a person can open; the loopback's first when bound to every interface, then this machine's other
    /// addresses as they are now (<see cref="UrlsChanged"/>).
    /// </summary>
    public IReadOnlyList<string> Urls => Volatile.Read(ref _urls);

    private readonly IPAddress _bound;
    private string[] _urls;
    private readonly Lock _urlsLock = new Lock();
    private readonly IDisposable _following;

    /// <summary>The viewers' connections open now.</summary>
    internal ViewerConnection[] Connections
    {
        get
        {
            lock (_connections)
                return [.. _connections];
        }
    }

    /// <summary>A listener on <paramref name="address"/>; for null or IPv6's any, dual-mode IPv6, else IPv4's any where IPv6 is unavailable.</summary>
    /// <param name="dualMode">Makes the IPv6 socket dual-mode; tests stand in a runtime that cannot.</param>
    internal static TcpListener Listen(IPAddress address, int port, Action<Socket> dualMode = null)
    {
        if (address != null && !address.Equals(IPAddress.IPv6Any))
        {
            var only = new TcpListener(address, port);
            only.Start();
            return only;
        }
        TcpListener both = null;
        try
        {
            both = new TcpListener(IPAddress.IPv6Any, port);
            (dualMode ?? (socket => socket.DualMode = true))(both.Server);
            both.Start();
            return both;
        }
        catch (Exception e) when (e is SocketException { SocketErrorCode: not SocketError.AddressAlreadyInUse } or PlatformNotSupportedException or NotSupportedException)
        {
            both?.Stop();                                           // no IPv6, or no dual mode: IPv4 alone
        }
        var four = new TcpListener(IPAddress.Any, port);
        four.Start();
        return four;
    }

    /// <summary>
    /// For an any address, the IPv4 loopback and this machine's other IPv4 addresses; else the address itself. A listing
    /// that fails, however it fails (a runtime's own networking), leaves fewer URLs, never the mirror off.
    /// </summary>
    /// <param name="machine">This machine's addresses (<see cref="MachineAddresses"/>); tests stand in a runtime whose listing throws, or a network that changes.</param>
    internal static List<IPAddress> AddressesToOpen(IPAddress bound, Func<IEnumerable<IPAddress>> machine = null)
    {
        if (!bound.Equals(IPAddress.Any) && !bound.Equals(IPAddress.IPv6Any))
            return [bound];
        var addresses = new List<IPAddress> { IPAddress.Loopback };
        try
        {
            foreach (IPAddress address in (machine ?? MachineAddresses)())
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !addresses.Contains(address))
                    addresses.Add(address);
            }
        }
        catch (Exception)
        {
            return [IPAddress.Loopback];
        }
        return addresses;
    }

    /// <summary>The unicast addresses of this machine's interfaces that are not down and not the loopback.</summary>
    private static IEnumerable<IPAddress> MachineAddresses()
    {
        foreach (NetworkInterface face in NetworkInterface.GetAllNetworkInterfaces())
        {
            // Not only Up: a tap device (podman's pasta) reports Unknown.
            if (face.OperationalStatus == OperationalStatus.Down || face.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (UnicastIPAddressInformation unicast in face.GetIPProperties().UnicastAddresses)
                yield return unicast.Address;
        }
    }

    /// <summary>The URLs for this machine's addresses now (<see cref="AddressesToOpen"/>).</summary>
    private string[] UrlsNow() => [.. AddressesToOpen(_bound, _options.MachineAddresses).Select(open => $"http://{new IPEndPoint(open, Port)}{_basePath}")];

    /// <summary>
    /// <see cref="Urls"/> listed again; <see cref="UrlsChanged"/> raised when they differ. Called when the machine's
    /// addresses change (<see cref="FollowAddresses"/>), on whichever thread notices.
    /// </summary>
    internal void RefreshUrls()
    {
        lock (_urlsLock)
        {
            string[] now = UrlsNow();
            if (now.AsSpan().SequenceEqual(_urls))
                return;
            _urls = now;
        }
        UrlsChanged?.Invoke();
    }

    /// <summary>
    /// <paramref name="changed"/> called when the machine's addresses change: on <see cref="NetworkChange.NetworkAddressChanged"/>
    /// where the runtime raises it, else every <paramref name="poll"/>, so a mirror started before the network had an address
    /// (a device that starts its desktop before DHCP answers) lists it once it comes. Disposing stops following.
    /// </summary>
    /// <param name="subscribe">Subscribes to the change event and gives the unsubscription; tests stand in a runtime without it.</param>
    internal static IDisposable FollowAddresses(Action changed, TimeSpan poll, Func<NetworkAddressChangedEventHandler, Action> subscribe = null)
    {
        NetworkAddressChangedEventHandler handler = (_, _) => changed();
        try
        {
            Action unsubscribe = (subscribe ?? Subscribe)(handler);
            return new Following(unsubscribe, null);
        }
        catch (Exception)
        {
            // No listener here (a runtime's own networking may have none, however it fails): the listing is polled instead.
            return new Following(null, new Timer(_ => changed(), null, poll, poll));
        }

        static Action Subscribe(NetworkAddressChangedEventHandler handler)
        {
            NetworkChange.NetworkAddressChanged += handler;
            return () => NetworkChange.NetworkAddressChanged -= handler;
        }
    }

    private sealed class Following(Action unsubscribe, Timer poll) : IDisposable
    {
        /// <summary>Whether the listing is polled: the runtime raises no change event.</summary>
        public bool Polls => poll != null;

        public void Dispose()
        {
            try
            {
                unsubscribe?.Invoke();
            }
            catch (Exception)
            {
            }
            poll?.Dispose();
        }
    }

    /// <summary>Raised when <see cref="Urls"/> changed, on the thread that noticed (a network change's, a timer's).</summary>
    public event Action UrlsChanged;

    /// <summary>Whether the machine's addresses are polled for, the runtime raising no change event; false when bound to one address.</summary>
    internal bool PollsAddresses => _following is Following { Polls: true };

    private Task Accept() => AcceptLoop(_listener.AcceptTcpClientAsync, Take, Failed, _stopping.Token);

    private int _acceptFailures;

    /// <summary>A failed accept, logged once in a run of them.</summary>
    private void Failed(SocketException e)
    {
        if (_acceptFailures++ == 0)
            Console.WriteLine($"{_app.Name}: web mirror: a connection could not be accepted ({e.SocketErrorCode}: {e.Message}); still serving");
    }

    private void Take(TcpClient client)
    {
        _acceptFailures = 0;
        if (Interlocked.Increment(ref _requests) > MaxRequests)
        {
            Interlocked.Decrement(ref _requests);
            client.Dispose();
            return;
        }
        _ = Task.Run(() => Serve(client));
    }

    /// <summary>
    /// Connections accepted and served until <paramref name="stopping"/>. A failed accept (a connection reset before it was
    /// taken, a passing lack of descriptors) is reported and retried after a pause that grows to a second while they
    /// last; it never ends the loop.
    /// </summary>
    internal static async Task AcceptLoop(Func<CancellationToken, ValueTask<TcpClient>> accept, Action<TcpClient> serve, Action<SocketException> failed, CancellationToken stopping)
    {
        int failures = 0;
        while (!stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await accept(stopping);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException e) when (!stopping.IsCancellationRequested)
            {
                failed(e);
                try
                {
                    await Task.Delay(Math.Min(1000, 10 << Math.Min(failures++, 7)), stopping);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            catch (SocketException)
            {
                return;
            }
            failures = 0;
            serve(client);
        }
    }

    /// <summary>
    /// <paramref name="response"/>'s head, and its body when <paramref name="body"/>, written within <paramref name="timeout"/>:
    /// a client that never reads holds a request slot no longer.
    /// </summary>
    internal static async Task Write(Stream stream, Response response, bool body, TimeSpan timeout, CancellationToken stopping)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(timeout);
        await stream.WriteAsync(response.Head(), limit.Token);
        if (body && response.Body.Length > 0)
            await stream.WriteAsync(response.Body, limit.Token);
    }

    private async Task Serve(TcpClient client)
    {
        bool upgraded = false, counted = true;
        try
        {
            NetworkStream stream = client.GetStream();
            Request request;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token))
            {
                timeout.CancelAfter(s_requestTimeout);
                request = await Request.Read(stream, MaxRequestBytes, timeout.Token);
            }
            if (request == null)
                return;
            Response response = Answer(request);
            if (response.Upgrade)
            {
                if (Interlocked.Increment(ref _viewerSlots) > _options.MaxViewers)
                {
                    Interlocked.Decrement(ref _viewerSlots);
                    response = Response.Refuse(503, "Service Unavailable", $"{_options.MaxViewers} viewers connected already");
                }
                else
                {
                    Interlocked.Decrement(ref _requests);
                    counted = false;
                    try
                    {
                        await Write(stream, response, body: false, s_requestTimeout, _stopping.Token);
                        upgraded = true;
                        await Run(client, WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) }), FrameOf(request));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _viewerSlots);
                    }
                    return;
                }
            }
            if (response.Refusal != null && response.Status != 404)
                Console.WriteLine($"{_app.Name}: web mirror: refused {request.Method} {request.Path}: {response.Refusal}");
            await Write(stream, response, request.Method == "GET", s_requestTimeout, _stopping.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or WebSocketException)
        {
        }
        finally
        {
            if (counted)
                Interlocked.Decrement(ref _requests);
            if (!upgraded)
                client.Dispose();
        }
    }

    /// <summary>What a request gets: a refusal, the viewer page, an asset, or the WebSocket's upgrade.</summary>
    internal Response Answer(Request request)
    {
        if (request.Method is not ("GET" or "HEAD"))
            return Response.Refuse(405, "Method Not Allowed", "only GET and HEAD");
        if (request.Target.Length == 0 || request.Target[0] != '/')
            return Response.Refuse(400, "Bad Request", "not a path");
        if (!SafePath(request.Path))
            return Response.Refuse(400, "Bad Request", "a dot segment, backslash or NUL in the path");
        if (request.Path == SocketPath)
            return Upgrade(request);
        if (WebAppPath != null && request.Path + "/" == WebAppPath)
            return Response.Redirect(WebAppPath);
        if (WebAppPath != null && request.Path.StartsWith(WebAppPath, StringComparison.Ordinal))
            return WebAppFile(request.Path[WebAppPath.Length..]);
        if (!request.Path.StartsWith(_basePath, StringComparison.Ordinal))
            return Response.Refuse(404, "Not Found", "outside the app's base");
        return Resource(request.Path);
    }

    /// <summary>The viewer page for the base, the host page and the app's routes; the applier; else the app's own file.</summary>
    private Response Resource(string path)
    {
        if (path == _basePath || path == _hostPagePath)
            return ViewerPageResponse();
        string url = _origin + path;
        if (path == _basePath + ApplierPath && !_app.Assets.TryFind(url, out _, out _))
            return Response.Ok("text/javascript; charset=utf-8", EmbeddedApplier());
        if (_app.Assets.TryFind(url, out string file, out string contentType))
        {
            try
            {
                return Asset(contentType, File.ReadAllBytes(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Response.Refuse(404, "Not Found", "unreadable");
            }
        }
        if (!Path.HasExtension(path))
            return ViewerPageResponse();                            // a route of the app: the viewer page, which shows the app wherever it is
        try
        {
            // What the page reads beyond the app's own files: a view's (/apps/{name}/, Mirror-Plan.md N6), the host's own (N3).
            return Asset(StaticWebAssets.ContentTypeOf(path), _app.Page.Resources.Load(url, null));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Response.Refuse(404, "Not Found", "no such asset");
        }
    }

    /// <summary>The web app's path and folder (full, ending in a separator) when the options name a folder that exists.</summary>
    private static (string Path, string Folder) WebAppOf(WebMirrorOptions options, string basePath, string app)
    {
        if (string.IsNullOrEmpty(options.WebAppFolder))
            return (null, null);
        string path = options.WebAppPath;
        if (path is not { Length: > 1 } || path[0] != '/' || path[^1] != '/' || !SafePath(path) || path == basePath || path.StartsWith(SocketPath, StringComparison.Ordinal))
            throw new ArgumentException($"WebAppPath {path} is not a path ending in / other than the app's base and the mirror's socket", nameof(options));
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WebAppFolder, UiHost.AppDirectory)) + Path.DirectorySeparatorChar;
        if (Directory.Exists(folder))
            return (path, folder);
        Console.WriteLine($"{app}: web mirror: nothing at {path}: {folder} does not exist");
        return (null, null);
    }

    /// <summary>
    /// A file of the web app, <paramref name="relative"/> to its folder: a route (no extension) is its <c>index.html</c>;
    /// an HTML page gets <see cref="WebAppPath"/> as its <c>&lt;base href="/"&gt;</c>, as it was built for the root. No
    /// policy of the mirror's: the app runs its own scripts, Blazor's runtime among them.
    /// </summary>
    private Response WebAppFile(string relative)
    {
        string file = Path.GetFullPath(Path.Combine(_webAppFolder, Path.HasExtension(relative) ? relative : "index.html"));
        if (!file.StartsWith(_webAppFolder, StringComparison.Ordinal) || !File.Exists(file))
            return Response.Refuse(404, "Not Found", "no such file of the web app");
        byte[] body;
        try
        {
            body = File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Response.Refuse(404, "Not Found", "unreadable");
        }
        string contentType = Path.GetExtension(file).Equals(".wasm", StringComparison.OrdinalIgnoreCase) ? "application/wasm" : StaticWebAssets.ContentTypeOf(file);
        if (contentType == "text/html")
            body = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("<base href=\"/\"", $"<base href=\"{WebAppPath}\""));
        return Response.Ok(contentType.StartsWith("text/", StringComparison.Ordinal) ? contentType + "; charset=utf-8" : contentType, body);
    }

    private static Response Asset(string contentType, byte[] body)
    {
        Response asset = Response.Ok(contentType.StartsWith("text/", StringComparison.Ordinal) && !contentType.Contains("charset", StringComparison.Ordinal) ? contentType + "; charset=utf-8" : contentType, body);
        // A document of the app's in a plain frame: as natively, none of its scripts runs.
        if (contentType.StartsWith("text/html", StringComparison.Ordinal))
            asset.Headers.Add("Content-Security-Policy: script-src 'none'; object-src 'none'; frame-ancestors 'self'");
        return asset;
    }

    private Response ViewerPageResponse()
    {
        Response page = Response.Ok("text/html; charset=utf-8", _viewerPage);
        // The applier alone runs: no inline script or handler attribute. Only the viewer page frames it: a view's frame (WM5).
        page.Headers.Add("Content-Security-Policy: script-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'self'");
        return page;
    }

    private static byte[] s_applier;

    private static byte[] EmbeddedApplier()
    {
        if (s_applier != null)
            return s_applier;
        using Stream stream = typeof(MirrorHttpServer).Assembly.GetManifestResourceStream("mirror.js");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return s_applier = copy.ToArray();
    }

    private static Response Upgrade(Request request)
    {
        string origin = request.Header("origin"), host = request.Header("host");
        if (host == null || origin != "http://" + host)
            return Response.Refuse(403, "Forbidden", $"Origin {origin ?? "missing"} is not the page's");
        if (!string.Equals(request.Header("upgrade"), "websocket", StringComparison.OrdinalIgnoreCase)
            || request.Header("connection")?.Contains("upgrade", StringComparison.OrdinalIgnoreCase) != true
            || request.Header("sec-websocket-version") != "13" || request.Header("sec-websocket-key") is not { Length: > 0 } key)
            return Response.Refuse(400, "Bad Request", "not a WebSocket upgrade");
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var response = new Response(101, "Switching Protocols", null, []) { Upgrade = true };
        response.Headers.Add("Upgrade: websocket");
        response.Headers.Add("Connection: Upgrade");
        response.Headers.Add($"Sec-WebSocket-Accept: {accept}");
        return response;
    }

    /// <summary>
    /// The path a viewer's frame showed when it connected (<c>?frame=</c>, Web-Mirror-Plan.md WM5): the view it mirrors, a
    /// safe path; null for a viewer's page itself.
    /// </summary>
    internal static string FrameOf(Request request)
    {
        int query = request.Target.IndexOf('?');
        if (query < 0)
            return null;
        foreach (string pair in request.Target[(query + 1)..].Split('&'))
        {
            if (pair.StartsWith("frame=", StringComparison.Ordinal) && Uri.UnescapeDataString(pair["frame=".Length..]) is { Length: > 0 } path && path[0] == '/' && SafePath(path))
                return path;
        }
        return null;
    }

    /// <summary>A decoded path with no <c>.</c> or <c>..</c> segment, backslash or NUL.</summary>
    internal static bool SafePath(string path)
    {
        if (path.Contains('\\') || path.Contains('\0'))
            return false;
        foreach (string segment in path.Split('/'))
        {
            if (segment is "." or "..")
                return false;
        }
        return true;
    }

    /// <summary>A viewer's WebSocket: joined to the app's fan-out until either side closes it.</summary>
    private async Task Run(TcpClient client, WebSocket socket, string frame)
    {
        var viewer = new ViewerConnection(socket, _options, _received) { Frame = frame };
        lock (_connections)
            _connections.Add(viewer);
        _joined(viewer);
        try
        {
            await viewer.Run(_stopping.Token);
        }
        finally
        {
            if (viewer.Ended != null)
                Console.WriteLine($"{_app.Name}: web mirror: a viewer's connection was closed: {viewer.Ended}");
            viewer.Closed = true;
            _left(viewer);
            lock (_connections)
                _connections.Remove(viewer);
            socket.Dispose();
            client.Dispose();
        }
    }

    public void Dispose()
    {
        _following?.Dispose();
        ViewerConnection[] open;
        lock (_connections)
            open = [.. _connections];
        foreach (ViewerConnection viewer in open)
            viewer.Close("the app closed");
        Task.WaitAll([.. open.Select(viewer => viewer.Done)], TimeSpan.FromMilliseconds(500));
        _stopping.Cancel();
        _listener.Stop();
        try
        {
            _accepting.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }
        _stopping.Dispose();
    }
}

/// <summary>A response's status, headers and body.</summary>
internal sealed class Response(int status, string reason, string contentType, byte[] body)
{
    public int Status { get; } = status;
    public byte[] Body { get; } = body;
    public List<string> Headers { get; } = new List<string>();
    public bool Upgrade { get; init; }

    /// <summary>Why it was refused, for the log; null for an answer.</summary>
    public string Refusal { get; private init; }

    public static Response Ok(string contentType, byte[] body) => new Response(200, "OK", contentType, body);

    public static Response Redirect(string location)
    {
        var moved = new Response(301, "Moved Permanently", "text/plain; charset=utf-8", []);
        moved.Headers.Add("Location: " + location);
        return moved;
    }

    public static Response Refuse(int status, string reason, string why) => new Response(status, reason, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(reason + "\n")) { Refusal = why };

    public byte[] Head()
    {
        var head = new StringBuilder($"HTTP/1.1 {Status} {reason}\r\n");
        if (!Upgrade)
        {
            head.Append($"Content-Type: {contentType}\r\nContent-Length: {Body.Length}\r\nCache-Control: no-store\r\n");
            head.Append("X-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n");
        }
        foreach (string header in Headers)
            head.Append(header).Append("\r\n");
        return Encoding.ASCII.GetBytes(head.Append("\r\n").ToString());
    }
}

/// <summary>A request's line and headers, as far as the server reads them.</summary>
internal sealed class Request
{
    private readonly Dictionary<string, string> _headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public string Method { get; private init; }

    /// <summary>The request target as sent.</summary>
    public string Target { get; private init; }

    /// <summary>The target's path, percent-decoded.</summary>
    public string Path { get; private set; }

    public string Header(string name) => _headers.GetValueOrDefault(name);

    /// <summary>The request read from <paramref name="stream"/> up to its blank line; null for a client that closed, or sent too much or no request line.</summary>
    public static async Task<Request> Read(Stream stream, int maxBytes, CancellationToken cancel)
    {
        var buffer = new byte[maxBytes];
        int length = 0, end;
        while ((end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (length == buffer.Length)
                return null;
            int read = await stream.ReadAsync(buffer.AsMemory(length), cancel);
            if (read == 0)
                return null;
            length += read;
        }
        return Parse(Encoding.Latin1.GetString(buffer, 0, end));
    }

    /// <summary>A request's head (no blank line); null when its request line is not <c>METHOD TARGET HTTP/1.x</c>.</summary>
    internal static Request Parse(string head)
    {
        string[] lines = head.Split("\r\n");
        string[] parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return null;
        string target = parts[1];
        int question = target.IndexOf('?');
        var request = new Request { Method = parts[0], Target = target };
        request.Path = Uri.UnescapeDataString(question >= 0 ? target[..question] : target);
        foreach (string line in lines.AsSpan(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
                request._headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }
        return request;
    }
}

/// <summary>
/// One viewer's WebSocket: the fan-out's messages queued (<see cref="Send"/>, from the UI thread, never blocking) and
/// sent by a task of its own; the viewer's messages handed to <c>received</c> whole; its close ends it.
/// </summary>
/// <remarks>
/// Its limits (Web-Mirror-Plan.md WM4, <see cref="WebMirrorOptions"/>): a viewer more than
/// <see cref="WebMirrorOptions.MaxQueuedBytes"/> behind is dropped, its socket aborted off the UI thread and its queue
/// freed with it, for its script to reconnect to a fresh snapshot; one whose own messages wait for the app past that many
/// bytes (a host that does not draw takes none) is closed; a message over
/// <see cref="WebMirrorOptions.MaxMessageBytes"/>, or more than <see cref="WebMirrorOptions.MaxMessagesPerSecond"/> or 16
/// times the largest message's bytes in a second, closes the connection. Each ends this connection only.
/// </remarks>
internal sealed class ViewerConnection(WebSocket socket, WebMirrorOptions limits, Action<ViewerConnection, byte[]> received)
{
    private readonly Channel<byte[]> _queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _abort = new CancellationTokenSource();
    private readonly TaskCompletionSource _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _queued, _unread;
    private string _ended;

    /// <summary>Its viewer in the fan-out, once the UI thread took it in; the UI thread's alone.</summary>
    public MirrorViewer Viewer { get; set; }

    /// <summary>The fan-out it is a viewer of: the window's document's, or a view's (<see cref="Frame"/>); the UI thread's alone.</summary>
    public MirrorFanOut FanOut { get; set; }

    /// <summary>The path its page showed as a frame of a viewer's page (Web-Mirror-Plan.md WM5); null for the viewer's page itself.</summary>
    public string Frame { get; init; }

    public volatile bool Closed;

    public Task Done => _done.Task;

    /// <summary>The bytes queued and not yet taken by the socket.</summary>
    public long Queued => Interlocked.Read(ref _queued);

    /// <summary>The bytes of its messages handed to the app and not yet taken (<see cref="Taken"/>).</summary>
    public long Unread => Interlocked.Read(ref _unread);

    /// <summary>The app took <paramref name="message"/>, one of this viewer's; on the UI thread.</summary>
    public void Taken(byte[] message) => Interlocked.Add(ref _unread, -message.Length);

    /// <summary>Why the connection was ended on this side, over a limit; null while open, or when the viewer left or the app closed.</summary>
    public string Ended => Volatile.Read(ref _ended);

    public void Send(byte[] message)
    {
        if (_abort.IsCancellationRequested)
            return;
        long queued = Interlocked.Add(ref _queued, message.Length);
        if (queued > message.Length && queued > limits.MaxQueuedBytes)
        {
            Interlocked.Add(ref _queued, -message.Length);
            Abort($"more than {limits.MaxQueuedBytes} B queued: the viewer is not keeping up");
            return;
        }
        if (!_queue.Writer.TryWrite(message))
            Interlocked.Add(ref _queued, -message.Length);
    }

    /// <summary>A mirror close message with the reason, then the WebSocket's close.</summary>
    public void Close(string reason)
    {
        byte[] close = MirrorEncoding.Close(reason);
        Interlocked.Add(ref _queued, close.Length);
        _queue.Writer.TryWrite(close);
        _queue.Writer.TryComplete();
    }

    /// <summary>Over a limit: the reason kept for the log, the viewer told when it reads on (<see cref="Close"/>).</summary>
    private void Refuse(string reason)
    {
        Interlocked.CompareExchange(ref _ended, reason, null);
        Close(reason);
    }

    /// <summary>Ended with what is queued unsent: the socket aborted on the pool, as the caller is the UI thread.</summary>
    private void Abort(string reason)
    {
        Interlocked.CompareExchange(ref _ended, reason, null);
        _queue.Writer.TryComplete();
        _ = _abort.CancelAsync();
    }

    public async Task Run(CancellationToken stopping)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stopping, _abort.Token);
        try
        {
            Task sending = Sending(ending.Token), receiving = Receiving(ending.Token);
            await Task.WhenAny(sending, receiving);
            _queue.Writer.TryComplete();
            Closed = true;
            await Task.WhenAll(sending, receiving).WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        finally
        {
            _done.TrySetResult();
        }
    }

    private async Task Sending(CancellationToken ending)
    {
        try
        {
            await foreach (byte[] message in _queue.Reader.ReadAllAsync(ending))
            {
                await socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, ending);
                Interlocked.Add(ref _queued, -message.Length);
            }
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", ending);
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            // What a dropped viewer had queued goes now, not when the last reference to this connection does.
            while (_queue.Reader.TryRead(out byte[] unsent))
                Interlocked.Add(ref _queued, -unsent.Length);
        }
    }

    private async Task Receiving(CancellationToken ending)
    {
        int most = limits.MaxMessageBytes;
        var buffer = new byte[Math.Min(16 << 10, most)];
        int length = 0, messages = 0;
        long bytes = 0, second = Environment.TickCount64;
        try
        {
            while (socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                if (length == buffer.Length)
                {
                    if (length >= most)
                    {
                        Refuse($"a message over {most} B");
                        return;
                    }
                    Array.Resize(ref buffer, (int)Math.Min(2L * length, most));
                }
                ValueWebSocketReceiveResult part = await socket.ReceiveAsync(buffer.AsMemory(length), ending);
                if (part.MessageType == WebSocketMessageType.Close)
                    return;
                length += part.Count;
                if (!part.EndOfMessage)
                    continue;
                long now = Environment.TickCount64;
                if (now - second >= 1000)
                    (second, messages, bytes) = (now, 0, 0);
                bytes += length;
                if (++messages > limits.MaxMessagesPerSecond || bytes > 16L * most)
                {
                    Refuse(messages > limits.MaxMessagesPerSecond ? $"more than {limits.MaxMessagesPerSecond} messages a second" : $"more than {16L * most} B a second");
                    return;
                }
                if (part.MessageType == WebSocketMessageType.Binary)
                {
                    long unread = Interlocked.Add(ref _unread, length);
                    if (unread > length && unread > limits.MaxQueuedBytes)
                    {
                        Interlocked.Add(ref _unread, -length);
                        Refuse($"more than {limits.MaxQueuedBytes} B of its messages wait for the app");
                        return;
                    }
                    received(this, buffer.AsSpan(0, length).ToArray());
                }
                length = 0;
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }
}
