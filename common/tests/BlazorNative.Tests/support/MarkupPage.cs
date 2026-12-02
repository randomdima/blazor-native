using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>A page written in a test.</summary>
internal static class MarkupPage
{
    /// <summary>A document from markup, its head's &lt;style&gt;s as author sheets, styled, laid out at 400×300 and painted.</summary>
    /// <param name="before">Runs on the view before its first update.</param>
    public static (Document Document, DocumentView View) Load(string markup, Action<DocumentView> before = null)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, "test.html", atoms, diagnostics);
        Assert.True(document != null, string.Join("\n", diagnostics));     // strict markup (Design.md §3.5): an unquoted attribute is refused
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, "test.html", CssOrigin.Author, atoms, diagnostics));
        }
        Assert.True(diagnostics.Errors == 0, string.Join("\n", diagnostics));
        var view = new DocumentView(document, new StyleEngine(atoms, sheets, 400, 300, diagnostics), new LayoutEngine(TextPorts.Vendored, diagnostics));
        before?.Invoke(view);
        view.Update(400, 300);
        return (document, view);
    }
}
