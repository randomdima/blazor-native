using BlazorNative.App;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Platform;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// The theme seam of the UI host (Mirror-Plan.md N3): the platform's user preferences, forced by variables where the
/// system's are not read, given to the page each frame; and a theme sheet the host app serves through its page
/// (<see cref="UiPage.Hosted"/>), followed live by the page and its frames' documents.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed class ThemeHostingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bn-theme-");

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class FixedPlatform(MediaPreferences preferences) : UiPlatform
    {
        public MediaPreferences Current { get; set; } = preferences;

        public override MediaPreferences Preferences => Current;

        public override string Name => "fixed";

        public override UiSurface Surface => UiSurface.Screen;

        public override bool Wait(int milliseconds, IUiInputSink input) => false;

        public override string Open(string app, int width, int height) => null;
    }

    [Theory]
    [InlineData(null, null, null, PreferredColorScheme.Light, false, PreferredContrast.NoPreference)]
    [InlineData("dark", "reduce", "more", PreferredColorScheme.Dark, true, PreferredContrast.More)]
    [InlineData(" Dark ", "no-preference", "less", PreferredColorScheme.Dark, false, PreferredContrast.Less)]
    [InlineData("light", "yes", "custom", PreferredColorScheme.Light, false, PreferredContrast.Custom)]
    [InlineData("blue", "", "high", PreferredColorScheme.Light, false, PreferredContrast.NoPreference)]
    public void TheVariablesForceThePreferences(string scheme, string motion, string contrast, PreferredColorScheme expectedScheme, bool reduced, PreferredContrast expectedContrast)
    {
        var variables = new Dictionary<string, string>
        {
            [UiPlatform.ColorSchemeVariable] = scheme, [UiPlatform.ReducedMotionVariable] = motion, [UiPlatform.ContrastVariable] = contrast,
        };
        Assert.Equal(new MediaPreferences(expectedScheme, reduced, expectedContrast), UiPlatform.ForcedPreferences(name => variables.GetValueOrDefault(name)));
    }

    private UiPage Page()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "view.html"), """
            <!DOCTYPE html>
            <html><head><link rel="stylesheet" href="theme.css"><style>
            @media (prefers-color-scheme: dark) { #v { border-top: 2px solid #000000; } }
            </style></head><body><p id="v">view</p></body></html>
            """);
        File.WriteAllText(Path.Combine(_root.FullName, "theme.css"), "p { color: #010203; }");
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage(Path.Combine(_root.FullName, "host.html"), """
            <!DOCTYPE html><html><head><link rel="stylesheet" href="theme.css"><style>
            body { margin: 0; } iframe { display: block; width: 200px; height: 60px; }
            </style></head><body><p id="h">host</p><iframe src="view.html"></iframe></body></html>
            """, text, new GlyphCache(text));
        page.View.Update(400, 300);
        return page;
    }

    private static Element Nested(UiPage page, string id)
    {
        Element frame = Tree.Elements(page.Document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.Tag == KnownAtoms.Iframe);
        return Tree.ById(page.View.Frames.ViewOf(frame)!.Document, id);
    }

    [Fact]
    public void TheHostFollowsThePlatformsPreferencesAndItsFramesFollowThePage()
    {
        UiPage page = Page();
        var platform = new FixedPlatform(MediaPreferences.Default);
        UiHost.FollowPreferences(platform, page);
        page.View.Update(400, 300);
        Assert.Equal(0f, Nested(page, "v").Style![CssProperty.BorderTopWidth].Number);

        platform.Current = new MediaPreferences(PreferredColorScheme.Dark);
        UiHost.FollowPreferences(platform, page);
        page.View.Update(400, 300);
        Assert.Equal(PreferredColorScheme.Dark, page.Preferences.ColorScheme);
        Assert.Equal(2f, Nested(page, "v").Style![CssProperty.BorderTopWidth].Number);
    }

    /// <summary>The host serves the sheet over the file it links: the page and its frame's document both follow it.</summary>
    [Fact]
    public void TheHostsThemeSheetRestylesThePageAndItsViewsAtTheNextFrame()
    {
        UiPage page = Page();
        Element host = Tree.ById(page.Document, "h");
        Assert.Equal((0x010203FFu, 0x010203FFu), (host.Style!.Color.Rgba, Nested(page, "v").Style!.Color.Rgba));

        page.Hosted.Set("theme.css", "p { color: #fafbfc; }");
        Assert.True(page.Refresh());
        page.View.Update(400, 300);
        Assert.Equal((0xFAFBFCFFu, 0xFAFBFCFFu), (host.Style!.Color.Rgba, Nested(page, "v").Style!.Color.Rgba));

        page.Hosted.Remove("theme.css");
        page.View.Update(400, 300);
        Assert.Equal((0x010203FFu, 0x010203FFu), (host.Style!.Color.Rgba, Nested(page, "v").Style!.Color.Rgba));   // the file's again
    }
}
