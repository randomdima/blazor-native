using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Html;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// What a browser's bindings call beyond apps' API (Web-Pages-Plan WE5, Browser-Requirements WR4, WR23–WR27, WR41):
/// node kinds, adoption, selector queries, serialization, inline style, computed values and a host's dispatch.
/// </summary>
[Collection(TextPorts.Collection)]
public class DomSurfaceTests
{
    [Fact]
    public void TheDoctypeIsTheDocumentsFirstChildAndCommentsKeepTheirPlaceAroundIt()
    {
        Document document = HtmlParser.Parse("<!-- before --><!DOCTYPE html><html><body>x</body></html>");
        Assert.IsType<Comment>(document.FirstChild);
        DocumentType doctype = Assert.IsType<DocumentType>(document.FirstChild!.NextSibling);
        Assert.Same(doctype, document.Doctype);
        Assert.Equal("html", doctype.Name);
        Assert.Null(doctype.PublicId);
        Assert.Same(document.DocumentElement, doctype.NextSibling);
        Assert.Equal("<!-- before --><!DOCTYPE html><html><head></head><body>x</body></html>", HtmlSerializer.SerializeChildren(document));
    }

    [Fact]
    public void AFragmentsChildrenAreInsertedInItsPlaceAndItIsLeftEmpty()
    {
        Document document = HtmlParser.Parse("<p id=p><b>end</b></p>");
        Element p = document.GetElementById("p")!;
        DocumentFragment fragment = document.CreateDocumentFragment();
        fragment.AppendChild(document.CreateText("a"));
        fragment.AppendChild(document.CreateElement("i"));
        p.InsertBefore(fragment, p.FirstChild);
        Assert.Null(fragment.FirstChild);
        Assert.Equal("a<i></i><b>end</b>", HtmlSerializer.SerializeChildren(p));
    }

    [Fact]
    public void ANodeOfAnotherDocumentIsAdoptedWithItsNamesInternedAgain()
    {
        Document from = HtmlParser.Parse("<div id=x class='a b' data-k=v><span>t</span></div>");
        Document to = HtmlParser.Parse("<body></body>");
        Assert.NotSame(from.Atoms, to.Atoms);
        Element div = from.GetElementById("x")!;
        Element body = to.DocumentElement!.FirstElementChild!.NextElementSibling!;
        body.AppendChild(div);
        Assert.Same(to, div.Document);
        Assert.Same(to, div.FirstChild!.Document);
        Assert.Null(from.GetElementById("x"));
        Assert.Same(div, to.GetElementById("x"));
        Assert.True(div.HasClass("b"));
        Assert.Equal("v", div.GetAttribute("data-k"));
        Assert.Equal("span", to.Atoms.Name(((Element)div.FirstChild!).Tag));
    }

    [Fact]
    public void TheHostSlotIsTheHostsAndStaysWithTheNode()
    {
        Document document = HtmlParser.Parse("<p>x</p>");
        var wrapper = new object();
        Element p = document.DocumentElement!.FirstElementChild!.NextElementSibling!.FirstElementChild!;
        p.HostData = wrapper;
        HtmlParser.Parse("<b></b>").DocumentElement!.AppendChild(p);
        Assert.Same(wrapper, p.HostData);
    }

    [Fact]
    public void SelectorsAsTextQueryMatchAndFindTheClosest()
    {
        Document document = HtmlParser.Parse("""
            <ul class=filters><li><a href="#/" class=selected>All</a></li><li><a href="#/active">Active</a></li></ul>
            <ul class=todo-list><li data-id=1><input class=toggle type=checkbox><label>one</label></li><li data-id=2 class=completed><input class=toggle type=checkbox checked></li></ul>
            """);
        Selector[] selected = SelectorQuery.Parse(".filters .selected", document.Atoms)!;
        Assert.Equal("All", SelectorQuery.First(document, selected)!.TextContent);
        Element active = SelectorQuery.First(document, SelectorQuery.Parse(".filters [href=\"#/active\"]", document.Atoms)!)!;
        Assert.Equal("Active", active.TextContent);
        var found = new List<Element>();
        SelectorQuery.All(document, SelectorQuery.Parse("li .toggle", document.Atoms)!, found);
        Assert.Equal(2, found.Count);
        Element second = SelectorQuery.First(document, SelectorQuery.Parse("[data-id=\"2\"]", document.Atoms)!)!;
        Assert.True(SelectorQuery.Matches(second, SelectorQuery.Parse("li.completed, p", document.Atoms)!));
        Assert.Same(second, SelectorQuery.Closest((Element)second.FirstChild!, SelectorQuery.Parse("li", document.Atoms)!));
        Assert.Null(SelectorQuery.Parse("li >", document.Atoms));
        Assert.Null(SelectorQuery.Parse("  ", document.Atoms));
        Assert.Null(SelectorQuery.First(document, SelectorQuery.Parse("li::before", document.Atoms)!));

        // :scope is the element a query runs from (learn.microsoft.com's ':scope > button[…]'); from the document, the root.
        Element todo = SelectorQuery.First(document, SelectorQuery.Parse(".todo-list", document.Atoms)!)!;
        found.Clear();
        SelectorQuery.All(todo, SelectorQuery.Parse(":scope > li", document.Atoms)!, found);
        Assert.Equal(2, found.Count);
        Assert.Null(SelectorQuery.First(todo, SelectorQuery.Parse(":scope > input", document.Atoms)!));
        Assert.True(SelectorQuery.Matches(todo, SelectorQuery.Parse("ul:scope", document.Atoms)!));
        Assert.Same(document.DocumentElement, SelectorQuery.First(document, SelectorQuery.Parse(":scope", document.Atoms)!));
        Assert.False(SelectorQuery.Matches(second, SelectorQuery.Parse(":scope > li", document.Atoms)!));
    }

    [Fact]
    public void MarkupIsSerializedAsHtmlWritesIt()
    {
        Document document = HtmlParser.Parse("<div id=d title='a\"b&amp;'>x &lt; y&nbsp;<br><script>if (a < b) {}</script><svg><path d=M0 /></svg><template><i>t</i></template></div>");
        Element d = document.GetElementById("d")!;
        Assert.Equal("x &lt; y&nbsp;<br><script>if (a < b) {}</script><svg><path d=\"M0\"></path></svg><template><i>t</i></template>", HtmlSerializer.SerializeChildren(d));
        Assert.StartsWith("<div id=\"d\" title=\"a&quot;b&amp;\">", HtmlSerializer.Serialize(d));
    }

    [Fact]
    public void AnInlineStyleIsReadAsWrittenCheckedAndSerialized()
    {
        var atoms = new AtomTable();
        List<InlineDeclaration> style = InlineStyle.Parse("display:none; color : red  !important; nonsense: 1; width: banana; --x: { a }", atoms);
        Assert.Equal(["display", "color", "--x"], style.Select(d => d.Name));
        Assert.True(style[1].Important);
        Assert.True(InlineStyle.IsValid("width", "10px", atoms));
        Assert.False(InlineStyle.IsValid("width", "banana", atoms));
        InlineStyle.Set(style, new InlineDeclaration("display", "block", false));
        Assert.Equal("display: block; color: red !important; --x: { a };", InlineStyle.Serialize(style));
    }

    [Fact]
    public void ComputedValuesAreSerializedInCssPixels()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <html><head><style>#p { display: block; color: rgba(255, 0, 0, 0.5); margin-top: 12px; opacity: 0.25 }</style></head>
            <body><p id="p">x</p></body></html>
            """, v => v.DeviceScale = 2);
        Element p = Tree.ById(document, "p");
        Assert.Equal("block", ComputedValues.Get(p, "display", view.DeviceScale));
        Assert.Equal("rgba(255, 0, 0, 0.502)", ComputedValues.Get(p, "color", view.DeviceScale));
        Assert.Equal("12px", ComputedValues.Get(p, "margin-top", view.DeviceScale));
        Assert.Equal("0.25", ComputedValues.Get(p, "opacity", view.DeviceScale));
        Assert.Equal("", ComputedValues.Get(p, "margin", view.DeviceScale));
        Assert.Contains("display", ComputedValues.Names());
    }

    private sealed class Host : IDocumentEventHost
    {
        public readonly List<string> Seen = new List<string>();
        public bool PreventClicks;

        public void Dispatch(UiEventArgs e)
        {
            string checkedness = e.Target.Control is { } control ? (control.Checked ? " checked" : " unchecked") : "";
            Seen.Add(e.Type + checkedness);
            if (PreventClicks && e.Type == UiEventType.Click)
                e.PreventDefault();
        }
    }

    [Fact]
    public void AHostDispatchesTheDocumentsEventsAndACheckboxChangesBeforeTheClicksListeners()
    {
        (Document document, DocumentView view) = MarkupPage.Load("<html><head></head><body><input type=\"checkbox\" id=\"box\"></body></html>");
        var interaction = new Interaction(view, view.Style);
        var host = new Host();
        document.EventHost = host;
        Element box = Tree.ById(document, "box");
        Layout.LayoutRect rect = view.Layout.BoxOf(box);
        int x = (rect.X + rect.Width / 2) / 64, y = (rect.Y + rect.Height / 2) / 64;
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Assert.True(box.Control.Checked);
        Assert.Contains("Click checked", host.Seen);
        Assert.Equal(["Click checked", "Input checked", "Change checked"], host.Seen.SkipWhile(s => !s.StartsWith("Click")).Take(3));

        host.Seen.Clear();
        host.PreventClicks = true;
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Assert.Contains("Click unchecked", host.Seen);
        Assert.True(box.Control.Checked);                   // the cancelled click put it back
        Assert.DoesNotContain(host.Seen, s => s.StartsWith("Change"));
    }
}
