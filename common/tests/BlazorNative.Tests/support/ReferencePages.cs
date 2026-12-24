using System.Globalization;
using System.Text.Json;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// The reference pages (1-engine/common/tests/reference/pages) brought up as Chromium's run had them, at the viewport of
/// their references (1-engine/common/tests/reference/expected), and their lists for theories.
/// </summary>
internal static class ReferencePages
{
    /// <summary>Every reference page, from the folder: a page added is tested at once.</summary>
    /// <summary>A text port per thread for ch and ex: the shared one belongs to one thread at a time, and these tests run beside others.</summary>
    private static readonly ThreadLocal<ITextPort> MetricsPort = new(() => BlazorNative.Text.TextPort.Load(Repository.Fonts()));

    public static TheoryData<string> All => new(Names());

    /// <summary>The reference pages' names: the folder's NN-name.html files; its other HTML files are documents pages show in frames.</summary>
    public static IEnumerable<string> Names()
        => Directory.GetFiles(Repository.ReferencePages(), "*.html").Select(Path.GetFileNameWithoutExtension)
            .Where(n => n!.Length > 3 && char.IsAsciiDigit(n[0]) && char.IsAsciiDigit(n[1]) && n[2] == '-').Order()!;

    /// <summary>The pages the paint, render and change-path tests take, listed: a page joins them once its display-list snapshot is reviewed.</summary>
    public static TheoryData<string> Painted => new() { "01-boxes", "02-text", "03-flex", "04-panel", "05-flex-cases", "06-baselines", "07-images", "08-states", "09-scroll", "10-forms", "11-transforms", "12-selectors", "13-shadows", "14-text-overflow", "15-border-styles", "16-select", "17-generated", "18-calc", "19-text", "20-wrap", "21-lists", "22-fit", "23-sticky", "24-positioned", "25-triangles", "26-trig", "27-rounded-clips", "28-decoration", "29-inline-margins", "30-atomic-baselines", "31-flex-order-baselines", "32-inline-radii", "33-anisotropic", "34-inline-slice", "35-value-forms", "36-layout-fixes", "37-canvas-gradient", "38-gradient-alpha", "39-frames", "40-font-face", "41-fallback", "42-svg-images", "47-color-scheme", "44-tables", "45-table-widths", "46-table-collapse", "48-bootstrap-tables", "49-backgrounds", "50-background-tiles", "51-background-gradients", "52-template-layout", "53-display-contents", "54-inline-white-space", "55-control-heights", "56-stretched-controls", "57-large-radii", "58-masks", "59-inline-svg", "60-floats", "61-float-clear", "62-float-patterns", "63-svg-css-paint", "64-cascade-layers", "65-grid-tracks", "66-grid-placement", "67-grid-align", "68-grid-intrinsic", "69-has", "70-font-units", "73-canvas-paths", "74-canvas-paint", "75-canvas-text-images", "78-text-field-centring", "80-svg-transforms", "81-svg-styled", "82-svg-chart", "83-jpeg-webp-gif", "84-flex-column-limits", "85-stacking-auto-z", "86-svg-text-nested", "87-svg-use", "88-svg-gradients", "89-svg-clip", "90-svg-mask-pattern", "91-unicode-range", "87-body-overflow" };

    /// <summary>The pages with references at a device pixel ratio, from the files 1-engine/common/tests/harness/ui-reference.cs wrote.</summary>
    public static TheoryData<string, float> AtRatios()
    {
        var data = new TheoryData<string, float>();
        foreach (string file in Directory.GetFiles(Repository.ReferenceExpected(), "*@*.png").Order())
        {
            string name = Path.GetFileNameWithoutExtension(file);
            int at = name.IndexOf('@');
            data.Add(name[..at], float.Parse(name[(at + 1)..], CultureInfo.InvariantCulture));
        }
        return data;
    }

    /// <summary>The reference's name: the page's, with <c>@ratio</c> for a set rendered at a device pixel ratio (HiDPI-Plan.md H1).</summary>
    public static string Name(string page, float ratio) => ratio == 1 ? page : FormattableString.Invariant($"{page}@{ratio:0.###}");

    /// <summary>The page parsed and styled at its reference viewport, its head's &lt;style&gt;s as author sheets.</summary>
    /// <param name="ratio">The device pixel ratio: the viewport in device px, lengths zoomed (HiDPI-Plan.md H1).</param>
    public static (Document Document, StyleEngine Engine, AtomTable Atoms, Diagnostics Diagnostics) Style(string page, bool filter = true, bool cache = true, bool attributes = true, bool typed = true, float ratio = 1)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        string html = File.ReadAllText(Repository.ReferencePages(page + ".html"));
        Document document = MarkupParser.Parse(html, page + ".html", atoms, diagnostics)!;
        if (CanvasScript.Has(html))
            CanvasScript.Run(document, Repository.ReferencePages(page + ".html"));     // its canvases drawn as Chromium's load draws them
        List<CssStyleSheet> sheets = Sheets(page, document, atoms, diagnostics);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var engine = new StyleEngine(atoms, sheets, viewport[0].GetSingle() * ratio, viewport[1].GetSingle() * ratio, diagnostics)
        {
            UseAncestorFilter = filter,
            UseMatchedPropertiesCache = cache,
            UseStyleAttributeCache = attributes,
            UseTypedSubstitution = typed,
            FontMetrics = StyleEngine.FontMetricsOf(MetricsPort.Value!),      // ch and ex as the views resolve them
        };
        engine.SetDeviceScale(ratio, document);
        engine.SetPreferences(Preferences(html), document);
        engine.Style(document);
        return (document, engine, atoms, diagnostics);
    }

    /// <summary>
    /// The user preferences the page asks Chromium to emulate (its bn-media meta, Mirror-Plan.md N3; 1-engine/common/tests/harness/ui-reference.cs):
    /// "prefers-color-scheme: dark; prefers-reduced-motion: reduce" and the like; the defaults without one.
    /// </summary>
    public static MediaPreferences Preferences(string html)
    {
        System.Text.RegularExpressions.Match meta = System.Text.RegularExpressions.Regex.Match(html, "<meta\\s+name=\"bn-media\"\\s+content=\"([^\"]+)\"");
        var preferences = MediaPreferences.Default;
        foreach (string feature in meta.Success ? meta.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [])
        {
            preferences = feature.Replace(" ", "") switch
            {
                "prefers-color-scheme:dark" => preferences with { ColorScheme = PreferredColorScheme.Dark },
                "prefers-color-scheme:light" => preferences with { ColorScheme = PreferredColorScheme.Light },
                "prefers-reduced-motion:reduce" => preferences with { ReducedMotion = true },
                "prefers-reduced-motion:no-preference" => preferences with { ReducedMotion = false },
                _ => throw new InvalidDataException($"{feature}: not a bn-media preference"),
            };
        }
        return preferences;
    }

    /// <summary>The user agent's sheet and the page's head's &lt;style&gt;s, located at the page for their URLs.</summary>
    private static List<CssStyleSheet> Sheets(string page, Document document, AtomTable atoms, Diagnostics diagnostics)
    {
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, page + ".html", CssOrigin.Author, atoms, diagnostics, Repository.ReferencePages(page + ".html")));
        }
        return sheets;
    }

    /// <summary>
    /// The page's text port: the shared vendored one with its <c>@font-face</c> faces loaded beside the page, as the host
    /// loads them; the shared one itself for a page without any.
    /// </summary>
    public static ITextPort Text(string page, Diagnostics diagnostics)
    {
        var atoms = new AtomTable();
        var parsing = new Diagnostics();
        Document document = MarkupParser.Parse(File.ReadAllText(Repository.ReferencePages(page + ".html")), page + ".html", atoms, parsing)!;
        return BlazorNative.Text.FontScope.Load((BlazorNative.Text.TextPort)TextPorts.Vendored, Sheets(page, document, atoms, parsing),
            Repository.ReferencePages(page + ".html"), new FileResources(), diagnostics);
    }

    /// <summary>
    /// The page laid out as Chromium's geometry run had it: at its viewport, or at a ratio at the device viewport its
    /// geometry was measured at (<c>geometry_viewport</c>: the window's height steps by device px, 1-engine/common/tests/harness/ui-reference.cs).
    /// </summary>
    public static (Document Document, LayoutEngine Engine) Layout(string page, float ratio = 1, bool forGeometry = false)
    {
        (Document document, _, _, Diagnostics diagnostics) = Style(page, ratio: ratio);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(Name(page, ratio) + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        (float width, float height) = (viewport[0].GetSingle() * ratio, viewport[1].GetSingle() * ratio);
        if (forGeometry && geometry.RootElement.TryGetProperty("geometry_viewport", out JsonElement measured))
            (width, height) = (measured[0].GetSingle(), measured[1].GetSingle());
        var images = new ImageStore();
        images.LoadAsync(document, Repository.ReferencePages(page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var engine = new LayoutEngine(Text(page, diagnostics), diagnostics) { Images = images, DeviceScale = ratio };
        engine.Layout(document, width, height);
        return (document, engine);
    }

    /// <summary>The page in a view, brought up to date once at the reference viewport, its frames' documents loaded beside it.</summary>
    /// <remarks>At a device pixel ratio the size returned is in device px.</remarks>
    public static (DocumentView View, float Width, float Height) View(string page, bool memoise = true, float ratio = 1)
    {
        (Document document, StyleEngine style, _, Diagnostics diagnostics) = Style(page, ratio: ratio);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.ReferencePages(page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var view = new DocumentView(document, style, new LayoutEngine(Text(page, diagnostics), diagnostics) { Images = images, UseMemoisation = memoise });
        view.Frames.Resolver = DocumentLoader.Resolver(Repository.ReferencePages(page + ".html"), TextPorts.Vendored, new FileResources(), diagnostics);
        (float width, float height) = (viewport[0].GetSingle() * ratio, viewport[1].GetSingle() * ratio);
        Assert.Equal(ViewChange.LaidOut, view.Update(width, height));
        return (view, width, height);
    }

    /// <summary>The elements whose box differs from Chromium's, as "path: ours, Chromium's" in px (device px at a ratio).</summary>
    public static List<string> LayoutDifferences(string page, float ratio = 1)
    {
        (Document document, LayoutEngine engine) = Layout(page, ratio, forGeometry: true);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(Name(page, ratio) + ".json")));
        var chromium = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("box", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("box").EnumerateArray().Select(v => (int)Math.Round(v.GetDouble() * 64)).ToArray());
        var lines = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("lines", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("lines").EnumerateArray()
                .Select(l => l.EnumerateArray().Select(v => (int)Math.Round(v.GetDouble() * 64)).ToArray()).ToArray());
        var differences = new List<string>();
        foreach ((string path, Element element) in Tree.Elements(document.DocumentElement!, "html:0"))
        {
            LayoutRect box = engine.BoxOf(element);
            int[] ours = [box.X, box.Y, box.Width, box.Height];
            int[] theirs = chromium[path];
            if (!ours.SequenceEqual(theirs))
                differences.Add($"{path}: [{Px(ours)}], Chromium [{Px(theirs)}]");
            int textIndex = 0;
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is not TextNode text)
                    continue;
                string textPath = $"{path}>#text:{textIndex++}";
                if (!lines.TryGetValue(textPath, out int[][] expected))
                    continue;
                int[][] actual = engine.FragmentsOf(text).Select(f => new[] { f.Rect.X, f.Rect.Y, f.Rect.Width, f.Rect.Height }).ToArray();
                if (actual.Length != expected.Length || actual.Zip(expected).Any(p => !p.First.SequenceEqual(p.Second)))
                    differences.Add($"{textPath} lines: {string.Join(" ", actual.Select(r => "[" + Px(r) + "]"))}, Chromium {string.Join(" ", expected.Select(r => "[" + Px(r) + "]"))}");
            }
        }
        return differences;
    }

    /// <summary>Whether the page shows documents in frames: its frame is drawn from its view's <see cref="DocumentView.FrameList"/>.</summary>
    public static bool HasFrames(string page) => File.ReadAllText(Repository.ReferencePages(page + ".html")).Contains("<iframe", StringComparison.Ordinal);

    private static string Px(int[] values) => string.Join(", ", values.Select(v => v / 64.0));
}
