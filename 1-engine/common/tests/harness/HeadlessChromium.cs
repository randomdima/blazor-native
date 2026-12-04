// Headless Chromium as the engine's references see it, for the file-based programs that compare with it (`#:include`):
// the reference harness (ui-reference.cs) and the hosting model's proof (3-framework/components/tests/hosting-templates.cs).
// Takes Repository.cs too.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

/// <summary>Chromium's command line, preferences and fonts, set so its pages render as the engine renders them (UI-Engine-Plan.md §8).</summary>
static class HeadlessChromium
{
    /// <summary>The vendored fonts, the only ones Chromium is offered.</summary>
    public static readonly string Fonts = Path.Combine(Repository.Root, "1-engine/text/fonts");

    // UI-Engine-Plan.md §8. Measured in U1.0 with Chromium 158 headless: only --disable-font-subpixel-positioning changes
    // the output (with it, text advances are fractional, unhinted, in 1/64 px, as the engine lays them out; without it they
    // snap to whole pixels). Headless already renders unhinted grayscale text in sRGB, so the others change nothing; they
    // stay to pin that down should a later Chromium differ.
    public static readonly string[] Flags =
    [
        "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--disable-extensions",
        "--font-render-hinting=none", "--disable-font-subpixel-positioning", "--disable-lcd-text",
        "--force-device-scale-factor=1", "--force-color-profile=srgb",
    ];

    // Chromium's font preferences, set to the engine's defaults: unstyled text is Liberation Sans, and monospace text has
    // the same 16 px default as any other (Chromium's own 13 px "fixed" default is a legacy the engine does not copy).
    public const string Preferences = """
        {"webkit": {"webprefs": {
          "fonts": {"standard": {"Zyyy": "Liberation Sans"}, "sansserif": {"Zyyy": "Liberation Sans"}, "serif": {"Zyyy": "Liberation Sans"},
                    "fixed": {"Zyyy": "Liberation Mono"}},
          "default_font_size": 16, "default_fixed_font_size": 16}}}
        """;

    public static string RatioText(double ratio) => ratio.ToString(CultureInfo.InvariantCulture);

    /// <summary><see cref="Flags"/> at a device pixel ratio.</summary>
    public static string[] FlagsAt(double ratio) =>
        [.. Flags.Select(f => f.StartsWith("--force-device-scale-factor=", StringComparison.Ordinal) ? $"--force-device-scale-factor={RatioText(ratio)}" : f)];

    /// <summary>Chromium on the PATH (chromium-browser, chromium, google-chrome), or null.</summary>
    public static string Find()
    {
        foreach (string name in new[] { "chromium-browser", "chromium", "google-chrome" })
            foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string path = Path.Combine(folder, name);
                if (File.Exists(path) && (OperatingSystem.IsWindows()
                    || (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                    return path;
            }
        return null;
    }

    /// <summary>
    /// A fontconfig file that offers Chromium the vendored fonts and nothing else, the generic families mapped to them, and
    /// renders them unhinted and greyscale as the engine does: Chromium takes hinting from fontconfig (whose default hints),
    /// not from --font-render-hinting.
    /// </summary>
    public static string FontsConfig(string work)
    {
        string path = Path.Combine(work, "fonts.conf");
        File.WriteAllText(path, $"""
            <?xml version="1.0"?>
            <!DOCTYPE fontconfig SYSTEM "fonts.dtd">
            <fontconfig>
              <dir>{Fonts}</dir>
              <cachedir>{Path.Combine(work, "fontcache")}</cachedir>
              <alias><family>sans-serif</family><prefer><family>Liberation Sans</family></prefer></alias>
              <alias><family>serif</family><prefer><family>Liberation Sans</family></prefer></alias>
              <alias><family>monospace</family><prefer><family>Liberation Mono</family></prefer></alias>
              <alias><family>system-ui</family><prefer><family>Liberation Sans</family></prefer></alias>
              <match target="pattern">
                <edit name="hinting" mode="assign"><bool>false</bool></edit>
                <edit name="hintstyle" mode="assign"><const>hintnone</const></edit>
                <edit name="antialias" mode="assign"><bool>true</bool></edit>
                <edit name="rgba" mode="assign"><const>none</const></edit>
              </match>
            </fontconfig>

            """);
        return path;
    }

    /// <summary>A profile under <paramref name="work"/> with <see cref="Preferences"/>; its folder, for --user-data-dir.</summary>
    public static string Profile(string work)
    {
        string profile = Path.Combine(work, "profile");
        Directory.CreateDirectory(Path.Combine(profile, "Default"));
        File.WriteAllText(Path.Combine(profile, "Default", "Preferences"), JsonNode.Parse(Preferences).ToJsonString());
        return profile;
    }
}

/// <summary>
/// One page of headless Chromium driven over the DevTools protocol (Hosting-Model-Plan.md HM9): a whole app is navigated,
/// waited on, clicked and shot, which the command line cannot do. Started with <see cref="HeadlessChromium"/>'s flags,
/// preferences and fonts, its viewport set to a size in CSS px at a ratio.
/// </summary>
sealed class DevToolsPage : IDisposable
{
    private readonly Process _browser;
    private readonly ClientWebSocket _socket = new ClientWebSocket();
    private readonly List<string> _log = [];
    private int _id;

    private DevToolsPage(Process browser) => _browser = browser;

    /// <summary>Chromium with one blank page of <paramref name="width"/>×<paramref name="height"/> CSS px at <paramref name="ratio"/>; its files in <paramref name="work"/>.</summary>
    public static DevToolsPage Launch(string browser, string work, int width, int height, double ratio)
    {
        Directory.CreateDirectory(work);
        var start = new ProcessStartInfo(browser) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in (string[])[.. HeadlessChromium.FlagsAt(ratio), $"--user-data-dir={HeadlessChromium.Profile(work)}",
            $"--window-size={width},{height}", "--remote-debugging-port=0", "about:blank"])
            start.ArgumentList.Add(argument);
        start.Environment["FONTCONFIG_FILE"] = HeadlessChromium.FontsConfig(work);
        var page = new DevToolsPage(Process.Start(start));
        using var listening = new ManualResetEventSlim();
        string endpoint = null;
        page._browser.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (page._log)
                page._log.Add(e.Data);
            const string Prefix = "DevTools listening on ";
            if (e.Data.StartsWith(Prefix, StringComparison.Ordinal))
            {
                endpoint = e.Data[Prefix.Length..].Trim();
                listening.Set();
            }
        };
        page._browser.OutputDataReceived += (_, _) => { };
        page._browser.BeginErrorReadLine();
        page._browser.BeginOutputReadLine();
        try
        {
            if (!listening.Wait(TimeSpan.FromSeconds(60)))
                throw new TimeoutException($"Chromium did not open its DevTools endpoint within 60 s: {page.Log()}");
            var browserUri = new Uri(endpoint);
            using var http = new HttpClient();
            JsonArray targets = JsonNode.Parse(http.GetStringAsync($"http://{browserUri.Authority}/json/list").GetAwaiter().GetResult()).AsArray();
            string pageSocket = targets.First(t => t["type"]?.GetValue<string>() == "page")["webSocketDebuggerUrl"].GetValue<string>();
            page._socket.Options.KeepAliveInterval = TimeSpan.Zero;
            page._socket.ConnectAsync(new Uri(pageSocket), CancellationToken.None).GetAwaiter().GetResult();
            page.Send("Emulation.setDeviceMetricsOverride", new JsonObject { ["width"] = width, ["height"] = height, ["deviceScaleFactor"] = ratio, ["mobile"] = false });
            // A headless page never has the window's focus, so nothing in it matches :focus; a window being used has it.
            page.Send("Emulation.setFocusEmulationEnabled", new JsonObject { ["enabled"] = true });
            return page;
        }
        catch
        {
            page.Dispose();
            throw;
        }
    }

    /// <summary>What Chromium wrote to its error stream, its last lines.</summary>
    public string Log()
    {
        lock (_log)
            return string.Join('\n', _log.TakeLast(20));
    }

    /// <summary>Sends a command and returns its result; events that come before it are passed over.</summary>
    public JsonNode Send(string method, JsonObject parameters = null)
    {
        int id = ++_id;
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, timeout.Token).GetAwaiter().GetResult();
        var buffer = new byte[1 << 16];
        while (true)
        {
            using var received = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = _socket.ReceiveAsync(buffer, timeout.Token).GetAwaiter().GetResult();
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException($"Chromium closed its DevTools connection: {Log()}");
                received.Write(buffer, 0, part.Count);
            }
            while (!part.EndOfMessage);
            JsonNode reply = JsonNode.Parse(received.ToArray());
            if (reply["id"]?.GetValue<int>() != id)
                continue;
            if (reply["error"] is { } error)
                throw new InvalidOperationException($"{method}: {error.ToJsonString()}");
            return reply["result"];
        }
    }

    /// <summary>Goes to <paramref name="url"/> and waits for its document to load.</summary>
    public void Navigate(string url)
    {
        Send("Page.navigate", new JsonObject { ["url"] = url });
        if (!WaitFor("document.readyState === 'complete' && location.href !== 'about:blank'", TimeSpan.FromSeconds(60)))
            throw new TimeoutException($"{url} did not load within 60 s");
    }

    /// <summary>The value of a script expression, a promise awaited; null for undefined.</summary>
    public JsonNode Evaluate(string expression)
    {
        JsonNode result = Send("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true });
        if (result["exceptionDetails"] is { } exception)
            throw new InvalidOperationException($"{expression}: {exception.ToJsonString()}");
        return result["result"]?["value"];
    }

    /// <summary>Whether <paramref name="condition"/> became true within <paramref name="timeout"/>, polled every 50 ms.</summary>
    public bool WaitFor(string condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            if (Evaluate($"!!({condition})")?.GetValue<bool>() == true)
                return true;
            Thread.Sleep(50);
        }
        while (clock.Elapsed < timeout);
        return false;
    }

    /// <summary>
    /// Waits until the page has fetched nothing new for <paramref name="quiet"/> (its resource timings stay as many), at most
    /// <paramref name="timeout"/>: a WebAssembly runtime downloaded and a circuit's negotiation done.
    /// </summary>
    public void WaitForQuiet(TimeSpan quiet, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        var since = Stopwatch.StartNew();
        int count = -1;
        while (clock.Elapsed < timeout && since.Elapsed < quiet)
        {
            int now = Evaluate("performance.getEntriesByType('resource').length").GetValue<int>();
            if (now != count)
                (count, since) = (now, Stopwatch.StartNew());
            Thread.Sleep(100);
        }
    }

    /// <summary>The viewport as a PNG, in device px.</summary>
    public byte[] Screenshot() => Convert.FromBase64String(Send("Page.captureScreenshot", new JsonObject { ["format"] = "png" })["data"].GetValue<string>());

    /// <summary>A primary-button click at a point in CSS px, through Chromium's input path.</summary>
    public void Click(double x, double y)
    {
        foreach (string type in (string[])["mouseMoved", "mousePressed", "mouseReleased"])
        {
            var parameters = new JsonObject { ["type"] = type, ["x"] = x, ["y"] = y };
            if (type != "mouseMoved")
                (parameters["button"], parameters["clickCount"]) = ("left", 1);
            Send("Input.dispatchMouseEvent", parameters);
        }
    }

    /// <summary>Types <paramref name="text"/> to the focused element through Chromium's input path, a key with its character at a time.</summary>
    public void Type(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            string character = rune.ToString();
            Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyDown", ["key"] = character, ["text"] = character });
            Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyUp", ["key"] = character });
        }
    }

    /// <summary>Presses and releases a key that types nothing: its DOM key name, and Windows' virtual key code, which Chromium's editing reads (37: ArrowLeft).</summary>
    public void Press(string key, int keyCode)
    {
        foreach (string type in (string[])["rawKeyDown", "keyUp"])
            Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = type, ["key"] = key, ["code"] = key, ["windowsVirtualKeyCode"] = keyCode });
    }

    public void Dispose()
    {
        _socket.Dispose();
        try
        {
            if (!_browser.HasExited)
                _browser.Kill(entireProcessTree: true);
            _browser.WaitForExit(10_000);
        }
        catch (InvalidOperationException)
        {
        }
        _browser.Dispose();
    }
}
