using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>
/// Inline SVG as part of the document (SVG-Plan SV2): an svg's elements are retained by its scene, and a change of one
/// element reads that element again and repaints the svg, never laying the page out or rebuilding the rest.
/// </summary>
[Collection(TextPorts.Collection)]
public class SvgSceneTests
{
    private const int Shapes = 2000;

    private static string Chart(string style = "", int moved = -1, int movedX = 0)
    {
        var rects = new System.Text.StringBuilder();
        for (int i = 0; i < Shapes; i++)
            rects.Append($"<rect x=\"{(i == moved ? movedX : i % 50 * 8)}\" y=\"{i / 50 * 7}\" width=\"6\" height=\"5\" fill=\"#0969da\"></rect>");
        return $"<html><head><style>body {{ margin: 0 }} .hot rect {{ fill: #cf222e }} {style}</style></head><body>"
            + $"<svg id=\"chart\" width=\"400\" height=\"280\"><g id=\"bars\">{rects}</g></svg><p>after</p></body></html>";
    }

    private static (Document Document, DocumentView View, Element Svg, SvgScene Scene) Load(string markup)
    {
        (Document document, DocumentView view) = MarkupPage.Load(markup, v => v.Layout.Images = new ImageStore());
        Element svg = Tree.ById(document, "chart");
        SvgScene scene = SvgScene.Find(svg);
        Assert.NotNull(scene);
        Draw(view, svg);
        return (document, view, svg, scene);
    }

    /// <summary>What the renderer does for the svg's image: asks for it at its content box's size in device px.</summary>
    private static void Draw(DocumentView view, Element svg)
    {
        LayoutBox box = view.Layout.BoxFor(svg);
        LayoutRect rect = view.Layout.BoxOf(svg);
        view.Layout.Images.SizedFor(box.ImageId, rect.Width / LayoutUnits.PerPixel, rect.Height / LayoutUnits.PerPixel);
    }

    private static Element Rect(Document document, int index)
    {
        Element bars = Tree.ById(document, "chart").FirstElementChild!;
        Element rect = bars.FirstElementChild;
        for (int i = 0; i < index; i++)
            rect = rect.NextElementSibling;
        return rect;
    }

    private static uint Pixel(SvgScene scene, int x, int y)
    {
        var target = new Frame();
        scene.Image.Read(0, target);
        int at = (y * target.Width + x) * 4;
        return (uint)(target.Pixels[at] << 24 | target.Pixels[at + 1] << 16 | target.Pixels[at + 2] << 8 | target.Pixels[at + 3]);
    }

    private sealed class Frame : ILiveImageTarget
    {
        public byte[] Pixels = [];
        public int Width;

        public Span<byte> Rows(int width, int height, ref Paint.PixelRect changed)
        {
            changed = new Paint.PixelRect(0, 0, width, height);
            (Width, Pixels) = (width, new byte[width * height * 4]);
            return Pixels;
        }
    }

    [Fact]
    public void OneShapesAttributeReadsThatShapeAndRepaintsWithoutLayout()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        Assert.Equal(Shapes + 1, scene.GeometryReads);
        (int reads, int builds, int renders, int pass) = (scene.GeometryReads, scene.StructureBuilds, scene.Renders, view.Layout.Pass);
        Rect(document, 0).SetAttribute(document.Atoms.Intern("y"), "100");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal((reads + 1, builds, renders + 1, pass), (scene.GeometryReads, scene.StructureBuilds, scene.Renders, view.Layout.Pass));
        Assert.Equal(0x0969DAFFu, Pixel(scene, 2, 102));
        Assert.Equal(0u, Pixel(scene, 2, 2));
    }

    [Fact]
    public void AStyleChangeOfOneShapeRestylesItAloneAndRepaints()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        (int reads, int pass, int styled) = (scene.GeometryReads, view.Layout.Pass, view.Style.ElementsStyled);
        Rect(document, 51).SetAttribute(KnownAtoms.Style, "fill: #1a7f37");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal((reads + 1, pass, styled + 1), (scene.GeometryReads, view.Layout.Pass, view.Style.ElementsStyled));
        Assert.Equal(0x1A7F37FFu, Pixel(scene, 10, 9));
    }

    [Fact]
    public void APresentationAttributeRestylesAndRepaints()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        int pass = view.Layout.Pass;
        Rect(document, 2).SetAttribute(document.Atoms.Intern("fill"), "#8250df");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal(pass, view.Layout.Pass);
        Assert.Equal(0x8250DFFFu, Pixel(scene, 18, 2));
    }

    [Fact]
    public void AClassOnTheSvgRepaintsEveryShapeWithoutLayout()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        (int reads, int pass) = (scene.GeometryReads, view.Layout.Pass);
        svg.SetAttribute(KnownAtoms.Class, "hot");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal(pass, view.Layout.Pass);
        Assert.Equal(reads + Shapes, scene.GeometryReads);         // each rect's style was replaced
        Assert.Equal(0xCF222EFFu, Pixel(scene, 2, 2));
    }

    [Fact]
    public void AnInsertedShapeRebuildsTheNodeListAndRepaintsWithoutLayout()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        (int builds, int reads, int pass) = (scene.StructureBuilds, scene.GeometryReads, view.Layout.Pass);
        Element circle = document.CreateElement("circle", ElementNamespace.Svg);
        circle.SetAttribute(document.Atoms.Intern("cx"), "203");
        circle.SetAttribute(document.Atoms.Intern("cy"), "142");
        circle.SetAttribute(document.Atoms.Intern("r"), "4");
        circle.SetAttribute(document.Atoms.Intern("fill"), "#ff0000");
        svg.AppendChild(circle);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal((builds + 1, reads + 1, pass), (scene.StructureBuilds, scene.GeometryReads, view.Layout.Pass));
        Assert.Equal(0xFF0000FFu, Pixel(scene, 203, 142));
        svg.RemoveChild(circle);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal(0x0969DAFFu, Pixel(scene, 203, 142));
    }

    [Fact]
    public void TheSvgsSizeAttributeLaysItOut()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        svg.SetAttribute(KnownAtoms.Width, "200");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal(200 * LayoutUnits.PerPixel, view.Layout.BoxOf(svg).Width);
    }

    /// <summary>A nested document's images are adopted into the host's store, whose renderer sizes them: the scene draws through either.</summary>
    [Fact]
    public void AnAdoptedDrawingIsDrawnThroughTheHostsStore()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        var host = new ImageStore();
        int id = host.Adopt(view.Layout.Images, view.Layout.BoxFor(svg).ImageId);
        Rect(document, 0).SetAttribute(document.Atoms.Intern("y"), "100");
        view.Update(400, 300);
        int renders = scene.Renders;
        Assert.Equal(id, host.SizedFor(id, 400, 280));
        Assert.Equal((renders + 1, 400, 280), (scene.Renders, host[id].Width, host[id].Height));
    }

    /// <summary>
    /// A store's scenes are drawn by one painter (Memory-Plan.md ME14), which keeps none of them: a browser's chrome draws
    /// every page's, and would keep the last page's document.
    /// </summary>
    [Fact]
    public void AStoresPainterKeepsNoSceneItDrew()
    {
        var host = new ImageStore();
        WeakReference left = DrawnThrough(host);
        host.ForgetAdoptedExcept([]);
        for (int i = 0; i < 3 && left.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(left.IsAlive);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference DrawnThrough(ImageStore host)
        {
            const string Everything = """
                <html><body><svg id="chart" width="40" height="40"><defs>
                <linearGradient id="g"><stop offset="0" stop-color="#ff0000"></stop><stop offset="1" stop-color="#0000ff"></stop></linearGradient>
                <pattern id="p" width="4" height="4" patternUnits="userSpaceOnUse"><rect width="2" height="2" fill="#00ff00"></rect></pattern></defs>
                <g opacity="0.5"><rect width="20" height="20" fill="url(#g)"></rect></g><rect y="20" width="20" height="20" fill="url(#p)"></rect></svg></body></html>
                """;
            (_, DocumentView view) = MarkupPage.Load(Everything, v => v.Layout.Images = new ImageStore());
            Element svg = Tree.ById(view.Document, "chart");
            int id = host.Adopt(view.Layout.Images, view.Layout.BoxFor(svg).ImageId);
            host.SizedFor(id, 40, 40);
            SvgScene scene = SvgScene.Find(svg)!;
            Assert.Equal(1, scene.Renders);
            return new WeakReference(scene);
        }
    }

    /// <summary>
    /// SV5: a change repaints what it touches: one rect moved repaints the union of where it was and where it is, the
    /// shapes there alone, and the drawing then equals one made from scratch.
    /// </summary>
    [Fact]
    public void OneShapesChangeRepaintsItsAreaAloneAndMatchesAFreshDrawing()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        int painted = scene.ShapesPainted;
        Rect(document, 60).SetAttribute(document.Atoms.Intern("x"), "83");     // from 80, 7 of row 1
        view.Update(400, 300);
        Draw(view, svg);
        Paint.PixelRect damage = scene.LastDamage;
        Assert.True(damage.Width <= 12 && damage.Height <= 8, damage.ToString());
        Assert.True(damage.X <= 80 && damage.Right >= 89 && damage.Y <= 7 && damage.Bottom >= 12, damage.ToString());
        Assert.InRange(scene.ShapesPainted - painted, 1, 4);
        Assert.Equal(Fresh(Chart(moved: 60, movedX: 83)), PixelsOf(scene));
    }

    [Fact]
    public void AGroupsOpacityRepaintsItsChildrenAndMatchesAFreshDrawing()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        Tree.ById(document, "chart").FirstElementChild!.SetAttribute(KnownAtoms.Style, "opacity: 0.5");
        view.Update(400, 300);
        Draw(view, svg);
        Assert.Equal(new Paint.PixelRect(0, 0, 400, 280), scene.LastDamage);     // the bars cover most of it: the whole drawing
        Assert.Equal(Fresh(Chart("#bars { opacity: 0.5 }")), PixelsOf(scene));
    }

    /// <summary>The same page's drawing made from scratch, as straight bytes.</summary>
    private static byte[] Fresh(string markup)
    {
        (_, DocumentView view, Element svg, SvgScene scene) = Load(markup);
        return PixelsOf(scene);
    }

    private static byte[] PixelsOf(SvgScene scene)
    {
        var target = new Frame();
        scene.Image.Read(0, target);
        return target.Pixels;
    }

    /// <summary>SV6: a text's characters changed are read again and repainted, its box following them, with no layout.</summary>
    [Fact]
    public void ATextsCharactersChangedRepaintWithoutLayout()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(
            "<html><head><style>body { margin: 0 }</style></head><body><svg id=\"chart\" width=\"200\" height=\"50\"><text x=\"10\" y=\"30\" font-size=\"16\">ab</text></svg></body></html>");
        Element text = svg.FirstElementChild!;
        Assert.True(view.TryGetSvgBox(text, out var before));
        int pass = view.Layout.Pass;
        ((TextNode)text.FirstChild!).Data = "abcdef";
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal(pass, view.Layout.Pass);
        Assert.True(view.TryGetSvgBox(text, out var after));
        Assert.True(after.Width > before.Width * 2.5f, $"{before.Width} then {after.Width}");
        Assert.Equal(before.X, after.X);
    }

    private const string Sprite = """
        <html><head><style>body { margin: 0 } svg { display: block }</style></head><body>
        <svg width="0" height="0"><defs><symbol id="icon" viewBox="0 0 10 10"><path id="shape" d="M0 0h10v10H0z"></path></symbol></defs></svg>
        <svg id="chart" width="40" height="40" style="color: #cc0000" fill="currentColor"><use href="#icon" width="40" height="40"></use></svg>
        </body></html>
        """;

    /// <summary>SV6: a symbol drawn through a use in another svg takes the use's paint, and a change in the sprite redraws it.</summary>
    [Fact]
    public void ASymbolOfAnotherSvgDrawsThroughAUseAndFollowsItsChanges()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Sprite);
        Assert.Equal(0xCC0000FFu, Pixel(scene, 20, 20));
        document.GetElementById("shape")!.SetAttribute(document.Atoms.Intern("d"), "M0 0h5v10H0z");      // the left half only
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal(0xCC0000FFu, Pixel(scene, 10, 20));
        Assert.Equal(0u, Pixel(scene, 30, 20));
    }

    /// <summary>An event on a use's instance targets the use (SVG 2 §5.6.6's instance root).</summary>
    [Fact]
    public void AHitOnAnInstanceTargetsTheUse()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Sprite);
        view.EnsurePainted();
        Assert.Equal("use", document.Atoms.Name(view.HitTest(20, 20).Element.Tag));
    }

    private const string Clipped = """
        <html><head><style>body { margin: 0 } svg { display: block }</style></head><body>
        <svg id="chart" width="100" height="100"><defs><clipPath id="c"><rect id="window" width="50" height="100"></rect></clipPath></defs>
        <rect id="r" width="100" height="100" fill="#0969da" clip-path="url(#c)"></rect></svg></body></html>
        """;

    /// <summary>SV6: a clip path clips what is drawn and what is hit, and a change of its shapes redraws the clipped element.</summary>
    [Fact]
    public void AClipPathClipsPaintAndHitsAndFollowsItsShapes()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load(Clipped);
        Assert.Equal((0x0969DAFFu, 0u), (Pixel(scene, 25, 50), Pixel(scene, 75, 50)));
        view.EnsurePainted();
        Assert.Equal(("r", "chart"), (document.Atoms.Name(view.HitTest(25, 50).Element.Id), document.Atoms.Name(view.HitTest(75, 50).Element.Id)));
        document.GetElementById("window")!.SetAttribute(KnownAtoms.Width, "100");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Draw(view, svg);
        Assert.Equal(0x0969DAFFu, Pixel(scene, 75, 50));
    }

    /// <summary>SV6: a luminance mask lets white through and black not, and a change of its content redraws the masked element.</summary>
    [Fact]
    public void AMaskLetsItsLuminanceThroughAndFollowsItsContent()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load("""
            <html><head><style>body { margin: 0 } svg { display: block }</style></head><body>
            <svg id="chart" width="100" height="100"><defs><mask id="m" maskUnits="userSpaceOnUse" x="0" y="0" width="100" height="100">
            <rect width="50" height="100" fill="#ffffff"></rect><rect id="dark" x="50" width="50" height="100" fill="#000000"></rect></mask></defs>
            <rect width="100" height="100" fill="#0969da" mask="url(#m)"></rect></svg></body></html>
            """);
        Assert.Equal((0x0969DAFFu, 0u), (Pixel(scene, 25, 50), Pixel(scene, 75, 50)));
        document.GetElementById("dark")!.SetAttribute(document.Atoms.Intern("fill"), "#ffffff");
        view.Update(400, 300);
        Draw(view, svg);
        Assert.Equal(0x0969DAFFu, Pixel(scene, 75, 50));
    }

    /// <summary>SV6: a pattern's tile repeats from its corner in the box's units, and a change of its content redraws what it fills.</summary>
    [Fact]
    public void APatternRepeatsItsTileAndFollowsItsContent()
    {
        (Document document, DocumentView view, Element svg, SvgScene scene) = Load("""
            <html><head><style>body { margin: 0 } svg { display: block }</style></head><body>
            <svg id="chart" width="100" height="100"><defs><pattern id="p" width="0.5" height="0.5">
            <rect id="cell" width="25" height="50" fill="#cf222e"></rect></pattern></defs>
            <rect width="100" height="100" fill="url(#p)"></rect></svg></body></html>
            """);
        Assert.Equal((0xCF222EFFu, 0u, 0xCF222EFFu, 0u), (Pixel(scene, 10, 10), Pixel(scene, 40, 10), Pixel(scene, 60, 90), Pixel(scene, 90, 90)));
        document.GetElementById("cell")!.SetAttribute(document.Atoms.Intern("fill"), "#1a7f37");
        view.Update(400, 300);
        Draw(view, svg);
        Assert.Equal(0x1A7F37FFu, Pixel(scene, 60, 90));
    }

    /// <summary>SV6: a marker drawn at a path's end, turned along it by orient="auto".</summary>
    [Fact]
    public void AMarkerIsDrawnAtTheEndAlongThePath()
    {
        (_, _, _, SvgScene scene) = Load("""
            <html><head><style>body { margin: 0 } svg { display: block }</style></head><body>
            <svg id="chart" width="100" height="100"><defs><marker id="k" markerUnits="userSpaceOnUse" markerWidth="20" markerHeight="10" refX="0" refY="5" orient="auto">
            <rect width="20" height="10" fill="#0969da"></rect></marker></defs>
            <path d="M50 10 L50 50" stroke="#000000" stroke-width="1" marker-end="url(#k)"></path></svg></body></html>
            """);
        // Turned to point down: the marker's 20 px run along y from 50, its 10 px across x from 45.
        Assert.Equal((0x0969DAFFu, 0x0969DAFFu, 0u), (Pixel(scene, 48, 65), Pixel(scene, 52, 65), Pixel(scene, 60, 55)));
    }

    /// <summary>SV6: caps, joins, the miter limit, the fill rule, dashes and the text anchor are CSS properties, inherited, their attributes presentation hints.</summary>
    [Fact]
    public void StrokeAndTextPropertiesComeFromRulesAndAttributes()
    {
        (Document document, _, _, SvgScene scene) = Load("""
            <html><head><style>body { margin: 0 } .d { stroke-dasharray: 4, 2 6; stroke-linecap: round; stroke-linejoin: bevel;
            stroke-miterlimit: 2; fill-rule: evenodd; text-anchor: middle }</style></head><body>
            <svg id="chart" width="100" height="100"><g class="d"><path id="p" d="M0 0L50 50" stroke="#000" stroke-dashoffset="3"></path>
            <path id="q" d="M0 0L50 50" stroke="#000" stroke-linecap="square" stroke-dasharray="none"></path>
            <text id="t" x="50" y="50">A</text></g></svg></body></html>
            """);
        SvgNode Node(string id) => scene.Nodes.First(n => n.Element == document.GetElementById(id));
        SvgNode p = Node("p"), q = Node("q");
        Assert.Equal([4f, 2, 6, 4, 2, 6], p.Dashes);
        Assert.Equal((3f, SvgLineCap.Round, SvgLineJoin.Bevel, 2f, true), (p.DashOffset, p.Cap, p.Join, p.MiterLimit, p.EvenOdd));
        Assert.Null(q.Dashes);
        Assert.Equal(SvgLineCap.Square, q.Cap);
        Assert.Equal(1, Node("t").Anchor);
    }

    [Fact]
    public void MarkerAnglesBisectTheSegmentsAtAVertex()
    {
        var vertices = SvgMarkers.Vertices([SvgVerb.Move, SvgVerb.Line, SvgVerb.Line], [0, 0, 10, 0, 10, 10]);
        Assert.Equal([0f, 45f, 90f], vertices.ConvertAll(v => MathF.Round(v.Angle, 3)));
    }

    [Fact]
    public void NothingChangedDrawsNothing()
    {
        (_, DocumentView view, Element svg, SvgScene scene) = Load(Chart());
        int renders = scene.Renders;
        Draw(view, svg);
        Assert.Equal(renders, scene.Renders);
    }
}

/// <summary>
/// Inline SVG's geometry for script and events (SVG-Plan SV3): each element's <c>getBBox</c>, <c>getCTM</c>,
/// <c>getScreenCTM</c> and client rect against Chromium's on the reference pages, and hit tests that reach shapes.
/// </summary>
[Collection(TextPorts.Collection)]
public class SvgGeometryTests
{
    /// <summary>The element at a reference path, walking into svgs: <c>html:0&gt;body:0&gt;svg:0&gt;g:1</c>.</summary>
    private static Element At(Document document, string path)
    {
        Element element = document.DocumentElement!;
        foreach (string step in path.Split('>').Skip(1))
        {
            string tag = step[..step.IndexOf(':')];
            int index = int.Parse(step[(step.IndexOf(':') + 1)..]);
            Element child = element.FirstElementChild;
            for (int seen = -1; child != null; child = child.NextElementSibling)
            {
                if (string.Equals(document.Atoms.Name(child.Tag), tag, StringComparison.OrdinalIgnoreCase) && ++seen == index)
                    break;
            }
            element = child!;
        }
        return element;
    }

    private static string Differences(string page)
    {
        (DocumentView view, _, _) = ReferencePages.View(page);
        using var reference = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".svg.json")));
        var differences = new List<string>();
        int compared = 0;
        foreach (var entry in reference.RootElement.GetProperty("elements").EnumerateArray())
        {
            string path = entry.GetProperty("path").GetString()!;
            Element element = At(view.Document, path);
            double[] Values(string name) => entry.GetProperty(name).ValueKind == System.Text.Json.JsonValueKind.Array
                ? entry.GetProperty(name).EnumerateArray().Select(v => v.GetDouble()).ToArray() : null;
            void Compare(string what, double[] theirs, double[] ours, double tolerance)
            {
                if (theirs == null)
                    return;                             // not an SVGGraphicsElement (a gradient, a stop): Chromium has none
                compared++;
                if (ours == null || theirs.Zip(ours).Any(p => Math.Abs(p.First - p.Second) > tolerance))
                    differences.Add($"{path} {what}: [{(ours == null ? "none" : string.Join(", ", ours.Select(v => v.ToString("0.###"))))}], Chromium [{string.Join(", ", theirs.Select(v => v.ToString("0.###")))}]");
            }
            // Text's advances differ from Chromium's by up to about 1.2%, and a tspan placed by x or dy at a text's end is a px
            // narrower (Tech-Debt E13), so a box holding text is compared to 1.05 px.
            bool text = HoldsText(element);
            Compare("box", Values("box"), view.TryGetBoundingClientRect(element, out var r) ? [r.X, r.Y, r.Width, r.Height] : null, text ? 1.05 : 0.02);
            Compare("bbox", Values("bbox"), view.TryGetSvgBox(element, out var b) ? [b.X, b.Y, b.Width, b.Height] : null, text ? 1.05 : 0.01);
            Compare("ctm", Values("ctm"), view.TryGetSvgMatrix(element, false, out var c) ? [c.A, c.B, c.C, c.D, c.E, c.F] : null, 0.001);
            Compare("screen", Values("screen"), view.TryGetSvgMatrix(element, true, out var s) ? [s.A, s.B, s.C, s.D, s.E, s.F] : null, 0.001);
        }
        Assert.True(compared > 0);
        return string.Join("\n", differences);
    }

    private static bool HoldsText(Element element)
    {
        if (element.Document.Atoms.Name(element.Tag) is "text" or "tspan")
            return true;
        for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
        {
            if (HoldsText(child))
                return true;
        }
        return false;
    }

    [Theory]
    [InlineData("80-svg-transforms")]
    [InlineData("81-svg-styled")]
    [InlineData("82-svg-chart")]
    [InlineData("86-svg-text-nested")]
    [InlineData("87-svg-use")]
    [InlineData("88-svg-gradients")]
    [InlineData("89-svg-clip")]
    [InlineData("90-svg-mask-pattern")]
    public void GeometryMatchesChromiums(string page)
    {
        string differences = Differences(page);
        Assert.True(differences.Length == 0, differences);
    }

    private const string Shapes = """
        <html><head><style>body { margin: 0 } .moved { transform: translate(20px, 10px) }</style></head><body>
        <div class="moved"><svg id="chart" width="200" height="100" viewBox="0 0 100 50">
        <rect id="fill" x="10" y="10" width="20" height="20" fill="#0969da"></rect>
        <rect id="ring" x="40" y="10" width="20" height="20" fill="none" stroke="#cf222e" stroke-width="4"></rect>
        <rect id="ghost" x="70" y="10" width="20" height="20" fill="#000000" pointer-events="none"></rect>
        <rect id="under" x="70" y="10" width="20" height="20" fill="#1a7f37" style="pointer-events: none"></rect>
        <g transform="rotate(45 20 40)"><rect id="turned" x="15" y="35" width="10" height="10" fill="#8250df"></rect></g>
        <rect id="capture" x="0" y="0" width="100" height="5" fill="none" style="pointer-events: all"></rect>
        </svg></div></body></html>
        """;

    /// <summary>The element hit at a point in the svg's user units (the svg at 20, 10 in the page, its viewBox scaled by 2).</summary>
    private static string HitAt(DocumentView view, float x, float y)
    {
        view.EnsurePainted();
        Element hit = view.HitTest((int)(20 + x * 2), (int)(10 + y * 2)).Element;
        var all = new List<Element>();
        view.ElementsAt((int)(20 + x * 2), (int)(10 + y * 2), all);
        Assert.Same(hit, all.FirstOrDefault());
        return hit == null ? "none" : hit.Id != AtomTable.None ? view.Document.Atoms.Name(hit.Id) : view.Document.Atoms.Name(hit.Tag);
    }

    [Fact]
    public void AClickOnAShapeTargetsIt()
    {
        (_, DocumentView view) = MarkupPage.Load(Shapes, v => v.Layout.Images = new ImageStore());
        Assert.Equal("fill", HitAt(view, 20, 20));
        Assert.Equal("chart", HitAt(view, 5, 45));                  // nothing drawn there: the svg itself
    }

    [Fact]
    public void AStrokeIsHitOnTheStrokeAloneWhenTheFillIsNone()
    {
        (_, DocumentView view) = MarkupPage.Load(Shapes, v => v.Layout.Images = new ImageStore());
        Assert.Equal("ring", HitAt(view, 40.5f, 20));
        Assert.Equal("chart", HitAt(view, 50, 20));                 // the unfilled inside
    }

    [Fact]
    public void PointerEventsNonePassesToWhatIsBelow()
    {
        (_, DocumentView view) = MarkupPage.Load(Shapes, v => v.Layout.Images = new ImageStore());
        Assert.Equal("chart", HitAt(view, 80, 20));                 // both rects there take no events
    }

    [Fact]
    public void AShapeUnderATransformIsHitWhereItIsDrawn()
    {
        (_, DocumentView view) = MarkupPage.Load(Shapes, v => v.Layout.Images = new ImageStore());
        Assert.Equal("turned", HitAt(view, 20, 40));
        Assert.Equal("turned", HitAt(view, 20, 46));                // the rotated corner, below the unrotated box
        Assert.Equal("chart", HitAt(view, 16, 36));                 // the unrotated box's corner, cut off by the turn
    }

    [Fact]
    public void PointerEventsAllHitsAnUnpaintedShape()
    {
        (_, DocumentView view) = MarkupPage.Load(Shapes, v => v.Layout.Images = new ImageStore());
        Assert.Equal("capture", HitAt(view, 50, 2));
    }

    /// <summary>The pointer over a shape hovers it and its groups, so their <c>:hover</c> rules apply (Interaction-Plan U3.1).</summary>
    [Fact]
    public void ThePointerOverAShapeHoversIt()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shapes, v => v.Layout.Images = new ImageStore());
        view.EnsurePainted();
        var interaction = new Interaction(view, view.Style);
        interaction.PointerMove(20 + 20 * 2, 10 + 40 * 2);
        Element turned = At(document, "html:0>body:0>div:0>svg:0>g:0>rect:0");
        Assert.Equal("turned", document.Atoms.Name(turned.Id));
        Assert.True(turned.State.HasFlag(ElementState.Hover));
        Assert.True(((Element)turned.Parent!).State.HasFlag(ElementState.Hover));
        Assert.False(((Element)turned.Parent!).PreviousElementSibling!.State.HasFlag(ElementState.Hover));
    }
}
