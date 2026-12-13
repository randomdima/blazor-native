using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Html;
using BlazorNative.Layout;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// Shadow trees (Web-Pages-Plan.md WE7): a host renders its shadow root's children, its own where slots assign them; the
/// shadow tree's sheets style it alone, with <c>:host</c>, <c>::slotted()</c> and <c>::part()</c> crossing the boundary,
/// each losing to the outer tree's rules as the cascade's contexts order them; a removed frame's document is forgotten.
/// </summary>
[Collection(TextPorts.Collection)]
public class ShadowTreeTests
{
    private const string Page = """
        <!DOCTYPE html><html><head></head><body>
        <div id="host"><p id="light" slot="top">light</p><p id="unassigned" slot="nowhere">hidden</p><span id="plain">plain</span></div>
        <p id="outside" class="x">outside</p>
        </body></html>
        """;

    private const string Outer = """
        body { margin: 0; } p { margin: 0; height: 10px; }
        .x { height: 20px; }
        #host { width: 100px; }
        div::part(label) { height: 7px; }
        """;

    private const string Inner = """
        :host { width: 300px; height: 90px; display: block; }
        p { height: 40px; margin: 0; }
        .x { height: 30px; }
        ::slotted(p) { height: 50px; }
        ::slotted(span) { display: block; height: 12px; }
        """;

    private static (Document Document, DocumentView View, ShadowRoot Root) Load()
    {
        Document document = HtmlParser.Parse(Page);
        Element host = document.GetElementById("host")!;
        ShadowRoot root = host.AttachShadow(ShadowRootMode.Open);
        var diagnostics = new Diagnostics();
        Element Make(string tag, string id, string attribute = null, string value = null)
        {
            Element e = document.CreateElement(document.Atoms.Intern(tag));
            e.SetAttribute("id", id);
            if (attribute != null)
                e.SetAttribute(attribute, value);
            return e;
        }
        Element top = Make("slot", "top-slot", "name", "top");
        Element inner = Make("p", "inner", "class", "x");
        Element label = Make("p", "label", "part", "label");
        Element rest = Make("slot", "rest-slot");
        root.InsertBefore(top, null);
        root.InsertBefore(inner, null);
        root.InsertBefore(label, null);
        root.InsertBefore(rest, null);
        root.StyleSheets = [CssStyleSheet.Parse(Inner, "shadow", CssOrigin.Author, document.Atoms, diagnostics)];
        var sheets = new List<CssStyleSheet>
        {
            UserAgentStyleSheet.Parse(document.Atoms, diagnostics),
            CssStyleSheet.Parse(Outer, "page", CssOrigin.Author, document.Atoms, diagnostics),
        };
        var view = new DocumentView(document, new StyleEngine(document.Atoms, sheets, 800, 600, diagnostics), new LayoutEngine(TextPorts.Vendored, diagnostics));
        view.Update(800, 600);
        return (document, view, root);
    }

    private static LayoutRect Box(DocumentView view, Document document, string id, ShadowRoot root = null)
        => view.Layout.BoxOf(root == null ? document.GetElementById(id)! : Find(root, id));

    private static Element Find(ShadowRoot root, string id)
    {
        for (Node n = root.FirstChild; n != null; n = n.NextSibling)
        {
            if (n is Element e && e.GetAttribute(e.Document.Atoms.Intern("id")) == id)
                return e;
        }
        throw new InvalidOperationException(id);
    }

    [Fact]
    public void AHostRendersItsShadowTreeWithItsChildrenWhereSlotsAssignThem()
    {
        (Document document, DocumentView view, ShadowRoot root) = Load();
        Assert.Equal(document.GetElementById("top-slot") ?? Find(root, "top-slot"), document.GetElementById("light")!.AssignedSlot);
        Assert.Null(document.GetElementById("unassigned")!.AssignedSlot);
        Assert.False(view.Layout.HasBox(document.GetElementById("unassigned")!));      // assigned nowhere: not rendered
        // Flat order: the slotted p (10), the inner p (30, the shadow's .x), the part (7, the page's ::part over the shadow's p), the default slot's span (12).
        Assert.Equal(0, Box(view, document, "light").Y / 64);
        Assert.Equal(10, Box(view, document, "inner", root).Y / 64);
        Assert.Equal(40, Box(view, document, "label", root).Y / 64);
        Assert.Equal(47, Box(view, document, "plain").Y / 64);
        Assert.Equal(12, Box(view, document, "plain").Height / 64);
    }

    [Fact]
    public void EachTreesRulesStyleItAloneAndTheOuterTreeWinsAtTheBoundary()
    {
        (Document document, DocumentView view, ShadowRoot root) = Load();
        Assert.Equal(20, Box(view, document, "outside").Height / 64);              // the page's .x; the shadow's .x stays inside
        Assert.Equal(30, Box(view, document, "inner", root).Height / 64);           // the shadow's .x; the page's does not reach in
        Assert.Equal(7, Box(view, document, "label", root).Height / 64);            // ::part from outside beats the shadow's p
        Assert.Equal(100, Box(view, document, "host").Width / 64);                  // the page's #host beats :host
        Assert.Equal(90, Box(view, document, "host").Height / 64);                  // :host where the page sets nothing
        Assert.Equal(10, Box(view, document, "light").Height / 64);                 // the light tree's p beats ::slotted(p)
        Assert.Equal(12, Box(view, document, "plain").Height / 64);                 // ::slotted(span) where the light tree sets nothing
    }

    [Fact]
    public void ChangesInEitherTreeRestyleAndLayOutAgain()
    {
        (Document document, DocumentView view, ShadowRoot root) = Load();
        Element light = document.GetElementById("light")!;
        light.SetAttribute("slot", "nowhere");
        view.Update(800, 600);
        Assert.False(view.Layout.HasBox(light));
        Find(root, "inner").SetAttribute("class", "");
        view.Update(800, 600);
        Assert.Equal(40, Box(view, document, "inner", root).Height / 64);
        light.SetAttribute("slot", "top");
        view.Update(800, 600);
        Assert.True(view.Layout.HasBox(light));
    }

    [Fact]
    public void ARemovedFramesDocumentIsForgotten()
    {
        var resources = new MemoryResources(new Dictionary<string, string> { ["nested.html"] = "<!DOCTYPE html><html><head></head><body><p>nested</p></body></html>" });
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>iframe { display: block; border: 0; }</style></head>
            <body><iframe id="f" src="nested.html"></iframe></body></html>
            """, v => v.Frames.Resolver = DocumentLoader.Resolver("host.html", TextPorts.Vendored, resources, new Diagnostics()));
        view.Update(400, 300);
        Assert.Equal(1, view.Frames.Count);
        Element frame = document.GetElementById("f")!;
        frame.Parent!.RemoveChild(frame);
        view.Update(400, 300);
        Assert.Equal(0, view.Frames.Count);
    }
    /// <summary>WE8: <c>:defined</c> matches every element but a custom one until the host application says it is defined.</summary>
    [Fact]
    public void DefinedMatchesCustomElementsOnceTheHostSaysSo()
    {
        Document document = HtmlParser.Parse("<body><x-card id=card>card</x-card><p id=p>p</p></body>");
        var diagnostics = new Diagnostics();
        var sheets = new List<CssStyleSheet>
        {
            UserAgentStyleSheet.Parse(document.Atoms, diagnostics),
            CssStyleSheet.Parse(":not(:defined) { display: none; } p:defined { height: 10px; }", "page", CssOrigin.Author, document.Atoms, diagnostics),
        };
        var view = new DocumentView(document, new StyleEngine(document.Atoms, sheets, 800, 600, diagnostics), new LayoutEngine(TextPorts.Vendored, diagnostics));
        view.Update(800, 600);
        Element card = document.GetElementById("card")!;
        Assert.False(card.IsDefined);
        Assert.False(view.Layout.HasBox(card));
        Assert.Equal(10, view.Layout.BoxOf(document.GetElementById("p")!).Height / 64);
        card.IsDefined = true;
        view.Update(800, 600);
        Assert.True(view.Layout.HasBox(card));
    }
}
