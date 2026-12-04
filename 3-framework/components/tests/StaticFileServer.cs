// A static file server for hosting-templates.cs (`#:include`): a published Blazor WebAssembly app's wwwroot served on the
// loopback, as any static host serves it, for Chromium to load (Hosting-Model-Plan.md HM9).

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

/// <summary>
/// Files under a folder over HTTP on 127.0.0.1, GET and HEAD only; a path that names no file and has no extension is the
/// folder's <c>index.html</c>, as a WebAssembly app's host is told to answer its routes. Compressed variants are not
/// negotiated: the plain file is sent.
/// </summary>
sealed class StaticFileServer : IDisposable
{
    private static readonly Dictionary<string, string> s_types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8", [".json"] = "application/json; charset=utf-8", [".wasm"] = "application/wasm",
        [".png"] = "image/png", [".ico"] = "image/x-icon", [".svg"] = "image/svg+xml", [".woff2"] = "font/woff2", [".woff"] = "font/woff",
        [".ttf"] = "font/ttf", [".txt"] = "text/plain; charset=utf-8", [".map"] = "application/json; charset=utf-8",
    };

    private readonly string _folder;
    private readonly HttpListener _listener = new HttpListener();
    private readonly Task _serving;

    public StaticFileServer(string folder)
    {
        _folder = Path.GetFullPath(folder);
        Port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _serving = Task.Run(Serve);
    }

    public int Port { get; }

    /// <summary>The server's base URL, ending in '/'.</summary>
    public string BaseAddress => $"http://127.0.0.1:{Port}/";

    /// <summary>A port nothing listens on now, on the loopback.</summary>
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(() => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
    {
        HttpListenerResponse response = context.Response;
        try
        {
            string method = context.Request.HttpMethod;
            string path = Uri.UnescapeDataString(context.Request.Url.AbsolutePath).TrimStart('/');
            string file = Path.GetFullPath(Path.Combine(_folder, path.Length == 0 ? "index.html" : path));
            if (method is not ("GET" or "HEAD"))
                response.StatusCode = 405;
            else if (!file.StartsWith(_folder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                response.StatusCode = 403;
            else
            {
                if (!File.Exists(file) && Path.GetExtension(file).Length == 0)
                    file = Path.Combine(_folder, "index.html");
                if (!File.Exists(file))
                    response.StatusCode = 404;
                else
                {
                    byte[] content = File.ReadAllBytes(file);
                    response.ContentType = s_types.GetValueOrDefault(Path.GetExtension(file), "application/octet-stream");
                    response.ContentLength64 = content.Length;
                    response.AddHeader("Cache-Control", "no-store");
                    if (method == "GET")
                        response.OutputStream.Write(content);
                }
            }
        }
        catch (Exception e) when (e is IOException or HttpListenerException)
        {
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception e) when (e is IOException or HttpListenerException or ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        _listener.Close();
        try
        {
            _serving.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }
}
