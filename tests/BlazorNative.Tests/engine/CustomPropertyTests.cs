using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// Custom properties (Tech-Debt S60): layered over what an element inherits and held by the element, not its style. A
/// change restyles to what a fresh style of the document gives, keeps the style objects whose values stay, keeps the
/// generated styles that read none of what changed, and allocates no more than the new layers and values.
/// </summary>
public class CustomPropertyTests
{
    [Theory]
    [InlineData("--a: 10px", "--a: inherit", 10f)]
    [InlineData("--a: 10px", "--a: unset", 10f)]
    [InlineData("--a: 10px", "--a: revert", 10f)]
    [InlineData("--a: 10px", "--a: INHERIT", 10f)]
    [InlineData("--a: 10px", "--a: 30px; --a: inherit", 10f)]         // the later declaration wins
    [InlineData("--a: 10px", "--a: inherit; --a: 30px", 30f)]
    [InlineData("--a: 10px", "--a: initial", 1f)]                     // invalid: the fallback
    [InlineData("--a: 10px", "--a: initial; --a: 30px", 30f)]
    [InlineData("--a: 10px", "--a: 30px !important; --a: initial", 30f)]
    [InlineData("--a: 10px", "", 10f)]
    [InlineData("--a: initial", "", 1f)]
    [InlineData("", "--a: inherit", 1f)]                              // nothing to inherit: invalid
    [InlineData("--a: 10px", "--a: var(--b, 20px); --b: initial", 20f)]
    public void CssWideKeywordsOnACustomPropertyActAsCssVariablesSays(string parent, string declarations, float width)
    {
        // var() alone is substituted as text, inside calc() typed (Performance-Plan.md P19).
        string markup = $$"""
            <!DOCTYPE html><html><head><style>
            .t, .t::after { width: var(--a, 1px); }
            .c, .c::after { width: calc(var(--a, 1px)); }
            .t::after, .c::after { content: ""; }
            </style></head><body><div style="{{parent}}">
            <div class="t" style="{{declarations}}"><span></span></div>
            <div class="c" style="{{declarations}}"><span></span></div>
            </div></body></html>
            """;
        (Document document, _) = Styled(markup);
        int a = document.Atoms.Intern("--a");
        foreach (Element element in Elements(document).Where(e => e.HasClass(document.Atoms.Intern("t")) || e.HasClass(document.Atoms.Intern("c"))))
        {
            Assert.Equal(CssValue.Length(width, CssUnit.Px), element.Style![CssProperty.Width]);
            Assert.Equal(CssValue.Length(width, CssUnit.Px), element.AfterStyle![CssProperty.Width]);
            Assert.Equal(element.CustomProperties!.Get(a), element.FirstElementChild!.CustomProperties!.Get(a));
        }
    }

    private const string Synthetic = """
        <!DOCTYPE html><html><head><style>
        :root { --k: 2; --s: 1px; --c: #112233; }
        .deep { --s: 2px; }
        .d { --n: 1; }
        .leaf { width: calc(var(--d0) + var(--d11) + var(--s)); margin-left: var(--s); color: var(--c); }
        .list { --k: 3; }
        .list.alt { --k: 5; --c: initial; }
        .list.x9 { --x: 9; }
        .list.m { margin-left: 6px; }
        .list.s5 { --s: 5px; }
        .item { width: calc(var(--x) * var(--k) * 1px); color: var(--c, green); margin-left: var(--s); }
        .item.own { --x: 7; }
        .item::before { content: "b"; color: red; margin-left: inherit; }
        .item::after { content: ""; width: calc(var(--x) * 1px); }
        .item.keyword { --x: inherit; }
        .item.invalid { --x: initial; }
        .item.unset { --k: unset; }
        .reads-none::after { content: "n"; padding-left: 3px; }
        .flexy { display: flex; }
        .em { font-size: calc(var(--k) * 4px); }
        .em .item::before { font-size: 2em; }
        li.item { display: list-item; }
        </style></head><body>
        <div id="deep" class="deep"></div>
        <div id="list" class="list"></div>
        <div id="other" class="list reads-none"><p class="reads-none">r</p></div>
        </body></html>
        """;

    /// <summary>
    /// After each change the incremental restyle equals a fresh style of the same document (no previous styles, a new
    /// engine): custom properties inherited and overridden through more layers than are kept apart, var() in an element's
    /// and its ::before's and ::after's styles, fallbacks without @property, inherit, initial and unset on custom
    /// properties, a ::before taking a non-inherited value with inherit, flex blockification and em sizes from var().
    /// </summary>
    [Fact]
    public void ChangesRestyleToWhatAFreshStyleGives()
    {
        (Document document, StyleEngine engine) = Styled(Synthetic);
        (Document fresh, _) = Styled(Synthetic);
        void Both(Action<Document> change, string what)
        {
            change(document);
            change(fresh);
            engine.Style(document);
            AssertFresh(document, fresh, what);
        }

        Both(d => Build(d), "built");
        foreach (string k in new[] { "--k: 4", "--k: 4; --s: 3px", "--k: 6; --c: #445566", "", "--x: 9", "--k: inherit", "--k: initial" })
            Both(d => Set(d, "list", k), $"#list style '{k}'");
        foreach (string classes in new[] { "list x9", "list", "list m", "list m x9", "list x9", "list s5", "list", "list alt" })
            Both(d => ById(d, "list").SetAttribute(d.Atoms.Intern("class"), classes), $"#list's classes '{classes}'");
        Both(d => ById(d, "list").SetAttribute(d.Atoms.Intern("class"), "list alt flexy"), "#list flexy");
        Both(d => ById(d, "list").SetAttribute(d.Atoms.Intern("class"), "list em"), "#list em");
        Both(d => Set(d, "list", "--k: 8"), "#list em, --k: 8");
        Both(d => Set(d, "deep", "--d0: 4px; --s: 9px"), "#deep's top");
        Both(d => Set(d, "deep-5", "--s: inherit"), "#deep-5 inherits --s");
        Both(d => Set(d, "deep-5", "--s: initial"), "#deep-5 makes --s invalid");
        Both(d => Set(d, "deep-11", "--d11: 5px"), "#deep-11");
        Both(d => Set(d, "deep", ""), "#deep's top cleared");
        Both(d => Set(d, "item-3", "--x: 30"), "an item's own");
        Both(d => Set(d, "list", "--k: 2"), "the list again");
        Both(d => ById(d, "other").SetAttribute(d.Atoms.Intern("style"), "--k: 11"), "#other");

        static void Build(Document d)
        {
            Element deep = ById(d, "deep");
            for (int i = 0; i < 12; i++)
            {
                Element child = d.CreateElement(d.Atoms.Intern("div"));
                child.SetAttribute(d.Atoms.Intern("id"), $"deep-{i}");
                child.SetAttribute(d.Atoms.Intern("class"), "d");
                child.SetAttribute(d.Atoms.Intern("style"), $"--d{i}: {i}px");
                deep.AppendChild(child);
                deep = child;
            }
            Element leaf = d.CreateElement(d.Atoms.Intern("span"));
            leaf.SetAttribute(d.Atoms.Intern("class"), "leaf");
            deep.AppendChild(leaf);
            string[] kinds = ["", "own", "keyword", "invalid", "unset", "reads-none", "own reads-none"];
            Element list = ById(d, "list");
            for (int i = 0; i < 21; i++)
            {
                Element item = d.CreateElement(d.Atoms.Intern(i % 3 == 0 ? "li" : "div"));
                item.SetAttribute(d.Atoms.Intern("id"), $"item-{i}");
                item.SetAttribute(d.Atoms.Intern("class"), ("item " + kinds[i % kinds.Length]).Trim());
                if (i % 2 == 0)
                    item.SetAttribute(d.Atoms.Intern("style"), $"--x: {i % 4}");
                list.AppendChild(item);
            }
        }
    }

    /// <summary>
    /// A custom property's change on a list of 1,000 items, warm: items that only inherit and whose values stay keep their
    /// style objects and allocate nothing; items with their own allocate a layer each over the same arrays, and their
    /// generated styles, one reading the item's custom properties to the same value and one reading none, stay.
    /// </summary>
    [Fact]
    public void ACustomPropertyChangeOnAListAllocatesOnlyTheNewLayers()
    {
        const int Count = 1000;
        var markup = new System.Text.StringBuilder("""
            <!DOCTYPE html><html><head><style>
            .i { width: calc(var(--w) * 1px); }
            .o { width: calc(var(--x) * 1px); }
            .o::before { content: "b"; color: red; }
            .o::after { content: ""; width: calc(var(--x) * 1px); }
            </style></head><body>
            """);
        foreach (string kind in new[] { "i", "o" })
        {
            markup.Append($"<div id=\"{kind}\" style=\"--w: 4; --unread: 0\">");
            for (int i = 0; i < Count; i++)
                markup.Append(kind == "o" ? $"<div class=\"o\" style=\"--x: {i % 10}\"></div>" : "<div class=\"i\"></div>");
            markup.Append("</div>");
        }
        markup.Append("</body></html>");
        (Document document, StyleEngine engine) = Styled(markup.ToString());
        Element inheriting = ById(document, "i"), owning = ById(document, "o");
        List<Element> items = Elements(document).Where(e => e.HasClass(document.Atoms.Intern("o"))).ToList();

        long Change(Element element, string text)
        {
            element.SetAttribute(document.Atoms.Intern("style"), text);
            long before = GC.GetAllocatedBytesForCurrentThread();
            engine.Style(document);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        for (int warm = 0; warm < 3; warm++)
        {
            Change(inheriting, "--w: 4; --unread: 1");
            Change(inheriting, "--w: 4; --unread: 0");
            Change(owning, "--w: 4; --unread: 1");
            Change(owning, "--w: 4; --unread: 0");
        }
        ComputedStyle style = items[3].Style!, before = items[3].BeforeStyle!, after = items[3].AfterStyle!;
        CustomProperties layer = items[3].CustomProperties!;
        ComputedStyle inheritingStyle = inheriting.FirstElementChild!.Style!;

        long inheritingBytes = Change(inheriting, "--w: 4; --unread: 1");
        long owningBytes = Change(owning, "--w: 4; --unread: 1");

        Assert.Same(inheritingStyle, inheriting.FirstElementChild!.Style);
        Assert.Same(style, items[3].Style);
        Assert.Same(before, items[3].BeforeStyle);
        Assert.Same(after, items[3].AfterStyle);
        Assert.NotSame(layer, items[3].CustomProperties);
        Assert.Same(layer.OwnNames, items[3].CustomProperties!.OwnNames);
        Assert.True(inheritingBytes <= 256, $"{inheritingBytes:N0} B for 1,000 items that only inherit");
        Assert.True(owningBytes <= Count * 56L + 256, $"{owningBytes / Count:N0} B an item with its own");
    }

    private const string Generating = """
        <!DOCTYPE html><html><head><style>
        .inh::after, .var::after, .nv::after, .cls::after, .hov::after, .at::after, .ni::after, .em::after, .c::after, .sib::after { content: "x"; }
        .var::after { width: calc(var(--w, 1) * 1px); }
        .nv::after { padding-left: 2px; }
        .cls.lit::after { content: "on"; color: teal; }
        .hov:hover::after { color: green; }
        .at[data-k]::after { content: attr(data-k); }
        .ni::after { margin-left: inherit; }
        .em::after { width: 2em; }
        .p.on .c::after { color: purple; }
        .mark + .sib::after { content: "after a mark"; }
        li { display: list-item; }
        /*TESTED*/
        </style></head><body>
        <div id="inh" class="inh"></div><div id="var" class="var"></div><div id="nv" class="nv"></div>
        <div id="cls" class="cls"></div><div id="hov" class="hov"></div><div id="at" class="at"></div>
        <div id="ni" class="ni"></div><div id="em" class="em"></div>
        <div id="p" class="p"><div id="c" class="c"></div></div>
        <div id="m"></div><div id="sib" class="sib"></div>
        <ul><li id="li">i</li></ul>
        </body></html>
        """;

    /// <summary>
    /// An element restyled by its style attribute keeps its pseudo-elements' match and cascade only while nothing else
    /// marked it (Tech-Debt S80): after each change, every style equals a fresh style of the document. Each change is a
    /// style attribute's, alone or in the same pass as a change of what the element's ::after matches (a class, a state,
    /// a tested attribute, an ancestor's class, the previous sibling's class), in either order; with a rule testing
    /// <c>style</c> itself, a style attribute keeps nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedStylesFollowAStyleAttributeChangeAsAFreshStyleDoes(bool styleTested)
    {
        string markup = Generating.Replace("/*TESTED*/", styleTested ? ".nv[style*=\"30deg\"]::after { content: \"t\"; }" : "");
        (Document document, StyleEngine engine) = Styled(markup);
        (Document fresh, _) = Styled(markup);
        void Both(Action<Document, StyleEngine> change, string what)
        {
            change(document, engine);
            change(fresh, null);
            engine.Style(document);
            AssertFresh(document, fresh, what);
        }
        void Class(Document d, string id, string classes) => ById(d, id).SetAttribute(d.Atoms.Intern("class"), classes);
        void Hover(Document d, StyleEngine e, bool on)
        {
            Element element = ById(d, "hov");
            if (element.SetState(ElementState.Hover, on))
                e?.StateChanged(element, ElementState.Hover);
        }

        Both((d, _) => Set(d, "inh", "color: red"), "an inherited value");
        Both((d, _) => Set(d, "var", "--w: 5"), "a custom property ::after reads");
        Both((d, _) => Set(d, "var", "--w: 5; transform: rotate(10deg)"), "a value ::after does not read, the custom property the same");
        ComputedStyle kept = ById(document, "nv").AfterStyle!;
        Both((d, _) => Set(d, "nv", "transform: rotate(10deg)"), "a value ::after does not read");
        if (!styleTested)
            Assert.Same(kept, ById(document, "nv").AfterStyle);
        Both((d, _) => Set(d, "nv", "transform: rotate(30deg)"), "a value ::after does not read, which [style] tests");
        Both((d, _) => { Set(d, "cls", "transform: rotate(1deg)"); Class(d, "cls", "cls lit"); }, "style then a class ::after matches");
        Both((d, _) => { Class(d, "cls", "cls"); Set(d, "cls", "transform: rotate(2deg)"); }, "a class ::after matches then style");
        Both((d, _) => { Set(d, "cls", "transform: rotate(1deg)"); Set(d, "cls", "transform: rotate(2deg)"); Class(d, "cls", "cls lit"); Set(d, "cls", ""); }, "styles, a class, a style");
        Both((d, e) => { Set(d, "hov", "transform: rotate(1deg)"); Hover(d, e, true); }, "style then :hover::after");
        Both((d, e) => { Hover(d, e, false); Set(d, "hov", "transform: rotate(2deg)"); }, ":hover::after cleared then style");
        Both((d, _) => { Set(d, "at", "transform: rotate(1deg)"); ById(d, "at").SetAttribute(d.Atoms.Intern("data-k"), "one"); }, "style then attr() given");
        Both((d, _) => { ById(d, "at").SetAttribute(d.Atoms.Intern("data-k"), "two"); Set(d, "at", "transform: rotate(2deg)"); }, "attr() changed then style");
        Both((d, _) => { ById(d, "at").RemoveAttribute(d.Atoms.Intern("data-k")); Set(d, "at", ""); }, "attr() removed then style");
        Both((d, _) => Set(d, "ni", "margin-left: 7px"), "a non-inherited value ::after takes with inherit");
        Both((d, _) => Set(d, "ni", "margin-left: 7px; padding-left: 1px"), "another non-inherited value, ::after taking one with inherit");
        Both((d, _) => Set(d, "em", "font-size: 20px"), "the font size ::after's em reads");
        Both((d, _) => Set(d, "em", "font-size: 20px; display: flex"), "flex-ness");
        Both((d, _) => { Set(d, "c", "transform: rotate(1deg)"); Class(d, "p", "p on"); }, "style then the parent's class");
        Both((d, _) => { Class(d, "p", "p"); Set(d, "c", "transform: rotate(2deg)"); }, "the parent's class then style");
        Both((d, _) => { Set(d, "sib", "transform: rotate(1deg)"); Class(d, "m", "mark"); }, "style then the previous sibling's class");
        Both((d, _) => { Class(d, "m", ""); Set(d, "sib", "transform: rotate(2deg)"); }, "the previous sibling's class then style");
        Both((d, _) => Set(d, "li", "color: red"), "a marker's inherited value");
        Both((d, _) => Set(d, "li", "color: red; list-style-type: square"), "a marker's type");
        Both((d, _) => Set(d, "li", "color: red; display: block"), "a marker gone");
    }

    private static void Set(Document document, string id, string text) => ById(document, id).SetAttribute(document.Atoms.Intern("style"), text);

    private static Element ById(Document document, string id)
        => Elements(document).First(e => e.GetAttribute(document.Atoms.Intern("id")) == id);

    private static IEnumerable<Element> Elements(Document document) => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element);

    /// <summary><paramref name="fresh"/> styled anew by a new engine, from no styles, equals <paramref name="document"/>.</summary>
    private static void AssertFresh(Document document, Document fresh, string what)
    {
        foreach (Element element in Elements(fresh))
        {
            element.Style = element.BeforeStyle = element.AfterStyle = element.MarkerStyle = null;
            element.CustomProperties = null;
        }
        (_, StyleEngine engine) = Styled(fresh);
        var got = StyleTests.Elements(document.DocumentElement!, "html:0").ToArray();
        var want = StyleTests.Elements(fresh.DocumentElement!, "html:0").ToArray();
        Assert.Equal(want.Length, got.Length);
        for (int i = 0; i < want.Length; i++)
        {
            (string path, Element g) = got[i];
            Element w = want[i].Element;
            Assert.True(InvalidationTests.Same(g.Style!, w.Style!), $"{what}: {path}: {InvalidationTests.Differences(g.Style!, w.Style!)}");
            Assert.True(InvalidationTests.Same(g.BeforeStyle, w.BeforeStyle), $"{what}: {path}::before: {InvalidationTests.Differences(g.BeforeStyle!, w.BeforeStyle!)}");
            Assert.True(InvalidationTests.Same(g.AfterStyle, w.AfterStyle), $"{what}: {path}::after: {InvalidationTests.Differences(g.AfterStyle!, w.AfterStyle!)}");
            Assert.True(InvalidationTests.Same(g.MarkerStyle, w.MarkerStyle), $"{what}: {path}::marker: {InvalidationTests.Differences(g.MarkerStyle!, w.MarkerStyle!)}");
            Assert.True(g.CustomProperties!.Equivalent(w.CustomProperties!), $"{what}: {path}: custom properties");
        }
        Assert.True(engine.ElementsStyled >= want.Length);
    }

    private static (Document Document, StyleEngine Engine) Styled(string markup)
    {
        Document document = MarkupParser.Parse(markup, "test.html", new AtomTable(), new Diagnostics())!;
        return Styled(document);
    }

    private static (Document Document, StyleEngine Engine) Styled(Document document)
    {
        var diagnostics = new Diagnostics();
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(document.Atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, "test.html", CssOrigin.Author, document.Atoms, diagnostics));
        }
        var engine = new StyleEngine(document.Atoms, sheets, 800, 600, diagnostics);
        engine.Style(document);
        return (document, engine);
    }
}
