using BlazorNative.Components;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>
/// 4-apps/uidemo/UiDemo as a view (Mirror-Plan.md N5): started headless through its host builder, mirrored into a host
/// page's frame that fills the host's viewport, and driven through the host's interaction as <see cref="Demo"/> drives a
/// window. Each action settles both sides, and the nested document then equals the guest's.
/// </summary>
internal sealed class MirroredDemo
{
    public readonly MirrorHost Host;
    public readonly BlazorNativeHost Guest;
    private long _now;

    public MirroredDemo(int width = 1280, int height = 800, float ratio = 1)
    {
        Host = new MirrorHost(width, height, ratio);
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.HostPageMarkup = UiDemoPage.Markup;
        UiDemo.DemoServices.AddDemoServices(builder.Services);
        builder.RootComponents.Add<UiDemo.DemoRoot>("#app");
        builder.RootComponents.Add<Microsoft.AspNetCore.Components.Web.HeadOutlet>("head::after");
        Guest = builder.Build();
        Guest.StartMirrored(Host.GuestChannel);
        Host.Settle(Guest.PumpMirrored);
        View.Animations.Clock = () => _now;
        Settle();
    }

    /// <summary>The nested document, the host's copy of the guest's.</summary>
    public Document Document => Host.NestedDocument;
    public DocumentView View => Host.Applier.View;

    /// <summary>The host's interaction: input goes through the frame, as a person's would.</summary>
    public Interaction Interaction => Host.Interaction;

    /// <summary>The nested document's interaction, for focus by code and what is focused there.</summary>
    public Interaction Nested => Host.Nested;

    public Element Id(string id) => Document.GetElementById(id) ?? throw new InvalidOperationException($"no #{id}");

    public IEnumerable<Element> Class(string name)
        => Tree.Elements(Document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass(name));

    public string Text(string id) => Id(id).TextContent;

    /// <summary>Both sides brought up to date, transitions finished; the two documents compared.</summary>
    public void Settle()
    {
        _now += 1000;
        Host.Settle(Guest.PumpMirrored);
        string guest = MirrorTests.Describe(Guest.Renderer.Document), nested = MirrorTests.Describe(Document);
        if (guest != nested)
            Assert.Fail($"the nested document differs from the guest's\n{FirstDifference(guest, nested)}");
    }

    private static string FirstDifference(string a, string b)
    {
        string[] x = a.Split('\n'), y = b.Split('\n');
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            if (x[i] != y[i])
                return $"line {i}: guest {x[i]}\nnested {y[i]}";
        }
        return $"lengths {x.Length} and {y.Length}";
    }

    /// <summary>Clicks the element's centre once what moves it (a toast sliding in) has settled.</summary>
    public void Click(Element element)
    {
        _now += 1000;
        Host.FrameUpdate();
        (int x, int y) = Centre(element);
        Interaction.PointerMove(x, y);
        Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        Interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Settle();
    }

    /// <summary>The element's centre in the host's viewport, in device px: the frame is at its origin.</summary>
    public (int X, int Y) Centre(Element element)
    {
        Layout.LayoutRect box = View.Layout.BoxOf(element);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        for (Element a = element.Parent as Element; a != null; a = a.Parent as Element)
        {
            (int sx, int sy) = View.Scroll.Offset(a);
            x -= sx;
            y -= sy;
        }
        return (x, y);
    }

    public void Press(UiKey key, int text = 0)
    {
        Interaction.KeyDown(key, UiModifiers.None, text);
        Interaction.KeyUp(key, UiModifiers.None);
        Settle();
    }

    public void Focus(Element element)
    {
        Nested.Focus(element, visible: true);
        Settle();
    }

    public void Type(Element field, string text)
    {
        Nested.Focus(field, visible: true);
        foreach (char c in text)
            Interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
        Settle();
    }
}
