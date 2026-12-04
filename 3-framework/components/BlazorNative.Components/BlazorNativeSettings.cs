using System.Collections;
using BlazorNative.App;
using Microsoft.Extensions.Configuration;

namespace BlazorNative.Components;

/// <summary>
/// The settings a native app reads from <see cref="BlazorNativeHostBuilder.Configuration"/> (Hosting-Model-Plan.md §4), under
/// <c>BlazorNative</c>: from the app's <c>appsettings.json</c>, the environment (<c>BlazorNative__WebMirror__Enabled=false</c>)
/// and the command line (<c>--BlazorNative:Platform=Headless</c>), each later source winning. The variables read before
/// configuration was (<c>BLAZOR_NATIVE_PLATFORM</c>, <c>BLAZOR_NATIVE_START</c>, <c>BLAZOR_NATIVE_WEB_MIRROR</c>) are
/// aliases, mapped in after the environment's own form and before the command line.
/// </summary>
/// <remarks>
/// The web mirror's keys are read only when the app's startup registers the mirror (<c>AddWebMirror</c>): configuration
/// adjusts or turns off a mirror the app offers, and never starts one it does not (Web-Mirror-Plan.md §4).
/// </remarks>
public static class BlazorNativeSettings
{
    /// <summary>The platform a window opens on: a platform's name (<c>Headless</c>, <c>X11</c>), or <c>Default</c> for the session's (<see cref="UiHost.ConfiguredPlatform"/>).</summary>
    public const string Platform = "BlazorNative:Platform";

    /// <summary>The route the app starts at (<see cref="BlazorNativeHostBuilder.StartPath"/>).</summary>
    public const string StartPath = "BlazorNative:StartPath";

    /// <summary>The web mirror's section: <c>Enabled</c>, <c>Address</c>, <c>Port</c>, <c>WebAppFolder</c>, <c>WebAppPath</c> and its limits, as its options name them.</summary>
    public const string WebMirror = "BlazorNative:WebMirror";

    /// <summary>Whether a mirror the app registered serves; true by default.</summary>
    public const string WebMirrorEnabled = WebMirror + ":Enabled";

    /// <summary>The mirror's address: an IP address, or <c>address:port</c> (<c>[address]:port</c> for IPv6).</summary>
    public const string WebMirrorAddress = WebMirror + ":Address";

    /// <summary>The mirror's port: 0 for a free one, or 1024 to 65535.</summary>
    public const string WebMirrorPort = WebMirror + ":Port";

    /// <summary>
    /// The configuration's sources from the environment: its variables in .NET's form (<c>__</c> for <c>:</c>), then the
    /// aliases (<see cref="Aliases"/>). <paramref name="variables"/> stands in for the process's, for tests.
    /// </summary>
    internal static void AddEnvironment(IConfigurationBuilder configuration, IDictionary variables = null)
    {
        if (variables == null)
            configuration.AddEnvironmentVariables();
        else
            configuration.AddInMemoryCollection(variables.Cast<DictionaryEntry>().Select(v => KeyValuePair.Create(((string)v.Key).Replace("__", ":"), (string)v.Value)));
        configuration.AddInMemoryCollection(Aliases(name => variables != null ? variables[name] as string : Environment.GetEnvironmentVariable(name)));
    }

    /// <summary>
    /// The aliases' settings: <c>BLAZOR_NATIVE_PLATFORM</c> is <see cref="Platform"/>, <c>BLAZOR_NATIVE_START</c>
    /// <see cref="StartPath"/>; <c>BLAZOR_NATIVE_WEB_MIRROR</c> sets <see cref="WebMirrorEnabled"/> (false for <c>off</c>,
    /// <c>0</c>, <c>false</c> or <c>no</c>, else true), and a port's value <see cref="WebMirrorPort"/>, an address's
    /// <see cref="WebMirrorAddress"/>.
    /// </summary>
    internal static Dictionary<string, string> Aliases(Func<string, string> variable)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (variable(UiHost.PlatformVariable) is { Length: > 0 } platform)
            settings[Platform] = platform;
        if (variable(BlazorNativeHostBuilder.StartVariable) is { Length: > 0 } start)
            settings[StartPath] = start;
        if (variable(BlazorNativeHost.WebMirrorVariable) is { } mirror && mirror.Trim() is { Length: > 0 } value)
        {
            bool off = value.ToLowerInvariant() is "0" or "off" or "false" or "no";
            settings[WebMirrorEnabled] = off ? "false" : "true";
            if (!off && value.All(char.IsAsciiDigit))
                settings[WebMirrorPort] = value;
            else if (!off && !value.Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                settings[WebMirrorAddress] = value;
                // Its port as Port too, so that a Port of a source below does not stand beside it.
                int colon = value.LastIndexOf(':');
                if (colon > 0 && (value.IndexOf(':') == colon || value[colon - 1] == ']'))
                    settings[WebMirrorPort] = value[(colon + 1)..];
            }
        }
        return settings;
    }
}
