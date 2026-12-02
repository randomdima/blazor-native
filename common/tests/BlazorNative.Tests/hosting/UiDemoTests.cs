using BlazorNative.Components;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// 4-apps/uidemo/UiDemo's tab panel and its examples, driven by pointer and keyboard as a person would. Some run at device pixel
/// ratios 2 and 1.5 too (HiDPI-Plan.md H2): the pointer in device px, what the page sees and does in CSS px.
/// </summary>
[Collection(TextPorts.Collection)]
public class UiDemoTests
{
    internal sealed class Demo : IDisposable
    {
        public readonly Document Document;
        public readonly DocumentView View;
        public readonly DomRenderer Razor;
        public readonly Interaction Interaction;
        /// <summary>The viewport in device px: the CSS size asked for times <see cref="Ratio"/>.</summary>
        public readonly int Width, Height;
        public readonly float Ratio;
        private long _now;

        public Demo(int width = 1280, int height = 800, float ratio = 1)
        {
            (Width, Height) = App.UiPage.DeviceSize((width, height), ratio);
            Ratio = ratio;
            (Document, View) = HitTestTests.Page(UiDemo.DemoShell.Html, view =>
            {
                view.Animations.Clock = () => _now;
                view.DeviceScale = ratio;
            });
            Interaction = new Interaction(View, View.Style);
            Razor = new DomRenderer(Document) { Interaction = Interaction };
            Razor.AddComponentAsync<UiDemo.DemoRoot>(Document.GetElementById("app")).GetAwaiter().GetResult();
            View.Update(Width, Height);
        }

        public Element Id(string id) => Document.GetElementById(id) ?? throw new InvalidOperationException($"no #{id}");

        public IEnumerable<Element> Class(string name)
            => StyleTests.Elements(Document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass(name));

        public string Text(string id) => Id(id).TextContent;

        /// <summary>Clicks the element's centre once what moves it (a toast sliding in) has settled.</summary>
        public void Click(Element element)
        {
            _now += 1000;
            View.Update(Width, Height);
            (int x, int y) = Centre(element);
            Interaction.PointerMove(x, y);
            Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            Interaction.PointerUp(Interaction.PrimaryButton, x, y);
            Frame();
        }

        /// <summary>The element's centre in the viewport, in device pixels.</summary>
        /// <remarks>Layout boxes are unscrolled: the offsets of the scrollers around the element are taken off.</remarks>
        public (int X, int Y) Centre(Element element)
        {
            Layout.LayoutRect box = View.Layout.BoxOf(element);
            int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
            for (Element a = element.Parent as Element; a != null; a = a.Parent as Element)
            {
                (int sx, int sy) = View.Scroll.Offset(a);
                x -= sx;
                y -= sy;
            }
            return (x, y);
        }

        /// <summary>A frame as the host draws one: the frame callbacks, then the update.</summary>
        public void Frame()
        {
            Razor.Pump();
            View.Update(Width, Height);
        }

        /// <summary>Lets transitions and animations finish.</summary>
        public void Settle() => Advance(1000);

        public void Advance(int milliseconds)
        {
            _now += milliseconds;
            Frame();
        }

        /// <summary>A computed value as Chromium serialises it.</summary>
        public string Css(string id, CssProperty property)
        {
            Element element = Id(id);
            return ChromiumFormat.Serialize(property, element.Style![property], element.Style, false, Document.Atoms);
        }

        public Diagnostics Diagnostics => View.Layout.Diagnostics;

        /// <summary>One of the engine's own lengths in CSS px, in device px.</summary>
        public int Device(int css) => Layout.LayoutUnits.DevicePixels(css, Ratio);

        /// <summary>The element's bounding client rect, as the page measures it: CSS px.</summary>
        public (float X, float Y, float Width, float Height) Rect(Element element)
        {
            Assert.True(View.TryGetBoundingClientRect(element, out var rect));
            return rect;
        }

        public void Press(UiKey key, int text = 0)
        {
            Interaction.KeyDown(key, UiModifiers.None, text);
            Interaction.KeyUp(key, UiModifiers.None);
        }

        public void Type(Element field, string text)
        {
            Interaction.Focus(field, visible: true);
            foreach (char c in text)
                Interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
        }

        public void Dispose() => ((IDisposable)Razor).Dispose();
    }

    private static IEnumerable<Element> Children(Element parent)
    {
        for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            yield return child;
    }

    [Fact]
    public void TheStyleSheetHasOnlyWhatTheEngineKnows()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(UiDemo.DemoShell.Html, "uidemo.html", atoms, diagnostics)!;
        Element style = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Single(e => e.Tag == KnownAtoms.Style);
        CssStyleSheet.Parse(((TextNode)style.FirstChild!).Data, "uidemo.html", CssOrigin.Author, atoms, diagnostics);
        Assert.True(diagnostics.Count == 0, string.Join("\n", Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i])));
    }

    [Fact]
    public void TabsSwitchByPointerArrowsAndDigits()
    {
        using var demo = new Demo();
        Assert.NotNull(demo.Document.GetElementById("page-dashboard"));
        demo.Click(demo.Id("tab-form"));
        Assert.NotNull(demo.Document.GetElementById("page-form"));
        Assert.Null(demo.Document.GetElementById("page-dashboard"));
        Assert.Equal("Form", demo.Text("current"));
        Assert.Equal("UI demo: Form", demo.Razor.Window.Title);
        Assert.True(demo.Id("tab-form").HasClass("active"));

        demo.Interaction.Focus(demo.Id("tabs"), visible: true);
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-data"));
        demo.Press(UiKey.Other, '6');
        Assert.NotNull(demo.Document.GetElementById("page-scroll"));
        demo.Press(UiKey.Other, '7');
        Assert.NotNull(demo.Document.GetElementById("page-tests"));
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-dashboard"));
        demo.Press(UiKey.End);
        Assert.Equal("Tests", demo.Text("current"));
    }

    private static readonly string[] Scenarios = ["list", "restyle", "selectors", "animations", "paint", "flex", "text", "positioned", "matrix", "pointer"];

    /// <summary>The figure of a costs line (<c>cost-restyled</c>: "2,041 restyled") as a number.</summary>
    private static int Figure(Demo demo, string id) => int.Parse(demo.Text(id).Split(' ')[0].Replace(",", ""));

    [Fact]
    public void TheTestsTabBuildsOnlyTheChosenScenarioAndEachRendersWithoutDiagnostics()
    {
        using var demo = new Demo();
        Assert.Equal(0, demo.Diagnostics.Count);
        demo.Click(demo.Id("tab-tests"));
        Assert.Equal(Scenarios.Length, demo.Class("scenario").Count());
        Assert.Equal(10_000, demo.Class("row").Count());
        foreach (string scenario in Scenarios.Skip(1).Append("list"))
        {
            demo.Click(demo.Id("scenario-" + scenario));
            demo.Frame();                                           // the figures come a frame after the change's
            Assert.NotNull(demo.Document.GetElementById("test-" + scenario));
            Assert.Single(demo.Class("scenariobody"));
            Assert.True(demo.Id("scenario-" + scenario).HasClass("on"));
            Assert.StartsWith("opened ", demo.Text("cost-change"));
            Assert.Contains("block layouts", demo.Text("cost-laidout"));
            Assert.True(demo.Diagnostics.Count == 0, string.Join("\n", demo.Diagnostics));
            if (scenario != "list")
                Assert.Empty(demo.Class("row"));
        }
    }

    [Fact]
    public void TheLargeListAppendsAndHighlightsAndShowsWhatEachCost()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("list-append"));
        demo.Frame();
        Assert.Equal(11_000, demo.Class("row").Count());
        Assert.Equal("11,000 rows", demo.Text("list-count"));
        Assert.Equal("appended 1,000 rows", demo.Text("cost-change"));
        Assert.True(Figure(demo, "cost-laidout") >= 11_000, demo.Text("cost-laidout"));

        demo.Click(demo.Id("list-highlight"));
        demo.Frame();
        Assert.True(demo.Class("row").ElementAt(1).HasClass("hot"));
        Assert.Equal("not laid out", demo.Text("cost-laidout"));
        Assert.InRange(Figure(demo, "cost-restyled"), 1, 4);        // the row, and the buttons the pointer left and pressed
        Assert.True(Figure(demo, "cost-painted") < 1_000, demo.Text("cost-painted"));   // only what the scroller shows
    }

    [Fact]
    public void ARestyleReachesTheSubtreeOnlyForAClassAnAncestorsSelectorTests()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-restyle"));
        demo.Click(demo.Id("restyle-ancestor"));
        demo.Frame();
        Assert.True(demo.Id("reach").HasClass("lit"));
        Assert.True(Figure(demo, "cost-restyled") >= 2_000, demo.Text("cost-restyled"));
        demo.Click(demo.Id("restyle-own"));
        demo.Frame();
        Assert.True(demo.Id("reach").HasClass("framed"));
        Assert.InRange(Figure(demo, "cost-restyled"), 1, 4);

        Layout.LayoutRect cell = demo.View.Layout.BoxOf(demo.Class("cell").ElementAt(70));
        demo.Interaction.PointerMove((cell.X + cell.Width / 2) / 64, (cell.Y + cell.Height / 2) / 64);
        demo.Frame();
        demo.Frame();
        Assert.Equal("hovered a cell (.cell:hover)", demo.Text("cost-change"));
        Assert.InRange(Figure(demo, "cost-restyled"), 1, 3);
    }

    [Fact]
    public void StructuralSelectorsFollowInsertsAndMarks()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-selectors"));
        Assert.Equal("700", demo.Css("zitem-1", CssProperty.FontWeight));
        Assert.Equal("rgb(241, 245, 249)", demo.Css("zitem-1", CssProperty.BackgroundColor));
        demo.Click(demo.Id("sel-top"));
        Assert.Equal("zitem-13", demo.Id("zebra").FirstElementChild!.GetAttribute(demo.Document.Atoms.Intern("id")));
        Assert.Equal("700", demo.Css("zitem-13", CssProperty.FontWeight));
        Assert.Equal("400", demo.Css("zitem-1", CssProperty.FontWeight));
        Assert.Equal("rgba(0, 0, 0, 0)", demo.Css("zitem-1", CssProperty.BackgroundColor));

        demo.Click(demo.Id("sel-mark"));                                // the third is item 2 now
        Assert.True(demo.Id("zitem-2").HasClass("mark"));
        Assert.Equal("rgb(245, 158, 11)", demo.Css("zitem-3", CssProperty.BorderLeftColor));
        Assert.Equal("rgb(180, 83, 9)", demo.Css("zitem-5", CssProperty.Color));
        Assert.Equal("rgb(17, 24, 39)", demo.Css("zitem-1", CssProperty.Color));
    }

    [Fact]
    public void ChildrenFollowAnAnimatedParentAndTheGradientAnimates()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-animations"));
        string tint = demo.Css("tint", CssProperty.Color), ring = demo.Css("ring", CssProperty.BorderTopColor);
        demo.Click(demo.Id("anim-play"));
        Assert.True(demo.Id("stage").HasClass("play"));
        demo.Advance(700);
        Assert.NotEqual(tint, demo.Css("tint", CssProperty.Color));
        Assert.Equal(demo.Css("tint", CssProperty.Color), demo.Css("tintchild", CssProperty.Color));                   // S52
        Assert.NotEqual(ring, demo.Css("ring", CssProperty.BorderTopColor));
        Assert.Equal(demo.Css("ring", CssProperty.BorderTopColor), demo.Css("ringchild", CssProperty.BorderTopColor));  // S54
        Assert.Equal(CssValueKind.LinearGradient, demo.Id("sweep").Style![CssProperty.BackgroundImage].Kind);
        Assert.NotEqual("none", demo.Css("stepped", CssProperty.Transform));
    }

    [Fact]
    public void PaintFeaturesRepaintWithoutALayoutAndTheHeaderSticks()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-paint"));
        demo.Click(demo.Id("paint-turn"));
        demo.Frame();
        Assert.True(demo.Id("turned").HasClass("turned"));
        Assert.Equal("turned two boxes (transform)", demo.Text("cost-change"));
        Assert.Equal("not laid out", demo.Text("cost-laidout"));

        Element box = demo.Id("stickybox");
        Layout.LayoutRect rect = demo.View.Layout.BoxOf(box);
        int x = (rect.X + rect.Width / 2) / 64, y = (rect.Y + rect.Height / 2) / 64;
        demo.Interaction.PointerMove(x, y);
        demo.Interaction.Wheel(0, 3, x, y);
        demo.Frame();
        Assert.True(demo.View.Scroll.Offset(box).Y > 0);
        Assert.True(demo.View.TryGetClientRect(box, out Layout.LayoutRect scroller));
        Assert.True(demo.View.TryGetClientRect(demo.Id("stickyhead"), out Layout.LayoutRect head));
        Assert.Equal(scroller.Y + 64, head.Y);                         // under the 1 px border, however far it scrolled
    }

    [Fact]
    public void NestedFlexMeasuresAgainWhenTextDeepInsideGrows()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-flex"));
        Layout.LayoutRect leaf = demo.View.Layout.BoxOf(demo.Id("fxleaf")), outer = demo.View.Layout.BoxOf(demo.Id("fxouter"));
        demo.Click(demo.Id("flex-longer"));
        demo.Click(demo.Id("flex-longer"));
        demo.Frame();
        Layout.LayoutRect longer = demo.View.Layout.BoxOf(demo.Id("fxleaf"));
        Assert.True(longer.Width > leaf.Width || longer.Height > leaf.Height);
        Assert.Equal(outer.Width, demo.View.Layout.BoxOf(demo.Id("fxouter")).Width);
        string[] laidOut = demo.Text("cost-laidout").Replace(",", "").Split(' ');      // "N block layouts, M boxes"
        // Bounded by P6's memo (unmemoised, about 170 layouts a block box here) and S59's sizing layouts (221 before them, of 192 boxes).
        Assert.True(int.Parse(laidOut[0]) <= int.Parse(laidOut[3]), demo.Text("cost-laidout"));
    }

    [Fact]
    public void RichTextBreaksIntoMoreLinesWhenNarrower()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-text"));
        Layout.LayoutRect wide = demo.View.Layout.BoxOf(demo.Id("richtext"));
        demo.Click(demo.Id("text-w-narrow"));
        Layout.LayoutRect narrow = demo.View.Layout.BoxOf(demo.Id("richtext"));
        Assert.Equal(320 * 64, narrow.Width);
        Assert.True(narrow.Height > wide.Height * 2);
    }

    [Fact]
    public void PositionedBoxesTakeTheirPercentagesFromTheContainer()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-positioned"));
        foreach (int width in new[] { 480, 600 })
        {
            if (width != 480)
                demo.Click(demo.Id("pos-" + width));
            Layout.LayoutRect box = demo.View.Layout.BoxOf(demo.Id("posbox"));
            int left = box.X + 64, top = box.Y + 64, inner = box.Width - 2 * 64, height = box.Height - 2 * 64;   // the padding box, inside 1 px borders
            Assert.Equal(width * 64, box.Width);
            Layout.LayoutRect percent = demo.View.Layout.BoxOf(demo.Id("pos-percent"));
            Assert.InRange(percent.Width, inner / 2 - 1, inner / 2 + 1);
            Assert.InRange(percent.X - left, 20 * 64 + inner / 10 - 1, 20 * 64 + inner / 10 + 1);
            Layout.LayoutRect centred = demo.View.Layout.BoxOf(demo.Id("pos-centred"));
            Assert.InRange(centred.X - left, (inner - centred.Width) / 2 - 1, (inner - centred.Width) / 2 + 1);
            Layout.LayoutRect middle = demo.View.Layout.BoxOf(demo.Id("pos-middle"));
            Assert.InRange(middle.Y - top, (height - middle.Height) / 2 - 1, (height - middle.Height) / 2 + 1);
            Assert.Equal(height - (98 + 10) * 64, demo.View.Layout.BoxOf(demo.Id("pos-stretched")).Height);
        }
    }

    /// <summary>The Razor line's figures ("3 components rendered, 4 DOM edits, 2,048 B") as numbers.</summary>
    private static (int Components, int Edits) RazorFigures(Demo demo)
    {
        string[] words = demo.Text("cost-rendered").Replace(",", "").Split(' ');
        return (int.Parse(words[0]), int.Parse(words[3]));
    }

    private static void Retype(Demo demo, Element field, string text)
    {
        demo.Interaction.Focus(field, visible: true);
        demo.Press(UiKey.End);
        while (field.Control.Value.Length > 0)
            demo.Press(UiKey.Backspace);
        demo.Type(field, text);
    }

    /// <summary>Retypes a field and commits it by Enter: its change, on which a size field rebuilds.</summary>
    private static void Commit(Demo demo, Element field, string text)
    {
        Retype(demo, field, text);
        demo.Press(UiKey.Enter);
        demo.Frame();
    }

    [Fact]
    public void TheInputMatrixTotalsWhatIsTypedAndLeavesOutWhatIsNotANumber()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-matrix"));
        Assert.Equal(20 * 10, demo.Class("mcell").Count());
        Assert.Equal("0", demo.Text("matrix-total"));

        demo.Type(demo.Id("m-0-0"), "5");
        demo.Type(demo.Id("m-1-0"), "2.5");
        demo.Type(demo.Id("m-1-3"), "-1e1");
        Assert.Equal("-2.5", demo.Text("matrix-total"));
        Assert.Equal("7.5", demo.Class("mhead").Single().FirstElementChild!.NextElementSibling!.TextContent);   // the first column's
        Assert.Equal("-7.5", demo.Class("mrowtotal").ElementAt(1).TextContent);

        demo.Type(demo.Id("m-2-2"), "1,5");                     // a group separator is not invariant input
        Assert.True(demo.Id("m-2-2").HasClass("invalid"));
        Assert.Equal("1", demo.Text("matrix-invalid"));
        Assert.Equal("-2.5", demo.Text("matrix-total"));
        demo.Press(UiKey.Backspace);
        demo.Press(UiKey.Backspace);
        Assert.False(demo.Id("m-2-2").HasClass("invalid"));
        Assert.Equal("0", demo.Text("matrix-invalid"));
        Assert.Equal("-1.5", demo.Text("matrix-total"));

        demo.Click(demo.Id("matrix-random"));
        Assert.Equal(demo.Class("mcell").Sum(cell => int.Parse(cell.Control.Value)).ToString("N0", System.Globalization.CultureInfo.InvariantCulture), demo.Text("matrix-total"));
        demo.Click(demo.Id("matrix-clear"));
        Assert.All(demo.Class("mcell"), cell => Assert.Equal("", cell.Control.Value));
        Assert.Equal("0", demo.Text("matrix-total"));
    }

    [Fact]
    public void TheInputMatrixRebuildsWhenASizeIsCommittedAndAKeystrokeRendersOnlyTheTotalsAtAnySize()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-matrix"));
        Assert.Null(demo.Document.GetElementById("matrix-build"));
        Element rows = demo.Id("matrix-rows"), columns = demo.Id("matrix-columns");
        Retype(demo, rows, "30");
        demo.Frame();
        Assert.Equal(20 * 10, demo.Class("mcell").Count());            // typing builds nothing
        demo.Press(UiKey.Enter);
        demo.Frame();
        Assert.Equal(30 * 10, demo.Class("mcell").Count());
        Retype(demo, columns, "40");
        demo.Interaction.Focus(null, visible: false);                 // leaving the field commits it too
        demo.Frame();
        Assert.Equal(30 * 40, demo.Class("mcell").Count());
        Assert.Equal(30, demo.Class("mrowtotal").Count());

        demo.Type(demo.Id("m-0-0"), "5");
        foreach ((Element field, string text) in new[] { (rows, "0"), (rows, "1000001"), (rows, "2.5"), (rows, "-3"), (rows, "1,000"), (rows, "x"), (columns, "101"), (columns, "0") })
        {
            Commit(demo, field, text);
            Assert.True(field.HasClass("invalid"), text);
            Assert.Equal(30 * 40, demo.Class("mcell").Count());
            Commit(demo, field, field == rows ? "30" : "40");          // the same size: valid again, nothing rebuilt
            Assert.False(field.HasClass("invalid"), text);
        }
        Assert.Equal("5", demo.Text("matrix-total"));                 // never rebuilt

        Commit(demo, rows, "100");
        Commit(demo, columns, "100");
        demo.Frame();
        Assert.Equal(10_000, demo.Class("mcell").Count());
        Assert.Equal("built 100 × 100 = 10,000 inputs", demo.Text("cost-change"));
        Assert.True(RazorFigures(demo).Components >= 300, demo.Text("cost-rendered"));          // rows, their totals, the columns' totals
        demo.Click(demo.Id("matrix-random"));

        demo.Type(demo.Id("m-50-50"), "7");
        demo.Frame();
        demo.Frame();
        Assert.Equal("typed in row 51, column 51", demo.Text("cost-change"));
        (int components, int edits) = RazorFigures(demo);
        Assert.InRange(components, 1, 4);                         // the row's, the column's and the whole total, and the count
        Assert.InRange(edits, 1, 4);
        Assert.InRange(Figure(demo, "cost-restyled"), 0, 4);
        demo.Type(demo.Id("m-50-50"), "x");                         // turns invalid: its row renders and diffs its 100 cells
        demo.Frame();
        demo.Frame();
        Assert.True(demo.Id("m-50-50").HasClass("invalid"));
        (components, edits) = RazorFigures(demo);
        Assert.InRange(components, 2, 6);
        Assert.InRange(edits, 1, 8);                                // not one per cell: the cells' handlers are kept across renders
        Assert.InRange(Figure(demo, "cost-restyled"), 1, 4);
    }

    private static Paint.Affine Matrix(Element element)
        => element.Style![CssProperty.Transform].Data is TransformList list
            ? Paint.Affine.Of(list, [CssValue.Length(0, CssUnit.Px), CssValue.Length(0, CssUnit.Px)], 0, 0, 0, 0) : Paint.Affine.Identity;

    /// <summary>The zone's centre in the viewport, and as px from the field's top left.</summary>
    private static ((int X, int Y) Viewport, (double X, double Y) InField) Zone(Demo demo, int column, int row)
    {
        Layout.LayoutRect field = demo.View.Layout.BoxOf(demo.Id("ptrfield"));
        (double x, double y) = ((column + 0.5) / UiDemo.TestPointer.ZoneColumns * field.Width / 64, (row + 0.5) / UiDemo.TestPointer.ZoneRows * field.Height / 64);
        (int fx, int fy) = demo.Centre(demo.Id("ptrfield"));
        return ((fx - field.Width / 128 + (int)x, fy - field.Height / 128 + (int)y), (x, y));
    }

    /// <summary>Each arrow's turn in degrees, as computed: its transform's angle (none for an arrow at rest).</summary>
    private static double Turn(Element arrow)
    {
        Paint.Affine m = Matrix(arrow);
        Assert.InRange(Math.Sqrt(m.A * m.A + m.B * m.B), 0.999, 1.001);                         // turned only: the grid scales
        return Math.Atan2(m.B, m.A) * 180 / Math.PI;
    }

    /// <summary>
    /// Asserts that the arrows at the grid's corners turn toward the point (device px from the field's top left) from where
    /// they show: their cells' middles scaled and moved by the grid's transform.
    /// </summary>
    private static void AssertCornersPointAt(Demo demo, (double X, double Y) cursor)
    {
        Paint.Affine fit = Matrix(demo.Id("ptrgrid"));
        List<Element> rows = demo.Class("ptrrow").ToList();
        int columns = Children(rows[0]).Count();
        foreach ((int r, int c) in new[] { (0, 0), (0, columns - 1), (rows.Count - 1, 0), (rows.Count - 1, Children(rows[^1]).Count() - 1) })
        {
            Element arrow = Children(rows[r]).ElementAt(c);
            double cell = UiDemo.TestPointer.ArrowLayoutLength * demo.Ratio;
            double shownX = fit.E + fit.A * (c + 0.5) * cell, shownY = fit.F + fit.A * (r + 0.5) * cell;
            double expected = Math.Atan2(cursor.Y - shownY, cursor.X - shownX) * 180 / Math.PI, turned = Turn(arrow);
            Assert.True(Math.Abs(turned - expected) <= 0.2, $"arrow ({r}, {c}) turned {turned:0.##}°, toward the cursor {expected:0.##}°");
        }
    }

    [Fact]
    public void PointerMovesTurnTheArrowsByPureCssOrInlineStylesWithoutALayout()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-pointer"));
        Element area = demo.Id("ptrarea");
        List<Element> arrows = demo.Class("ptrarrow").ToList();
        Assert.Equal(240, arrows.Count);
        Assert.Equal(UiDemo.TestPointer.ZoneColumns * UiDemo.TestPointer.ZoneRows, demo.Class("pz").Count());
        Assert.True(demo.Diagnostics.Count == 0, string.Join("\n", demo.Diagnostics));
        string background = demo.Css("ptrarea", CssProperty.BackgroundColor);
        string Style(Element e) => e.GetAttribute(demo.Document.Atoms.Intern("style")) ?? "";
        Assert.Equal("", Style(area));
        Assert.All(arrows, arrow => Assert.StartsWith("--x: ", Style(arrow)));                    // its own middle, set once
        Assert.InRange(Matrix(demo.Id("ptrgrid")).A, 0.1, 2);                                    // the field's one scale

        // Pure CSS: the hovered zone sets the cursor, its centre, on the field; each arrow turns toward it by atan2().
        demo.Interaction.PointerMove(Zone(demo, 3, UiDemo.TestPointer.ZoneRows - 2).Viewport.X, Zone(demo, 3, UiDemo.TestPointer.ZoneRows - 2).Viewport.Y);
        demo.Frame();
        ((int x, int y), (double X, double Y) cursor) = Zone(demo, UiDemo.TestPointer.ZoneColumns - 5, 1);
        demo.Interaction.PointerMove(x, y);
        demo.Frame();
        demo.Frame();
        Assert.Equal("moved the pointer: pure CSS", demo.Text("cost-change"));
        Assert.Equal("not laid out", demo.Text("cost-laidout"));
        Assert.True(Figure(demo, "cost-restyled") >= arrows.Count, demo.Text("cost-restyled"));   // every arrow, from the field's --zx and --zy
        Assert.Equal((0, 0), RazorFigures(demo));                                                  // the handler only measures
        Assert.Equal("", Style(area));
        AssertCornersPointAt(demo, cursor);
        Layout.LayoutRect field = demo.View.Layout.BoxOf(demo.Id("ptrfield"));
        Paint.Affine dot = Matrix(demo.Id("ptrdot"));
        Assert.InRange(dot.E - (cursor.X - field.Width / 128.0), -0.01, 0.01);                      // from the centre to the cursor
        Assert.InRange(dot.F - (cursor.Y - field.Height / 128.0), -0.01, 0.01);
        Assert.Equal(background, demo.Css("ptrarea", CssProperty.BackgroundColor));                // no colour follows the cursor

        (x, y) = Zone(demo, UiDemo.TestPointer.ZoneColumns - 5, 1).Viewport;                   // where it is now: the figures above may have moved it
        demo.Interaction.PointerMove(x, y);
        demo.Frame();
        Style.ComputedStyle before = arrows[0].Style!;
        demo.Interaction.PointerMove(x + 1, y);                                                 // within the zone: nothing restyled
        Assert.NotEqual(ViewChange.LaidOut, demo.View.Update(demo.Width, demo.Height));
        Assert.Same(before, arrows[0].Style);
        demo.Interaction.PointerMove(4, 4);                                                     // leaving resets
        demo.Frame();
        demo.Frame();
        Assert.Equal("the pointer left: pure CSS reset", demo.Text("cost-change"));
        Assert.Equal((0, 0), RazorFigures(demo));
        Assert.All(arrows, arrow => Assert.True(arrow.Style![CssProperty.Transform].IsKeyword(CssKeywords.None)));
        Assert.True(Matrix(demo.Id("ptrdot")).IsIdentity);
        demo.Interaction.Focus(area, visible: true);
        demo.Press(UiKey.ArrowRight);                                                           // CSS cannot see a cursor only C# knows
        demo.Frame();
        Assert.All(arrows, arrow => Assert.True(arrow.Style![CssProperty.Transform].IsKeyword(CssKeywords.None)));

        demo.Click(demo.Id("ptr-inline"));
        Assert.Empty(demo.Class("pz"));
        (x, y) = demo.Centre(area);
        demo.Interaction.PointerMove(x, y);
        demo.Frame();
        demo.Interaction.PointerMove(x + 1, y);
        demo.Frame();
        demo.Frame();
        Assert.Equal("moved the pointer: inline styles", demo.Text("cost-change"));
        Assert.Equal("not laid out", demo.Text("cost-laidout"));
        (int components, int edits) = RazorFigures(demo);
        Assert.Equal(2, components);                                                             // the area and its field
        Assert.True(edits > arrows.Count / 2, demo.Text("cost-rendered"));
        // Just right of the centre: the middle row's first arrow points right, its last one left.
        double Angle(Element arrow) => double.Parse(Style(arrow).Split('(', 'd')[^2], System.Globalization.CultureInfo.InvariantCulture);
        List<Element> rows = demo.Class("ptrrow").ToList();
        Element left = rows[rows.Count / 2].FirstElementChild!, right = Children(rows[rows.Count / 2]).Last();
        Assert.InRange(Angle(left), -15, 15);
        Assert.True(Math.Abs(Angle(right)) > 165, Style(right));
        Assert.NotEqual(Matrix(left), Matrix(right));
        Assert.DoesNotContain("--x", Style(left));

        demo.Interaction.PointerMove(4, 4);                                                     // leaving resets
        Assert.Equal("--dx: 0px; --dy: 0px", Style(area));
        Assert.Equal("transform: rotate(0deg)", Style(left));

        demo.Click(demo.Id("ptr-css"));                                                         // and back: the zones again, the arrows at rest
        Assert.Equal(UiDemo.TestPointer.ZoneColumns * UiDemo.TestPointer.ZoneRows, demo.Class("pz").Count());
        Assert.Equal("", Style(area));
        Assert.All(arrows, arrow => Assert.True(arrow.Style![CssProperty.Transform].IsKeyword(CssKeywords.None)));
    }

    /// <summary>
    /// Inline styles (Performance-Plan.md P21): Razor formats every arrow's turn anew on each move, and once a point's
    /// texts have been seen, a move back to it parses no style attribute; with the texts shared, style allocates at most
    /// half of what it did parsing each one (a third, measured: most arrows' styles are still computed, as the area's
    /// custom properties change with the cursor).
    /// </summary>
    [Fact]
    public void AnInlineMoveToAPointSeenBeforeParsesNoStyleAttribute()
    {
        var bytes = new long[2];
        foreach (bool shared in new[] { false, true })
        {
            using var demo = new Demo();
            Style.StyleEngine engine = demo.View.Style;
            engine.UseStyleAttributeCache = shared;
            demo.Click(demo.Id("tab-tests"));
            demo.Click(demo.Id("scenario-pointer"));
            demo.Click(demo.Id("ptr-inline"));
            (int x, int y) = demo.Centre(demo.Id("ptrarea"));
            for (int warm = 0; warm < 2; warm++)
            {
                Move(x - 40);
                Move(x + 40);
            }
            Style.StylePhases before = engine.Phases;
            int found = engine.StyleAttributesShared;
            long allocated = Move(x - 40);
            int parsed = (engine.Phases - before).AttributeParsing.Count, arrows = demo.Class("ptrarrow").Count();
            if (shared)
            {
                Assert.Equal(0, parsed);
                Assert.True(engine.StyleAttributesShared - found > arrows / 2, $"{engine.StyleAttributesShared - found} of {arrows} arrows' texts shared");
            }
            else
            {
                Assert.True(parsed > arrows / 2, $"{parsed} of {arrows} arrows' texts parsed");
            }
            bytes[shared ? 1 : 0] = allocated;

            long Move(int toX)
            {
                demo.Interaction.PointerMove(toX, y);
                demo.Frame();
                long style = demo.View.StyleBytes;
                demo.Frame();
                return style + demo.View.StyleBytes;
            }
        }
        Assert.True(bytes[1] * 2 <= bytes[0], $"style allocated {bytes[1]:N0} B a move sharing texts, {bytes[0]:N0} B parsing each");
    }

    /// <summary>
    /// Pure CSS (Performance-Plan.md P19): a move to another zone restyles every arrow, which turns by var()s inside
    /// atan2(). Typed, each arrow evaluates its transform without text, its ::after keeps its style, and style allocates
    /// at most 560 B an arrow (492 B measured since Tech-Debt S60, 668 B before): a layer of custom properties over its
    /// row's (48 B), its style, groups array and transform group (304 B) and its transform (136 B). As text 1,381 B,
    /// since moves between two zones bring back texts whose parse is kept; at 100,000 arrows every text is new, about
    /// 9 KB an arrow (P17). Per arrow, not per element restyled: until P20 a zone change restyled every later zone too.
    /// </summary>
    [Fact]
    public void APureCssMoveAllocatesWithinItsBoundPerArrow()
    {
        var perArrow = new long[2];
        foreach (bool typed in new[] { false, true })
        {
            using var demo = new Demo();
            Style.StyleEngine engine = demo.View.Style;
            engine.UseTypedSubstitution = typed;
            demo.Click(demo.Id("tab-tests"));
            demo.Click(demo.Id("scenario-pointer"));
            Element arrow = demo.Class("ptrarrow").First();
            for (int warm = 0; warm < 2; warm++)
            {
                Move(2, 1);
                Move(UiDemo.TestPointer.ZoneColumns - 3, UiDemo.TestPointer.ZoneRows - 2);
            }
            Style.ComputedStyle after = arrow.AfterStyle!;
            int substituted = engine.TypedSubstitutions;
            (long bytes, int restyled) = Move(2, 1);
            Assert.True(restyled >= demo.Class("ptrarrow").Count(), $"{restyled} restyled");
            Assert.Equal(typed, engine.TypedSubstitutions - substituted >= demo.Class("ptrarrow").Count());
            if (typed)
                Assert.Same(after, arrow.AfterStyle);
            perArrow[typed ? 1 : 0] = bytes / demo.Class("ptrarrow").Count();

            (long Bytes, int Restyled) Move(int column, int row)
            {
                (int x, int y) = Zone(demo, column, row).Viewport;
                demo.Interaction.PointerMove(x, y);
                demo.Frame();
                (long bytes, int restyled) = (demo.View.StyleBytes, demo.View.ElementsRestyled);
                demo.Frame();
                return (bytes + demo.View.StyleBytes, restyled + demo.View.ElementsRestyled);
            }
        }
        Assert.True(perArrow[1] <= 560, $"style allocated {perArrow[1]:N0} B an arrow typed, {perArrow[0]:N0} B as text");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void TheArrowCountRebuildsTheFieldToFitTheAreaAndMovesStillLayNothingOut(float ratio)
    {
        using var demo = new Demo(800, 600, ratio);
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-pointer"));
        Element count = demo.Id("ptr-count"), area = demo.Id("ptrarea");
        Retype(demo, count, "1999");
        demo.Frame();
        Assert.Equal(240, demo.Class("ptrarrow").Count());                 // typing builds nothing
        demo.Press(UiKey.Enter);
        demo.Frame();
        demo.Frame();
        Assert.Equal(1999, demo.Class("ptrarrow").Count());
        Assert.StartsWith("built 1,999 arrows", demo.Text("cost-change"));
        Assert.True(demo.Diagnostics.Count == 0, string.Join("\n", demo.Diagnostics));

        // The grid laid out at the arrows' own size, each arrow in a cell of that side on whole pixels, which snapping leaves
        // where they are; one transform scales it to square cells and centres it, short of the field by under a cell each way.
        // The page measures the field in CSS px and writes the grid's style in CSS px, which style zooms: in layout's device
        // units a cell is the ratio times as long.
        Element field = demo.Id("ptrfield"), grid = demo.Id("ptrgrid");
        Layout.LayoutRect inside = demo.View.Layout.BoxOf(field), outside = demo.View.Layout.BoxOf(area), unscaled = demo.View.Layout.BoxOf(grid);
        Assert.True(inside.X >= outside.X && inside.Y >= outside.Y && inside.X + inside.Width <= outside.X + outside.Width && inside.Y + inside.Height <= outside.Y + outside.Height);
        Assert.Equal((0, 0), demo.View.Scroll.Range(area));                // the grid's unscaled box adds no overflow to scroll
        Assert.Equal((inside.X, inside.Y), (unscaled.X, unscaled.Y));
        List<Element> rows = demo.Class("ptrrow").ToList();
        int columns = Children(rows[0]).Count();
        Assert.Equal((1999 + columns - 1) / columns, rows.Count);
        int Cell = Layout.LayoutUnits.FromPixels((float)UiDemo.TestPointer.ArrowLayoutLength * ratio);
        Assert.Equal((columns * Cell, rows.Count * Cell), (unscaled.Width, unscaled.Height));
        for (int r = 0; r < rows.Count; r++)
        {
            int c = 0;
            foreach (Element arrow in Children(rows[r]))
            {
                Layout.LayoutRect box = demo.View.Layout.BoxOf(arrow);
                Assert.Equal((c * Cell, r * Cell + Layout.LayoutUnits.FromPixels(17 * ratio), Layout.LayoutUnits.FromPixels(24 * ratio)),
                    (box.X - unscaled.X, box.Y - unscaled.Y, box.Width));                                                  // its middle at its cell's
                c++;
            }
        }
        Paint.Affine fit = Paint.Affine.Of((TransformList)grid.Style![CssProperty.Transform].Data!, [CssValue.Length(0, CssUnit.Px), CssValue.Length(0, CssUnit.Px)], 0, 0, 0, 0);
        Assert.Equal((0f, 0f), (fit.B, fit.C));
        Assert.Equal(fit.A, fit.D);
        double shownWidth = columns * Cell * fit.A, shownHeight = rows.Count * Cell * fit.A, cell = Cell * fit.A;
        Assert.InRange(inside.Width - shownWidth, -1, cell);
        Assert.InRange(inside.Height - shownHeight, -1, cell);
        Assert.InRange(fit.E * 64 - (inside.Width - shownWidth) / 2, -1, 1);
        Assert.InRange(fit.F * 64 - (inside.Height - shownHeight) / 2, -1, 1);

        foreach (string text in new[] { "0", "1000001", "1.5", "-4", "x" })
        {
            Commit(demo, count, text);
            Assert.True(count.HasClass("invalid"), text);
            Assert.Equal(1999, demo.Class("ptrarrow").Count());
        }
        Commit(demo, count, "1999");
        Assert.False(count.HasClass("invalid"));

        demo.Interaction.Focus(area, visible: true);
        demo.Frame();
        foreach ((int c, int r) in new[] { (0, 0), (UiDemo.TestPointer.ZoneColumns - 1, UiDemo.TestPointer.ZoneRows - 1) })
        {
            ((int zx, int zy), (double X, double Y) cursor) = Zone(demo, c, r);
            demo.Interaction.PointerMove(zx, zy);
            demo.Frame();
            demo.Frame();
            Assert.Equal("moved the pointer: pure CSS", demo.Text("cost-change"));
            Assert.Equal("not laid out", demo.Text("cost-laidout"));
            Assert.Equal((0, 0), RazorFigures(demo));
            AssertCornersPointAt(demo, cursor);
        }
        demo.Interaction.Focus(demo.Id("ptr-inline"), visible: true);     // by the keyboard: on this window it may be above the fold
        demo.Press(UiKey.Enter);
        demo.Interaction.Focus(area, visible: true);
        demo.Frame();
        (int x, int y) = demo.Centre(area);
        demo.Interaction.PointerMove(x, y);
        demo.Frame();
        demo.Interaction.PointerMove(x + 1, y);
        demo.Frame();
        demo.Frame();
        Assert.Equal("moved the pointer: inline styles", demo.Text("cost-change"));
        Assert.Equal("not laid out", demo.Text("cost-laidout"));
        // Each arrow turns toward the cursor from where it shows, its cell's middle scaled and moved by the grid's transform.
        // The cursor is in CSS px, as the page computed it from the event and the area's client rect.
        string areaStyle = area.GetAttribute(demo.Document.Atoms.Intern("style"));
        double Cursor(string name) => double.Parse(areaStyle.Split(name + ":")[1].Split("px")[0], System.Globalization.CultureInfo.InvariantCulture) * ratio;
        foreach ((int r, int c) in new[] { (0, 0), (0, columns - 1), (rows.Count - 1, 0) })
        {
            Element arrow = Children(rows[r]).ElementAt(c);
            double shownX = fit.E + fit.A * (c + 0.5) * Cell / 64 - inside.Width / 128.0, shownY = fit.F + fit.A * (r + 0.5) * Cell / 64 - inside.Height / 128.0;
            double expected = Math.Atan2(Cursor("--dy") - shownY, Cursor("--dx") - shownX) * 180 / Math.PI;
            string style = arrow.GetAttribute(demo.Document.Atoms.Intern("style"));
            Assert.StartsWith("transform: rotate(", style);
            double angle = double.Parse(style["transform: rotate(".Length..style.IndexOf("deg")], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(Math.Abs(angle - expected) <= 0.2, $"arrow ({r}, {c}) turned {angle}°, toward the cursor {expected:0.##}°");
        }
    }

    [Fact]
    public void TheArrowKeysMoveThePointerAreasCursorAndNotThePage()
    {
        using var demo = new Demo(800, 600);
        demo.Click(demo.Id("tab-tests"));
        demo.Click(demo.Id("scenario-pointer"));
        demo.Interaction.Focus(demo.Id("ptr-inline"), visible: true);
        demo.Press(UiKey.Enter);
        Element area = demo.Id("ptrarea"), body = demo.Class("tabbody").Single();
        string Style() => area.GetAttribute(demo.Document.Atoms.Intern("style"));
        demo.Interaction.Focus(area, visible: true);
        demo.Frame();
        (int, int) scrolled = demo.View.Scroll.Offset(body);
        Assert.True(demo.View.Scroll.Range(body).Y > scrolled.Item2, "the page could scroll down further");
        demo.Press(UiKey.ArrowRight);
        demo.Press(UiKey.ArrowRight);
        demo.Press(UiKey.ArrowDown);
        demo.Interaction.KeyDown(UiKey.ArrowLeft, UiModifiers.Shift);
        demo.Frame();
        Assert.Equal("--dx: -20px; --dy: 10px", Style());
        Assert.Equal(scrolled, demo.View.Scroll.Offset(body));
        demo.Frame();
        Assert.Equal("moved the cursor by key: inline styles", demo.Text("cost-change"));
        Assert.Equal("not laid out", demo.Text("cost-laidout"));
        demo.Press(UiKey.Escape);
        Assert.Equal("--dx: 0px; --dy: 0px", Style());
        demo.Press(UiKey.Tab);                                                                  // Tab still leaves it
        Assert.NotEqual(area, demo.Interaction.Focused);

        // Pure CSS leaves the keys alone: they scroll the page.
        demo.Interaction.Focus(demo.Id("ptr-css"), visible: true);
        demo.Press(UiKey.Enter);
        demo.Interaction.Focus(area, visible: true);
        demo.Frame();
        scrolled = demo.View.Scroll.Offset(body);
        demo.Press(UiKey.ArrowDown);
        demo.Frame();
        Assert.True(demo.View.Scroll.Offset(body).Item2 > scrolled.Item2, "the page scrolls");
        Assert.Null(Style());
    }

    [Fact]
    public void TheDashboardRefreshesItsMeters()
    {
        using var demo = new Demo();
        Assert.Equal(4, demo.Class("stat").Count());
        Assert.Equal(48, demo.Class("bar").Count());
        string before = string.Join(",", demo.Class("meterpct").Select(e => e.TextContent));
        demo.Click(demo.Id("refresh"));
        Assert.NotEqual(before, string.Join(",", demo.Class("meterpct").Select(e => e.TextContent)));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void TheFormValidatesAsTypedAndCreatesTheAccount(float ratio)
    {
        using var demo = new Demo(ratio: ratio);
        demo.Click(demo.Id("tab-form"));
        Assert.NotNull(demo.Id("create").GetAttribute(demo.Document.Atoms.Intern("disabled")));

        demo.Type(demo.Id("fullname"), "Jane Doe");
        Assert.Equal("jane-doe", demo.Id("username").Control.Value);
        Assert.Equal("Jane Doe", demo.Text("pname"));
        demo.Type(demo.Id("email"), "jane@");
        demo.Interaction.Focus(demo.Id("bio"), visible: true);          // leaving the address shows its error
        Assert.Contains(demo.Class("error"), e => e.TextContent.Contains("jane@example.com"));
        Assert.True(demo.Id("email").HasClass("invalid"));
        demo.Type(demo.Id("email"), "example.com");
        Assert.DoesNotContain(demo.Class("error"), e => e.TextContent.Contains("jane@example.com"));

        demo.Click(demo.Id("plan-Team"));
        demo.Click(demo.Id("more"));
        Assert.Equal("6", demo.Text("seats"));
        demo.Click(demo.Id("region"));                                          // its list opens over the page
        Assert.NotNull(demo.Interaction.OpenedSelect);
        demo.Press(UiKey.ArrowDown);
        demo.Press(UiKey.ArrowDown);
        demo.Press(UiKey.Enter);
        Assert.Equal("Asia Pacific", demo.Id("region").Control.Value);
        demo.Click(demo.Class("chip").First(e => e.TextContent == "Graphics"));
        Assert.Equal("1 to fix", demo.Text("missing"));
        demo.Click(demo.Id("terms"));
        Assert.Equal("Ready", demo.Text("missing"));
        demo.Click(demo.Id("create"));
        Assert.Equal("Created jane-doe (Jane Doe, jane@example.com) on Team with 6 seats in Asia Pacific; interests Graphics, UI", demo.Text("created"));

        demo.Click(demo.Id("reset"));
        Assert.Equal("", demo.Id("fullname").Control.Value);
        Assert.Null(demo.Document.GetElementById("created"));
    }

    [Fact]
    public void TheGridFiltersSortsPagesAndRemovesTheSelected()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-data"));
        Assert.Equal("30 of 30 services", demo.Text("shown"));
        Assert.Equal(8, demo.Class("gridrow").Count(e => !e.HasClass("head")));
        List<string> Names() => demo.Class("c-name").Skip(1).Select(e => e.TextContent).ToList();

        Element cpu = demo.Class("c-cpu").First();
        demo.Click(cpu);
        List<int> Cpus() => demo.Class("c-cpu").Skip(1).Select(e => int.Parse(e.TextContent.TrimEnd('%'))).ToList();
        Assert.Equal(Cpus().Order(), Cpus());
        demo.Click(demo.Class("c-cpu").First());
        Assert.Equal(Cpus().OrderDescending(), Cpus());
        Assert.EndsWith("▼", demo.Class("c-cpu").First().TextContent);

        demo.Click(demo.Id("next"));
        Assert.True(demo.Class("pagebtn").ElementAt(1).HasClass("on"));
        demo.Click(demo.Class("seg").First(e => e.TextContent == "db"));
        Assert.Equal("8 of 30 services", demo.Text("shown"));
        Assert.All(Names(), name => Assert.StartsWith("db-", name));
        demo.Type(demo.Id("search"), "1");
        Assert.All(Names(), name => Assert.Contains("1", name));
        int shown = Names().Count;

        demo.Click(demo.Class("gridrow").First(e => !e.HasClass("head")).FirstElementChild.NextElementSibling);
        Assert.Equal(Names()[0], demo.Id("details").FirstElementChild.TextContent);
        demo.Click(demo.Id("all"));
        Assert.Equal($"Remove {shown}", demo.Text("remove"));
        demo.Click(demo.Id("remove"));
        Assert.Equal($"0 of {30 - shown} services", demo.Text("shown"));
        Assert.Null(demo.Document.GetElementById("details"));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void WidgetsAnswerPointerAndKeys(float ratio)
    {
        using var demo = new Demo(ratio: ratio);
        demo.Click(demo.Id("tab-widgets"));
        Assert.Single(demo.Class("foldbody"));
        demo.Click(demo.Class("foldhead").ElementAt(1));
        Assert.Contains("Vulkan", Assert.Single(demo.Class("foldbody")).TextContent);

        Assert.False(demo.Id("switch-bluetooth").HasClass("on"));
        demo.Interaction.Focus(demo.Id("switch-bluetooth"), visible: true);
        demo.Press(UiKey.Space, ' ');
        Assert.True(demo.Id("switch-bluetooth").HasClass("on"));

        string colour = demo.Text("colour");
        demo.Interaction.Focus(demo.Id("hue"), visible: true);
        demo.Press(UiKey.Home);
        Assert.Equal("rgb(217, 38, 38)", demo.Text("colour"));
        Assert.Equal(1, Children(demo.Id("hue")).Count(e => e.HasClass("lit")));
        demo.Click(Children(demo.Id("light")).Last());
        Assert.Equal("rgb(255, 255, 255)", demo.Text("colour"));
        Assert.NotEqual(colour, demo.Text("colour"));

        demo.Click(demo.Id("dialog"));
        Assert.NotNull(demo.Document.GetElementById("modal"));
        Assert.Equal(demo.Id("cancel"), demo.Interaction.Focused);                     // the dialog took the focus as it opened
        demo.Press(UiKey.Escape);
        Assert.Null(demo.Document.GetElementById("modal"));
        Assert.Equal(demo.Id("dialog"), demo.Interaction.Focused);                     // and gave it back as it closed

        demo.Click(demo.Id("toast"));
        Assert.Single(demo.Class("toastitem"));
        demo.Click(demo.Class("close").Single());
        Assert.Empty(demo.Class("toastitem"));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void ThePadReportsPointerWheelAndKeys(float ratio)
    {
        using var demo = new Demo(ratio: ratio);
        demo.Click(demo.Id("tab-events"));
        Layout.LayoutRect pad = demo.View.Layout.BoxOf(demo.Id("pad"));
        int x = pad.X / 64 + demo.Device(100), y = pad.Y / 64 + demo.Device(100);
        demo.Interaction.PointerMove(x, y);
        Assert.Equal(x / (double)ratio, double.Parse(demo.Text("px")), 9);                    // CSS px: a device px is a ratio's fraction of one
        Assert.Equal(y / (double)ratio, double.Parse(demo.Text("py")), 9);
        demo.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        demo.Interaction.PointerMove(x + demo.Device(10), y + demo.Device(5));
        demo.Interaction.PointerUp(Interaction.PrimaryButton, x + demo.Device(10), y + demo.Device(5));
        demo.Frame();
        List<Element> dots = demo.Class("dotmark").ToList();
        Assert.Equal(2, dots.Count);
        // Each dot is put where its event was, in CSS px truncated by the page: 10 and 5 CSS px apart, to a px.
        Assert.InRange(demo.Rect(dots[1]).X - demo.Rect(dots[0]).X, 9, 11);
        Assert.InRange(demo.Rect(dots[1]).Y - demo.Rect(dots[0]).Y, 4, 6);
        Assert.InRange(demo.Rect(dots[0]).X + 3 - x / ratio, -1, 0);
        demo.View.Update(demo.Width, demo.Height);
        demo.Interaction.Wheel(0, 2, x, y);
        Assert.Equal("1", demo.Text("wheel"));
        demo.Press(UiKey.Other, 'q');
        Assert.Equal("q", demo.Text("key"));
        Assert.Contains(demo.Class("logline"), e => e.TextContent.EndsWith("key q"));
        demo.Click(demo.Id("clear"));
        Assert.Empty(demo.Class("dotmark"));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void ScrollersMoveByLinksKeysAndTheWheel(float ratio)
    {
        using var demo = new Demo(ratio: ratio);
        demo.Click(demo.Id("tab-scroll"));
        Element article = demo.Id("article"), section = demo.Id("section-5");
        Assert.True(demo.View.Scroll.Range(article).Y > 0);

        demo.Click(demo.Class("toclink").ElementAt(5));
        Assert.True(section.State.HasFlag(ElementState.Target));
        Layout.LayoutRect top = demo.View.Layout.BoxOf(article), shown = demo.View.Layout.BoxOf(section);
        Assert.Equal(demo.View.Scroll.Offset(article).Y, (shown.Y - top.Y) / 64);
        demo.Click(demo.Class("totop").ElementAt(5));
        Assert.Equal(0, demo.View.Scroll.Offset(article).Y);

        // Hovered, the article shows its thumb, 8 CSS px wide and 2 in; dragged by 30 CSS px it moves the content in
        // proportion to its track.
        (int ax, int ay) = demo.Centre(article);
        demo.Interaction.PointerMove(ax, ay);
        demo.Frame();
        Paint.HitRegion thumb = demo.View.List.HitRegions.ToArray().Single(r => r.Element == article && r.Part == Paint.HitPart.VerticalThumb);
        Assert.True(demo.View.TryGetClientRect(article, out Layout.LayoutRect client));
        Style.ComputedStyle style = article.Style!;
        int borders = Layout.LayoutUnits.FromPixels(style.BorderTopWidth.Number + style.BorderBottomWidth.Number);
        Assert.Equal(demo.Device(ScrollState.ThumbSize), thumb.Rect.Width);
        Assert.InRange((client.X + client.Width) / 64.0 - style.BorderRightWidth.Number - thumb.Rect.Right - demo.Device(ScrollState.ThumbInset), -1, 1);
        int track = (client.Height - borders) / 64 - 2 * demo.Device(ScrollState.ThumbInset);
        (int tx, int ty) = (thumb.Rect.X + thumb.Rect.Width / 2, thumb.Rect.Y + thumb.Rect.Height / 2);
        demo.Interaction.PointerDown(Interaction.PrimaryButton, tx, ty);
        demo.Interaction.PointerMove(tx, ty + demo.Device(30));
        demo.Interaction.PointerUp(Interaction.PrimaryButton, tx, ty + demo.Device(30));
        Assert.Equal(demo.Device(30) * demo.View.Scroll.Range(article).Y / (track - thumb.Rect.Height), demo.View.Scroll.Offset(article).Y);
        demo.Click(demo.Class("totop").ElementAt(0));

        demo.Click(demo.Id("more"));
        Assert.Equal("60 messages", demo.Text("messagecount"));
        demo.Type(demo.Id("message"), "hello");
        demo.Press(UiKey.Enter);
        Assert.Equal("hello", demo.Id("message-60").TextContent);
        demo.View.Update(demo.Width, demo.Height);
        demo.Click(demo.Class("toclink").Single(e => e.HasClass("inline")));
        Element messages = demo.Id("messages");
        Assert.Equal(demo.View.Scroll.Range(messages).Y, demo.View.Scroll.Offset(messages).Y);

        demo.Interaction.Focus(demo.Id("strip"), visible: true);
        demo.Press(UiKey.ArrowRight);
        Assert.Equal(demo.Device(Interaction.ArrowStep), demo.View.Scroll.Offset(demo.Id("strip")).X);     // 40 CSS px

        // The wheel over the inner box moves it to its end, then the outer box.
        Element inner = demo.Id("inner"), outer = demo.Id("outer");
        Layout.LayoutRect box = demo.View.Layout.BoxOf(inner);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        demo.Interaction.PointerMove(x, y);
        demo.Interaction.Wheel(0, 1, x, y);
        Assert.Equal(Math.Min(demo.Device(Interaction.WheelStep), demo.View.Scroll.Range(inner).Y), demo.View.Scroll.Offset(inner).Y);   // 60 CSS px a notch
        for (int i = 0; i < 40 && demo.View.Scroll.Offset(outer).Y == 0; i++)
        {
            demo.Interaction.Wheel(0, 1, x, y);
            demo.View.Update(demo.Width, demo.Height);
        }
        Assert.Equal(demo.View.Scroll.Range(inner).Y, demo.View.Scroll.Offset(inner).Y);
        Assert.True(demo.View.Scroll.Offset(outer).Y > 0);
    }

    /// <summary>
    /// With BLAZOR_NATIVE_RENDER_DUMP=1, each tab drawn to .tmp/ui-render/uidemo.TAB.WxH.png, to look at, at a desktop window's
    /// size, a narrow one's, and a phone's either way up; otherwise nothing.
    /// </summary>
    [Theory]
    [InlineData(1280, 800)]
    [InlineData(800, 700)]
    [InlineData(412, 860)]
    [InlineData(860, 380)]
    public void EachTabDrawsToAPngOnRequest(int width, int height)
    {
        if (Environment.GetEnvironmentVariable("BLAZOR_NATIVE_RENDER_DUMP") != "1" || RenderTests.Device.Value.Device is not { } device)
            return;
        using var demo = new Demo(width, height);
        string directory = Repository.Path(".tmp/ui-render");
        Directory.CreateDirectory(directory);
        string[] tabs = ["dashboard", "form", "data", "widgets", "events", "scroll", "tests"];
        foreach (string tab in tabs)
        {
            demo.Click(demo.Id("tab-" + tab));
            if (demo.Document.GetElementById("page-" + tab) == null)       // scrolled out of a narrow strip: its digit
            {
                demo.Interaction.Focus(demo.Id("tabs"), visible: true);
                demo.Press(UiKey.Other, '1' + Array.IndexOf(tabs, tab));
                demo.Frame();
            }
            if (tab == "form")
                demo.Type(demo.Id("fullname"), "Jane Doe");
            demo.Interaction.Focus(demo.Id("tabs"), visible: true);
            demo.Settle();
            Png.Write(Path.Combine(directory, $"uidemo.{tab}.{width}x{height}.png"), width, height, RenderTests.Frame(device, demo.View));
        }
        // Each scenario with its figures, after its representative control; the animations mid-way. A later picture of a
        // scenario (matrix100, pointerinline, pointerlarge, pointerNpx) keeps it open and adds to what the one before did;
        // pointerNpx has as many arrows as cells of N pixels fit the area.
        foreach ((string scenario, string control) in new[] { ("list", "list-highlight"), ("restyle", "restyle-ancestor"), ("selectors", "sel-mark"),
            ("animations", "anim-play"), ("paint", "paint-turn"), ("flex", "flex-longer"), ("text", "text-w-medium"), ("positioned", "pos-360"),
            ("matrix", "matrix-random"), ("matrix100", null), ("pointer", "ptr-css"), ("pointerinline", "ptr-inline"), ("pointerlarge", "ptr-css"),
            ("pointer10px", "ptr-inline"), ("pointer4px", null), ("pointer2px", "ptr-css") })
        {
            // By the keyboard, which scrolls the control into view: on a short window it may be below the fold.
            if (scenario is not "list" and not "matrix100" && (scenario == "pointer" || !scenario.StartsWith("pointer")))
                Activate(demo.Id("scenario-" + scenario));
            if (control != null)
                Activate(demo.Id(control));
            demo.Frame();
            if (scenario == "matrix100")
            {
                Commit(demo, demo.Id("matrix-rows"), "100");
                Commit(demo, demo.Id("matrix-columns"), "100");
                Activate(demo.Id("matrix-random"));
                demo.Type(demo.Id("m-60-40"), "x");                 // scrolled to it: the sticky totals beside and above it
                demo.Frame();
            }
            else if (scenario.StartsWith("pointer"))
            {
                if (scenario == "pointerlarge")
                    Commit(demo, demo.Id("ptr-count"), "100000");
                else if (scenario.EndsWith("px"))
                {
                    int cell = int.Parse(scenario["pointer".Length..^2]) * 64;
                    Layout.LayoutRect field = demo.View.Layout.BoxOf(demo.Id("ptrfield"));
                    Commit(demo, demo.Id("ptr-count"), ((field.Width / cell) * (field.Height / cell)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                // The cursor up and to the right of the centre: by the pointer in pure CSS, by the keys with inline styles.
                Element area = demo.Id("ptrarea");
                demo.Interaction.Focus(area, visible: true);
                demo.Press(UiKey.Escape);                           // from the centre, as a picture before this one may have moved it
                demo.Frame();
                if (area.HasClass("pure"))
                {
                    (int x, int y) = demo.Centre(area);
                    demo.Interaction.PointerMove(x + 80, y - 80);
                }
                else
                {
                    for (int i = 0; i < 4; i++)
                        demo.Interaction.KeyDown(i % 2 == 0 ? UiKey.ArrowRight : UiKey.ArrowUp, UiModifiers.Shift);
                }
                demo.Frame();
            }
            if (scenario == "animations")
                demo.Advance(700);
            else
                demo.Settle();
            Png.Write(Path.Combine(directory, $"uidemo.tests-{scenario}.{width}x{height}.png"), width, height, RenderTests.Frame(device, demo.View));
        }

        void Activate(Element button)
        {
            demo.Interaction.Focus(button, visible: true);
            demo.Press(UiKey.Enter);
            demo.Frame();
        }
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void ATouchSwipeOverTheContentSwitchesTabsAndAMouseDragDoesNot(float ratio)
    {
        using var demo = new Demo(412, 860, ratio);
        Layout.LayoutRect body = demo.View.Layout.BoxOf(demo.Class("tabbody").Single());
        int x = (body.X + body.Width / 2) / 64, y = (body.Y + body.Height / 2) / 64;
        void Swipe(int dx)                                         // in CSS px: the page's threshold is
        {
            demo.Interaction.PointerMove(x, y);
            demo.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            demo.Interaction.PointerMove(x + demo.Device(dx), y + demo.Device(10));
            demo.Interaction.PointerUp(Interaction.PrimaryButton, x + demo.Device(dx), y + demo.Device(10), click: false);
            demo.Settle();
        }
        demo.Interaction.Touch = true;
        Swipe(-120);
        Assert.Equal("Form", demo.Text("current"));
        Swipe(-120);
        Assert.Equal("Data", demo.Text("current"));
        Swipe(120);
        Assert.Equal("Form", demo.Text("current"));
        Swipe(30);                                                  // too short
        Assert.Equal("Form", demo.Text("current"));
        demo.Interaction.Touch = false;
        Swipe(120);
        Assert.Equal("Form", demo.Text("current"));
    }

    [Fact]
    public void ATabSwitchedAwayUnderThePointerTakesItsHandlersAlong()
    {
        using var demo = new Demo(412, 860);
        demo.Click(demo.Id("tab-events"));
        Layout.LayoutRect pad = demo.View.Layout.BoxOf(demo.Id("pad"));
        demo.Interaction.PointerMove((pad.X + pad.Width / 2) / 64, (pad.Y + pad.Height / 2) / 64);
        demo.Interaction.Focus(demo.Id("tabs"), visible: true);
        demo.Press(UiKey.Other, '4');                               // the pad goes, its pointerleave handler with it
        demo.Settle();
        demo.Interaction.PointerLeave();                            // a lifted finger
        demo.Interaction.PointerMove(10, 10);
        Assert.Equal("Widgets", demo.Text("current"));
    }

    [Fact]
    public void OnAPhoneTheSidePaneGoesBelowAndTheGridDropsColumns()
    {
        using var demo = new Demo(360, 760);
        demo.Click(demo.Id("tab-data"));
        Element side = demo.Class("side").Single();
        Layout.LayoutRect grid = demo.View.Layout.BoxOf(demo.Class("grid").Single()), pane = demo.View.Layout.BoxOf(side);
        Assert.True(pane.Y >= grid.Y + grid.Height, "the details pane is below the grid");
        Assert.True(grid.X + grid.Width <= 360 * 64 && pane.X + pane.Width <= 360 * 64, "nothing is wider than the phone");
        Assert.All(demo.Class("c-memory"), cell => Assert.Equal(0, demo.View.Layout.BoxOf(cell).Width));
        Assert.True(demo.View.Scroll.Range(demo.Id("tabs")).X > 0, "the tab strip scrolls sideways");
    }
}
