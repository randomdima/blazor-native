using System.Text;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Parsing;

namespace BlazorNative.Tests;

/// <summary>
/// SVG as an image (Hosting-Model-Plan.md HM5) apart from Chromium's pixels, which 42-svg-images.html compares: data: URLs,
/// natural sizes, the subset's skips named, untrusted input bounded and failing only as <see cref="InvalidDataException"/>,
/// rasters kept per size, and inline svg parsed without breaking the page.
/// </summary>
public class SvgImageTests
{
    private static SvgDocument Parse(string svg) => SvgDocument.Parse(Encoding.UTF8.GetBytes(svg));

    private static DecodedImage Raster(string svg, int width, int height) => new SvgRasterizer().Rasterize(Parse(svg), width, height);

    private static (byte R, byte G, byte B, byte A) Pixel(DecodedImage image, int x, int y)
    {
        int at = (y * image.Width + x) * 4;
        return (image.Rgba[at], image.Rgba[at + 1], image.Rgba[at + 2], image.Rgba[at + 3]);
    }

    [Theory]
    [InlineData("data:image/svg+xml,%3Csvg%3E", "image/svg+xml", "<svg>")]
    [InlineData("data:image/svg+xml;charset=utf-8,<svg fill='%23fff'>", "image/svg+xml", "<svg fill='#fff'>")]
    [InlineData("data:image/svg+xml;base64,PHN2Zz4=", "image/svg+xml", "<svg>")]
    [InlineData("data:;base64,PHN2Zz4", "", "<svg>")]
    [InlineData("DATA:text/plain,%E2%9C%93 ✓", "text/plain", "✓ ✓")]
    public void DataUrlsDecodeTheirBytes(string url, string mediaType, string text)
    {
        Assert.Equal(text, Encoding.UTF8.GetString(DataUrl.Decode(url, out string type)));
        Assert.Equal(mediaType, type);
    }

    [Theory]
    [InlineData("data:image/svg+xml")]
    [InlineData("data:image/svg+xml;base64,P")]
    [InlineData("data:image/svg+xml;base64,!!!!")]
    public void BrokenDataUrlsAreInvalidData(string url) => Assert.Throws<InvalidDataException>(() => DataUrl.Decode(url, out _));

    /// <summary>As Chromium sizes them in an img (2026-12-03): attributes, either one through the viewBox, else 300×150's fit.</summary>
    [Theory]
    [InlineData("width='16' height='16'", 16, 16)]
    [InlineData("width='16' viewBox='0 0 16 8'", 16, 8)]
    [InlineData("height='10' viewBox='0 0 30 10'", 30, 10)]
    [InlineData("width='12pt' height='1in'", 16, 96)]
    [InlineData("width='100%' height='50%' viewBox='0 0 16 16'", 150, 150)]
    [InlineData("viewBox='0 0 16 8'", 300, 150)]
    [InlineData("", 300, 150)]
    public void NaturalSizesFollowChromium(string attributes, int width, int height)
        => Assert.Equal((width, height), Parse($"<svg xmlns='http://www.w3.org/2000/svg' {attributes}/>").NaturalSize);

    [Fact]
    public void WhatTheSubsetLacksIsNamedAndSkipped()
    {
        SvgDocument document = Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10">
              <defs><linearGradient id="g"><stop offset="0"/></linearGradient></defs>
              <text x="1" y="9">A</text>
              <rect width="10" height="10" fill="url(#g) red" filter="url(#f)" stroke-dasharray="2"/>
              <use href="#g"/>
            </svg>
            """);
        Assert.Equal(["<text>", "paint servers (gradients, patterns)", "filter", "stroke-dasharray", "<use>"], document.Skipped);
        // The fallback colour paints.
        Assert.Equal((255, 0, 0, 255), Pixel(new SvgRasterizer().Rasterize(document, 10, 10), 5, 5));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html/>")]
    [InlineData("<svg>")]
    [InlineData("<svg><g></svg>")]
    [InlineData("<svg><rect width=10/></svg>")]
    [InlineData("<svg><!-- open")]
    [InlineData("<svg x='1\"/>")]
    public void MalformedDocumentsAreInvalidData(string svg) => Assert.Throws<InvalidDataException>(() => Parse(svg));

    [Fact]
    public void DeepNestingIsCutAtTheBoundNotFollowed()
    {
        int depth = 10_000;
        string svg = "<svg>" + string.Concat(Enumerable.Repeat("<g>", depth)) + "<rect width='1' height='1'/>" + string.Concat(Enumerable.Repeat("</g>", depth)) + "</svg>";
        SvgDocument document = Parse(svg);
        Assert.Contains($"elements nested deeper than {SvgParser.MaxDepth}", document.Skipped);
        Assert.Empty(document.Shapes);
    }

    [Fact]
    public void EntitiesAreXmlsOwnAndADoctypeDeclaresNone()
    {
        SvgDocument document = Parse("""
            <?xml version="1.0"?>
            <!DOCTYPE svg [ <!ENTITY a "&#x26;a;&#x26;a;"> ]>
            <svg xmlns="http://www.w3.org/2000/svg" width="&#49;0" height="10"><rect width="10" height="10" fill="&a;"/></svg>
            """);
        Assert.Equal((10, 10), document.NaturalSize);
        // "&a;" is left as written, not a colour: the fill keeps its initial black.
        Assert.Equal(0u, Assert.Single(document.Shapes).FillRgb);
    }

    [Fact]
    public void PathDataDrawsUpToItsError()
    {
        SvgDocument document = Parse("<svg viewBox='0 0 4 4'><path d='M0 0H4V4H0z L 1' fill='#00f'/></svg>");
        Assert.Equal(["path data past an error"], document.Skipped);
        Assert.Equal((0, 0, 255, 255), Pixel(new SvgRasterizer().Rasterize(document, 4, 4), 2, 2));
    }

    [Fact]
    public void FillRulesAndCurrentColorPaintAsChromiumDoes()
    {
        // Two squares one inside the other, wound the same way: non-zero fills the inner, even-odd leaves it empty.
        const string Squares = "M0 0H8V8H0Z M2 2H6V6H2Z";
        DecodedImage nonZero = Raster($"<svg viewBox='0 0 8 8'><path d='{Squares}' fill='currentColor'/></svg>", 8, 8);
        DecodedImage evenOdd = Raster($"<svg viewBox='0 0 8 8'><path d='{Squares}' fill-rule='evenodd' fill='green'/></svg>", 8, 8);
        Assert.Equal((0, 0, 0, 255), Pixel(nonZero, 4, 4));
        Assert.Equal((0, 0, 0, 0), Pixel(evenOdd, 4, 4));
        Assert.Equal((0, 128, 0, 255), Pixel(evenOdd, 1, 1));
    }

    [Fact]
    public void AGroupsOpacityCompositesItsShapesOnce()
    {
        DecodedImage image = Raster("<svg viewBox='0 0 4 4'><g opacity='0.5'><rect width='4' height='4' fill='red'/><rect width='4' height='4' fill='blue'/></g></svg>", 4, 4);
        (byte r, byte g, byte b, byte a) = Pixel(image, 2, 2);
        Assert.Equal((0, 0, 255), (r, g, b));
        Assert.InRange(a, 127, 128);
    }

    [Fact]
    public void AStrokeCoversItsWidthAboutThePath()
    {
        DecodedImage image = Raster("<svg viewBox='0 0 10 10'><line x1='0' y1='5' x2='10' y2='5' stroke='black' stroke-width='2'/></svg>", 10, 10);
        Assert.Equal(255, Pixel(image, 5, 4).A);
        Assert.Equal(255, Pixel(image, 5, 5).A);
        Assert.Equal(0, Pixel(image, 5, 3).A);
        Assert.Equal(0, Pixel(image, 5, 6).A);
    }

    [Fact]
    public async Task RastersAreMadePerSizeAndKept()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("""
            <!DOCTYPE html>
            <html><body><img id="icon" src="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='4' height='4'%3E%3Ctext/%3E%3C/svg%3E"></body></html>
            """, "svg.html", atoms, diagnostics)!;
        var images = new ImageStore();
        await images.LoadAsync(document, "svg.html", new FileResources(), diagnostics);
        Element img = Tree.ById(document, "icon");
        Assert.True(images.TryGet(img, out int id, out DecodedImage vector));
        Assert.NotNull(vector.Vector);
        Assert.Contains(Enumerable.Range(0, diagnostics.Count), i => diagnostics[i].Message.Contains("SVG <text> not drawn"));
        int at4 = images.SizedFor(id, 4, 4), at8 = images.SizedFor(id, 8, 8);
        Assert.NotEqual(at4, at8);
        Assert.Equal(at4, images.SizedFor(id, 4, 4));
        Assert.Equal((8, 8), (images[at8].Width, images[at8].Height));
        Assert.Equal(-1, images.SizedFor(id, 0, 8));
        for (int size = 9; size < 9 + ImageStore.MaxRastersPerImage; size++)
            images.SizedFor(id, size, size);
        int count = images.Count;
        Assert.Equal(at8, images.SizedFor(id, 7, 7));
        Assert.Equal(count, images.Count);
    }

    /// <summary>The blazorwasm template's loader: inline svg whose circles close themselves parses, its elements in the SVG namespace.</summary>
    [Fact]
    public void InlineSvgParsesWithoutBreakingThePage()
    {
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("""
            <!DOCTYPE html>
            <html><body><div id="app">
            <svg class="loading-progress">
                <circle r="40%" cx="50%" cy="50%" />
                <circle r="40%" cx="50%" cy="50%" />
            </svg>
            <div class="loading-progress-text"></div>
            </div><br/></body></html>
            """, "index.html", new AtomTable(), diagnostics)!;
        Assert.NotNull(document);
        Assert.Equal(0, diagnostics.Errors);
        Element app = Tree.ById(document, "app");
        Assert.Equal(2, Children(app.FirstElementChild!));
        Assert.Equal(2, Children(app));
        Assert.Equal(ElementNamespace.Svg, app.FirstElementChild!.Namespace);
        Assert.Equal(ElementNamespace.Svg, app.FirstElementChild!.FirstElementChild!.Namespace);
    }

    private static int Children(Element parent)
    {
        int count = 0;
        for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            count++;
        return count;
    }

    [Fact]
    public void OutsideSvgOnlyVoidElementsCloseThemselves()
    {
        var diagnostics = new Diagnostics();
        MarkupParser.Parse("<!DOCTYPE html><html><body><div/></body></html>", "page.html", new AtomTable(), diagnostics);
        Assert.Equal(1, diagnostics.Errors);
    }
}
