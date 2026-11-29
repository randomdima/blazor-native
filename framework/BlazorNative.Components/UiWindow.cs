using System.Diagnostics;
using BlazorNative.App;
using BlazorNative.Layout;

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

    internal void Attach(DomRenderer renderer)
    {
        if (Renderer != null && Renderer != renderer)
            throw new InvalidOperationException("a UiWindow belongs to one renderer: give each DomRenderer a service container of its own");
        Renderer = renderer;
    }

    /// <summary>The text copied or cut last, which Ctrl+V pastes.</summary>
    /// <remarks>The process's own clipboard until the system's is reached (Tech-Debt W5).</remarks>
    public string Clipboard
    {
        get => Interaction.Clipboard;
        set => Interaction.Clipboard = value ?? "";
    }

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
    /// this frame run; those they ask for wait for the next one.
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
            callback(now);
        }
    }

    /// <summary>The viewport's width in CSS pixels, as the DOM's <c>innerWidth</c>: the size the page was last laid out at; 0 before.</summary>
    public double InnerWidth => (Renderer?.Interaction?.View.Layout.ViewportWidth ?? 0) / (double)LayoutUnits.PerPixel;

    public double InnerHeight => (Renderer?.Interaction?.View.Layout.ViewportHeight ?? 0) / (double)LayoutUnits.PerPixel;

    /// <summary>The window's title; one set here reaches the window at the next frame.</summary>
    public string Title
    {
        get => _title ?? Page?.Platform?.Title ?? "";
        set => _title = value ?? "";
    }

    /// <summary>Asks the app to stop, as the window's close does; nothing before the page is shown.</summary>
    public void Close() => Page?.Platform?.Close();
}
