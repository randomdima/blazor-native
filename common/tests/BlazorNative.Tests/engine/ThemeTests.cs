using BlazorNative.Css;
using BlazorNative.Dom;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// A host's theme reaching its views by standard means (Mirror-Plan.md N3, ER6): the user-preference media features per
/// document, the platform's by default and a host's per frame, restyling only what they reach; and a theme sheet the host
/// serves (<see cref="HostedResources"/>) that every document linking it follows at its next update, under its own rules.
/// The pixels against Chromium are <c>47-color-scheme</c>'s, in the reference tests.
/// </summary>
[Collection(TextPorts.Collection)]
public class ThemeTests(ITestOutputHelper output)
{
    private static readonly MediaPreferences Dark = new(PreferredColorScheme.Dark);

    private static uint Color(Element element) => element.Style!.Color.Rgba;

    private static uint Background(Element element) => element.Style!.BackgroundColor.Rgba;

    [Fact]
    public void APreferenceFlipRestylesOnlyWhatItsMediaRulesMatch()
    {
        string rows = string.Concat(Enumerable.Range(0, 500).Select(i => $"<p class=\"row\">row {i}<span>s</span></p>"));
        (Document document, DocumentView view) = MarkupPage.Load($$"""
            <!DOCTYPE html>
            <html><head><style>
            .row { color: #000000; }
            .accent { color: #0000ff; }
            @media (prefers-color-scheme: dark) { .accent { color: #ffffff; } .accent::before { content: "*"; } }
            @media (prefers-reduced-motion: reduce) { .moving { color: #ff0000; } }
            </style></head>
            <body>{{rows}}<p class="accent" id="a">a<b>b</b></p><p class="accent">c</p><p class="moving" id="m">m</p></body></html>
            """);
        Element accent = Tree.ById(document, "a"), moving = Tree.ById(document, "m");
        Assert.Equal(0x0000FFFFu, Color(accent));

        int before = view.Style.ElementsStyled;
        view.Preferences = Dark;
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));                // ::before came
        Assert.Equal(0xFFFFFFFFu, Color(accent));
        Assert.Equal(0xFFFFFFFFu, Color(accent.FirstElementChild!));             // inherited
        Assert.NotNull(accent.BeforeStyle);
        Assert.Equal(3, view.Style.ElementsStyled - before);                     // the two .accent and the b inside one

        before = view.Style.ElementsStyled;
        view.Preferences = Dark with { ReducedMotion = true };
        view.Update(400, 300);
        Assert.Equal((0xFF0000FFu, 1), (Color(moving), view.Style.ElementsStyled - before));

        before = view.Style.ElementsStyled;
        view.Preferences = Dark with { ReducedMotion = true, Contrast = PreferredContrast.More };    // no rule tests it
        Assert.Equal(ViewChange.None, view.Update(400, 300));
        Assert.Equal(0, view.Style.ElementsStyled - before);

        view.Preferences = default;
        view.Update(400, 300);
        Assert.Equal((0x0000FFFFu, 0x000000FFu), (Color(accent), Color(moving)));
        Assert.Null(accent.BeforeStyle);
    }

    /// <summary>
    /// <c>color-scheme</c> and <c>light-dark()</c> (CSS Color Adjust 1 §2.1, CSS Color 5 §4): each element's colour by its
    /// used scheme, inherited, set by script on the root as a page's theme switch does, through custom properties too, and
    /// for <c>light dark</c> by the person's preference.
    /// </summary>
    [Fact]
    public void LightDarkFollowsTheElementsColorScheme()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            :root { --fg: light-dark(#111111, #eeeeee); }
            p { color: light-dark(#000001, #ffffff); background: light-dark(#ffffff, #202020); }
            span { color: var(--fg); }
            .light { color-scheme: light; }
            .both { color-scheme: light dark; }
            .bad { color-scheme: only; }
            </style></head>
            <body><p id="a">a <span id="s">s</span></p><div class="light"><p id="l">l</p></div><div class="both"><p id="b">b</p></div><div class="bad"><p id="x">x</p></div></body></html>
            """);
        Element a = Tree.ById(document, "a"), s = Tree.ById(document, "s"), l = Tree.ById(document, "l"), b = Tree.ById(document, "b"), x = Tree.ById(document, "x");
        Assert.Equal((0x000001FFu, 0xFFFFFFFFu, 0x111111FFu), (Color(a), Background(a), Color(s)));

        document.DocumentElement!.SetAttribute("style", "color-scheme: dark");
        view.Update(400, 300);
        Assert.Equal((0xFFFFFFFFu, 0x202020FFu, 0xEEEEEEFFu), (Color(a), Background(a), Color(s)));
        Assert.Equal((0x000001FFu, 0x000001FFu, 0xFFFFFFFFu), (Color(l), Color(b), Color(x)));      // light; light dark under a light preference; only refused

        view.Preferences = Dark;
        view.Update(400, 300);
        Assert.Equal((0x000001FFu, 0xFFFFFFFFu), (Color(l), Color(b)));
        view.Preferences = default;
        view.Update(400, 300);
        Assert.Equal(0x000001FFu, Color(b));
    }

    /// <summary>What a flip costs on 2,000 rows: a rule on a few elements, and root custom properties every row reads (printed; Mirror-Plan.md §9, N3).</summary>
    [Fact]
    public void AFlipsCostOnALargePage()
    {
        string rows = string.Concat(Enumerable.Range(0, 2000).Select(i => $"<li class=\"row\" title=\"r{i}\">row {i} <span>s</span></li>"));
        foreach ((string name, string css) in new[]
        {
            ("a rule on 3 elements", "@media (prefers-color-scheme: dark) { .accent { color: #ffffff; } }"),
            ("root custom properties", ":root { --fg: #111111; } @media (prefers-color-scheme: dark) { :root { --fg: #eeeeee; } } .row { color: var(--fg); }"),
        })
        {
            (Document document, DocumentView view) = MarkupPage.Load($$"""
                <!DOCTYPE html>
                <html><head><style>.row { color: #000000; } {{css}}</style></head>
                <body><p class="accent">a</p><p class="accent">b</p><p class="accent">c</p><ul>{{rows}}</ul></body></html>
                """);
            double mark = 0, update = 0;
            int restyled = 0;
            const int Flips = 20;
            for (int i = 0; i < Flips; i++)
            {
                int before = view.Style.ElementsStyled;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                view.Preferences = i % 2 == 0 ? Dark : default;
                long marked = System.Diagnostics.Stopwatch.GetTimestamp();
                view.Update(400, 300);
                if (i >= 2)
                {
                    mark += System.Diagnostics.Stopwatch.GetElapsedTime(start, marked).TotalMilliseconds;
                    update += System.Diagnostics.Stopwatch.GetElapsedTime(marked).TotalMilliseconds;
                }
                restyled = view.Style.ElementsStyled - before;
            }
            output.WriteLine($"{name}: the flip {mark / (Flips - 2):F3} ms, the update after it {update / (Flips - 2):F3} ms, {restyled} elements restyled");
        }
    }

    /// <summary>The common theme pattern: custom properties on the root under the query, read through var() everywhere.</summary>
    [Fact]
    public void RootCustomPropertiesUnderAQueryReachEveryElementThatReadsThem()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            :root { --fg: #111111; --bg: #eeeeee; }
            @media (prefers-color-scheme: dark) { :root { --fg: #eeeeee; --bg: #111111; } }
            body { color: var(--fg); }
            .card { background-color: var(--bg); }
            </style></head>
            <body><div class="card" id="c"><p id="p">text</p></div></body></html>
            """);
        Element card = Tree.ById(document, "c"), p = Tree.ById(document, "p");
        Assert.Equal((0x111111FFu, 0xEEEEEEFFu), (Color(p), Background(card)));
        view.Preferences = Dark;
        view.Update(400, 300);
        Assert.Equal((0xEEEEEEFFu, 0x111111FFu), (Color(p), Background(card)));
    }

    [Theory]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.NoPreference, "(prefers-color-scheme: light)", true)]
    [InlineData(PreferredColorScheme.Dark, false, PreferredContrast.NoPreference, "(prefers-color-scheme: light)", false)]
    [InlineData(PreferredColorScheme.Dark, false, PreferredContrast.NoPreference, "(prefers-color-scheme: dark)", true)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.NoPreference, "(prefers-color-scheme)", true)]   // no value of it is false alone
    [InlineData(PreferredColorScheme.Dark, false, PreferredContrast.NoPreference, "(prefers-color-scheme)", true)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.NoPreference, "(prefers-reduced-motion)", false)]
    [InlineData(PreferredColorScheme.Light, true, PreferredContrast.NoPreference, "(prefers-reduced-motion)", true)]
    [InlineData(PreferredColorScheme.Light, true, PreferredContrast.NoPreference, "(prefers-reduced-motion: no-preference)", false)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.NoPreference, "(prefers-reduced-motion: no-preference)", true)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.NoPreference, "(prefers-contrast)", false)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.Less, "(prefers-contrast)", true)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.More, "(prefers-contrast: more)", true)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.Custom, "(prefers-contrast: more)", false)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.Custom, "(prefers-contrast: custom)", true)]
    [InlineData(PreferredColorScheme.Dark, true, PreferredContrast.NoPreference, "screen and (prefers-color-scheme: dark) and (prefers-reduced-motion: reduce) and (min-width: 300px)", true)]
    [InlineData(PreferredColorScheme.Dark, false, PreferredContrast.NoPreference, "not all and (prefers-color-scheme: dark)", false)]
    [InlineData(PreferredColorScheme.Light, false, PreferredContrast.NoPreference, "not all and (prefers-color-scheme: dark)", true)]
    public void PreferenceQueriesMatchAsChromiumMatchesThem(PreferredColorScheme scheme, bool reduced, PreferredContrast contrast, string prelude, bool matches)
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse($"@media {prelude} {{ p {{ color: red }} }}", "page.css", CssOrigin.Author, new AtomTable(), diagnostics);
        Assert.Equal(0, diagnostics.Count);
        Assert.Equal(matches, Assert.Single(sheet.Media).Matches(400, 300, new MediaPreferences(scheme, reduced, contrast)));
    }

    [Theory]
    [InlineData("(prefers-color-scheme: no-preference)")]         // dropped from Media Queries 5; Chromium matches nothing
    [InlineData("(prefers-reduced-motion: more)")]
    [InlineData("(prefers-color-scheme > 1)")]
    public void APreferenceQueryOutsideTheSubsetIsReportedAndMatchesNothing(string prelude)
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse($"@media {prelude} {{ p {{ color: red }} }}", "page.css", CssOrigin.Author, new AtomTable(), diagnostics);
        Assert.Equal(1, diagnostics.Count);
        Assert.False(Assert.Single(sheet.Media).Matches(400, 300, new MediaPreferences(PreferredColorScheme.Dark, true, PreferredContrast.More)));
    }

    // ---- nested documents: the host's preferences and theme sheet ----

    private const string Theme = ".panel { color: #102030; background-color: #a0b0c0; } .own { color: #102030; }";

    private static string View(string ownRules) => $$"""
        <!DOCTYPE html>
        <html><head><link rel="stylesheet" href="/theme.css"><style>
        @media (prefers-color-scheme: dark) { .panel { border-top: 1px solid #000000; } }
        .own { color: {{ownRules}}; }
        </style></head>
        <body><div class="panel" id="panel">theme</div><div class="own" id="own">own</div></body></html>
        """;

    private const string Plain = """
        <!DOCTYPE html>
        <html><head><style>p { color: #333333; }</style></head><body><p id="p">plain</p></body></html>
        """;

    private const string Host = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } iframe { display: block; border: 0; width: 200px; height: 60px; }</style></head>
        <body><iframe src="a.html"></iframe><iframe src="b.html"></iframe><iframe src="plain.html"></iframe></body></html>
        """;

    private static (DocumentView Host, HostedResources Hosted, Element[] Frames) LoadHost()
    {
        var files = new MemoryResources(new Dictionary<string, string> { ["a.html"] = View("#00aa00"), ["b.html"] = View("#aa0000"), ["plain.html"] = Plain });
        var hosted = new HostedResources(files, "host.html");
        hosted.Set("/theme.css", Theme);
        var diagnostics = new Diagnostics();
        DocumentView host = DocumentLoader.Load("host.html", Host, TextPorts.Vendored, hosted, diagnostics)!;
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
        host.Update(400, 300);
        Element[] frames = [.. Tree.Elements(host.Document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.Tag == KnownAtoms.Iframe)];
        return (host, hosted, frames);
    }

    private static Element ById(DocumentView host, Element frame, string id) => Tree.ById(host.Frames.ViewOf(frame)!.Document, id);

    [Fact]
    public void AThemeSheetChangeRestylesEveryViewLinkingItAtTheNextFrameUnderItsOwnRules()
    {
        (DocumentView host, HostedResources hosted, Element[] frames) = LoadHost();
        foreach (Element frame in frames[..2])
        {
            Assert.Equal((0x102030FFu, 0xA0B0C0FFu), (Color(ById(host, frame, "panel")), Background(ById(host, frame, "panel"))));
        }
        Assert.Equal(0x00AA00FFu, Color(ById(host, frames[0], "own")));                  // a view's own rule after the theme wins
        Assert.Equal(0xAA0000FFu, Color(ById(host, frames[1], "own")));

        DocumentView plain = host.Frames.ViewOf(frames[2])!;
        int plainStyled = plain.Style.ElementsStyled;
        hosted.Set("/theme.css", ".panel { color: #ffffff; background-color: #202020; } .own { color: #ffffff !important; }");
        Assert.Equal(0xA0B0C0FFu, Background(ById(host, frames[0], "panel")));            // nothing before the next frame
        Assert.NotEqual(ViewChange.None, host.Update(400, 300));
        foreach (Element frame in frames[..2])
        {
            Assert.Equal((0xFFFFFFFFu, 0x202020FFu), (Color(ById(host, frame, "panel")), Background(ById(host, frame, "panel"))));
            Assert.Equal(0xFFFFFFFFu, Color(ById(host, frame, "own")));                    // the cascade as a linked sheet: important wins
        }
        Assert.Equal(plainStyled, plain.Style.ElementsStyled);                              // a view not linking it is not restyled

        Assert.True(hosted.Remove("/theme.css"));
        host.Update(400, 300);
        Assert.Equal(0x000000FFu, Color(ById(host, frames[0], "panel")));                 // the theme gone: the initial colour
        Assert.Equal(0x00AA00FFu, Color(ById(host, frames[0], "own")));
    }

    [Fact]
    public void NestedDocumentsSeeTheirHostsPreferencesUnlessTheHostSetsTheirOwn()
    {
        (DocumentView host, _, Element[] frames) = LoadHost();
        static float Border(DocumentView host, Element frame) => ById(host, frame, "panel").Style![CssProperty.BorderTopWidth].Number;
        Assert.Equal((0f, 0f), (Border(host, frames[0]), Border(host, frames[1])));

        host.Preferences = Dark;
        host.Update(400, 300);
        Assert.Equal((1f, 1f), (Border(host, frames[0]), Border(host, frames[1])));

        host.Frames.SetPreferences(frames[1], MediaPreferences.Default);
        host.Update(400, 300);
        Assert.Equal((1f, 0f), (Border(host, frames[0]), Border(host, frames[1])));
        Assert.Equal(default, host.Frames.PreferencesOf(frames[1]));

        host.Preferences = default;
        host.Frames.SetPreferences(frames[0], Dark);
        host.Frames.SetPreferences(frames[1], null);
        host.Update(400, 300);
        Assert.Equal((1f, 0f), (Border(host, frames[0]), Border(host, frames[1])));
        Assert.Equal(Dark, host.Frames.ViewOf(frames[0])!.Preferences);
    }

    [Fact]
    public void IdleFramesWithAHostedThemeAllocateNothing()
    {
        (DocumentView host, HostedResources hosted, _) = LoadHost();
        hosted.Set("/theme.css", Theme + " .panel { padding: 1px; }");
        host.Preferences = Dark;
        for (int i = 0; i < 10; i++)
            host.Update(400, 300);
        int changed = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            host.Preferences = Dark;
            changed += host.Update(400, 300) != ViewChange.None ? 1 : 0;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, changed);
    }
}
