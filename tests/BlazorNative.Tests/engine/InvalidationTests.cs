using System.Text.Json;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// Style invalidation (Performance-Plan.md P3): after each change, restyled only as far as the dirty flags reach, every
/// element's computed styles (its own, its ::before's, ::after's and marker's) equal a full restyle of the document.
/// </summary>
public class InvalidationTests
{
    private const string Synthetic = """
        <!DOCTYPE html>
        <html><head><style>
        :root { --accent: #2e6da4; font-size: 16px; }
        .card { background-color: #eeeeee; padding: 4px; }
        .card:hover { background-color: #3366cc; }
        .box:hover { background-color: #cc6633; }
        .card:hover .label, .card.on .label { color: #ffffff; }
        .card > .label:focus { outline: 1px solid red; }
        .tip:hover + .note, .tip.on + .note { color: #00aa00; }
        .tip.on ~ .later, .tip:active ~ .later { margin-left: 3px; }
        .a + .b + .c { font-weight: bold; }
        .on { border-top: 2px solid; }
        .wide { width: 300px; border-left: 3px solid; }
        .inherit-w { width: inherit; border-left-width: inherit; border-left-style: inherit; }
        .var { color: var(--accent); padding-left: var(--gap, 1px); }
        .themed { --accent: #aa0000; --gap: 7px; }
        .flexy { display: flex; }
        .rem { margin-top: 2rem; }
        .em { font-size: 1.25em; }
        .em .em-child { width: 3em; }
        [data-kind=x] { letter-spacing: 2px; }
        [data-kind] .under-kind { text-decoration: underline; }
        [data-label]::after { content: attr(data-label); color: var(--accent); }
        .before::before { content: "x"; font-size: 2em; }
        .on.before::before { color: #00ff00; }
        .tip:hover::after { content: "!"; }
        .title:is(.card:hover *) { font-style: italic; }
        .item:nth-child(2 of .sel) { background-color: #ffff00; }
        .item:not(.sel) { opacity: 0.5; }
        input:disabled { opacity: 0.25; }
        a:any-link { color: blue; }
        #target { color: #123456; }
        #target .in-target { color: #654321; }
        p:empty { height: 5px; }
        li { color: #222222; }
        </style></head>
        <body>
        <div class="card" id="card"><p class="label" id="label">Label <span class="title">t</span></p><div class="var">v<span>s</span></div></div>
        <div class="box" id="box"><span>a</span><span>b</span></div>
        <div class="tip" id="tip"></div><div class="note">note</div><div class="later"><span>l</span></div><div class="later">l2</div>
        <div class="a"></div><div class="b"></div><div class="c"><span>c</span></div>
        <div class="wide" id="wide"><div class="inherit-w"><span>i</span></div><div>plain</div></div>
        <div id="themed"><div class="var">a</div><div><div class="var" data-label="lbl">b</div></div></div>
        <div id="flex"><span>one</span><span>two</span></div>
        <div class="em" id="em"><div class="em-child rem">e</div><div class="before">b</div></div>
        <div data-x="1" id="kind"><span class="under-kind">k</span></div>
        <ul id="items"><li class="item">1</li><li class="item sel">2</li><li class="item">3</li><li class="item sel">4</li></ul>
        <input id="input"><a id="link">a link</a>
        <div id="other"><span class="in-target">t</span></div>
        <p id="empty"></p>
        </body></html>
        """;

    private static (Document Document, StyleEngine Engine, List<CssStyleSheet> Sheets) Load(string markup, string name, float width, float height)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, name, atoms, diagnostics)!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, name, CssOrigin.Author, atoms, diagnostics));
        }
        Assert.True(diagnostics.Errors == 0, string.Join("\n", diagnostics));
        var engine = new StyleEngine(atoms, sheets, width, height, diagnostics);
        engine.Style(document);
        return (document, engine, sheets);
    }

    private static (Document Document, StyleEngine Engine, List<CssStyleSheet> Sheets) LoadPage(string page)
    {
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        return Load(File.ReadAllText(Repository.Path("tests/reference/pages", page + ".html")), page + ".html", viewport[0].GetSingle(), viewport[1].GetSingle());
    }

    /// <summary>The names the sheets' selectors test, arguments included: the classes, ids and attributes worth changing.</summary>
    private static (HashSet<string> Classes, HashSet<string> Ids, Dictionary<string, string> Attributes) Tested(List<CssStyleSheet> sheets, AtomTable atoms)
    {
        var classes = new HashSet<string>();
        var ids = new HashSet<string>();
        var attributes = new Dictionary<string, string>();
        foreach (CssStyleSheet sheet in sheets)
        {
            foreach (CssStyleRule rule in sheet.Rules)
            {
                foreach (Selector selector in rule.Selectors)
                    Add(selector);
            }
        }
        return (classes, ids, attributes);

        void Add(Selector selector)
        {
            foreach (SimpleSelector simple in selector.Simples)
            {
                switch (simple.Kind)
                {
                    case SimpleSelectorKind.Class:
                        classes.Add(atoms.Name(simple.Atom));
                        break;
                    case SimpleSelectorKind.Id:
                        ids.Add(atoms.Name(simple.Atom));
                        break;
                    case SimpleSelectorKind.AnyLink:
                        attributes.TryAdd("href", "x.html");
                        break;
                    case >= SimpleSelectorKind.AttributeExists and <= SimpleSelectorKind.AttributeSubstring or SimpleSelectorKind.Disabled or SimpleSelectorKind.Enabled:
                        attributes.TryAdd(atoms.Name(simple.Atom), simple.Value ?? "");
                        break;
                }
                foreach (Selector argument in simple.Arguments ?? [])
                    Add(argument);
            }
        }
    }

    /// <summary>Each element's styles, by reference: styles are immutable, so they keep what the incremental pass made.</summary>
    private static List<(string Path, ComputedStyle Style, ComputedStyle Before, ComputedStyle After, ComputedStyle Marker)> Snapshot(Document document)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => (e.Path, e.Element.Style!, e.Element.BeforeStyle, e.Element.AfterStyle, e.Element.MarkerStyle)).ToList();

    private static bool Same(ComputedStyle a, ComputedStyle b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null || !a.Custom.SameAs(b.Custom.Names, b.Custom.Values))
            return false;
        for (int g = 0; g < a.Groups.Length; g++)
        {
            for (int slot = 0; slot < a.Groups[g].Values.Length; slot++)
            {
                if (!a.Groups[g].SameSlot(b.Groups[g], slot))
                    return false;
            }
        }
        return true;
    }

    private static string Differences(ComputedStyle a, ComputedStyle b)
    {
        if (a == null || b == null)
            return a == null ? "none, a full restyle gives one" : "one, a full restyle gives none";
        var lines = new List<string>();
        for (int p = 0; p < CssProperties.Count; p++)
        {
            if (!a[(CssProperty)p].Equals(b[(CssProperty)p]))
                lines.Add($"{CssProperties.Name((CssProperty)p)}: {a[(CssProperty)p]} incremental, {b[(CssProperty)p]} full");
        }
        return lines.Count > 0 ? string.Join("; ", lines) : "custom properties";
    }

    /// <summary>Styles what the change dirtied, then restyles everything and checks nothing differs; returns how many elements the change restyled.</summary>
    private static int AssertEqualsFullRestyle(Document document, StyleEngine engine, string change)
    {
        int styled = engine.ElementsStyled;
        engine.Style(document);
        int restyled = engine.ElementsStyled - styled;
        var incremental = Snapshot(document);
        foreach ((string _, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0"))
            Assert.Equal(NodeFlags.None, element.Flags & (NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty | NodeFlags.ChildStyleDirty));
        engine.RestyleAll(document);
        engine.Style(document);
        var full = Snapshot(document);
        for (int i = 0; i < full.Count; i++)
        {
            (string path, ComputedStyle style, ComputedStyle before, ComputedStyle after, ComputedStyle marker) = incremental[i];
            Assert.True(Same(style, full[i].Style), $"{change}: {path}: {Differences(style, full[i].Style)}");
            Assert.True(Same(before, full[i].Before), $"{change}: {path}::before: {Differences(before, full[i].Before)}");
            Assert.True(Same(after, full[i].After), $"{change}: {path}::after: {Differences(after, full[i].After)}");
            Assert.True(Same(marker, full[i].Marker), $"{change}: {path}::marker: {Differences(marker, full[i].Marker)}");
        }
        return restyled;
    }

    private static readonly ElementState[] States =
        [ElementState.Hover, ElementState.Active, ElementState.Focus, ElementState.FocusVisible, ElementState.FocusWithin, ElementState.Target, ElementState.Checked];

    private static readonly string[] StyleChanges =
        ["color: #808000", "width: 123px; border-left: 5px solid", "display: flex", "--accent: #00aa55; --gap: 3px", "font-size: 21px", "display: none"];

    /// <summary>
    /// On every element in turn: each state set and cleared, each tested class added and removed, each tested id given
    /// and taken back, each tested attribute set and removed, an untested attribute, and style attributes changing
    /// inherited and non-inherited values, custom properties, flex-ness and the font size. Returns the elements restyled.
    /// </summary>
    private static int ChangeEverything(Document document, StyleEngine engine, List<CssStyleSheet> sheets)
    {
        AtomTable atoms = document.Atoms;
        (HashSet<string> classes, HashSet<string> ids, Dictionary<string, string> attributes) = Tested(sheets, atoms);
        attributes.TryAdd("data-untested", "1");
        int restyled = 0;
        int style = atoms.Intern("style");
        foreach ((string path, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0").ToList())
        {
            foreach (ElementState state in States)
            {
                foreach (bool on in new[] { true, false })
                {
                    if (element.SetState(state, on))
                        engine.StateChanged(element, state);
                    restyled += AssertEqualsFullRestyle(document, engine, $"{path} {state} {(on ? "set" : "cleared")}");
                }
            }
            string ownClasses = element.GetAttribute(KnownAtoms.Class);
            foreach (string name in classes)
            {
                element.SetAttribute(KnownAtoms.Class, ownClasses + " " + name);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} class {name} added");
                if (ownClasses != null)
                    element.SetAttribute(KnownAtoms.Class, ownClasses);
                else
                    element.RemoveAttribute(KnownAtoms.Class);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} class {name} removed");
            }
            string ownId = element.GetAttribute(KnownAtoms.Id);
            foreach (string id in ids)
            {
                element.SetAttribute(KnownAtoms.Id, id);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} id {id}");
                if (ownId != null)
                    element.SetAttribute(KnownAtoms.Id, ownId);
                else
                    element.RemoveAttribute(KnownAtoms.Id);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} id {id} taken back");
            }
            foreach ((string name, string value) in attributes)
            {
                int atom = atoms.Intern(name);
                string own = element.GetAttribute(atom);
                element.SetAttribute(atom, own == value ? value + "-other" : value);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} [{name}] set");
                if (own != null)
                    element.SetAttribute(atom, own);
                else
                    element.RemoveAttribute(atom);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} [{name}] restored");
            }
            string ownStyle = element.GetAttribute(style);
            foreach (string declarations in StyleChanges)
            {
                element.SetAttribute(style, string.IsNullOrEmpty(ownStyle) ? declarations : ownStyle + "; " + declarations);
                restyled += AssertEqualsFullRestyle(document, engine, $"{path} style {declarations}");
            }
            if (ownStyle != null)
                element.SetAttribute(style, ownStyle);
            else
                element.RemoveAttribute(style);
            restyled += AssertEqualsFullRestyle(document, engine, $"{path} style restored");
        }
        return restyled;
    }

    [Theory]
    [MemberData(nameof(MarkupParserTests.Pages), MemberType = typeof(MarkupParserTests))]
    public void ChangesRestyleWhatAFullRestyleWouldOnTheReferencePages(string page)
    {
        (Document document, StyleEngine engine, List<CssStyleSheet> sheets) = LoadPage(page);
        ChangeEverything(document, engine, sheets);
    }

    [Fact]
    public void ChangesRestyleWhatAFullRestyleWouldOnASyntheticPage()
    {
        (Document document, StyleEngine engine, List<CssStyleSheet> sheets) = Load(Synthetic, "synthetic.html", 800, 600);
        int narrow = ChangeEverything(document, engine, sheets);

        (document, engine, sheets) = Load(Synthetic, "synthetic.html", 800, 600);
        engine.UseNarrowInvalidation = false;
        int broad = ChangeEverything(document, engine, sheets);
        Assert.True(narrow * 4 < broad * 3, $"{narrow} elements restyled narrowly, {broad} broadly");
    }

    [Fact]
    public void ATextChangeThatEmptiesAnElementRestylesWhatEmptyMatches()
    {
        (Document document, StyleEngine engine, _) = Load(Synthetic, "synthetic.html", 800, 600);
        Element empty = HitTestTests.ById(document, "empty");
        TextNode text = document.CreateText("");
        empty.AppendChild(text);
        AssertEqualsFullRestyle(document, engine, "an empty text added");
        text.Data = "now some";
        AssertEqualsFullRestyle(document, engine, "text written");
        Assert.True(empty.Style!.Height.IsKeyword(CssKeywords.Auto));
        text.Data = "";
        AssertEqualsFullRestyle(document, engine, "text cleared");
        empty.AppendChild(document.CreateText("more"));
        AssertEqualsFullRestyle(document, engine, "a text inserted");
        empty.RemoveChild(empty.LastChild!);
        AssertEqualsFullRestyle(document, engine, "the text removed");
        Element span = document.CreateElement(KnownAtoms.Span);
        empty.AppendChild(span);
        AssertEqualsFullRestyle(document, engine, "an element inserted");
        HitTestTests.ById(document, "kind").AppendChild(span);
        AssertEqualsFullRestyle(document, engine, "the element moved away");
    }

    [Fact]
    public void ASubjectOnlyChangeRestylesOneElementAndAnUntestedAttributeNone()
    {
        (Document document, StyleEngine engine, _) = Load(Synthetic, "synthetic.html", 800, 600);
        Element wide = HitTestTests.ById(document, "wide"), card = HitTestTests.ById(document, "card"), box = HitTestTests.ById(document, "box");
        int style = document.Atoms.Intern("style");

        Assert.Equal(0, Restyled(() => box.SetAttribute(document.Atoms.Intern("data-untested"), "1")));
        Assert.Equal(NodeFlags.None, document.Flags & (NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty | NodeFlags.ChildStyleDirty));
        Assert.Equal(1, Restyled(() => card.SetAttribute(style, "background-color: #010203")));
        Assert.Equal(1, Restyled(() => SetState(box, ElementState.Hover, true)));          // .box:hover, on the subject only: not its two children
        Assert.Equal(1, Restyled(() => SetState(box, ElementState.Hover, false)));
        Assert.Equal(5, Restyled(() => SetState(card, ElementState.Hover, true)));         // .card:hover .label: the card's subtree

        // A child that takes a non-inherited value with inherit follows any change of its parent's style; its sibling does not.
        Element inheriting = wide.FirstElementChild!;
        Assert.Equal(1 + 1, Restyled(() => wide.SetAttribute(style, "width: 200px")));
        Assert.Equal(200, inheriting.Style!.Width.Number);
        Assert.Equal(1 + 1, Restyled(() => wide.RemoveAttribute(KnownAtoms.Class)));          // .wide is tested on its subject only
        Assert.Equal(0, Restyled(() => wide.SetAttribute(KnownAtoms.Class, "untested")));

        // An inherited value reaches the children, and further only where theirs changed.
        Assert.Equal(1 + 2, Restyled(() => box.SetAttribute(style, "color: #102030")));

        // .card.on .label: the card's subtree (5 elements); .tip.on + .note and ~ .later: every later sibling's subtree.
        int later = StyleTests.Elements(document.DocumentElement!, "html:0").Count(e => e.Element.Parent == card.Parent && e.Element != card);
        Assert.True(Restyled(() => card.SetAttribute(KnownAtoms.Class, "card on")) >= 5 + later);

        int Restyled(Action change)
        {
            int styled = engine.ElementsStyled;
            change();
            engine.Style(document);
            return engine.ElementsStyled - styled;
        }

        void SetState(Element element, ElementState state, bool on)
        {
            if (element.SetState(state, on))
                engine.StateChanged(element, state);
        }
    }
}
