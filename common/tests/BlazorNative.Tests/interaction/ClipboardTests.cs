using BlazorNative.Platform;
using BlazorNative.Platform.Wayland;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>The clipboard seam (Cross-Platform-Plan.md X4, Tech-Debt W5): a platform's clipboard in place of the process's, and Wayland's choice of format.</summary>
[Collection(TextPorts.Collection)]
public class ClipboardTests
{
    private sealed class SystemClipboard : UiClipboard
    {
        public string Text = "";
        public override void WriteText(string text) => Text = text;
        public override ValueTask<string> ReadTextAsync() => ValueTask.FromResult(Text);
    }

    private sealed class ClipboardPlatform(UiClipboard clipboard) : UiPlatform
    {
        public override string Name => "clipboard";
        public override UiSurface Surface => UiSurface.Wayland(1, 1);
        public override UiClipboard Clipboard => clipboard;
        public override bool Wait(int milliseconds, IUiInputSink input) => false;
        public override string Open(string app, int width, int height) => null;
    }

    [Fact]
    public void APlatformsClipboardIsUsedUntilThePlatformGoes()
    {
        Interaction.Clipboard = null;
        var system = new SystemClipboard();
        var platform = new ClipboardPlatform(system);
        platform.UseClipboard();
        Assert.Same(system, Interaction.Clipboard);
        platform.Dispose();
        Assert.IsType<ProcessClipboard>(Interaction.Clipboard);       // the process's again

        var none = new ClipboardPlatform(null);
        UiClipboard process = Interaction.Clipboard;
        none.UseClipboard();                                            // a platform with none leaves the process's
        Assert.Same(process, Interaction.Clipboard);
        none.Dispose();
        Assert.Same(process, Interaction.Clipboard);
    }

    [Fact]
    public void ThePlatformLeavesAClipboardSetAfterIt()
    {
        var platform = new ClipboardPlatform(new SystemClipboard());
        platform.UseClipboard();
        var other = new SystemClipboard();
        Interaction.Clipboard = other;                                  // a host's own, set later
        platform.Dispose();
        Assert.Same(other, Interaction.Clipboard);
        Interaction.Clipboard = null;
    }

    [Theory]
    [InlineData("text/plain;charset=utf-8", "text/html,text/plain,text/plain;charset=utf-8,UTF8_STRING")]
    [InlineData("UTF8_STRING", "TARGETS,UTF8_STRING,STRING,text/plain")]                     // an X11 app under Xwayland
    [InlineData("text/plain", "text/plain,image/png")]
    [InlineData("TEXT/PLAIN;CHARSET=UTF-8", "TEXT/PLAIN;CHARSET=UTF-8")]
    [InlineData(null, "image/png,text/uri-list")]                                            // no text: nothing to paste
    [InlineData(null, "")]
    public void WaylandAsksForTheBestTextFormatOffered(string expected, string offered)
    {
        string[] types = offered.Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected, WaylandClipboard.PreferredMime(types));
    }
}
