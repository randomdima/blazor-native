using System.Text.Json;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>
/// The change paths (Interaction-Plan.md U3.0): after a mutation, <see cref="DocumentView"/> redoes only what it needs,
/// and its display list equals a full pass over the same mutated document.
/// </summary>
[Collection(TextPorts.Collection)]
public class IncrementalTests
{
    /// <remarks>
    /// Background images join the store as they are first painted (Hosting-Model-Plan HM4), and an inline svg's picture as
    /// its markup is first laid out (Web-Pages-Plan WE12), so their ids follow what each view met first: such an image is
    /// named by its size and kind instead.
    /// </remarks>
    private static string Dump(DocumentView view)
        => System.Text.RegularExpressions.Regex.Replace(DisplayListDump.Write(view.List, TextPorts.Vendored), @"((?:tiles|image) \S+ \S+) #(\d+)", m =>
        {
            Images.DecodedImage image = view.Layout.Images[int.Parse(m.Groups[2].Value)];
            return $"{m.Groups[1].Value} {(image.Vector != null ? "svg" : "png")} {image.Width}x{image.Height}";
        });

    /// <summary>
    /// The full-pass oracle: a view brought up to date incrementally paints what a fresh one does, and its box tree, which
    /// layout recycles from pass to pass (Performance-Plan.md P5), has a fresh tree's every field.
    /// </summary>
    private static void AssertSameAsFresh(DocumentView fresh, DocumentView view, string after = "")
    {
        AssertSameText(Dump(fresh), Dump(view), "display list" + after);
        AssertSameText(Boxes(fresh), Boxes(view), "box tree" + after);
    }

    /// <summary>The box tree, an image named as <see cref="Dump"/> names it.</summary>
    private static string Boxes(DocumentView view)
        => System.Text.RegularExpressions.Regex.Replace(BoxTreeDump.Write(view.Layout, view.Document), @"ImageId=(\d+)", m =>
        {
            Images.DecodedImage image = view.Layout.Images[int.Parse(m.Groups[1].Value)];
            return $"Image={(image.Vector != null ? "svg" : "png")}:{image.Width}x{image.Height}";
        });

    private static void AssertSameText(string expected, string actual, string what)
    {
        if (expected == actual)
            return;
        string[] e = expected.Split('\n'), a = actual.Split('\n');
        int line = 0;
        while (line < Math.Min(e.Length, a.Length) && e[line] == a[line])
            line++;
        Assert.Fail($"{what} differs at line {line + 1}:\nfresh:    {(line < e.Length ? e[line] : "(end)")}\nrecycled: {(line < a.Length ? a[line] : "(end)")}");
    }

    /// <summary>Every third element, by document order: a spread of boxes, texts and nesting depths.</summary>
    private static List<Element> Targets(Document document)
        => Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where((_, i) => i % 3 == 1).ToList();

    /// <summary>Adds <paramref name="declarations"/> after the element's own inline style, which stays in effect.</summary>
    private static void SetStyle(Element element, string declarations)
    {
        int style = element.Document.Atoms.Intern("style");
        string own = element.GetAttribute(style);
        element.SetAttribute(style, string.IsNullOrEmpty(own) ? declarations : own + "; " + declarations);
    }

    /// <summary>The mutation applied to one view incrementally and to a fresh one before its first pass; both lists must match.</summary>
    private static void AssertEqualsFullPass(string page, Action<Document> mutate, ViewChange expected)
    {
        (DocumentView incremental, float width, float height) = ReferencePages.View(page);
        mutate(incremental.Document);
        Assert.Equal(expected, incremental.Update(width, height));
        (DocumentView full, _, _) = ViewMutated(page, mutate);
        AssertSameAsFresh(full, incremental);
    }

    private static (DocumentView, float, float) ViewMutated(string page, Action<Document> mutate, bool memoise = true)
    {
        (Document document, Style.StyleEngine style, _, Diagnostics diagnostics) = ReferencePages.Style(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        // Images load before the mutation, as the changed view's did: their ids follow the page's order, not what is left of it.
        var images = new ImageStore();
        images.LoadAsync(document, Repository.ReferencePages(page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        mutate(document);
        var view = new DocumentView(document, style, new LayoutEngine(ReferencePages.Text(page, diagnostics), diagnostics) { Images = images, UseMemoisation = memoise });
        view.Update(viewport[0].GetSingle(), viewport[1].GetSingle());
        return (view, viewport[0].GetSingle(), viewport[1].GetSingle());
    }

    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void PaintOnlyChangesRepaintWithoutLayoutAndMatchAFullPass(string page)
        => AssertEqualsFullPass(page, document =>
        {
            foreach (Element element in Targets(document))
                SetStyle(element, "background-color: #12ab34; border-top-color: #fe0000; color: #0000c8; opacity: 0.5; border-top-left-radius: 3px");
        }, InlineSvg(page) ? ViewChange.LaidOut : ViewChange.Repainted);       // an inline svg's picture follows its colour through layout

    private static bool InlineSvg(string page) => File.ReadAllText(Repository.ReferencePages(page + ".html")).Contains("<svg", StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void LayoutChangesLayOutAgainAndMatchAFullPass(string page)
        => AssertEqualsFullPass(page, document =>
        {
            foreach (Element element in Targets(document))
                SetStyle(element, "padding-left: 3px; color: #0000c8");
        }, ViewChange.LaidOut);

    [Fact]
    public void AnInheritedColourReachesTextAndAnonymousBoxesWithoutLayout()
        => AssertEqualsFullPass("02-text", document => SetStyle(document.DocumentElement!, "color: #c80000"), ViewChange.Repainted);

    [Fact]
    public void ATextChangeLaysOutAgain()
        => AssertEqualsFullPass("02-text", document =>
        {
            TextNode text = Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element.FirstChild).OfType<TextNode>().First(t => t.Data.Trim().Length > 0);
            text.Data += " and more";
        }, ViewChange.LaidOut);

    /// <summary>
    /// Attributes the box tree reads itself, which no selector tests: generated content's attr(), a list's start, a
    /// text area's rows. A change restyles nothing and lays out again; it laid out nothing before Performance-Plan.md P3.
    /// The style attribute shown with attr() lays out again too, though its new value changes nothing that lays out
    /// (Tech-Debt S81).
    /// </summary>
    [Fact]
    public void AnAttributeLayoutReadsLaysOutAgain()
    {
        static string Markup(string label, string start, string rows, string colour) => $$"""
            <!DOCTYPE html><html><head><style>p::after { content: " " attr(data-label); } div::after { content: " " attr(style); }</style></head>
            <body><p id="p" data-label="{{label}}">x</p><ol id="ol" start="{{start}}"><li>a</li></ol><textarea id="t" rows="{{rows}}"></textarea>
            <div id="d" style="color: {{colour}}">y</div></body></html>
            """;
        (Document document, DocumentView view) = MarkupPage.Load(Markup("one", "1", "2", "red"));
        int styled = view.Style.ElementsStyled;
        Tree.ById(document, "p").SetAttribute(document.Atoms.Intern("data-label"), "two");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Tree.ById(document, "ol").SetAttribute(document.Atoms.Intern("start"), "5");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Tree.ById(document, "t").SetAttribute(document.Atoms.Intern("rows"), "4");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal(styled, view.Style.ElementsStyled);
        AssertSameAsFresh(MarkupPage.Load(Markup("two", "5", "4", "red")).Item2, view);
        Tree.ById(document, "d").SetAttribute(document.Atoms.Intern("style"), "color: blue");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        AssertSameAsFresh(MarkupPage.Load(Markup("two", "5", "4", "blue")).Item2, view, " after the style attribute");
    }

    /// <summary>
    /// What layout keeps from one pass to the next (Performance-Plan.md P4): markers' and generated content's text nodes,
    /// glyph arrays shared by runs and the items in them, flex scratch reused at each nesting level. After each change,
    /// one view laid out again equals a fresh one given every change so far.
    /// </summary>
    [Fact]
    public void ReusedTextGlyphsAndScratchMatchAFullPassAfterEachChange()
    {
        const string Markup = """
            <!DOCTYPE html><html><head><style>
            li::before { content: "#" attr(data-n) " "; } .roman { list-style-type: upper-roman; } .spaced { letter-spacing: 2px; }
            .row { display: flex; gap: 4px; } .col { display: flex; flex-direction: column; } .grow { flex-grow: 1; }
            </style></head><body>
            <ol id="ol" start="3"><li data-n="a">one <b>two</b>three</li><li value="10" data-n="b">four<span class="spaced">five</span></li><li data-n="c">six</li></ol>
            <div class="row" id="row"><div class="col"><div class="row"><span>alpha</span><span class="grow">beta</span></div><p>gamma delta</p></div><p id="last">one <b>two</b>three</p></div>
            </body></html>
            """;
        Action<Document>[] changes =
        [
            d => Tree.ById(d, "ol").SetAttribute(d.Atoms.Intern("start"), "7"),
            d => Tree.ById(d, "ol").FirstElementChild!.NextElementSibling!.SetAttribute(d.Atoms.Intern("value"), "2"),
            d => Tree.ById(d, "ol").FirstElementChild!.SetAttribute(d.Atoms.Intern("data-n"), "zz"),
            d =>
            {
                Element added = d.CreateElement(d.Atoms.Intern("li"));
                added.TextContent = "new";
                Tree.ById(d, "ol").InsertBefore(added, Tree.ById(d, "ol").FirstChild);
            },
            d => Tree.ById(d, "ol").SetAttribute(KnownAtoms.Class, "roman"),
            d => Tree.ById(d, "ol").RemoveChild(Tree.ById(d, "ol").FirstElementChild!.NextElementSibling!),
            d => ((TextNode)Tree.ById(d, "last").FirstChild!).Data = "one more ",
            d => SetStyle(Tree.ById(d, "row").FirstElementChild!, "display: none"),
            d => SetStyle(Tree.ById(d, "row").FirstElementChild!, "display: flex; font-size: 20px"),
        ];
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        for (int i = 0; i < changes.Length; i++)
        {
            changes[i](document);
            Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
            (_, DocumentView fresh) = MarkupPage.Load(Markup, before: v =>
            {
                for (int j = 0; j <= i; j++)
                    changes[j](v.Document);
            });
            AssertSameAsFresh(fresh, view, $" after change {i}");
        }
    }

    /// <summary>
    /// Recycled boxes (Performance-Plan.md P5) after changes of every kind that reshapes the tree or moves boxes between
    /// roles: text edits, inserts and removes, display toggled through none, block, flex and inline-block, list numbering
    /// and styles, generated content, images, form controls, positioned and sticky boxes, an ellipsis. After each change,
    /// the view equals a fresh one given every change so far; poisoned, the boxes it is built from were filled with garbage.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecycledBoxesMatchAFullPassAfterEachChange(bool poison)
    {
        const string Markup = """
            <!DOCTYPE html><html><head><style>
            li::before { content: "#" attr(data-n) " "; } .roman { list-style-type: upper-roman; } .row { display: flex; gap: 4px; }
            p::after { content: " (" attr(data-x) ")"; } .cut { width: 80px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .scroller { height: 60px; overflow: auto; } .sticky { position: sticky; top: 0; background: #eee; }
            .rel { position: relative; left: 3px; top: -2px; } .abs { position: absolute; left: 5px; top: 7px; width: 30px; height: 10px; }
            </style></head><body>
            <ol id="ol" start="3"><li data-n="a">one <b>two</b> three</li><li value="10" data-n="b">four</li><li data-n="c">six</li></ol>
            <ul id="ul"><li>disc</li><li>disc two</li></ul>
            <div class="row" id="row"><span id="s1">alpha</span><span>beta</span><p id="p" data-x="x">gamma</p></div>
            <div class="cut" id="cut">a long line of text that is cut with an ellipsis</div>
            <div class="scroller" id="scroller"><div class="sticky" id="sticky">header</div><p>one</p><p>two</p><p>three</p><p>four</p></div>
            <div class="rel" id="rel">relative <div class="abs" id="abs">abs</div></div>
            <p id="images" data-x="i"><img id="img" width="20" height="10"> after <img width="8" height="8" style="display: block"></p>
            <div id="form"><input id="text" value="hello"> <input type="checkbox"> <input type="hidden" value="h"> <select id="select"><option>one</option><option selected>two</option></select> <textarea id="area" rows="2">area text</textarea></div>
            <div id="toggle">toggled <span>inner</span><div>block</div></div>
            </body></html>
            """;
        static Element Id(Document d, string id) => Tree.ById(d, id);
        static Element Make(Document d, string tag, string text)
        {
            Element e = d.CreateElement(d.Atoms.Intern(tag));
            e.TextContent = text;
            return e;
        }
        Action<Document>[] changes =
        [
            d => ((TextNode)Id(d, "s1").FirstChild!).Data = "alpha, longer now",
            d => Id(d, "ol").InsertBefore(Make(d, "li", "new"), Id(d, "ol").FirstChild),
            d => Id(d, "ol").RemoveChild(Id(d, "ol").FirstElementChild!.NextElementSibling!),
            d => Id(d, "ol").SetAttribute(KnownAtoms.Class, "roman"),
            d => SetStyle(Id(d, "toggle"), "display: none"),
            d => SetStyle(Id(d, "toggle"), "display: block"),
            d => SetStyle(Id(d, "toggle"), "display: flex"),
            d => SetStyle(Id(d, "toggle"), "display: inline-block"),
            d => SetStyle(Id(d, "toggle"), "display: none"),
            d => SetStyle(Id(d, "toggle"), "display: inline-block"),
            d => Id(d, "p").SetAttribute(d.Atoms.Intern("data-x"), "a longer label"),
            d => SetStyle(Id(d, "cut"), "width: 400px"),
            d => SetStyle(Id(d, "cut"), "width: 50px"),
            d => SetStyle(Id(d, "img"), "display: none"),
            d => SetStyle(Id(d, "img"), "display: inline-block; width: 30px"),
            d => FormControl.Of(Id(d, "text")).Value = "a changed value",
            d => FormControl.Of(Id(d, "select")).Value = "one",
            d => FormControl.Of(Id(d, "area")).Value = "",
            d => Id(d, "form").InsertBefore(Make(d, "input", ""), Id(d, "form").FirstChild),
            d => SetStyle(Id(d, "sticky"), "top: 10px"),
            d => SetStyle(Id(d, "abs"), "left: 20px"),
            d => SetStyle(Id(d, "rel"), "display: none"),
            d => SetStyle(Id(d, "rel"), "display: flex"),
            d =>
            {
                for (int i = 0; i < 5; i++)
                    Id(d, "ul").AppendChild(Make(d, "li", "more " + i));
            },
            d => SetStyle(Id(d, "ul"), "list-style-type: decimal"),
            d =>
            {
                while (Id(d, "ol").FirstChild is Node child)
                    Id(d, "ol").RemoveChild(child);
            },
            d => Id(d, "row").RemoveChild(Id(d, "row").FirstChild!),
            d => Id(d, "row").InsertBefore(d.CreateText("loose text "), Id(d, "row").FirstChild),
            d => SetStyle(Id(d, "row"), "display: block"),
        ];
        (Document document, DocumentView view) = MarkupPage.Load(Markup, before: v => v.Layout.PoisonRecycledBoxes = poison);
        for (int i = 0; i < changes.Length; i++)
        {
            changes[i](document);
            Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
            (_, DocumentView fresh) = MarkupPage.Load(Markup, before: v =>
            {
                for (int j = 0; j <= i; j++)
                    changes[j](v.Document);
            });
            AssertSameAsFresh(fresh, view, $" after change {i}");
        }
    }

    /// <summary>
    /// Memoised layout against an unmemoised one (Performance-Plan.md P6) where repeats come from: flex rows and columns
    /// nested three deep, stretched and measured; a column item laid out at its fit-content width after its measured
    /// layout, holding an inline-block with percentage margins (what a measurement writing the box model into the box
    /// would leave stale); percentage heights, min-heights and relative offsets under a stretched, definite height; margins
    /// collapsing through and out of flex items' blocks; absolutely positioned boxes inside repeated items; an ellipsis,
    /// markers, an image and inline-blocks shrinking to fit. As given and after each change, the two trees are the same.
    /// </summary>
    [Fact]
    public void MemoisedLayoutMatchesAnUnmemoisedPassOnNestedFlex()
    {
        const string Markup = """
            <!DOCTYPE html><html><head><style>
            body { margin: 4px; } .row { display: flex; gap: 3px; } .col { display: flex; flex-direction: column; }
            .start { align-items: flex-start; } .tall { height: 120px; } .grow > * { flex-grow: 1; } .wrap { flex-wrap: wrap; }
            .pct { height: 50%; background: #ccc; } .minp { min-height: 20%; } .rel { position: relative; top: 10%; }
            .ib { display: inline-block; margin-left: 10%; margin-right: 5%; padding: 2%; }
            .abs { position: absolute; right: 2px; bottom: 3px; width: 12px; height: 6px; } .pos { position: relative; }
            .cut { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; min-width: 0; }
            .empty { margin: 6px 0 9px; } .m { margin: 7px 0; } .pad { width: 90px; padding-left: 10%; }
            img { width: 40%; }
            </style></head><body>
            <div class="row" id="outer">
              <div class="col" id="c1"><p class="m">first <b>bold</b> text</p><div class="empty"></div><div class="row grow"><span>a</span><span>bb</span></div></div>
              <div class="row tall" id="tall"><div class="pos" id="item"><div class="pct">half</div><div><p class="m">through</p><div><div class="empty"></div></div></div><div class="minp rel">min</div><div class="abs" id="abs"></div></div><div class="col"><div class="row"><div>deep</div><div class="col"><span>deeper</span><span>still</span></div></div></div></div>
              <div class="col start" id="start"><div id="fit">a long line of words that is wider than the column can hold <span class="ib">box <b>in</b> it</span> and more</div><div class="pad">padded</div></div>
            </div>
            <div class="col start"><div>a long line of words that is wider than the column can hold <span class="ib">box</span> and then some more</div></div>
            <div class="col tall grow" id="column"><div><div class="empty"></div><p class="m">collapsing</p></div><div class="cut" id="cut">a line long enough to be cut with an ellipsis here</div></div>
            <div class="row wrap" id="wrap"><ol><li>one</li><li>two</li></ol><img width="20" height="10"><span class="ib"><span class="row"><i>x</i><i>yy</i></span></span><div class="pos">p <span class="abs"></span></div></div>
            </body></html>
            """;
        static Element Id(Document d, string id) => Tree.ById(d, id);
        Action<Document>[] changes =
        [
            d => ((TextNode)Id(d, "fit").FirstChild!).Data = "short ",
            d => SetStyle(Id(d, "tall"), "height: 200px"),
            d => SetStyle(Id(d, "outer"), "flex-direction: column"),
            d => SetStyle(Id(d, "start"), "align-items: stretch"),
            d => SetStyle(Id(d, "item"), "display: flex"),
            d => SetStyle(Id(d, "column"), "align-items: center"),
            d => SetStyle(Id(d, "abs"), "display: none"),
            d => SetStyle(Id(d, "wrap"), "width: 120px"),
            d => SetStyle(Id(d, "c1"), "display: block"),
        ];
        for (int i = -1; i < changes.Length; i++)
        {
            int last = i;
            void Mutate(DocumentView v)
            {
                for (int j = 0; j <= last; j++)
                    changes[j](v.Document);
            }
            (_, DocumentView memoised) = MarkupPage.Load(Markup, before: Mutate);
            (_, DocumentView unmemoised) = MarkupPage.Load(Markup, before: v =>
            {
                v.Layout.UseMemoisation = false;
                Mutate(v);
            });
            AssertSameAsFresh(unmemoised, memoised, $" after change {i}");
        }
    }

    /// <summary>
    /// On every reference page, changes that reshape the tree, applied one after another to one view: every other target's
    /// display toggled through none, block, flex and inline-block, children removed and inserted, text edited. After each,
    /// the recycled tree equals a fresh full pass (Performance-Plan.md P5).
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void TreeReshapingChangesOnTheReferencePagesMatchAFullPass(string page)
    {
        Action<Document>[] changes = ReshapingChanges();
        (DocumentView view, float width, float height) = ReferencePages.View(page);
        for (int i = 0; i < changes.Length; i++)
        {
            changes[i](view.Document);
            view.Update(width, height);
            int last = i;
            (DocumentView fresh, _, _) = ViewMutated(page, d =>
            {
                for (int j = 0; j <= last; j++)
                    changes[j](d);
            });
            AssertSameAsFresh(fresh, view, $" after change {i}");
        }
    }

    /// <summary>
    /// Memoised layout (Performance-Plan.md P6: each box measured once a pass, a content layout repeated under the same
    /// constraints skipped) equals an unmemoised pass on every reference page, as given and after each reshaping change,
    /// whose <c>display: flex</c> and <c>inline-block</c> nest flex items, measured and stretched, in every kind of content.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencePages.Painted), MemberType = typeof(ReferencePages))]
    public void MemoisedLayoutMatchesAnUnmemoisedPassOnTheReferencePages(string page)
    {
        Action<Document>[] changes = ReshapingChanges();
        for (int i = -1; i < changes.Length; i++)
        {
            int last = i;
            void Mutate(Document d)
            {
                for (int j = 0; j <= last; j++)
                    changes[j](d);
            }
            (DocumentView memoised, _, _) = ViewMutated(page, Mutate);
            (DocumentView unmemoised, _, _) = ViewMutated(page, Mutate, memoise: false);
            AssertSameAsFresh(unmemoised, memoised, $" after change {i}");
        }
    }

    /// <summary>Every other target's display through none, block, flex and inline-block, children removed and inserted, text edited.</summary>
    private static Action<Document>[] ReshapingChanges()
    {
        static List<Element> InBody(Document d) => Targets(d).Where(e => e.Parent is Element && e.Tag != KnownAtoms.Html && e.Tag != KnownAtoms.Head && IsInBody(e)).ToList();
        static bool IsInBody(Element e)
        {
            for (Node n = e; n != null; n = n.Parent)
            {
                if (n is Element { Tag: var tag } && tag == KnownAtoms.Body)
                    return true;
            }
            return false;
        }
        static void Display(Document d, string value)
        {
            List<Element> targets = InBody(d);
            for (int i = 0; i < targets.Count; i += 2)
                SetStyle(targets[i], "display: " + value);
        }
        return
        [
            d => Display(d, "none"),
            d => Display(d, "block"),
            d => Display(d, "flex"),
            d => Display(d, "inline-block"),
            d =>
            {
                List<Element> targets = InBody(d);
                for (int i = 0; i < targets.Count; i += 5)
                {
                    Element last = null;
                    for (Element child = targets[i].FirstElementChild; child != null; child = child.NextElementSibling)
                        last = child;
                    if (last != null)
                        targets[i].RemoveChild(last);
                }
            },
            d =>
            {
                List<Element> targets = InBody(d);
                for (int i = 1; i < targets.Count; i += 4)
                {
                    if (FormControl.KindOf(targets[i]) != ControlKind.None || targets[i].Tag == KnownAtoms.Img)
                        continue;
                    Element added = d.CreateElement(d.Atoms.Intern("span"));
                    added.TextContent = "added ";
                    targets[i].InsertBefore(added, targets[i].FirstChild);
                }
            },
            d =>
            {
                foreach (Element target in InBody(d).Where((_, i) => i % 3 == 0))
                {
                    if (target.FirstChild is TextNode text && FormControl.KindOf(target) == ControlKind.None)
                        text.Data += " more words";
                }
            },
        ];
    }

    /// <summary>Each list of the selectors page, by its class.</summary>
    private static Element List(Document document, string name)
        => Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass(name));

    [Fact]
    public void InsertingAChildRestylesSiblingsThatStructuralSelectorsMatch()
        => AssertEqualsFullPass("12-selectors", document =>
        {
            foreach (string name in new[] { "stripes", "thirds", "tail", "of", "types" })
            {
                Element list = List(document, name);
                Element added = document.CreateElement(list.FirstElementChild!.Tag);
                added.TextContent = "0";
                list.InsertBefore(added, list.FirstChild);                 // every position after it moves by one
            }
        }, ViewChange.LaidOut);

    [Fact]
    public void RemovingAChildRestylesSiblingsThatStructuralSelectorsMatch()
        => AssertEqualsFullPass("12-selectors", document =>
        {
            foreach (string name in new[] { "stripes", "tail", "of", "not" })
                List(document, name).RemoveChild(List(document, name).FirstElementChild!);
        }, ViewChange.LaidOut);

    [Fact]
    public void NothingDirtyOrTheSameValuesAgainCostNothing()
    {
        (DocumentView view, float width, float height) = ReferencePages.View("04-panel");
        string before = Dump(view);
        Assert.Equal(ViewChange.None, view.Update(width, height));
        Element element = Targets(view.Document)[3];
        SetStyle(element, "");                                 // restyled, to the values it had
        Assert.Equal(ViewChange.None, view.Update(width, height));
        Assert.Equal(before, Dump(view));
    }

    [Fact]
    public void ANewViewportSizeLaysOutAgain()
    {
        (DocumentView view, float width, float height) = ReferencePages.View("03-flex");
        Assert.Equal(ViewChange.LaidOut, view.Update(width - 100, height));
        Assert.Equal(ViewChange.None, view.Update(width - 100, height));
    }

    /// <summary>
    /// A resize restyles only when an @media flips (MediaTests) or a viewport unit appears somewhere: in a sheet, in a
    /// custom property a var() may bring in, or in a style attribute (Performance-Plan.md P2).
    /// </summary>
    [Theory]
    [InlineData("", "", false)]
    [InlineData("#box { width: 50vw; }", "", true)]
    [InlineData(":root { --half: 50vh; } #box { height: var(--half); }", "", true)]
    [InlineData("@keyframes grow { to { width: 10vh } }", "", true)]
    [InlineData("", "width: 25vw", true)]
    public void AResizeRestylesOnlyWhatViewportUnitsOrMediaCanChange(string css, string attribute, bool restyles)
    {
        (Document document, DocumentView view) = MarkupPage.Load($"""
            <!DOCTYPE html>
            <html><head><style>#box {"{"} height: 10px; {"}"} {css}</style></head>
            <body><div id="box" style="{attribute}"><p>text</p></div></body></html>
            """);
        Element box = Tree.ById(document, "box");
        float width = box.Style!.Width.Number, height = box.Style.Height.Number;
        int styled = view.Style.ElementsStyled;
        Assert.Equal(ViewChange.LaidOut, view.Update(200, 600));
        Assert.Equal(restyles, view.Style.ElementsStyled > styled);
        if (css.Contains("50vw"))
            Assert.Equal((200f / 2, width), (box.Style!.Width.Number, 400f / 2));
        if (css.Contains("50vh"))
            Assert.Equal((600f / 2, height), (box.Style!.Height.Number, 300f / 2));
        if (attribute.Length > 0)
            Assert.Equal((200f / 4, width), (box.Style!.Width.Number, 400f / 4));
    }
}
