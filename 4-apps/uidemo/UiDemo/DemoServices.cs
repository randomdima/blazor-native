using Microsoft.AspNetCore.Components;

namespace UiDemo;

/// <summary>
/// What the demo asks of the page beyond Blazor's API, which a browser answers only through JavaScript: measuring an
/// element, the viewport's size, and a callback before the next frame. Registered by <c>AddDemoServices</c>: the engine's
/// answers natively (EngineServices.cs), stand-ins in a browser (BrowserServices.cs).
/// </summary>
public interface IDemoPage
{
    /// <summary>The element's border box through its transforms, relative to the viewport, in CSS px, as the DOM's <c>getBoundingClientRect()</c>.</summary>
    /// <remarks>Brings style and layout up to date first, as the DOM does.</remarks>
    DemoRect GetBoundingClientRect(ElementReference element);

    /// <summary>The viewport's size in CSS px, as the DOM's <c>innerWidth</c> and <c>innerHeight</c>: the size it was last laid out at.</summary>
    double InnerWidth { get; }

    double InnerHeight { get; }

    /// <summary>Runs <paramref name="callback"/> once before the next frame is brought up to date, with the frame's time in ms, as the DOM's <c>requestAnimationFrame</c>.</summary>
    void RequestAnimationFrame(Action<double> callback);
}

/// <summary>What the last event and the last update cost, for the Tests tab: the engine's own measurements, where it has them.</summary>
public interface IDemoCosts
{
    /// <summary>Whether there are figures; else <see cref="Unavailable"/> says why.</summary>
    bool Available { get; }

    string Unavailable { get; }

    /// <summary>The last event a component handled, before any update: the handler, Razor's renders and diffs, the DOM edits.</summary>
    DemoEventCosts LastEvent { get; }

    /// <summary>
    /// The page's last update. A change is brought up to date after the frame callbacks of the frame it waits for, so a
    /// callback asked for from that frame's callback, a frame later, reads its update.
    /// </summary>
    DemoUpdateCosts LastUpdate { get; }
}

public readonly record struct DemoRect(double X, double Y, double Width, double Height);

/// <param name="Bytes">Allocated on the UI thread meanwhile.</param>
public readonly record struct DemoEventCosts(double Milliseconds, long Bytes, int ComponentsRendered, int Edits);

/// <param name="LaidOut">Whether the update laid the page out; else it restyled and repainted, or did nothing.</param>
/// <param name="Boxes">The box tree's size when laid out, else 0.</param>
/// <param name="BlockLayouts">Block-level boxes' content laid out, when laid out; else 0.</param>
public readonly record struct DemoUpdateCosts(bool LaidOut, double StyleMilliseconds, double LayoutMilliseconds, double PaintMilliseconds,
    long StyleBytes, long LayoutBytes, long PaintBytes, int ElementsRestyled, int Boxes, int BlockLayouts, int BoxesClassified, int PaintCommands);

/// <summary>The demo's services; <c>AddDemoServices</c> is in EngineServices.cs natively and in BrowserServices.cs on the web.</summary>
public static partial class DemoServices;
