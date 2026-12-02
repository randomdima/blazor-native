using BlazorNative.App;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// What a frame costs the host (Performance-Plan.md P1, §7): nothing allocated per frame once warm, through the page's
/// update, the window frame and the renderer's rebuild and recording, its GPU timestamps read too (P12); and a loop that
/// waits, rather than spins, while an animation changes nothing.
/// </summary>
[Collection(TextPorts.Collection)]
public class FrameCostTests
{
    private const string Animated = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; font-family: sans-serif; font-size: 14px; }
        @keyframes slide { to { transform: translateX(30px) rotate(20deg) } }
        #fade { height: 30px; background-color: #ff0000; transition: background-color 10s linear; }
        #fade.on { background-color: #0000ff; }
        #slide { width: 40px; height: 40px; background-color: #336699; animation: slide 4s linear infinite; }
        #scroller { height: 80px; overflow: auto; }
        #head { position: sticky; top: 0; height: 20px; background-image: linear-gradient(to right, #ff0000, #00ff00, #0000ff 80%); }
        .row { height: 30px; background-image: linear-gradient(45deg, #ffffff 10%, #888888); }
        </style></head>
        <body><div id="fade">fading</div><div id="slide">slide</div>
        <div id="scroller"><div id="head">sticky</div><div class="row">one</div><div class="row">two</div><div class="row">three</div><div class="row">four</div></div>
        </body></html>
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAnimatedFrameInAWindowFrameAllocatesNothingOnceWarm(bool vulkan13)
    {
        (UiDevice device, _) = RenderTests.Device.Value;
        if (device == null)
            return;
        if (!vulkan13)
            device = RenderTests.Vulkan11.Value;
        using var platform = new PlatformTests.FramelessPlatform();
        var text = (TextPort)TextPorts.Vendored;
        var atlas = new GlyphAtlas();
        var glyphs = new GlyphCache(text, atlas);
        var page = new UiPage("test.html", Animated, text, glyphs);
        long now = 0;
        page.View.Animations.Clock = () => now;
        var frame = new UiWindowFrame(platform, new UiInput(page, "test", platform), text, glyphs, translucent: true);
        using var renderer = new UiRenderer(device, glyphs);
        var gpu = new GpuTimes(renderer, 120);                  // timed as BLAZOR_NATIVE_METRICS times a window's frames
        frame.Layout(pageOpaque: true);
        frame.Render(renderer);
        page.Render(renderer, frame.Content.Width, frame.Content.Height);
        page.Document.GetElementById("fade")!.SetAttribute("class", "on");
        Assert.True(page.View.Scroll.ScrollTo(page.Document.GetElementById("scroller")!, 0, 40));
        using var target = new UiOffscreen(device, frame.Surface.Width, frame.Surface.Height);
        int drawn = 0, masks = 0;
        long before = 0;
        for (int i = 0; i < 120; i++)
        {
            if (i == 60)
                (before, masks) = (GC.GetAllocatedBytesForCurrentThread(), atlas.GlyphCount);
            now += 16;
            frame.Layout(pageOpaque: true);                                     // as the host's loop does every pass
            frame.Render(renderer);
            drawn += page.Render(renderer, frame.Content.Width, frame.Content.Height) ? 1 : 0;
            target.Render(renderer);
            gpu.Take();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(masks, atlas.GlyphCount);                  // the turning text sampled, not rasterised at each angle
        Assert.Equal(120, drawn);
        Assert.True(page.View.NeedsFrames);
        Assert.Contains(page.List.Commands, c => c.Kind == Paint.DisplayCommandKind.Gradient);
        Assert.Contains(page.List.Commands, c => c.Kind == Paint.DisplayCommandKind.PushTransform);
        Assert.True(gpu.Supported, "lavapipe's queue has timestamps");
        Assert.Equal(117, gpu.Count);                           // all but the last frame of each of the renderer's three slots
        Assert.True(renderer.LastGpuTime.Draws > 0 && renderer.LastGpuTime.Clear >= 0, renderer.LastGpuTime.ToString());
    }

    /// <summary>
    /// A frame's recording reads no GPU times: they are read before it, after the frame's fence wait, outside the timed
    /// recording (a host round trip on os.net's Venus guest), and a slot's once though a present that drew nothing reads again.
    /// </summary>
    [Fact]
    public void GpuTimesAreReadBeforeTheRecordingAndOncePerFrame()
    {
        (UiDevice device, _) = RenderTests.Device.Value;
        if (device == null)
            return;
        var text = (TextPort)TextPorts.Vendored;
        var glyphs = new GlyphCache(text);
        var page = new UiPage("test.html", "<!DOCTYPE html><html><body><div style='height: 40px; background-color: #336699'>timed</div></body></html>", text, glyphs);
        using var renderer = new UiRenderer(device, glyphs);
        page.Render(renderer, 200, 100);
        Assert.True(renderer.MeasureGpu(), "lavapipe's queue has timestamps");
        using var target = new Vulkan.Glue.OffscreenTarget(device.Gpu, new Vortice.Vulkan.VkExtent2D(200, 100), UiDevice.Format);
        using var recorder = device.Gpu.CreateRecorder();
        var scene = new RendererScene(renderer);
        for (int i = 0; i < 4; i++)                             // past the renderer's three slots
        {
            recorder.Begin();
            target.Record(recorder.Buffer, scene, readBack: false);
            recorder.End();
            recorder.SubmitAndWait();
        }
        Assert.Equal(0, renderer.GpuTimesRead);
        scene.ReadFinished();
        scene.ReadFinished();
        Assert.Equal(1, renderer.GpuTimesRead);
        Assert.True(renderer.LastGpuTime.Draws > 0 && renderer.LastGpuTime.Clear >= 0, renderer.LastGpuTime.ToString());
    }

    /// <summary>
    /// Frames of transform animations alone, under the window frame (Performance-Plan.md P18): each rewrites the page's
    /// matrices in the list and the renderer's entries after the frame's, painting nothing and allocating nothing once warm.
    /// The first two build the instances anew: the first places the slide's text under its new matrix, the second finds it
    /// moving and samples it.
    /// </summary>
    [Fact]
    public void TransformAnimationsRewriteTheirMatricesInPlaceAndAllocateNothing()
    {
        (UiDevice device, _) = RenderTests.Device.Value;
        if (device == null)
            return;
        using var platform = new PlatformTests.FramelessPlatform();
        var text = (TextPort)TextPorts.Vendored;
        var glyphs = new GlyphCache(text);
        var page = new UiPage("test.html", """
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; font-family: sans-serif; font-size: 14px; }
            @keyframes spin { to { transform: rotate(360deg) } }
            @keyframes slide { from { transform: translateX(0) } to { transform: translateX(60px) skewX(10deg) } }
            .spin { width: 40px; height: 40px; margin: 10px; background-color: #336699; animation: spin 3s linear infinite; }
            .slide { width: 60px; padding: 4px; border: 2px solid #993366; animation: slide 2s linear infinite; }
            </style></head>
            <body><div class="spin"><div class="slide">text inside</div></div><div class="spin"></div></body></html>
            """, text, glyphs);
        long now = 0;
        page.View.Animations.Clock = () => now;
        var frame = new UiWindowFrame(platform, new UiInput(page, "test", platform), text, glyphs, translucent: true);
        using var renderer = new UiRenderer(device, glyphs);
        frame.Layout(pageOpaque: true);
        frame.Render(renderer);
        page.Render(renderer, frame.Content.Width, frame.Content.Height);
        using var target = new UiOffscreen(device, frame.Surface.Width, frame.Surface.Height);
        int painted = page.List.Painted, inPlace = 0;
        long before = 0;
        for (int i = 0; i <= 120; i++)
        {
            if (i == 61)
                before = GC.GetAllocatedBytesForCurrentThread();
            now += 16;
            frame.Layout(pageOpaque: true);
            frame.Render(renderer);                             // the first pass gives the frame's list anew: every instance built
            page.Render(renderer, frame.Content.Width, frame.Content.Height);
            inPlace += i > 1 && renderer.TransformsRewritten == 3 ? 1 : 0;      // both spinners and the slide inside the first
            target.Render(renderer);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(119, inPlace);
        Assert.Equal(painted, page.List.Painted);
        Assert.Equal(3, page.List.Transforms.Count);
    }

    /// <summary>
    /// The host's loop as it waits (<see cref="UiHost.PassWait"/>): a pass that drew a frame took a 60 Hz display's
    /// interval, one that drew nothing took its wait. A loop that spins never moves the clock.
    /// </summary>
    [Fact]
    public void TheLoopWaitsOutADelayAndAStepThatHoldsRatherThanSpinning()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", """
            <!DOCTYPE html>
            <html><head><style>
            @keyframes tick { from { opacity: 0 } to { opacity: 1 } }
            #late { height: 10px; transition: opacity 1s linear 1s; }
            #late.on { opacity: 0.5; }
            #tick { height: 10px; animation: tick 2s steps(4) 500ms infinite; }
            </style></head>
            <body><div id="late"></div><div id="tick"></div></body></html>
            """, text, new GlyphCache(text));
        long now = 0;
        DocumentView view = page.View;
        view.Animations.Clock = () => now;
        view.Update(400, 300);
        page.Document.GetElementById("late")!.SetAttribute("class", "on");
        view.Update(400, 300);
        int passes = 0, inDelay = 0;
        while (now < 3000 && passes < 10_000)
        {
            inDelay += now < 500 ? 1 : 0;                       // both wait: the animation till 500 ms, the transition till 1 s
            now += UiHost.PassWait(view, blink: -1, visible: true, wantsFrame: false);
            if (view.Update(400, 300) != ViewChange.None)
                now += 16;
            passes++;
        }
        Assert.True(now >= 3000, $"the loop spun: {passes} passes left the clock at {now} ms");
        Assert.Equal(2, inDelay);                               // at 0 and 250 ms: the idle wait's cap
        Assert.InRange(passes, 1, 3000 / Animation.Animations.UnchangedFrameMilliseconds + 30);
        Assert.True(view.NeedsFrames);
    }

    /// <summary>The host's loop waits no longer than until the renderer settles text that moved, on a screen that shows it.</summary>
    [Fact]
    public void TheLoopWakesToSettleMovedText()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", "<!DOCTYPE html><html><body><p>still</p></body></html>", text, new GlyphCache(text));
        page.View.Update(400, 300);
        Assert.Equal(250, UiHost.PassWait(page.View, blink: -1, visible: true, wantsFrame: false));
        Assert.Equal(40, UiHost.PassWait(page.View, blink: -1, visible: true, wantsFrame: false, settle: 40));
        Assert.Equal(250, UiHost.PassWait(page.View, blink: -1, visible: false, wantsFrame: false, settle: 40));
    }
}
