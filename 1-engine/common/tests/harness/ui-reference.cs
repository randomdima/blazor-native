#!/usr/bin/env -S dotnet run --file
#:include ../../tools/programs/Repository.cs
// The UI engine's reference harness on the host (UI-Engine-Plan.md §9, U1.0): headless Chromium renders each page of
// 1-engine/common/tests/reference/pages with the vendored fonts only, and writes a screenshot, the geometry of every element and
// text line, and every element's computed style, which the engine's tests compare against (geometry exactly, in
// Chromium's 1/64 px units).
//
//   1-engine/common/tests/harness/ui-reference.cs references [NAMES] [--ratio R]...   render the references into 1-engine/common/tests/reference/expected (review before committing)
//   1-engine/common/tests/harness/ui-reference.cs check [NAMES] [--ratio R]...        render again into build/ui-reference and report what differs
//
// Without Chromium both fail, as a check that rendered nothing has proved nothing; BLAZOR_NATIVE_REQUIRE_CHROMIUM=0 lets
// the check pass then, for a machine that has none.
//
// Pages in Ratios are rendered at those device pixel ratios as well (HiDPI-Plan.md H1), as NAME@R.png and NAME@R.json:
// the screenshot in device px, the geometry multiplied into device px (the engine's layout units at that ratio). They
// have no style dump and no states. --ratio limits a run to the ratios named (1 is the plain references).
//
// Pages are the folder's NN-name.html files; its other HTML files are the documents pages show in iframes (Mirror-Plan.md
// N1), which Chromium loads beside them.
//
// A page sets its viewport with <meta name="bn-viewport" content="WIDTHxHEIGHT"> (640x400 otherwise). It may name
// interaction states to render as well (Interaction-Plan.md U3.1), each <meta name="bn-state" content="NAME STATES #ID">:
// NAME.png is the page with the pointer on the element with that id (STATES: hover, or hover,active with a button down
// over it), or with the focus on it (focus,focus-visible: the keyboard's). "NAME scroll #ID X Y" (or "scroll viewport X Y")
// is the page with that element, or the viewport, scrolled to that offset; "NAME check #ID" with that checkbox or radio
// button checked. The command line cannot force a pseudo-class, so the page's :hover and :active become attribute selectors
// that a script sets on the element and its ancestors, which is what those pseudo-classes match.
//
// A page may ask for user preferences with <meta name="bn-media" content="prefers-color-scheme: dark; prefers-reduced-motion:
// reduce"> (Mirror-Plan.md N3): Chromium renders it with the flags that emulate them, and the engine's tests style it with them.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

const string Usage = "usage: ui-reference.cs [-h] [--ratio RATIO] {references,check} [names ...]";
string command = null;
var names = new List<string>();
var ratios = new List<double>();
for (int i = 0; i < args.Length; i++)
{
    string argument = args[i];
    if (argument is "-h" or "--help")
    {
        Console.WriteLine(Usage);
        Console.WriteLine("\nThe UI engine's Chromium references\n\n  --ratio RATIO  only this device pixel ratio (repeatable)");
        return 0;
    }
    if (argument == "--ratio" || argument.StartsWith("--ratio=", StringComparison.Ordinal))
    {
        string value = argument == "--ratio" ? (i + 1 < args.Length ? args[++i] : null) : argument["--ratio=".Length..];
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ratio))
            return UsageError(value is null ? "argument --ratio: expected one argument" : $"argument --ratio: invalid float value: '{value}'");
        ratios.Add(ratio);
    }
    else if (argument.StartsWith('-') && argument.Length > 1)
        return UsageError($"unrecognized arguments: {argument}");
    else if (command is null)
    {
        if (argument is not ("references" or "check"))
            return UsageError($"argument command: invalid choice: '{argument}' (choose from 'references', 'check')");
        command = argument;
    }
    else
        names.Add(argument);
}
if (command is null)
    return UsageError("the following arguments are required: command");

try
{
    List<string> pages = UiReference.PageNames(names);
    return command == "references" ? UiReference.References(pages, ratios) : UiReference.Check(pages, ratios);
}
catch (Exception e)
{
    Console.Error.WriteLine(e is InvalidDataException or InvalidOperationException or TimeoutException ? $"ui-reference: {e.Message}" : e.ToString());
    return 1;
}

static int UsageError(string message)
{
    Console.Error.WriteLine(Usage);
    Console.Error.WriteLine($"ui-reference.cs: error: {message}");
    return 2;
}

static class UiReference
{
    private static readonly string Root = Repository.Root;
    private static readonly string Pages = Path.Combine(Root, "1-engine/common/tests/reference/pages");
    private static readonly string ReferencesFolder = Path.Combine(Root, "1-engine/common/tests/reference/expected");
    private static readonly string Work = Path.Combine(Root, "build/ui-reference");
    private static readonly string Fonts = Path.Combine(Root, "1-engine/text/fonts");
    private static readonly (int Width, int Height) DefaultViewport = (640, 400);
    private const string GeometryId = "__bn_geometry";

    // UI-Engine-Plan.md §8. Measured in U1.0 with Chromium 158 headless: only --disable-font-subpixel-positioning changes
    // the output (with it, text advances are fractional, unhinted, in 1/64 px, as the engine lays them out; without it they
    // snap to whole pixels). Headless already renders unhinted grayscale text in sRGB, so the others change nothing; they
    // stay to pin that down should a later Chromium differ.
    private static readonly string[] Flags =
    [
        "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--disable-extensions",
        "--font-render-hinting=none", "--disable-font-subpixel-positioning", "--disable-lcd-text",
        "--force-device-scale-factor=1", "--force-color-profile=srgb",
    ];

    // The pages rendered at device pixel ratios besides 1 (HiDPI-Plan.md H1, §8): boxes, text, flex, borders and triangles,
    // transforms, inline pieces, and units mixed in calc(); since H2 images (natural sizes and size attributes) and list
    // markers, whose px are the engine's own; since Mirror-Plan N1 frames, whose nested documents follow the host's ratio;
    // since Hosting-Model-Plan HM7 an icon font through @font-face (ER20: sharp at any ratio); since HM5 SVG images,
    // rasterised at the ratio; since HM4 background images and gradients as tiles. Form controls are left out: the pages
    // style them with appearance: none, so neither draws its own parts.
    private static readonly Dictionary<string, double[]> Ratios = new[]
    {
        "01-boxes", "02-text", "03-flex", "07-images", "11-transforms", "15-border-styles", "18-calc", "21-lists", "25-triangles",
        "32-inline-radii", "34-inline-slice", "39-frames", "40-font-face", "42-svg-images",
        "49-backgrounds", "50-background-tiles", "51-background-gradients",
    }.ToDictionary(name => name, _ => new[] { 2, 1.5 });

    // Chromium's font preferences, set to the engine's defaults: unstyled text is Liberation Sans, and monospace text has
    // the same 16 px default as any other (Chromium's own 13 px "fixed" default is a legacy the engine does not copy).
    private const string Preferences = """
        {"webkit": {"webprefs": {
          "fonts": {"standard": {"Zyyy": "Liberation Sans"}, "sansserif": {"Zyyy": "Liberation Sans"}, "serif": {"Zyyy": "Liberation Sans"},
                    "fixed": {"Zyyy": "Liberation Mono"}},
          "default_font_size": 16, "default_fixed_font_size": 16}}}
        """;

    private static readonly (string State, string Attribute)[] StateAttributes =
    [
        ("hover", "data-bn-hover"), ("active", "data-bn-active"), ("focus-visible", "data-bn-focus-visible"), ("focus", "data-bn-focus"),
    ];

    // Walks the document in tree order. Elements: a path of tag:index among element siblings, the border box, and the
    // computed value of every registry longhand. Text nodes with more than white space (not a style's, script's or title's):
    // their text and one rectangle per line fragment. Written into a <script> element whose text the DOM dump carries back;
    // it is added after measuring, so it moves nothing. It runs on load: images have their sizes by then. Boxes are layout's,
    // untransformed: every element's computed style is read first, then transforms are switched off while boxes are measured
    // (getBoundingClientRect would give a transformed box's bounds; the engine's geometry is its layout).
    private static readonly string GeometryScript = $$"""
        <script>
        window.addEventListener("load", function () {
          const properties = {{new JsonArray([.. Longhands().Select(n => (JsonNode)n)]).ToJsonString()}};
          const out = [];
          const styles = [];
          const box = r => [r.x, r.y, r.width, r.height];
          const computedOf = new Map();
          for (const element of document.querySelectorAll("*")) {
            const computed = getComputedStyle(element);
            computedOf.set(element, Object.fromEntries(properties.map(p => [p, computed.getPropertyValue(p)])));
          }
          for (const element of document.querySelectorAll("*")) {
            if (computedOf.get(element).transform !== "none")
              element.style.setProperty("transform", "none", "important");
          }
          function walk(element, path) {
            out.push({ path: path, tag: element.localName, box: box(element.getBoundingClientRect()) });
            styles.push({ path: path, style: computedOf.get(element) });
            const counts = {};
            let text = 0;
            for (const child of element.childNodes) {
              if (child.nodeType === Node.ELEMENT_NODE) {
                if (child.id === "{{GeometryId}}" || child.localName === "script" && child.textContent.indexOf("{{GeometryId}}") >= 0) continue;
                const tag = child.localName;
                counts[tag] = (counts[tag] || 0) + 1;
                walk(child, path + ">" + tag + ":" + (counts[tag] - 1));
              } else if (child.nodeType === Node.TEXT_NODE && !["style", "script", "title"].includes(element.localName)) {
                const index = text++;
                if (!/\S/.test(child.data)) continue;
                const range = document.createRange();
                range.selectNodeContents(child);
                out.push({ path: path + ">#text:" + index, text: child.data, lines: Array.from(range.getClientRects(), box) });
              }
            }
          }
          walk(document.documentElement, "html:0");
          const result = document.createElement("script");
          result.type = "application/json";
          result.id = "{{GeometryId}}";
          result.textContent = JSON.stringify({ viewport: [innerWidth, innerHeight], visual: [visualViewport.width, visualViewport.height], nodes: out, styles: styles });
          document.body.appendChild(result);
        });
        </script>

        """;

    private static readonly Dictionary<double, int> ChromeHeights = [];

    private static string RatioText(double ratio) => ratio.ToString(CultureInfo.InvariantCulture);

    private static string[] FlagsAt(double ratio) =>
        [.. Flags.Select(f => f.StartsWith("--force-device-scale-factor=", StringComparison.Ordinal) ? $"--force-device-scale-factor={RatioText(ratio)}" : f)];

    private static string VariantName(string name, double ratio) => ratio == 1 ? name : $"{name}@{RatioText(ratio)}";

    /// <summary>The longhands of the engine's registry: Chromium's computed value of each is dumped for every element (U1.3's oracle).</summary>
    private static List<string> Longhands()
    {
        var names = new List<string>();
        foreach (string raw in File.ReadLines(Path.Combine(Root, "1-engine/common/BlazorNative/css/properties.txt")))
        {
            string line = raw.Trim();
            if (line.Length > 0 && !line.StartsWith('#') && !line.StartsWith("keywords:", StringComparison.Ordinal) && line.Contains('|')
                && !line.Split('|')[0].Contains('='))
                names.AddRange(line.Split('|')[0].Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        }
        return names;
    }

    private static string Chromium()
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

    private static string Version(string browser) => Execute(browser, ["--version"], 30, null).Stdout.Trim();

    /// <summary>
    /// A fontconfig file that offers Chromium the vendored fonts and nothing else, the generic families mapped to them, and
    /// renders them unhinted and greyscale as the engine does: Chromium takes hinting from fontconfig (whose default hints),
    /// not from --font-render-hinting.
    /// </summary>
    private static string FontsConfig(string work)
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

    private static JsonObject FontDigests()
    {
        var digests = new JsonObject();
        foreach (string path in Directory.GetFiles(Fonts, "*.ttf").Order(StringComparer.Ordinal))
            digests[Path.GetFileName(path)] = Sha256(File.ReadAllBytes(path));
        return digests;
    }

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>The hash of a value: its JSON with every object's keys sorted, compact.</summary>
    private static string Sha256(JsonNode value) => Sha256(Encoding.UTF8.GetBytes(ReferenceJson.Sorted(value).ToJsonString(ReferenceJson.Compact)));

    private record State(string Name, string[] Wanted, string Target, (int X, int Y)? Scroll);

    /// <summary>The page's bn-state variants; Scroll is the offset of "scroll TARGET X Y".</summary>
    private static List<State> States(string html)
    {
        var found = new List<State>();
        foreach (Match meta in Regex.Matches(html, "<meta\\s+name=\"bn-state\"\\s+content=\"([^\"]+)\""))
        {
            string content = meta.Groups[1].Value;
            string[] words = content.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 3)
                throw new InvalidDataException($"bn-state '{content}': expected 'NAME STATES TARGET'");
            (string name, string wanted, string target, string[] rest) = (words[0], words[1], words[2], words[3..]);
            if (wanted == "check")
            {
                if (rest.Length > 0 || !target.StartsWith('#'))
                    throw new InvalidDataException($"bn-state '{content}': a check is 'NAME check #ID'");
                found.Add(new State(name, ["check"], target[1..], null));
                continue;
            }
            if (wanted == "scroll")
            {
                if (rest.Length != 2 || !(target.StartsWith('#') || target == "viewport"))
                    throw new InvalidDataException($"bn-state '{content}': a scroll is 'NAME scroll #ID|viewport X Y'");
                found.Add(new State(name, [], target.TrimStart('#'), (int.Parse(rest[0], CultureInfo.InvariantCulture), int.Parse(rest[1], CultureInfo.InvariantCulture))));
                continue;
            }
            string[] states = wanted.Split(',');
            if (states.Any(w => !StateAttributes.Any(s => s.State == w)) || !target.StartsWith('#') || rest.Length > 0)
                throw new InvalidDataException($"bn-state '{content}': STATES are {string.Join(", ", StateAttributes.Select(s => s.State))} and the target an #id");
            found.Add(new State(name, states, target[1..], null));
        }
        return found;
    }

    private static string Attribute(string state) => StateAttributes.First(s => s.State == state).Attribute;

    private static string ReplaceFirst(string text, string old, string replacement)
    {
        int at = text.IndexOf(old, StringComparison.Ordinal);
        return at < 0 ? text : string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + old.Length));
    }

    /// <summary>
    /// The page as it looks in a state: its state pseudo-classes as attributes, set on the target and its ancestors; or the
    /// target (the viewport) scrolled, once the page is laid out.
    /// </summary>
    private static string StateVariant(string html, State state)
    {
        if (state.Wanted is ["check"])
            return ReplaceFirst(html, "</body>", $"<script>document.getElementById(\"{state.Target}\").checked = true;</script></body>");
        if (state.Scroll is (int x, int y))
        {
            // Headless --screenshot paints nothing after window.scrollTo. Moving the root relatively gives the same
            // picture: the document moves, fixed boxes and the canvas stay, and layout does not change.
            string scroll = state.Target == "viewport"
                ? $"<script>const r = document.documentElement.style; r.position = \"relative\"; r.left = \"{-x}px\"; r.top = \"{-y}px\";</script>"
                : $"<script>document.getElementById(\"{state.Target}\").scrollTo({x}, {y});</script>";
            return ReplaceFirst(html, "</body>", scroll + "</body>");
        }
        html = Regex.Replace(html, "(<style[^>]*>)(.*?)(</style>)", match =>
        {
            string css = match.Groups[2].Value;
            foreach ((string name, string attribute) in StateAttributes)
                css = Regex.Replace(css, $@":{name}(?![\w-])", $"[{attribute}]");
            return match.Groups[1].Value + css + match.Groups[3].Value;
        }, RegexOptions.Singleline);
        // :hover and :active reach the ancestors; :focus and :focus-visible are the element's alone.
        string chain = string.Concat(state.Wanted.Where(s => s is "hover" or "active").Select(s => $"e.setAttribute(\"{Attribute(s)}\", \"\");"));
        string own = string.Concat(state.Wanted.Where(s => s.StartsWith("focus", StringComparison.Ordinal)).Select(s => $"t.setAttribute(\"{Attribute(s)}\", \"\");"));
        string script = $"<script>const t = document.getElementById(\"{state.Target}\"); {own}for (let e = t; e; e = e.parentElement) {{ {chain} }}</script>";
        return ReplaceFirst(html, "</body>", script + "</body>");
    }

    /// <summary>
    /// The Chromium flags that emulate the page's user preferences (Mirror-Plan.md N3), its
    /// <c>&lt;meta name="bn-media" content="prefers-color-scheme: dark; prefers-reduced-motion: reduce"&gt;</c>, which the
    /// engine's tests read too. Chromium 158 has no flag for prefers-contrast alone (--force-high-contrast forces colours as
    /// well), so a page cannot ask for it.
    /// </summary>
    private static string[] MediaFlags(string html)
    {
        Match match = Regex.Match(html, "<meta\\s+name=\"bn-media\"\\s+content=\"([^\"]+)\"");
        if (!match.Success)
            return [];
        var flags = new List<string>();
        foreach (string feature in match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            flags.Add(Regex.Replace(feature, "\\s+", "") switch
            {
                "prefers-color-scheme:dark" => "--blink-settings=preferredColorScheme=0",
                "prefers-color-scheme:light" => "--blink-settings=preferredColorScheme=1",
                "prefers-reduced-motion:reduce" => "--force-prefers-reduced-motion",
                "prefers-reduced-motion:no-preference" => "--force-prefers-no-reduced-motion",
                _ => throw new InvalidDataException($"bn-media '{feature}': the harness emulates prefers-color-scheme (light, dark) and prefers-reduced-motion (reduce, no-preference)"),
            });
        }
        return [.. flags];
    }

    private static (int Width, int Height) Viewport(string html)
    {
        Match match = Regex.Match(html, "<meta\\s+name=\"bn-viewport\"\\s+content=\"(\\d+)x(\\d+)\"");
        return match.Success
            ? (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : DefaultViewport;
    }

    private static (string Stdout, string Stderr) Execute(string file, IEnumerable<string> arguments, int timeoutSeconds, string fontsConfig)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        if (fontsConfig is not null)
            start.Environment["FONTCONFIG_FILE"] = fontsConfig;
        using Process process = Process.Start(start);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{file} {string.Join(' ', arguments)} timed out after {timeoutSeconds} seconds");
        }
        return (stdout.Result, stderr.Result);
    }

    private static (string Stdout, string Stderr) Run(string browser, string work, (int Width, int Height) size, string[] arguments, double ratio = 1)
    {
        string fontsConfig = FontsConfig(work);
        string profile = Path.Combine(work, "profile", "Default");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "Preferences"), JsonNode.Parse(Preferences).ToJsonString());
        string[] command = [.. FlagsAt(ratio), $"--user-data-dir={Path.Combine(work, "profile")}", $"--window-size={size.Width},{size.Height}", .. arguments];
        return Execute(browser, command, 120, fontsConfig);
    }

    private static string Tail(string text) => text.Length > 500 ? text[^500..] : text;

    /// <summary>
    /// How much of a window's height headless Chromium keeps for its own chrome when dumping the DOM (143 px in Chromium
    /// 158), measured once per ratio: --screenshot renders the whole window, so --dump-dom needs a taller one for the same
    /// viewport. At a fractional ratio the chrome is rounded in device px, so it is a pixel off for some heights.
    /// </summary>
    private static int ChromeHeight(string browser, string work, double ratio)
    {
        if (!ChromeHeights.TryGetValue(ratio, out int height))
        {
            string probe = Path.Combine(work, "viewport-probe.html");
            File.WriteAllText(probe, "<!DOCTYPE html><html><body><script>document.body.appendChild(Object.assign(document.createElement(\"pre\"), "
                + "{id: \"h\", textContent: String(innerHeight)}));</script></body></html>");
            (string stdout, _) = Run(browser, work, DefaultViewport, ["--dump-dom", "file://" + probe], ratio);
            Match inner = Regex.Match(stdout, "<pre id=\"h\">(\\d+)</pre>");
            if (!inner.Success)
                throw new InvalidDataException($"the viewport probe at {RatioText(ratio)} printed no height");
            ChromeHeights[ratio] = height = DefaultViewport.Height - int.Parse(inner.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return height;
    }

    private static string List((int Width, int Height) size) => $"[{size.Width}, {size.Height}]";

    private static string List(JsonNode values) => "[" + string.Join(", ", values.AsArray().Select(v => v.ToJsonString())) + "]";

    /// <summary>
    /// Chromium's client rects at a ratio are its device-px layout divided by the ratio: multiplied back, each is on the 1/64
    /// grid of the engine's layout units at that ratio (to a float's rounding of the division).
    /// </summary>
    private static JsonArray DeviceGeometry(string name, JsonArray nodes, double ratio)
    {
        JsonNode Device(JsonNode value)
        {
            double v = value.GetValue<double>();
            double units = v * ratio * 64;
            if (Math.Abs(units - Math.Round(units)) > 0.01)
                throw new InvalidDataException($"{name}@{RatioText(ratio)}: {v.ToString(CultureInfo.InvariantCulture)} px is off the device 1/64 px grid");
            return JsonValue.Create(Math.Round(units) / 64);
        }
        foreach (JsonObject node in nodes.Cast<JsonObject>())
        {
            if (node["box"] is JsonArray box)
                node["box"] = new JsonArray([.. box.Select(Device)]);
            if (node["lines"] is JsonArray lines)
                node["lines"] = new JsonArray([.. lines.Select(line => (JsonNode)new JsonArray([.. line.AsArray().Select(Device)]))]);
        }
        return nodes;
    }

    private static IEnumerable<double> GridValues(JsonObject node) =>
        node["box"] is JsonArray { Count: > 0 } box
            ? box.Select(v => v.GetValue<double>())
            : (node["lines"] as JsonArray ?? []).SelectMany(line => line.AsArray().Select(v => v.GetValue<double>()));

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (string folder in Directory.GetDirectories(source))
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
    }

    /// <summary>Writes NAME.png and NAME.json (NAME@R.* at a ratio) into <paramref name="outDir"/>; returns the manifest entry, or throws with what went wrong.</summary>
    private static JsonObject Render(string browser, string name, string outDir, string work, double ratio)
    {
        string source = Path.Combine(Pages, name + ".html");
        string html = File.ReadAllText(source);
        (int Width, int Height) size = Viewport(html);
        string[] media = MediaFlags(html);
        // The geometry run reads a copy beside the pages' copies, so relative links still resolve.
        string pagesCopy = Path.Combine(work, "pages");
        if (Directory.Exists(pagesCopy))
            Directory.Delete(pagesCopy, recursive: true);
        CopyFolder(Pages, pagesCopy);
        if (!html.Contains("</body>", StringComparison.Ordinal))
            throw new InvalidDataException($"{name}: no </body> to put the geometry script before");
        string instrumented = Path.Combine(pagesCopy, name + ".html");
        File.WriteAllText(instrumented, ReplaceFirst(html, "</body>", GeometryScript + "</body>"));

        string output = VariantName(name, ratio);
        string shot = Path.Combine(outDir, output + ".png");
        (_, string stderr) = Run(browser, work, size, [.. media, $"--screenshot={shot}", "file://" + source], ratio);
        if (!File.Exists(shot))
            throw new InvalidOperationException($"{output}: no screenshot: {Tail(stderr)}");
        var window = (size.Width, size.Height + ChromeHeight(browser, work, ratio));
        (string stdout, stderr) = Run(browser, work, window, [.. media, "--dump-dom", "file://" + instrumented], ratio);
        Match match = Regex.Match(stdout, $"<script type=\"application/json\" id=\"{GeometryId}\">(.*?)</script>", RegexOptions.Singleline);
        if (!match.Success)
            throw new InvalidOperationException($"{name}: the DOM dump has no geometry: {Tail(stderr)}");
        // A script's text is serialised raw, unescaped. Computed url()s are absolute: those of the pages' own files are made
        // relative again, so the references do not depend on where the repository is (a background-image's url("disc.png")).
        string pagesUrl = new Uri(pagesCopy + Path.DirectorySeparatorChar).AbsoluteUri;
        JsonObject dumped = JsonNode.Parse(match.Groups[1].Value.Replace(pagesUrl, "", StringComparison.Ordinal)).AsObject();
        var viewport = new JsonArray(size.Width, size.Height);
        string pngSha256 = Sha256(File.ReadAllBytes(shot));
        if (ratio != 1)
        {
            // At 1.5 a window's height steps by 3 device px, so the dump's viewport may be a device px or two off the
            // screenshot's: allowed, and recorded in device px for the geometry's layout. The pages at a ratio have no
            // geometry that depends on the viewport's height.
            long[] geometryViewport = [.. dumped["visual"].AsArray().Select(v => (long)Math.Round(v.GetValue<double>() * ratio))];
            if (dumped["viewport"][0].GetValue<double>() != size.Width || Math.Abs(geometryViewport[1] - Math.Round(size.Height * ratio)) > 2)
                throw new InvalidOperationException($"{output}: the DOM dump's viewport is {List(dumped["visual"])}, not {List(size)}");
            JsonArray deviceNodes = DeviceGeometry(name, dumped["nodes"].AsArray(), ratio);
            dumped.Remove("nodes");
            var geometry = new JsonObject
            {
                ["page"] = name, ["viewport"] = viewport, ["ratio"] = ratio,
                ["geometry_viewport"] = new JsonArray([.. geometryViewport.Select(v => (JsonNode)v)]), ["nodes"] = deviceNodes,
            };
            ReferenceJson.Write(Path.Combine(outDir, output + ".json"), geometry);
            return new JsonObject
            {
                ["viewport"] = viewport.DeepClone(), ["ratio"] = ratio, ["nodes"] = deviceNodes.Count, ["png_sha256"] = pngSha256,
                ["geometry_sha256"] = Sha256(geometry),
            };
        }
        if (dumped["viewport"].AsArray().Count != 2 || dumped["viewport"][0].GetValue<double>() != size.Width || dumped["viewport"][1].GetValue<double>() != size.Height)
            throw new InvalidOperationException($"{output}: the DOM dump's viewport is {List(dumped["viewport"])}, not {List(size)}: the screenshot and the geometry would disagree");
        var variants = new JsonObject();
        foreach (State state in States(html))
        {
            string variant = Path.Combine(pagesCopy, $"{name}.{state.Name}.html");
            File.WriteAllText(variant, StateVariant(html, state));
            string variantShot = Path.Combine(outDir, $"{name}.{state.Name}.png");
            (_, stderr) = Run(browser, work, size, [.. media, $"--screenshot={variantShot}", "file://" + variant]);
            if (!File.Exists(variantShot))
                throw new InvalidOperationException($"{name}.{state.Name}: no screenshot: {Tail(stderr)}");
            variants[state.Name] = Sha256(File.ReadAllBytes(variantShot));
        }
        JsonArray nodes = dumped["nodes"].AsArray(), styles = dumped["styles"].AsArray();
        dumped.Remove("nodes");
        dumped.Remove("styles");
        string[] offGrid = [.. nodes.Cast<JsonObject>().SelectMany(n => GridValues(n).Where(v => v * 64 != Math.Truncate(v * 64)).Select(_ => n["path"].GetValue<string>()))];
        if (offGrid.Length > 0)
            throw new InvalidDataException($"{name}: values off the 1/64 px grid at [{string.Join(", ", offGrid.Take(5).Select(p => $"'{p}'"))}]");
        var geometryAt1 = new JsonObject { ["page"] = name, ["viewport"] = viewport, ["nodes"] = nodes };
        ReferenceJson.Write(Path.Combine(outDir, name + ".json"), geometryAt1);
        ReferenceJson.Write(Path.Combine(outDir, name + ".style.json"), new JsonObject { ["page"] = name, ["elements"] = styles });
        var entry = new JsonObject
        {
            ["viewport"] = viewport.DeepClone(), ["nodes"] = nodes.Count, ["png_sha256"] = pngSha256, ["geometry_sha256"] = Sha256(geometryAt1),
            ["style_sha256"] = Sha256(styles),
        };
        if (variants.Count > 0)
            entry["states_sha256"] = variants;
        return entry;
    }

    /// <summary>The reference pages: NN-name.html. The folder's other HTML files are documents the pages show in frames.</summary>
    public static List<string> PageNames(List<string> names)
    {
        List<string> found = [.. Directory.GetFiles(Pages, "*.html").Select(Path.GetFileNameWithoutExtension)
            .Where(n => Regex.IsMatch(n, "^[0-9]{2}-")).Order(StringComparer.Ordinal)];
        string[] unknown = [.. names.Where(n => !found.Contains(n))];
        if (unknown.Length > 0)
            throw new InvalidDataException($"no page {string.Join(", ", unknown)} in {Path.GetRelativePath(Root, Pages)}");
        return names.Count > 0 ? names : found;
    }

    private static (string Browser, List<(string Name, JsonObject Entry)> Entries) RenderAll(List<string> names, string outDir, List<double> ratios)
    {
        string browser = Chromium();
        if (browser is null)
        {
            Console.WriteLine("ui-reference: no Chromium on the host (chromium-browser, chromium, google-chrome)");
            return (null, null);
        }
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Work);
        var entries = new List<(string, JsonObject)>();
        foreach (string name in names)
            foreach (double ratio in Ratios.TryGetValue(name, out double[] more) ? [1, .. more] : new double[] { 1 })
            {
                if (ratios.Count > 0 && !ratios.Contains(ratio))
                    continue;
                string output = VariantName(name, ratio);
                JsonObject entry = Render(browser, name, outDir, Work, ratio);
                entries.Add((output, entry));
                Console.WriteLine($"ui-reference: {output}: {entry["viewport"][0]}x{entry["viewport"][1]}, {entry["nodes"]} nodes");
            }
        return (browser, entries);
    }

    public static int References(List<string> names, List<double> ratios)
    {
        (string browser, var entries) = RenderAll(names, ReferencesFolder, ratios);
        if (entries is null)
            return 1;
        string manifestPath = Path.Combine(ReferencesFolder, "references.json");
        JsonObject manifest = File.Exists(manifestPath) ? JsonNode.Parse(File.ReadAllText(manifestPath)).AsObject() : new JsonObject { ["pages"] = new JsonObject() };
        manifest["chromium"] = Version(browser);
        manifest["flags"] = new JsonArray([.. Flags.Select(f => (JsonNode)f)]);
        manifest["preferences"] = JsonNode.Parse(Preferences);
        manifest["fonts"] = FontDigests();
        foreach ((string name, JsonObject entry) in entries)
            manifest["pages"][name] = entry;
        ReferenceJson.Write(manifestPath, ReferenceJson.Sorted(manifest));
        Console.WriteLine("ui-reference: look at the screenshots before committing them");
        return 0;
    }

    public static int Check(List<string> names, List<double> ratios)
    {
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(ReferencesFolder, "references.json"))).AsObject();
        (_, var entries) = RenderAll(names, Path.Combine(Work, "check"), ratios);
        if (entries is null)
        {
            if (Environment.GetEnvironmentVariable("BLAZOR_NATIVE_REQUIRE_CHROMIUM") == "0")
            {
                Console.WriteLine("ui-reference: nothing checked (BLAZOR_NATIVE_REQUIRE_CHROMIUM=0)");
                return 0;
            }
            Console.WriteLine("ui-reference: error: nothing checked; BLAZOR_NATIVE_REQUIRE_CHROMIUM=0 lets a run without Chromium pass");
            return 1;
        }
        int differing = 0;
        foreach ((string name, JsonObject entry) in entries)
        {
            JsonNode reference = manifest["pages"][name];
            string[] what = [.. new[] { "geometry_sha256", "style_sha256", "png_sha256", "states_sha256" }
                .Where(key => reference is null || !JsonNode.DeepEquals(reference[key], entry[key])).Select(key => key.Split('_')[0])];
            if (what.Length > 0)
            {
                differing++;
                Console.WriteLine($"ui-reference: {name}: {string.Join(" and ", what)} differ from the reference");
            }
        }
        bool fontsDiffer = !JsonNode.DeepEquals(manifest["fonts"], FontDigests());
        if (fontsDiffer)
            Console.WriteLine("ui-reference: the vendored fonts differ from the ones the references were rendered with");
        string browser = Chromium();
        Console.WriteLine($"ui-reference: {entries.Count - differing} of {entries.Count} pages match the references "
            + $"({manifest["chromium"]?.GetValue<string>() ?? "None"}; now {Version(browser)})");
        return differing > 0 || fontsDiffer ? 1 : 0;
    }
}

/// <summary>
/// A reference file's layout: an object's members one per line, indented; a list one item per line, each item compact; a
/// list of numbers on one line. A diff of a reference then names the items that changed.
/// </summary>
static class ReferenceJson
{
    public static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Write(string path, JsonNode node) => File.WriteAllText(path, Format(node, "") + "\n");

    /// <summary>A copy of <paramref name="node"/> with every object's keys in ordinal order.</summary>
    public static JsonNode Sorted(JsonNode node) => node switch
    {
        JsonObject members => new JsonObject(members.OrderBy(m => m.Key, StringComparer.Ordinal)
            .Select(m => new KeyValuePair<string, JsonNode>(m.Key, Sorted(m.Value)))),
        JsonArray items => new JsonArray([.. items.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    private static string Format(JsonNode node, string indent) => node switch
    {
        JsonObject { Count: > 0 } members => "{\n" + string.Join(",\n", members.Select(m =>
            $"{indent}  {JsonValue.Create(m.Key).ToJsonString(Compact)}: {Format(m.Value, indent + "  ")}")) + $"\n{indent}}}",
        JsonArray { Count: > 0 } items when !items.All(i => i?.GetValueKind() == JsonValueKind.Number) =>
            "[\n" + string.Join(",\n", items.Select(i => $"{indent}  {i?.ToJsonString(Compact) ?? "null"}")) + $"\n{indent}]",
        _ => node?.ToJsonString(Compact) ?? "null",
    };
}
