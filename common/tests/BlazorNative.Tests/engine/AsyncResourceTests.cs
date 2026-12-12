using System.Collections.Concurrent;
using System.Text;
using BlazorNative.Dom;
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
}
