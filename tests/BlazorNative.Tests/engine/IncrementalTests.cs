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
    public static TheoryData<string> Pages => PaintTests.Pages;

    /// <summary>A reference page in a view, brought up to date once at the reference viewport.</summary>
    internal static (DocumentView View, float Width, float Height) View(string page)
    {
        (Document document, Style.StyleEngine style, _, Diagnostics diagnostics) = StyleTests.Style(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path("tests/reference/pages", page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var view = new DocumentView(document, style, new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images });
        (float width, float height) = (viewport[0].GetSingle(), viewport[1].GetSingle());
        Assert.Equal(ViewChange.LaidOut, view.Update(width, height));
        return (view, width, height);
    }

    private static string Dump(DocumentView view) => DisplayListDump.Write(view.List, TextPorts.Vendored);

    /// <summary>Every third element, by document order: a spread of boxes, texts and nesting depths.</summary>
    private static List<Element> Targets(Document document)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where((_, i) => i % 3 == 1).ToList();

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
        (DocumentView incremental, float width, float height) = View(page);
        mutate(incremental.Document);
        Assert.Equal(expected, incremental.Update(width, height));
        (DocumentView full, _, _) = ViewMutated(page, mutate);
        Assert.Equal(Dump(full), Dump(incremental));
    }

    private static (DocumentView, float, float) ViewMutated(string page, Action<Document> mutate)
    {
        (Document document, Style.StyleEngine style, _, Diagnostics diagnostics) = StyleTests.Style(page);
        mutate(document);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path("tests/reference/pages", page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var view = new DocumentView(document, style, new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images });
        view.Update(viewport[0].GetSingle(), viewport[1].GetSingle());
        return (view, viewport[0].GetSingle(), viewport[1].GetSingle());
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void PaintOnlyChangesRepaintWithoutLayoutAndMatchAFullPass(string page)
        => AssertEqualsFullPass(page, document =>
        {
            foreach (Element element in Targets(document))
                SetStyle(element, "background-color: #12ab34; border-top-color: #fe0000; color: #0000c8; opacity: 0.5; border-top-left-radius: 3px");
        }, ViewChange.Repainted);

    [Theory]
    [MemberData(nameof(Pages))]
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
            TextNode text = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element.FirstChild).OfType<TextNode>().First(t => t.Data.Trim().Length > 0);
            text.Data += " and more";
        }, ViewChange.LaidOut);

    /// <summary>
    /// Attributes the box tree reads itself, which no selector tests: generated content's attr(), a list's start, a
    /// text area's rows. A change restyles nothing and lays out again; it laid out nothing before Performance-Plan.md P3.
    /// </summary>
    [Fact]
    public void AnAttributeLayoutReadsLaysOutAgain()
    {
        static string Markup(string label, string start, string rows) => $$"""
            <!DOCTYPE html><html><head><style>p::after { content: " " attr(data-label); }</style></head>
            <body><p id="p" data-label="{{label}}">x</p><ol id="ol" start="{{start}}"><li>a</li></ol><textarea id="t" rows="{{rows}}"></textarea></body></html>
            """;
        (Document document, DocumentView view) = HitTestTests.Page(Markup("one", "1", "2"));
        int styled = view.Style.ElementsStyled;
        HitTestTests.ById(document, "p").SetAttribute(document.Atoms.Intern("data-label"), "two");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        HitTestTests.ById(document, "ol").SetAttribute(document.Atoms.Intern("start"), "5");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        HitTestTests.ById(document, "t").SetAttribute(document.Atoms.Intern("rows"), "4");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal(styled, view.Style.ElementsStyled);
        (_, DocumentView fresh) = HitTestTests.Page(Markup("two", "5", "4"));
        Assert.Equal(Dump(fresh), Dump(view));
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
            d => HitTestTests.ById(d, "ol").SetAttribute(d.Atoms.Intern("start"), "7"),
            d => HitTestTests.ById(d, "ol").FirstElementChild!.NextElementSibling!.SetAttribute(d.Atoms.Intern("value"), "2"),
            d => HitTestTests.ById(d, "ol").FirstElementChild!.SetAttribute(d.Atoms.Intern("data-n"), "zz"),
            d =>
            {
                Element added = d.CreateElement(d.Atoms.Intern("li"));
                added.TextContent = "new";
                HitTestTests.ById(d, "ol").InsertBefore(added, HitTestTests.ById(d, "ol").FirstChild);
            },
            d => HitTestTests.ById(d, "ol").SetAttribute(KnownAtoms.Class, "roman"),
            d => HitTestTests.ById(d, "ol").RemoveChild(HitTestTests.ById(d, "ol").FirstElementChild!.NextElementSibling!),
            d => ((TextNode)HitTestTests.ById(d, "last").FirstChild!).Data = "one more ",
            d => SetStyle(HitTestTests.ById(d, "row").FirstElementChild!, "display: none"),
            d => SetStyle(HitTestTests.ById(d, "row").FirstElementChild!, "display: flex; font-size: 20px"),
        ];
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        for (int i = 0; i < changes.Length; i++)
        {
            changes[i](document);
            Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
            (_, DocumentView fresh) = HitTestTests.Page(Markup, before: v =>
            {
                for (int j = 0; j <= i; j++)
                    changes[j](v.Document);
            });
            Assert.True(Dump(fresh) == Dump(view), $"after change {i}");
        }
    }

    /// <summary>Each list of the selectors page, by its class.</summary>
    private static Element List(Document document, string name)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass(name));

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
        (DocumentView view, float width, float height) = View("04-panel");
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
        (DocumentView view, float width, float height) = View("03-flex");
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
    [InlineData("@keyframes grow { to { width: 10vmax } }", "", true)]
    [InlineData("", "width: 25vw", true)]
    public void AResizeRestylesOnlyWhatViewportUnitsOrMediaCanChange(string css, string attribute, bool restyles)
    {
        (Document document, DocumentView view) = HitTestTests.Page($"""
            <!DOCTYPE html>
            <html><head><style>#box {"{"} height: 10px; {"}"} {css}</style></head>
            <body><div id="box" style="{attribute}"><p>text</p></div></body></html>
            """);
        Element box = HitTestTests.ById(document, "box");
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
