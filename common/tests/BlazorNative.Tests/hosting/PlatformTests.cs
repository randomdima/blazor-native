using BlazorNative.App;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Platform;
using BlazorNative.Platform.Wayland;
using BlazorNative.Platform.Win32;
using BlazorNative.Platform.X11;
using BlazorNative.Text;
using BlazorNative.Vulkan;
using PixelRect = BlazorNative.Paint.PixelRect;

namespace BlazorNative.Tests;

/// <summary>
/// The platform seam and the platforms' translations (Cross-Platform-Plan.md X0-X2), on stock .NET: input a platform
/// delivers reaches the page as the host loop takes it, and Wayland's and Windows' keys, text, buttons and cursors mean
/// what the engine expects.
/// </summary>
[Collection(TextPorts.Collection)]
public class PlatformTests
{
    private sealed class ScriptedPlatform(Action<IUiInputSink> script) : UiPlatform
    {
        public UiCursor Cursor { get; private set; } = (UiCursor)(-1);

        public override string Name => "scripted";

        public override UiSurface Surface => UiSurface.Screen;

        public override bool Wait(int milliseconds, IUiInputSink input)
        {
            script(input);
            return true;
        }

        public override void SetCursor(UiCursor cursor) => Cursor = cursor;

        public readonly List<string> TextInput = [];

        public override void SetTextInput(bool active, bool reshow = false) => TextInput.Add($"{(active ? "show" : "hide")}{(reshow ? " again" : "")}");

        public override string Open(string app, int width, int height) => null;
    }

    private static UiPage Page()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", """
            <!DOCTYPE html><html><head><style>
            body { margin: 0; }
            #button { width: 100px; height: 40px; cursor: pointer; }
            </style></head><body><div id="button"></div><input id="field" value="ab"></body></html>
            """, text, new GlyphCache(text));
        page.View.Update(400, 300);
        return page;
    }

    /// <summary>
    /// Each platform is named by a constant the trimmer resolves, so a NativeAOT build keeps it (Cross-Platform-Plan.md §9,
    /// 2026-12-01); a platform not beside the app is null, an unknown name is not one.
    /// </summary>
    [Theory]
    [InlineData("Wayland", typeof(WaylandPlatform))]
    [InlineData("X11", typeof(X11Platform))]
    [InlineData("Win32", typeof(Win32Platform))]
    [InlineData("OsNet", null)]
    [InlineData("Android", null)]
    public void APlatformIsFoundByItsName(string name, Type expected)
    {
        Assert.Equal(expected, UiHost.PlatformType(name, out bool known));
        Assert.True(known);
        Assert.Null(UiHost.PlatformType("Cocoa", out known));
        Assert.False(known);
    }

    [Fact]
    public void MovesCoalesceAndAClickReachesItsTarget()
    {
        UiPage page = Page();
        Element button = page.Document.GetElementById("button");
        int moves = 0, clicks = 0;
        page.Document.DocumentElement.AddEventListener(UiEventType.PointerMove, _ => moves++);
        button.AddEventListener(UiEventType.Click, _ => clicks++);
        using var platform = new ScriptedPlatform(input =>
        {
            input.Taken(42);
            input.PointerMove(200, 200);
            input.PointerMove(150, 100);
            input.PointerMove(10, 10);
            input.PointerButton(0, down: true, 10, 10);
            input.PointerButton(0, down: false, 10, 10);
        });
        var input = new UiInput(page, "test", platform);
        Assert.True(input.Process(0));
        Assert.Equal(1, moves);
        Assert.Equal(1, clicks);
        Assert.Equal(42, input.OldestInput);
        Assert.Equal(UiCursor.Pointer, platform.Cursor);
    }

    /// <summary>
    /// A click in a nested document is logged in that document's names (Tech-Debt W62, found by os.net's desktop): its
    /// element's atoms are its own table's, here past the end of the host page's, where naming it against the host's table
    /// threw IndexOutOfRangeException out of the input loop (and, within its range, logged the host's classes).
    /// </summary>
    [Fact]
    public void AClickInANestedDocumentIsLoggedInItsOwnNames()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bn-nested-click-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string classes = string.Join(' ', Enumerable.Range(0, 1500).Select(i => "c" + i));
        File.WriteAllText(Path.Combine(folder, "frame.html"), $"""
            <!DOCTYPE html><html><head><style>body {"{"} margin: 0; {"}"} button {"{"} width: 100px; height: 40px; {"}"}</style></head>
            <body><div class="{classes}"></div><button id="operator" class="key operator">+</button></body></html>
            """);
        File.WriteAllText(Path.Combine(folder, "host.html"), """
            <!DOCTYPE html><html><head><style>body { margin: 0; } iframe { border: 0; }</style></head>
            <body><iframe id="f" src="frame.html"></iframe><div class="clock"></div></body></html>
            """);
        var log = new StringWriter();
        TextWriter console = Console.Out;
        try
        {
            var text = (TextPort)TextPorts.Vendored;
            var page = new UiPage(Path.Combine(folder, "host.html"), text, new GlyphCache(text));
            page.View.Update(400, 300);
            page.View.Update(400, 300);
            Element frame = page.View.Frames.ViewOf(page.Document.GetElementById("f")!)!.Document.GetElementById("operator")!;
            Assert.True(frame.Id > 1024, "the nested element's id is not past the host's table (1024 atoms before it grows)");
            int clicks = 0;
            frame.AddEventListener(UiEventType.Click, _ => clicks++);
            using var platform = new ScriptedPlatform(input =>
            {
                input.PointerButton(0, down: true, 20, 20);
                input.PointerButton(0, down: false, 20, 20);
            });
            Console.SetOut(log);
            var input = new UiInput(page, "test", platform);
            Assert.True(input.Process(0));
            Assert.Equal(1, clicks);
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(folder, recursive: true);
        }
        Assert.Contains("test: click Left at 20,20 on button#operator.key.operator", log.ToString());
    }

    [Fact]
    public void KeysAndTextReachTheFocusedField()
    {
        UiPage page = Page();
        using var platform = new ScriptedPlatform(input =>
        {
            input.Key(UiKey.Tab, UiModifiers.None, 0, down: true);
            input.Key(UiKey.End, UiModifiers.None, 0, down: true);
            input.Key(UiKey.Other, UiModifiers.Shift, 'C', down: true);
            input.Key(UiKey.Other, UiModifiers.Shift, 0, down: false);
        });
        var input = new UiInput(page, "test", platform);
        input.Process(0);
        Assert.Equal("abC", page.Document.GetElementById("field").Control.Value);
    }

    [Fact]
    public void AFocusedTextFieldAsksForTheKeyboardAndATapOnItAsksAgain()
    {
        UiPage page = Page();
        Layout.LayoutRect box = page.View.Layout.BoxOf(page.Document.GetElementById("field"));
        (int fx, int fy) = ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        var taps = new Queue<(int X, int Y)>([(fx, fy), (fx, fy), (10, 10)]);
        using var platform = new ScriptedPlatform(input =>
        {
            (int x, int y) = taps.Dequeue();
            input.PointerButton(0, down: true, x, y);
            input.PointerButton(0, down: false, x, y);
        });
        var input = new UiInput(page, "test", platform);
        input.Process(0);                                       // the field takes the focus
        input.Process(0);                                       // tapped again: the keyboard may have been put away
        input.Process(0);                                       // the button: the field loses the focus
        Assert.Equal(["show again", "show again", "hide"], platform.TextInput);
    }

    /// <summary>
    /// Alt+Left and Alt+Right step through the history where there is a step that way, and their key-ups go with them;
    /// otherwise the page has them (Review-Plan Q7: they were taken in apps without a history, and the key-ups reached the page).
    /// </summary>
    [Fact]
    public void AltWithArrowsNavigatesTheHistoryWhereThereIsOne()
    {
        UiPage page = Page();
        var keys = new List<string>();
        page.Document.DocumentElement.AddEventListener(UiEventType.KeyDown, e => keys.Add($"down {e.Key}"));
        page.Document.DocumentElement.AddEventListener(UiEventType.KeyUp, e => keys.Add($"up {e.Key}"));
        using var platform = new ScriptedPlatform(input =>
        {
            foreach (UiKey key in (UiKey[])[UiKey.ArrowLeft, UiKey.ArrowRight])
            {
                input.Key(key, UiModifiers.Alt, 0, down: true);
                input.Key(key, UiModifiers.Alt, 0, down: false);
            }
        });
        var input = new UiInput(page, "test", platform) { History = new UiSession(page, "test") };
        input.Process(0);
        Assert.Null(input.TakeNavigation());
        Assert.Equal(["down ArrowLeft", "up ArrowLeft", "down ArrowRight", "up ArrowRight"], keys);

        keys.Clear();
        Assert.NotNull(input.History.Follow(Repository.ReferencePages("01-boxes.html")));
        input.Process(0);
        Assert.Equal((null, -1), input.TakeNavigation());                   // back; nothing ahead, so Alt+Right is the page's
        Assert.Equal(["down ArrowRight", "up ArrowRight"], keys);
    }

    [Fact]
    public void CssCursorsMapToPlatformCursors()
    {
        Assert.Equal(UiCursor.Pointer, UiCursors.FromCss(CssKeywords.Pointer));
        Assert.Equal(UiCursor.None, UiCursors.FromCss(CssKeywords.None));
        Assert.Equal(UiCursor.NwseResize, UiCursors.FromCss(CssKeywords.NwseResize));
        Assert.Equal(UiCursor.Default, UiCursors.FromCss(CssKeywords.Default));
    }

    /// <summary>A platform that shows cursor images, or only keywords (the seam's default) when <see cref="Images"/> is false.</summary>
    private sealed class CursorPlatform : UiPlatform
    {
        public (int X, int Y) Pointer;
        public bool Images = true;
        public UiCursor Cursor = (UiCursor)(-1);
        public CursorImage Image;
        public int Calls, Wakes;

        public override string Name => "cursors";

        public override UiSurface Surface => UiSurface.Screen;

        public override bool Wait(int milliseconds, IUiInputSink input)
        {
            input.PointerMove(Pointer.X, Pointer.Y);
            return true;
        }

        public override void SetCursor(UiCursor cursor) => (Cursor, Image, Calls) = (cursor, null, Calls + 1);

        public override void SetCursor(CursorImage image, UiCursor fallback)
        {
            if (!Images)
                base.SetCursor(image, fallback);
            else
                (Cursor, Image, Calls) = (fallback, image, Calls + 1);
        }

        protected override void WakeWait() => Wakes++;

        public override string Open(string app, int width, int height) => null;
    }

    private static CursorImage Shape(uint colour, float scale = 1, int size = 4) => new CursorImage(size, size, 0, 0, Enumerable.Repeat(colour, size * size).ToArray(), scale);

    /// <summary>
    /// Mirror-Plan.md N9 (Embedding-Requirements ER39, os.net's Desktop-Plan DN10): an element whose <c>cursor</c> names a
    /// host's cursor image (<c>url(bn-cursor:NAME)</c>) shows the image the host set, from another thread, waking the page;
    /// a new image shows at once, an unchanged one is not set again; the first image set wins, a hot spot written after the
    /// URL is in the image's CSS px; <see cref="CursorImage.Hidden"/> hides the pointer; a removed or unset name, or a URL
    /// outside the scheme, falls to the keyword, <c>auto</c> resolved as for any cursor.
    /// </summary>
    [Fact]
    public void AHostsCursorImageShowsWhereTheCursorNamesIt()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("cursor.html", """
            <!DOCTYPE html><html><head><style>
            body { margin: 0; } div { width: 100px; height: 20px; }
            #app { cursor: url(bn-cursor:app), auto; }
            #spot { cursor: url(bn-cursor:missing) 3 3, url(file.png), url("bn-cursor:app") 1 2, pointer; }
            </style></head><body><div id="app"><span></span></div><div id="spot"></div><div id="plain"></div></body></html>
            """, text, new GlyphCache(text));
        page.View.Update(400, 300);
        using var platform = new CursorPlatform { Pointer = (5, 5) };
        var input = new UiInput(page, "test", platform);
        input.Process(0);
        Assert.Equal((UiCursor.Default, null), (platform.Cursor, platform.Image));          // nothing set yet: the keyword

        CursorImage arrow = Shape(0xFF000000);
        int wakes = platform.Wakes;
        var setter = new Thread(() => page.CursorImages.Set("app", arrow));
        setter.Start();
        setter.Join();
        Assert.True(platform.Wakes > wakes, "setting a cursor image wakes the page");
        input.Process(0);
        Assert.Equal((UiCursor.Default, arrow), (platform.Cursor, platform.Image));
        int calls = platform.Calls;
        input.Process(0);
        Assert.Equal(calls, platform.Calls);                                                 // unchanged: not set again

        CursorImage sharp = Shape(0xFFFFFFFF, scale: 2, size: 8);
        page.CursorImages.Set("app", sharp);
        input.Process(0);
        Assert.Same(sharp, platform.Image);

        platform.Pointer = (5, 25);
        input.Process(0);
        Assert.Equal(UiCursor.Pointer, platform.Cursor);
        Assert.Equal((8, 8, 2, 4, 2f), (platform.Image!.Width, platform.Image.Height, platform.Image.HotX, platform.Image.HotY, platform.Image.Scale));

        page.CursorImages.Set("app", CursorImage.Hidden);
        input.Process(0);
        Assert.Equal((UiCursor.None, null), (platform.Cursor, platform.Image));

        Assert.True(page.CursorImages.Remove("app"));
        Assert.False(page.CursorImages.Remove("app"));
        input.Process(0);
        Assert.Equal((UiCursor.Pointer, null), (platform.Cursor, platform.Image));

        page.CursorImages.Set("app", arrow);
        platform.Pointer = (5, 45);
        input.Process(0);
        Assert.Equal((UiCursor.Default, null), (platform.Cursor, platform.Image));          // an element naming none
        platform.Pointer = (5, 5);
        input.Process(0);
        Assert.Same(arrow, platform.Image);

        platform.Images = false;                                                            // a platform of keywords only
        page.CursorImages.Set("app", sharp);
        input.Process(0);
        Assert.Equal((UiCursor.Default, null), (platform.Cursor, platform.Image));
    }

    [Fact]
    public void ACursorImageIsCheckedAndItsHotSpotScaled()
    {
        Assert.Equal("bn-cursor:surface-1", CursorImages.Url("surface-1"));
        Assert.Throws<ArgumentException>(() => CursorImages.Url("a b"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CursorImage(CursorImage.MaxSize + 1, 1, 0, 0, new uint[CursorImage.MaxSize + 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CursorImage(2, 2, 2, 0, new uint[4]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CursorImage(2, 2, 0, 0, new uint[4], scale: 0));
        Assert.Throws<ArgumentException>(() => new CursorImage(2, 2, 0, 0, new uint[3]));
        CursorImage shape = Shape(0xFF000000, scale: 1.5f, size: 6);
        Assert.Same(shape, shape.WithHotSpot(0, 0));
        CursorImage moved = shape.WithHotSpot(2, 10);
        Assert.Equal((3, 5), (moved.HotX, moved.HotY));                                     // 2 × 1.5, and 15 clamped into the image
        Assert.True(moved.Pixels.SequenceEqual(shape.Pixels));
        Assert.Same(CursorImage.Hidden, CursorImage.Hidden.WithHotSpot(1, 1));
    }

    private static (UiPage Page, UiInput Input, UiWindowFrame Frame) Framed(FramelessPlatform platform)
    {
        UiPage page = Page();
        var input = new UiInput(page, "test", platform);
        var frame = input.Frame = new UiWindowFrame(platform, input, page.Text, (GlyphCache)page.Glyphs, translucent: true);
        frame.Layout(pageOpaque: true);
        frame.Update();
        return (page, input, frame);
    }

    [Fact]
    public void AFloatingWindowsFrameHasAShadowAndAMaximisedOneNone()
    {
        using var platform = new FramelessPlatform();
        (_, _, UiWindowFrame frame) = Framed(platform);
        int m = UiWindowFrame.Margin, title = UiWindowFrame.TitleHeight;
        Assert.Equal((400 + 2 * m, 300 + 2 * m), frame.Surface);
        Assert.Equal((m, m + title, 400, 300 - title), frame.Content);
        Assert.Equal((m, m, 400, 300), platform.Geometry);
        Assert.Equal(UiWindowFrame.OuterGrip, platform.Grab);
        platform.WindowState = UiWindowState.Maximized | UiWindowState.Active;
        frame.Layout(pageOpaque: true);
        Assert.Equal((400, 300), frame.Surface);
        Assert.Equal((0, title, 400, 300 - title), frame.Content);
        Assert.Equal(UiEdges.None, frame.EdgesAt(0, 0));
    }

    [Fact]
    public void ANewTitleRedrawsTheFrame()
    {
        using var platform = new FramelessPlatform();
        (_, _, UiWindowFrame frame) = Framed(platform);
        Assert.False(frame.Update());
        platform.SetTitle("Renamed");
        Assert.True(frame.Update());
        Assert.False(frame.Update());
    }

    [Fact]
    public void ThePageGetsItsInputInItsOwnCoordinates()
    {
        using var platform = new FramelessPlatform();
        (UiPage page, UiInput input, UiWindowFrame frame) = Framed(platform);
        int clicks = 0;
        page.Document.GetElementById("button").AddEventListener(UiEventType.Click, e => clicks += e.X == 10 && e.Y == 10 ? 1 : 100);
        (int x, int y) = (frame.Content.X + 10, frame.Content.Y + 10);
        platform.Script = sink =>
        {
            sink.PointerMove(x, y);
            sink.PointerButton(0, down: true, x, y);
            sink.PointerButton(0, down: false, x, y);
        };
        input.Process(0);
        Assert.Equal(1, clicks);
        Assert.Null(frame.Cursor);
        Assert.Equal(UiCursor.Pointer, platform.Cursor);
    }

    [Fact]
    public void TheTitleBarMovesAndMaximisesAndTheShadowResizes()
    {
        using var platform = new FramelessPlatform();
        (_, UiInput input, UiWindowFrame frame) = Framed(platform);
        int m = UiWindowFrame.Margin;
        void Press(int x, int y, int button = 0)
        {
            platform.Script = sink =>
            {
                sink.PointerMove(x, y);
                sink.PointerButton(button, down: true, x, y);
            };
            input.Process(0);
        }
        Press(m + 100, m + 20);
        Assert.Equal(1, platform.Moves);
        Press(m + 100, m + 20);
        Assert.True(platform.Maximised);
        Press(m + 100, m + 20, button: 2);
        Assert.Equal((m + 100, m + 20), platform.Menu);
        Press(m - UiWindowFrame.OuterGrip, 150);
        Assert.Equal(UiEdges.Left, platform.Resized);
        Assert.Equal(UiCursor.EwResize, frame.Cursor);
        Press(m + 400 + 1, m + 300 - 1);
        Assert.Equal(UiEdges.Right | UiEdges.Bottom, platform.Resized);
        Press(m + 10, m - 2);
        Assert.Equal(UiEdges.Top | UiEdges.Left, platform.Resized);
        Assert.Equal(UiEdges.None, frame.EdgesAt(m + UiWindowFrame.InnerGrip, 150));
    }

    [Fact]
    public void TheFramesButtonsCloseMinimiseAndMaximise()
    {
        using var platform = new FramelessPlatform();
        (_, UiInput input, _) = Framed(platform);
        int m = UiWindowFrame.Margin, y = m + UiWindowFrame.TitleHeight / 2;
        void Click(int x)
        {
            platform.Script = sink =>
            {
                sink.PointerMove(x, y);
                sink.PointerButton(0, down: true, x, y);
                sink.PointerButton(0, down: false, x, y);
            };
            input.Process(0);
        }
        // From the right: 8 px of padding, then 24 px buttons 8 px apart.
        Click(m + 400 - 8 - 12);
        Assert.True(platform.Stopping.IsCancellationRequested);
        Click(m + 400 - 8 - 24 - 8 - 12);
        Assert.True(platform.Maximised);
        Click(m + 400 - 8 - 2 * 32 - 12);
        Assert.Equal(1, platform.Minimised);
        Assert.Equal(0, platform.Moves);
    }

    [Fact]
    public void TheFrameIsDrawnUnderThePageWithATransparentShadow()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        using var platform = new FramelessPlatform();
        var text = (TextPort)TextPorts.Vendored;
        var glyphs = new GlyphCache(text);
        var page = new UiPage("test.html", """
            <!DOCTYPE html><html><head><style>body { margin: 0; } #box { width: 10px; height: 10px; background-color: #ff0000; }</style></head>
            <body><div id="box"></div></body></html>
            """, text, glyphs);
        var frame = new UiWindowFrame(platform, new UiInput(page, "test", platform), text, glyphs, translucent: true);
        frame.Layout(pageOpaque: true);
        using var renderer = new UiRenderer(device, glyphs);
        Assert.True(frame.Render(renderer));
        page.Render(renderer, frame.Content.Width, frame.Content.Height);
        using var target = new UiOffscreen(device, frame.Surface.Width, frame.Surface.Height);
        uint[] pixels = target.Render(renderer).ToArray();
        uint At(int x, int y) => pixels[y * frame.Surface.Width + x];
        (int cx, int cy) = (frame.Content.X, frame.Content.Y);
        Assert.Equal(0u, At(0, 0));                                             // beyond the shadow: nothing
        uint shadow = At(UiWindowFrame.Margin - 2, cy + 50);
        Assert.InRange(shadow >> 24, 1u, 0x40u);                                // faint, and premultiplied: no channel above alpha
        Assert.True(((shadow >> 16) & 0xFF) <= shadow >> 24);
        Assert.Equal(0xFFu, At(cx + 100, UiWindowFrame.Margin + 10) >> 24);     // the title bar is opaque
        Assert.Equal(0xFFFF0000u, At(cx, cy));                                  // the page starts at the content's origin
        Assert.Equal(0xFFFF0000u, At(cx + 9, cy + 9));
        Assert.Equal(0xFFFFFFFFu, At(cx + 10, cy + 10));
    }

    [Fact]
    public void TheOpaqueRegionIsTheWindowBelowItsCornersOrTheWholeSurfaceAndNoneForATranslucentPage()
    {
        int m = UiWindowFrame.Margin;
        // Floating, with a shadow: inside the margin, below the rounded top corners; the bottom corners are square (W14).
        Assert.Equal(new PixelRect(m, m + 12, 400, 300 - 12), UiWindowFrame.OpaqueRegion((400 + 2 * m, 300 + 2 * m), m, pageOpaque: true));
        // No margin (maximised, tiled, fullscreen, or a surface that cannot blend): all of it.
        Assert.Equal(new PixelRect(0, 0, 400, 300), UiWindowFrame.OpaqueRegion((400, 300), 0, pageOpaque: true));
        Assert.Null(UiWindowFrame.OpaqueRegion((400 + 2 * m, 300 + 2 * m), m, pageOpaque: false));
        Assert.Null(UiWindowFrame.OpaqueRegion((400, 300), 0, pageOpaque: false));
        Assert.Null(UiWindowFrame.OpaqueRegion((0, 0), 0, pageOpaque: true));
    }

    [Fact]
    public void TheFrameSendsTheOpaqueRegionWithItsLayout()
    {
        using var platform = new FramelessPlatform();
        (_, _, UiWindowFrame frame) = Framed(platform);
        int m = UiWindowFrame.Margin;
        Assert.Equal(new PixelRect(m, m + 12, 400, 300 - 12), platform.Opaque);
        foreach (UiWindowState state in new[] { UiWindowState.Maximized, UiWindowState.Tiled, UiWindowState.Fullscreen })
        {
            platform.WindowState = state;
            frame.Layout(pageOpaque: true);
            Assert.Equal(new PixelRect(0, 0, 400, 300), platform.Opaque);
        }
        frame.Layout(pageOpaque: false);
        Assert.Null(platform.Opaque);
        platform.WindowState = UiWindowState.None;
        frame.Layout(pageOpaque: true);
        Assert.Equal(new PixelRect(m, m + 12, 400, 300 - 12), platform.Opaque);
    }

    [Theory]
    [InlineData("", true)]                                                          // no background: the canvas is filled white
    [InlineData("body { background: #eef1f6; }", true)]                             // the body's, propagated to the canvas
    [InlineData("html { background: rgb(0 0 255); }", true)]
    [InlineData("html { background: rgba(0, 0, 255, 0.5); }", false)]
    [InlineData("body { background: rgba(0, 0, 255, 0.99); }", false)]
    public void APageIsOpaqueUnlessItsCanvasBackgroundHasAlpha(string css, bool opaque)
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", $"<!DOCTYPE html><html><head><style>{css}</style></head><body></body></html>", text, new GlyphCache(text));
        Assert.False(page.CanvasOpaque);                                            // not styled yet
        page.View.Update(400, 300);
        Assert.Equal(opaque, page.CanvasOpaque);
    }

    /// <summary>
    /// What a floating frame claims opaque is drawn opaque, and the corner and shadow it leaves out are not. With
    /// BLAZOR_NATIVE_RENDER_DUMP=1 it is drawn to .tmp/ui-render/frame.opaque.png over grey, to look at the shadow and corners.
    /// </summary>
    [Fact]
    public void EveryPixelOfAFloatingFramesOpaqueRegionIsDrawnOpaque()
    {
        if (RenderDevice.Get() is not { } device)
            return;
        using var platform = new FramelessPlatform();
        var text = (TextPort)TextPorts.Vendored;
        var glyphs = new GlyphCache(text);
        var page = new UiPage("test.html", "<!DOCTYPE html><html><head><style>body { margin: 0; }</style></head><body>Jane Doe</body></html>", text, glyphs);
        var frame = new UiWindowFrame(platform, new UiInput(page, "test", platform), text, glyphs, translucent: true);
        frame.Layout(pageOpaque: true);
        using var renderer = new UiRenderer(device, glyphs);
        frame.Render(renderer);
        page.Render(renderer, frame.Content.Width, frame.Content.Height);
        (int width, int height) = frame.Surface;
        using var target = new UiOffscreen(device, width, height);
        uint[] pixels = target.Render(renderer).ToArray();
        if (RenderDump.Requested)
            RenderDump.Write("frame.opaque.png", width, height, pixels.Select(OverGrey).ToArray());
        PixelRect rect = platform.Opaque.Value;
        for (int y = rect.Y; y < rect.Bottom; y++)
        {
            for (int x = rect.X; x < rect.Right; x++)
                Assert.True(pixels[y * width + x] >> 24 == 0xFF, $"({x}, {y}) is {pixels[y * width + x]:X8}");
        }
        int m = UiWindowFrame.Margin;
        Assert.True(pixels[m * width + m] >> 24 < 0xFF);                            // outside the rounded top-left corner
        Assert.True(pixels[(m + 300 + 2) * width + m + 200] >> 24 < 0xFF);           // the shadow below the window
    }

    /// <summary>A premultiplied pixel as a light grey desktop behind it would show it (a PNG of ours has no alpha).</summary>
    private static uint OverGrey(uint argb)
    {
        uint behind = 0xC0 * (255 - (argb >> 24)) / 255, rgb = 0;
        for (int shift = 0; shift < 24; shift += 8)
            rgb |= Math.Min(255, ((argb >> shift) & 0xFF) + behind) << shift;
        return 0xFF000000 | rgb;
    }

    // A German keyboard's row for Q as an XKB server shows it to core clients: q Q, the second layout's й Й, AltGr's @ Ω.
    private static readonly uint[] s_q = [0x71, 0x51, 0x6ca, 0x6ea, 0x40, 0x7d9];

    [Theory]
    [InlineData(0u, 0x71u)]
    [InlineData(X11Keys.Shift, 0x51u)]
    [InlineData(X11Keys.Lock, 0x51u)]
    [InlineData(X11Keys.Shift | X11Keys.Lock, 0x71u)]
    [InlineData(X11Keys.Mod5, 0x40u)]
    [InlineData(0x2000u, 0x6cau)]
    [InlineData(0x2000u | X11Keys.Shift, 0x6eau)]
    public void X11KeysReadTheCoreMappingsGroupsAndLevels(uint state, uint keysym) => Assert.Equal(keysym, X11Keys.KeysymFor(s_q, state));

    [Fact]
    public void X11CapsLockShiftsLettersOnlyAndNumLockTheKeypad()
    {
        Assert.Equal(0x31u, X11Keys.KeysymFor([0x31, 0x21], X11Keys.Lock));
        Assert.Equal(0x1000414u, X11Keys.KeysymFor([0x1000434], X11Keys.Shift));     // a lone д: Д with Shift
        Assert.Equal(0xc9u, X11Keys.KeysymFor([0xe9], X11Keys.Lock));                 // é
        uint[] keypad = [0xff95, 0xffb7];                                             // KP_Home, KP_7
        Assert.Equal(0xff95u, X11Keys.KeysymFor(keypad, 0));
        Assert.Equal(0xffb7u, X11Keys.KeysymFor(keypad, X11Keys.Mod2));
        Assert.Equal(0xff95u, X11Keys.KeysymFor(keypad, X11Keys.Mod2 | X11Keys.Shift));
    }

    [Fact]
    public void X11ButtonsModifiersAndCursors()
    {
        Assert.Equal(0, X11Keys.ButtonOf(1));
        Assert.Equal(2, X11Keys.ButtonOf(3));
        Assert.Equal(3, X11Keys.ButtonOf(8));
        Assert.Equal(-1, X11Keys.ButtonOf(X11Keys.WheelDown));
        Assert.Equal(UiModifiers.Control | UiModifiers.Alt, X11Keys.ModifiersOf(X11Keys.Control | X11Keys.Mod1 | X11Keys.Mod2));
        Assert.Equal(-1, X11Keys.GlyphOf(UiCursor.None));
        Assert.Equal(68, X11Keys.GlyphOf(UiCursor.Default));
        Assert.Equal(152, X11Keys.GlyphOf(UiCursor.Text));
    }

    [Fact]
    public void NoPlatformWithoutADisplay()
    {
        if (OperatingSystem.IsWindows() || new[] { "WAYLAND_DISPLAY", "DISPLAY", "BLAZOR_NATIVE_PLATFORM" }.Any(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 }))
            return;
        Assert.Null(UiHost.OpenPlatform("test", 100, 100, out UiRequirement failure));
        Assert.StartsWith("no display", failure.Found);
        Assert.Equal(UiRequirementState.Missing, failure.State);
    }

    [Theory]
    [InlineData(0xff09u, UiKey.Tab)]
    [InlineData(0xfe20u, UiKey.Tab)]
    [InlineData(0xff0du, UiKey.Enter)]
    [InlineData(0xff8du, UiKey.Enter)]
    [InlineData(0x20u, UiKey.Space)]
    [InlineData(0xff08u, UiKey.Backspace)]
    [InlineData(0xffffu, UiKey.Delete)]
    [InlineData(0xff51u, UiKey.ArrowLeft)]
    [InlineData(0xff54u, UiKey.ArrowDown)]
    [InlineData(0xff55u, UiKey.PageUp)]
    [InlineData(0xff9bu, UiKey.PageDown)]
    [InlineData(0x61u, UiKey.Other)]
    public void WaylandKeysymsMapToKeys(uint keysym, UiKey key) => Assert.Equal(key, Keysyms.KeyOf(keysym));

    [Fact]
    public void WaylandTextLeavesOutControlCharacters()
    {
        Assert.Equal('a', Keysyms.TextOf('a'));
        Assert.Equal('@', Keysyms.TextOf('@'));
        Assert.Equal(0x1F600, Keysyms.TextOf(0x1F600));
        Assert.Equal(0, Keysyms.TextOf(0x0D));
        Assert.Equal(0, Keysyms.TextOf(0x7F));
        Assert.Equal(0, Keysyms.TextOf(0));
    }

    [Fact]
    public void WaylandButtonsAndShapes()
    {
        Assert.Equal(0, WaylandKeys.ButtonOf(0x110));
        Assert.Equal(2, WaylandKeys.ButtonOf(0x111));
        Assert.Equal(1, WaylandKeys.ButtonOf(0x112));
        Assert.Equal(3, WaylandKeys.ButtonOf(0x113));
        Assert.Equal(-1, WaylandKeys.ButtonOf(0x120));
        Assert.Equal(4u, WaylandKeys.ShapeOf(UiCursor.Pointer));
        Assert.Equal(9u, WaylandKeys.ShapeOf(UiCursor.Text));
        Assert.Equal(1u, WaylandKeys.ShapeOf(UiCursor.Default));
        Assert.Equal(0u, WaylandKeys.ShapeOf(UiCursor.None));
    }

    [Fact]
    public void Win32JoinsSurrogatePairs()
    {
        char high = '\0';
        Assert.Equal(0, Win32Keys.Character('\uD83D', ref high));
        Assert.Equal(0x1F600, Win32Keys.Character('\uDE00', ref high));
        Assert.Equal('\0', high);
        Assert.Equal(0, Win32Keys.Character('\uDE00', ref high));       // a lone low surrogate
        Assert.Equal('x', Win32Keys.Character('x', ref high));
    }

    /// <summary>Keys as a sink records them: "down Other Shift 0".</summary>
    private sealed class KeyRecorder : IUiInputSink
    {
        public readonly List<string> Keys = [];

        public void Key(UiKey key, UiModifiers modifiers, int text, bool down) => Keys.Add($"{(down ? "down" : "up")} {key} {modifiers} {(text == 0 ? "0" : char.ConvertFromUtf32(text))}");

        public void Taken(long timestamp)
        {
        }

        public void PointerMove(int x, int y)
        {
        }

        public void PointerButton(int button, bool down, int x, int y, bool click = true)
        {
        }

        public void PointerTouch(bool touch)
        {
        }

        public bool TouchPans(int x, int y, bool horizontally) => false;

        public void PointerLeave()
        {
        }

        public void PointerCancel()
        {
        }

        public void Wheel(int notchesX, int notchesY, int x, int y)
        {
        }

        public void Pan(int pixelsX, int pixelsY, int x, int y)
        {
        }
    }

    /// <summary>
    /// Windows' keys follow the seam's rule (<see cref="IUiInputSink.Key"/>): a key no character follows (Shift, F1) is
    /// delivered down and up, as Wayland and X11 deliver it; a typing key comes with its character (Alt+A with its
    /// <c>WM_SYSCHAR</c>), a control character's key (Ctrl+[) with none. Only the up of Shift, F1 and Alt+A reached the
    /// page, their downs waiting for a <c>WM_CHAR</c> that never came. Never run on Windows (Tech-Debt W1).
    /// </summary>
    [Fact]
    public void Win32DeliversKeysThatTypeNothingDownAndUp()
    {
        var sink = new KeyRecorder();
        var keys = new Win32KeyInput();
        keys.KeyDown(0x10, UiModifiers.Shift, characterFollows: false, sink, 0);         // VK_SHIFT
        keys.KeyDown(0x41, UiModifiers.Shift, characterFollows: true, sink, 0);          // 'A', its WM_CHAR next
        keys.Character('A', UiModifiers.Shift, sink, 0);
        Win32KeyInput.KeyUp(0x41, UiModifiers.Shift, sink, 0);
        Win32KeyInput.KeyUp(0x10, UiModifiers.None, sink, 0);
        keys.KeyDown(0x70, UiModifiers.None, characterFollows: false, sink, 0);          // F1
        Win32KeyInput.KeyUp(0x70, UiModifiers.None, sink, 0);
        keys.KeyDown(0xDB, UiModifiers.Control, characterFollows: true, sink, 0);        // Ctrl+[: WM_CHAR 0x1B
        keys.Character('\x1B', UiModifiers.Control, sink, 0);
        keys.KeyDown(0x43, UiModifiers.Control, characterFollows: true, sink, 0);        // Ctrl+C: its letter at once, its WM_CHAR skipped
        keys.Character('\x03', UiModifiers.Control, sink, 0);
        keys.KeyDown(0x0D, UiModifiers.None, characterFollows: true, sink, 0);           // Enter: named, its WM_CHAR '\r' skipped
        keys.Character('\r', UiModifiers.None, sink, 0);
        keys.KeyDown(0x41, UiModifiers.Alt, characterFollows: true, sink, 0);            // Alt+A: with its WM_SYSCHAR
        keys.Character('a', UiModifiers.Alt, sink, 0);
        Assert.Equal([
            "down Other Shift 0", "down Other Shift A", "up Other Shift 0", "up Other None 0",
            "down Other None 0", "up Other None 0",
            "down Other Control 0",
            "down Other Control c",
            "down Enter None 0",
            "down Other Alt a",
        ], sink.Keys);
    }

    /// <summary>
    /// Wayland's repeat (<c>wl_keyboard.repeat_info</c>): a rate of 0 while a key repeats stops it, where the next repeat
    /// divided by it; a rate above 1000 repeats every millisecond, not every 0 ms.
    /// </summary>
    [Fact]
    public void WaylandRepeatStopsAtRateZeroAndNeverSpins()
    {
        var repeat = new KeyRepeat();
        repeat.Configure(25, 600);
        repeat.Pressed(38, repeats: true, now: 1000);
        Assert.Equal(250, repeat.Wait(250, now: 1000));
        Assert.Equal(100, repeat.Wait(250, now: 1500));
        Assert.False(repeat.Due(1599));
        Assert.True(repeat.Due(1600));
        Assert.False(repeat.Due(1639));
        Assert.True(repeat.Due(1640));                                      // 25 a second: 40 ms apart
        repeat.Configure(0, 600);
        Assert.False(repeat.Due(2000));
        Assert.Equal(0u, repeat.Key);
        repeat.Pressed(38, repeats: true, now: 2000);
        Assert.Equal(0u, repeat.Key);                                       // off: nothing repeats

        repeat.Configure(2000, 0);
        repeat.Pressed(38, repeats: true, now: 3000);
        Assert.True(repeat.Due(3000));
        Assert.False(repeat.Due(3000));
        Assert.True(repeat.Due(3001));
        Assert.Equal(1, KeyRepeat.IntervalMilliseconds(2000));
        Assert.Equal(-1, KeyRepeat.IntervalMilliseconds(-5));
        repeat.Released(38);
        Assert.Equal(0u, repeat.Key);
    }

    [Fact]
    public void Win32ControlShortcutsTypeTheirLetter()
    {
        Assert.Equal('c', Win32Keys.ControlText('C', shift: false));
        Assert.Equal('C', Win32Keys.ControlText('C', shift: true));
        Assert.Equal('1', Win32Keys.ControlText('1', shift: false));
        Assert.Equal(0, Win32Keys.ControlText(0x70, shift: false));     // F1
    }

    [Fact]
    public void Win32AltGrTypesWithoutShortcutModifiers()
    {
        Assert.Equal(UiModifiers.None, Win32Keys.TextModifiers(UiModifiers.Control | UiModifiers.Alt));
        Assert.Equal(UiModifiers.Shift, Win32Keys.TextModifiers(UiModifiers.Control | UiModifiers.Alt | UiModifiers.Shift));
        Assert.Equal(UiModifiers.Control, Win32Keys.TextModifiers(UiModifiers.Control));
    }

    [Theory]
    [InlineData(0x09u, UiKey.Tab, true)]
    [InlineData(0x0Du, UiKey.Enter, true)]
    [InlineData(0x20u, UiKey.Space, false)]
    [InlineData(0x2Eu, UiKey.Delete, true)]
    [InlineData(0x41u, UiKey.Other, false)]
    public void Win32VirtualKeysMapToKeys(uint vk, UiKey key, bool named)
    {
        Assert.Equal(key, Win32Keys.KeyOf(vk));
        Assert.Equal(named, Win32Keys.IsNamed(key));
    }

    [Fact]
    public void Win32Buttons()
    {
        Assert.Equal(0, Win32Keys.ButtonOf(0x0201, 0));
        Assert.Equal(2, Win32Keys.ButtonOf(0x0205, 0));
        Assert.Equal(3, Win32Keys.ButtonOf(0x020B, (nuint)(1 << 16)));
        Assert.Equal(4, Win32Keys.ButtonOf(0x020C, (nuint)(2 << 16)));
    }
}
