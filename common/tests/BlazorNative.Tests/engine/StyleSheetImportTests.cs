using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// <c>@import</c> (Hosting-Model-Plan.md HM3, the scoped CSS bundle's way to its libraries' bundles): which rules count,
/// the imported sheets before the importing one, URLs relative to each sheet, and a sheet list changed after the style
/// engine was made.
/// </summary>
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
}
