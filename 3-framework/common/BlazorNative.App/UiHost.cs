using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using BlazorNative.Platform;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.App;

/// <summary>
/// An app's UI, full screen (Components-Plan.md §4.1, U4.1): the loop that takes input, applies it to the page, brings the
/// page up to date, and presents a frame only when something changed, or every frame while something moves, until the
/// time is up or the app is asked to stop. Links load other documents through a <see cref="UiSession"/>.
/// </summary>
public static class UiHost
{
    /// <summary>The AppContext data a host whose app's files are not beside it (an Android APK's) sets to their directory.</summary>
    public const string AppDirectoryData = "BlazorNative.AppDirectory";

    /// <summary>The directory the app's files are in: its fonts, its documents' base.</summary>
    public static string AppDirectory => AppContext.GetData(AppDirectoryData) as string ?? AppContext.BaseDirectory;

    /// <summary>The fonts directory beside the app.</summary>
    public static string DefaultFonts => Path.Combine(AppDirectory, "fonts");

    /// <summary>The text port and glyph cache every page of a process shares, the system's fonts (fontconfig's directories) its last fallback.</summary>
    public static (TextPort Text, GlyphCache Glyphs) LoadText(string fonts = null)
    {
        var text = TextPort.Load(fonts ?? DefaultFonts);
        text.SystemFallback = SystemFonts.FromFontConfig();
        return (text, new GlyphCache(text));
    }

    /// <summary>
    /// An app's page from its <paramref name="markup"/>, as the file <c><paramref name="app"/>.html</c> in
    /// <see cref="AppDirectory"/> (its stylesheets and images resolve beside it): <see cref="LoadPage(string, string, string, string, bool)"/>.
    /// </summary>
    public static UiPage LoadAppPage(string app, string markup) => LoadPage(app, Path.Combine(AppDirectory, app + ".html"), markup);

    /// <summary>
    /// The start of an app: the startup check begun (<paramref name="display"/>: with the window's requirements), the fonts
    /// loaded (<paramref name="fonts"/>, else <see cref="DefaultFonts"/>), the page at <paramref name="path"/> loaded, or made
    /// from <paramref name="markup"/> as if it were that file, and its diagnostics printed as <paramref name="app"/>.
    /// </summary>
    public static UiPage LoadPage(string app, string path, string markup = null, string fonts = null, bool display = true)
    {
        UiStartup.Mark("runtime");
        if (UiViewSeat.Current == null)
            UiSystemCheck.Begin(display);
        (TextPort text, GlyphCache glyphs) = LoadText(fonts);
        UiStartup.Mark("fonts");
        UiPage page = markup != null ? new UiPage(path, markup, text, glyphs) : new UiPage(path, text, glyphs);
        UiStartup.Mark("page");
        foreach (Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{app}: {diagnostic}");
        return page;
    }

    /// <summary>
    /// The platform this process runs on (Cross-Platform-Plan.md §4), with its window open: os.net where its kernel says so
    /// (<see cref="UiPlatform.OnOsNet"/>; its framework is otherwise linux-x64's), else Windows, else Android, else a Wayland
    /// session, else an X server (<see cref="DesktopPlatform"/>). Null with the reason when there is none (no display), and
    /// the platform's fix for it (<see cref="UiSystemCheck.Report"/> prints it as the startup check's).
    /// </summary>
    /// <remarks>
    /// Every platform is found by name (<see cref="PlatformName"/>, <see cref="PlatformType"/>), so an app carries only the
    /// platforms it is deployed with; os.net's ships with os.net, not here. An open platform's clipboard becomes the
    /// process's (<see cref="UiPlatform.UseClipboard"/>).
    /// </remarks>
    public static UiPlatform OpenPlatform(string app, int width, int height, out UiRequirement failure)
    {
        failure = null;
        UiPlatform platform = CreatePlatform(out string reason);
        if (platform == null)
        {
            failure = UiSystemCheck.WindowFailure(reason, null);
            return null;
        }
        string fix = null;
        try
        {
            reason = platform.Open(app, width, height);
            if (reason != null)
                fix = platform.OpenFix(reason);
        }
        catch (DllNotFoundException e)
        {
            reason = "no display: " + e.Message;
        }
        if (reason == null)
        {
            platform.UseClipboard();
            return platform;
        }
        platform.Dispose();
        failure = UiSystemCheck.WindowFailure(reason, fix);
        return null;
    }

    /// <summary>
    /// The switch a host packed for one platform turns off (an APK, <c>RuntimeHostConfigurationOption Trim="true"</c>), with
    /// <see cref="PlatformFactory"/> set: trimming then drops the search by name.
    /// </summary>
    public const string FindsPlatformSwitch = "BlazorNative.App.FindsPlatform";

    [FeatureSwitchDefinition(FindsPlatformSwitch)]
    private static bool FindsPlatform => !AppContext.TryGetSwitch(FindsPlatformSwitch, out bool on) || on;

    /// <summary>Makes the platform, for a host packed for one platform; null: it is found by name.</summary>
    public static Func<UiPlatform> PlatformFactory { get; set; }

    /// <summary>The platform this process runs on, not yet open; null with the reason when there is none.</summary>
    internal static UiPlatform CreatePlatform(out string reason)
    {
        reason = null;
        if (PlatformFactory != null)
            return PlatformFactory();
        if (!FindsPlatform)
        {
            reason = "no display: the host makes its platform, and set none";
            return null;
        }
        string name = PlatformName;
        if (name == null)
        {
            reason = "no display: neither os.net, Windows, a Wayland session (WAYLAND_DISPLAY) nor an X server (DISPLAY)";
            return null;
        }
        Type type = PlatformType(name, out bool known);
        if (type == null)
        {
            reason = known ? $"no display: the {name} platform (BlazorNative.Platform.{name}) is not beside the app"
                : $"no display: there is no platform named {name} (BlazorNative:Platform, {PlatformVariable})";
            return null;
        }
        return (UiPlatform)Activator.CreateInstance(type);
    }

    /// <summary>
    /// The platform named <paramref name="name"/>, <c>BlazorNative.Platform.{name}.{name}Platform</c>, when its assembly is
    /// beside the app; null when it is not, or no platform has that name (<paramref name="known"/> false).
    /// </summary>
    /// <remarks>
    /// Each name is a constant, so trimming and NativeAOT keep every platform the app's build references, with its
    /// constructor, and the choice stays at run time (Cross-Platform-Plan.md §9, 2026-12-01). A platform not in the build
    /// (os.net's, Android's on the desktop) is null there.
    /// </remarks>
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    internal static Type PlatformType(string name, out bool known)
    {
        known = true;
        switch (name)
        {
            case "Wayland": return Type.GetType("BlazorNative.Platform.Wayland.WaylandPlatform, BlazorNative.Platform.Wayland", throwOnError: false);
            case "X11": return Type.GetType("BlazorNative.Platform.X11.X11Platform, BlazorNative.Platform.X11", throwOnError: false);
            case "Win32": return Type.GetType("BlazorNative.Platform.Win32.Win32Platform, BlazorNative.Platform.Win32", throwOnError: false);
            case "Android": return Type.GetType("BlazorNative.Platform.Android.AndroidPlatform, BlazorNative.Platform.Android", throwOnError: false);
            case "OsNet": return Type.GetType("BlazorNative.Platform.OsNet.OsNetPlatform, BlazorNative.Platform.OsNet", throwOnError: false);
            case "Headless": return Type.GetType("BlazorNative.Platform.Headless.HeadlessPlatform, BlazorNative.Platform.Headless", throwOnError: false);
            default:
                known = false;
                return null;
        }
    }

    /// <summary>
    /// The name of the platform a window opens on in this process: OsNet on os.net, else the desktop's (<see cref="DesktopPlatform"/>),
    /// <c>Headless</c> for none; null when there is none.
    /// </summary>
    public static string PlatformName => UiPlatform.OnOsNet ? "OsNet" : DesktopPlatform;

    /// <summary>The variable that names the platform for an app with no configuration of its own (<see cref="ConfiguredPlatform"/>).</summary>
    public const string PlatformVariable = "BLAZOR_NATIVE_PLATFORM";

    /// <summary>
    /// The platform the app's configuration names (<c>BlazorNative:Platform</c>, which <c>BlazorNativeHostBuilder.Build</c>
    /// sets here, <see cref="PlatformVariable"/> among its sources): a platform's name, or <c>Default</c> for the session's.
    /// Null: <see cref="PlatformVariable"/>, for an app that has no configuration.
    /// </summary>
    public static string ConfiguredPlatform { get; set; }

    /// <summary>
    /// The desktop platform's name: Win32 on Windows; Android there; on Linux Wayland in a Wayland session, else X11 with an X
    /// server; else null. <see cref="ConfiguredPlatform"/>, else <see cref="PlatformVariable"/>, names one instead (X11 under a
    /// Wayland session's XWayland; Headless, no window).
    /// </summary>
    internal static string DesktopPlatform
        => (ConfiguredPlatform ?? Environment.GetEnvironmentVariable(PlatformVariable)) is { Length: > 0 } chosen && !chosen.Equals("Default", StringComparison.OrdinalIgnoreCase) ? chosen
            : OperatingSystem.IsWindows() ? "Win32"
            : OperatingSystem.IsAndroid() ? "Android"
            : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? "Wayland"
            : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? "X11" : null;

    /// <summary>
    /// How long a frame callback waits for its frame when nothing else asks for one and no frame is waiting for the display
    /// (else that frame's signal paces it): a 60 Hz display's interval.
    /// </summary>
    private const int DisplayIntervalMilliseconds = 16;

    /// <summary>How long the loop waits for input when nothing else asks for a frame: an idle page wakes four times a second.</summary>
    private const int IdleWaitMilliseconds = 250;

    /// <summary>
    /// How long a pass of the loop waits for input, in milliseconds: until the caret blinks (<paramref name="blink"/>, -1
    /// for none) or the idle wait ends; on a <paramref name="visible"/> screen while something animates, until a frame can
    /// show something new (<see cref="DocumentView.NextFrameMilliseconds"/>, its frames' too: 0 while a value moves), so a delay or
    /// a value that does not move waits rather than spins (Performance-Plan.md P1); a display interval at most when the page
    /// <paramref name="wantsFrame"/>. A frame wanted sooner than the display can take one waits for the display
    /// (<paramref name="displayWait"/>, <see cref="UiPlatform.FrameWaitMilliseconds"/>; its signal ends the wait early).
    /// On a visible screen, no longer than until the renderer settles text that moved (<paramref name="settle"/>, -1 for none:
    /// <see cref="UiRenderer.SettleMilliseconds"/>).
    /// </summary>
    internal static int PassWait(DocumentView view, int blink, bool visible, bool wantsFrame, int displayWait = 0, int settle = -1)
    {
        int wait = blink >= 0 ? Math.Min(IdleWaitMilliseconds, blink) : IdleWaitMilliseconds;
        if (visible)
            wait = Math.Min(wait, view.NextFrameMilliseconds);
        if (visible && settle >= 0)
            wait = Math.Min(wait, settle);
        if (wantsFrame)
            wait = Math.Min(wait, DisplayIntervalMilliseconds);
        return Math.Max(wait, displayWait);
    }

    /// <summary>
    /// A pass's wait on <paramref name="platform"/> (<see cref="PassWait(DocumentView, int, bool, bool, int, int)"/>): while the
    /// window is suspended, neither animations nor frame callbacks nor the display shorten or lengthen it (Performance-Plan.md P14).
    /// </summary>
    internal static int PassWait(UiPlatform platform, DocumentView view, int blink, bool hasScreen, bool wantsFrame, int settle = -1)
        => platform.Suspended ? PassWait(view, blink, visible: false, wantsFrame: false)
            : PassWait(view, blink, hasScreen, wantsFrame, platform.FrameWaitMilliseconds, settle);

    /// <summary>
    /// After a pass took its input: whether it may go on to a frame. Not while the window is suspended, when its frame
    /// callbacks wait for it to be shown (P14); not while the display has not taken the last frame, when the input went to
    /// the page and the frame and its callbacks wait (P8). In both the page's queued work runs (<see cref="UiPage.WithoutFrame"/>):
    /// work queued during a frame (a timer that fired while it was drawn) woke the loop, and a pass that ran nothing would
    /// leave it waiting until the idle wait's end.
    /// </summary>
    internal static bool MayDraw(UiPlatform platform, UiPage page)
    {
        if (platform.Suspended || platform.FrameWaitMilliseconds > 0)
        {
            page.WithoutFrame?.Invoke();
            return false;
        }
        return true;
    }

    /// <summary>The variable that chooses the pacing (<see cref="Pacing(UiPlatform, UiDevice)"/>), for comparing them: display, present-wait or none.</summary>
    internal const string PacingVariable = "BLAZOR_NATIVE_PACING";

    /// <summary>How continuous frames are paced on <paramref name="platform"/> with <paramref name="device"/>: <see cref="Pacing(bool, bool, string)"/>.</summary>
    internal static UiPacing Pacing(UiPlatform platform, UiDevice device)
        => Pacing(device.PresentWait, platform.PacesFrames, Environment.GetEnvironmentVariable(PacingVariable));

    /// <summary>
    /// The platform's own pacing where it <paramref name="platformPaces"/>, else present wait where the device has it
    /// (<paramref name="presentWait"/>, Tech-Debt S64), else none. <paramref name="chosen"/> (display, present-wait, none)
    /// picks one instead, where it can be had.
    /// </summary>
    /// <remarks>
    /// Not present wait first: on Wayland (Mutter, 120 Hz) it shows a frame 8.3 ms after its present against the frame
    /// callbacks' 13–17, but draws at half the rate for seconds while the compositor paints early in the refresh, where a
    /// frame drawn when the last is shown misses the next paint; the callbacks come when the compositor paints and never
    /// do (Performance-Plan.md §9, S64 result).
    /// </remarks>
    internal static UiPacing Pacing(bool presentWait, bool platformPaces, string chosen)
    {
        UiPacing waited = presentWait ? UiPacing.PresentWait : UiPacing.None;
        return chosen?.Trim().ToLowerInvariant() switch
        {
            "display" => platformPaces ? UiPacing.Display : UiPacing.None,
            "present-wait" => waited,
            "none" => UiPacing.None,
            _ => platformPaces ? UiPacing.Display : waited,
        };
    }

    /// <summary>The size a window opens at: the page's bn-viewport, else 1280×800.</summary>
    public static (int Width, int Height) WindowSize(UiPage page) => page.Viewport ?? (1280, 800);

    /// <summary>
    /// Shows <paramref name="page"/> on the platform's screen or window (Cross-Platform-Plan.md §4) for
    /// <paramref name="seconds"/> (0: until the app is asked to stop), with a new device; a device lost once is made anew.
    /// Returns the exit code: 0, or 3 when there is no display or Vulkan failed. An app started as a view
    /// (<see cref="UiViewSeat.Current"/>) runs its page as that view instead, with no window.
    /// </summary>
    public static int Run(string app, UiPage page, int seconds = 0, string device = null, bool mailbox = false)
    {
        if (UiViewSeat.Current is { } seat)
            return seat.RunPage(app, page, seconds);
        UiSystemCheck.Result check = UiSystemCheck.Run(app);
        if (!check.Display || !check.Vulkan)
            return 3;
        UiStartup.Mark("check");
        (int width, int height) = WindowSize(page);
        using UiPlatform platform = OpenPlatform(app, width, height, out UiRequirement noWindow);
        if (platform == null)
        {
            UiSystemCheck.Report(app, noWindow);
            return 3;
        }
        UiStartup.Mark("window");
        return WithDevice(app, platform, page, device, (gpu, renderer) =>
        {
            using UiScreen screen = OpenScreen(platform, gpu, renderer, mailbox, out string reason);
            if (screen == null)
            {
                UiSystemCheck.Report(app, UiSystemCheck.ScreenFailure(reason));
                return 3;
            }
            UiStartup.Mark("swapchain");
            Show(app, platform, gpu, renderer, screen, page, seconds, platform.Stopping);
            return 0;
        });
    }

    /// <summary>
    /// Runs <paramref name="show"/> with a new device (<paramref name="device"/> preferred by name; on
    /// <paramref name="platform"/>'s surface, or off screen without one) and a renderer for <paramref name="page"/>. A device
    /// lost once is made anew, and <paramref name="show"/> runs again with the page as it is, drawn from its display list
    /// (<see cref="UiPage.Render"/>); a second loss, or Vulkan failing otherwise, is reported. Returns
    /// <paramref name="show"/>'s exit code, or 3 when Vulkan failed. The device's pipeline cache is loaded from the
    /// platform's store and saved there when <paramref name="show"/> returns; a lost device's is not saved, and the next
    /// device loads what was saved before the loss.
    /// </summary>
    public static int WithDevice(string app, UiPlatform platform, UiPage page, string device, Func<UiDevice, UiRenderer, int> show)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using UiDevice gpu = SoftwareVulkan.Avoid(device, () => UiDevice.Create(app, platform?.Surface, device, pipelineStore: platform?.PipelineStore),
                    e => e is VulkanException { DeviceLost: false });
                if (gpu.PipelineCacheReport is { } cache)
                    Console.WriteLine($"{app}: {cache}");
                UiStartup.Mark("device");
                using var renderer = new UiRenderer(gpu, page.Glyphs, page.Images);
                UiStartup.Mark("renderer");
                int code = show(gpu, renderer);
                SavePipelineCache(app, gpu, atExit: true);
                return code;
            }
            catch (VulkanException e) when (e.DeviceLost && attempt == 0)
            {
                Console.WriteLine($"{app}: the GPU device was lost: starting again");
            }
            catch (VulkanException e)
            {
                UiSystemCheck.Report(app, UiSystemCheck.DeviceFailure(e));
                return 3;
            }
        }
    }

    /// <summary>
    /// Saves the device's pipeline cache where the platform keeps it, if it gained pipelines (<see cref="UiDevice.SavePipelineCache"/>):
    /// after the first frame, whose pipelines are most of an app's, so a process the system kills keeps them, and at exit.
    /// </summary>
    private static void SavePipelineCache(string app, UiDevice device, bool atExit = false)
    {
        if (device.SavePipelineCache(reportUnchanged: atExit) is { } saved)
            Console.WriteLine($"{app}: {saved}");
    }

    /// <summary>The screen on <paramref name="platform"/>'s surface, at its window's size; null with the reason when there is none.</summary>
    public static UiScreen OpenScreen(UiPlatform platform, UiDevice device, UiRenderer renderer, bool mailbox, out string reason)
    {
        (int width, int height) = platform.Size;
        mailbox |= platform.PrefersMailbox && Pacing(platform, device) != UiPacing.None;
        UiScreen screen = UiScreen.TryCreate(device, renderer, platform.Surface, mailbox, width, height, out reason, translucent: platform.DrawsNoFrame);
        if (screen != null)
            platform.Display = screen.Display;
        return screen;
    }

    /// <summary>
    /// The loop on a screen already made: the first frame, then <paramref name="afterFirstFrame"/> (htmlview's
    /// measurements), then frames on change until the time is up or <paramref name="stopping"/>. Reports frames, allocation
    /// per frame past the first second, and frame and input timings.
    /// </summary>
    public static void Show(string app, UiPlatform platform, UiDevice device, UiRenderer renderer, UiScreen screen, UiPage page, int seconds, CancellationToken stopping,
        Action<UiPage> afterFirstFrame = null, bool readBack = false)
    {
        var pointer = new UiInput(page, app, platform);         // before "on the screen": a test clicks once it reads that
        UiWindowFrame frame = platform.DrawsNoFrame && !platform.Surface.SizedBySurface
            ? pointer.Frame = new UiWindowFrame(platform, pointer, page.Text, (GlyphCache)page.Glyphs, screen.Translucent) : null;
        FollowRatio(platform, page, frame);
        FollowPreferences(platform, page);
        (int Width, int Height)? framed = Fit(platform, frame, screen, page);
        screen.CheckResized();                                  // the first frame at the frame's size: its geometry must lie in it
        (int width, int height) = framed ?? (screen.Width, screen.Height);
        UiPacing pacing = Pacing(platform, device);
        bool waitsForShown = pacing == UiPacing.PresentWait;
        if (platform.Display is { } display)
            Console.WriteLine($"{app}: the display {display.Describe()}{RatioSource(platform, display)}");
        bool offscreen = platform.Surface.Kind == UiSurfaceKind.Offscreen;
        Console.WriteLine($"{app}: {width}x{height}{(page.DeviceScale != 1 ? $" at ratio {Ratio(page.DeviceScale)}" : "")} on {device.Name}, " +
            (offscreen ? $"off screen ({platform.Name})" : $"on the {(platform.Surface.SizedBySurface ? "screen" : platform.Name + " window")}") +
            (frame != null ? $", in a frame the app draws{(screen.Translucent ? " with a shadow" : "")}" : "") +
            (pacing == UiPacing.Display ? (offscreen ? ", paced by the platform's timer" : ", paced by the display") : waitsForShown ? ", each frame drawn once the last is shown" : ""));
        frame?.Render(renderer);
        int reported = page.Diagnostics.Count;                  // those before were printed with the page
        page.Render(renderer, width, height, app);
        ReportDiagnostics();
        Fit(platform, frame, screen, page);                    // the page is styled now: its first present takes its opaque region
        pointer.Settle();
        UiStartup.Mark("update");
        double cost = Present(platform, pacing, screen, readBack);
        Console.WriteLine($"{app}: first frame presented, {cost:F2} ms on the app thread, {UiStartup.SinceStart()}");
        UiStartup.FirstFrame(app, "present");
        UiMetrics.FirstFrame(app);
        SavePipelineCache(app, device);
        afterFirstFrame?.Invoke(page);
        var clock = Stopwatch.StartNew();
        int frames = 1;
        var session = pointer.History = new UiSession(page, app);
        var timings = new FrameTimings();
        UiMetrics metrics = UiMetrics.FromEnvironment(app);
        if (metrics != null)
        {
            renderer.MeasureGpu();
            metrics.MeasureShown(screen);
        }
        // Allocation per frame is counted after the first second, past first-use costs (JIT, caches filling).
        long loopAllocated = -1;
        int warmFrames = 0;
        bool reportedLeftOut = false;
        ReportLeftOut();
        // A frame is drawn only when the page changed (Interaction-Plan.md §4.1): input, or the screen's size, which is polled.
        try
        {
            // Work run while the display had not taken the last frame may have changed the page: the next pass comes once it has.
            bool ranWithoutFrame = false;
            while (!stopping.IsCancellationRequested && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds))
            {
                int wait = PassWait(platform, page.View, pointer.Tick(), screen.Width > 0,
                    ranWithoutFrame || page.WantsFrame?.Invoke() == true || page.Loading || page.LiveImages.Pending || renderer.LiveImagesWaiting, renderer.SettleMilliseconds);
                if (!pointer.Process(wait))
                    platform.Idle(wait, stopping);
                pointer.Tick();
                screen.CollectFinished();                               // GPU frames released while nothing is drawn, too
                if (!MayDraw(platform, page))
                {
                    ranWithoutFrame = !platform.Suspended;
                    continue;
                }
                ranWithoutFrame = false;
                if (waitsForShown)
                    screen.WaitForShown(FramePacer.FallbackMilliseconds);
                page.BeforeFrame?.Invoke();
                if (pointer.TakeNavigation() is { } navigation && (navigation.Href != null ? session.Follow(navigation.Href) : session.Go(navigation.Steps)) is { } next)
                {
                    page = next;
                    renderer.SetImages(page.Images);
                    pointer.SetPage(page);
                    reported = page.Diagnostics.Count;
                }
                if (FollowRatio(platform, page, frame))
                    Console.WriteLine($"{app}: the device pixel ratio is now {Ratio(page.DeviceScale)}: styled and laid out again");
                FollowPreferences(platform, page);
                framed = Fit(platform, frame, screen, page);
                bool resized = screen.CheckResized();
                (width, height) = framed ?? (screen.Width, screen.Height);
                if (resized)
                    Console.WriteLine($"{app}: the screen is now {screen.Width}x{screen.Height}: laid out again");
                metrics?.Tick(width, height);
                if (screen.Width == 0 || screen.Height == 0 || width == 0 || height == 0)
                    continue;                                           // minimised: nothing to draw into
                long frameStart = Stopwatch.GetTimestamp();
                bool frameChanged = frame?.Render(renderer) ?? false;
                bool changed = page.Render(renderer, width, height, resized ? app : null);
                if (resized && pointer.RevealFocus())
                    changed |= page.Render(renderer, width, height);
                ReportDiagnostics();
                changed |= renderer.Settle();
                renderer.FreeReleased();                                // images unused for a while, in a page that draws nothing more
                if (!changed && !frameChanged)
                {
                    pointer.OldestInput = 0;                            // input that changed nothing is shown by no frame
                    continue;
                }
                Present(platform, pacing, screen);
                long presented = Stopwatch.GetTimestamp();
                page.OnPresented(Stopwatch.GetElapsedTime(frameStart, presented).TotalMilliseconds);
                ReportLeftOut();
                frames++;
                timings.Frame(frameStart, presented, pointer.OldestInput);
                metrics?.Frame(new FrameCosts(page.View.StyleMilliseconds, page.View.LayoutMilliseconds, page.View.PaintMilliseconds, page.LastInstancesMilliseconds,
                    Stopwatch.GetElapsedTime(frameStart, presented).TotalMilliseconds), screen.LastAcquireMilliseconds, pointer.OldestInput, presented, renderer);
                pointer.OldestInput = 0;
                pointer.Settle();
                if (loopAllocated < 0 && clock.ElapsedMilliseconds >= 1000)
                    (loopAllocated, warmFrames) = (GC.GetAllocatedBytesForCurrentThread(), frames);
            }
        }
        finally
        {
            pointer.Detach();
            Report(app, clock, frames, loopAllocated, warmFrames, timings);
        }

        // What the page found since it was built: stylesheets and images it gained later (UiPage.Refresh).
        void ReportDiagnostics()
        {
            for (; reported < page.Diagnostics.Count; reported++)
                Console.WriteLine($"{app}: {page.Diagnostics[reported]}");
        }

        void ReportLeftOut()
        {
            if (renderer.GlyphsLeftOut == 0 || reportedLeftOut)
                return;
            Console.WriteLine($"{app}: a frame needed more glyph masks than the atlas holds: {renderer.GlyphsLeftOut} glyphs left out (Tech-Debt S79)");
            reportedLeftOut = true;
        }
    }

    /// <summary>
    /// Presents a frame; the app thread's milliseconds. The platform is told the buffer's size before each present
    /// (<see cref="Presenting(UiPlatform, UiPacing, int, int)"/>); paced by the display, it is also told after.
    /// </summary>
    private static double Present(UiPlatform platform, UiPacing pacing, UiScreen screen, bool readBack = false)
    {
        Presenting(platform, pacing, screen.Width, screen.Height);
        double cost = screen.Present(readBack);
        if (pacing == UiPacing.Display)
            platform.Presented(screen.LastShown);
        return cost;
    }

    /// <summary>
    /// Before a present of a buffer of <paramref name="width"/> by <paramref name="height"/> device px: its size on every
    /// pacing path (<see cref="UiPlatform.PresentingBuffer"/>, Wayland's viewport); paced by the display, the request for
    /// its signal (<see cref="UiPlatform.Presenting"/>), whose pacing otherwise never starts (<see cref="FramePacer"/>
    /// waits only after a present).
    /// </summary>
    internal static void Presenting(UiPlatform platform, UiPacing pacing, int width, int height)
    {
        platform.PresentingBuffer(width, height);
        if (pacing == UiPacing.Display)
            platform.Presenting();
    }

    /// <summary>
    /// Gives the page and the frame the platform's device pixel ratio when it differs from theirs (HiDPI-Plan.md H3): both
    /// are styled and laid out again at the next update; whether it differed.
    /// </summary>
    internal static bool FollowRatio(UiPlatform platform, UiPage page, UiWindowFrame frame)
    {
        float ratio = platform.DeviceScale;
        bool changed = page.DeviceScale != ratio || (frame != null && frame.DeviceScale != ratio);
        page.DeviceScale = ratio;
        if (frame != null)
            frame.DeviceScale = ratio;
        return changed;
    }

    /// <summary>
    /// Gives the page the platform's user preferences (Mirror-Plan.md N3), as it gives the ratio: only what an <c>@media</c>
    /// that flips reaches is restyled at the next update, and an equal value costs a comparison.
    /// </summary>
    internal static void FollowPreferences(UiPlatform platform, UiPage page) => page.Preferences = platform.Preferences;

    private static string Ratio(float ratio) => ratio.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Why the ratio on a display is not the one its size suggests: the variable forces another, or the platform has its own.</summary>
    private static string RatioSource(UiPlatform platform, UiDisplay display)
    {
        if (platform.DeviceScale == display.Ratio)
            return "";
        return UiPlatform.ForcedRatio == platform.DeviceScale ? $", {UiPlatform.RatioVariable} forces {Ratio(platform.DeviceScale)}" : $", the platform's is {Ratio(platform.DeviceScale)}";
    }

    /// <summary>
    /// Asks the screen for the window's size, with the frame the app draws if any; the page's size inside that frame, else
    /// null: the page fills the screen.
    /// </summary>
    private static (int Width, int Height)? Fit(UiPlatform platform, UiWindowFrame frame, UiScreen screen, UiPage page)
    {
        if (platform.Surface.SizedBySurface)
            return null;
        if (frame == null)
        {
            screen.Resize(platform.Size.Width, platform.Size.Height);
            platform.SetOpaqueRegion(UiWindowFrame.OpaqueRegion(platform.Size, 0, page.CanvasOpaque));
            return null;
        }
        frame.Layout(page.CanvasOpaque);
        screen.Resize(frame.Surface.Width, frame.Surface.Height);
        return (frame.Content.Width, frame.Content.Height);
    }

    /// <summary>The loop's frames, allocation per frame past the first second, and frame and input timings; however it ended (a lost screen too).</summary>
    private static void Report(string app, Stopwatch clock, int frames, long loopAllocated, int warmFrames, FrameTimings timings)
    {
        string allocation = loopAllocated >= 0 && frames > warmFrames
            ? $", {(GC.GetAllocatedBytesForCurrentThread() - loopAllocated) / (frames - warmFrames)} B allocated per frame after the first second" : "";
        Console.WriteLine($"{app}: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s{allocation}");
        timings.Report(app);
    }
}

/// <summary>How the host paces continuous frames (<see cref="UiHost.Pacing(UiPlatform, UiDevice)"/>).</summary>
internal enum UiPacing
{
    /// <summary>By the platform's signal from the display (Wayland's frame callbacks, with MAILBOX: Performance-Plan.md P8).</summary>
    Display,

    /// <summary>
    /// Each frame drawn once the one before it is shown (VK_KHR_present_wait, Tech-Debt S64), or
    /// <see cref="FramePacer.FallbackMilliseconds"/> after it is presented, so it shows at the next refresh.
    /// </summary>
    PresentWait,

    /// <summary>By the swapchain alone: FIFO's queue shows a frame up to its images later; MAILBOX draws unpaced.</summary>
    None,
}
