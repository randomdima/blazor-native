using System.Net;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Platform;
using BlazorNative.Text;
using PixelRect = BlazorNative.Paint.PixelRect;
using BlazorNative.Vulkan;

namespace BlazorNative.App;

/// <summary>
/// A window's frame drawn by the app where the system draws none (Cross-Platform-Plan.md X4; GNOME's Wayland): a title bar
/// with the title and minimise, maximise and close buttons, and around a floating window a shadow its edges resize from.
/// It is a document of its own, drawn under the page with the page's origin at <see cref="Content"/>. As the input sink it
/// keeps the frame's input and passes the page's on, moved to the page's coordinates.
/// </summary>
/// <remarks>
/// Its sizes below are CSS px. The window's size, every surface coordinate, the rectangles it reports and what it sends the
/// platform are device px: its CSS px multiplied by <see cref="DeviceScale"/> and rounded (HiDPI-Plan.md §4).
/// </remarks>
public sealed class UiWindowFrame : IUiInputSink
{
    public const int TitleHeight = 40;

    /// <summary>The shadow around a floating window, outside its geometry; only its inner <see cref="OuterGrip"/> pixels take the pointer.</summary>
    public const int Margin = 14;

    /// <summary>How far outside and inside a floating window's visible edge the edge is grabbed to resize it.</summary>
    public const int OuterGrip = 4, InnerGrip = 2;

    /// <summary>How far along an edge from a corner a grab resizes both ways.</summary>
    private const int CornerGrip = 20;

    private const int Radius = 12;
    private const long DoubleClickMilliseconds = 400;

    private readonly UiPlatform _platform;
    private readonly IUiInputSink _page;
    private readonly bool _translucent;
    private readonly UiPage _chrome;
    private readonly Interaction _interaction;
    private readonly Element _window, _root;
    private readonly Element _minimize, _maximize, _close, _titleBar, _title;
    private string _shownTitle;
    private UiWindowState _state = (UiWindowState)(-1);
    private (int X, int Y) _drawnOrigin = (-1, -1);
    private (int X, int Y, int Width, int Height) _placed = (-1, -1, -1, -1);
    private bool _inPage;
    private int _pageButtons;
    private (int X, int Y) _pointer;
    private long _lastTitlePress = long.MinValue / 2;

    /// <param name="page">Where the page's input goes.</param>
    /// <param name="translucent">The surface blends with what is behind it: a floating window has a shadow.</param>
    public UiWindowFrame(UiPlatform platform, IUiInputSink page, TextPort text, GlyphCache glyphs, bool translucent)
    {
        (_platform, _page, _translucent) = (platform, page, translucent);
        _chrome = new UiPage("frame.html", Markup(platform.Title), text, glyphs);
        _chrome.View.TransparentCanvas = translucent;
        Document document = _chrome.Document;
        _root = document.DocumentElement;
        _window = document.GetElementById("window");
        _titleBar = document.GetElementById("titlebar");
        _title = document.GetElementById("title");
        _shownTitle = platform.Title;
        _minimize = document.GetElementById("minimize");
        _maximize = document.GetElementById("maximize");
        _close = document.GetElementById("close");
        _interaction = _chrome.Interaction;
        _interaction.Dispatched += OnChromeEvent;
        if (platform.DeviceScale != 1)
            DeviceScale = platform.DeviceScale;             // its minimum size sent once, in device px at the platform's ratio
        else
            SetMinimumSize();
    }

    /// <summary>
    /// The device pixel ratio the frame is drawn at, its page's: <see cref="UiPlatform.Size"/> is taken as device px. The
    /// platform's when made (<see cref="UiPlatform.DeviceScale"/>); setting it restyles the frame's document.
    /// </summary>
    public float DeviceScale
    {
        get => _chrome.DeviceScale;
        set
        {
            if (value == _chrome.DeviceScale)
                return;
            _chrome.DeviceScale = value;
            _placed = (-1, -1, -1, -1);
            if (value == 1)
                _titleBar.RemoveAttribute("style");
            else
                _titleBar.SetAttribute("style", $"height: {Css(Device(TitleHeight))}");     // as the frame rounds it, where 40 × ratio is not whole
            SetMinimumSize();
        }
    }

    private void SetMinimumSize() => _platform.SetMinimumSize(Device(3 * TitleHeight + 120), Device(TitleHeight + 40));

    /// <summary>One of the frame's lengths in CSS px, in device px.</summary>
    private int Device(int css) => LayoutUnits.DevicePixels(css, _chrome.DeviceScale);

    /// <summary>A length in device px as the frame's document writes it, in CSS px: at a ratio, a device px is a fraction of one.</summary>
    private string Css(int device)
        => _chrome.DeviceScale == 1 ? $"{device}px" : FormattableString.Invariant($"{device / (double)_chrome.DeviceScale:0.#####}px");

    /// <summary>The surface's size: the window's with its shadow.</summary>
    public (int Width, int Height) Surface { get; private set; }

    /// <summary>The window's rectangle in the surface.</summary>
    public (int X, int Y, int Width, int Height) Window { get; private set; }

    /// <summary>The page's rectangle in the surface: the window below the title bar.</summary>
    public (int X, int Y, int Width, int Height) Content { get; private set; }

    /// <summary>The cursor the frame shows where the pointer is; null where the page's shows.</summary>
    public UiCursor? Cursor => _inPage || _pageButtons > 0 ? null : CursorOf(EdgesAt(_pointer.X, _pointer.Y));

    private bool Floating => (_platform.State & (UiWindowState.Maximized | UiWindowState.Fullscreen | UiWindowState.Tiled)) == 0;

    /// <summary>
    /// Lays the frame out for the window's size and state, and tells the platform where the window is in the surface and
    /// what of it is opaque: none unless <paramref name="pageOpaque"/> (<see cref="UiPage.CanvasOpaque"/>).
    /// </summary>
    public void Layout(bool pageOpaque)
    {
        (int width, int height) = _platform.Size;
        bool fullscreen = (_platform.State & UiWindowState.Fullscreen) != 0;
        bool shadow = Floating && _translucent;
        int margin = shadow ? Device(Margin) : 0, margins = shadow ? Device(2 * Margin) : 0, title = fullscreen ? 0 : Device(TitleHeight);
        // Both margins rounded as one, so the surface is its logical size at the ratio rounded as a whole (Wayland's buffer
        // size): at 1.25 the shadow is 18 device px before the window and 17 after.
        Surface = (width + margins, height + margins);
        Window = (margin, margin, width, height);
        Content = (margin, margin + title, width, Math.Max(0, height - title));
        _platform.SetWindowGeometry(margin, margin, width, height, margin > 0 ? Device(OuterGrip) : 0);
        _platform.SetOpaqueRegion(OpaqueRegion(Surface, margin, pageOpaque, DeviceScale));
    }

    /// <summary>Brings the renderer's frame up to date with the layout and the state; false when nothing changed.</summary>
    public bool Render(UiRenderer renderer)
    {
        if (!Update() && _drawnOrigin == (Content.X, Content.Y))
            return false;
        _drawnOrigin = (Content.X, Content.Y);
        renderer.SetWindowFrame(_chrome.List, Content.X, Content.Y);
        return true;
    }

    /// <summary>Brings the frame's document up to date with the layout and the state; false when nothing changed.</summary>
    public bool Update()
    {
        UiWindowState state = _platform.State & ~UiWindowState.Suspended;
        if (state != _state)
        {
            _state = state;
            var classes = new List<string>();
            if ((state & UiWindowState.Active) == 0)
                classes.Add("backdrop");
            if (!Floating)
                classes.Add("flush");
            if ((state & UiWindowState.Fullscreen) != 0)
                classes.Add("fullscreen");
            _root.SetAttribute("class", string.Join(' ', classes));
        }
        if (Window != _placed)
        {
            _placed = Window;
            (int x, int y, int width, int height) = Window;
            _window.SetAttribute("style", $"left: {Css(x)}; top: {Css(y)}; width: {Css(width)}; height: {Css(height)}");
        }
        if (!ReferenceEquals(_platform.Title, _shownTitle))
            _title.TextContent = _shownTitle = _platform.Title;
        return _chrome.View.Update(Surface.Width, Surface.Height) != ViewChange.None;
    }

    /// <summary>
    /// The surface's opaque part (<see cref="UiPlatform.SetOpaqueRegion"/>): none when the page is not drawn opaque; else,
    /// with a shadow <paramref name="margin"/>, the window inside it below its rounded top corners (the title bar's rows
    /// beside them are left out; the bottom corners are square, W14); without one, all of the surface. In device px at <paramref name="ratio"/>.
    /// </summary>
    public static PixelRect? OpaqueRegion((int Width, int Height) surface, int margin, bool pageOpaque, float ratio = 1)
    {
        int corners = margin > 0 ? LayoutUnits.DevicePixels(Radius, ratio) : 0;
        var rect = new PixelRect(margin, margin + corners, surface.Width - 2 * margin, surface.Height - 2 * margin - corners);
        return pageOpaque && rect.Width > 0 && rect.Height > 0 ? rect : null;
    }

    /// <summary>
    /// The edges a press at a surface point would resize: those whose grip, across the visible edge, it is in (on an opaque
    /// surface, with no shadow to grab, the grip is all inside); none on a window that is not floating.
    /// </summary>
    public UiEdges EdgesAt(int x, int y)
    {
        if (!Floating)
            return UiEdges.None;
        (int wx, int wy, int width, int height) = Window;
        int inner = Device(wx > 0 ? InnerGrip : InnerGrip + OuterGrip), corner = Device(CornerGrip);
        bool left = x < wx + inner, right = x >= wx + width - inner, top = y < wy + inner, bottom = y >= wy + height - inner;
        if (left || right)
            (top, bottom) = (top || y < wy + corner, bottom || y >= wy + height - corner);
        else if (top || bottom)
            (left, right) = (x < wx + corner, x >= wx + width - corner);
        return (left ? UiEdges.Left : 0) | (right ? UiEdges.Right : 0) | (top ? UiEdges.Top : 0) | (bottom ? UiEdges.Bottom : 0);
    }

    private static UiCursor CursorOf(UiEdges edges) => edges switch
    {
        UiEdges.Left or UiEdges.Right => UiCursor.EwResize,
        UiEdges.Top or UiEdges.Bottom => UiCursor.NsResize,
        UiEdges.Top | UiEdges.Left or UiEdges.Bottom | UiEdges.Right => UiCursor.NwseResize,
        UiEdges.Top | UiEdges.Right or UiEdges.Bottom | UiEdges.Left => UiCursor.NeswResize,
        _ => UiCursor.Default,
    };

    private bool InContent(int x, int y)
        => x >= Content.X && x < Content.X + Content.Width && y >= Content.Y && y < Content.Y + Content.Height && EdgesAt(x, y) == UiEdges.None;

    private Element ButtonAt(int x, int y)
    {
        for (Element element = _chrome.List.HitTest(x, y).Element; element != null; element = element.Parent as Element)
        {
            if (element == _minimize || element == _maximize || element == _close)
                return element;
        }
        return null;
    }

    private bool InTitleBar(int x, int y)
        => x >= Window.X && x < Window.X + Window.Width && y >= Window.Y && y < Window.Y + Device(TitleHeight) && (_platform.State & UiWindowState.Fullscreen) == 0;

    private void OnChromeEvent(UiEvent e)
    {
        if (e.Type != UiEventType.Click)
            return;
        for (Element element = e.Target; element != null; element = element.Parent as Element)
        {
            if (element == _close)
                _platform.Close();
            else if (element == _maximize)
                _platform.SetMaximized((_platform.State & UiWindowState.Maximized) == 0);
            else if (element == _minimize)
                _platform.Minimize();
            else
                continue;
            return;
        }
    }

    void IUiInputSink.Taken(long timestamp) => _page.Taken(timestamp);

    void IUiInputSink.PointerMove(int x, int y)
    {
        _pointer = (x, y);
        if (_pageButtons > 0 || InContent(x, y))
        {
            if (!_inPage)
            {
                _interaction.PointerLeave();
                _inPage = true;
            }
            _page.PointerMove(x - Content.X, y - Content.Y);
            return;
        }
        if (_inPage)
        {
            _page.PointerLeave();
            _inPage = false;
        }
        _interaction.PointerMove(x, y);
    }

    void IUiInputSink.PointerButton(int button, bool down, int x, int y, bool click)
    {
        _pointer = (x, y);
        if (_pageButtons > 0 || (down && InContent(x, y)))
        {
            _pageButtons = Math.Max(0, _pageButtons + (down ? 1 : -1));
            _page.PointerButton(button, down, x - Content.X, y - Content.Y, click);
            return;
        }
        if (!down)
        {
            _interaction.PointerUp(button, x, y, click);
            return;
        }
        UiEdges edges = EdgesAt(x, y);
        if (edges != UiEdges.None)
        {
            if (button == Interaction.PrimaryButton)
                _platform.BeginResize(edges);
            return;
        }
        if (ButtonAt(x, y) != null)
        {
            _interaction.PointerDown(button, x, y);
            return;
        }
        if (!InTitleBar(x, y))
            return;
        if (button == 2)
            _platform.ShowWindowMenu(x, y);
        else if (button == Interaction.PrimaryButton)
        {
            long now = Environment.TickCount64;
            if (now - _lastTitlePress <= DoubleClickMilliseconds)
            {
                _lastTitlePress = long.MinValue / 2;
                _platform.SetMaximized((_platform.State & UiWindowState.Maximized) == 0);
            }
            else
            {
                _lastTitlePress = now;
                _platform.BeginMove();
            }
        }
    }

    void IUiInputSink.PointerTouch(bool touch)
    {
        _page.PointerTouch(touch);
        _interaction.Touch = touch;
    }

    bool IUiInputSink.TouchPans(int x, int y, bool horizontally)
        => !InContent(x, y) || _page.TouchPans(x - Content.X, y - Content.Y, horizontally);

    void IUiInputSink.PointerLeave()
    {
        if (_inPage)
            _page.PointerLeave();
        _interaction.PointerLeave();
        (_inPage, _pageButtons) = (false, 0);
    }

    void IUiInputSink.Wheel(int notchesX, int notchesY, int x, int y)
    {
        if (InContent(x, y))
            _page.Wheel(notchesX, notchesY, x - Content.X, y - Content.Y);
    }

    void IUiInputSink.PointerCancel()
    {
        if (_inPage)
            _page.PointerCancel();
        _interaction.PointerCancel();
    }

    void IUiInputSink.Pan(int pixelsX, int pixelsY, int x, int y)
    {
        if (InContent(x, y))
            _page.Pan(pixelsX, pixelsY, x - Content.X, y - Content.Y);
    }

    void IUiInputSink.Key(UiKey key, UiModifiers modifiers, int text, bool down) => _page.Key(key, modifiers, text, down);

    /// <summary>The frame's document: Adwaita's colours and sizes, and a shadow that stays inside the <see cref="Margin"/>.</summary>
    private static string Markup(string title)
    {
        return $$"""
            <!DOCTYPE html>
            <html><head><style>
            html, body { margin: 0; padding: 0; overflow: hidden; }
            #window { position: absolute; background-color: #ffffff; border-radius: {{Radius}}px {{Radius}}px 0 0;
                box-shadow: 0 1px 2px rgba(0, 0, 0, 0.25), 0 2px 8px 1px rgba(0, 0, 0, 0.14); }
            html.flush #window { box-shadow: none; }
            #titlebar { display: flex; align-items: center; height: {{TitleHeight}}px; box-sizing: border-box; background-color: #ebebeb;
                border-bottom: 1px solid #d6d6d6; border-radius: {{Radius}}px {{Radius}}px 0 0; }
            html.flush #window, html.flush #titlebar { border-radius: 0; }
            html.fullscreen #titlebar { display: none; }
            html.backdrop #titlebar { background-color: #fafafa; }
            #lead { flex: none; width: 104px; }
            #title { flex: 1 1 0; min-width: 0; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; text-align: center;
                font-family: sans-serif; font-size: 14px; font-weight: bold; color: #2e2e2e; }
            html.backdrop #title { color: #929292; }
            #buttons { flex: none; display: flex; width: 104px; justify-content: flex-end; padding-right: 8px; box-sizing: border-box; }
            .button { display: flex; align-items: center; justify-content: center; width: 24px; height: 24px; margin-left: 8px;
                border-radius: 12px; background-color: rgba(0, 0, 0, 0.08); }
            .button:hover { background-color: rgba(0, 0, 0, 0.14); }
            .button:active { background-color: rgba(0, 0, 0, 0.24); }
            #minimize .icon { width: 8px; height: 2px; margin-top: 4px; background-color: #2e2e2e; }
            #maximize .icon { width: 8px; height: 8px; border: 1px solid #2e2e2e; }
            #close .glyph { font-family: sans-serif; font-size: 17px; line-height: 17px; color: #2e2e2e; }
            html.backdrop #minimize .icon { background-color: #929292; }
            html.backdrop #maximize .icon { background-color: transparent; border-color: #929292; }
            html.backdrop #close .glyph { color: #929292; }
            </style></head><body><div id="window"><div id="titlebar"><div id="lead"></div><div id="title">{{WebUtility.HtmlEncode(title)}}</div><div id="buttons"><div class="button" id="minimize"><div class="icon"></div></div><div class="button" id="maximize"><div class="icon"></div></div><div class="button" id="close"><div class="glyph">&#215;</div></div></div></div></div></body></html>
            """;
    }
}
