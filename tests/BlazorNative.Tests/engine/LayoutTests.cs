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
    /// What a layout change on the U1 spike's page (2,852 elements, Performance-Plan.md §1) may allocate in layout: P4's
    /// result, 2.44 MB (from 5.59 MB; its target was 4.5 MB), with some room. P5's box recycling lowers it.
    /// </summary>
    private const long LayoutChangeBytes = 2_700_000;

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
}
