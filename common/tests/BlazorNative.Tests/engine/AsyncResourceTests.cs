using System.Collections.Concurrent;
using System.Text;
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

    /// <summary>
    /// A <c>font-display: swap</c> face does not hold the first view back: its text is laid out with the fallback, and the
    /// face swapped in once it arrives; an <c>auto</c> face is waited for, as before (CSS Fonts 4 §4.9).
    /// </summary>
    [Fact]
    public async Task ASwapFaceIsDrawnWithAFallbackUntilItArrives()
    {
        var port = new GatedPort(new()
        {
            [Base + "a.css"] = """
                @font-face { font-family: Swapped; src: url(swap.ttf); font-weight: 900; font-display: swap; }
                @font-face { font-family: Awaited; src: url(block.ttf); font-weight: 900; }
                """,
        });
        byte[] icons = File.ReadAllBytes(Repository.ReferencePages("fa-solid-900.ttf"));
        port.Binary[Base + "swap.ttf"] = icons;
        port.Binary[Base + "block.ttf"] = icons;
        port.Immediate.Add(Base + "a.css");                                 // ends before the loader first looks: read all the same
        var diagnostics = new Diagnostics();
        const string Icons = "\uf015\uf007\uf015";
        Task<DocumentView> loading = DocumentLoader.LoadAsync(Base + "page.html", $"""
            <!DOCTYPE html>
            <html><head><link rel="stylesheet" href="a.css" /></head><body><span id="s" style="font-family: Swapped, Liberation Mono; font-weight: 900">{Icons}</span></body></html>
            """, TextPorts.Vendored, port, diagnostics);
        await Until(() => port.Asked.Contains(Base + "swap.ttf") && port.Asked.Contains(Base + "block.ttf"), () => $"{string.Join(", ", port.Asked)}; {loading.Status}");
        await Task.Delay(50);
        Assert.False(loading.IsCompleted);                                  // the auto face is waited for
        port.Release(Base + "block.ttf");
        DocumentView view = await loading.WaitAsync(TimeSpan.FromSeconds(10));   // the swap face is not
        view.Update(640, 400);
        Assert.Equal("Awaited 900", Assert.Single(Assert.IsType<BlazorNative.Text.FontScope>(view.Layout.Text).Faces).ToString());
        Element span = view.Document.GetElementById("s")!;
        float fallback = view.Layout.BoxOf(span).Width;
        Assert.DoesNotContain(Messages(diagnostics), m => m.Contains("Swapped"));   // on its way, not missing

        port.Release(Base + "swap.ttf");
        await Until(() => { view.Update(640, 400); return view.Layout.Text is BlazorNative.Text.FontScope { Faces.Count: 2 }; });
        Assert.NotEqual(fallback, view.Layout.BoxOf(span).Width);
    }

    private static List<string> Messages(Diagnostics diagnostics)
    {
        var messages = new List<string>();
        foreach (Diagnostic diagnostic in diagnostics)
            messages.Add(diagnostic.Message);
        return messages;
    }
}
