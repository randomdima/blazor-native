using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// Images nothing shows any more (Memory-Plan.md ME12): their pixels, textures and encoded bytes go after a while, those
/// still used stay, and one shown again is loaded again. Drawn on lavapipe.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed class ImageReleaseTests
{
    /// <summary>PNGs of one colour, <c>N.png</c> at the size its folder names (<c>800x600/N.png</c>), and what was loaded and forgotten.</summary>
    private sealed class Pngs : IResourcePort
    {
        public readonly List<string> Loaded = [], Forgotten = [];
        public readonly Dictionary<string, string> Pages = [];

        public string Locate(string url, string documentLocation) => url;

        public byte[] Load(string url, string documentLocation)
        {
            if (Pages.TryGetValue(url, out string page))
                return Encoding.UTF8.GetBytes(page);
            lock (Loaded)
                Loaded.Add(url);
            string[] parts = url[..^".png".Length].Split('/', 'x');
            return Png(int.Parse(parts[0]), int.Parse(parts[1]), Red(int.Parse(parts[2])));
        }

        public void Forget(string url, string documentLocation) => Forgotten.Add(url);

        public static byte Red(int n) => (byte)(4 * n + 3);
    }

    private long _now = 1_000_000;

    private UiPage Page(Pngs port, string body)
    {
        var text = (TextPort)TextPorts.Vendored;
        Document document = MarkupParser.Parse($"<!DOCTYPE html><html><head><style>body {{ margin: 0; }} iframe {{ border: 0; }}</style></head><body>{body}</body></html>", "page.html", new AtomTable(), new Diagnostics())!;
        var page = new UiPage("page.html", document, port, text, new GlyphCache(text));
        page.Images.Clock = () => _now;
        return page;
    }

    private static int Held(ImageStore images) => Enumerable.Range(0, images.Count).Count(i => images[i].Rgba.Length > 0);
    private static long Bytes(ImageStore images) => Enumerable.Range(0, images.Count).Sum(i => (long)images[i].Rgba.Length);

    private static void Show(UiPage page, UiRenderer renderer)
    {
        for (int i = 0; i < 3000; i++)
        {
            page.Render(renderer, 100, 50);
            if (!page.Loading)
                return;
            Thread.Sleep(2);
        }
        Assert.Fail("an image did not arrive");
    }

    /// <summary>The review's page: one <c>img</c> shown 60 images of 800 × 600 in turn, four a second, kept all 60 (110.6 MiB of pixels, and as much on the GPU).</summary>
    [Fact]
    public void AnImgShownSixtyImagesInTurnKeepsTheOneItShows()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs();
        UiPage page = Page(port, """<img id="a" src="800x600/0.png" width="800" height="600">""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, 100, 50);
        Element img = page.Document.GetElementById("a")!;
        const long Image = 800 * 600 * 4;
        for (int i = 0; i < 60; i++)
        {
            img.SetAttribute(KnownAtoms.Src, $"800x600/{i}.png");
            Show(page, renderer);
            Assert.Equal((uint)Pngs.Red(i) << 16, target.Render(renderer)[0] & 0xFFFFFF);
            _now += 250;
            // Past the budget an image goes 2 s after its last use, seen at a sweep a second.
            Assert.True(Bytes(page.Images) <= ImageStore.MaxUnusedBytes + 14 * Image, $"{Bytes(page.Images)} B held at image {i}");
        }
        Assert.InRange(Held(page.Images), 2, 32);

        Idle(page, renderer);
        renderer.FreeReleased();
        Assert.Equal(1, Held(page.Images));
        Assert.Equal(1, renderer.TextureCount);
        Assert.Equal(59, port.Forgotten.Count);
        Assert.DoesNotContain("800x600/59.png", port.Forgotten);
        Assert.Equal((uint)Pngs.Red(59) << 16, target.Render(renderer)[0] & 0xFFFFFF);

        img.SetAttribute(KnownAtoms.Src, "800x600/0.png");
        Show(page, renderer);
        Assert.Equal((uint)Pngs.Red(0) << 16, target.Render(renderer)[0] & 0xFFFFFF);
        Assert.Equal(2, port.Loaded.Count(url => url == "800x600/0.png"));
    }

    [Fact]
    public void AnImageSwappedBackSoonIsNotLoadedAgain()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs();
        UiPage page = Page(port, """<img id="a" src="80x60/0.png">""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        Element img = page.Document.GetElementById("a")!;
        foreach (string next in new[] { "80x60/0.png", "80x60/1.png", "80x60/0.png", "80x60/1.png" })
        {
            img.SetAttribute(KnownAtoms.Src, next);
            Show(page, renderer);
            _now += 10_000;
        }
        page.Render(renderer, 100, 50);
        Assert.Equal(["80x60/0.png", "80x60/1.png"], port.Loaded);
        Assert.Equal(2, Held(page.Images));

        Idle(page, renderer);
        Assert.Equal(1, Held(page.Images));
    }

    /// <summary>An image is used while an <c>img</c> in the document names it, though it has no box; a removed one's goes.</summary>
    [Fact]
    public void AHiddenImgKeepsItsImageAndARemovedOneDoesNot()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs();
        UiPage page = Page(port, """<img id="hidden" style="display: none" src="80x60/0.png"><img id="gone" src="80x60/1.png">""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        Show(page, renderer);
        Element gone = page.Document.GetElementById("gone")!;
        Element body = (Element)gone.Parent!;
        body.RemoveChild(gone);
        Idle(page, renderer);
        Assert.Equal(["80x60/1.png"], port.Forgotten);

        body.AppendChild(gone);
        Show(page, renderer);
        Assert.Equal(2, Held(page.Images));
    }

    /// <summary>
    /// A background is used while a box has it, in view or not; past a budget one no box has goes, below it an icon shown on
    /// hover stays decoded.
    /// </summary>
    [Fact]
    public void ABackgroundIsKeptWhileABoxHasIt()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs();
        UiPage page = Page(port, """
            <div id="a" style="height: 40px; background-image: url(1200x1000/1.png)"></div><div id="icon" style="height: 5px; background-image: url(16x16/2.png)"></div>
            <div style="height: 3000px"></div>
            """);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        Show(page, renderer);
        page.View.Scroll.ScrollTo(page.Document.DocumentElement, 0, 2000);
        Idle(page, renderer);
        Assert.Empty(port.Forgotten);

        page.Document.GetElementById("icon")!.RemoveAttribute(KnownAtoms.Style);
        Idle(page, renderer);
        Assert.Empty(port.Forgotten);

        page.Document.GetElementById("a")!.SetAttribute(KnownAtoms.Style, "height: 40px");
        Idle(page, renderer);
        Assert.Equal(["1200x1000/1.png"], port.Forgotten);
    }

    /// <summary>A frame's document releases into its host's store, which draws it, though the host composes nothing anew.</summary>
    [Fact]
    public void AFramesUnusedImageLeavesItsHostsStoreToo()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        var port = new Pngs { Pages = { ["frame.html"] = """<!DOCTYPE html><html><body><img id="a" src="80x60/0.png"></body></html>""" } };
        UiPage page = Page(port, """<iframe id="f" src="frame.html" width="90" height="70"></iframe>""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        Show(page, renderer);
        DocumentView nested = page.View.Frames.ViewOf(page.Document.GetElementById("f")!)!;
        nested.Layout.Images!.Clock = () => _now;
        nested.Layout.Images.Follow(nested.Document, "frame.html", port, new Diagnostics());
        Assert.Equal(1, Held(page.Images));
        nested.Document.GetElementById("a")!.SetAttribute(KnownAtoms.Src, "80x60/1.png");
        Show(page, renderer);
        Assert.Equal(2, Held(page.Images));
        Idle(page, renderer);
        Assert.Equal(1, Held(page.Images));
        renderer.FreeReleased();
        Assert.Equal(1, renderer.TextureCount);
    }

    /// <summary>A look after the last change, then one when what it found unused is due.</summary>
    private void Idle(UiPage page, UiRenderer renderer)
    {
        page.Render(renderer, 100, 50);
        _now += 1_000;
        page.Render(renderer, 100, 50);
        _now += ImageStore.KeepUnusedMilliseconds;
        page.Render(renderer, 100, 50);
    }

    private static byte[] Png(int width, int height, byte red)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);
        var rows = new byte[height * (1 + width * 3)];
        for (int i = 0; i < rows.Length; i++)
            rows[i] = i % (1 + width * 3) % 3 == 1 ? red : (byte)0;
        var data = new MemoryStream();
        using (var deflate = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(rows);
        return [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, .. Chunk("IHDR", header), .. Chunk("IDAT", data.ToArray()), .. Chunk("IEND", [])];
    }

    /// <summary>A chunk with a CRC of 0: the decoder does not check it.</summary>
    private static byte[] Chunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        return chunk;
    }
}
