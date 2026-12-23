using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;

namespace BlazorNative.Tests;

/// <summary>U1's selectors (Design.md §3.4): parsing, specificity, the ancestor atoms, and matching on a parsed document.</summary>
[Collection(TextPorts.Collection)]
public class SelectorTests
{
    private const string Page = """
        <html><body>
        <div id="panel" class="panel active">
          <h2 class="title">Display</h2>
          <div class="setting" data-state="off"><span class="name">Night light</span><span class="value">Off</span></div>
          <div class="setting" data-state="on" lang="en-GB"><span class="name">Refresh</span><span class="value">60 Hz</span></div>
          <p class="note"></p>
        </div>
        <section><div class="setting"><span class="value">outside</span></div></section>
        </body></html>
        """;

    private readonly AtomTable _atoms = new AtomTable();
    private readonly Document _document;

    public SelectorTests()
    {
        var diagnostics = new Diagnostics();
        _document = MarkupParser.Parse(Page, "page.html", _atoms, diagnostics)!;
    }

    private Selector[] Parse(string selectors, Diagnostics diagnostics = null)
    {
        CssSyntax syntax = CssSyntax.ParseStyleSheet(selectors + " {}", "test.css", new Diagnostics());
        CssRuleSyntax rule = syntax.Rules[0];
        return SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, _atoms, diagnostics ?? new Diagnostics());
    }

    /// <summary>What the selector matches, each element as its tag and its first class (or text), in document order.</summary>
    private string Matching(string selector)
    {
        Selector parsed = Assert.Single(Parse(selector));
        var found = new List<string>();
        void Walk(Element element)
        {
            if (parsed.Matches(element))
                found.Add(_atoms.Name(element.Tag) + (element.Classes.Length > 0 ? "." + _atoms.Name(element.Classes[0]) : "")
                          + (element.FirstChild is TextNode { Data: var text } && element.FirstElementChild == null ? $"({text})" : ""));
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                Walk(child);
        }
        Walk(_document.DocumentElement!);
        return string.Join(" ", found);
    }

    [Theory]
    [InlineData("span", "span.name(Night light) span.value(Off) span.name(Refresh) span.value(60 Hz) span.value(outside)")]
    [InlineData("#panel", "div.panel")]
    [InlineData(".panel.active > .setting .value", "span.value(Off) span.value(60 Hz)")]
    [InlineData("#panel .value", "span.value(Off) span.value(60 Hz)")]
    [InlineData("div > span:first-child", "span.name(Night light) span.name(Refresh) span.value(outside)")]
    [InlineData(".setting[data-state=\"off\"] .value", "span.value(Off)")]
    [InlineData("[data-state] > :last-child", "span.value(Off) span.value(60 Hz)")]
    [InlineData("[DATA-STATE=ON i]", "div.setting")]
    [InlineData("[lang|=en]", "div.setting")]
    [InlineData("[class~=active]", "div.panel")]
    [InlineData("[class^=pan][class$=ive][class*=\"l a\"]", "div.panel")]
    [InlineData("h2 + .setting", "div.setting")]
    [InlineData("h2 ~ div", "div.setting div.setting")]
    [InlineData(".setting + .setting .name", "span.name(Refresh)")]
    [InlineData("p:empty", "p.note")]
    [InlineData(":root", "html")]
    [InlineData("section :only-child", "div.setting span.value(outside)")]
    [InlineData("div:last-of-type", "div.panel div.setting div.setting")]
    [InlineData("body * .value", "span.value(Off) span.value(60 Hz) span.value(outside)")]   // backtracks past the first candidate ancestor
    [InlineData("DIV#panel", "div.panel")]
    [InlineData(".setting:not([data-state=off])", "div.setting div.setting")]
    [InlineData("div:not(.panel, section *)", "div.setting div.setting")]
    [InlineData(":is(h2, p).title", "h2.title(Display)")]
    [InlineData(":where(#panel) > h2", "h2.title(Display)")]
    [InlineData(":is(.panel > .setting) .name", "span.name(Night light) span.name(Refresh)")]
    [InlineData("span:nth-child(2)", "span.value(Off) span.value(60 Hz)")]
    [InlineData("#panel > :nth-child(odd)", "h2.title(Display) div.setting")]
    [InlineData("#panel > :nth-last-child(-n+2)", "div.setting p.note")]
    [InlineData("#panel > div:nth-of-type(2)", "div.setting")]
    [InlineData("#panel > :nth-last-of-type(1)", "h2.title(Display) div.setting p.note")]
    [InlineData("#panel > :nth-child(2 of .setting)", "div.setting")]
    public void SelectorsMatchWhatCssSays(string selector, string expected) => Assert.Equal(expected, Matching(selector));

    [Fact]
    public void SpecificityAncestorsAndSubjectKeys()
    {
        Selector[] list = Parse("#a .b > c, div, *, .x:first-child[y]");
        Assert.Equal(4, list.Length);
        Assert.Equal(1 << 20 | 1 << 10 | 1, list[0].Specificity);
        Assert.Equal(1, list[1].Specificity);
        Assert.Equal(0, list[2].Specificity);
        Assert.Equal(3 << 10, list[3].Specificity);
        Assert.Equal([_atoms.Find("b"), _atoms.Find("a")], list[0].AncestorAtoms);
        Assert.Equal(SimpleSelectorKind.Type, list[0].SubjectKey!.Value.Kind);
        Assert.Null(list[2].SubjectKey);
        Assert.Equal(SimpleSelectorKind.Class, list[3].SubjectKey!.Value.Kind);
        Assert.Empty(Parse("a + b ~ c")![0].AncestorAtoms);                 // siblings are not ancestors
    }

    [Fact]
    public void FunctionalPseudoClassesCountAsSelectorsFourSays()
    {
        Assert.Equal(1 << 10, Parse(":where(#a) .b")![0].Specificity);                 // :where counts nothing
        Assert.Equal(1 << 20, Parse(":is(#a, .b)")![0].Specificity);                   // :is its most specific argument
        Assert.Equal(2 << 10, Parse(":not(.a.b)")![0].Specificity);
        Assert.Equal(1 << 20 | 1 << 10, Parse(":nth-child(2 of #a)")![0].Specificity); // a pseudo-class and its "of"
        Assert.Equal(1 << 10, Parse(":nth-of-type(2n)")![0].Specificity);
        Assert.Equal(1 << 10 | 2, Parse("a.b::before")![0].Specificity);                 // a pseudo-element counts as a type
        Assert.Equal(PseudoElement.After, Parse("a:after")![0].PseudoElement);           // CSS 2's spelling
        Assert.Empty(Parse(":is(a::before)")![0].Simples[0].Arguments!);                   // :is forgives a pseudo-element by dropping it
        Assert.True(Parse("a:nth-child(2)")![0].IsStructural);
        Assert.True(Parse(":not(a + b)")![0].IsStructural);
        Assert.False(Parse("a > b:hover")![0].IsStructural);
    }

    [Theory]
    [InlineData("odd", "1 3 5 7 9")]
    [InlineData("even", "2 4 6 8 10")]
    [InlineData("3", "3")]
    [InlineData("+3", "3")]
    [InlineData("3n", "3 6 9")]
    [InlineData("3n+1", "1 4 7 10")]
    [InlineData("3n + 1", "1 4 7 10")]
    [InlineData("3n-1", "2 5 8")]
    [InlineData("n+8", "8 9 10")]
    [InlineData("-n+3", "1 2 3")]
    [InlineData("-2n+5", "1 3 5")]
    [InlineData("N", "1 2 3 4 5 6 7 8 9 10")]
    [InlineData("0n+0", "")]
    public void AnPlusBCountsFromOne(string expression, string expected)
    {
        var atoms = new AtomTable();
        Document list = MarkupParser.Parse("<html><body><ul>" + string.Concat(Enumerable.Range(1, 10).Select(i => $"<li>{i}</li>")) + "</ul></body></html>",
            "list.html", atoms, new Diagnostics())!;
        CssSyntax syntax = CssSyntax.ParseStyleSheet($"li:nth-child({expression}) {{}}", "test.css", new Diagnostics());
        Selector selector = Assert.Single(SelectorParser.Parse(syntax, syntax.Rules[0].PreludeStart, syntax.Rules[0].PreludeEnd, atoms, new Diagnostics()));
        Element ul = list.DocumentElement!.FirstElementChild!.FirstElementChild!;
        var matched = new List<string>();
        for (Element li = ul.FirstElementChild; li != null; li = li.NextElementSibling)
        {
            if (selector.Matches(li))
                matched.Add(li.TextContent);
        }
        Assert.Equal(expected, string.Join(" ", matched));
    }

    [Fact]
    public void IsAndWhereForgiveWhatTheyCannotRead()
    {
        var diagnostics = new Diagnostics();
        Selector selector = Assert.Single(Parse(":is(h2, a::before, :unknown).title", diagnostics));
        Assert.Equal("h2.title(Display)", Matching(":is(h2, a::before, :unknown).title"));
        Assert.Equal(1, diagnostics.Count);                                         // two arguments, one message (Memory-Plan ME3)
        Assert.Equal("test.css:1:9: warning: an argument of ':is()' is not a selector the engine reads; it is ignored (and 1 more times in this source)", diagnostics[0].ToString());
        Assert.Equal("", Matching(":where(::before)"));                            // nothing left: matches nothing
        Assert.True(selector.Specificity > 0);
    }

    [Theory]
    [InlineData("a:indeterminate", "test.css:1:3: warning: ':indeterminate' is not a pseudo-class the engine knows; the rule is dropped")]
    [InlineData("a::placeholder", "test.css:1:2: warning: '::placeholder' is not a pseudo-element the engine supports (::before, ::after); the rule is dropped")]
    [InlineData("a::before .b", "test.css:1:11: warning: nothing may follow a pseudo-element; the rule is dropped")]
    [InlineData("a:nth-child(foo)", "test.css:1:13: warning: ':nth-child()' needs An+B, odd or even; the rule is dropped")]
    [InlineData("a:nth-of-type(2 of b)", "test.css:1:15: warning: ':nth-of-type()' needs An+B, odd or even; the rule is dropped")]
    [InlineData("a:not()", "test.css:1:7: warning: a selector is missing; the rule is dropped")]
    [InlineData("a:not(::before)", "test.css:1:7: warning: a pseudo-element cannot be an argument; the rule is dropped")]
    [InlineData("a:nope(b)", "test.css:1:3: warning: ':nope()' is not a pseudo-class the engine knows; the rule is dropped")]
    [InlineData("a, , b", "test.css:1:4: warning: a selector is missing; the rule is dropped")]
    [InlineData("a $ b", "test.css:1:3: warning: a selector was expected here; the rule is dropped")]
    [InlineData("a >", "test.css:1:3: warning: a combinator with no selector after it; the rule is dropped")]
    [InlineData("#1x", "test.css:1:1: warning: '#1x' is not a valid id selector; the rule is dropped")]
    [InlineData("[a=]", "test.css:1:4: warning: an attribute selector's value must be a name or a string; the rule is dropped")]
    [InlineData("ns|a", "test.css:1:3: warning: namespaces in selectors are not supported; the rule is dropped")]
    [InlineData("a:unknown", "test.css:1:3: warning: ':unknown' is not a pseudo-class the engine knows; the rule is dropped")]
    public void AnInvalidSelectorDropsItsRuleAndSaysWhere(string selector, string message)
    {
        var diagnostics = new Diagnostics();
        Assert.Null(Parse(selector, diagnostics));
        Assert.Equal(message, Assert.Single(Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString())));
    }

    /// <summary>
    /// Sibling combinators by state (Performance-Plan.md P20): a <c>~</c> whose left compound needs a hover, active or
    /// focus state, looking its candidates up among the elements in one, matches every element as walking every earlier
    /// sibling does: with those elements few, or more than an element's earlier siblings (it walks), in another parent,
    /// removed from the document, and with states the document keeps no list of.
    /// </summary>
    [Fact]
    public void SiblingCombinatorsByStateMatchAsTheWalkDoes()
    {
        string[] kinds = ["a", "b", "x", "z", "a z", "b"];
        Document document = MarkupParser.Parse("<html><body><div id=\"l\">"
            + string.Concat(Enumerable.Range(0, 40).Select(i => $"<div class=\"{kinds[i % kinds.Length]}\"><span class=\"c\">{i}</span></div>"))
            + "</div><div id=\"m\"><div class=\"a\"></div><div class=\"b\"></div></div></body></html>", "siblings.html", _atoms, new Diagnostics())!;
        Selector[] selectors = Parse(".a:hover ~ .b, .a:hover + .b, .a:focus ~ .b, .a:focus-visible ~ *, :is(.a:hover) ~ .b, :where(:hover, :focus-within) ~ .b, "
            + ".a:hover ~ .b .c, .a:active ~ .x ~ .b, .a:hover ~ .b:hover, :hover ~ *, .a:hover:not(.z) ~ .b, :not(:hover) ~ .b, :is(.a:hover, .x) ~ .b, "
            + ".a:checked ~ .b, :is(.a:hover ~ .x) ~ .b");
        Element l = document.GetElementById("l")!, m = document.GetElementById("m")!;
        List<Element> items = Children(l), elements = All(document.DocumentElement!);

        Compare("no state");
        Set(ElementState.Hover, Chain(items[0]));
        Compare("the first item hovered");
        Set(ElementState.Hover, Chain(items[24]));
        Set(ElementState.Focus | ElementState.FocusVisible, [items[30]]);
        Set(ElementState.FocusWithin, Chain(items[30]));
        Compare("the 25th hovered, the 31st focused");
        Set(ElementState.Active, Chain(items[18]));
        Compare("the 19th active");
        Set(ElementState.Hover, items.Where(e => e.HasClass(_atoms.Find("a"))).ToList());
        Compare("every .a hovered");
        Set(ElementState.Hover, Chain(Children(m)[^1]));
        Compare("in another parent");
        Set(ElementState.Hover, Chain(items[12]));
        l.RemoveChild(items[12]);
        Compare("the hovered 13th removed");
        l.AppendChild(items[12]);
        Compare("and put back last");
        Set(ElementState.Checked, [items[6], items[30]]);
        Compare("two checked");

        void Compare(string state)
        {
            foreach (Selector selector in selectors)
            {
                foreach (Element element in elements)
                {
                    document.SiblingsByState = false;
                    bool walked = selector.Matches(element);
                    document.SiblingsByState = true;
                    Assert.True(walked == selector.Matches(element), $"{state}: {selector.Simples[0]} on {element.TextContent}: walked {walked}");
                }
            }
        }

        void Set(ElementState state, List<Element> on)
        {
            foreach (Element element in elements)
                element.SetState(state, on.Contains(element));
        }

        static List<Element> Chain(Element element)
        {
            var chain = new List<Element>();
            for (; element != null; element = element.Parent as Element)
                chain.Add(element);
            return chain;
        }

        static List<Element> Children(Element parent)
        {
            var children = new List<Element>();
            for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
                children.Add(child);
            return children;
        }

        static List<Element> All(Element root)
        {
            var all = new List<Element> { root };
            for (int i = 0; i < all.Count; i++)
                all.AddRange(Children(all[i]));
            return all;
        }
    }

    /// <summary>
    /// The document lists the elements in a hover, active or focus state. Removed, an element keeps its state and stays
    /// listed, until the list reaches its bound: then those not connected are dropped and lose those states, and one put
    /// back in the document before that keeps its own.
    /// </summary>
    [Fact]
    public void ElementsRemovedInAStateAreForgottenPastABound()
    {
        Element body = _document.DocumentElement!.FirstElementChild!;
        var made = Enumerable.Range(0, 40).Select(_ => _document.CreateElement(KnownAtoms.Div)).ToList();
        foreach (Element element in made)
        {
            body.AppendChild(element);
            element.SetState(ElementState.Hover | ElementState.Focus, true);
            element.SetState(ElementState.Checked, true);
        }
        Assert.Equal(40, _document.InTransientState.Count);
        made[0].SetState(ElementState.Focus, false);
        Assert.Equal(40, _document.InTransientState.Count);                 // still hovered
        made[0].SetState(ElementState.Hover, false);
        Assert.Equal(39, _document.InTransientState.Count);
        foreach (Element element in made.Skip(1))
            body.RemoveChild(element);
        body.AppendChild(made[1]);
        Assert.Equal(39, _document.InTransientState.Count);

        var more = Enumerable.Range(0, 30).Select(_ => _document.CreateElement(KnownAtoms.Div)).ToList();
        foreach (Element element in more)
        {
            body.AppendChild(element);
            element.SetState(ElementState.Hover, true);
        }
        Assert.Equal(1 + 30, _document.InTransientState.Count);              // the one put back and the new; the other 38 dropped at 64
        Assert.Equal(ElementState.Hover | ElementState.Focus | ElementState.Checked, made[1].State);
        Assert.All(made.Skip(2), element => Assert.Equal(ElementState.Checked, element.State));
    }

    /// <summary>
    /// A change inside an element restyles the ancestors a <c>:has()</c> rule may now match, and a change after it its
    /// earlier siblings (Web-Pages-Plan.md WE17): a class added deep inside, an element removed, a sibling inserted.
    /// </summary>
    [Fact]
    public void HasFollowsChangesInsideAndAfterTheElement()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>
            .card { width: 10px; } .card:has(.on) { width: 20px; } .card:has(+ .next) { height: 30px; }
            </style></head>
            <body><div class="card" id="c"><p><span id="s">x</span></p></div><div id="after"></div></body></html>
            """);
        view.Update(800, 600);
        Element card = document.GetElementById("c")!, span = document.GetElementById("s")!;
        Assert.Equal(10f, card.Style!.Width.Number);
        span.SetAttribute("class", "on");
        view.Update(800, 600);
        Assert.Equal(20f, card.Style!.Width.Number);
        span.Parent!.RemoveChild(span);
        view.Update(800, 600);
        Assert.Equal(10f, card.Style!.Width.Number);
        document.GetElementById("after")!.SetAttribute("class", "next");
        view.Update(800, 600);
        Assert.Equal(30f, card.Style!.Height.Number);
    }
}
