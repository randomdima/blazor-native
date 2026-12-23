using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Parsing;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>Layout against Chromium's geometry of the reference pages (UI-Engine-Plan.md §9): every element's border box, exactly in 1/64 px.</summary>
[Collection(TextPorts.Collection)]
public class LayoutTests(ITestOutputHelper output)
{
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
    [InlineData("24-positioned")]
    [InlineData("25-triangles")]
    [InlineData("26-trig")]
    [InlineData("27-rounded-clips")]
    [InlineData("28-decoration")]
    [InlineData("29-inline-margins")]
    [InlineData("30-atomic-baselines")]
    [InlineData("31-flex-order-baselines")]
    [InlineData("32-inline-radii")]
    [InlineData("33-anisotropic")]
    [InlineData("34-inline-slice")]
    [InlineData("35-value-forms")]
    [InlineData("36-layout-fixes")]
    [InlineData("37-canvas-gradient")]
    [InlineData("38-gradient-alpha")]
    [InlineData("44-tables")]
    [InlineData("45-table-widths")]
    [InlineData("46-table-collapse")]
    [InlineData("48-bootstrap-tables")]
    [InlineData("54-inline-white-space")]
    [InlineData("55-control-heights")]
    [InlineData("56-stretched-controls")]
    [InlineData("57-large-radii")]
    [InlineData("58-masks")]
    [InlineData("59-inline-svg")]
    [InlineData("60-floats")]
    [InlineData("61-float-clear")]
    [InlineData("62-float-patterns")]
    [InlineData("63-svg-css-paint")]
    [InlineData("64-cascade-layers")]
    [InlineData("65-grid-tracks")]
    [InlineData("66-grid-placement")]
    [InlineData("67-grid-align")]
    [InlineData("68-grid-intrinsic")]
    [InlineData("69-has")]
    [InlineData("70-font-units")]
    [InlineData("78-text-field-centring")]
    public void BoxesMatchChromiumExactly(string page)
    {
        List<string> differences = ReferencePages.LayoutDifferences(page);
        Assert.True(differences.Count == 0, $"{differences.Count} differ:\n" + string.Join("\n", differences.Take(30)));
    }

    /// <summary>
    /// What a layout change on the U1 spike's page (2,852 elements, Performance-Plan.md §1) may allocate in layout: P5's
    /// target, 5% of P0's 5.59 MB. P4 left 2.44 MB, the box tree; P5 recycles it.
    /// </summary>
    private const long LayoutChangeBytes = 280_000;

    /// <summary>What one row's text change in rowsbench's 1,000-row bench may allocate in an update: P5's target, 5% of P0's 3.74 MB.</summary>
    private const long RowChangeBytes = 190_000;

    /// <summary>The U1 spike's page (2,852 elements, Performance-Plan.md §1) styled at 1280×800, with a layout engine of its own.</summary>
    private static (Document Document, Style.StyleEngine Style, LayoutEngine Engine) SpikePage()
    {
        var corpus = new Corpus(4);
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = Parsing.MarkupParser.Parse("<!DOCTYPE html>" + corpus.Html, "spike.html", atoms, diagnostics)!;
        var sheets = new List<Css.CssStyleSheet>
        {
            Css.UserAgentStyleSheet.Parse(atoms, diagnostics),
            Css.CssStyleSheet.Parse(corpus.Css, "spike.html", Css.CssOrigin.Author, atoms, diagnostics),
        };
        var style = new Style.StyleEngine(atoms, sheets, 1280, 800, diagnostics);
        style.Style(document);
        return (document, style, new LayoutEngine(TextPorts.Vendored, diagnostics));
    }

    /// <summary>
    /// P6's target: on the spike page, whose flex rows and columns nest, each box's content is laid out about once a pass
    /// and measured at most once (P0 measured 1.76 layouts and 2.28 measurements per box, one box laid out 32 times).
    /// Unmemoised, the counts are P0's again, and the trees equal.
    /// </summary>
    [Fact]
    public void OnTheSpikePageEachBoxIsLaidOutAboutOnceAndMeasuredOnce()
    {
        (Document document, _, LayoutEngine engine) = SpikePage();
        engine.Counters.PerBox = true;
        engine.Layout(document, 1280, 800);
        PerBoxCounts layouts = engine.Counters.LayoutsPerBox, measures = engine.Counters.MeasuresPerBox;
        string memoised = BoxTreeDump.Write(engine, document);

        (Document again, _, LayoutEngine unmemoised) = SpikePage();
        unmemoised.UseMemoisation = false;
        unmemoised.Counters.PerBox = true;
        unmemoised.Layout(again, 1280, 800);

        Assert.True(layouts.Total <= 1.1 * layouts.Boxes, $"{layouts.Total} layouts of {layouts.Boxes} boxes, at most {layouts.Most}");
        Assert.True(measures.Total <= measures.Boxes, $"{measures.Total} measurements of {measures.Boxes} boxes, at most {measures.Most}");
        Assert.Equal(new PerBoxCounts(3072, 5413, 32, 1214), unmemoised.Counters.LayoutsPerBox);
        Assert.Equal(new PerBoxCounts(1694, 3854, 24, 1060), unmemoised.Counters.MeasuresPerBox);
        Assert.True(BoxTreeDump.Write(unmemoised, again) == memoised, "the memoised tree differs from the unmemoised one");
    }

    /// <summary>
    /// An absolutely positioned box was queued, and laid out after flow, once for each layout of its parent: nested in
    /// stretched flex items, several times. It is queued once a pass, at the static position its parent's last layout gave it.
    /// </summary>
    [Fact]
    public void AnAbsolutelyPositionedBoxInRepeatedFlexItemsIsQueuedOnce()
    {
        const string Markup = """
            <!DOCTYPE html><html><head><style>
            .row { display: flex; } .col { display: flex; flex-direction: column; } .rel { position: relative; }
            .abs { position: absolute; right: 0; bottom: 0; width: 5px; height: 5px; }
            </style></head><body><div class="row"><div class="col"><div class="row"><div class="rel">x<span class="abs"></span></div><div>y</div></div></div><div>z</div></div></body></html>
            """;
        PerBoxCounts Deferrals(bool memoise)
        {
            (_, DocumentView view) = MarkupPage.Load(Markup, before: v =>
            {
                v.Layout.UseMemoisation = memoise;
                v.Layout.Counters.PerBox = true;
            });
            return view.Layout.Counters.DeferralsPerBox;
        }
        Assert.Equal(new PerBoxCounts(1, 1, 1, 0), Deferrals(memoise: true));
        Assert.True(Deferrals(memoise: false).Most > 1, "unmemoised, the box is queued once per layout of its parent");
    }

    /// <summary>
    /// Performance-Plan.md §9, S59: flex rows and columns nested six deep, each stretched, lay a box out at most twice a pass, however
    /// deep: once to size it and once at its final size. With only the last content layout kept, each level doubled the
    /// layouts of those under it. Centred columns stretched by a taller sibling have another baseline at their final height
    /// than when sized, which the rows around them take; the tree equals an unmemoised pass.
    /// </summary>
    [Fact]
    public void NestedStretchedFlexLaysEachBoxOutAtMostTwice()
    {
        const string Markup = """
            <!DOCTYPE html><html><head><style>
            .row { display: flex; flex-wrap: wrap; gap: 2px; } .col { display: flex; flex-direction: column; gap: 2px; }
            .row, .col { padding: 3px; border: 1px solid; } .mid { justify-content: center; } .big { font-size: 30px; }
            </style></head><body>
            <div class="row"><div class="col"><div class="row"><div class="col"><div class="row"><div class="col">
              <div class="row"><div class="col mid"><span>a</span></div><div class="big">B</div></div>
              <div class="row"><div class="col"><span>c</span><span>d</span></div><div>e</div></div>
            </div><div class="col mid">f</div></div><div>g</div></div><div class="col mid">h</div></div><div>i</div></div><div class="big">J</div></div>
            </body></html>
            """;
        DocumentView Laid(bool memoise) => MarkupPage.Load(Markup, before: v =>
        {
            v.Layout.UseMemoisation = memoise;
            v.Layout.Counters.PerBox = true;
        }).View;
        DocumentView memoised = Laid(memoise: true), unmemoised = Laid(memoise: false);
        PerBoxCounts layouts = memoised.Layout.Counters.LayoutsPerBox;
        Assert.True(layouts.Most <= 2, $"{layouts.Total} layouts of {layouts.Boxes} boxes, at most {layouts.Most}");
        Assert.True(unmemoised.Layout.Counters.LayoutsPerBox.Most > 32, "unmemoised, the deepest boxes are laid out once per layout of each level above");
        Assert.Equal(BoxTreeDump.Write(unmemoised.Layout, unmemoised.Document), BoxTreeDump.Write(memoised.Layout, memoised.Document));
    }

    /// <summary>
    /// Line breaking with a running width (Performance-Plan.md P6) breaks rich text where the sum over every item did:
    /// paragraphs of many inline boxes with edges, empty ones, spaces before their ends, other fonts and sizes, spacing,
    /// inline-blocks, forced breaks, an indent, words cut by <c>overflow-wrap</c> and an ellipsis, laid out at 27 widths.
    /// The snapshot was written by the breaker before P6, whose rounding is Chromium's (§6); rewrite it only on purpose.
    /// </summary>
    [Fact]
    public void RichTextBreaksAsTheSnapshotHasIt()
    {
        const string Markup = """
            <!DOCTYPE html><html><head><style>
            body { margin: 0; font-family: sans-serif; } #box { width: 300px; } .e { padding: 0 3px; border-left: 2px solid; }
            b { padding: 0 4px; margin: 0 2px; border: 1px solid; } i { margin-left: 5px; } code { font-family: monospace; font-size: 13px; }
            .big { font-size: 20px; } .ls { letter-spacing: 1px; } .ws { word-spacing: 4px; } .ib { display: inline-block; width: 30px; height: 8px; }
            .bw { overflow-wrap: break-word; } .any { overflow-wrap: anywhere; } .indent { text-indent: 25px; }
            .cut { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; } .pre { white-space: pre-wrap; }
            </style></head><body><div id="box">
            <p class="indent">Plain <b>bold <i>nested italic</i> words </b><span class="e"></span>then <code>code()</code> and <span class="big">large <b>edged</b></span> text <span class="ls">spaced letters</span> with <span class="ws">wide word spacing here</span> and <span class="ib"></span> an inline block <span class="e"></span><span class="e">edge</span> more.</p>
            <p><a>one</a> <a>two</a> <a>three</a> <b>four</b> <i>five</i> <b>six </b><b> seven</b> <code>eight</code> <span class="big">nine</span> ten<br>after a break <b></b>and <span class="pre">pre  wrapped   spaces </span> end</p>
            <p class="bw">A <b>longunbreakablewordthatoverflowsthelineandmustbecutsomewhere</b> then <i>anotherlongwordinanitalicspanthatisalsotoolong</i> done.</p>
            <p class="any">Anywhere: <span class="ls">abcdefghijklmnopqrstuvwxyz</span><b>ABCDEFGHIJKLMNOP</b> tail</p>
            <p class="cut">A cut line with <b>bold</b> and <span class="ib"></span> and more words than fit</p>
            </div></body></html>
            """;
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        Element box = Tree.ById(document, "box");
        int style = document.Atoms.Intern("style");
        var dump = new System.Text.StringBuilder();
        for (int width = 40; width < 440; width += 15)
        {
            box.SetAttribute(style, $"width: {width}px");
            view.Update(400, 300);
            dump.Append("width ").Append(width).AppendLine();
            Walk(view.Layout.Root, 0);
        }
        string path = Repository.Snapshots("rich-text.lines.txt");
        if (Environment.GetEnvironmentVariable("BLAZOR_NATIVE_UPDATE_SNAPSHOTS") == "1")
            File.WriteAllText(path, dump.ToString());
        string[] ours = dump.ToString().Split('\n'), theirs = File.ReadAllText(path).Split('\n');
        int line = 0;
        while (line < ours.Length && line < theirs.Length && ours[line] == theirs[line])
            line++;
        Assert.True(ours.Length == theirs.Length && line == ours.Length,
            $"differs from the snapshot at line {line + 1}:\n  ours:     {(line < ours.Length ? ours[line] : "(end)")}\n  snapshot: {(line < theirs.Length ? theirs[line] : "(end)")}");

        // A box a line: block-level ones by their geometry, text by its fragments (rect, characters, h when hidden),
        // inline boxes by their pieces, ellipses after "…"; layout units.
        void Walk(LayoutBox b, int depth)
        {
            dump.Append(' ', depth);
            if (b.Kind is not (BoxKind.Text or BoxKind.Inline))
                Rect(new LayoutRect(b.X, b.Y, b.Width, b.Height));
            foreach (TextFragment f in b.Fragments)
                Rect(f.Rect).Append(f.Start).Append('-').Append(f.End).Append(f.Hidden ? "h " : " ");
            foreach (LayoutRect piece in b.Pieces)
                Rect(piece);
            foreach (TextFragment e in b.Ellipses)
                Rect(e.Rect).Append('…');
            dump.AppendLine();
            foreach (LayoutBox child in b.Children)
                Walk(child, depth + 1);
        }

        System.Text.StringBuilder Rect(LayoutRect r) => dump.Append(r.X).Append(',').Append(r.Y).Append(',').Append(r.Width).Append(',').Append(r.Height).Append(' ');
    }

    [Fact]
    public void ALayoutChangeOnTheSpikePageAllocatesWithinItsBound()
    {
        (Document document, Style.StyleEngine style, LayoutEngine engine) = SpikePage();
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        int styleAttribute = document.Atoms.Intern("style");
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
    /// rowsbench's bench as the direct API drives it (Components-Plan.md U4.5): two lists of 1,000 rows, one row's text
    /// changed and the view updated. Before P5 an update allocated 2,482,840 B, all of it layout.
    /// </summary>
    [Fact]
    public void ARowChangeInAThousandRowListAllocatesWithinItsBound()
    {
        var rows = new System.Text.StringBuilder();
        for (int i = 0; i < 1000; i++)
            rows.Append("<li>Row ").Append(i).Append("</li>");
        (Document document, DocumentView view) = MarkupPage.Load($"""
            <!DOCTYPE html><html><head><style>
            body {"{"} margin: 0; font-family: sans-serif; {"}"} ul {"{"} margin: 0; padding: 0; width: 600px; {"}"}
            li {"{"} padding: 2px 8px; border-bottom: 1px solid #e5e7eb; {"}"}
            </style></head><body><div id="app"><ul>{rows}</ul></div><ul id="direct">{rows}</ul></body></html>
            """);
        var cells = new List<TextNode>();
        for (Element row = Tree.ById(document, "direct").FirstElementChild; row != null; row = row.NextElementSibling)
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

    /// <summary>
    /// Hosting-Model-Plan HM6: a table of 1,000 rows of four cells, styled as Bootstrap's .table (collapsed borders, a
    /// bottom border per cell), one cell's text changed and the view updated: the table lays out from scratch (Tech-Debt
    /// S51) and allocates within the list bench's bound.
    /// </summary>
    [Fact]
    public void ACellChangeInAThousandRowTableAllocatesWithinItsBound()
    {
        var rows = new System.Text.StringBuilder();
        for (int i = 0; i < 1000; i++)
            rows.Append("<tr><td>12/").Append(i % 28 + 1).Append("/2026</td><td>").Append(i % 50 - 10).Append("</td><td>").Append(i % 90 + 14).Append("</td><td>Mild</td></tr>");
        (Document document, DocumentView view) = MarkupPage.Load($"""
            <!DOCTYPE html><html><head><style>
            body {"{"} margin: 0; font-family: sans-serif; {"}"} table {"{"} width: 100%; border-collapse: collapse; vertical-align: top; {"}"}
            td {"{"} padding: 8px; border-bottom: 1px solid #dee2e6; {"}"}
            </style></head><body><table><thead><tr><th>Date</th><th>Temp. (C)</th><th>Temp. (F)</th><th>Summary</th></tr></thead>
            <tbody id="rows">{rows}</tbody></table></body></html>
            """);
        var cells = new List<TextNode>();
        for (Element row = Tree.ById(document, "rows").FirstElementChild; row != null; row = row.NextElementSibling)
            cells.Add((TextNode)row.FirstElementChild!.NextElementSibling!.NextElementSibling!.NextElementSibling!.FirstChild!);
        string[] texts = ["Scorching", "Freezing"];
        const int Warm = 3, Changes = 10;
        long allocated = 0;
        double layout = 0;
        for (int i = 0; i < Warm + Changes; i++)
        {
            cells[i * 37 % 1000].Data = texts[i % 2];
            long before = GC.GetAllocatedBytesForCurrentThread();
            ViewChange change = view.Update(1280, 800);
            if (i >= Warm)
            {
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                layout += view.LayoutMilliseconds;
            }
            Assert.Equal(ViewChange.LaidOut, change);
        }
        output.WriteLine($"{layout / Changes:F2} ms of layout, {allocated / Changes} B per change");
        Assert.True(allocated / Changes <= RowChangeBytes, $"{allocated / Changes} B per change: style {view.StyleBytes} B, layout {view.LayoutBytes} B, paint {view.PaintBytes} B");
    }

    /// <summary>
    /// Performance-Plan.md P10: a list of more distinct texts than the run and break caches first hold (16,384) keeps them
    /// all across passes, so a row's change shapes and breaks nothing else again. When the caches started again on filling
    /// up, every pass shaped and broke every row again: 10.9 MB a change here.
    /// </summary>
    [Fact]
    public void ARowChangeInATwentyThousandRowListShapesNothingElseAgain()
    {
        var rows = new System.Text.StringBuilder();
        for (int i = 0; i < 20000; i++)
            rows.Append("<li>Row ").Append(i).Append("</li>");
        (Document document, DocumentView view) = MarkupPage.Load($"""
            <!DOCTYPE html><html><head><style>
            body {"{"} margin: 0; font-family: sans-serif; {"}"} ul {"{"} margin: 0; padding: 0; width: 600px; {"}"}
            </style></head><body><ul id="rows">{rows}</ul></body></html>
            """);
        TextNode cell = (TextNode)Tree.ById(document, "rows").FirstElementChild!.FirstChild!;
        string[] texts = ["Changed row", "Row changed again"];
        const int Warm = 2, Changes = 3;
        long allocated = 0;
        for (int i = 0; i < Warm + Changes; i++)
        {
            cell.Data = texts[i % 2];
            long before = GC.GetAllocatedBytesForCurrentThread();
            view.Update(1280, 800);
            if (i >= Warm)
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Assert.True(allocated / Changes <= RowChangeBytes, $"{allocated / Changes} B per change: layout {view.LayoutBytes} B (flow {view.Layout.Counters.FlowBytes} B)");
    }

    /// <summary>
    /// Spaced text (letter- and word-spacing) takes its spaced glyphs from scratch kept across passes (Design.md §3.2): a
    /// layout again allocates nothing. Until Review-Plan Q5 every spaced text item made an array on every pass.
    /// </summary>
    [Fact]
    public void SpacedTextIsLaidOutAgainWithoutAllocating()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>p { letter-spacing: 1px; } .w { word-spacing: 4px; }</style></head>
            <body><p>Spaced <b>text</b> in <span class="w">several items</span></p><p class="w">and more words</p></body></html>
            """);
        LayoutEngine engine = view.Layout;
        engine.PoisonRecycledBoxes = false;         // poisoning fills the boxes' lists, which grow again
        engine.Layout(document, 400, 300);
        engine.Layout(document, 400, 300);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
            engine.Layout(document, 400, 300);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// A block inside an inline element breaks the inline around it (CSS 2.1 §9.2.1.1): the block takes its containing
    /// block's width and starts a line of its own, the inline content before and after it on lines of their own, nested
    /// inlines too, as in Chromium (a custom element's default inline host around its shadow tree's blocks).
    /// </summary>
    [Fact]
    public void ABlockInAnInlineBreaksTheInlineAroundIt()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>body { margin: 0; width: 400px; font: 16px sans-serif; } div { height: 20px; }</style></head>
            <body><span id="s">before<b id="b"><div id="d">block</div></b>after</span><a href="#x"><div id="e">other</div></a></body></html>
            """);
        LayoutRect d = view.Layout.BoxOf(Tree.ById(document, "d")), e = view.Layout.BoxOf(Tree.ById(document, "e"));
        Assert.Equal(400f, d.Width / 64f);
        Assert.Equal(400f, e.Width / 64f);
        Assert.True(d.Y > 0, "the block starts below the line before it");
        Assert.True(e.Y >= d.Y + d.Height + 16 * 64, "the line after the block comes between the two blocks");
        // The inlines' rects cover the block they hold, the outer one its text before and after too.
        LayoutRect s = view.Layout.BoxOf(Tree.ById(document, "s")), b = view.Layout.BoxOf(Tree.ById(document, "b"));
        Assert.True(b.Y <= d.Y && b.Y + b.Height >= d.Y + d.Height && b.Width >= d.Width, $"b {b} d {d}");
        Assert.True(s.Y < d.Y && s.Y + s.Height > d.Y + d.Height, $"s {s} d {d}");
    }

    /// <summary>
    /// The min-content width of a block whose white-space does not wrap is its widest line (53-display-contents.html): a
    /// nowrap flex item's automatic minimum keeps it whole, 161.4375 px in Chromium 158, where it shrank to its longest word.
    /// </summary>
    [Fact]
    public void NowrapContentIsAsWideAtMinContentAsAtMaxContent()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html><html><head><style>body { margin: 0; font: 14px sans-serif; } .f { display: flex; width: 120px; }
            span { white-space: nowrap; padding: 0 6px; }</style></head>
            <body><div class="f"><span id="s">a long unbreakable item</span><span>b</span></div></body></html>
            """);
        Assert.Equal(161.4375f, view.Layout.BoxOf(Tree.ById(document, "s")).Width / 64f);
    }

    /// <summary>
    /// Text is cached once, by layout (Memory-Plan.md ME7): each run and each container's breaks are worked out once a
    /// document, not again on later passes, and the port keeps nothing; a run that is a whole text node is keyed by the
    /// node's own string, not a copy.
    /// </summary>
    [Fact]
    public void ARunIsShapedOnceADocumentAndKeyedByItsNodesString()
    {
        const string Text = "a paragraph long enough to wrap over several lines in a narrow column of the page";
        var port = new CountingPort(TextPorts.Vendored);
        Document document = MarkupParser.Parse($"<!DOCTYPE html><html><body><p style=\"width: 80px\">{Text}</p></body></html>", "test.html", new AtomTable(), new Diagnostics())!;
        var diagnostics = new Diagnostics();
        var sheets = new List<Css.CssStyleSheet> { Css.UserAgentStyleSheet.Parse(document.Atoms, diagnostics) };
        var view = new DocumentView(document, new Style.StyleEngine(document.Atoms, sheets, 400, 300, diagnostics), new LayoutEngine(port, diagnostics));
        view.Update(400, 300);
        Element p = document.DocumentElement!.LastElementChild()!.FirstElementChild!;
        for (int i = 0; i < 3; i++)
        {
            p.SetAttribute(document.Atoms.Intern("style"), $"width: {81 + i}px");
            Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        }
        Assert.Equal(1, port.Shaped.Count(t => t == Text));
        Assert.Equal(1, port.Broken.Count(t => t == Text));
        string data = ((TextNode)p.FirstChild!).Data;
        Assert.Contains(RunKeys(view.Layout), key => ReferenceEquals(key, data));
    }

    /// <summary>The keys of the layout's shaped runs, by reflection: font and size, then text.</summary>
    private static IEnumerable<string> RunKeys(LayoutEngine layout)
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object inline = typeof(LayoutEngine).GetProperty("Inline", Private | System.Reflection.BindingFlags.Public)!.GetValue(layout)!;
        object runs = inline.GetType().GetField("_runGlyphs", Private)!.GetValue(inline)!;
        var bySize = (System.Collections.IDictionary)runs.GetType().GetField("_bySize", Private)!.GetValue(runs)!;
        foreach (object cache in bySize.Values)
        {
            var entries = (System.Collections.IDictionary)cache.GetType().GetField("_entries", Private)!.GetValue(cache)!;
            foreach (object key in entries.Keys)
                yield return (string)key;
        }
    }

    /// <summary>The vendored port, counting the texts shaped and broken.</summary>
    private sealed class CountingPort(ITextPort inner) : ITextPort
    {
        public readonly List<string> Shaped = new List<string>(), Broken = new List<string>();

        public int MatchFont(Css.FontFamily[] families, int weight, bool italic) => inner.MatchFont(families, weight, italic);
        public FontMetrics Metrics(int font, float size) => inner.Metrics(font, size);
        public string FontName(int font) => inner.FontName(font);
        public string GlyphName(int font, int glyph) => inner.GlyphName(font, glyph);

        public void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs)
        {
            Shaped.Add(text.ToString());
            inner.Shape(font, size, text, glyphs);
        }

        public void FindBreaks(ReadOnlySpan<char> text, List<BreakOpportunity> breaks)
        {
            Broken.Add(text.ToString());
            inner.FindBreaks(text, breaks);
        }

        public ITextPort ForDocument(IReadOnlyList<Css.CssStyleSheet> sheets, string location, Images.IResourcePort resources, Diagnostics diagnostics)
            => inner.ForDocument(sheets, location, resources, diagnostics) == inner ? this : throw new InvalidOperationException("a page with faces");
    }
}
