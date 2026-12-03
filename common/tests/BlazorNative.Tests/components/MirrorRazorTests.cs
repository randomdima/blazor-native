using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Tests.Components;

namespace BlazorNative.Tests;

/// <summary>
/// A stock Razor root mirrored in process (Mirror-Plan.md N5; ER12–ER14): started headless by its host, shown in a host's
/// frame, driven by the host's input. <c>@bind</c> round-trips, Blazor's focus call and measuring go through the host,
/// declared <c>:preventDefault</c> and <c>:stopPropagation</c> hold, and the nested document equals the guest's after each step.
/// </summary>
[Collection(TextPorts.Collection)]
public class MirrorRazorTests
{
    private const string Page = """
        <!DOCTYPE html>
        <html><head><title>probe</title><style>
        html, body { margin: 0; font-family: sans-serif; font-size: 14px; }
        input, select, button, span, div { display: block; }
        </style></head><body><div id="app"></div></body></html>
        """;

    private sealed class Mirrored
    {
        public readonly MirrorHost Host = new MirrorHost();
        public readonly BlazorNativeHost Guest;

        public Mirrored()
        {
            BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
            builder.HostPageMarkup = Page;
            builder.RootComponents.Add<MirrorProbe>("#app");
            Guest = builder.Build();
            Guest.StartMirrored(Host.GuestChannel);
            Settle();
        }

        public void Settle()
        {
            Host.Settle(Guest.PumpMirrored);
            Assert.Equal(MirrorTests.Describe(Guest.Renderer.Document), MirrorTests.Describe(Host.NestedDocument));
        }

        public Element Nested(string id) => Host.NestedDocument.GetElementById(id) ?? throw new InvalidOperationException($"no #{id}");

        public string Text(string id) => Nested(id).TextContent;

        public void Click(string id)
        {
            Layout.LayoutRect box = Host.Applier.View.Layout.BoxOf(Nested(id));
            int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
            Host.Interaction.PointerMove(x, y);
            Host.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            Host.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
            Settle();
        }

        public void Type(string text)
        {
            foreach (char c in text)
                Host.Interaction.KeyDown(UiKey.Other, UiModifiers.None, c);
        }
    }

    [Fact]
    public void ARazorViewWorksInAFrameAsInAWindow()
    {
        var view = new Mirrored();
        Assert.Same(view.Nested("name"), view.Host.Interaction.InnermostFocused);      // FocusAsync on the first render, applied by the host

        view.Type("Jane");
        Assert.Equal("Jane", view.Nested("name").Control.Value);                    // typed in the host at once
        view.Settle();
        Assert.Equal("Jane", view.Text("shown"));                                     // @bind:event="oninput" reached the guest and came back

        view.Host.Nested.Focus(view.Nested("later"), visible: true);
        view.Type("x");
        view.Settle();
        Assert.Equal("", view.Text("later-shown"));                                  // @bind on change: not yet
        view.Host.Nested.Focus(view.Nested("name"), visible: true);
        view.Settle();
        Assert.Equal("x", view.Text("later-shown"));

        view.Host.Nested.Focus(view.Nested("nokeys"), visible: true);
        view.Type("q");
        Assert.Equal("", view.Nested("nokeys").Control.Value);                      // prevented in the host, no round trip
        view.Settle();
        Assert.Equal("1", view.Text("keys"));

        view.Click("inner");
        Assert.Equal("1 0", view.Text("clicks"));                                    // stopped before the outer handler

        view.Click("check");
        Assert.Equal("True", view.Text("checked"));
        view.Host.Nested.Focus(view.Nested("pick"), visible: true);
        view.Host.Interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        view.Settle();
        Assert.Equal("y", view.Text("choice"));

        view.Click("measure");
        Assert.Equal("0 0 0 0", view.Text("rect"));                                  // asked for: a frame late
        view.Click("measure");
        Layout.LayoutRect box = view.Host.Applier.View.Layout.BoxOf(view.Nested("box"));
        Assert.Equal($"0 {box.Y / 64f} 120 30", view.Text("rect"));

        Assert.Equal(0, view.Guest.Mirror.StaleEvents);
    }
}
