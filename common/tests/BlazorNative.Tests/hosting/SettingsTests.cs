using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Tests.Components;
using BlazorNative.Text;
using BlazorNative.WebMirror;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.Tests;

/// <summary>
/// A native app's modes as .NET configuration (Hosting-Model-Plan.md §4): Blazor Native's settings from the app's JSON
/// files, the environment, the variables read before as aliases, and the command line, later winning; the web mirror only
/// where the app's startup offers it (Web-Mirror-Plan.md §4); each build's own files (BlazorNative.Sdk).
/// </summary>
[Collection(TextPorts.Collection)]
public class SettingsTests
{
    /// <summary>The configuration as <see cref="BlazorNativeHostBuilder.CreateDefault"/> composes it, from these files' JSON, variables and arguments.</summary>
    private static IConfiguration Settings(string[] json, Dictionary<string, string> variables, params string[] args)
    {
        string folder = Repository.Path(".tmp", "settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var files = new List<string>();
        foreach (string text in json)
        {
            files.Add(Path.Combine(folder, $"appsettings{files.Count}.json"));
            File.WriteAllText(files[^1], text);
        }
        var configuration = new ConfigurationManager();
        BlazorNativeHostBuilder.AddSettings(configuration, files, args, new Hashtable(variables));
        Directory.Delete(folder, true);
        return configuration;
    }

    [Fact]
    public void LaterSourcesWin()
    {
        string[] json = ["""{ "BlazorNative": { "Platform": "X11", "StartPath": "counter", "WebMirror": { "MaxViewers": 5 } } }""",
            """{ "BlazorNative": { "Platform": "Win32" } }"""];
        var environment = new Dictionary<string, string>();
        Assert.Equal("Win32", Settings(json, environment)[BlazorNativeSettings.Platform]);              // the wwwroot's after the app folder's
        environment["BlazorNative__Platform"] = "Wayland";
        Assert.Equal("Wayland", Settings(json, environment)[BlazorNativeSettings.Platform]);
        environment["BLAZOR_NATIVE_PLATFORM"] = "Headless";
        Assert.Equal("Headless", Settings(json, environment)[BlazorNativeSettings.Platform]);
        IConfiguration all = Settings(json, environment, "--BlazorNative:Platform=Default");
        Assert.Equal("Default", all[BlazorNativeSettings.Platform]);
        Assert.Equal("counter", all[BlazorNativeSettings.StartPath]);                              // what no later source names stays
        Assert.Equal("5", all[BlazorNativeSettings.WebMirror + ":MaxViewers"]);
    }

    [Theory]
    [InlineData("off", "false", null, null)]
    [InlineData(" OFF ", "false", null, null)]
    [InlineData("0", "false", null, null)]
    [InlineData("no", "false", null, null)]
    [InlineData("false", "false", null, null)]
    [InlineData("on", "true", null, null)]
    [InlineData("8123", "true", null, "8123")]
    [InlineData("127.0.0.1:0", "true", "127.0.0.1:0", "0")]
    [InlineData("[::1]:8123", "true", "[::1]:8123", "8123")]
    [InlineData("::1", "true", "::1", null)]
    [InlineData("yes", "true", "yes", null)]
    [InlineData("", null, null, null)]
    public void TheMirrorsVariableIsAnAliasOfItsSettings(string value, string enabled, string address, string port)
    {
        IConfiguration settings = Settings([], new() { ["BLAZOR_NATIVE_WEB_MIRROR"] = value });
        Assert.Equal(enabled, settings[BlazorNativeSettings.WebMirrorEnabled]);
        Assert.Equal(address, settings[BlazorNativeSettings.WebMirrorAddress]);
        Assert.Equal(port, settings[BlazorNativeSettings.WebMirrorPort]);
    }

    [Fact]
    public void ThePlatformAndStartVariablesAreAliases()
    {
        IConfiguration settings = Settings([], new() { ["BLAZOR_NATIVE_PLATFORM"] = "Headless", ["BLAZOR_NATIVE_START"] = "weather" });
        Assert.Equal("Headless", settings[BlazorNativeSettings.Platform]);
        Assert.Equal("weather", settings[BlazorNativeSettings.StartPath]);
        Assert.Null(Settings([], new() { ["BLAZOR_NATIVE_PLATFORM"] = "" })[BlazorNativeSettings.Platform]);
    }

    /// <summary>Whoever runs an app that offers the mirror decides: the configuration turns it off, or replaces what it names.</summary>
    [Theory]
    [InlineData(null, true, "127.0.0.1", 5000)]
    [InlineData("off", false, "127.0.0.1", 5000)]
    [InlineData("on", true, "127.0.0.1", 5000)]
    [InlineData("8123", true, "127.0.0.1", 8123)]
    [InlineData("0.0.0.0:0", true, "0.0.0.0", 0)]
    [InlineData("[::]:8123", true, "::", 8123)]
    [InlineData("yes", true, "127.0.0.1", 5000)]
    public void TheConfigurationWinsOverTheStartupsOptions(string variable, bool enabled, string address, int port)
    {
        var options = new WebMirrorOptions { Address = IPAddress.Loopback, Port = 5000 };
        string off = options.Apply(Settings([], variable == null ? [] : new() { ["BLAZOR_NATIVE_WEB_MIRROR"] = variable }).GetSection(WebMirrorOptions.Section));
        Assert.Equal(enabled, options.Enabled);
        Assert.Equal(enabled ? null : "BlazorNative:WebMirror:Enabled=false", off);
        Assert.Equal(address, options.Address?.ToString());
        Assert.Equal(port, options.Port);
    }

    [Fact]
    public void EveryOptionIsASetting()
    {
        var options = new WebMirrorOptions();
        options.Apply(Settings(["""
            { "BlazorNative": { "WebMirror": { "Enabled": "true", "Address": "127.0.0.1:9000", "WebAppFolder": "web/wwwroot", "WebAppPath": "/wasm/",
              "MaxViewers": "3", "MaxQueuedBytes": "4096", "MaxMessagesPerSecond": "20", "MaxMessageBytes": "2048" } } }
            """], new() { ["BlazorNative__WebMirror__Port"] = "9001" }).GetSection(WebMirrorOptions.Section));
        Assert.True(options.Enabled);
        Assert.Equal(IPAddress.Loopback, options.Address);
        Assert.Equal(9001, options.Port);                                // Port, set, over the address's
        Assert.Equal(Path.Combine(UiHost.AppDirectory, "web", "wwwroot"), options.WebAppFolder);
        Assert.Equal("/wasm/", options.WebAppPath);
        Assert.Equal((3, 4096, 20, 2048), (options.MaxViewers, options.MaxQueuedBytes, options.MaxMessagesPerSecond, options.MaxMessageBytes));

        var unread = new WebMirrorOptions { Port = 5000 };
        unread.Apply(Settings(["""{ "BlazorNative": { "WebMirror": { "Enabled": "maybe", "Port": "80", "MaxViewers": "0" } } }"""], []).GetSection(WebMirrorOptions.Section));
        Assert.True(unread.Enabled);
        Assert.Equal(5000, unread.Port);
        Assert.Equal(32, unread.MaxViewers);
    }

    [Theory]
    [InlineData("127.0.0.1", true, "127.0.0.1", null)]
    [InlineData("::1", true, "::1", null)]
    [InlineData("[::1]", true, "::1", null)]
    [InlineData("127.0.0.1:8123", true, "127.0.0.1", 8123)]
    [InlineData("0.0.0.0:0", true, "0.0.0.0", 0)]
    [InlineData("[::1]:8123", true, "::1", 8123)]
    [InlineData("[::]:8123", true, "::", 8123)]
    [InlineData("8123", false, null, null)]
    [InlineData("127.0.0.1:80", false, null, null)]
    [InlineData("127.0.0.1:70000", false, null, null)]
    [InlineData("[127.0.0.1]:8123", false, null, null)]
    [InlineData("example.org:8123", false, null, null)]
    [InlineData("127.0.0.1:", false, null, null)]
    [InlineData("yes", false, null, null)]
    [InlineData("", false, null, null)]
    public void TheAddressSettingNamesAnAddressAndAPort(string value, bool valid, string address, int? port)
    {
        Assert.Equal(valid, WebMirrorOptions.TryAddressOf(value, out IPAddress parsed, out int? parsedPort));
        Assert.Equal(address, parsed?.ToString());
        Assert.Equal(port, parsedPort);
    }

    private static BlazorNativeHost Start(IEnumerable<KeyValuePair<string, string>> settings, Action<BlazorNativeHostBuilder> configure = null)
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.HostPageMarkup = "<!DOCTYPE html><html><head><base href=\"/\" /></head><body><div id=\"app\"></div></body></html>";
        builder.StartPath = "counter";
        builder.RootComponents.Add<HostedRoutes>("#app");
        builder.RootComponents.Add<HeadOutlet>("head::after");
        builder.Configuration.AddInMemoryCollection(settings);
        configure?.Invoke(builder);
        BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        return host;
    }

    /// <summary>The mirror has no login, so configuration alone, the variable among it, never starts one the app does not register.</summary>
    [Fact]
    public void TheConfigurationAloneStartsNoMirror()
    {
        using BlazorNativeHost host = Start(BlazorNativeSettings.Aliases(name => name == BlazorNativeHost.WebMirrorVariable ? "127.0.0.1:0" : null));
        Assert.Null(host.Services.GetService<WebMirrorService>());
        Assert.Empty(host.Services.GetServices<IUiPageCompanion>());
        Assert.True(BlazorNativeHost.WebMirrorNotOffered(host.Configuration, []));
        Assert.False(BlazorNativeHost.WebMirrorNotOffered(Settings([], new() { ["BLAZOR_NATIVE_WEB_MIRROR"] = "off" }), []));
        Assert.False(BlazorNativeHost.WebMirrorNotOffered(Settings([], []), []));
    }

    [Fact]
    public void OffStopsAnOfferedMirrorAndOnStartsOneOfferedOff()
    {
        string url = null;
        using (BlazorNativeHost host = Start(BlazorNativeSettings.Aliases(name => name == BlazorNativeHost.WebMirrorVariable ? "off" : null),
            builder => builder.Services.AddWebMirror(options =>
            {
                options.Address = IPAddress.Loopback;
                options.Started = started => url = started;
            })))
        {
            WebMirrorService mirror = host.Services.GetRequiredService<WebMirrorService>();
            Assert.Null(mirror.Url);
            Assert.Empty(mirror.Urls);
            Assert.Null(url);
            Assert.False(BlazorNativeHost.WebMirrorNotOffered(host.Configuration, host.Services.GetServices<IUiPageCompanion>()));
        }
        using (BlazorNativeHost host = Start(BlazorNativeSettings.Aliases(name => name == BlazorNativeHost.WebMirrorVariable ? "127.0.0.1:0" : null),
            builder => builder.Services.AddWebMirror(options =>
            {
                options.Enabled = false;
                options.Started = started => url = started;
            })))
        {
            WebMirrorService mirror = host.Services.GetRequiredService<WebMirrorService>();
            Assert.StartsWith("http://127.0.0.1:", mirror.Url);
            Assert.Equal(mirror.Url, url);
        }
    }

    /// <summary>
    /// BlazorNative.Sdk's build files: UiDemo's project, evaluated natively and for the web, compiles <c>*.Native.cs</c>
    /// natively only and <c>*.Web.cs</c> in the web build only; its other files in both.
    /// </summary>
    [Fact]
    public async Task EachBuildCompilesItsOwnFiles()
    {
        static async Task<string[]> Compiled(bool native)
        {
            string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var start = new ProcessStartInfo(dotnet, ["msbuild", Repository.Path("4-apps/uidemo/UiDemo/UiDemo.csproj"), "-getItem:Compile", $"-p:BlazorNative={(native ? "true" : "false")}", "-nologo"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start)!;
            Task<string> error = process.StandardError.ReadToEndAsync();
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, output + await error);
            using JsonDocument items = JsonDocument.Parse(output);
            return [.. items.RootElement.GetProperty("Items").GetProperty("Compile").EnumerateArray().Select(item => Path.GetFileName(item.GetProperty("Identity").GetString()))];
        }
        string[][] builds = await Task.WhenAll(Compiled(true), Compiled(false));
        (string[] native, string[] web) = (builds[0], builds[1]);
        Assert.Contains("Program.cs", native);
        Assert.Contains("Program.Native.cs", native);
        Assert.Contains("EngineServices.Native.cs", native);
        Assert.DoesNotContain(native, file => file.EndsWith(".Web.cs", StringComparison.Ordinal));
        Assert.Contains("Program.cs", web);
        Assert.Contains("Program.Web.cs", web);
        Assert.Contains("BrowserServices.Web.cs", web);
        Assert.DoesNotContain(web, file => file.EndsWith(".Native.cs", StringComparison.Ordinal));
    }
}
