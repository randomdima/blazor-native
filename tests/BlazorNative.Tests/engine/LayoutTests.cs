using System.Text.Json;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>Layout against Chromium's geometry of the reference pages (UI-Engine-Plan.md §9): every element's border box, exactly in 1/64 px.</summary>
[Collection(TextPorts.Collection)]
public class LayoutTests
{
    internal static (Document Document, LayoutEngine Engine) Layout(string page)
    {
        (Document document, _, _, Diagnostics diagnostics) = StyleTests.Style(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path("tests/reference/pages", page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var engine = new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images };
        engine.Layout(document, viewport[0].GetSingle(), viewport[1].GetSingle());
        return (document, engine);
    }

    /// <summary>The elements whose box differs from Chromium's, as "path: ours, Chromium's" in px.</summary>
    internal static List<string> Differences(string page)
    {
        (Document document, LayoutEngine engine) = Layout(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests/reference/expected", page + ".json")));
        var chromium = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("box", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("box").EnumerateArray().Select(v => (int)Math.Round(v.GetDouble() * 64)).ToArray());
        var lines = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("lines", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("lines").EnumerateArray()
                .Select(l => l.EnumerateArray().Select(v => (int)Math.Round(v.GetDouble() * 64)).ToArray()).ToArray());
        var differences = new List<string>();
        foreach ((string path, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0"))
        {
            LayoutRect box = engine.BoxOf(element);
            int[] ours = [box.X, box.Y, box.Width, box.Height];
            int[] theirs = chromium[path];
            if (!ours.SequenceEqual(theirs))
                differences.Add($"{path}: [{Px(ours)}], Chromium [{Px(theirs)}]");
            int textIndex = 0;
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is not TextNode text)
                    continue;
                string textPath = $"{path}>#text:{textIndex++}";
                if (!lines.TryGetValue(textPath, out int[][] expected))
                    continue;
                int[][] actual = engine.FragmentsOf(text).Select(f => new[] { f.Rect.X, f.Rect.Y, f.Rect.Width, f.Rect.Height }).ToArray();
                if (actual.Length != expected.Length || actual.Zip(expected).Any(p => !p.First.SequenceEqual(p.Second)))
                    differences.Add($"{textPath} lines: {string.Join(" ", actual.Select(r => "[" + Px(r) + "]"))}, Chromium {string.Join(" ", expected.Select(r => "[" + Px(r) + "]"))}");
            }
        }
        return differences;
    }

    private static string Px(int[] values) => string.Join(", ", values.Select(v => v / 64.0));

    [Theory]
    [InlineData("01-boxes")]
    [InlineData("02-text")]
    [InlineData("03-flex")]
    [InlineData("04-panel")]
    [InlineData("05-flex-cases")]
    [InlineData("06-baselines")]
    [InlineData("07-images")]
    [InlineData("08-states")]
    [InlineData("09-scroll")]
    [InlineData("10-forms")]
    [InlineData("11-transforms")]
    [InlineData("12-selectors")]
    [InlineData("13-shadows")]
    [InlineData("14-text-overflow")]
    [InlineData("15-border-styles")]
    [InlineData("16-select")]
    [InlineData("17-generated")]
    [InlineData("18-calc")]
    [InlineData("19-text")]
    [InlineData("20-wrap")]
    [InlineData("21-lists")]
    [InlineData("22-fit")]
    [InlineData("23-sticky")]
    public void BoxesMatchChromiumExactly(string page)
    {
        List<string> differences = Differences(page);
        Assert.True(differences.Count == 0, $"{differences.Count} differ:\n" + string.Join("\n", differences.Take(30)));
    }

    /// <summary>
    /// What a layout change on the U1 spike's page (2,852 elements, Performance-Plan.md §1) may allocate in layout: P5's
    /// target, 5% of P0's 5.59 MB. P4 left 2.44 MB, the box tree; P5 recycles it.
    /// </summary>
    private const long LayoutChangeBytes = 280_000;

    /// <summary>What one row's text change in razortasks' 1,000-row bench may allocate in an update: P5's target, 5% of P0's 3.74 MB.</summary>
    private const long RowChangeBytes = 190_000;

    [Fact]
    public void ALayoutChangeOnTheSpikePageAllocatesWithinItsBound()
    {
        var corpus = new HtmlSpike.Corpus(4);
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = Parsing.MarkupParser.Parse("<!DOCTYPE html>" + corpus.Html, "spike.html", atoms, diagnostics)!;
        var sheets = new List<Css.CssStyleSheet>
        {
            Css.UserAgentStyleSheet.Parse(atoms, diagnostics),
            Css.CssStyleSheet.Parse(corpus.Css, "spike.html", Css.CssOrigin.Author, atoms, diagnostics),
        };
        var style = new Style.StyleEngine(atoms, sheets, 1280, 800, diagnostics);
        var engine = new LayoutEngine(TextPorts.Vendored, diagnostics);
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        int styleAttribute = atoms.Intern("style");
        string[] variants = ["padding-left: 1px", "padding-left: 2px"];
        const int Warm = 3, Changes = 5;
        long allocated = 0;
        for (int i = 0; i < Warm + Changes; i++)
        {
            body.SetAttribute(styleAttribute, variants[i % 2]);
            style.Style(document);
            long before = GC.GetAllocatedBytesForCurrentThread();
            engine.Layout(document, 1280, 800);
            if (i >= Warm)
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Assert.Equal(6102, engine.Counters.Boxes);
        Assert.True(allocated / Changes <= LayoutChangeBytes, $"{allocated / Changes} B per change: box tree {engine.Counters.BuildBytes} B, flow {engine.Counters.FlowBytes} B, placing {engine.Counters.PlaceBytes} B");
    }

    /// <summary>
    /// razortasks' bench as the direct API drives it (Components-Plan.md U4.5): two lists of 1,000 rows, one row's text
    /// changed and the view updated. Before P5 an update allocated 2,482,840 B, all of it layout.
    /// </summary>
    [Fact]
    public void ARowChangeInAThousandRowListAllocatesWithinItsBound()
    {
        var rows = new System.Text.StringBuilder();
        for (int i = 0; i < 1000; i++)
            rows.Append("<li>Row ").Append(i).Append("</li>");
        (Document document, DocumentView view) = HitTestTests.Page($"""
            <!DOCTYPE html><html><head><style>
            body {"{"} margin: 0; font-family: sans-serif; {"}"} ul {"{"} margin: 0; padding: 0; width: 600px; {"}"}
            li {"{"} padding: 2px 8px; border-bottom: 1px solid #e5e7eb; {"}"}
            </style></head><body><div id="app"><ul>{rows}</ul></div><ul id="direct">{rows}</ul></body></html>
            """);
        var cells = new List<TextNode>();
        for (Element row = HitTestTests.ById(document, "direct").FirstElementChild; row != null; row = row.NextElementSibling)
            cells.Add((TextNode)row.FirstChild!);
        string[] texts = ["Changed row", "Row changed again"];
        const int Warm = 3, Changes = 5;
        long allocated = 0;
        for (int i = 0; i < Warm + Changes; i++)
        {
            cells[i * 37 % 1000].Data = texts[i % 2];
            long before = GC.GetAllocatedBytesForCurrentThread();
            ViewChange change = view.Update(1280, 800);
            if (i >= Warm)
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(ViewChange.LaidOut, change);
        }
        Assert.True(allocated / Changes <= RowChangeBytes, $"{allocated / Changes} B per change: style {view.StyleBytes} B, layout {view.LayoutBytes} B (box tree {view.Layout.Counters.BuildBytes} B, flow {view.Layout.Counters.FlowBytes} B), paint {view.PaintBytes} B");
    }
}
