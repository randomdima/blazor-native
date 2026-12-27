using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// Nested documents in frames (Mirror-Plan.md N1): the <c>iframe</c>'s box, the resolver, composition into one list,
/// the layout boundary (ER7), hidden frames (ER8) and what a frame costs (ER32, ER35). The pixels against Chromium are
/// <c>39-frames</c>'s, in the reference tests.
/// </summary>
[Collection(TextPorts.Collection)]
public class FrameTests(ITestOutputHelper output)
{
    private const string Nested = """
        <!DOCTYPE html>
        <html><head><style>
        html { background-color: #fdf6e3; }
        body { margin: 0; }
        #box { width: 50vw; height: 20px; background-color: #268bd2; }
        #turn { width: 10px; height: 10px; background-color: #dc322f; transform: rotate(10deg); }
        </style></head>
        <body><div id="box">nested</div><div id="turn"></div></body></html>
        """;

    private static string Host(string frames, string style = "") => $$"""
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        iframe { display: block; border: 0; }
        {{style}}
        </style></head>
        <body><p id="clock">12:00</p>{{frames}}</body></html>
        """;

    private static (Document Document, DocumentView View, MemoryResources Resources) Load(string host, Dictionary<string, string> files = null)
    {
        var resources = new MemoryResources(files ?? new Dictionary<string, string> { ["nested.html"] = Nested });
        var diagnostics = new Diagnostics();
        (Document document, DocumentView view) = MarkupPage.Load(host, v => v.Frames.Resolver = DocumentLoader.Resolver("host.html", TextPorts.Vendored, resources, diagnostics));
        return (document, view, resources);
    }

    private static Element Frame(Document document, int index = 0)
    {
        int i = 0;
        foreach ((_, Element element) in Tree.Elements(document.DocumentElement!, "html:0"))
        {
            if (element.Tag == KnownAtoms.Iframe && i++ == index)
                return element;
        }
        throw new InvalidOperationException("no such frame");
    }

    [Fact]
    public void AFrameIsAReplacedBoxOfThreeHundredByOneHundredFiftyByDefault()
    {
        (Document document, DocumentView view, _) = Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } .set { width: 100px; } .tall { height: 40px; }</style></head>
            <body><iframe></iframe><iframe width="80" height="30"></iframe><iframe class="set"></iframe><iframe class="tall"></iframe></body></html>
            """);
        Assert.Equal(new LayoutRect(0, 0, 304 * 64, 154 * 64), view.Layout.BoxOf(Frame(document, 0)) with { X = 0, Y = 0 });
        Assert.Equal((84 * 64, 34 * 64), Size(view.Layout.BoxOf(Frame(document, 1))));
        Assert.Equal((104 * 64, 154 * 64), Size(view.Layout.BoxOf(Frame(document, 2))));          // no ratio: the height stays the default
        Assert.Equal((304 * 64, 44 * 64), Size(view.Layout.BoxOf(Frame(document, 3))));
        Assert.Equal(KnownAtoms.Iframe, document.Atoms.Find("iframe"));

        static (int, int) Size(LayoutRect r) => (r.Width, r.Height);
    }

    [Fact]
    public void TheNestedDocumentIsComposedAtTheContentBoxAndClippedToIt()
    {
        (Document document, DocumentView view, _) = Load(Host("""<iframe src="nested.html"></iframe>""", "iframe { width: 200px; height: 100px; margin-left: 30px; border: 5px solid #000000; padding: 2px; }"));
        Element frame = Frame(document);
        DocumentView nested = view.Frames.ViewOf(frame);
        Assert.NotNull(nested);
        Assert.NotSame(view.List, view.FrameList);
        LayoutRect box = view.Layout.BoxOf(frame);
        int x = box.X / 64 + 7, y = box.Y / 64 + 7;
        Assert.Equal((200, 100), (nested.List.Width, nested.List.Height));
        // The nested canvas is the first command after the frame's clip, moved to the content box.
        int clip = view.FrameList.Commands.FindIndex(c => c.Kind == DisplayCommandKind.PushClip && c.Rect == new PixelRect(x, y, 200, 100));
        Assert.True(clip >= 0, DisplayListDump.Write(view.FrameList, TextPorts.Vendored));
        Assert.Equal(new PixelRect(x, y, 200, 100), view.FrameList.Commands[clip + 1].Rect);
        Assert.Equal(0xFDF6E3FFu, view.FrameList.Commands[clip + 1].Color);
        Assert.DoesNotContain(view.FrameList.Commands, c => c.Kind == DisplayCommandKind.Frame);
        // 50vw of the frame's viewport; the nested transform moved with it.
        Assert.Equal(100 * 64, nested.Layout.BoxOf(nested.Document.GetElementById("box")!).Width);
        AssertMovedWith(nested.List.Transforms[0].Matrix, view.FrameList.Transforms[^1].Matrix, x, y);
        // Hit testing stays per document (N2): over the frame, the host finds the frame element.
        Assert.Same(frame, view.List.HitTest(x + 10, y + 5).Element);
    }

    [Fact]
    public void AChangeOnEitherSideRedoesOnlyThatSide()
    {
        (Document document, DocumentView view, _) = Load(Host("""<iframe src="nested.html"></iframe>"""));
        DocumentView nested = view.Frames.ViewOf(Frame(document))!;
        int hostStyled = view.Style.ElementsStyled, nestedStyled = nested.Style.ElementsStyled;
        int hostPass = view.Layout.Pass, nestedPass = nested.Layout.Pass;

        ((TextNode)document.GetElementById("clock")!.FirstChild!).Data = "12:01";       // a host text change: the clock ticks
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal(hostPass + 1, view.Layout.Pass);
        Assert.Equal((nestedStyled, nestedPass), (nested.Style.ElementsStyled, nested.Layout.Pass));

        hostStyled = view.Style.ElementsStyled;
        hostPass = view.Layout.Pass;
        int painted = view.List.Painted;
        nested.Document.GetElementById("box")!.SetAttribute("style", "height: 30px");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal((hostStyled, hostPass, painted), (view.Style.ElementsStyled, view.Layout.Pass, view.List.Painted));
        Assert.Equal(nestedPass + 1, nested.Layout.Pass);

        // The host's change lays the nested document out again only when its frame's size changes.
        nestedPass = nested.Layout.Pass;
        Frame(document).SetAttribute("style", "margin-left: 20px");
        view.Update(400, 300);
        Assert.Equal(nestedPass, nested.Layout.Pass);
        Frame(document).SetAttribute("style", "width: 250px");
        view.Update(400, 300);
        Assert.Equal(nestedPass + 1, nested.Layout.Pass);
        Assert.Equal(125 * 64, nested.Layout.BoxOf(nested.Document.GetElementById("box")!).Width);
    }

    [Fact]
    public void ATransformInsideTheFrameRewritesMatricesWithoutComposingAgain()
    {
        (Document document, DocumentView view, _) = Load(Host("""<iframe src="nested.html"></iframe>"""));
        DocumentView nested = view.Frames.ViewOf(Frame(document))!;
        int painted = view.FrameList.Painted, rewritten = view.FrameList.TransformsRewritten;
        nested.Document.GetElementById("turn")!.SetAttribute("style", "transform: rotate(20deg)");
        Assert.Equal(ViewChange.Transformed, view.Update(400, 300));
        Assert.Equal(painted, view.FrameList.Painted);
        Assert.Equal(rewritten + 1, view.FrameList.TransformsRewritten);
        Affine own = nested.List.Transforms[0].Matrix, composed = view.FrameList.Transforms[^1].Matrix;
        Assert.Equal((own.A, own.B), (composed.A, composed.B));
    }

    [Fact]
    public void AHiddenFrameCostsNothingAndIsBroughtUpToDateWhenShown()
    {
        (Document document, DocumentView view, _) = Load(Host("""<iframe id="f" src="nested.html"></iframe>"""));
        Element frame = Frame(document);
        DocumentView nested = view.Frames.ViewOf(frame)!;
        frame.SetAttribute("style", "display: none");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Same(view.List, view.FrameList);
        int styled = nested.Style.ElementsStyled, pass = nested.Layout.Pass;
        Element box = nested.Document.GetElementById("box")!;
        for (int i = 0; i < 10; i++)
        {
            box.SetAttribute("style", $"height: {10 + i}px");          // edits still reach its DOM
            view.Update(400, 300);
        }
        Assert.Equal((styled, pass), (nested.Style.ElementsStyled, nested.Layout.Pass));
        Assert.False(view.NeedsFrames);

        frame.SetAttribute("style", "");
        view.Update(400, 300);
        Assert.Equal(pass + 1, nested.Layout.Pass);
        Assert.Equal(19 * 64, nested.Layout.BoxOf(box).Height);
        Assert.NotSame(view.List, view.FrameList);
        Assert.Same(nested, view.Frames.ViewOf(frame));

        frame.Parent!.RemoveChild(frame);                       // removed: its document goes, as HTML discards a removed iframe's (WE7)
        view.Update(400, 300);
        Assert.Same(view.List, view.FrameList);
        Assert.Null(view.Frames.ViewOf(frame));
        Assert.False(view.Frames.Close(frame));
    }

    /// <summary>Tech-Debt S151: closed while shown, then removed, the frame left no frames to update and its composed list in use.</summary>
    [Fact]
    public void AFrameClosedWhileShownThenRemovedStopsComposing()
    {
        (Document document, DocumentView view, _) = Load(Host("""<iframe id="f" src="nested.html"></iframe>"""));
        Element frame = Frame(document);
        Assert.NotSame(view.List, view.FrameList);

        Assert.True(view.Frames.Close(frame));
        frame.Parent!.RemoveChild(frame);
        Assert.True(view.Update(400, 300) >= ViewChange.Repainted);
        Assert.Same(view.List, view.FrameList);
        Assert.False(view.Frames.Composing);
    }

    [Fact]
    public void IdleFramesAllocateNothing()
    {
        string frames = string.Concat(Enumerable.Range(0, 10).Select(i => $"""<iframe src="nested.html" style="{(i % 2 == 0 ? "display: none" : "height: 20px")}"></iframe>"""));
        (Document document, DocumentView view, _) = Load(Host(frames));
        for (int i = 0; i < 10; i++)
            view.Update(400, 300);
        int changed = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            changed += view.Update(400, 300) != ViewChange.None ? 1 : 0;
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, changed);
        Assert.False(view.NeedsFrames);
        Assert.Equal(5, view.FrameList.Commands.Count(c => c.Kind == DisplayCommandKind.Rect && c.Color == 0xFDF6E3FFu));
    }

    /// <summary>
    /// An update of a page whose scripts only looked at it (Memory-Plan.md ME19): an inline svg and style elements without
    /// text or with several texts, whose key and drawings were gathered anew each time. A text changed there is still seen.
    /// </summary>
    [Fact]
    public void AnUpdateThatFindsNothingChangedAllocatesNothing()
    {
        const string Body = """<svg width="10" height="10"><rect width="10" height="10"></rect></svg><style></style><style id="texts">p { width: 10px }</style><p id="p">x</p>""";
        DocumentView view = DocumentLoader.Load("host.html", Host(Body), TextPorts.Vendored, new MemoryResources([]), new Diagnostics());
        Document document = view.Document;
        view.Update(400, 300);
        Element texts = document.GetElementById("texts")!, p = document.GetElementById("p")!;
        TextNode last = document.CreateText("p { width: 20px }");
        texts.AppendChild(last);
        int Width()
        {
            view.Update(400, 300);
            return view.Layout.BoxOf(p).Width / LayoutUnits.PerPixel;
        }
        Assert.Equal(20, Width());
        view.Update(400, 300);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            view.Update(400, 300);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        last.Data = "p { width: 30px }";
        Assert.Equal(30, Width());
        texts.AppendChild(document.CreateText("p { width: 40px }"));
        Assert.Equal(40, Width());
        texts.RemoveChild(texts.LastChild!);
        Assert.Equal(30, Width());
        texts.RemoveChild(last);
        Assert.Equal(10, Width());
    }

    [Fact]
    public void ASourceChangeLoadsAnotherDocumentAndAFragmentScrollsToItsTarget()
    {
        var files = new Dictionary<string, string>
        {
            ["nested.html"] = Nested,
            ["long.html"] = """
                <!DOCTYPE html>
                <html><head><style>body { margin: 0; } div { height: 100px; }</style></head>
                <body><div>one</div><div>two</div><div id="three">three</div><div>four</div></body></html>
                """,
        };
        (Document document, DocumentView view, MemoryResources resources) = Load(Host("""<iframe src="nested.html"></iframe>"""), files);
        Element frame = Frame(document);
        DocumentView first = view.Frames.ViewOf(frame)!;
        frame.SetAttribute("src", "long.html#three");
        Assert.NotEqual(ViewChange.None, view.Update(400, 300));
        DocumentView second = view.Frames.ViewOf(frame)!;
        Assert.NotSame(first, second);
        Assert.Equal((0, 200), second.Scroll.Offset(second.Document.DocumentElement!));
        Assert.True(second.Document.GetElementById("three")!.State.HasFlag(ElementState.Target));
        Assert.Equal(2, resources.Loads);
        frame.SetAttribute("src", "missing.html");
        view.Update(400, 300);
        Assert.Null(view.Frames.ViewOf(frame));
        Assert.Same(view.List, view.FrameList);
    }

    /// <summary>
    /// The host's store adopts the images a frame's document draws; once the frame shows another, it forgets them, and
    /// with them the document left. It held every document a frame ever showed: the browser's left pages, their scripts
    /// included (blazor-native-browser Tech-Debt J38).
    /// </summary>
    [Fact]
    public void ADocumentAFrameLeftIsNotHeldThroughTheHostsImages()
    {
        var files = new Dictionary<string, string>
        {
            ["nested.html"] = Nested,
            ["pictures.html"] = """
                <!DOCTYPE html>
                <html><head><style>body { margin: 0; }</style></head>
                <body><img src="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="></body></html>
                """,
        };
        (Document document, DocumentView view, _) = Load(Host("""<iframe src="pictures.html"></iframe>"""), files);
        Element frame = Frame(document);
        ImageStore images = view.Layout.Images!;
        int adopted = images.Count;
        Assert.True(adopted > 0, "the frame's image was not adopted");
        WeakReference left = WeakDocumentOf(view, frame);

        frame.SetAttribute("src", "nested.html");
        view.Update(400, 300);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(left.IsAlive, "the document the frame left is still held");
        var released = new List<int>();
        Assert.True(images.TakeReleased(released));
        Assert.Equal(0, images[released[0]].Width);
        Assert.False(images.TakeReleased(released));
    }

    /// <summary>
    /// A frame inside a frame: once the inner frame shows another document, the outer document's store releases what it
    /// adopted from it, and the host's store forgets its adoption of those ids. The host kept them, and through an inline
    /// svg's scene the document left: the browser chrome held 41 of Speedometer's left realms so (Memory-Plan §9).
    /// </summary>
    [Fact]
    public void ADocumentAFrameInAFrameLeftIsNotHeldThroughTheHostsImages()
    {
        var files = new Dictionary<string, string>
        {
            ["nested.html"] = Nested,
            ["page.html"] = """
                <!DOCTYPE html>
                <html><head><style>body { margin: 0; } iframe { display: block; border: 0; }</style></head>
                <body><iframe src="pictures.html"></iframe></body></html>
                """,
            ["pictures.html"] = """
                <!DOCTYPE html>
                <html><head><style>body { margin: 0; }</style></head>
                <body><svg width="20" height="20"><rect width="20" height="20" fill="#268bd2"/></svg></body></html>
                """,
        };
        (Document document, DocumentView view, _) = Load(Host("""<iframe src="page.html"></iframe>"""), files);
        DocumentView page = view.Frames.ViewOf(Frame(document))!;
        Element inner = Frame(page.Document);
        ImageStore images = view.Layout.Images!;
        Assert.Contains(Enumerable.Range(0, images.Count), id => images[id].Scene != null);
        WeakReference left = WeakDocumentOf(page, inner);

        inner.SetAttribute("src", "nested.html");
        view.Update(400, 300);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.DoesNotContain(Enumerable.Range(0, images.Count), id => images[id].Scene != null);
        Assert.False(left.IsAlive, "the document the inner frame left is still held");
        var released = new List<int>();
        Assert.True(images.TakeReleased(released));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WeakDocumentOf(DocumentView view, Element frame) => new WeakReference(view.Frames.ViewOf(frame)!.Document);

    /// <summary>
    /// A frame with no <c>src</c> navigated before the page's first update (the browser's <c>srcdoc</c> frame, whose document
    /// it made at once) shows that navigation; one never navigated shows nothing.
    /// </summary>
    [Fact]
    public void AFrameWithNoSourceNavigatedBeforeItIsFirstShownShowsTheNavigation()
    {
        var resources = new MemoryResources(new Dictionary<string, string> { ["nested.html"] = Nested });
        (Document document, DocumentView view) = MarkupPage.Load(Host("""<iframe srcdoc="made by the host"></iframe><iframe></iframe>"""), v =>
        {
            v.Frames.Resolver = DocumentLoader.Resolver("host.html", TextPorts.Vendored, resources, new Diagnostics());
            Assert.True(v.Frames.Navigate(Frame(v.Document, 0), "nested.html"));
        });
        Assert.NotNull(view.Frames.ViewOf(Frame(document, 0)));
        Assert.Null(view.Frames.ViewOf(Frame(document, 1)));
    }

    /// <summary>
    /// A nested document without a background is transparent over its page, but opaque where its frame element's used
    /// colour scheme differs from its root's (CSS Color Adjust 1 §2.2): a light page in a dark page's frame, as Chromium.
    /// </summary>
    [Fact]
    public void ANestedCanvasIsOpaqueWhereTheFramesSchemeDiffersFromItsRoots()
    {
        var files = new Dictionary<string, string> { ["plain.html"] = "<!DOCTYPE html><html><body><p>light</p></body></html>" };
        (Document document, DocumentView view, _) = Load(Host("""<iframe src="plain.html"></iframe><iframe src="plain.html" style="color-scheme: dark"></iframe>"""), files);
        static bool Opaque(DocumentView nested) => nested.List.Commands is [{ Kind: DisplayCommandKind.Rect, Rect.X: 0, Rect.Y: 0, Color: 0xFFFFFFFFu } first, ..]
                                                   && first.Rect.Width == nested.List.Width && first.Rect.Height == nested.List.Height;
        Assert.False(Opaque(view.Frames.ViewOf(Frame(document, 0))!));
        Assert.True(Opaque(view.Frames.ViewOf(Frame(document, 1))!));

        Frame(document, 1).SetAttribute("style", "color-scheme: light");
        view.Update(400, 300);
        Assert.False(Opaque(view.Frames.ViewOf(Frame(document, 1))!));
    }

    [Fact]
    public void ADocumentThatFramesItselfStopsAtTheDepthLimit()
    {
        string self = Host("""<iframe src="self.html" style="width: 100px; height: 80px"></iframe>""");
        (_, DocumentView view, MemoryResources resources) = Load(self, new Dictionary<string, string> { ["self.html"] = self });
        Assert.Equal(DocumentFrames.MaxDepth, resources.Loads);
    }

    [Fact]
    public void AFrameInsideATransformIsDrawnThroughIt()
    {
        (Document document, DocumentView view, _) = Load(Host("""<div id="t"><iframe src="nested.html"></iframe></div>""", "#t { transform: translateX(40px); }"));
        DisplayList list = view.FrameList;
        int push = list.Commands.FindIndex(c => c.Kind == DisplayCommandKind.PushTransform);
        int canvas = list.Commands.FindIndex(c => c.Kind == DisplayCommandKind.Rect && c.Color == 0xFDF6E3FFu);
        int pop = list.Commands.FindIndex(c => c.Kind == DisplayCommandKind.PopTransform);
        Assert.True(push < canvas && canvas < pop, DisplayListDump.Write(list, TextPorts.Vendored));
        DocumentView nested = view.Frames.ViewOf(Frame(document))!;
        LayoutRect frame = view.Layout.BoxOf(Frame(document));
        AssertMovedWith(nested.List.Transforms[0].Matrix, list.Transforms[^1].Matrix, frame.X / 64, frame.Y / 64, shiftX: 40);
    }

    /// <summary>
    /// A nested matrix composed: a nested point, moved to the frame at (<paramref name="x"/>, <paramref name="y"/>) as its
    /// commands are, lands where <paramref name="own"/> put it, moved too (and by the host's transform's shift). Before
    /// Mirror-Plan N6 the composed matrix was taken about the nested origin, which a frame away from the host's origin drew
    /// rotated and scaled content off its place (UiDemo's meters in a view: clipped away by their tracks).
    /// </summary>
    private static void AssertMovedWith(Affine own, Affine composed, float x, float y, float shiftX = 0)
    {
        foreach ((float px, float py) in new[] { (0f, 0f), (10f, 7f), (-3f, 25f) })
        {
            (float ex, float ey) = own.Apply(px, py);
            (float ax, float ay) = composed.Apply(px + x, py + y);
            Assert.Equal(ex + x + shiftX, ax, 3);
            Assert.Equal(ey + y, ay, 3);
        }
    }

    /// <summary>
    /// ER32 and ER8 measured: a host text change (a clock's tick) beside a frame of a small and of a large nested document,
    /// and with ten hidden frames; the nested document is neither styled nor laid out, so what grows with it is composing
    /// its list into the frame's (copied, not painted).
    /// </summary>
    [Fact]
    public void AHostTextChangeDoesNotRestyleOrLayOutTheNestedDocument()
    {
        string Large(int rows) => "<!DOCTYPE html><html><head><style>body { margin: 0; } .r { height: 12px; font-size: 10px; }</style></head><body>"
            + string.Concat(Enumerable.Range(0, rows).Select(i => $"<div class=\"r\">row {i}</div>")) + "</body></html>";
        foreach ((string name, string frames, int rows) in new[]
        {
            ("no frame", "", 0),
            ("a small nested document", """<iframe src="nested.html" style="height: 200px"></iframe>""", 10),
            ("a large nested document", """<iframe src="nested.html" style="height: 200px"></iframe>""", 2000),
            ("ten hidden frames", string.Concat(Enumerable.Repeat("""<iframe src="nested.html" style="display: none"></iframe>""", 10)), 2000),
        })
        {
            (Document document, DocumentView view, _) = Load(Host(frames), new Dictionary<string, string> { ["nested.html"] = Large(rows) });
            var clock = (TextNode)document.GetElementById("clock")!.FirstChild!;
            DocumentView nested = frames.Length > 0 ? view.Frames.ViewOf(Frame(document)) : null;
            int nestedStyled = nested?.Style.ElementsStyled ?? 0, nestedPass = nested?.Layout.Pass ?? 0;
            var times = new List<double>();
            double frameTimes = 0;
            for (int i = 0; i < 200; i++)
            {
                clock.Data = $"12:{i % 60:00}";
                long start = Stopwatch.GetTimestamp();
                view.Update(400, 300);
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                frameTimes += view.FramesMilliseconds;
            }
            times.Sort();
            if (nested != null)
                Assert.Equal((nestedStyled, nestedPass), (nested.Style.ElementsStyled, nested.Layout.Pass));
            output.WriteLine($"{name}: a host text change {times[100]:F3} ms median ({times[180]:F3} ms at the 90th percentile), frames and composition {frameTimes / 200:F3} ms, {view.FrameList.Commands.Count} commands composed");
        }
    }

    /// <summary>
    /// ER7's other half measured: a change inside a nested document beside a small and a large host page; the host is
    /// neither styled nor laid out nor painted, so what grows with it is composing what its viewport shows of its list.
    /// </summary>
    [Fact]
    public void ANestedChangeDoesNotRestyleOrLayOutThePage()
    {
        foreach (int rows in new[] { 10, 2000 })
        {
            string page = Host("""<iframe src="nested.html" style="height: 100px"></iframe>"""
                + string.Concat(Enumerable.Range(0, rows).Select(i => $"<div class=\"r\">row {i}</div>")), ".r { height: 12px; font-size: 10px; }");
            (Document document, DocumentView view, _) = Load(page);
            Element box = view.Frames.ViewOf(Frame(document))!.Document.GetElementById("box")!;
            int styled = view.Style.ElementsStyled, pass = view.Layout.Pass, painted = view.List.Painted;
            var times = new List<double>();
            for (int i = 0; i < 200; i++)
            {
                box.SetAttribute("style", $"height: {10 + i % 20}px");
                long start = Stopwatch.GetTimestamp();
                view.Update(400, 300);
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            times.Sort();
            Assert.Equal((styled, pass, painted), (view.Style.ElementsStyled, view.Layout.Pass, view.List.Painted));
            output.WriteLine($"a page of {rows} rows: a nested layout change {times[100]:F3} ms median ({times[180]:F3} ms at the 90th percentile), {view.FrameList.Commands.Count} commands composed");
        }
    }
}
