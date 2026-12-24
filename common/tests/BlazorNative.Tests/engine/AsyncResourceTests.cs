using System.Collections.Concurrent;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Html;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>
/// The asynchronous resource port (Web-Pages-Plan.md WE1; Browser-Requirements.md WR11, WR12): a document over a port
/// that loads over time shows once what blocks rendering arrived, before its images; images, backgrounds and sheets a
/// later change links arrive without blocking the document's thread, each laid out or repainted at the next update.
/// </summary>
[Collection(TextPorts.Collection)]
public class AsyncResourceTests
{
    private const string Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40\" height=\"20\" viewBox=\"0 0 40 20\"><rect width=\"40\" height=\"20\" fill=\"#ff0000\"/></svg>";

    /// <summary>A network stand-in: each resource is answered when the test releases it (<see cref="Release"/>), or at once when <see cref="Immediate"/>.</summary>
    private sealed class GatedPort(Dictionary<string, string> files) : IResourcePort
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();
        private readonly ConcurrentQueue<string> _asked = new();

        public HashSet<string> Immediate { get; } = new(StringComparer.Ordinal);

        /// <summary>Files served as they are (fonts), beside the text ones.</summary>
        public Dictionary<string, byte[]> Binary { get; } = new(StringComparer.Ordinal);

        public string[] Asked => [.. _asked];

        public bool Asynchronous => true;

        public string Locate(string url, string documentLocation) => new Uri(new Uri(documentLocation), url).AbsoluteUri;

        public byte[] Load(string url, string documentLocation) => throw new InvalidOperationException("the engine read a network port synchronously");

        public void Release(string location) => Gate(location).TrySetResult();

        private TaskCompletionSource Gate(string location) => _gates.GetOrAdd(location, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public async Task<ResourceResponse> FetchAsync(string url, string documentLocation, ResourceDestination destination, CancellationToken cancellation)
        {
            string location = Locate(url, documentLocation);
            _asked.Enqueue(location);
            if (!Immediate.Contains(location))
                await Gate(location).Task.WaitAsync(cancellation);
            if (Binary.TryGetValue(location, out byte[] bytes))
                return new ResourceResponse(location, bytes);
            return files.TryGetValue(location, out string text)
                ? new ResourceResponse(location, Encoding.UTF8.GetBytes(text)) { ContentType = "text/plain" }
                : throw new FileNotFoundException($"{location}: HTTP 404", location);
        }
    }

    private const string Base = "https://site.test/";

    private static async Task Until(Func<bool> condition, Func<string> state = null)
    {
        bool met = condition();
        for (int i = 0; i < 1000 && !met; i++)
        {
            await Task.Delay(10);
            met = condition();
        }
        Assert.True(met, state?.Invoke());
    }

    [Fact]
    public async Task ADocumentShowsOnceItsSheetsArrivedBeforeItsImages()
    {
        var port = new GatedPort(new()
        {
            [Base + "a.css"] = "@import 'b.css'; p { color: rgb(1, 2, 3); }",
            [Base + "b.css"] = "img { display: block; }",
            [Base + "dot.svg"] = Svg,
        });
        Task<DocumentView> loading = DocumentLoader.LoadAsync(Base + "page.html", """
            <!DOCTYPE html>
            <html><head><link rel="stylesheet" href="a.css" /></head><body><p id="p">text</p><img id="i" src="dot.svg" alt="" /></body></html>
            """, TextPorts.Vendored, port, new Diagnostics());
        await Until(() => port.Asked.Contains(Base + "a.css"));
        Assert.False(loading.IsCompleted);                                  // a head sheet blocks rendering
        port.Release(Base + "a.css");
        await Until(() => port.Asked.Contains(Base + "b.css"));
        Assert.False(loading.IsCompleted);                                  // and so does its import
        port.Release(Base + "b.css");
        DocumentView view = await loading.WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => port.Asked.Length == 3, () => string.Join(", ", port.Asked));   // the image begun at once, not awaited
        Assert.Equal(["https://site.test/a.css", "https://site.test/b.css", "https://site.test/dot.svg"], port.Asked);
        Assert.True(view.Loading);

        int arrived = 0;
        view.Layout.Images!.Arrived = () => Interlocked.Increment(ref arrived);
        view.Update(400, 300);
        Element img = view.Document.GetElementById("i")!, p = view.Document.GetElementById("p")!;
        Assert.Equal(0x010203FFu, p.Style!.Color.Rgba);
        Assert.Equal(0, view.Layout.BoxOf(img).Width);

        port.Release(Base + "dot.svg");
        await Until(() => Volatile.Read(ref arrived) > 0 && view.Update(400, 300) == ViewChange.LaidOut);
        Assert.Equal(40 * LayoutUnits.PerPixel, view.Layout.BoxOf(img).Width);
        Assert.False(view.Loading);
    }

    [Fact]
    public async Task ABackgroundIsFetchedWhenPaintAsksAndRepaintsOnArrival()
    {
        var port = new GatedPort(new() { [Base + "bg.svg"] = Svg });
        DocumentView view = (await DocumentLoader.LoadAsync(Base + "page.html", """
            <!DOCTYPE html>
            <html><head><style>#d { width: 40px; height: 20px; background-image: url(bg.svg); }</style></head><body><div id="d"></div></body></html>
            """, TextPorts.Vendored, port, new Diagnostics()))!;
        view.Update(400, 300);
        await Until(() => port.Asked.Length > 0);                           // a fetch begins on the pool
        Assert.Equal([Base + "bg.svg"], port.Asked);
        int images = Commands(view);
        Assert.True(view.Loading);

        port.Release(Base + "bg.svg");
        await Until(() => { view.Update(400, 300); return Commands(view) > images; });
        Assert.False(view.Loading);
    }

    private static int Commands(DocumentView view) => view.List.Commands.Count(c => c.Kind is DisplayCommandKind.Image or DisplayCommandKind.Tiles);

    [Fact]
    public async Task ASheetALaterChangeLinksArrivesWithoutBlocking()
    {
        var port = new GatedPort(new() { [Base + "late.css"] = "p { color: rgb(9, 8, 7); }" });
        DocumentView view = (await DocumentLoader.LoadAsync(Base + "page.html",
            "<!DOCTYPE html><html><head></head><body><p id=\"p\">text</p></body></html>", TextPorts.Vendored, port, new Diagnostics()))!;
        view.Update(400, 300);
        Element head = view.Document.DocumentElement!.FirstElementChild!, link = view.Document.CreateElement("link");
        link.SetAttribute("rel", "stylesheet");
        link.SetAttribute("href", "late.css");
        head.AppendChild(link);
        view.Update(400, 300);                                              // asks, does not wait
        await Until(() => port.Asked.Length == 1);
        Element p = view.Document.GetElementById("p")!;
        Assert.NotEqual(0x090807FFu, p.Style!.Color.Rgba);

        port.Release(Base + "late.css");
        await Until(() => { view.Update(400, 300); return p.Style!.Color.Rgba == 0x090807FFu; });
    }

    [Fact]
    public async Task AFailedImageIsBrokenAndReported()
    {
        var port = new GatedPort([]);
        port.Immediate.Add(Base + "gone.png");
        var diagnostics = new Diagnostics();
        DocumentView view = (await DocumentLoader.LoadAsync(Base + "page.html",
            "<!DOCTYPE html><html><head></head><body><img id=\"i\" src=\"gone.png\" alt=\"\" /></body></html>", TextPorts.Vendored, port, diagnostics))!;
        await Until(() => { view.Update(400, 300); return !view.Loading; });
        Assert.False(view.Layout.Images!.TryGet(view.Document.GetElementById("i"), out _, out _));
        var messages = new List<string>();
        foreach (Diagnostic diagnostic in diagnostics)
            messages.Add(diagnostic.Message);
        Assert.Contains(messages, m => m.Contains("gone.png") && m.Contains("404"));
    }

    [Fact]
    public async Task ASynchronousPortLoadsTheWholeDocumentAsBefore()
    {
        var files = new MemoryResources(new() { ["dot.svg"] = Svg });
        DocumentView view = (await DocumentLoader.LoadAsync("page.html",
            "<!DOCTYPE html><html><head></head><body><img id=\"i\" src=\"dot.svg\" alt=\"\" /></body></html>", TextPorts.Vendored, files, new Diagnostics()))!;
        Assert.False(view.Loading);
        Assert.True(view.Layout.Images!.TryGet(view.Document.GetElementById("i"), out _, out _));
    }

    [Fact]
    public async Task FetchedResourcesFetchOnceAndCancel()
    {
        var port = new GatedPort(new() { [Base + "a.css"] = "p {}", [Base + "b.css"] = "p {}" });
        var fetched = new FetchedResources(port);
        Assert.Throws<ResourcePendingException>(() => fetched.Load("a.css", Base));
        Task<ResourceResponse> again = fetched.FetchAsync("a.css", Base, ResourceDestination.Style, default);
        int version = fetched.Version;
        port.Release(Base + "a.css");
        Assert.Equal("p {}", Encoding.UTF8.GetString((await again).Body));
        await fetched.WhenSettled();
        Assert.Equal("p {}", Encoding.UTF8.GetString(fetched.Load("a.css", Base)));
        Assert.True(fetched.Version > version);
        Assert.Equal([Base + "a.css"], port.Asked);

        Task<ResourceResponse> cancelled = fetched.FetchAsync("b.css", Base, ResourceDestination.Style, default);
        fetched.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await fetched.WhenSettled();
        Assert.Equal(0, fetched.Pending);
        Assert.Throws<IOException>(() => fetched.Load("b.css", Base));
    }

    /// <summary>
    /// A sheet whose link the parser meets is fetched and parsed then, on the thread pool, into the document's atoms
    /// (Web-Pages-Plan.md WE32): the view takes it parsed, with what its parse reported; a link with a <c>media</c> is read
    /// as before, and so is a link that enters the tree later, which is prepared too.
    /// </summary>
    [Fact]
    public async Task ASheetIsParsedAsTheParserMeetsItsLink()
    {
        var port = new GatedPort(new()
        {
            [Base + "a.css"] = ".ahead, .parsed-ahead { color: rgb(1, 2, 3); } p { colour: red; }",
            [Base + "print.css"] = "p { color: rgb(4, 5, 6); }",
            [Base + "late.css"] = ".later, .parsed-later { background-color: rgb(7, 8, 9); }",
        });
        port.Immediate.UnionWith([Base + "a.css", Base + "print.css", Base + "late.css"]);
        var fetched = new FetchedResources(port);
        var parser = new HtmlDocumentParser("page.html");
        Document document = parser.Document;
        DocumentLoader.PrepareSheets(document, Base + "page.html", fetched);
        parser.Append("<!DOCTYPE html><html><head><link rel=stylesheet href=a.css><link rel=stylesheet href=print.css media=print></head><body><p id=p class=\"ahead later\">text</p>");
        parser.Run();
        await Until(() => document.Atoms.Find("parsed-ahead") != AtomTable.None);   // parsed before the parser ended, by no reader
        Assert.Equal([Base + "a.css"], port.Asked);

        Element link = document.CreateElement("link");
        link.SetAttribute("rel", "stylesheet");
        link.SetAttribute("href", "late.css");
        document.DocumentElement!.FirstElementChild!.AppendChild(link);
        await Until(() => document.Atoms.Find("parsed-later") != AtomTable.None);
        parser.Append("</body></html>");
        parser.Close();
        parser.Run();

        var diagnostics = new Diagnostics();
        DocumentView view = (await DocumentLoader.LoadAsync(Base + "page.html", document, TextPorts.Vendored, fetched, diagnostics).WaitAsync(TimeSpan.FromSeconds(10)))!;
        view.Update(400, 300);
        Element p = view.Document.GetElementById("p")!;
        Assert.Equal(0x010203FFu, p.Style!.Color.Rgba);
        Assert.Equal(0x070809FFu, p.Style!.BackgroundColor.Rgba);
        Assert.Equal([Base + "a.css", Base + "late.css", Base + "print.css"], port.Asked);
        Assert.Single(Messages(diagnostics), m => m.Contains("colour"));
    }

    private static int BytesHeld(FetchedResources fetched, string file)
    {
        var fetches = (System.Collections.IDictionary)typeof(FetchedResources).GetField("_fetches", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(fetched)!;
        object fetch = fetches[Base + file]!;
        return ((Task<ResourceResponse>)fetch.GetType().GetField("Task")!.GetValue(fetch)!)?.Result.Body.Length ?? 0;
    }

    private static Element Link(Document document, string id, string href, string media = null)
    {
        Element link = document.CreateElement("link");
        link.SetAttribute("id", id);
        link.SetAttribute("rel", "stylesheet");
        link.SetAttribute("href", href);
        if (media != null)
            link.SetAttribute("media", media);
        return link;
    }

    /// <summary>
    /// A sheet's bytes go once every sheet is parsed (Memory-Plan.md ME16), imports' too, and nothing asks for them again: a
    /// link's <c>media</c> changed, a second link and a new size take the sheet parsed.
    /// </summary>
    [Fact]
    public async Task AParsedSheetsBytesGoAndItsSheetServesLaterReaders()
    {
        var port = new GatedPort(new()
        {
            [Base + "a.css"] = "@import 'base.css'; p { color: rgb(1, 2, 3); }",
            [Base + "base.css"] = "p { background-color: rgb(7, 8, 9); }",
            [Base + "print.css"] = "p { color: rgb(4, 5, 6); } @media (min-width: 500px) { @media (min-height: 100px) { p { color: rgb(5, 5, 5); } } } @layer { p { color: red; } }",
        });
        port.Immediate.UnionWith([Base + "a.css", Base + "base.css", Base + "print.css"]);
        var fetched = new FetchedResources(port);
        DocumentView view = (await DocumentLoader.LoadAsync(Base + "page.html",
            "<!DOCTYPE html><html><head><link rel=\"stylesheet\" href=\"a.css\" /><link id=\"print\" rel=\"stylesheet\" href=\"print.css\" media=\"print\" /></head><body><p id=\"p\">text</p></body></html>",
            TextPorts.Vendored, fetched, new Diagnostics()).WaitAsync(TimeSpan.FromSeconds(10)))!;
        view.Update(400, 300);
        Element p = view.Document.GetElementById("p")!;
        Assert.Equal((0x010203FFu, 0x070809FFu), (p.Style!.Color.Rgba, p.Style.BackgroundColor.Rgba));
        Assert.All(["a.css", "base.css", "print.css"], file => Assert.Equal(0, BytesHeld(fetched, file)));

        CssStyleRule[] before = view.Sheets!.List[^1].Rules;
        view.Document.GetElementById("print")!.SetAttribute("media", "all");
        view.Update(400, 300);
        Assert.Equal(0x040506FFu, p.Style!.Color.Rgba);
        Assert.Same(before[0].Selectors, view.Sheets.List[^1].Rules[0].Selectors);
        view.Update(600, 300);
        Assert.Equal(0x050505FFu, p.Style!.Color.Rgba);     // its own @media, nested in the link's
        view.Document.GetElementById("print")!.SetAttribute("media", "(max-width: 550px)");
        view.Update(600, 300);
        Assert.Equal(0x010203FFu, p.Style!.Color.Rgba);

        view.Document.DocumentElement!.FirstElementChild!.AppendChild(Link(view.Document, "again", "print.css"));
        view.Update(600, 300);
        Assert.Equal(0x050505FFu, p.Style!.Color.Rgba);
        Assert.Equal([Base + "a.css", Base + "base.css", Base + "print.css"], port.Asked.Order());
    }

    /// <summary>
    /// A sheet whose bytes and rules are both gone is fetched again when linked again, its imports with it, whatever arrives
    /// in between; the sheets still linked stay as they were.
    /// </summary>
    [Fact]
    public async Task ASheetLinkedAgainAfterItWentIsFetchedAgain()
    {
        var port = new GatedPort(new()
        {
            [Base + "stays.css"] = "p { background-color: rgb(7, 8, 9); }",
            [Base + "a.css"] = "@import 'base.css'; p { color: rgb(1, 2, 3); }",
            [Base + "base.css"] = "p { border-top: 3px solid; }",
        });
        port.Immediate.UnionWith([Base + "stays.css", Base + "a.css", Base + "base.css"]);
        var fetched = new FetchedResources(port);
        DocumentView view = (await DocumentLoader.LoadAsync(Base + "page.html",
            "<!DOCTYPE html><html><head><link rel=\"stylesheet\" href=\"stays.css\" /><link id=\"a\" rel=\"stylesheet\" href=\"a.css\" /></head><body><p id=\"p\">text</p></body></html>",
            TextPorts.Vendored, fetched, new Diagnostics()).WaitAsync(TimeSpan.FromSeconds(10)))!;
        view.Update(400, 300);
        CssStyleSheet stays = view.Sheets!.List[1];
        Unlink(view);
        for (int i = 0; i < 10 && Parsed(fetched, view.Document); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(Parsed(fetched, view.Document));

        view.Document.DocumentElement!.FirstElementChild!.AppendChild(Link(view.Document, "b", "a.css"));
        Element p = view.Document.GetElementById("p")!;
        await Until(() => { view.Update(400, 300); return p.Style!.Color.Rgba == 0x010203FFu && p.Style.BorderTopWidth.Number == 3; });
        await fetched.WhenSettled();
        view.Update(400, 300);
        Assert.Same(stays, view.Sheets.List[1]);
        Assert.Equal(0, BytesHeld(fetched, "a.css"));
        Assert.Equal(0, BytesHeld(fetched, "base.css"));
        Assert.Equal([Base + "a.css", Base + "a.css", Base + "base.css", Base + "base.css", Base + "stays.css"], port.Asked.Order());

        // Their own methods: a debug-compiled caller's locals would hold the sheet.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static bool Parsed(FetchedResources fetched, Document document) => fetched.TryGetParsed(Base + "a.css", document.Atoms, out _);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Unlink(DocumentView view)
        {
            Element a = view.Document.GetElementById("a")!;
            ((Element)a.Parent!).RemoveChild(a);
            view.Update(400, 300);
        }
    }

    private const string Icons = "\uf015\uf007\uf015";

    /// <summary>A page of faces, its text in one of them each, over a port that gives a font when released.</summary>
    private static async Task<(GatedPort Port, DocumentView View, Diagnostics Diagnostics)> Faces(string css, string body)
    {
        var port = new GatedPort(new() { [Base + "a.css"] = css });
        byte[] icons = File.ReadAllBytes(Repository.ReferencePages("fa-solid-900.ttf"));
        foreach (string name in new[] { "swap", "block", "short", "unused", "latin", "icons" })
            port.Binary[$"{Base}{name}.ttf"] = icons;
        port.Immediate.Add(Base + "a.css");                                 // ends before the loader first looks: read all the same
        var diagnostics = new Diagnostics();
        DocumentView view = await DocumentLoader.LoadAsync(Base + "page.html",
            $"<!DOCTYPE html><html><head><link rel=\"stylesheet\" href=\"a.css\" /></head><body>{body}</body></html>", TextPorts.Vendored, port, diagnostics).WaitAsync(TimeSpan.FromSeconds(10));
        view!.Update(640, 400);
        return (port, view, diagnostics);
    }

    private static string[] Fonts(GatedPort port) => [.. port.Asked.Where(a => a.EndsWith(".ttf", StringComparison.Ordinal)).Select(a => a[Base.Length..]).Order()];

    /// <summary>Whether any glyph of <paramref name="id"/>'s text has ink.</summary>
    private static bool Inked(DocumentView view, string id)
    {
        var steps = new List<GlyphOutlineStep>();
        foreach (TextFragment fragment in view.Layout.FragmentsOf((TextNode)view.Document.GetElementById(id)!.FirstChild!))
        {
            foreach (TextGlyph glyph in fragment.Glyphs)
                view.Layout.Text.GlyphOutline(fragment.Font, glyph.Glyph, 16, steps);
        }
        return steps.Count > 0;
    }

    /// <summary>
    /// A face is fetched once text needs it (CSS Fonts 4 §4.2, Memory-Plan.md ME13): a style its rule is the best of its
    /// family for, a character of its <c>unicode-range</c>; a face no text needs never is.
    /// </summary>
    [Fact]
    public async Task OnlyTheFacesTextNeedsAreFetched()
    {
        (GatedPort port, DocumentView view, _) = await Faces("""
            @font-face { font-family: A; src: url(unused.ttf); font-weight: 400; }
            @font-face { font-family: A; src: url(block.ttf); font-weight: 900; }
            @font-face { font-family: Unused; src: url(unused.ttf); }
            @font-face { font-family: Split; src: url(icons.ttf); unicode-range: U+F000-F8FF; }
            @font-face { font-family: Split; src: url(latin.ttf); unicode-range: U+0-FF; }
            @font-face { font-family: Split; src: url(unused.ttf); unicode-range: U+400-4FF; }
            """, "<p id=\"a\" style=\"font-family: A; font-weight: 900\">text</p><p id=\"s\" style=\"font-family: Split\">text</p>");
        await Until(() => Fonts(port).Length == 2, () => string.Join(", ", port.Asked));
        Assert.Equal(["block.ttf", "latin.ttf"], Fonts(port));

        ((TextNode)view.Document.GetElementById("s")!.FirstChild!).Data = "text " + Icons;
        view.Update(640, 400);
        await Until(() => Fonts(port).Length == 3, () => string.Join(", ", port.Asked));
        Assert.Equal(["block.ttf", "icons.ttf", "latin.ttf"], Fonts(port));
    }

    /// <summary>
    /// <c>font-display</c> (CSS Fonts 4 §4.9): text whose face is on its way is laid out in the next one, seen at once for a
    /// <c>swap</c> face, after a short block period for <c>fallback</c> and <c>optional</c>, and after 3 s for <c>auto</c> and
    /// <c>block</c>; the face swapped in once it arrives.
    /// </summary>
    [Fact]
    public async Task TextWaitsForItsFaceAsFontDisplaySays()
    {
        (GatedPort port, DocumentView view, Diagnostics diagnostics) = await Faces("""
            @font-face { font-family: Swapped; src: url(swap.ttf); font-display: swap; }
            @font-face { font-family: Short; src: url(short.ttf); font-display: fallback; }
            @font-face { font-family: Awaited; src: url(block.ttf); }
            """, $"""
            <span id="swap" style="font-family: Swapped, Liberation Mono">text {Icons}</span>
            <span id="short" style="font-family: Short, Liberation Mono">text {Icons}</span>
            <span id="block" style="font-family: Awaited, Liberation Mono">text {Icons}</span>
            """);
        await Until(() => Fonts(port).Length == 3);
        Assert.Equal(["block.ttf", "short.ttf", "swap.ttf"], Fonts(port));
        Assert.True(Inked(view, "swap"));
        Assert.False(Inked(view, "block"));
        float fallback = Width("block");
        Assert.InRange(Width("swap"), fallback - 1, fallback + 1);          // laid out alike, seen or not
        await Until(() => { view.Update(640, 400); return Inked(view, "short"); });
        Assert.False(Inked(view, "block"));
        Assert.Equal(0, diagnostics.Count);                                 // on their way, not missing

        port.Release(Base + "block.ttf");
        await Until(() => { view.Update(640, 400); return Inked(view, "block"); });
        Assert.NotEqual(fallback, Width("block"));
        Assert.InRange(Width("swap"), fallback - 1, fallback + 1);
        port.Release(Base + "swap.ttf");
        port.Release(Base + "short.ttf");
        await Until(() => { view.Update(640, 400); return view.Layout.Text is BlazorNative.Text.FontScope { Faces.Count: 3 }; });
        Assert.Equal(Width("block"), Width("swap"));
        Assert.Equal(int.MaxValue, view.NextFrameMilliseconds);             // nothing waited for any more

        float Width(string id) => view.Layout.BoxOf(view.Document.GetElementById(id)!).Width;
    }

    /// <summary>A display list keeps the faces it draws with, whatever became of its view: its glyphs do not vanish from a frame drawn again.</summary>
    [Fact]
    public void AListStillHasItsFacesAfterItsViewIsGone()
    {
        DisplayList list = Painted();
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GlyphRun run = Assert.Single(list.Runs);
        Assert.Equal("Font Awesome 6 Free", ((BlazorNative.Text.TextPort)TextPorts.Vendored).Face(run.Font, 0, out _)?.FamilyName);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static DisplayList Painted()
        {
            DocumentView view = DocumentLoader.Load(Repository.ReferencePages("list.html"),
                $"<!DOCTYPE html><html><head><style>@font-face {{ font-family: F; src: url(fa-solid-900.ttf); }} p {{ font-family: F; }}</style></head><body><p>{Icons}</p></body></html>",
                TextPorts.Vendored, new FileResources(), new Diagnostics())!;
            view.Update(300, 150);
            return view.FrameList;
        }
    }

    /// <summary>The process's port keeps a document's faces only while the document lives (Tech-Debt E17); two documents share one.</summary>
    [Fact]
    public void AFaceGoesWithTheDocumentsThatUseIt()
    {
        var port = (BlazorNative.Text.TextPort)TextPorts.Vendored;
        string key = Repository.ReferencePages("faces.html") + "\nfa-solid-900.ttf";
        var second = new List<DocumentView>();
        WeakReference first = Two(second);
        Collect();
        Assert.False(first.IsAlive);
        Assert.NotNull(port.Loaded(key));
        second.Clear();
        Collect();
        Assert.Null(port.Loaded(key));

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Two(List<DocumentView> second)
        {
            (DocumentView a, DocumentView b) = (Page(), Page());
            Assert.Same(Font(a), Font(b));
            second.Add(b);
            return new WeakReference(a);
        }

        static BlazorNative.Text.Font Font(DocumentView view) => Assert.Single(((BlazorNative.Text.FontScope)view.Layout.Text).Faces).Font;

        static DocumentView Page()
        {
            DocumentView view = DocumentLoader.Load(Repository.ReferencePages("faces.html"),
                "<!DOCTYPE html><html><head><style>@font-face { font-family: F; src: url(fa-solid-900.ttf); } p { font-family: F; }</style></head><body><p>x</p></body></html>",
                TextPorts.Vendored, new FileResources(), new Diagnostics())!;
            view.Update(300, 150);
            return view;
        }

        static void Collect()
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
    }

    private static List<string> Messages(Diagnostics diagnostics)
    {
        var messages = new List<string>();
        foreach (Diagnostic diagnostic in diagnostics)
            messages.Add(diagnostic.Message);
        return messages;
    }
}
