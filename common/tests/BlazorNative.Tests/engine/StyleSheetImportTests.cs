using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Html;
using BlazorNative.Images;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// <c>@import</c> (Hosting-Model-Plan.md HM3, the scoped CSS bundle's way to its libraries' bundles): which rules count,
/// the imported sheets before the importing one, URLs relative to each sheet, and a sheet list changed after the style
/// engine was made.
/// </summary>
[Collection(TextPorts.Collection)]
public class StyleSheetImportTests
{
    private sealed class MemoryResources(Dictionary<string, string> files) : IResourcePort
    {
        public byte[] Load(string url, string documentLocation)
            => files.TryGetValue(Locate(url, documentLocation), out string text) ? Encoding.UTF8.GetBytes(text) : throw new FileNotFoundException(url);

        public string Locate(string url, string documentLocation) => new Uri(new Uri(documentLocation), url).AbsoluteUri;
    }

    [Fact]
    public void OnlyLeadingImportsWithoutConditionsCount()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("""
            @charset "utf-8";
            @import 'a.css';
            @import url(b.css);
            @import url( "c.css" );
            @import 'print.css' print;
            p { color: red; }
            @import 'late.css';
            """, "app.css", CssOrigin.Author, new AtomTable(), diagnostics);
        Assert.Equal(["a.css", "b.css", "c.css"], sheet.Imports);
        Assert.Single(sheet.Rules);
        var messages = new List<string>();
        foreach (Diagnostic diagnostic in diagnostics)
            messages.Add(diagnostic.Message);
        Assert.Contains(messages, m => m.StartsWith("@import with conditions", StringComparison.Ordinal));
        Assert.Contains("@import after other rules is ignored, as CSS ignores it", messages);
    }

    [Fact]
    public void ImportedSheetsComeFirstEachRelativeToItsImporter()
    {
        var resources = new MemoryResources(new()
        {
            ["https://app.invalid/app.styles.css"] = "@import '_content/Lib/lib.css'; h1 { color: rgb(1, 1, 1); }",
            ["https://app.invalid/_content/Lib/lib.css"] = "@import 'more/deep.css'; h1 { color: rgb(2, 2, 2); }",
            ["https://app.invalid/_content/Lib/more/deep.css"] = "h2 { color: rgb(3, 3, 3); }",
            ["https://app.invalid/loop.css"] = "@import 'loop.css';",
        });
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        var sheets = new List<CssStyleSheet>();
        DocumentLoader.LoadSheet("app.styles.css", "https://app.invalid/index.html", resources, atoms, diagnostics, sheets);
        Assert.Equal(["https://app.invalid/_content/Lib/more/deep.css", "https://app.invalid/_content/Lib/lib.css", "https://app.invalid/app.styles.css"],
            sheets.Select(s => s.Location));
        Assert.Equal("app.styles.css", sheets[^1].Source);
        sheets.Clear();
        DocumentLoader.LoadSheet("loop.css", "https://app.invalid/", resources, atoms, diagnostics, sheets);
        Assert.Equal(17, sheets.Count);                                         // the cycle cut, reported
        Assert.Contains("imports nested 16 deep", diagnostics[diagnostics.Count - 1].Message);
    }

    /// <summary>
    /// A sheet element's <c>media</c> attribute (HTML §2.4.10): a <c>print</c> link never applies (w3.org's print sheet
    /// wrote each link's URL after it), a query list applies while the viewport matches, and a script changing it (the
    /// <c>media="print" onload="this.media='all'"</c> loading pattern) restyles at the next update.
    /// </summary>
    [Fact]
    public void TheMediaAttributeLimitsASheet()
    {
        var resources = new MemoryResources(new()
        {
            ["https://app.invalid/print.css"] = "@font-face { font-family: X; src: url(x.woff2); } #a { width: 50px; }",
            ["https://app.invalid/screen.css"] = "#a { height: 15px; }",
        });
        Document document = HtmlParser.Parse("""
            <!DOCTYPE html><html><head><style>#a { width: 10px; height: 10px; }</style>
            <link id="pl" rel="stylesheet" href="print.css" media="print"><link rel="stylesheet" href="screen.css" media="screen, print">
            <style media="(max-width: 500px)">#a { width: 20px; }</style></head><body><div id="a"></div></body></html>
            """);
        DocumentView view = DocumentLoader.Load("https://app.invalid/index.html", document, TextPorts.Vendored, resources, new Diagnostics());
        view.Update(800, 600);
        Element a = document.GetElementById("a")!;
        Assert.Equal((10f, 15f), (a.Style!.Width.Number, a.Style!.Height.Number));
        view.Update(400, 600);
        Assert.Equal(20f, a.Style!.Width.Number);

        Element print = document.GetElementById("pl")!;
        print.SetAttribute("media", "all");
        Assert.True(view.RefreshSheets());
        view.Update(800, 600);
        Assert.Equal(50f, a.Style!.Width.Number);
    }

    /// <summary>
    /// <c>style</c> and <c>link</c> elements in the body apply as the head's do, in tree order (Web-Pages-Plan.md WE11: GitHub
    /// links its React sheets in the body); one a script adds or takes out restyles at the next update, while one in a
    /// shadow tree or a detached subtree is not the document's, and a refresh with nothing changed allocates nothing.
    /// </summary>
    [Fact]
    public void SheetsInTheBodyApplyInTreeOrderAndFollowTheTree()
    {
        var resources = new MemoryResources(new() { ["https://app.invalid/late.css"] = "#a { width: 30px; }" });
        Document document = HtmlParser.Parse("""
            <!DOCTYPE html><html><head><style>#a { width: 10px; height: 10px; }</style></head>
            <body><div id="a"></div><div id="host"></div><link rel="stylesheet" href="late.css"><style>#a { height: 20px; }</style></body></html>
            """);
        DocumentView view = DocumentLoader.Load("https://app.invalid/index.html", document, TextPorts.Vendored, resources, new Diagnostics());
        view.Update(800, 600);
        Element a = document.GetElementById("a")!, body = (Element)a.Parent!;
        Assert.Equal((30f, 20f), (a.Style!.Width.Number, a.Style!.Height.Number));

        Element style = document.CreateElement("style");
        style.AppendChild(document.CreateText("#a { width: 40px; }"));
        Element detached = document.CreateElement("div");
        detached.AppendChild(style);
        Assert.False(view.RefreshSheets());
        body.AppendChild(detached);
        Assert.True(view.RefreshSheets());
        view.Update(800, 600);
        Assert.Equal(40f, a.Style!.Width.Number);
        body.RemoveChild(detached);
        Assert.True(view.RefreshSheets());
        view.Update(800, 600);
        Assert.Equal(30f, a.Style!.Width.Number);

        document.GetElementById("host")!.AttachShadow(ShadowRootMode.Open).AppendChild(style);
        Assert.False(view.RefreshSheets());
        view.RefreshSheets();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(view.RefreshSheets());
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ASheetAddedLaterRestylesTheDocument()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = Parsing.MarkupParser.Parse("<html><body><p id=\"p\">x</p></body></html>", "t.html", atoms, diagnostics)!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        var style = new StyleEngine(atoms, sheets, 800, 600, diagnostics);
        style.Style(document);
        Element p = document.GetElementById("p")!;
        Assert.NotEqual(0x0A0B0CFFu, p.Style!.Color.Rgba);
        sheets.Add(CssStyleSheet.Parse("#p { color: rgb(10, 11, 12); }", "late.css", CssOrigin.Author, atoms, diagnostics));
        style.SheetsChanged(document);
        style.Style(document);
        Assert.Equal(0x0A0B0CFFu, p.Style!.Color.Rgba);
        sheets.RemoveAt(1);
        style.SheetsChanged(document);
        style.Style(document);
        Assert.NotEqual(0x0A0B0CFFu, p.Style!.Color.Rgba);
    }

    /// <summary>
    /// A sheet linked twice is one object, parsed once (Memory-Plan.md ME8: GitHub links one 838 KB sheet four times), and
    /// only its last place is indexed: its rules there win over a sheet between, as they did at both places.
    /// </summary>
    [Fact]
    public void ASheetLinkedTwiceIsParsedOnceAndItsLastPlaceWins()
    {
        var resources = new MemoryResources(new Dictionary<string, string>
        {
            ["https://app.invalid/a.css"] = "@layer base, top; @layer top { #x { height: 3px; } } #x { color: rgb(1, 2, 3); width: 10px; }",
            ["https://app.invalid/b.css"] = "@layer base { #x { height: 5px !important; } } #x { color: rgb(4, 5, 6); width: 20px !important; }",
        });
        Document document = HtmlParser.Parse("""
            <!DOCTYPE html><html><head><link rel="stylesheet" href="a.css"><link rel="stylesheet" href="b.css">
            <link rel="stylesheet" href="a.css"></head><body><div id="x"></div></body></html>
            """);
        DocumentView view = DocumentLoader.Load("https://app.invalid/index.html", document, TextPorts.Vendored, resources, new Diagnostics());
        view.Update(800, 600);
        List<CssStyleSheet> sheets = view.Sheets!.List;
        Assert.Same(sheets[1], sheets[3]);
        Element x = document.GetElementById("x")!;
        Assert.Equal(0x010203FFu, x.Style!.Color.Rgba);
        Assert.Equal(20f, x.Style!.Width.Number);
        Assert.Equal(5f, x.Style!.Height.Number);
    }

    /// <summary>
    /// Within a sheet, blocks written the same share one declaration array, and values with var() written the same one
    /// object (Memory-Plan.md ME8); a block that reported something is parsed where it is met, so its reports repeat.
    /// </summary>
    [Fact]
    public void BlocksAndUnresolvedValuesWrittenTheSameAreShared()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("""
            .a { color: var(--c); margin: 0 var(--m); }
            .b { color: var(--c); margin: 0 var(--m); }
            .c { color: var(--c); padding: 1px; }
            .d { -webkit-box-orient: vertical; }
            .e { -webkit-box-orient: vertical; }
            """, "app.css", CssOrigin.Author, new AtomTable(), diagnostics);
        Assert.Same(sheet.Rules[0].Declarations, sheet.Rules[1].Declarations);
        Assert.NotSame(sheet.Rules[0].Declarations, sheet.Rules[2].Declarations);
        Assert.Same(sheet.Rules[0].Declarations[0].Value.Data, sheet.Rules[2].Declarations[0].Value.Data);
        Assert.Equal(2, diagnostics.Reported);
        Assert.Equal(24, System.Runtime.CompilerServices.Unsafe.SizeOf<CssDeclaration>());
        Assert.Equal(16, System.Runtime.CompilerServices.Unsafe.SizeOf<SimpleSelector>());
    }
}
