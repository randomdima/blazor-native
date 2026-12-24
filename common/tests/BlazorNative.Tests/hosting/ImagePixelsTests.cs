using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// Images decoded as they near the viewport and dropped, pixels and textures, long after they left it (Memory-Plan.md
/// ME15): decoded again from the bytes kept, never loaded again. Drawn on lavapipe, in a viewport of 100 × 50 whose margin
/// is <see cref="ImageStore.AheadPixels"/>.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed class ImagePixelsTests
{
    private const string Near = "100x100/1.png", Far = "100x100/2.png";
    private const int FarAt = 3_100;

    private long _now = 1_000_000;
    private readonly Pngs _port = new();

    private UiPage Page(string body, string styles = "")
    {
        var text = (TextPort)TextPorts.Vendored;
        Document document = MarkupParser.Parse($"<!DOCTYPE html><html><head><style>body {{ margin: 0; }} img {{ display: block; }} iframe {{ border: 0; }} {styles}</style></head><body>{body}</body></html>", "page.html", new AtomTable(), new Diagnostics())!;
        var page = new UiPage("page.html", document, _port, text, new GlyphCache(text));
        page.Images.Clock = () => _now;
        return page;
    }

    private UiPage TwoImages() => Page($"""<img id="near" src="{Near}"><div style="height: 3000px"></div><img id="far" src="{Far}"><div style="height: 5000px"></div>""");

    private static DecodedImage Image(UiPage page, string id)
    {
        Assert.True(page.Images.TryGet(page.Document.GetElementById(id)!, out _, out DecodedImage image));
        return image;
    }

    private static bool Decoded(UiPage page, string id) => Image(page, id).Rgba.Length > 0;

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

    private void ScrollTo(UiPage page, UiRenderer renderer, int y)
    {
        _now += 200;                                        // past the look before
        page.View.Scroll.ScrollTo(page.Document.DocumentElement, 0, y);
        page.Render(renderer, 100, 50);
    }

    /// <summary>Long enough far away: a look when it is due, then the renderer's.</summary>
    private void Wait(UiPage page, UiRenderer renderer)
    {
        page.Render(renderer, 100, 50);
        _now += ImageStore.KeepFarMilliseconds;
        page.Render(renderer, 100, 50);
        renderer.FreeReleased();
    }

    private static uint Red(int n) => (uint)Pngs.Red(n) << 16;

    private static uint Pixel(UiOffscreen target, UiRenderer renderer) => target.Render(renderer)[0] & 0xFFFFFF;

    [Fact]
    public void AnImageFarBelowIsLaidOutAndDecodedOnlyAsItNears()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = TwoImages();
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, 100, 50);
        page.Render(renderer, 100, 50);
        Assert.Equal(Red(1), Pixel(target, renderer));      // the first frame has what it shows
        Assert.False(Decoded(page, "far"));
        Assert.Equal((100, 100), (Image(page, "far").Width, Image(page, "far").Height));
        Assert.Equal(100, page.View.Layout.BoxOf(page.Document.GetElementById("far")!).Height / 64);

        ScrollTo(page, renderer, FarAt - 50 - ImageStore.AheadPixels - 10);
        Show(page, renderer);
        Assert.False(Decoded(page, "far"));
        ScrollTo(page, renderer, FarAt - 50 - ImageStore.AheadPixels + 10);
        Show(page, renderer);
        Assert.True(Decoded(page, "far"));                  // well before it is in view

        ScrollTo(page, renderer, FarAt);
        Assert.Equal(Red(2), Pixel(target, renderer));      // in the frame that shows it
        Assert.Equal([Near, Far], _port.Loaded.Order());
    }

    [Fact]
    public void AnImageLongOffScreenIsDroppedAndDecodedAgainOnTheWayBack()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = TwoImages();
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, 100, 50);
        page.Render(renderer, 100, 50);
        Pixel(target, renderer);
        Assert.Equal(1, renderer.TextureCount);

        ScrollTo(page, renderer, FarAt);
        Show(page, renderer);
        Assert.Equal(Red(2), Pixel(target, renderer));
        Assert.True(Decoded(page, "near"));                 // a quick way back finds it
        Wait(page, renderer);
        Assert.False(Decoded(page, "near"));
        Assert.True(Decoded(page, "far"));
        Pixel(target, renderer);
        renderer.FreeReleased();
        Assert.Equal(1, renderer.TextureCount);

        ScrollTo(page, renderer, 1_000);
        Show(page, renderer);
        Assert.True(Decoded(page, "near"));
        ScrollTo(page, renderer, 0);
        Assert.Equal(Red(1), Pixel(target, renderer));
        Assert.Equal([Near, Far], _port.Loaded.Order());
        Assert.Empty(_port.Forgotten);
    }

    /// <summary>A jump past the margin (a link to a fragment) shows the image once it is decoded, a frame or more later.</summary>
    [Fact]
    public void AJumpPastTheMarginShowsTheImageOnceDecoded()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = TwoImages();
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, 100, 50);
        page.Render(renderer, 100, 50);
        page.View.Scroll.ScrollTo(page.Document.DocumentElement, 0, FarAt);
        page.Render(renderer, 100, 50);                     // no time passed since the last look
        Assert.True(page.Loading);
        Show(page, renderer);
        Assert.Equal(Red(2), Pixel(target, renderer));
    }

    /// <summary>An image that arrives while its element is far from the viewport has its size read and is not decoded.</summary>
    [Fact]
    public void AnImageArrivingFarAwayIsNotDecoded()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page("""<div style="height: 3000px"></div><div id="list"></div><div style="height: 5000px"></div>""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        page.Render(renderer, 100, 50);
        _port.Gate.Reset();
        Element img = page.Document.CreateElement("img");
        img.SetAttribute("id", "added");
        img.SetAttribute(KnownAtoms.Src, Far);
        page.Document.GetElementById("list")!.AppendChild(img);
        _now += 200;
        page.Render(renderer, 100, 50);
        _port.Gate.Set();
        Show(page, renderer);
        Assert.Equal(100, Image(page, "added").Width);
        Assert.False(Decoded(page, "added"));
        ScrollTo(page, renderer, 2_000);
        Show(page, renderer);
        Assert.True(Decoded(page, "added"));
    }

    /// <summary>Only the bytes past the header are bad: found as the image nears, it is broken as one that never decoded.</summary>
    [Fact]
    public void AnImageFoundBrokenLateIsABrokenImage()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        _port.Broken = Far;
        UiPage page = TwoImages();
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        page.Render(renderer, 100, 50);
        ScrollTo(page, renderer, 2_000);
        Show(page, renderer);
        Element far = page.Document.GetElementById("far")!;
        Assert.False(page.Images.TryGet(far, out _, out _));
        Assert.True(page.Diagnostics.Count > 0);
        Assert.Equal(0, page.View.Layout.BoxOf(far).Height);
    }

    /// <summary>Near is what a scroller shows, too: an image far down its content waits for its scroll.</summary>
    [Fact]
    public void AnImageFarDownAScrollerWaitsForItsScroll()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page($"""<div id="scroller" style="height: 50px; overflow: auto"><div style="height: 3000px"></div><img id="far" src="{Far}"></div>""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        page.Render(renderer, 100, 50);
        Assert.False(Decoded(page, "far"));
        _now += 200;
        page.View.Scroll.ScrollTo(page.Document.GetElementById("scroller")!, 0, 2_000);
        page.Render(renderer, 100, 50);
        Show(page, renderer);
        Assert.True(Decoded(page, "far"));
    }

    /// <summary>What a transform may bring into view, and icons, stay decoded.</summary>
    [Fact]
    public void TransformedContentAndIconsStayDecoded()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        UiPage page = Page($"""
            <div style="height: 4000px"></div><img id="icon" src="16x16/3.png">
            <div style="transform: translateY(-4000px)"><img id="moved" src="{Far}"></div>
            """);
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        page.Render(renderer, 100, 50);
        Wait(page, renderer);
        Assert.True(Decoded(page, "icon"));
        Assert.True(Decoded(page, "moved"));
    }

    /// <summary>Backgrounds past their budget (4 MiB) go as imgs do, and come back.</summary>
    [Fact]
    public void ALargeBackgroundLongOffScreenIsDroppedAndDecodedAgain()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        const string Large = "1200x1000/5.png";
        UiPage page = Page($"""<div style="height: 50px; background-image: url({Large})"></div><div style="height: 9000px"></div>""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, 100, 50);
        Show(page, renderer);
        Assert.Equal(Red(5), Pixel(target, renderer));
        ScrollTo(page, renderer, 5_000);
        Wait(page, renderer);
        Assert.Empty(page.Images[0].Rgba);
        Assert.Equal(0, renderer.TextureCount);
        ScrollTo(page, renderer, 1_000);
        Show(page, renderer);
        Assert.NotEmpty(page.Images[0].Rgba);
        ScrollTo(page, renderer, 0);
        Assert.Equal(Red(5), Pixel(target, renderer));
        Assert.Equal([Large], _port.Loaded);
    }

    /// <summary>A frame's document follows its own viewport, and the host's renderer, which draws its images, frees their textures.</summary>
    [Fact]
    public void AFramesImageDroppedLeavesTheHostsRenderer()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        _port.Pages["frame.html"] = $"""<!DOCTYPE html><html><head><style>body, img |[ margin: 0; display: block; ]|</style></head><body><img id="near" src="{Near}"><div style="height: 9000px"></div></body></html>"""
            .Replace("|[", "{").Replace("]|", "}");
        UiPage page = Page("""<iframe id="f" src="frame.html" width="100" height="50"></iframe>""");
        using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
        using var target = new UiOffscreen(device, 100, 50);
        Show(page, renderer);
        DocumentView nested = page.View.Frames.ViewOf(page.Document.GetElementById("f")!)!;
        ImageStore images = nested.Layout.Images!;
        images.Clock = () => _now;
        // Loaded whole, its store follows nothing until told to: the image met again, it is one that can be decoded again.
        nested.Document.GetElementById("near")!.SetAttribute(KnownAtoms.Src, "100x100/7.png");
        images.Follow(nested.Document, "frame.html", _port, new Diagnostics());
        Show(page, renderer);
        Assert.Equal(Red(7), Pixel(target, renderer));
        int textures = renderer.TextureCount;

        _now += 200;
        nested.Scroll.ScrollTo(nested.Document.DocumentElement, 0, 5_000);
        Wait(page, renderer);
        Assert.Equal(textures - 1, renderer.TextureCount);
        nested.Scroll.ScrollTo(nested.Document.DocumentElement, 0, 0);
        _now += 200;
        Show(page, renderer);
        Assert.Equal(Red(7), Pixel(target, renderer));
    }
}
