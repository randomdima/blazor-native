using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// Style attributes shared by text (Performance-Plan.md P21): each text parsed once, and elements holding the same
/// declarations sharing computed styles through the matched-properties cache. Every style equals the one computed with
/// neither cache, and diagnostics are reported as often.
/// </summary>
[Collection(TextPorts.Collection)]
public class StyleAttributeTests
{
    /// <summary>
    /// Texts given to runs of elements at once: inherited and non-inherited values, custom properties and var() over them,
    /// inherit on non-inherited properties (also through a var() fallback), !important, an invalid value, flex-ness, a
    /// font size that em children follow, an empty attribute and none.
    /// </summary>
    private static readonly string[] Texts =
    [
        "color: #808000",
        "width: 37px; color: #808000",
        "--accent: #00aa55; --gap: 3px; padding-left: var(--gap, 1px)",
        "color: var(--accent, #102030); margin-top: var(--missing, 2px)",
        "width: inherit; border-left-width: inherit; border-left-style: solid",
        "width: var(--missing, inherit)",
        "margin-left: 3px !important; color: #ff0000 !important",
        "width: bogus; color: #00ff00",
        "display: flex",
        "font-size: 21px; margin-right: 1em",
        "transform: rotate(12.5deg)",
        "",
        null,
    ];

    /// <summary>Where each round starts in <see cref="Texts"/>; the first two come back, so texts go back and forth.</summary>
    private static readonly int[] Rounds = [0, 1, 5, 9, 0, 1, 12];

    private const string Synthetic = """
        <!DOCTYPE html>
        <html><head><style>
        :root { --accent: #2e6da4; }
        .themed { --accent: #aa0000; --gap: 7px; }
        .wide { width: 300px; border-left: 3px solid; }
        .narrow { width: 100px; border-left: 1px dotted; }
        .v { width: var(--none, inherit); }
        .flexy { display: flex; }
        .big { font-size: 24px; }
        img { border-left: 2px solid; }
        p:hover { color: #0000ff; }
        </style></head>
        <body>
        <div class="wide"><p>a</p><p>b</p><p class="v">c</p><span>d</span></div>
        <div class="narrow"><p>a</p><p>b</p><p class="v">c</p><span>d</span></div>
        <div class="themed"><p>a</p><p>b</p><div><p>c</p><p>d</p></div></div>
        <div class="flexy"><span>a</span><span>b</span><span>c</span></div>
        <div class="big"><p>a</p><p>b</p><p>c</p></div>
        <div><img width="40" height="20"><img width="40" height="20"><img width="30" height="30"><img></div>
        <ul><li>1</li><li>2</li><li>3</li><li>4</li></ul>
        </body></html>
        """;

    private static (Document Document, StyleEngine Engine, Diagnostics Diagnostics) LoadSynthetic(bool cache, bool attributes)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(Synthetic, "synthetic.html", atoms, diagnostics)!;
        string css = ((TextNode)document.DocumentElement!.FirstElementChild!.FirstElementChild!.FirstChild!).Data;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics), CssStyleSheet.Parse(css, "synthetic.html", CssOrigin.Author, atoms, diagnostics) };
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        var engine = new StyleEngine(atoms, sheets, 800, 600, diagnostics) { UseMatchedPropertiesCache = cache, UseStyleAttributeCache = attributes };
        engine.Style(document);
        return (document, engine, diagnostics);
    }

    /// <summary>Every element's style attribute from <see cref="Texts"/>, three elements in a row alike, each a string of its own as Razor makes them.</summary>
    private static void Assign(Document document, int round)
    {
        int style = document.Atoms.Intern("style");
        int i = 0;
        foreach ((string _, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0").ToList())
        {
            string text = Texts[(i++ / 3 + round) % Texts.Length];
            if (text == null)
                element.RemoveAttribute(style);
            else
                element.SetAttribute(style, new string(text.AsSpan()));
        }
    }

    private static void AssertSameStyles(Document expected, Document actual, string what)
    {
        var e = StyleTests.Elements(expected.DocumentElement!, "html:0").ToArray();
        var a = StyleTests.Elements(actual.DocumentElement!, "html:0").ToArray();
        Assert.Equal(e.Length, a.Length);
        for (int i = 0; i < e.Length; i++)
        {
            (string path, Element want) = e[i];
            Element got = a[i].Element;
            Assert.True(InvalidationTests.Same(got.Style!, want.Style!), $"{what}: {path}: {Differences(got.Style, want.Style)}");
            Assert.True(got.CustomProperties!.Equivalent(want.CustomProperties!), $"{what}: {path}: custom properties");
            Assert.True(InvalidationTests.Same(got.BeforeStyle, want.BeforeStyle), $"{what}: {path}::before: {Differences(got.BeforeStyle, want.BeforeStyle)}");
            Assert.True(InvalidationTests.Same(got.AfterStyle, want.AfterStyle), $"{what}: {path}::after: {Differences(got.AfterStyle, want.AfterStyle)}");
            Assert.True(InvalidationTests.Same(got.MarkerStyle, want.MarkerStyle), $"{what}: {path}::marker: {Differences(got.MarkerStyle, want.MarkerStyle)}");
        }
    }

    private static string Differences(ComputedStyle got, ComputedStyle want)
    {
        if (got == null || want == null)
            return got == null ? "none, without the caches one" : "one, without the caches none";
        var lines = new List<string>();
        for (int p = 0; p < CssProperties.Count; p++)
        {
            if (!got[(CssProperty)p].Equals(want[(CssProperty)p]))
                lines.Add($"{CssProperties.Name((CssProperty)p)}: {got[(CssProperty)p]}, without the caches {want[(CssProperty)p]}");
        }
        return string.Join("; ", lines);
    }

    /// <summary>
    /// With both caches off, the matched-properties cache alone, and both on: the same styles and the same number of
    /// diagnostics after loading and after each round of texts; the attribute cache shares texts. Returns the cache hits
    /// without sharing texts and with.
    /// </summary>
    private static (int Without, int With) AssertSharingChangesNothing(Func<bool, bool, (Document Document, StyleEngine Engine, Diagnostics Diagnostics)> load)
    {
        var reference = load(false, false);
        var cacheOnly = load(true, false);
        var both = load(true, true);
        Check("loaded");
        foreach (int round in Rounds)
        {
            foreach (var run in new[] { reference, cacheOnly, both })
            {
                Assign(run.Document, round);
                run.Engine.Style(run.Document);
            }
            Check($"texts from {round}");
        }
        Assert.Equal(0, cacheOnly.Engine.StyleAttributesShared);
        Assert.True(both.Engine.StyleAttributesShared > 0, "no text shared");
        return (cacheOnly.Engine.CacheHits, both.Engine.CacheHits);

        void Check(string what)
        {
            AssertSameStyles(reference.Document, cacheOnly.Document, what + ", the matched-properties cache alone");
            AssertSameStyles(reference.Document, both.Document, what + ", both caches");
            Assert.Equal(reference.Diagnostics.Count, cacheOnly.Diagnostics.Count);
            Assert.Equal(reference.Diagnostics.Count, both.Diagnostics.Count);
        }
    }

    [Theory]
    [MemberData(nameof(MarkupParserTests.Pages), MemberType = typeof(MarkupParserTests))]
    public void SharingByTextChangesNothingOnTheReferencePages(string page)
        => AssertSharingChangesNothing((cache, attributes) =>
        {
            (Document document, StyleEngine engine, _, Diagnostics diagnostics) = StyleTests.Style(page, cache: cache, attributes: attributes);
            return (document, engine, diagnostics);
        });

    /// <summary>
    /// Parents whose non-inherited values differ under equal inherited ones (.wide, .narrow), overridden custom
    /// properties, a flex parent, an em parent, images with and without width and height (an aspect-ratio hint), and a
    /// rule taking a non-inherited value by a var() fallback of inherit, which the matched rules' own check misses.
    /// </summary>
    [Fact]
    public void SharingByTextChangesNothingOnASyntheticPage()
    {
        (int without, int with) = AssertSharingChangesNothing(LoadSynthetic);
        Assert.True(with > without, $"{with} cache hits sharing texts, {without} not");     // siblings given one text share a style
    }

    [Fact]
    public void AnInvalidTextReportsForEachElementGivenIt()
    {
        foreach (bool attributes in new[] { false, true })
        {
            (Document document, StyleEngine engine, Diagnostics diagnostics) = LoadSynthetic(cache: true, attributes);
            int style = document.Atoms.Intern("style");
            List<Element> paragraphs = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.Tag == KnownAtoms.P).ToList();
            int before = diagnostics.Count;
            foreach (Element p in paragraphs)
                p.SetAttribute(style, new string("width: bogus; color: #00ff00".AsSpan()));
            engine.Style(document);
            Assert.Equal(paragraphs.Count, diagnostics.Count - before);
            Assert.All(paragraphs, p => Assert.Equal(0x00ff00ffu, p.Style!.Color.Rgba));
        }
    }

    /// <summary>
    /// Texts made anew for every move, as Razor formats an arrow's turn, over 600 angles: once each text has
    /// been seen, a move parses nothing, and elements given the same text share one style.
    /// </summary>
    [Fact]
    public void AWarmMoveParsesNoTextSeenBeforeAndSharesStyles()
    {
        const int Arrows = 2000;
        var markup = new System.Text.StringBuilder("<!DOCTYPE html><html><head><style>.a { width: 8px; height: 2px; }</style></head><body>");
        for (int row = 0; row < Arrows / 50; row++)
        {
            markup.Append("<div>");
            for (int column = 0; column < 50; column++)
                markup.Append("<div class=\"a\"></div>");
            markup.Append("</div>");
        }
        markup.Append("</body></html>");
        (Document document, DocumentView view) = HitTestTests.Page(markup.ToString());
        view.Update(400, 300);
        StyleEngine engine = view.Style;
        int style = document.Atoms.Intern("style");
        List<Element> arrows = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass("a")).ToList();
        Assert.Equal(Arrows, arrows.Count);

        void Turn(int towards)
        {
            for (int i = 0; i < arrows.Count; i++)
                arrows[i].SetAttribute(style, FormattableString.Invariant($"transform: rotate({(i * 7 + towards) % 600 / 10.0:0.#}deg)"));
        }

        for (int warm = 0; warm < 2; warm++)
        {
            Turn(0);
            view.Update(400, 300);
            Turn(300);
            view.Update(400, 300);
        }
        StylePhases phases = engine.Phases;
        int shared = engine.StyleAttributesShared, hits = engine.CacheHits;
        Turn(0);
        view.Update(400, 300);
        long styled = view.StyleBytes;

        Assert.Equal(0, (engine.Phases - phases).AttributeParsing.Count);
        Assert.Equal(Arrows, engine.StyleAttributesShared - shared);
        Assert.Equal(Arrows, engine.CacheHits - hits);                     // every text's style is kept from the warm moves
        Assert.True(styled <= 1024, $"style allocated {styled} B for {Arrows} arrows");
    }

    /// <summary>
    /// S52 (Performance-Plan.md P2) through style attributes: children sharing one text that declares in the group their
    /// parent animates take the parent's value on every frame, not a style cached on the group the animator rewrites.
    /// </summary>
    [Fact]
    public void ChildrenSharingATextInTheirParentsAnimatedGroupFollowItEveryFrame()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes tint { to { color: #00ff00 } }
            @keyframes grow { to { font-size: 32px } }
            #tint { color: #000000; animation: tint 1s linear forwards; }
            #grow { font-size: 16px; animation: grow 1s linear forwards; }
            </style></head>
            <body><div id="tint"><p id="a" style="text-align: center">a</p><p id="b" style="text-align: center">b</p></div>
            <div id="grow"><p id="c" style="font-style: italic; margin-left: 1em">c</p><p id="d" style="font-style: italic; margin-left: 1em">d</p></div></body></html>
            """, v => v.Animations.Clock = () => now);
        view.Update(400, 300);
        for (int frame = 1; frame <= 4; frame++)
        {
            now = frame * 200;
            view.Update(400, 300);
            uint color = HitTestTests.ById(document, "tint").Style!.Color.Rgba;
            float size = HitTestTests.ById(document, "grow").Style!.FontSize;
            Assert.True(color != 0x000000FFu && size > 16, $"{now} ms: tint {color:X8}, grow {size}");
            foreach (string id in new[] { "a", "b" })
                Assert.Equal(color, HitTestTests.ById(document, id).Style!.Color.Rgba);
            foreach (string id in new[] { "c", "d" })
            {
                Assert.Equal(size, HitTestTests.ById(document, id).Style!.FontSize);
                Assert.Equal(size, HitTestTests.ById(document, id).Style![CssProperty.MarginLeft].Number);
            }
        }
        Assert.True(view.Style.StyleAttributesShared > 0);
    }
}
