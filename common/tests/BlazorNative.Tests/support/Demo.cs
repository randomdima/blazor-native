using BlazorNative.Components;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>
/// 4-apps/uidemo/UiDemo in a view, driven as its window would: a clock of its own for transitions and animations, Razor
/// pumped before each update, the viewport in device px at a ratio.
/// </summary>
internal sealed class Demo : IDisposable
{
    public readonly Document Document;
    public readonly DocumentView View;
    public readonly DomRenderer Razor;
    public readonly Interaction Interaction;
    /// <summary>The viewport in device px: the CSS size asked for times <see cref="Ratio"/>.</summary>
    public readonly int Width, Height;
    public readonly float Ratio;
    private readonly Microsoft.Extensions.DependencyInjection.ServiceProvider _services = UiDemoPage.Services();
    private long _now;

    /// <summary>UiDemo's page, its root components mounted as its startup mounts them: the demo at #app, the head's outlet after the head's content.</summary>
    public Demo(int width = 1280, int height = 800, float ratio = 1)
    {
        (Width, Height) = App.UiPage.DeviceSize((width, height), ratio);
        Ratio = ratio;
        (Document, View) = MarkupPage.Load(UiDemoPage.Markup, view =>
        {
            view.Animations.Clock = () => _now;
            view.DeviceScale = ratio;
        });
        Interaction = new Interaction(View, View.Style);
        Razor = new DomRenderer(Document, _services) { Interaction = Interaction };
        Razor.AddComponentAsync<UiDemo.DemoRoot>(Document.GetElementById("app")).GetAwaiter().GetResult();
        Razor.AddComponentAsync<Microsoft.AspNetCore.Components.Web.HeadOutlet>(Document.DocumentElement!.FirstElementChild!).GetAwaiter().GetResult();
        View.Update(Width, Height);
    }

    /// <summary>The page's title as the host gives it to the window: the head's last <c>title</c>, the one <c>PageTitle</c> renders through the outlet.</summary>
    public string Title => Tree.Elements(Document.DocumentElement!.FirstElementChild!, "head").Select(e => e.Element).Last(e => e.Tag == KnownAtoms.Title).TextContent;

    public Element Id(string id) => Document.GetElementById(id) ?? throw new InvalidOperationException($"no #{id}");

    public IEnumerable<Element> Class(string name)
        => Tree.Elements(Document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass(name));

    public string Text(string id) => Id(id).TextContent;

    /// <summary>Clicks the element's centre once what moves it (a toast sliding in) has settled.</summary>
    public void Click(Element element)
    {
        _now += 1000;
        View.Update(Width, Height);
        (int x, int y) = Centre(element);
        Interaction.PointerMove(x, y);
        Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        Interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Frame();
    }

    /// <summary>The element's centre in the viewport, in device pixels.</summary>
    /// <remarks>Layout boxes are unscrolled: the offsets of the scrollers around the element are taken off.</remarks>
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

    /// <summary>A frame as the host draws one: the frame callbacks, then the update.</summary>
    public void Frame()
    {
        Razor.Pump();
        View.Update(Width, Height);
    }

    /// <summary>Lets transitions and animations finish.</summary>
    public void Settle() => Advance(1000);

    public void Advance(int milliseconds)
    {
        _now += milliseconds;
        Frame();
    }

    /// <summary>A computed value as Chromium serialises it.</summary>
    public string Css(string id, CssProperty property)
    {
        Element element = Id(id);
        return ChromiumFormat.Serialize(property, element.Style![property], element.Style, false, Document.Atoms);
    }

    public Diagnostics Diagnostics => View.Layout.Diagnostics;

    /// <summary>One of the engine's own lengths in CSS px, in device px.</summary>
    public int Device(int css) => Layout.LayoutUnits.DevicePixels(css, Ratio);

    /// <summary>The element's bounding client rect, as the page measures it: CSS px.</summary>
    public (float X, float Y, float Width, float Height) Rect(Element element)
    {
        Assert.True(View.TryGetBoundingClientRect(element, out var rect));
        return rect;
    }

    public void Press(UiKey key, int text = 0)
    {
        Interaction.KeyDown(key, UiModifiers.None, text);
        Interaction.KeyUp(key, UiModifiers.None);
    }

    public void Type(Element field, string text)
    {
        Interaction.Focus(field, visible: true);
        foreach (char c in text)
            Interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
    }

    public void Dispose()
    {
        ((IDisposable)Razor).Dispose();
        _services.Dispose();
    }
}
