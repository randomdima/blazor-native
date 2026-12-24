using System.Reflection;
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
[Collection(TextPorts.Collection)]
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
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        return Load(File.ReadAllText(Repository.ReferencePages(page + ".html")), page + ".html", viewport[0].GetSingle(), viewport[1].GetSingle());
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

    /// <summary>Each element's styles and custom properties, by reference: both are immutable, so they keep what the incremental pass made.</summary>
    private static List<(string Path, ComputedStyle Style, ComputedStyle Before, ComputedStyle After, ComputedStyle Marker, CustomProperties Custom)> Snapshot(Document document)
        => Tree.Elements(document.DocumentElement!, "html:0")
            .Select(e => (e.Path, e.Element.Style!, e.Element.BeforeStyle, e.Element.AfterStyle, e.Element.MarkerStyle, e.Element.CustomProperties!)).ToList();

    /// <summary>Styles what the change dirtied, then restyles everything and checks nothing differs; returns how many elements the change restyled.</summary>
    private static int AssertEqualsFullRestyle(Document document, StyleEngine engine, string change)
    {
        int styled = engine.ElementsStyled;
        engine.Style(document);
        int restyled = engine.ElementsStyled - styled;
        var incremental = Snapshot(document);
        foreach ((string _, Element element) in Tree.Elements(document.DocumentElement!, "html:0"))
            Assert.Equal(NodeFlags.None, element.Flags & (NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty | NodeFlags.ChildStyleDirty));
        engine.RestyleAll(document);
        engine.Style(document);
        var full = Snapshot(document);
        for (int i = 0; i < full.Count; i++)
        {
            (string path, ComputedStyle style, ComputedStyle before, ComputedStyle after, ComputedStyle marker, CustomProperties custom) = incremental[i];
            Assert.True(StyleComparison.Same(style, full[i].Style), $"{change}: {path}: {StyleComparison.Differences(style, full[i].Style)}");
            Assert.True(custom.Equivalent(full[i].Custom), $"{change}: {path}: custom properties");
            Assert.True(StyleComparison.Same(before, full[i].Before), $"{change}: {path}::before: {StyleComparison.Differences(before, full[i].Before)}");
            Assert.True(StyleComparison.Same(after, full[i].After), $"{change}: {path}::after: {StyleComparison.Differences(after, full[i].After)}");
            Assert.True(StyleComparison.Same(marker, full[i].Marker), $"{change}: {path}::marker: {StyleComparison.Differences(marker, full[i].Marker)}");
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
        foreach ((string path, Element element) in Tree.Elements(document.DocumentElement!, "html:0").ToList())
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
    [MemberData(nameof(ReferencePages.All), MemberType = typeof(ReferencePages))]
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
        Element empty = Tree.ById(document, "empty");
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
        Tree.ById(document, "kind").AppendChild(span);
        AssertEqualsFullRestyle(document, engine, "the element moved away");
    }

    /// <summary>
    /// Rules whose matches follow elements' places among their siblings (Performance-Plan.md P10): each structural
    /// pseudo-class and sibling combinator, on the subject, in an ancestor's compound, in an argument and composed with
    /// <c>+</c>. Each is tested alone, so that what an insertion restyles is what that rule reaches, not the most any reaches.
    /// </summary>
    public static readonly TheoryData<string> StructuralRules =
    [
        "li:first-child { color: #aa0000; }",
        "li:last-child { color: #00aa00; }",
        "li:only-child { color: #0000aa; }",
        ":only-child > span { color: #0a0a0a; }",
        "li:nth-child(odd) { background-color: #eeeeee; }",
        "li:nth-last-child(2) { font-weight: bold; }",
        "li:nth-last-child(odd of .sel) { margin-left: 2px; }",
        "li:nth-child(2 of .sel) { background-color: #ffff00; }",
        ":nth-of-type(2) { margin-top: 1px; }",
        "span:nth-last-of-type(1) { margin-bottom: 1px; }",
        "p:first-of-type { padding-left: 1px; }",
        "p:last-of-type { padding-right: 1px; }",
        "li + li { border-top: 1px solid; }",
        ".a + .b + li { font-style: italic; }",
        ".a ~ li { opacity: 0.5; }",
        "li:empty { height: 5px; }",
        "li:empty + li { height: 7px; }",
        "li:first-child span { color: #123456; }",
        "li:nth-child(3) + li span { color: #654321; }",
        "li:first-child + li { padding-bottom: 2px; }",
        "li:nth-last-child(3) + li { padding-bottom: 3px; }",
        "li:last-child + li, li:only-child ~ li { padding-bottom: 4px; }",
        "li:not(:last-child) { margin-right: 3px; }",
        "li:is(:first-child + li) { padding-top: 2px; }",
    ];

    private static string StructuralPage(string rule) => $$"""
        <!DOCTYPE html>
        <html><head><style>
        li { color: #222222; }
        {{rule}}
        </style></head>
        <body>
        <ul><li>1</li><li>2</li><li>3</li></ul>
        <ul><li>1</li></ul>
        <ul><li class="sel">1</li><li>2</li><li class="sel">3</li><li class="sel">4</li><li>5</li></ul>
        <ul><li class="a">1</li><li class="b">2</li><li>3</li><li class="a">4</li><li>5</li></ul>
        <ul><li></li><li>x</li><li></li><li>y</li></ul>
        <ul><li><span>1</span></li><li><span>2</span><span>2b</span></li><li><span>3</span></li><li><span>4</span></li><li><span>5</span></li></ul>
        <div><span>a</span><p>b</p><span>c</span><p>d</p><span>e</span></div>
        </body></html>
        """;

    [Theory]
    [MemberData(nameof(StructuralRules))]
    public void InsertsAndRemovesRestyleWhatAFullRestyleWouldWithStructuralSelectors(string rule)
    {
        (Document document, StyleEngine engine, _) = Load(StructuralPage(rule), "structural.html", 800, 600);
        InsertAndRemoveEverywhere(document, engine);
    }

    /// <summary>
    /// In every list: an item (plain, with each class the rules test, and empty) inserted at each place and removed again;
    /// each item removed and put back, and emptied and filled again; the first item moved to the end and into the next list, and back; a text node
    /// inserted; the list emptied and filled again.
    /// </summary>
    private static void InsertAndRemoveEverywhere(Document document, StyleEngine engine)
    {
        List<Element> lists = Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element)
            .Where(e => e.Parent is Element { Tag: KnownAtoms.Body }).ToList();
        for (int l = 0; l < lists.Count; l++)
        {
            Element list = lists[l];
            string name = $"list {l}";
            foreach (string classes in new[] { null, "a", "b", "sel", "" })
            {
                for (int at = 0; at <= Items(list).Count; at++)
                {
                    Element added = document.CreateElement(Items(list)[0].Tag);
                    if (!string.IsNullOrEmpty(classes))
                        added.SetAttribute(KnownAtoms.Class, classes);
                    if (classes != "")
                        added.AppendChild(document.CreateText("new"));
                    list.InsertBefore(added, at < Items(list).Count ? Items(list)[at] : null);
                    AssertEqualsFullRestyle(document, engine, $"{name}: {classes ?? "an item"} inserted at {at}");
                    list.RemoveChild(added);
                    AssertEqualsFullRestyle(document, engine, $"{name}: {classes ?? "an item"} removed from {at}");
                }
            }
            for (int at = 0; at < Items(list).Count; at++)
            {
                Element item = Items(list)[at];
                Node next = item.NextSibling;
                list.RemoveChild(item);
                AssertEqualsFullRestyle(document, engine, $"{name}: item {at} removed");
                list.InsertBefore(item, next);
                AssertEqualsFullRestyle(document, engine, $"{name}: item {at} put back");
            }
            foreach (Element item in Items(list))
            {
                if (item.FirstChild is TextNode text)
                {
                    string data = text.Data;
                    text.Data = "";
                    AssertEqualsFullRestyle(document, engine, $"{name}: an item's text cleared");
                    text.Data = data;
                    AssertEqualsFullRestyle(document, engine, $"{name}: and written again");
                }
                else if (item.FirstChild == null)
                {
                    item.AppendChild(document.CreateText("filled"));
                    AssertEqualsFullRestyle(document, engine, $"{name}: an empty item given text");
                    item.RemoveChild(item.FirstChild!);
                    AssertEqualsFullRestyle(document, engine, $"{name}: and emptied again");
                }
            }
            Element first = Items(list)[0];
            list.AppendChild(first);
            AssertEqualsFullRestyle(document, engine, $"{name}: the first item moved to the end");
            list.InsertBefore(first, list.FirstChild);
            AssertEqualsFullRestyle(document, engine, $"{name}: and back");
            Element other = lists[(l + 1) % lists.Count];
            other.InsertBefore(first, Items(other)[Items(other).Count / 2]);
            AssertEqualsFullRestyle(document, engine, $"{name}: the first item moved into list {(l + 1) % lists.Count}");
            list.InsertBefore(first, list.FirstChild);
            AssertEqualsFullRestyle(document, engine, $"{name}: and back");
            list.InsertBefore(document.CreateText(" "), Items(list)[^1]);
            AssertEqualsFullRestyle(document, engine, $"{name}: a text inserted");
            List<Node> children = [];
            while (list.FirstChild != null)
            {
                children.Add(list.FirstChild);
                list.RemoveChild(list.FirstChild);
                AssertEqualsFullRestyle(document, engine, $"{name}: emptied, {children.Count} removed");
            }
            foreach (Node child in children)
            {
                list.AppendChild(child);
                AssertEqualsFullRestyle(document, engine, $"{name}: filled again");
            }
        }

        static List<Element> Items(Element list)
        {
            var items = new List<Element>();
            for (Element item = list.FirstElementChild; item != null; item = item.NextElementSibling)
                items.Add(item);
            return items;
        }
    }

    [Fact]
    public void AnInsertOrRemoveRestylesOnlyTheSiblingsTheSelectorsReach()
    {
        (Document document, StyleEngine engine, _) = Load("""
            <!DOCTYPE html>
            <html><head><style>li:first-child { color: red; } li:last-child { color: blue; } li + li { margin-top: 1px; }</style></head>
            <body><ul id="list"></ul></body></html>
            """, "reach.html", 800, 600);
        Element list = Tree.ById(document, "list");
        for (int i = 0; i < 100; i++)
            list.AppendChild(Item());
        engine.Style(document);

        Assert.Equal(1 + 1, Restyled(() => list.AppendChild(Item())));                         // the new last, and the old last
        Assert.Equal(1 + 1, Restyled(() => list.InsertBefore(Item(), list.FirstChild)));       // the new first, and the old first after it
        Assert.Equal(1 + 2, Restyled(() => list.InsertBefore(Item(), list.FirstElementChild!.NextElementSibling)));    // + reaches the next only
        Assert.Equal(1, Restyled(() => list.RemoveChild(list.LastChild!)));                     // the new last
        Assert.Equal(100 + 1, Restyled(() =>
        {
            for (int i = 0; i < 100; i++)
                list.InsertBefore(Item(), list.FirstChild);                                    // each insert marks the one it pushes on
        }));

        (document, engine, _) = Load("""
            <!DOCTYPE html>
            <html><head><style>li:nth-child(odd) { color: red; }</style></head>
            <body><ul id="list"></ul></body></html>
            """, "nth.html", 800, 600);
        list = Tree.ById(document, "list");
        for (int i = 0; i < 100; i++)
            list.AppendChild(Item());
        engine.Style(document);
        Assert.Equal(1, Restyled(() => list.AppendChild(Item())));                              // nothing after it moves
        Assert.Equal(1 + 3, Restyled(() => list.InsertBefore(Item(), list.LastChild!.PreviousSibling!.PreviousSibling)));     // the three after it
        Assert.Equal(103, Restyled(() => list.InsertBefore(Item(), list.FirstChild)));          // every item moves: the 103 items, the list not

        Element Item()
        {
            Element li = document.CreateElement(KnownAtoms.Li);
            li.AppendChild(document.CreateText("item"));
            return li;
        }

        int Restyled(Action change)
        {
            change();
            return AssertEqualsFullRestyle(document, engine, "a change");
        }
    }

    /// <summary>
    /// Structural rules reach only the siblings that can match them (Tech-Debt S58): rules on one list's items leave another
    /// list's inserts alone, and a run of items attached last first, each before the one attached before it, as Razor
    /// attaches rows, restyles only the run.
    /// </summary>
    [Fact]
    public void AnInsertRestylesOnlyTheSiblingsThatCanMatchARuleReachingThem()
    {
        (Document document, StyleEngine engine, _) = Load("""
            <!DOCTYPE html>
            <html><head><style>
            .zitem:nth-child(odd) { color: red; } .zitem:last-child { color: blue; } .mark ~ .zitem { margin-top: 1px; }
            .other:nth-last-child(2) { color: green; }
            </style></head>
            <body><div id="rows"></div><div id="zebra"></div></body></html>
            """, "keyed.html", 800, 600);
        Element rows = Tree.ById(document, "rows"), zebra = Tree.ById(document, "zebra");
        for (int i = 0; i < 100; i++)
        {
            rows.AppendChild(Item(null));
            zebra.AppendChild(Item("zitem"));
        }
        engine.Style(document);

        Assert.Equal(1, Restyled(() => rows.InsertBefore(Item(null), rows.FirstChild)));
        Assert.Equal(1, Restyled(() => rows.InsertBefore(Item("mark"), rows.FirstElementChild!.NextElementSibling)));
        Assert.Equal(50, Restyled(() => AttachLastFirst(rows, rows.FirstChild, null, 50)));
        Assert.Equal(50, Restyled(() => AttachLastFirst(rows, null, null, 50)));
        Assert.Equal(0, Restyled(() => rows.RemoveChild(rows.FirstChild!)));

        Assert.Equal(50 + 1, Restyled(() => AttachLastFirst(zebra, null, "zitem", 50)));     // and the old last item
        Assert.Equal(50 + 150, Restyled(() => AttachLastFirst(zebra, zebra.FirstChild, "zitem", 50)));   // every item moves
        // The items after it, and the one before, which :last-child reaches; not the other items, which only the
        // before-side reach of .other's rule passes.
        Assert.Equal(1 + 3 + 1, Restyled(() => zebra.InsertBefore(Item("zitem"), ((Element)zebra.LastChild!).PreviousElementSibling!.PreviousElementSibling)));
        Assert.Equal(1 + 2 + 1, Restyled(() => zebra.InsertBefore(Item(null), ((Element)zebra.LastChild!).PreviousElementSibling)));

        Element Item(string classes)
        {
            Element div = document.CreateElement(KnownAtoms.Div);
            if (classes != null)
                div.SetAttribute(KnownAtoms.Class, classes);
            div.AppendChild(document.CreateText("item"));
            return div;
        }

        void AttachLastFirst(Element list, Node before, string classes, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Element item = Item(classes);
                list.InsertBefore(item, before);
                before = item;
            }
        }

        int Restyled(Action change)
        {
            change();
            return AssertEqualsFullRestyle(document, engine, "a change");
        }
    }

    /// <summary>Structural rules whose compounds have keys, one at a time, on lists whose items have them or not (Tech-Debt S58).</summary>
    public static readonly TheoryData<string> KeyedStructuralRules =
    [
        ".sel:nth-child(odd) { color: #aa0000; }",
        ".sel:nth-last-child(odd) { color: #00aa00; }",
        "li.sel:last-of-type { color: #0000aa; }",
        ".sel:first-child, .sel:last-child { font-weight: bold; }",
        ".a ~ .sel { margin-left: 2px; }",
        ".a + .sel { margin-right: 2px; }",
        ".a:first-child + .b { padding-left: 1px; }",
        ".sel:not(:last-child) { padding-right: 1px; }",
        ".sel:nth-child(2 of .a) { padding-top: 1px; }",
        ".sel:is(:nth-child(3n) + li) { padding-bottom: 1px; }",
        ".a:nth-child(odd) > span { color: #123456; }",
        ":is(.a:first-child span) + span { color: #654321; }",
        "#k:nth-child(even) { color: #0a0a0a; }",
    ];

    /// <summary>
    /// With each rule of <see cref="KeyedStructuralRules"/>, in a short and a long list (past the siblings an insertion
    /// marks one by one): runs inserted last first at the start, the end and the middle; an item inserted and a sibling
    /// given a tested class or id before the restyle, and after it; an item inserted before one inserted just before,
    /// with a sibling after removed in between, and before one inserted before the last restyle; items removed throughout. After each, styles equal a full restyle's.
    /// </summary>
    [Theory]
    [MemberData(nameof(KeyedStructuralRules))]
    public void KeyedStructuralRulesRestyleWhatAFullRestyleWouldAsSiblingsGainKeys(string rule)
    {
        var items = new System.Text.StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            string classes = i % 3 == 0 ? "sel" : i % 5 == 0 ? "a" : i % 7 == 0 ? "b" : "";
            items.Append($"<li class=\"{classes}\"><span>{i}</span><span>s</span></li>");
        }
        (Document document, StyleEngine engine, _) = Load($$"""
            <!DOCTYPE html>
            <html><head><style>
            li { color: #222222; }
            {{rule}}
            </style></head>
            <body>
            <ul><li class="a"><span>1</span><span>1b</span></li><li class="b">2</li><li class="sel">3</li><li>4</li></ul>
            <ul>{{items}}</ul>
            <ol><li class="x">x</li><li class="x">y</li></ol>
            </body></html>
            """, "keyed.html", 800, 600);
        List<Element> lists = Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element)
            .Where(e => e.Tag is KnownAtoms.Ul).ToList();
        string[] kinds = ["", "sel", "a", "b", "a sel"];
        foreach (Element list in lists)
        {
            foreach (int at in new[] { 0, Items(list).Count / 2, Items(list).Count })
            {
                Node before = at < Items(list).Count ? Items(list)[at] : null;
                var run = new List<Element>();
                for (int i = 0; i < 25; i++)
                {
                    Element item = Item(kinds[i % kinds.Length]);
                    list.InsertBefore(item, before);
                    run.Add(item);
                    before = item;
                }
                AssertEqualsFullRestyle(document, engine, $"a run inserted last first at {at}");
                foreach (Element item in run)
                    list.RemoveChild(item);
                AssertEqualsFullRestyle(document, engine, $"the run removed from {at}");
            }
            foreach (string name in new[] { "sel", "a", "b" })
            {
                foreach (int distance in new[] { 1, 2, 5, 20 })
                {
                    for (int at = 0; at < Items(list).Count; at += 3)
                    {
                        Element added = Item("");
                        list.InsertBefore(added, Items(list)[at]);
                        foreach (int side in new[] { at + distance, at - distance })
                        {
                            if (side >= 0 && side < Items(list).Count && Items(list)[side] is { } sibling && !sibling.HasClass(document.Atoms.Intern(name)))
                            {
                                Toggle(sibling, name);
                                AssertEqualsFullRestyle(document, engine, $"inserted at {at}, then {name} given to the item {side - at} from it");
                                Toggle(sibling, name);
                                AssertEqualsFullRestyle(document, engine, $"and taken back");
                            }
                        }
                        list.RemoveChild(added);
                        AssertEqualsFullRestyle(document, engine, $"removed from {at}");
                    }
                }
            }
            for (int at = 1; at + 1 < Items(list).Count; at += 4)
            {
                Element y = Item("sel"), x = Item("a");
                list.InsertBefore(y, Items(list)[at]);
                list.RemoveChild(Items(list)[at + 2]);
                list.InsertBefore(x, y);
                AssertEqualsFullRestyle(document, engine, $"inserted at {at} before one inserted just before, a later item removed between");
                list.RemoveChild(x);
                list.RemoveChild(y);
                AssertEqualsFullRestyle(document, engine, $"both removed from {at}");
                list.InsertBefore(y, Items(list)[at]);
                AssertEqualsFullRestyle(document, engine, $"one inserted at {at} again");
                list.InsertBefore(x, y);
                AssertEqualsFullRestyle(document, engine, $"inserted at {at} before one inserted before the last restyle");
                list.RemoveChild(x);
                list.RemoveChild(y);
                AssertEqualsFullRestyle(document, engine, $"both removed again");
            }
            Element identified = Items(list)[Items(list).Count / 2];
            identified.SetAttribute(KnownAtoms.Id, "k");
            AssertEqualsFullRestyle(document, engine, "an id given");
            list.InsertBefore(Item("sel"), list.FirstChild);
            AssertEqualsFullRestyle(document, engine, "an item inserted at the start before the id");
            identified.RemoveAttribute(KnownAtoms.Id);
            AssertEqualsFullRestyle(document, engine, "the id taken back");
            for (int at = Items(list).Count - 1; at >= 0; at -= 2)
            {
                list.RemoveChild(Items(list)[at]);
                AssertEqualsFullRestyle(document, engine, $"item {at} removed");
            }
        }

        Element Item(string classes)
        {
            Element li = document.CreateElement(KnownAtoms.Li);
            if (classes.Length > 0)
                li.SetAttribute(KnownAtoms.Class, classes);
            li.AppendChild(document.CreateElement(KnownAtoms.Span));
            li.AppendChild(document.CreateElement(KnownAtoms.Span));
            return li;
        }

        void Toggle(Element element, string name)
        {
            int atom = document.Atoms.Intern(name);
            string classes = string.Join(' ', element.HasClass(atom)
                ? element.Classes.Where(c => c != atom).Select(document.Atoms.Name)
                : element.Classes.Append(atom).Select(document.Atoms.Name));
            element.SetAttribute(KnownAtoms.Class, classes);
        }

        static List<Element> Items(Element list)
        {
            var items = new List<Element>();
            for (Element item = list.FirstElementChild; item != null; item = item.NextElementSibling)
                items.Add(item);
            return items;
        }
    }

    /// <summary>
    /// A state inside <c>:is()</c> in an ancestor position reaches only the elements one of its arguments could match
    /// (Web-Pages-Plan.md WE19): GitHub's <c>:is(.x:hover, …) .y</c> had restyled every hovered element's subtree, the
    /// root's too, at the first pointer move over the page.
    /// </summary>
    [Fact]
    public void AStateInsideIsReachesOnlyWhatItsArgumentsCouldMatch()
    {
        (Document document, StyleEngine engine, _) = Load("""
            <!DOCTYPE html><html><head><style>
            :is(.card:hover, .tile:focus) .label { color: #c00000; }
            </style></head><body><div id="outer"><div id="card" class="card"><span class="label" id="label">a</span><span>b</span></div></div></body></html>
            """, "is.html", 800, 600);
        Element outer = Tree.ById(document, "outer"), card = Tree.ById(document, "card"), label = Tree.ById(document, "label");
        Assert.Equal(0, Restyled(() => SetState(outer, ElementState.Hover, true)));          // neither .card nor .tile: nothing
        Assert.Equal(3, Restyled(() => SetState(card, ElementState.Hover, true)));           // the card's subtree
        Assert.Equal(0xC00000FFu, label.Style!.Color.Rgba);
        Assert.Equal(3, Restyled(() => SetState(card, ElementState.Hover, false)));
        Assert.NotEqual(0xC00000FFu, label.Style!.Color.Rgba);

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

    [Fact]
    public void ASubjectOnlyChangeRestylesOneElementAndAnUntestedAttributeNone()
    {
        (Document document, StyleEngine engine, _) = Load(Synthetic, "synthetic.html", 800, 600);
        Element wide = Tree.ById(document, "wide"), card = Tree.ById(document, "card"), box = Tree.ById(document, "box");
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

        // .card.on .label: the card's subtree (5 elements); .tip.on + .note and ~ .later: the later siblings that can
        // match .note or .later (Tech-Debt S56), the two .later alone, not the .note, which is not the next.
        Assert.Equal(5 + 2, Restyled(() => card.SetAttribute(KnownAtoms.Class, "card on")));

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

    /// <summary>
    /// Sibling combinators by state (Performance-Plan.md P20): a state in a <c>~</c> or <c>+</c> left compound, reaching
    /// the subject's siblings, an ancestor's siblings, through <c>:is()</c> and <c>:where()</c> of one compound or of
    /// several (matched at the subject, at an ancestor and at a sibling), past another sibling compound, with a state on
    /// the subject too, inside an nth's S, and states the engine keeps no list of (<c>:checked</c>, <c>:target</c>), on a
    /// list long enough that its later items look their candidates up.
    /// </summary>
    private static string SiblingStatePage()
    {
        string[] kinds = ["a", "b", "x", "a b", "z", "w", "b", "y", "p", "q", "f", "r", "b", "a", "x", "w", "b"];
        var items = new System.Text.StringBuilder();
        for (int i = 0; i < 45; i++)
        {
            string kind = kinds[i % kinds.Length];
            items.Append(kind switch
            {
                "b" or "a b" => $"<div class=\"{kind}\"><span class=\"c\">{i}</span></div>",
                "y" => $"<div class=\"y\"><span class=\"inner\">{i}</span></div>",
                "f" => $"<div class=\"f\"><span class=\"g\">{i}</span></div>",
                "w" => $"<div class=\"w\"><span><span class=\"d\">{i}</span></span></div>",
                "z" => $"<div class=\"z\"><p class=\"c\">{i}</p></div>",
                _ => $"<div class=\"{kind}\">{i}</div>",
            });
        }
        return $$"""
            <!DOCTYPE html>
            <html><head><style>
            .a:hover ~ .b { color: #aa0000; }
            .a:hover + .b { margin-left: 2px; }
            .a:focus ~ .b { padding-left: 3px; }
            .a:focus-visible ~ .q { padding-top: 2px; }
            .a:active ~ .x ~ .b { letter-spacing: 1px; }
            :is(.a:hover, .y:focus-within) ~ .b { border-left: 1px solid; }
            :where(:hover) ~ .z { width: 33px; }
            .a:hover ~ .b .c { text-decoration: underline; }
            .a:hover ~ .w .d { margin-top: 3px; }
            :is(.a:focus ~ .w) .d { padding-right: 1px; }
            .a:hover ~ .b::after { content: "h"; }
            .a:hover ~ :is(.b, .z) > .c { font-style: italic; }
            .p:hover ~ .q:hover { font-weight: bold; }
            .a:checked ~ .b { opacity: 0.5; }
            .x:target ~ .b { padding-bottom: 2px; }
            .a:not(:hover) ~ .z { height: 7px; }
            .r:is(.a:hover ~ *) { margin-right: 4px; }
            :is(.a:hover ~ .b) .c { margin-top: 1px; }
            :is(.a:hover + .x) ~ .b { margin-bottom: 1px; }
            .b:nth-child(odd of .a:hover) { background-color: #eeeeee; }
            .a:hover ~ .f { --k: 3px; }
            .g { width: var(--k, 1px); }
            </style></head>
            <body>
            <div id="list">{{items}}</div>
            <div id="other"><div class="a">o</div><div class="b"><span class="c">o</span></div><div class="z">o</div></div>
            </body></html>
            """;
    }

    /// <summary>The full restyle with the candidates looked up by state equals the one walking every earlier sibling.</summary>
    private static void AssertSameAsTheWalk(Document document, StyleEngine engine, string change)
    {
        engine.RestyleAll(document);
        engine.Style(document);
        var byState = Snapshot(document);
        engine.UseSiblingsByState = false;
        engine.RestyleAll(document);
        engine.Style(document);
        var walked = Snapshot(document);
        engine.UseSiblingsByState = true;
        engine.RestyleAll(document);
        engine.Style(document);
        for (int i = 0; i < walked.Count; i++)
        {
            Assert.True(StyleComparison.Same(byState[i].Style, walked[i].Style), $"{change}: {byState[i].Path}: {StyleComparison.Differences(byState[i].Style, walked[i].Style)} (by state, walked)");
            Assert.True(byState[i].Custom.Equivalent(walked[i].Custom), $"{change}: {byState[i].Path}: custom properties (by state, walked)");
            Assert.True(StyleComparison.Same(byState[i].After, walked[i].After), $"{change}: {byState[i].Path}::after: {StyleComparison.Differences(byState[i].After, walked[i].After)} (by state, walked)");
        }
    }

    /// <summary>
    /// States moved as interaction moves them (the hover and active chains, the focus with its focus-within chain) over
    /// every element in turn, each with the others held elsewhere; a hovered element removed and put back. After each,
    /// the incremental restyle equals a full one, and a full one by state equals one walking the siblings.
    /// </summary>
    [Fact]
    public void StatesThroughSiblingCombinatorsRestyleWhatAFullRestyleWouldAndMatchAsTheWalkDoes()
    {
        (Document document, StyleEngine engine, _) = Load(SiblingStatePage(), "siblings.html", 800, 600);
        var elements = Tree.Elements(document.DocumentElement!, "html:0").ToList();
        Element hovered = null, active = null, focused = null;
        Element list = Tree.ById(document, "list");
        foreach ((string path, Element element) in elements)
        {
            hovered = Chain(hovered, element, ElementState.Hover);
            Check($"{path} hovered");
        }
        foreach ((string path, Element element) in elements)
        {
            focused = Focus(focused, element);
            Check($"{path} focused");
        }
        hovered = Chain(hovered, Children(list).ElementAt(12), ElementState.Hover);
        foreach ((string path, Element element) in elements.Where((_, i) => i % 3 == 0))
        {
            active = Chain(active, element, ElementState.Active);
            Check($"{path} active, the 13th item hovered");
        }
        foreach (int i in new[] { 0, 3, 12, 30 })
        {
            Element item = Children(list).ElementAt(i);
            if (item.SetState(ElementState.Checked, true))
                engine.StateChanged(item, ElementState.Checked);
            Check($"item {i} checked");
        }

        // Removed while hovered, an element keeps its state and stays listed; put back later, it is found again.
        Element removed = Children(list).ElementAt(12);
        Assert.True((removed.State & ElementState.Hover) != 0);
        list.RemoveChild(removed);
        Check("the hovered 13th item removed");
        list.InsertBefore(removed, Children(list).ElementAt(30));
        Check("the hovered item put back after the 30th");
        hovered = Chain(hovered, Children(list).ElementAt(1), ElementState.Hover);
        Check("the second item hovered");

        void Check(string change)
        {
            AssertEqualsFullRestyle(document, engine, change);
            AssertSameAsTheWalk(document, engine, change);
        }

        Element Chain(Element current, Element next, ElementState state)
        {
            var before = Ancestry(current);
            var after = Ancestry(next);
            foreach (Element e in before.Except(after))
            {
                if (e.SetState(state, false))
                    engine.StateChanged(e, state);
            }
            foreach (Element e in after)
            {
                if (e.SetState(state, true))
                    engine.StateChanged(e, state);
            }
            return next;
        }

        Element Focus(Element current, Element next)
        {
            if (current != null && current.SetState(ElementState.Focus | ElementState.FocusVisible, false))
                engine.StateChanged(current, ElementState.Focus | ElementState.FocusVisible);
            Chain(current, next, ElementState.FocusWithin);
            if (next.SetState(ElementState.Focus | ElementState.FocusVisible, true))
                engine.StateChanged(next, ElementState.Focus | ElementState.FocusVisible);
            return next;
        }

        static List<Element> Ancestry(Element element)
        {
            var chain = new List<Element>();
            for (; element != null; element = element.Parent as Element)
                chain.Add(element);
            return chain;
        }
    }

    /// <summary>
    /// UiDemo's hover zones in small (Performance-Plan.md P20): a rule per column and per row reaching the field through
    /// <c>~</c>. A zone change restyles the field and what takes its custom properties, and the zone after a <c>+</c>,
    /// not every later zone; with sibling combinators by state off, every later zone and its subtree.
    /// </summary>
    [Fact]
    public void AZoneChangeRestylesOnlyTheSiblingsItsRulesCanMatch()
    {
        var page = new System.Text.StringBuilder("<!DOCTYPE html><html><head><style>.g { width: var(--x, 1px); } .zone:hover + .zone { color: #aa0000; }\n");
        for (int c = 0; c < 20; c++)
            page.Append($".c{c}:hover ~ .field {{ --x: {c}px; }}\n");
        for (int r = 0; r < 10; r++)
            page.Append($".r{r}:hover ~ .field {{ --y: {r}px; }}\n");
        page.Append("</style></head><body><div id=\"area\">");
        for (int r = 0; r < 10; r++)
        {
            for (int c = 0; c < 20; c++)
                page.Append($"<div class=\"zone c{c} r{r}\"><span></span></div>");
        }
        page.Append("<div class=\"field\"><div class=\"g\"></div><div class=\"g\"></div></div></div></body></html>");
        foreach (bool byState in new[] { true, false })
        {
            (Document document, StyleEngine engine, _) = Load(page.ToString(), "zones.html", 800, 600);
            engine.UseSiblingsByState = byState;
            engine.Style(document);
            Element area = Tree.ById(document, "area"), field = Children(area).Last();
            Element zone = Children(area).ElementAt(23), next = Children(area).ElementAt(24);
            if (zone.SetState(ElementState.Hover, true))
                engine.StateChanged(zone, ElementState.Hover);
            int restyled = AssertEqualsFullRestyle(document, engine, "zone 23 hovered");
            Assert.Equal(3, field.FirstElementChild!.Style!.Width.Number);
            if (byState)
                Assert.Equal(2 + 1 + 2, restyled);                                 // the next zone and its child (color inherits), the field and its two children
            else
                Assert.True(restyled > 2 * (200 - 24), $"{restyled} restyled walking");
        }
    }

    /// <summary>Rules a pass's sibling scans serve (Tech-Debt S56), one at a time: <c>~</c> in each place, <c>of S</c> from both ends, and both nested.</summary>
    public static readonly TheoryData<string> ScannedRules =
    [
        ".a ~ .b { color: #aa0000; }",
        ".a ~ li span { margin-left: 2px; }",
        ".a ~ .x ~ .b { padding-left: 1px; }",
        ".a + .b { margin-right: 2px; }",
        ".a + .x ~ .sel { padding-top: 1px; }",
        "li:is(.a ~ .sel) { font-weight: bold; }",
        "#k ~ .b { opacity: 0.5; }",
        "[data-k] ~ .sel { padding-bottom: 2px; }",
        "li:nth-child(odd of .sel) { background-color: #eeeeee; }",
        "li:nth-last-child(3n+1 of .sel, .a) { margin-top: 1px; }",
        ".b:nth-child(2 of .a ~ .sel) { color: #00aa00; }",
        "li:nth-last-child(odd of .a ~ .sel) { padding-right: 1px; }",
        "li:nth-last-child(odd of :not(.a ~ *)) { border-left: 1px solid; }",
        "li:nth-last-child(odd of .a) ~ .b { color: #0000aa; }",
        "li:nth-child(odd of .sel) ~ .b { margin-bottom: 1px; }",
        ".a ~ li:nth-child(even of .sel) { letter-spacing: 1px; }",
        ".a ~ .b::after { content: \"x\"; }",
        ".a ~ :not(.b) > span { text-decoration: underline; }",
    ];

    /// <summary>
    /// With each rule of <see cref="ScannedRules"/>, on a list of 60 items, some holding lists of their own: each tested
    /// class given to items near the start, past the siblings that walk and at the end, and taken back; an id and an
    /// attribute given and taken; items inserted and removed. After each, the incremental restyle equals a full one, and a
    /// full one with the scans equals one walking every sibling.
    /// </summary>
    [Theory]
    [MemberData(nameof(ScannedRules))]
    public void SiblingScansMatchAsTheWalkDoesAndChangesRestyleWhatAFullRestyleWould(string rule)
    {
        string[] kinds = ["", "sel", "a", "b", "x", "sel b", "", "a sel", "b", "x"];
        var items = new System.Text.StringBuilder();
        for (int i = 0; i < 60; i++)
        {
            string nested = "";
            if (i % 10 == 4)
            {
                for (int j = 0; j < 12; j++)
                    nested += $"<li class=\"{kinds[(i + j) % kinds.Length]}\"><span>{j}</span></li>";
                nested = $"<ul>{nested}</ul>";
            }
            items.Append($"<li class=\"{kinds[i % kinds.Length]}\"><span>{i}</span>{nested}</li>");
        }
        // A list whose first .a is past the start, asked after later items carried their answers past it.
        string late = string.Concat(Enumerable.Range(0, 30).Select(i => $"<li class=\"{(i == 20 ? "a sel b x" : i % 3 == 0 ? "sel" : "b")}\"><span>{i}</span></li>"));
        (Document document, StyleEngine engine, _) = Load($$"""
            <!DOCTYPE html>
            <html><head><style>
            li { color: #222222; }
            {{rule}}
            </style></head>
            <body><ul id="list">{{items}}</ul><ul><li class="a">1</li><li class="b">2</li></ul><ul>{{late}}</ul></body></html>
            """, "scanned.html", 800, 600);
        Element list = Tree.ById(document, "list");
        Check("loaded");
        foreach (string name in new[] { "a", "b", "sel", "x" })
        {
            foreach (int at in new[] { 0, 2, 3, 8, 9, 10, 25, 59 })
            {
                Element item = Children(list).ElementAt(at);
                Toggle(item, name);
                Check($"{name} toggled on item {at}");
                Toggle(item, name);
                Check($"and back");
            }
            Element inner = Children(Children(Children(list).ElementAt(14)).Last()).ElementAt(10);
            Toggle(inner, name);
            Check($"{name} toggled on a nested item");
            Toggle(inner, name);
            Check($"and back");
        }
        foreach (int at in new[] { 2, 12, 40 })
        {
            Element item = Children(list).ElementAt(at);
            item.SetAttribute(KnownAtoms.Id, "k");
            Check($"item {at} given the id");
            item.SetAttribute(document.Atoms.Intern("data-k"), "1");
            Check($"and the attribute");
            item.RemoveAttribute(KnownAtoms.Id);
            item.RemoveAttribute(document.Atoms.Intern("data-k"));
            Check($"both taken back");
        }
        foreach (string classes in new[] { "a", "sel", "b", "" })
        {
            foreach (int at in new[] { 0, 9, 30, 60 })
            {
                Element added = document.CreateElement(KnownAtoms.Li);
                if (classes.Length > 0)
                    added.SetAttribute(KnownAtoms.Class, classes);
                added.AppendChild(document.CreateElement(KnownAtoms.Span));
                list.InsertBefore(added, at < 60 ? Children(list).ElementAt(at) : null);
                Check($"{classes} inserted at {at}");
                list.RemoveChild(added);
                Check($"and removed");
            }
        }
        Element fifth = Children(list).ElementAt(5);
        Node next = fifth.NextSibling;
        list.RemoveChild(fifth);
        Check("item 5 removed");
        list.InsertBefore(fifth, next);
        Check("and put back");

        void Check(string change)
        {
            AssertEqualsFullRestyle(document, engine, change);
            var scanned = Snapshot(document);
            engine.UseSiblingScans = false;
            engine.RestyleAll(document);
            engine.Style(document);
            var walked = Snapshot(document);
            engine.UseSiblingScans = true;
            for (int i = 0; i < walked.Count; i++)
            {
                Assert.True(StyleComparison.Same(scanned[i].Style, walked[i].Style), $"{change}: {walked[i].Path}: {StyleComparison.Differences(scanned[i].Style, walked[i].Style)} (scanned, walked)");
                Assert.True(scanned[i].Custom.Equivalent(walked[i].Custom), $"{change}: {walked[i].Path}: custom properties (scanned, walked)");
                Assert.True(StyleComparison.Same(scanned[i].After, walked[i].After), $"{change}: {walked[i].Path}::after: {StyleComparison.Differences(scanned[i].After, walked[i].After)} (scanned, walked)");
            }
        }

        void Toggle(Element element, string name)
        {
            int atom = document.Atoms.Intern(name);
            string classes = string.Join(' ', element.HasClass(atom)
                ? element.Classes.Where(c => c != atom).Select(document.Atoms.Name)
                : element.Classes.Append(atom).Select(document.Atoms.Name));
            element.SetAttribute(KnownAtoms.Class, classes);
        }
    }

    /// <summary>
    /// Matching a long list against <c>~</c> and <c>of S</c> from both ends tries each item once a pass per selector
    /// (Tech-Debt S56): a full restyle, an append and a prepend of as many items again. Walking, each item tried every
    /// earlier (or later) one.
    /// </summary>
    [Fact]
    public void MatchingALongListTriesEachSiblingOnceAPassPerSelector()
    {
        const int Items = 2000;
        foreach (bool scans in new[] { true, false })
        {
            (Document document, StyleEngine engine, _) = Load("""
                <!DOCTYPE html>
                <html><head><style>
                .x ~ li { color: #aa0000; } li:nth-child(odd of .sel) { margin-left: 1px; } li:nth-last-child(2 of .sel) { margin-right: 1px; }
                </style></head>
                <body><ul id="list"></ul></body></html>
                """, "long.html", 800, 600);
            engine.UseSiblingScans = scans;
            Element list = Tree.ById(document, "list");
            for (int i = 0; i < Items; i++)
                list.AppendChild(Item(i));
            engine.Style(document);
            long tried = Tried(() => engine.RestyleAll(document));
            if (!scans)
            {
                Assert.True(tried > (long)Items * Items / 2, $"{tried} tried walking");
                continue;
            }
            Assert.True(tried <= 4L * Items + 200, $"{tried} tried by the full restyle");       // and the first counted from the end walks the list
            tried = Tried(() =>
            {
                for (int i = 0; i < Items; i++)
                    list.AppendChild(Item(i));
            });
            Assert.True(tried <= 4L * 2 * Items + 200, $"{tried} tried by the append");
            tried = Tried(() =>
            {
                Node first = list.FirstChild;
                for (int i = 0; i < Items; i++)
                    list.InsertBefore(Item(i), first);
            });
            Assert.True(tried <= 4L * 3 * Items + 200, $"{tried} tried by the prepend");

            long Tried(Action change)
            {
                long before = document.SiblingScans.Tried;
                change();
                engine.Style(document);
                return document.SiblingScans.Tried - before;
            }

            Element Item(int i)
            {
                Element li = document.CreateElement(KnownAtoms.Li);
                if (i % 7 == 3)
                    li.SetAttribute(KnownAtoms.Class, "sel");
                return li;
            }
        }
    }

    /// <summary>
    /// A class, id or attribute tested left of <c>~</c> or <c>+</c> restyles only the later siblings that can match the
    /// compound the run reaches (Tech-Debt S56): in 200 items, every 20th a <c>.b</c>, the 10 after the second item, alone
    /// or with their subtrees; with sibling targets off, every later item with its subtree.
    /// </summary>
    [Fact]
    public void AClassIdOrAttributeChangeRestylesOnlyTheSiblingsItsRulesCanMatch()
    {
        foreach (bool narrow in new[] { true, false })
        {
            var items = new System.Text.StringBuilder();
            for (int i = 0; i < 200; i++)
                items.Append(i % 20 == 5 ? "<li class=\"b\"><span>b</span></li>" : "<li><span>i</span></li>");
            (Document document, StyleEngine engine, _) = Load($$"""
                <!DOCTYPE html>
                <html><head><style>
                .a ~ .b { color: #aa0000; } #k ~ .b { margin-left: 1px; } [data-k] ~ .b span { margin-right: 1px; } .a + .b { padding-left: 1px; }
                </style></head>
                <body><ul id="list">{{items}}</ul></body></html>
                """, "targets.html", 800, 600);
            engine.UseSiblingsByState = narrow;
            engine.Style(document);
            Element second = Children(Tree.ById(document, "list")).ElementAt(1);
            int dataK = document.Atoms.Intern("data-k");
            int[] restyled =
            [
                Restyled(() => second.SetAttribute(KnownAtoms.Class, "a")),
                Restyled(() => second.RemoveAttribute(KnownAtoms.Class)),
                Restyled(() => second.SetAttribute(KnownAtoms.Id, "k")),
                Restyled(() => second.SetAttribute(dataK, "1")),
            ];
            if (narrow)
                Assert.Equal([10 * 2, 10 * 2, 10, 10 * 2], restyled);      // color inherits to the span, the margin not; [data-k] reaches the span
            else
                Assert.All(restyled, count => Assert.Equal(198 * 2, count));

            int Restyled(Action change)
            {
                change();
                return AssertEqualsFullRestyle(document, engine, "a change");
            }
        }
    }

    /// <summary>The rule index keeps its arrays by atom only, not the maps and lists they were made from (Memory-Plan.md ME10).</summary>
    [Fact]
    public void ARuleSetKeepsNoneOfItsBuildScratch()
    {
        var atoms = new AtomTable();
        CssStyleSheet sheet = CssStyleSheet.Parse("#i { color: red } .c + .d { color: red } p[data-x] { color: red } * { color: red }", "test.css", CssOrigin.Author, atoms, new Diagnostics());
        var rules = new RuleSet([sheet], 400, 300, default);
        Assert.Single(rules.Elements.ById(atoms.Intern("i")));
        Assert.Single(rules.Elements.ByClass(atoms.Intern("d")));
        Assert.Single(rules.Elements.ByTag(KnownAtoms.P));
        Assert.Single(rules.Elements.Universal);
        foreach (string scratch in new[] { "_ids", "_classes", "_tags", "_universal" })
            Assert.Null(Field(rules.Elements, scratch));
        foreach (string scratch in new[] { "_ids", "_classes", "_attributes" })
            Assert.Null(Field(rules.Invalidation, scratch));

        static object Field(object of, string name) => of.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(of);
    }

    private static IEnumerable<Element> Children(Element parent)
    {
        for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            yield return child;
    }
}
