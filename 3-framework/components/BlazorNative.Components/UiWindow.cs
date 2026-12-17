using System.Diagnostics;
using BlazorNative.App;
using BlazorNative.Layout;
using BlazorNative.Mirror;

namespace BlazorNative.Components;

/// <summary>
/// The window a component's page is shown in (Cross-Platform-Plan.md §3.2 A, X3), as the DOM's <c>window</c>: the
/// clipboard, frame callbacks, the viewport's size, the title and closing. Components inject it
/// (<c>@inject UiWindow Window</c>); it belongs to one <see cref="DomRenderer"/>, so one per service container.
/// Used on the UI thread only.
/// </summary>
public sealed class UiWindow
{
    private List<(int Id, Action<double> Callback)> _callbacks = new List<(int, Action<double>)>(), _running = new List<(int, Action<double>)>();
    private int _lastId;
    private string _title;

    internal DomRenderer Renderer { get; private set; }

    /// <summary>The page the renderer's components are in, which the host shows: null when it draws off screen (a test).</summary>
    public UiPage Page { get; internal set; }

    /// <summary>
    /// The mirror that shows the document in another app's page when the app runs as a view (Mirror-Plan.md N5); null in a
    /// window. Its <see cref="MirrorGuest.FrameResolver"/> supplies the documents of the document's own frames (N10),
    /// as <c>Page.View.Frames.Resolver</c> does in a window. Set before the first render.
    /// </summary>
    public MirrorGuest Mirror => Renderer?.Mirror;

    internal void Attach(DomRenderer renderer)
    {
        if (Renderer != null && Renderer != renderer)
            throw new InvalidOperationException("a UiWindow belongs to one renderer: give each DomRenderer a service container of its own");
        Renderer = renderer;
    }

    /// <summary>The renderer is gone (the app loaded again, <see cref="BlazorNativeHost"/>): its frame callbacks with it; the next renderer may attach.</summary>
    internal void Detach()
    {
        Renderer = null;
        _callbacks.Clear();
        _running.Clear();
    }

    /// <summary>
    /// The clipboard Ctrl+C and V use, as the DOM's <c>navigator.clipboard</c> (<c>WriteText</c>, <c>ReadTextAsync</c>):
    /// the system's where the platform reaches one, shared with other apps, else the process's.
    /// </summary>
    public UiClipboard Clipboard => Interaction.Clipboard;

    /// <summary>
    /// Runs <paramref name="callback"/> once, before the next frame is brought up to date, with the frame's time in
    /// milliseconds (a monotonic clock), as the DOM's <c>requestAnimationFrame</c>; a frame is asked for though nothing
    /// changed. Returns an id for <see cref="CancelAnimationFrame"/>.
    /// </summary>
    public int RequestAnimationFrame(Action<double> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _callbacks.Add((++_lastId, callback));
        return _lastId;
    }

    public void CancelAnimationFrame(int id)
    {
        _callbacks.RemoveAll(c => c.Id == id);
        _running.RemoveAll(c => c.Id == id);
    }

    /// <summary>Whether a frame callback waits for the next frame.</summary>
    public bool FrameRequested => _callbacks.Count > 0;

    /// <summary>
    /// Before each frame: a title set before the page was shown reaches the platform, and the callbacks asked for before
    /// this frame run; those they ask for wait for the next one. A callback that throws is reported as the dispatcher's
    /// work is (<see cref="UiDispatcher"/>), and the others still run.
    /// </summary>
    internal void BeforeFrame()
    {
        if (_title != null && Page?.Platform is { } platform && !ReferenceEquals(platform.Title, _title))
            platform.SetTitle(_title);
        if (_callbacks.Count == 0)
            return;
        (_running, _callbacks) = (_callbacks, _running);
        double now = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        while (_running.Count > 0)
        {
            Action<double> callback = _running[0].Callback;
            _running.RemoveAt(0);
            try
            {
                callback(now);
            }
            catch (Exception e) when (Renderer?.Dispatcher is UiDispatcher dispatcher)
            {
                dispatcher.Report(e);
            }
        }
    }

    /// <summary>
    /// The viewport's width in CSS pixels, as the DOM's <c>innerWidth</c>: the size the page was last laid out at, divided by
    /// its device pixel ratio; 0 before.
    /// </summary>
    /// <remarks>
    /// At a ratio, rounded to whole CSS px, as the DOM's <c>long</c>: the device size was rounded from a whole CSS (logical)
    /// size, which this gives back for any ratio of at least 1 (a 641 px window at 1.5 is 962 device px).
    /// </remarks>
    /// <remarks>Shown in another app's page, the host's frame's as of its last frame (Mirror-Plan.md N5).</remarks>
    public double InnerWidth => Renderer?.Mirror is { } mirror ? Math.Round(mirror.ViewportWidth)
        : Renderer?.Interaction?.View is { } view ? Css(view.Layout.ViewportWidth, view.DeviceScale) : 0;

    public double InnerHeight => Renderer?.Mirror is { } mirror ? Math.Round(mirror.ViewportHeight)
        : Renderer?.Interaction?.View is { } view ? Css(view.Layout.ViewportHeight, view.DeviceScale) : 0;

    private static double Css(int units, float ratio)
    {
        double device = units / (double)LayoutUnits.PerPixel;
        return ratio == 1 ? device : Math.Round(device / ratio, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The window's title; one set here reaches the window at the next frame. Shown in another app's page, it is the
    /// document's title, as the DOM's <c>document.title</c> sets it (the head's last <c>title</c>, made when there is none),
    /// which the host reads (Mirror-Plan.md N6).
    /// </summary>
    public string Title
    {
        get => _title ?? Page?.Platform?.Title ?? "";
        set
        {
            _title = value ?? "";
            if (Renderer?.Mirror != null)
                SetDocumentTitle(Renderer.Document, _title);
        }
    }

    private static void SetDocumentTitle(Dom.Document document, string text)
    {
        Dom.Element head = null, title = null;
        for (Dom.Element e = document.DocumentElement?.FirstElementChild; e != null && head == null; e = e.NextElementSibling)
        {
            if (e.Tag == KnownAtoms.Head)
                head = e;
        }
        for (Dom.Element e = head?.FirstElementChild; e != null; e = e.NextElementSibling)
        {
            if (e.Tag == KnownAtoms.Title)
                title = e;
        }
        if (head == null || title?.TextContent == text)
            return;
        if (title == null)
            head.AppendChild(title = document.CreateElement(KnownAtoms.Title));
        while (title.FirstChild != null)
            title.RemoveChild(title.FirstChild);
        title.AppendChild(document.CreateText(text));
    }

    /// <summary>
    /// Asks the app to stop, as the window's close does; nothing before the page is shown. Shown in another app's page, it
    /// closes the view (Mirror-Plan.md N6): the host is told, and the app's run returns.
    /// </summary>
    public void Close()
    {
        if (Renderer?.Mirror is { } mirror)
            mirror.Close("the app closed its view");
        else
            Page?.Platform?.Close();
    }

    /// <summary>
    /// What the page's last update cost (Performance-Plan.md P0): each stage's time and allocation, and how much it
    /// restyled, laid out and painted; all 0 when it found nothing to do, and always without
    /// <see cref="PerformanceDiagnostics"/>. Reading it allocates nothing.
    /// </summary>
    /// <remarks>
    /// A change is brought up to date after the frame callbacks of the frame it waits for, so a callback asked for from that
    /// frame's callback, a frame later, reads its update. A component that shows the figures must not ask for a frame as it
    /// does: its own re-render is an update too, which it would then show instead.
    /// </remarks>
    public UiUpdateCosts LastUpdate => PerformanceDiagnostics.Enabled && Renderer?.Interaction?.View is { } view ? UiUpdateCosts.Of(view) : default;

    /// <summary>
    /// What the last event a component handled cost before any update: the handler, Razor's renders and diffs, the DOM edits.
    /// An event no component listens to is not one. Default without <see cref="PerformanceDiagnostics"/>.
    /// </summary>
    public UiEventCosts LastEvent => PerformanceDiagnostics.Enabled && Renderer is { } r
        ? new UiEventCosts(r.LastEventMilliseconds, r.LastEventAllocated, r.LastEventComponentsRendered, r.LastEventEdits)
        : default;

    /// <summary>
    /// Cancels the engine's default action (a key's scrolling, a press's focusing) for the event being handled, as the DOM's
    /// <c>event.preventDefault()</c>, for a choice made in the handler. A component that is to run in a browser too binds
    /// <c>@on…:preventDefault</c> to a flag the handler sets instead, read after the handler (<see cref="DomRenderer"/>).
    /// </summary>
    /// <remarks>Only in a handler's synchronous part; nothing outside one.</remarks>
    public void PreventDefault() => Renderer?.PreventDefault();
}

/// <summary>What one event cost on the UI thread before the page's update (<see cref="UiWindow.LastEvent"/>).</summary>
/// <param name="Milliseconds">The handler, Razor's renders and diffs, and the DOM edits.</param>
/// <param name="Bytes">Allocated on the UI thread meanwhile.</param>
/// <param name="ComponentsRendered">Components rendered again; one whose <c>ShouldRender</c> said no is not counted.</param>
/// <param name="Edits">DOM edits: nodes inserted, removed or moved, attributes set or removed, texts changed.</param>
public readonly record struct UiEventCosts(double Milliseconds, long Bytes, int ComponentsRendered, int Edits);

/// <summary>Events' costs summed since a renderer started (<see cref="DomRenderer.Totals"/>): as <see cref="UiEventCosts"/>, with how many events and what applying the edits took of them.</summary>
/// <param name="ApplyMilliseconds">Applying the renders' edits to the DOM; the rest of <paramref name="Milliseconds"/> is the handlers, Razor's renders and diffs.</param>
/// <param name="ApplyBytes">Allocated meanwhile.</param>
public readonly record struct RazorCosts(int Events, double Milliseconds, long Bytes, int ComponentsRendered, int Edits, double ApplyMilliseconds, long ApplyBytes)
{
    public static RazorCosts operator -(RazorCosts a, RazorCosts b)
        => new RazorCosts(a.Events - b.Events, a.Milliseconds - b.Milliseconds, a.Bytes - b.Bytes, a.ComponentsRendered - b.ComponentsRendered,
            a.Edits - b.Edits, a.ApplyMilliseconds - b.ApplyMilliseconds, a.ApplyBytes - b.ApplyBytes);

    public static RazorCosts operator +(RazorCosts a, RazorCosts b)
        => new RazorCosts(a.Events + b.Events, a.Milliseconds + b.Milliseconds, a.Bytes + b.Bytes, a.ComponentsRendered + b.ComponentsRendered,
            a.Edits + b.Edits, a.ApplyMilliseconds + b.ApplyMilliseconds, a.ApplyBytes + b.ApplyBytes);
}

/// <summary>What one update of a page cost on the UI thread (<see cref="UiWindow.LastUpdate"/>).</summary>
/// <param name="Change">What the update redid: nothing, a repaint, or a layout and a repaint.</param>
/// <param name="StyleMilliseconds">Each stage's time; 0 for a stage that did not run.</param>
/// <param name="StyleBytes">Each stage's allocation on the UI thread.</param>
/// <param name="ElementsRestyled">The elements style restyled.</param>
/// <param name="Boxes">The box tree's size, when laid out; else 0.</param>
/// <param name="BlockLayouts">Block-level boxes' content laid out, each time (a memoised repeat is not one), when laid out; else 0.</param>
/// <param name="BoxesClassified">The boxes paint classified: all after a layout, else those of what changed.</param>
/// <param name="PaintCommands">The commands paint wrote: what the viewport can show.</param>
public readonly record struct UiUpdateCosts(ViewChange Change, double StyleMilliseconds, double LayoutMilliseconds, double PaintMilliseconds,
    long StyleBytes, long LayoutBytes, long PaintBytes, int ElementsRestyled, int Boxes, int BlockLayouts, int BoxesClassified, int PaintCommands)
{
    internal static UiUpdateCosts Of(DocumentView view)
    {
        bool laidOut = view.LastChange == ViewChange.LaidOut;
        return new UiUpdateCosts(view.LastChange, view.StyleMilliseconds, view.LayoutMilliseconds, view.PaintMilliseconds,
            view.StyleBytes, view.LayoutBytes, view.PaintBytes, view.ElementsRestyled,
            laidOut ? view.Layout.Counters.Boxes : 0, laidOut ? view.Layout.Counters.Layouts : 0,
            view.LastChange == ViewChange.None ? 0 : view.BoxesClassified, view.LastChange == ViewChange.None ? 0 : view.List.Commands.Count);
    }
}
