using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Platform;
using BlazorNative.Platform.Wayland;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// A window at its output's scale (HiDPI-Plan.md H3): Wayland's buffer, viewport and coordinates against the protocol's
/// logical px; the destination sent before every present that needs one, on both pacing paths; and the host following a
/// ratio that changes while the window is open.
/// </summary>
[Collection(TextPorts.Collection)]
public class WindowScaleTests
{
    /// <summary>Scales in 120ths: 1, 1.25, 1.5, Mutter's 1.745… for 175 % (sent as 209), 1.75, 2, 2.5.</summary>
    public static TheoryData<int> Scales => new() { 120, 150, 180, 209, 210, 240, 300 };

    [Fact]
    public void ABuffersSizeIsTheLogicalSizeTimesTheScaleRoundedHalfAwayFromZero()
    {
        Assert.Equal(1280, SurfaceScale.Device(1280, 120));
        Assert.Equal(1336, SurfaceScale.Device(668, 240));
        Assert.Equal(1251, SurfaceScale.Device(1001, 150));       // 1251.25
        Assert.Equal(962, SurfaceScale.Device(641, 180));         // 961.5: away from zero
        Assert.Equal(5, SurfaceScale.Device(3, 180));             // 4.5
        Assert.Equal(12, SurfaceScale.Device(7, 209));            // 12.19
        Assert.Equal(1759, SurfaceScale.Device(1005, 210));       // 1758.75
        Assert.Equal(156, SurfaceScale.Of(1.3f));
        Assert.Equal(180, SurfaceScale.Of(1.5f));
        Assert.Equal(1, SurfaceScale.Of(0.001f));
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public void ALogicalLengthComesBackFromItsDeviceLength(int scale)
    {
        for (int logical = 0; logical < 4000; logical++)
            Assert.Equal(logical, SurfaceScale.Logical(SurfaceScale.Device(logical, scale), scale));
    }

    /// <summary>
    /// The frame's shadow is <c>Device(2 × margin)</c> beyond the window: the destination is the window and the margins in
    /// logical px at every scale, and at multiples of 0.25 the buffer is the destination's size as the protocol rounds it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public void TheFramesShadowKeepsTheBufferTheDestinationsDeviceSize(int scale)
    {
        const int Margins = 2 * UiWindowFrame.Margin;
        int deviceMargins = LayoutUnits.DevicePixels(Margins, scale / (float)SurfaceScale.One);
        for (int width = 100; width < 1500; width++)
        {
            int buffer = SurfaceScale.Device(width, scale) + deviceMargins;
            Assert.Equal((width + Margins, width), SurfaceScale.Destination((buffer, SurfaceScale.Device(width, scale)), (width, width), scale));
            if (scale % 30 == 0)
                Assert.Equal(buffer, SurfaceScale.Device(width + Margins, scale));
        }
    }

    /// <summary>
    /// The destination committed with each buffer, as a compositor would hold it (double-buffered, kept until changed), is the
    /// one that buffer needs; it is sent only when it changes, and never at ratio 1, as before there was a viewport.
    /// </summary>
    [Fact]
    public void EveryPresentCommitsTheDestinationItsBufferNeeds()
    {
        var viewport = new ViewportDestination();
        (int Width, int Height) committed = ViewportDestination.Unset;
        int sent = 0;
        void Present((int, int) buffer, (int, int) window, int scale, (int, int) needed)
        {
            if (viewport.Next(buffer, window, scale, out (int Width, int Height) destination))
            {
                committed = destination;
                sent++;
            }
            Assert.Equal(needed, committed);
        }
        Present((1280, 800), (1280, 800), 120, ViewportDestination.Unset);
        Present((1308, 828), (1280, 800), 120, ViewportDestination.Unset);           // a shadow at 1: the buffer's own size
        Assert.Equal(0, sent);
        Present((2560, 1600), (1280, 800), 240, (1280, 800));                         // to another output
        Present((2560, 1600), (1280, 800), 240, (1280, 800));
        Assert.Equal(1, sent);
        Present((2616, 1656), (1280, 800), 240, (1308, 828));                         // floating again, with its shadow
        Present((1660, 1035), (1300, 800), 150, (1328, 828));                         // resized, and another scale
        Present((1950, 1200), (1300, 800), 180, (1300, 800));                         // maximised at 1.5
        Present((1300, 800), (1300, 800), 120, ViewportDestination.Unset);            // back at 1
        Present((0, 0), (1300, 800), 240, ViewportDestination.Unset);                 // minimised: no buffer, nothing sent
        Assert.Equal(5, sent);
    }

    [Fact]
    public void APointersFixedPositionIsTheDevicePixelItFallsIn()
    {
        for (int fixedX = -2048; fixedX <= 2048; fixedX += 37)
            Assert.Equal(fixedX >> 8, SurfaceScale.DevicePoint(fixedX, SurfaceScale.One));
        Assert.Equal(125, SurfaceScale.DevicePoint(100 * 256 + 128, 150));            // 100.5 logical px at 1.25: 125.625
        Assert.Equal(201, SurfaceScale.DevicePoint(100 * 256 + 128, 240));            // 100.5 at 2: 201
        Assert.Equal(-1, SurfaceScale.DevicePoint(-128, 240));                        // -0.5 at 2: -1, the pixel before 0
        Assert.Equal(-2, SurfaceScale.DevicePoint(-129, 240));
        Assert.Equal(-1, SurfaceScale.DevicePoint(-64, 240));
    }

    [Fact]
    public void AnOpaqueRegionShrinksToWholeLogicalPixels()
    {
        // The frame's region at 1.5 starts below a 12 px corner, 18 device px, inside an 21 px margin.
        Assert.Equal(14, SurfaceScale.LogicalCeiling(21, 180));
        Assert.Equal(14, SurfaceScale.LogicalCeiling(20, 180));                       // 13.3: the logical px from 14 on
        Assert.Equal(13, SurfaceScale.LogicalFloor(20, 180));
        Assert.Equal(0, SurfaceScale.LogicalCeiling(0, 150));
        Assert.Equal(-1, SurfaceScale.LogicalFloor(-1, 150));
    }

    private sealed class RecordingPlatform : UiPlatform
    {
        public readonly List<string> Calls = [];

        public override string Name => "recording";
        public override UiSurface Surface => null;
        public override bool Wait(int milliseconds, IUiInputSink input) => false;
        public override string Open(string app, int width, int height) => null;
        public override void PresentingBuffer(int width, int height) => Calls.Add($"buffer {width}x{height}");
        public override void Presenting() => Calls.Add("frame callback");
    }

    /// <summary>The buffer's size reaches the platform before every present, whatever paces it; the frame callback only under display pacing.</summary>
    [Fact]
    public void TheBuffersSizeIsGivenBeforeEveryPresentOnEveryPacingPath()
    {
        foreach (UiPacing pacing in Enum.GetValues<UiPacing>())
        {
            using var platform = new RecordingPlatform();
            UiHost.Presenting(platform, pacing, 2616, 1656);
            Assert.Equal(pacing == UiPacing.Display ? ["buffer 2616x1656", "frame callback"] : ["buffer 2616x1656"], platform.Calls);
        }
    }

    private const string Scrolled = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #box { width: 100px; height: 50px; background-color: #336699; transition: width 1s, background-color 1s; }
        #tall { height: 3000px; }
        </style></head><body><div id="box"></div><div id="tall"></div></body></html>
        """;

    /// <summary>
    /// The platform's ratio changes while the window is open (another output): the page and the frame follow it at the next
    /// pass, the frame's surface and the page's size are device px at it, the page keeps its place in CSS px, and nothing
    /// transitions to the lengths the ratio changed.
    /// </summary>
    [Fact]
    public void ARatioChangeLaysThePageOutAgainWhereItWas()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", Scrolled, text, new GlyphCache(text));
        using var platform = new PlatformTests.FramelessPlatform();
        var input = new UiInput(page, "test", platform);
        var frame = input.Frame = new UiWindowFrame(platform, input, page.Text, (GlyphCache)page.Glyphs, translucent: true);
        Assert.False(UiHost.FollowRatio(platform, page, frame));
        frame.Layout(pageOpaque: true);
        page.View.Update(frame.Content.Width, frame.Content.Height);
        Element root = page.Document.DocumentElement!, box = page.Document.GetElementById("box")!;
        page.View.Scroll.ScrollTo(root, 0, 120);
        page.View.Update(frame.Content.Width, frame.Content.Height);
        Assert.True(page.View.TryGetBoundingClientRect(box, out var before));

        (platform.Ratio, platform.WindowSize) = (2, (800, 600));
        Assert.True(UiHost.FollowRatio(platform, page, frame));
        Assert.False(UiHost.FollowRatio(platform, page, frame));
        frame.Layout(pageOpaque: true);
        Assert.Equal((800 + 4 * UiWindowFrame.Margin, 600 + 4 * UiWindowFrame.Margin), frame.Surface);
        Assert.Equal((2 * UiWindowFrame.Margin, 2 * UiWindowFrame.Margin + 2 * UiWindowFrame.TitleHeight, 800, 600 - 2 * UiWindowFrame.TitleHeight), frame.Content);
        page.View.Update(frame.Content.Width, frame.Content.Height);
        Assert.Equal((0, 240), page.View.Scroll.Offset(root));
        Assert.True(page.View.TryGetBoundingClientRect(box, out var after));
        Assert.Equal(before, after);
        Assert.Equal(200 * LayoutUnits.PerPixel, page.View.Layout.BoxOf(box).Width);     // at its new value at once
        Assert.Equal(0, page.View.Animations.Count);

        box.SetAttribute("style", "width: 150px");                                    // the page's own change still transitions
        page.View.Update(frame.Content.Width, frame.Content.Height);
        Assert.Equal(1, page.View.Animations.Count);
    }

    /// <summary>At ratio 1.25 the frame's two shadow margins are rounded as one: 35 device px, 18 before the window and 17 after.</summary>
    [Fact]
    public void AFramesSurfaceAtAQuarterRatioIsItsLogicalSizeRoundedAsAWhole()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", Scrolled, text, new GlyphCache(text));
        using var platform = new PlatformTests.FramelessPlatform { Ratio = 1.25f, WindowSize = (SurfaceScale.Device(1001, 150), SurfaceScale.Device(701, 150)) };
        var input = new UiInput(page, "test", platform);
        var frame = input.Frame = new UiWindowFrame(platform, input, page.Text, (GlyphCache)page.Glyphs, translucent: true);
        UiHost.FollowRatio(platform, page, frame);
        frame.Layout(pageOpaque: true);
        Assert.Equal((SurfaceScale.Device(1001 + 28, 150), SurfaceScale.Device(701 + 28, 150)), frame.Surface);
        Assert.Equal((18, 18, 1251, 876), frame.Window);
    }
}
