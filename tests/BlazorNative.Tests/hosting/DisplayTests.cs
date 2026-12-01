using BlazorNative.App;
using BlazorNative.Platform;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// The display path (HiDPI-Plan.md H4): the mode and the device pixel ratio chosen from what VK_KHR_display reports, on
/// recorded displays, and the ratio reaching the page through the seam.
/// </summary>
[Collection(TextPorts.Collection)]
public class DisplayTests
{
    /// <summary>A 27" 4K monitor at 144 Hz: its EDID's preferred mode is 60 Hz, listed first; its size is whole centimetres.</summary>
    private static readonly UiDisplay Monitor4K = Recorded("27in 4K", 3840, 2160, 600, 340,
        [new(3840, 2160, 60_000), new(3840, 2160, 143_963), new(3840, 2160, 119_880), new(2560, 1440, 143_973), new(1920, 1080, 60_000)]);

    /// <summary>A 15.6" 4K laptop panel (eDP), its size in millimetres from the detailed timing.</summary>
    private static readonly UiDisplay Laptop4K = Recorded("15.6in 4K", 3840, 2160, 344, 194, [new(3840, 2160, 60_000), new(3840, 2160, 48_000)]);

    /// <summary>A 43" 1080p TV that also takes 4K input: Linux lists the larger modes after the preferred one.</summary>
    private static readonly UiDisplay Tv1080 = Recorded("43in 1080p TV", 1920, 1080, 950, 540,
        [new(1920, 1080, 60_000), new(3840, 2160, 30_000), new(3840, 2160, 25_000), new(1920, 1080, 59_940), new(1920, 1080, 50_000), new(1280, 720, 60_000)]);

    /// <summary>
    /// This machine's LG TV (EDID read 2026-12-01): 3840×2160 preferred at 60 Hz, 120 Hz among its CTA modes, and 160×90 cm
    /// for a size, which is its aspect. Linux sorts the preferred mode first, then larger areas, then higher rates.
    /// </summary>
    private static readonly UiDisplay LgTv = Recorded("LG TV SSCR2", 3840, 2160, 1600, 900,
        [new(3840, 2160, 60_000), new(4096, 2160, 60_000), new(4096, 2160, 59_940), new(4096, 2160, 50_000), new(4096, 2160, 30_000),
         new(3840, 2160, 120_000), new(3840, 2160, 119_880), new(3840, 2160, 100_000), new(3840, 2160, 59_940), new(3840, 2160, 50_000),
         new(3840, 2160, 30_000), new(2560, 1440, 119_998), new(1920, 1080, 120_000), new(1920, 1080, 60_000)]);

    /// <summary>A projector: a resolution, no size.</summary>
    private static readonly UiDisplay Projector = Recorded("projector", 1920, 1080, 0, 0, [new(1920, 1080, 60_000), new(1280, 720, 60_000)]);

    /// <summary>
    /// os.net's Venus guest as its run printed it (2026-12-01, QEMU 11 under egl-headless): one display, the screen QEMU
    /// gives, whose one mode is its size at the rate of QEMU's EDID, and whose size the front end makes up at 96 dpi (mode ×
    /// 254 / 960 mm).
    /// </summary>
    private static readonly UiDisplay VenusGuest = Recorded("os.net screen", 1280, 800, 338, 211, [new(1280, 800, 74_994)]);

    private static UiDisplay Recorded(string name, int width, int height, int widthMillimetres, int heightMillimetres, UiDisplayMode[] modes)
        => new(name, width, height, widthMillimetres, heightMillimetres, modes[UiDisplay.ChooseMode(width, height, modes)]);

    public static TheoryData<string, UiDisplay, UiDisplayMode, float> Displays => new()
    {
        { "27in 4K", Monitor4K, new(3840, 2160, 143_963), 1.5f },             // 162 dpi
        { "15.6in 4K", Laptop4K, new(3840, 2160, 60_000), 3 },                // 283 dpi: 2.95, within the allowance of 3
        { "1080p TV", Tv1080, new(1920, 1080, 60_000), 1 },                   // 51 dpi
        { "LG TV", LgTv, new(3840, 2160, 120_000), 1 },                       // an aspect for a size
        { "projector", Projector, new(1920, 1080, 60_000), 1 },
        { "Venus guest", VenusGuest, new(1280, 800, 74_994), 1 },             // 96 dpi, made up
    };

    [Theory]
    [MemberData(nameof(Displays))]
    public void ARecordedDisplayGetsItsNativeModeAtItsHighestRateAndARatioFromItsSize(string name, UiDisplay display, UiDisplayMode mode, float ratio)
    {
        Assert.Equal(mode, display.Mode);
        Assert.True(display.Native, name);
        Assert.Equal(ratio, display.Ratio);
    }

    [Fact]
    public void WithoutANativeModeTheFirstListedIsChosen()
    {
        UiDisplayMode[] modes = [new(1280, 1024, 60_000), new(1920, 1080, 75_000), new(1920, 1080, 60_000)];
        Assert.Equal(0, UiDisplay.ChooseMode(0, 0, modes));                          // the driver does not know the panel's resolution
        Assert.Equal(0, UiDisplay.ChooseMode(2560, 1440, modes));                    // none of its size
        Assert.Equal(1, UiDisplay.ChooseMode(1920, 1080, modes));
        Assert.Equal(-1, UiDisplay.ChooseMode(1920, 1080, []));
        var display = new UiDisplay("old", 0, 0, 376, 301, modes[0]);
        Assert.False(display.Native);
        Assert.Equal(1, display.Ratio);                                               // 86 dpi, for the mode's px
    }

    [Fact]
    public void EqualRatesKeepTheFirstListed()
        => Assert.Equal(1, UiDisplay.ChooseMode(1920, 1080, [new(1280, 720, 60_000), new(1920, 1080, 60_000), new(1920, 1080, 60_000)]));

    [Fact]
    public void TheRatioIsTheDensityRoundedDownToAQuarterWithinItsRange()
    {
        Assert.Equal(2, UiDisplay.RatioFor(3840, 2160, 508, 286));                   // 192 dpi
        Assert.Equal(2, UiDisplay.RatioFor(3840, 2160, 510, 290));                   // 191 dpi: the same panel in whole centimetres
        Assert.Equal(1.75f, UiDisplay.RatioFor(3840, 2160, 530, 300));               // 184 dpi, 24"
        Assert.Equal(2.25f, UiDisplay.RatioFor(2560, 1600, 286, 179));               // 13.3", 227 dpi
        Assert.Equal(1, UiDisplay.RatioFor(2560, 1440, 600, 340));                   // 27" 1440p, 108 dpi
        Assert.Equal(1, UiDisplay.RatioFor(1920, 1080, 1210, 680));                  // 55" TV, 40 dpi: never below 1
        Assert.Equal(4, UiDisplay.RatioFor(1440, 3120, 65, 141));                    // a phone, 562 dpi: at most 4
    }

    [Fact]
    public void ASizeThatIsNotTheDisplaysGivesOne()
    {
        Assert.Null(UiDisplay.Density(1920, 1080, 0, 540));
        Assert.Null(UiDisplay.Density(1920, 1080, 160, 90));                         // an aspect, in any unit
        Assert.Null(UiDisplay.Density(1920, 1200, 16, 10));
        Assert.Null(UiDisplay.Density(1920, 1200, 1600, 1000));
        Assert.Null(UiDisplay.Density(1920, 1080, 300, 400));                        // not the px's shape
        Assert.Null(UiDisplay.Density(3840, 2160, 60, 34));                          // 1,623 dpi
        Assert.Equal(1, UiDisplay.RatioFor(1920, 1080, 160, 90));                    // would be 3 as a size
        Assert.NotNull(UiDisplay.Density(1920, 1080, 161, 90));
    }

    [Fact]
    public void TheDescriptionSaysWhatWasChosenAndWhy()
    {
        Assert.Equal("27in 4K: 3840x2160 px, 600x340 mm; mode 3840x2160 at 143.963 Hz, native; 162 dpi: ratio 1.5", Monitor4K.Describe());
        Assert.Equal("LG TV SSCR2: 3840x2160 px, 1600x900 mm; mode 3840x2160 at 120 Hz, native; not the display's size: ratio 1", LgTv.Describe());
        Assert.Equal("projector: 1920x1080 px, no size; mode 1920x1080 at 60 Hz, native; ratio 1", Projector.Describe());
    }

    private sealed class DisplayPlatform : UiPlatform
    {
        public float? Own;

        public override string Name => "display";
        public override UiSurface Surface => UiSurface.Screen;
        public override float DeviceScale => Own ?? base.DeviceScale;
        public override bool Wait(int milliseconds, IUiInputSink input) => false;
        public override string Open(string app, int width, int height) => null;
    }

    /// <summary>
    /// The seam's ratio on a display is the display's own, unless the variable forces one or the platform overrides it
    /// (os.net's, from a setting of its system); without a display, 1.
    /// </summary>
    [Fact]
    public void APlatformOnADisplayTakesItsRatioUnlessForcedOrItsOwn()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", "<html><body></body></html>", text, new GlyphCache(text));
        using var platform = new DisplayPlatform();
        Assert.Equal(1, platform.DeviceScale);
        platform.Display = Monitor4K;
        Assert.Equal(1.5f, platform.DeviceScale);
        Assert.True(UiHost.FollowRatio(platform, page, null));
        Assert.Equal(1.5f, page.DeviceScale);
        platform.Own = 2;
        Assert.True(UiHost.FollowRatio(platform, page, null));
        Assert.Equal(2, page.DeviceScale);
        platform.Display = null;
        platform.Own = null;
        Assert.Equal(1, platform.DeviceScale);

        Assert.Equal(1.25f, UiPlatform.DisplayScale(Monitor4K, 1.25f));
        Assert.Equal(1.5f, UiPlatform.DisplayScale(Monitor4K, null));
        Assert.Equal(1, UiPlatform.DisplayScale(null, 2));
    }
}
