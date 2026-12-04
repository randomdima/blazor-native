using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BlazorNative.App;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.WebMirror;

/// <summary>
/// The web mirror an app's native startup offers (Web-Mirror-Plan.md §4): <c>builder.Services.AddWebMirror();</c>. Pages,
/// components and services do not change.
/// </summary>
/// <remarks>
/// The app's configuration, section <c>BlazorNative:WebMirror</c> (<see cref="WebMirrorOptions.Section"/>), wins over the
/// startup's options, so whoever runs the app decides: <c>Enabled=false</c> (or <c>BLAZOR_NATIVE_WEB_MIRROR=off</c>) serves
/// nothing, <c>Address</c> and <c>Port</c> replace what they name. Only the app's call starts a mirror: configuration alone
/// never does, as the mirror has no login.
/// </remarks>
public static class WebMirrorServices
{
    /// <summary>
    /// Serves the app's window document to browsers from its first frame: <see cref="WebMirrorService"/>, a singleton, also
    /// an <see cref="IUiPageCompanion"/> the host attaches to its page; <paramref name="configure"/>'s options, then the
    /// configuration's over them.
    /// </summary>
    public static IServiceCollection AddWebMirror(this IServiceCollection services, Action<WebMirrorOptions> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new WebMirrorOptions();
        configure?.Invoke(options);
        services.AddSingleton(provider =>
        {
            string off = options.Apply(provider.GetService<IConfiguration>()?.GetSection(WebMirrorOptions.Section));
            return new WebMirrorService(options, off);
        });
        services.AddSingleton<IUiPageCompanion>(provider => provider.GetRequiredService<WebMirrorService>());
        return services;
    }
}

/// <summary>How the web mirror serves (<see cref="WebMirrorServices.AddWebMirror"/>), each also a key of the configuration's <see cref="Section"/>.</summary>
public sealed class WebMirrorOptions
{
    /// <summary>The configuration's section whose keys are these options' names (<c>BlazorNative:WebMirror:Port</c>).</summary>
    public const string Section = "BlazorNative:WebMirror";

    /// <summary>Whether it serves; true, the default. False offers the mirror off, for configuration to turn on (<c>Enabled=true</c>, <c>BLAZOR_NATIVE_WEB_MIRROR=on</c>).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The address to listen on; null, the default, listens on every interface (dual-mode IPv6, or IPv4 where IPv6 is
    /// unavailable). Configured as an address, or <c>address:port</c> (<c>[address]:port</c> for IPv6), which sets
    /// <see cref="Port"/> too unless the configuration's <c>Port</c> is set.
    /// </summary>
    /// <remarks>
    /// The mirror has no authentication: whoever can reach the address and port sees and drives the app. Bind
    /// <see cref="IPAddress.Loopback"/> for this machine only; an app served wider brings its own login.
    /// </remarks>
    public IPAddress Address { get; set; }

    /// <summary>The port to listen on; 0, the default, takes a free one; else from 1024 to 65535.</summary>
    public int Port { get; set; }

    /// <summary>
    /// Called on the UI thread with the viewers' URL once the mirror serves (the loopback's when bound to every
    /// interface); unless set, the URLs are printed on the console.
    /// </summary>
    public Action<string> Started { get; set; }

    /// <summary>
    /// The most viewers' WebSockets at once, each frame of a viewer's page one of its own (Web-Mirror-Plan.md WM5);
    /// another is refused (503) until one closes.
    /// </summary>
    public int MaxViewers { get; set; } = 32;

    /// <summary>
    /// The most bytes queued for a viewer and not yet taken by its socket. A viewer that falls further behind (a stalled
    /// tab, a slow link under a flood of changes) is dropped, its queue freed, and its script reconnects for a fresh
    /// snapshot (Web-Mirror-Plan.md WM4); a message alone in the queue is always taken, however large. The same bounds a
    /// viewer's own messages waiting for the app, which takes them before it draws (a minimised or suspended app takes
    /// none): past it that viewer's connection is closed.
    /// </summary>
    public int MaxQueuedBytes { get; set; } = 4 << 20;

    /// <summary>The most messages a viewer may send in a second; more closes its connection.</summary>
    public int MaxMessagesPerSecond { get; set; } = 400;

    /// <summary>The largest message a viewer may send (a field's value crosses whole with each event on it); a larger one, or more than 16 of them a second, closes its connection.</summary>
    public int MaxMessageBytes { get; set; } = 1 << 20;

    /// <summary>
    /// A published Blazor WebAssembly build of the app (its <c>wwwroot</c>), served read-only at <see cref="WebAppPath"/>
    /// beside the mirror: each browser there runs the app itself, a session of its own. Null, the default, serves none; a
    /// relative path is the app's directory's (<see cref="UiHost.AppDirectory"/>).
    /// </summary>
    /// <remarks>
    /// Built for <c>/</c>, as Blazor's templates are: its HTML pages are served with <c>&lt;base href="/"&gt;</c> as
    /// <see cref="WebAppPath"/>, and a path without an extension under it is its <c>index.html</c>, the app's routes.
    /// </remarks>
    public string WebAppFolder { get; set; }

    /// <summary>Where <see cref="WebAppFolder"/> is served: an absolute path ending in <c>/</c>, outside the app's own base.</summary>
    public string WebAppPath { get; set; } = "/web/";

    /// <summary>This machine's addresses for the URLs listed; null, the default, its interfaces'. Tests stand in a network that changes.</summary>
    internal Func<IEnumerable<IPAddress>> MachineAddresses { get; set; }

    /// <summary>
    /// The settings of <paramref name="section"/> over these options, each one that does not read as its option's value
    /// reported and left as it was. Why the mirror is off when the section turned it off; else null.
    /// </summary>
    internal string Apply(IConfiguration section)
    {
        if (section == null)
            return null;
        string off = null;
        Read<bool>(section, nameof(Enabled), "true or false", bool.TryParse, on =>
        {
            Enabled = on;
            off = on ? null : $"{Section}:{nameof(Enabled)}=false";
        });
        Read(section, nameof(Address), "an IP address or address:port ([address]:port for IPv6)", (string value, out (IPAddress Address, int? Port) endpoint) =>
            TryAddressOf(value, out endpoint.Address, out endpoint.Port), endpoint =>
        {
            Address = endpoint.Address;
            if (endpoint.Port is { } port)
                Port = port;
        });
        Read<int>(section, nameof(Port), "0 or a port from 1024 to 65535", TryPort, port => Port = port);
        // Empty: no web app served.
        Read(section, nameof(WebAppFolder), "a folder", (string value, out string folder) =>
        {
            folder = value.Length > 0 ? Path.GetFullPath(value, UiHost.AppDirectory) : null;
            return true;
        }, folder => WebAppFolder = folder);
        Read(section, nameof(WebAppPath), "a path", (string value, out string path) =>
        {
            path = value;
            return value.Length > 0;
        }, path => WebAppPath = path);
        Read<int>(section, nameof(MaxViewers), "a count above 0", TryCount, count => MaxViewers = count);
        Read<int>(section, nameof(MaxQueuedBytes), "a count above 0", TryCount, count => MaxQueuedBytes = count);
        Read<int>(section, nameof(MaxMessagesPerSecond), "a count above 0", TryCount, count => MaxMessagesPerSecond = count);
        Read<int>(section, nameof(MaxMessageBytes), "a count above 0", TryCount, count => MaxMessageBytes = count);
        return Enabled ? null : off;
    }

    private delegate bool Parse<T>(string value, out T parsed);

    private static void Read<T>(IConfiguration section, string key, string expected, Parse<T> parse, Action<T> set)
    {
        if (section[key] is not { } value)
            return;
        if (parse(value.Trim(), out T parsed))
            set(parsed);
        else
            Console.WriteLine($"web mirror: {Section}:{key}={value} is not {expected}: left as the app's startup sets it");
    }

    private static bool TryCount(string value, out int count)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count) && count > 0;

    /// <summary>A port: 0 (a free one), or from 1024 to 65535.</summary>
    internal static bool TryPort(string value, out int port)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is 0 or >= 1024 and <= 65535;

    /// <summary>
    /// <see cref="Address"/>'s setting: an IP address (an IPv6 one bare or in brackets), or <c>address:port</c> with an IPv6
    /// address in brackets, the port as <see cref="TryPort"/> takes it. A bare number is a port, not an address, and false.
    /// </summary>
    internal static bool TryAddressOf(string value, out IPAddress address, out int? port)
    {
        (IPAddress Address, int? Port)? parsed = AddressOf(value?.Trim() ?? "");
        (address, port) = parsed ?? (null, null);
        return parsed != null;
    }

    private static (IPAddress Address, int? Port)? AddressOf(string value)
    {
        if (value.Length == 0 || value.All(char.IsAsciiDigit))
            return null;
        int colon = value.LastIndexOf(':');
        bool bracketed = value[0] == '[';
        if (colon < 0 || !bracketed && value.IndexOf(':') != colon)
            return IPAddress.TryParse(value, out IPAddress bare) ? (bare, null) : null;
        if (bracketed && value[^1] == ']')
            return IPAddress.TryParse(value[1..^1], out IPAddress v6) && v6.AddressFamily == AddressFamily.InterNetworkV6 ? (v6, null) : null;
        string host = value[..colon];
        bool hostBracketed = host.Length > 2 && host[0] == '[' && host[^1] == ']';
        return IPAddress.TryParse(hostBracketed ? host[1..^1] : host, out IPAddress named) && hostBracketed == (named.AddressFamily == AddressFamily.InterNetworkV6)
            && TryPort(value[(colon + 1)..], out int port) ? (named, port) : null;
    }
}
