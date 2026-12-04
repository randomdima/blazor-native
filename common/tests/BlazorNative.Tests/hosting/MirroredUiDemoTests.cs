using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>
/// 4-apps/uidemo/UiDemo in a host's frame (Mirror-Plan.md N5, ER12): each tab driven through the host as
/// <see cref="UiDemoTests"/> drives it in a window, with the same outcomes, the nested document equal to the guest's after
/// every step (<see cref="MirroredDemo.Settle"/>). The Tests tab's cost figures are the guest's, which has no view.
/// </summary>
[Collection(TextPorts.Collection)]
public class MirroredUiDemoTests
{
    private static IEnumerable<Element> Children(Element parent)
    {
        for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            yield return child;
    }

    [Fact]
    public void TabsSwitchByPointerArrowsAndDigits()
    {
        var demo = new MirroredDemo();
        Assert.NotNull(demo.Document.GetElementById("page-dashboard"));
        demo.Click(demo.Id("tab-form"));
        Assert.NotNull(demo.Document.GetElementById("page-form"));
        Assert.Null(demo.Document.GetElementById("page-dashboard"));
        Assert.Equal("Form", demo.Text("current"));
        Assert.Equal("UI demo: Form", demo.Guest.Renderer.Window.Title);
        Assert.True(demo.Id("tab-form").HasClass("active"));

        demo.Focus(demo.Id("tabs"));
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-data"));
        demo.Press(UiKey.Other, '6');
        Assert.NotNull(demo.Document.GetElementById("page-scroll"));
        demo.Press(UiKey.Other, '7');
        Assert.NotNull(demo.Document.GetElementById("page-tests"));
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-modes"));
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-dashboard"));
        demo.Press(UiKey.End);
        Assert.Equal("Modes", demo.Text("current"));
    }

    [Fact]
    public void TheDashboardRefreshesItsMeters()
    {
        var demo = new MirroredDemo();
        Assert.Equal(4, demo.Class("stat").Count());
        Assert.Equal(48, demo.Class("bar").Count());
        string before = string.Join(",", demo.Class("meterpct").Select(e => e.TextContent));
        demo.Click(demo.Id("refresh"));
        Assert.NotEqual(before, string.Join(",", demo.Class("meterpct").Select(e => e.TextContent)));
    }

    [Fact]
    public void TheFormValidatesAsTypedAndCreatesTheAccount()
    {
        var demo = new MirroredDemo();
        demo.Click(demo.Id("tab-form"));
        Assert.NotNull(demo.Id("create").GetAttribute(demo.Document.Atoms.Intern("disabled")));

        demo.Type(demo.Id("fullname"), "Jane Doe");
        Assert.Equal("jane-doe", demo.Id("username").Control.Value);
        Assert.Equal("Jane Doe", demo.Text("pname"));
        demo.Type(demo.Id("email"), "jane@");
        demo.Focus(demo.Id("bio"));                                            // leaving the address shows its error
        Assert.Contains(demo.Class("error"), e => e.TextContent.Contains("jane@example.com"));
        Assert.True(demo.Id("email").HasClass("invalid"));
        demo.Type(demo.Id("email"), "example.com");
        Assert.DoesNotContain(demo.Class("error"), e => e.TextContent.Contains("jane@example.com"));

        demo.Click(demo.Id("plan-Team"));
        demo.Click(demo.Id("more"));
        Assert.Equal("6", demo.Text("seats"));
        demo.Click(demo.Id("region"));                                         // its list opens over the page, in the host
        Assert.NotNull(demo.Nested.OpenedSelect);
        demo.Press(UiKey.ArrowDown);
        demo.Press(UiKey.ArrowDown);
        demo.Press(UiKey.Enter);
        Assert.Equal("Asia Pacific", demo.Id("region").Control.Value);
        demo.Click(demo.Class("chip").First(e => e.TextContent == "Graphics"));
        Assert.Equal("1 to fix", demo.Text("missing"));
        demo.Click(demo.Id("terms"));
        Assert.Equal("Ready", demo.Text("missing"));
        demo.Click(demo.Id("create"));
        Assert.Equal("Created jane-doe (Jane Doe, jane@example.com) on Team with 6 seats in Asia Pacific; interests Graphics, UI", demo.Text("created"));

        demo.Click(demo.Id("reset"));
        Assert.Equal("", demo.Id("fullname").Control.Value);
        Assert.Null(demo.Document.GetElementById("created"));
    }

    [Fact]
    public void TheGridFiltersSortsPagesAndRemovesTheSelected()
    {
        var demo = new MirroredDemo();
        demo.Click(demo.Id("tab-data"));
        Assert.Equal("30 of 30 services", demo.Text("shown"));
        List<string> Names() => demo.Class("c-name").Skip(1).Select(e => e.TextContent).ToList();
        List<int> Cpus() => demo.Class("c-cpu").Skip(1).Select(e => int.Parse(e.TextContent.TrimEnd('%'))).ToList();
        demo.Click(demo.Class("c-cpu").First());
        Assert.Equal(Cpus().Order(), Cpus());
        demo.Click(demo.Class("c-cpu").First());
        Assert.Equal(Cpus().OrderDescending(), Cpus());

        demo.Click(demo.Id("next"));
        Assert.True(demo.Class("pagebtn").ElementAt(1).HasClass("on"));
        demo.Click(demo.Class("seg").First(e => e.TextContent == "db"));
        Assert.Equal("8 of 30 services", demo.Text("shown"));
        demo.Type(demo.Id("search"), "1");
        Assert.All(Names(), name => Assert.Contains("1", name));
        int shown = Names().Count;
        demo.Click(demo.Class("gridrow").First(e => !e.HasClass("head")).FirstElementChild.NextElementSibling);
        Assert.Equal(Names()[0], demo.Id("details").FirstElementChild.TextContent);
        demo.Click(demo.Id("all"));
        Assert.Equal($"Remove {shown}", demo.Text("remove"));
        demo.Click(demo.Id("remove"));
        Assert.Equal($"0 of {30 - shown} services", demo.Text("shown"));
    }

    [Fact]
    public void WidgetsAnswerPointerAndKeys()
    {
        var demo = new MirroredDemo();
        demo.Click(demo.Id("tab-widgets"));
        demo.Click(demo.Class("foldhead").ElementAt(1));
        Assert.Contains("Vulkan", Assert.Single(demo.Class("foldbody")).TextContent);

        demo.Focus(demo.Id("switch-bluetooth"));
        demo.Press(UiKey.Space, ' ');
        Assert.True(demo.Id("switch-bluetooth").HasClass("on"));

        demo.Focus(demo.Id("hue"));
        demo.Press(UiKey.Home);
        Assert.Equal("rgb(217, 38, 38)", demo.Text("colour"));
        demo.Click(Children(demo.Id("light")).Last());
        Assert.Equal("rgb(255, 255, 255)", demo.Text("colour"));

        demo.Click(demo.Id("dialog"));
        Assert.NotNull(demo.Document.GetElementById("modal"));
        Assert.Equal(demo.Id("cancel"), demo.Nested.Focused);                  // focused by the guest, through the host
        demo.Press(UiKey.Escape);
        Assert.Null(demo.Document.GetElementById("modal"));
        Assert.Equal(demo.Id("dialog"), demo.Nested.Focused);

        demo.Click(demo.Id("toast"));
        Assert.Single(demo.Class("toastitem"));
        demo.Click(demo.Class("close").Single());
        Assert.Empty(demo.Class("toastitem"));
    }

    [Fact]
    public void ThePadReportsPointerWheelAndKeys()
    {
        var demo = new MirroredDemo();
        demo.Click(demo.Id("tab-events"));
        Layout.LayoutRect pad = demo.View.Layout.BoxOf(demo.Id("pad"));
        int x = pad.X / 64 + 100, y = pad.Y / 64 + 100;
        demo.Interaction.PointerMove(x, y);
        demo.Settle();
        Assert.Equal(x, double.Parse(demo.Text("px")), 9);
        Assert.Equal(y, double.Parse(demo.Text("py")), 9);
        demo.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        demo.Interaction.PointerMove(x + 10, y + 5);
        demo.Interaction.PointerUp(Interaction.PrimaryButton, x + 10, y + 5);
        demo.Settle();
        Assert.Equal(2, demo.Class("dotmark").Count());
        demo.Interaction.Wheel(0, 2, x, y);
        demo.Settle();
        Assert.Equal("1", demo.Text("wheel"));
        demo.Press(UiKey.Other, 'q');
        Assert.Equal("q", demo.Text("key"));
        demo.Click(demo.Id("clear"));
        Assert.Empty(demo.Class("dotmark"));
    }

    [Fact]
    public void ScrollersMoveByLinksAndMessagesAreTyped()
    {
        var demo = new MirroredDemo();
        demo.Click(demo.Id("tab-scroll"));
        Element article = demo.Id("article"), section = demo.Id("section-5");
        demo.Click(demo.Class("toclink").ElementAt(5));
        Assert.True(section.State.HasFlag(ElementState.Target));                // a fragment link, the host's default action
        Assert.True(demo.View.Scroll.Offset(article).Y > 0);

        demo.Click(demo.Id("more"));
        Assert.Equal("60 messages", demo.Text("messagecount"));
        demo.Type(demo.Id("message"), "hello");
        demo.Press(UiKey.Enter);
        Assert.Equal("hello", demo.Id("message-60").TextContent);
    }

    [Fact]
    public void TheTestsTabBuildsEachScenario()
    {
        var demo = new MirroredDemo();
        demo.Click(demo.Id("tab-tests"));
        Assert.Equal(10_000, demo.Class("row").Count());
        foreach (string scenario in (string[])["restyle", "selectors", "animations", "paint", "flex", "text", "positioned", "matrix", "pointer", "list"])
        {
            demo.Click(demo.Id("scenario-" + scenario));
            Assert.NotNull(demo.Document.GetElementById("test-" + scenario));
            Assert.Single(demo.Class("scenariobody"));
            Assert.True(demo.Id("scenario-" + scenario).HasClass("on"));
            Assert.True(demo.View.Layout.Diagnostics.Count == 0, string.Join("\n", demo.View.Layout.Diagnostics));
        }
        Assert.Equal(0, demo.Guest.Mirror.StaleEvents);
    }
}
