using System.Diagnostics;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Parsing;
using BlazorNative.Platform;
using BlazorNative.Style;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.App;

/// <summary>A document with its stylesheets, styled, laid out and painted at a viewport's size on demand.</summary>
public sealed class UiPage
{
    private readonly Document _document;
    private readonly LayoutEngine _layout;
    private readonly DocumentView _view;
    private readonly AtomTable _atoms;
    private UiRenderer _renderer;                           // the one last brought up to date: another gets the display list whatever changed

    /// <summary>Loads the document at <paramref name="path"/>; the text port and glyph cache are shared by every page a viewer shows.</summary>
    public UiPage(string path, TextPort textPort, GlyphCache glyphs) : this(path, File.ReadAllText(path), textPort, glyphs)
    {
    }

    /// <summary>
    /// A document from <paramref name="markup"/> (an app's UI written in code), as if it were the file <paramref name="path"/>:
    /// linked stylesheets and images resolve beside it.
    /// </summary>
    public UiPage(string path, string markup, TextPort textPort, GlyphCache glyphs)
        : this(path, Parse(markup, path, out Diagnostics diagnostics), diagnostics, new FileResources(), textPort, glyphs)
    {
    }

    /// <summary>
    /// A document already built (a Razor component that renders the whole document), as if it were the file
    /// <paramref name="path"/>: the stylesheets and images it holds now are loaded, beside that file.
    /// </summary>
    public UiPage(string path, Document document, TextPort textPort, GlyphCache glyphs) : this(path, document, new Diagnostics(), new FileResources(), textPort, glyphs)
    {
    }

    /// <summary>
    /// A document already built, at <paramref name="location"/> (a URL on an app's origin, Hosting-Model-Plan.md HM3):
    /// its stylesheets (with their <c>@import</c>s), images and frames load through <paramref name="resources"/>, relative
    /// to its <c>base</c> element's URL, else to <paramref name="location"/>.
    /// </summary>
    public UiPage(string location, Document document, IResourcePort resources, TextPort textPort, GlyphCache glyphs)
        : this(location, document, new Diagnostics(), resources, textPort, glyphs)
    {
    }

    private static Document Parse(string markup, string path, out Diagnostics diagnostics)
        => MarkupParser.Parse(markup, System.IO.Path.GetFileName(path), new AtomTable(), diagnostics = new Diagnostics());

    private UiPage(string path, Document document, Diagnostics diagnostics, IResourcePort resources, TextPort textPort, GlyphCache glyphs)
    {
        Path = path;
        Diagnostics = diagnostics;
        _document = document;
        _atoms = document.Atoms;
        Element head = Head;
        BaseLocation = path;
        for (Element element = head?.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Base && element.GetAttribute(KnownAtoms.Href) is { } href && BaseLocation == path)
                BaseLocation = resources.Locate(href, path);
            if (element.Tag == KnownAtoms.Meta && element.GetAttribute(KnownAtoms.Name) == "bn-viewport")
                Viewport = ParseSize(element.GetAttribute(KnownAtoms.Content));
        }
        Hosted = new HostedResources(resources, BaseLocation);
        Resources = resources = Hosted;
        // Linked stylesheets load relative to the document (Interaction-Plan.md §4.5), in order with the style elements.
        var sheets = new DocumentSheets(document, BaseLocation, SourceName, resources, Diagnostics);
        Glyphs = glyphs;
        Text = textPort;
        var style = new StyleEngine(_atoms, sheets.List, 1280, 800, Diagnostics);
        LiveImages = new LiveImages(Wake);
        Images.Live = LiveImages;
        Images.Arrived = Wake;
        CursorImages = new CursorImages(Wake);
        // The images the document holds are decoded (off this thread) before the first layout; those it gains later as they come.
        Images.LoadAsync(_document, BaseLocation, resources, Diagnostics, follow: true).GetAwaiter().GetResult();
        _layout = new LayoutEngine(FontScope.Load(textPort, sheets.List, BaseLocation, resources, Diagnostics), Diagnostics) { Images = Images };
        _view = new DocumentView(_document, style, _layout) { Sheets = sheets };
        _view.Frames.Resolver = DocumentLoader.Resolver(BaseLocation, textPort, resources, Diagnostics);    // its iframes' documents load beside it (Mirror-Plan.md N1)
        Interaction = new Interaction(_view, style);
    }

    /// <summary>The file the page was loaded from, or its URL (<see cref="UiPage(string, Document, IResourcePort, TextPort, GlyphCache)"/>).</summary>
    public string Path { get; }

    /// <summary>
    /// What the page's resources are read through: files beside it, or an app's static web assets, under what the host
    /// serves itself (<see cref="Hosted"/>). Its frames' documents read through it too.
    /// </summary>
    public IResourcePort Resources { get; }

    /// <summary>
    /// What the host app serves at URLs of its own, set and changed live (Mirror-Plan.md N3): a theme sheet its views link,
    /// say. A change restyles every document whose sheets came from it, this page's and its frames', at their next
    /// update. Its URLs are relative to <see cref="BaseLocation"/>. For the host app's services, never its components.
    /// </summary>
    public HostedResources Hosted { get; }

    /// <summary>
    /// Pixels another producer writes, shown by an <c>img</c> whose <c>src</c> is <c>bn-live:NAME</c> (Mirror-Plan.md N7):
    /// the host registers each by name and its producer sets frames from any thread, which wake the page; a new frame is
    /// uploaded at the next frame, the page laid out again only when its size changed. The page's own document only, not
    /// its frames'. For the host app's services, never its components.
    /// </summary>
    public LiveImages LiveImages { get; }

    /// <summary>
    /// The device of the renderer the page last rendered to: a host that gives its live images GPU frames
    /// (<see cref="LiveGpuFrame"/>, Mirror-Plan.md N8) makes them of this device's handles. Null before the first frame;
    /// another after the device was lost, when <see cref="DeviceChanged"/> is raised (frames of the old one are released unread).
    /// </summary>
    public UiDevice Device => _renderer?.Device;

    /// <summary>On the UI thread: the page renders with another device (<see cref="Device"/>): its first, or a new one after a loss.</summary>
    public event Action DeviceChanged;

    /// <summary>
    /// Pointer shapes the host sets by name, shown over an element whose <c>cursor</c> is <c>url(bn-cursor:NAME), KEYWORD</c>
    /// (Mirror-Plan.md N9): set from any thread, which wakes the page; the platform shows the shape, or the keyword where it
    /// shows only keywords. Its frames' documents name them too. For the host app's services, never its components.
    /// </summary>
    public CursorImages CursorImages { get; }

    /// <summary>What the page's relative URLs resolve against: its <c>base</c> element's URL, else <see cref="Path"/>.</summary>
    public string BaseLocation { get; }

    private Element Head => _document.DocumentElement?.FirstElementChild is { Tag: KnownAtoms.Head } head ? head : null;

    /// <summary>The name the page's own diagnostics give: its file's name, else its location.</summary>
    private string SourceName => System.IO.Path.GetFileName(Path) is { Length: > 0 } name ? name : Path;

    /// <summary>
    /// Before an update (<see cref="Render"/> calls it): the document's stylesheets followed, a sheet added, changed or taken
    /// out, or one whose hosted content changed, restyling the page (Tech-Debt E16, <see cref="DocumentSheets"/>), and the
    /// images begun since the page was built placed as they arrive, and live images registered, removed or resized
    /// followed (<see cref="ImageStore.FollowLive"/>); whether anything changed. New diagnostics are in
    /// <see cref="Diagnostics"/>.
    /// </summary>
    public bool Refresh() => Images.TakeArrived() | Images.FollowLive() | _view.RefreshSheets();

    /// <summary>
    /// What the page's user-preference media features see (<see cref="DocumentView.Preferences"/>): the platform's, which
    /// the host follows each frame; its frames' documents see these unless the host sets theirs
    /// (<see cref="DocumentFrames.SetPreferences"/>).
    /// </summary>
    public MediaPreferences Preferences
    {
        get => _view.Preferences;
        set => _view.Preferences = value;
    }

    /// <summary>Whether images are still being loaded, the page's or a shown frame's: the host keeps drawing frames until they arrive.</summary>
    public bool Loading => Images.Pending > 0 || _view.Frames.Loading;

    /// <summary>
    /// Whether the page's canvas is drawn opaque, as of its last update (Performance-Plan.md P16): its background (the
    /// root's, else the body's, as CSS Backgrounds 3 §2.11.2 propagates it) has no alpha, or it has none and the canvas is
    /// filled white. False before the page is first styled.
    /// </summary>
    public bool CanvasOpaque
    {
        get
        {
            Element root = _document.DocumentElement;
            if (root?.Style is not { } style)
                return false;
            uint alpha = BackgroundAlpha(style);
            for (Element body = root.FirstElementChild; alpha == 0 && body != null; body = body.NextElementSibling)
            {
                if (body.Tag == KnownAtoms.Body)
                    alpha = body.Style is { } bodyStyle ? BackgroundAlpha(bodyStyle) : 0;
            }
            return alpha is 0 or 0xFF;
        }
    }

    private static uint BackgroundAlpha(ComputedStyle style)
    {
        CompactValue color = style.BackgroundColor;
        return (color.Kind == CssValueKind.Color ? color.Rgba : color.IsKeyword(CssKeywords.Currentcolor) ? style.Color.Rgba : 0) & 0xFF;
    }

    /// <summary>Called on the UI thread before each frame is brought up to date: work queued for the page (Razor's dispatcher).</summary>
    public Action BeforeFrame { get; set; }

    /// <summary>
    /// Called on the UI thread, in place of <see cref="BeforeFrame"/>, on each pass that may draw no frame: while the window
    /// is suspended (<see cref="UiPlatform.Suspended"/>), or while the display has not taken the last frame
    /// (<see cref="UiPlatform.FrameWaitMilliseconds"/>). Work queued for the page, without what waits for a frame (Razor's
    /// frame callbacks), so a timer's or a fetch's continuation does not wait for the display.
    /// </summary>
    public Action WithoutFrame { get; set; }

    /// <summary>
    /// Asks the host for a frame though nothing changed yet: work waits for the next frame (a component's frame callback).
    /// The host then waits no longer than a display interval.
    /// </summary>
    public Func<bool> WantsFrame { get; set; }

    /// <summary>
    /// Called on the UI thread in <see cref="Render"/>, just before the page is brought up to date and just after: a host's
    /// views apply what their guests sent before, and are told the frame after (Mirror-Plan.md N6, <c>MirrorViews</c>).
    /// </summary>
    public Action BeforeUpdate { get; set; }
    public Action AfterUpdate { get; set; }

    /// <summary>
    /// Ends the host's wait for input at once, from any thread: work was queued for the page (a component's continuation,
    /// a view's batch). Nothing before the page is shown (<see cref="Platform"/>).
    /// </summary>
    public void Wake() => Platform?.Wake();

    /// <summary>What drives the page: its input, focus, scrolling and editing.</summary>
    public Interaction Interaction { get; }

    /// <summary>The platform the page is shown on, once the host shows it; null before (and for a page drawn off screen).</summary>
    public UiPlatform Platform { get; internal set; }
    public TextPort Text { get; }

    /// <summary>The fragment the page was loaded with (<c>page.html#id</c>), whose element becomes <c>:target</c>; null without one.</summary>
    public string Fragment { get; init; }
    public Document Document => _document;
    public DisplayList List => _view.List;
    public Diagnostics Diagnostics { get; }
    public IGlyphCache Glyphs { get; }
    public ImageStore Images { get; } = new ImageStore();

    /// <summary>The size the page asks to be seen at (its bn-viewport), if any, in CSS px.</summary>
    public (int Width, int Height)? Viewport { get; }

    /// <summary>
    /// The device pixel ratio the page is drawn at (<see cref="DocumentView.DeviceScale"/>): <see cref="Render"/>'s size is
    /// in device px, which are this many CSS px. 1 until set; setting it restyles the page.
    /// </summary>
    public float DeviceScale
    {
        get => _view.DeviceScale;
        set => _view.DeviceScale = value;
    }

    /// <summary>A size in CSS px as device px at <paramref name="ratio"/>, rounded half up as Chromium sizes its frame (641 px at 1.5: 962).</summary>
    public static (int Width, int Height) DeviceSize((int Width, int Height) css, float ratio)
        => ((int)MathF.Floor(css.Width * ratio + 0.5f), (int)MathF.Floor(css.Height * ratio + 0.5f));

    /// <summary>
    /// Brings the renderer up to date with the page at this size in device px; false when nothing changed. A renderer the
    /// page did not last render to (a new one after a device loss) gets the display list though the page did not change.
    /// A live image the page draws with a frame the renderer has not uploaded is a change, uploaded by the next frame
    /// recorded (<see cref="UiRenderer.LiveImagesChanged"/>).
    /// <paramref name="app"/>: print what each stage cost, with its bytes and counters when <see cref="PerformanceDiagnostics"/> are on.
    /// </summary>
    public bool Render(UiRenderer renderer, int width, int height, string app = null)
    {
        LiveImages.TakePending();
        BeforeUpdate?.Invoke();
        Refresh();
        ViewChange change = _view.Update(width, height);
        AfterUpdate?.Invoke();
        if (change == ViewChange.None && renderer == _renderer)
            return renderer.LiveImagesChanged;
        UiDevice device = Device;
        _renderer = renderer;
        if (renderer.Device != device)
            DeviceChanged?.Invoke();
        bool measured = PerformanceDiagnostics.Enabled;
        long start = Stopwatch.GetTimestamp(), allocated = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
        renderer.SetDisplayList(_view.FrameList);
        renderer.BuildInstances();
        LastInstancesMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (measured)
            LastInstancesBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (app != null)
            Console.WriteLine($"{app}: style {_view.StyleMilliseconds:F2} ms, layout {_view.LayoutMilliseconds:F2} ms, paint {_view.PaintMilliseconds:F2} ms " +
                $"({_view.FrameList.Commands.Count} commands), instances {LastInstancesMilliseconds:F2} ms ({renderer.QuadCount} quads, {renderer.GlyphCount} glyphs, {renderer.ImageCount} images, {renderer.BatchCount} draws)");
        if (app != null && measured)
        {
            Console.WriteLine($"{app}:   allocated: style {_view.StyleBytes} B, layout {_view.LayoutBytes} B, paint {_view.PaintBytes} B, instances {LastInstancesBytes} B");
            Console.WriteLine($"{app}:   style: {_view.Style.ElementsStyled} elements styled, {_view.Style.CacheHits} from the shared-style cache, {_view.Style.ElementsChanged} changed " +
                $"(the animator allocated {_view.Style.RestyledBytes} B)");
            Console.WriteLine($"{app}:   layout: {LayoutCountersText(_layout.Counters)}");
        }
        return true;
    }

    public DocumentView View => _view;

    /// <summary>
    /// A frame after the first was presented: its stages' times, and its whole time on the app thread from the update to
    /// the present, in milliseconds. Raised on the UI thread.
    /// </summary>
    public event Action<FrameCosts> Presented;

    internal void OnPresented(double frameMilliseconds)
        => Presented?.Invoke(new FrameCosts(_view.StyleMilliseconds, _view.LayoutMilliseconds, _view.PaintMilliseconds, LastInstancesMilliseconds, frameMilliseconds));
    public double LastInstancesMilliseconds { get; private set; }

    /// <summary>What the last <see cref="Render"/>'s instance rebuild allocated on this thread, in bytes; 0 without <see cref="PerformanceDiagnostics"/>.</summary>
    public long LastInstancesBytes { get; private set; }

    /// <summary>
    /// A layout pass's counters (Performance-Plan.md P0) as one line: with its allocations, or with per-box counts when they
    /// were kept, whose dictionary would skew the allocations.
    /// </summary>
    public static string LayoutCountersText(LayoutCounters counters)
    {
        string text = $"{counters.Boxes} boxes ({counters.WhitespaceDropped} white-space text boxes made and dropped), " +
            $"{counters.Layouts} layouts, {counters.Measures} intrinsic measurements, {counters.Deferrals} out-of-flow deferrals";
        if (!counters.PerBox)
            return text + $"; allocated: box tree {counters.BuildBytes} B, flow {counters.FlowBytes} B, placing {counters.PlaceBytes} B";
        return text + $"; per box: {PerBox(counters.LayoutsPerBox, "laid out")}; {PerBox(counters.MeasuresPerBox, "measured")}; {PerBox(counters.DeferralsPerBox, "deferred")}; " +
            $"{counters.ListsMade} fragment, piece and ellipsis lists made, {counters.ListsEmpty} of them empty; {counters.TextFragments} text fragments";

        static string PerBox(PerBoxCounts c, string what)
            => c.Boxes == 0 ? $"none {what}" : $"{c.Boxes} {what} {(double)c.Total / c.Boxes:F2} times each, at most {c.Most}, {c.Repeated} more than once";
    }

    /// <summary>
    /// Steady frames: the page painted again into its display list, the renderer's instances rebuilt and a frame
    /// presented, <paramref name="frames"/> times after as many to warm up; the app thread's time and allocations per frame.
    /// </summary>
    public void MeasureFrames(UiRenderer renderer, UiScreen screen, int frames, string app)
    {
        var painter = new Painter(_layout);
        DisplayList list = _view.List;
        double paint = 0, instances = 0, present = 0, acquire = 0;
        long allocated = 0;
        var gpu = new GpuTimes(renderer, frames);
        for (int i = 0; i < 2 * frames; i++)
        {
            bool measured = i >= frames;
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            painter.Paint(list);
            long painted = Stopwatch.GetTimestamp();
            renderer.SetDisplayList(list);
            renderer.BuildInstances();
            long built = Stopwatch.GetTimestamp();
            double presented = screen.Present();
            if (!measured)
                continue;
            gpu.Take();
            paint += Stopwatch.GetElapsedTime(start, painted).TotalMilliseconds;
            instances += Stopwatch.GetElapsedTime(painted, built).TotalMilliseconds;
            present += presented;
            acquire += screen.LastAcquireMilliseconds;
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Console.WriteLine($"{app}: steady over {frames} frames: paint {paint / frames:F3} ms, instances {instances / frames:F3} ms, " +
            $"record, submit and present {present / frames:F3} ms (waiting for an image {acquire / frames:F2} ms), {allocated / frames} B allocated per frame");
        Console.WriteLine($"{app}:   GPU per frame: {gpu.Summary()}");
    }

    /// <summary>
    /// The GPU's time per frame by what it draws (Performance-Plan.md P12): the median over <paramref name="frames"/> frames
    /// drawing nothing (the clear alone), each kind of command alone, and all of them. A kind the list lacks is left out.
    /// </summary>
    public static void MeasureGpuByKind(UiRenderer renderer, Action frame, int frames, string app)
    {
        (string Name, UiDrawKinds Kinds)[] runs =
        [
            ("nothing (the clear)", UiDrawKinds.None), ("fills", UiDrawKinds.Fills), ("gradients", UiDrawKinds.Gradients), ("borders", UiDrawKinds.Borders),
            ("shadows", UiDrawKinds.Shadows), ("glyphs", UiDrawKinds.Glyphs), ("images", UiDrawKinds.Images), ("all", UiDrawKinds.All),
        ];
        if (!renderer.MeasureGpu())
            return;
        var parts = new List<string>();
        foreach ((string name, UiDrawKinds kinds) in runs)
        {
            renderer.Drawn = kinds;
            // Past the frames in flight, so every time read is this run's.
            for (int i = 0; i < 4; i++)
                frame();
            if (kinds != UiDrawKinds.None && renderer.QuadCount + renderer.GlyphCount + renderer.ImageCount == 0)
                continue;
            var gpu = new GpuTimes(renderer, frames);
            for (int i = 0; i < frames; i++)
            {
                frame();
                gpu.Take();
            }
            parts.Add($"{name} {gpu.Median:F3}");
        }
        renderer.Drawn = UiDrawKinds.All;
        frame();
        Console.WriteLine($"{app}:   GPU per frame by what it draws (medians over {frames} frames): {string.Join(", ", parts)} ms");
    }

    /// <summary>The element as a selector would name it (<c>div#id.class</c>), in its own document's names: a nested document's element (a frame's, a view's) has atoms of its own table, not the page's.</summary>
    public string Name(Element element) => ElementName(element);

    private static string ElementName(Element element)
    {
        AtomTable atoms = element.Document.Atoms;
        var name = new StringBuilder(atoms.Name(element.Tag));
        if (element.Id != AtomTable.None)
            name.Append('#').Append(atoms.Name(element.Id));
        foreach (int atom in element.Classes)
            name.Append('.').Append(atoms.Name(atom));
        return name.ToString();
    }

    /// <summary>
    /// The change paths (Interaction-Plan.md U3.0): the element under the viewport's middle gets a paint-only change (its
    /// background), a layout change (its left padding) and, when its first child is text, a text change (Performance-Plan.md
    /// P13: a row of a long list), <paramref name="changes"/> times each after as many to warm up, the element scrolled into view first when it is out of it;
    /// what each stage and the frame cost per change, and what a change allocates on this thread. Then the paint-only change
    /// made by a click handler (Components-Plan.md §4.6): a press and release over the element, dispatched to a listener on
    /// it, which toggles the background as a class whose rule sets a colour would.
    /// </summary>
    public void MeasureChanges(UiRenderer renderer, int width, int height, Func<double> frame, int changes, string targetId, string app)
    {
        Element target = targetId != null ? _document.GetElementById(targetId)
            : _view.List.HitTest(width / 2, height / 2).Element;
        target ??= _document.DocumentElement;
        // Changes are measured where they show: paint leaves out what the viewport cannot show (Performance-Plan.md P15).
        (int scrolledX, int scrolledY) = _view.Scroll.Offset(_document.DocumentElement);
        if (_view.TryGetClientRect(target, out Layout.LayoutRect client) && (client.Y >= height * 64 || client.Y + client.Height <= 0))
        {
            Interaction.ScrollIntoView(target, start: true);
            Render(renderer, width, height);
        }
        const int styleAttribute = KnownAtoms.Style;
        string original = target.GetAttribute(styleAttribute);
        var text = target.FirstChild as TextNode;
        string originalText = text?.Data;
        string[][] variants = [["background-color: #fedcba", "background-color: #abcdef"], ["padding-left: 1px", "padding-left: 2px"], ["Changed row", "Row changed again"]];
        string[] names = ["paint-only", "layout", "text"];
        const int TextKind = 2;
        void Change(int kind, int variant)
        {
            if (kind == TextKind)
                text.Data = variants[kind][variant];
            else
                target.SetAttribute(styleAttribute, (original != null ? original + "; " : "") + variants[kind][variant]);
        }
        StyleEngine styleEngine = _view.Style;
        for (int kind = 0; kind < variants.Length; kind++)
        {
            if (kind == TextKind && text == null)
                continue;
            double style = 0, layout = 0, paint = 0, instances = 0, present = 0;
            long allocated = 0, styleBytes = 0, layoutBytes = 0, paintBytes = 0, instancesBytes = 0, restyledBytes = 0, buildBytes = 0, flowBytes = 0, placeBytes = 0;
            int styled = 0, hits = 0, changed = 0;
            ViewChange seen = ViewChange.None;
            var gpu = new GpuTimes(renderer, changes);
            WarmUp(i =>
            {
                Change(kind, i % 2);
                Render(renderer, width, height);
                frame();
            });
            for (int i = 0; i < 2 * changes; i++)
            {
                bool measured = i >= changes;
                long before = GC.GetAllocatedBytesForCurrentThread();
                (int styledBefore, int hitsBefore, int changedBefore, long restyledBefore) = (styleEngine.ElementsStyled, styleEngine.CacheHits, styleEngine.ElementsChanged, styleEngine.RestyledBytes);
                Change(kind, i % 2);
                Render(renderer, width, height);
                double shown = frame();
                if (!measured)
                    continue;
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                gpu.Take();
                style += _view.StyleMilliseconds;
                layout += _view.LayoutMilliseconds;
                paint += _view.PaintMilliseconds;
                instances += LastInstancesMilliseconds;
                present += shown;
                styleBytes += _view.StyleBytes;
                layoutBytes += _view.LayoutBytes;
                paintBytes += _view.PaintBytes;
                instancesBytes += LastInstancesBytes;
                styled += styleEngine.ElementsStyled - styledBefore;
                hits += styleEngine.CacheHits - hitsBefore;
                changed += styleEngine.ElementsChanged - changedBefore;
                restyledBytes += styleEngine.RestyledBytes - restyledBefore;
                if (_view.LayoutMilliseconds > 0)
                    (buildBytes, flowBytes, placeBytes) = (buildBytes + _layout.Counters.BuildBytes, flowBytes + _layout.Counters.FlowBytes, placeBytes + _layout.Counters.PlaceBytes);
                seen = _view.LayoutMilliseconds > 0 ? ViewChange.LaidOut : ViewChange.Repainted;
            }
            Console.WriteLine($"{app}: {names[kind]} change on {ElementName(target)} over {changes} ({seen}): style {style / changes:F3} ms, layout {layout / changes:F3} ms, " +
                $"paint {paint / changes:F3} ms, instances {instances / changes:F3} ms, frame {present / changes:F3} ms, {allocated / changes} B allocated per change; " +
                $"painted {_view.List.Commands.Count} commands, {_view.BoxesClassified} boxes classified");
            Console.WriteLine($"{app}:   GPU per change's frame: {gpu.Summary()}");
            Console.WriteLine($"{app}:   allocated per change: style {styleBytes / changes} B, layout {layoutBytes / changes} B, paint {paintBytes / changes} B, " +
                $"instances {instancesBytes / changes} B, the rest (the attribute, the frame) {(allocated - styleBytes - layoutBytes - paintBytes - instancesBytes) / changes} B" +
                (seen == ViewChange.LaidOut ? $"; layout's: box tree {buildBytes / changes} B, flow {flowBytes / changes} B, placing {placeBytes / changes} B" : ""));
            Console.WriteLine($"{app}:   style per change: {styled / changes} elements restyled, {hits / changes} from the shared-style cache, {changed / changes} changed " +
                $"(the animator allocated {restyledBytes / changes} B)");
            if (seen == ViewChange.LaidOut)
            {
                // One more change with each box counted apart: its dictionary would weigh on the measured ones.
                _layout.Counters.PerBox = true;
                Change(kind, 0);
                Render(renderer, width, height);
                Console.WriteLine($"{app}:   layout per change: {LayoutCountersText(_layout.Counters)}");
                _layout.Counters.PerBox = false;
            }
        }
        MeasureClicks(renderer, width, height, frame, changes, target, original, variants[0], app);
        if (text != null)
            text.Data = originalText;
        if (original != null)
            target.SetAttribute(styleAttribute, original);
        else
            target.RemoveAttribute(styleAttribute);
        _view.Scroll.ScrollTo(_document.DocumentElement, scrolledX, scrolledY);
        Render(renderer, width, height);
    }

    /// <summary>
    /// Repeats <paramref name="step"/> for half a second before a measurement: by then the code it runs is compiled at its
    /// last tier, which a fixed count of steps does not ensure once they are fast (Performance-Plan.md P15).
    /// </summary>
    private static void WarmUp(Action<int> step)
    {
        long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
        for (int i = 0; Stopwatch.GetTimestamp() < until; i++)
            step(i);
    }

    private void MeasureClicks(UiRenderer renderer, int width, int height, Func<double> frame, int changes, Element target, string original, string[] variant, string app)
    {
        _view.TryGetClientRect(target, out Layout.LayoutRect box);
        // Its middle, or the nearest point of the viewport: hit regions are kept for the viewport only.
        int x = Math.Clamp((box.X + box.Width / 2) / 64, 0, width - 1), y = Math.Clamp((box.Y + box.Height / 2) / 64, 0, height - 1);
        Element hit = _view.List.HitTest(x, y).Element;
        if (hit == null || !(hit == target || IsInside(hit, target)))
        {
            Console.WriteLine($"{app}: click handler change: {ElementName(target)} is not what a click at {x},{y} reaches");
            return;
        }
        const int styleAttribute = KnownAtoms.Style;
        bool on = false;
        void Toggle(UiEventArgs e)
        {
            on = !on;
            target.SetAttribute(styleAttribute, (original != null ? original + "; " : "") + variant[on ? 1 : 0]);
        }
        Action<UiEventArgs> handler = Toggle;
        Interaction interaction = Interaction;
        target.AddEventListener(UiEventType.Click, handler);
        double dispatch = 0, update = 0, present = 0;
        long allocated = 0;
        ViewChange seen = ViewChange.None;
        WarmUp(_ =>
        {
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
            interaction.PointerUp(Interaction.PrimaryButton, x, y);
            Render(renderer, width, height);
            frame();
        });
        for (int i = 0; i < 2 * changes; i++)
        {
            bool measured = i >= changes;
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
            interaction.PointerUp(Interaction.PrimaryButton, x, y);
            double dispatched = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Render(renderer, width, height);
            double shown = frame();
            if (!measured)
                continue;
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            dispatch += dispatched;
            update += _view.StyleMilliseconds + _view.LayoutMilliseconds + _view.PaintMilliseconds + LastInstancesMilliseconds;
            present += shown;
            seen = _view.LayoutMilliseconds > 0 ? ViewChange.LaidOut : ViewChange.Repainted;
        }
        target.RemoveEventListener(UiEventType.Click, handler);
        Console.WriteLine($"{app}: click handler change on {ElementName(target)} over {changes} ({seen}): dispatch {dispatch / changes:F3} ms, update {update / changes:F3} ms, " +
            $"frame {present / changes:F3} ms, {allocated / changes} B allocated per click");

        static bool IsInside(Element e, Element ancestor)
        {
            for (ParentNode p = e.Parent; p != null; p = p.Parent)
            {
                if (p == ancestor)
                    return true;
            }
            return false;
        }
    }

    public static (int Width, int Height)? ParseSize(string text)
    {
        int x = text?.IndexOf('x') ?? -1;
        return x > 0 && int.TryParse(text.AsSpan(0, x), out int width) && int.TryParse(text.AsSpan(x + 1), out int height)
               && width is > 0 and <= 8192 && height is > 0 and <= 8192 ? (width, height) : null;
    }
}


/// <summary>
/// The page's input (Interaction-Plan.md U3.1), as the platform delivers it: pointer events go to the page's
/// <see cref="Interaction"/>, moves coalesced to the last of a batch, so hover and active styles follow them; clicks are
/// reported with the element they went to; the cursor's image follows the CSS <c>cursor</c> under the pointer.
/// </summary>
public sealed class UiInput : IUiInputSink
{
    private readonly string _app;
    private readonly UiPlatform _platform;
    private UiPage _page;
    private Interaction _interaction;
    private UiCursor? _cursor;
    private CursorImage _cursorImage;
    private (CursorList List, int Version, CursorImage Image) _resolvedCursor;     // resolved again only when either changed
    private (string Href, int Steps)? _navigation;
    private (int X, int Y)? _move;
    private UiKey? _historyKeyUp;                           // an Alt+arrow taken for the history: its key-up is the viewer's too
    private string _pendingFragment;
    private bool _textInput, _textTapped, _revealFocus;

    public UiInput(UiPage page, string app, UiPlatform platform)
    {
        (_app, _platform) = (app, platform);
        SetPage(page);
    }

    /// <summary>Input goes to <paramref name="page"/> from now on, with its fragment's element as <c>:target</c>.</summary>
    public void SetPage(UiPage page)
    {
        Detach();
        _page = page;
        page.Platform = _platform;
        _interaction = page.Interaction;
        _interaction.Dispatched += Report;
        _interaction.NavigationRequested += Navigate;
        _pendingFragment = page.Fragment;
        (_cursor, _cursorImage, _resolvedCursor) = (null, null, default);
    }

    /// <summary>Stops listening to the page's interaction, which outlives this input (the page is shown again after a device loss).</summary>
    public void Detach()
    {
        if (_interaction == null)
            return;
        _interaction.Dispatched -= Report;
        _interaction.NavigationRequested -= Navigate;
        _interaction = null;
    }

    private void Navigate(string href) => _navigation = (href, 0);

    /// <summary>The window's frame the app draws, which input reaches the page through; null when the system draws it.</summary>
    public UiWindowFrame Frame { get; set; }

    /// <summary>After a frame: a newly loaded page's fragment becomes its target, scrolled into view, now that it is laid out.</summary>
    public void Settle()
    {
        if (_pendingFragment == null)
            return;
        _interaction.SetTarget(_pendingFragment);
        _pendingFragment = null;
    }

    /// <summary>
    /// The documents behind and ahead, which Alt+Left and Alt+Right step through; null for none. Without a step that way
    /// the keys go to the page.
    /// </summary>
    public UiSession History { get; set; }

    /// <summary>A link followed (an href) or a step through the history (Alt+Left: -1, Alt+Right: +1) since the last call.</summary>
    public (string Href, int Steps)? TakeNavigation()
    {
        (string, int)? navigation = _navigation;
        _navigation = null;
        return navigation;
    }

    private bool _reportFailed;

    /// <remarks>Runs inside the dispatch of the platform's input: a failure here is the log's, never the app's, so it is caught and said once.</remarks>
    private void Report(UiEvent e)
    {
        _textTapped |= e.Type == UiEventType.Click && FocusedText;
        try
        {
            if (e.Type == UiEventType.Click)
                Console.WriteLine(System.FormattableString.Invariant($"{_app}: click {(e.Button == Interaction.PrimaryButton ? "Left" : e.Button.ToString())} at {e.X:0.##},{e.Y:0.##} on {_page.Name(e.Target)}"));
            else if (e.Type == UiEventType.Change && e.Target.Control is { } control)
                Console.WriteLine($"{_app}: change on {_page.Name(e.Target)}: {(control.IsText ? $"value '{control.Value}'" : control.Checked ? "checked" : "unchecked")}");
        }
        catch (Exception failure) when (!_reportFailed)
        {
            _reportFailed = true;
            Console.WriteLine($"{_app}: an input event could not be logged ({failure.GetType().Name}: {failure.Message}); no longer said");
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Waits up to <paramref name="milliseconds"/> for input and handles what came; false when the platform has nothing to wait on.</summary>
    public bool Process(int milliseconds)
    {
        bool waited = _platform.Wait(milliseconds, (IUiInputSink)Frame ?? this);
        FlushMove();
        UiCursor? edge = Frame?.Cursor;
        UiCursor cursor = edge ?? UiCursors.FromCss(_interaction.Cursor);
        CursorImage image = edge == null ? HostCursor() : null;
        if (image == CursorImage.Hidden)
            (image, cursor) = (null, UiCursor.None);
        if (cursor != _cursor || image != _cursorImage)
        {
            (_cursor, _cursorImage) = (cursor, image);
            if (image != null)
                _platform.SetCursor(image, cursor);
            else
                _platform.SetCursor(cursor);
        }
        bool text = FocusedText;
        if (text != _textInput || _textTapped)
        {
            _platform.SetTextInput(text, reshow: _textTapped);
            _revealFocus |= text;                               // an on-screen keyboard takes room: the control must stay in view
        }
        (_textInput, _textTapped) = (text, false);
        return waited;
    }

    /// <summary>The host's cursor image the hovered element's <c>cursor</c> names (Mirror-Plan.md N9); null for its keyword.</summary>
    private CursorImage HostCursor()
    {
        CursorList list = _interaction.CursorImages;
        if (list == null)
            return null;
        int version = _page.CursorImages.Version;
        if (list != _resolvedCursor.List || version != _resolvedCursor.Version)
            _resolvedCursor = (list, version, _page.CursorImages.Resolve(list));
        return _resolvedCursor.Image;
    }

    private bool FocusedText => _interaction.InnermostFocused is { IsDisabled: false, Control.IsText: true };

    /// <summary>
    /// After the page was laid out at a new size: the focused text control scrolled back into view if the size came with a
    /// keyboard (an on-screen one shrinks the window); whether anything was scrolled.
    /// </summary>
    public bool RevealFocus()
    {
        if (!_revealFocus || !FocusedText)
            return false;
        _revealFocus = false;
        Interaction focused = _interaction.FocusedInteraction;          // a frame's document's, when it holds the focus
        focused.ScrollIntoView(focused.Focused, start: false);
        return true;
    }

    private void FlushMove()
    {
        if (_move is { } move)
            _interaction.PointerMove(move.X, move.Y);
        _move = null;
    }

    void IUiInputSink.Taken(long timestamp)
    {
        if (OldestInput == 0)
            OldestInput = timestamp;                            // the input the next frame shows, for its latency
    }

    void IUiInputSink.PointerMove(int x, int y) => _move = (x, y);

    void IUiInputSink.PointerButton(int button, bool down, int x, int y, bool click)
    {
        FlushMove();
        if (down)
            _interaction.PointerDown(button, x, y);
        else
            _interaction.PointerUp(button, x, y, click);
    }

    void IUiInputSink.PointerTouch(bool touch)
    {
        FlushMove();
        _interaction.Touch = touch;
    }

    bool IUiInputSink.TouchPans(int x, int y, bool horizontally) => _interaction.TouchPans(x, y, horizontally);

    void IUiInputSink.PointerLeave()
    {
        _move = null;
        _interaction.PointerLeave();
    }

    void IUiInputSink.Wheel(int notchesX, int notchesY, int x, int y)
    {
        FlushMove();
        _interaction.Wheel(notchesX, notchesY, x, y);
    }

    void IUiInputSink.PointerCancel()
    {
        FlushMove();
        _interaction.PointerCancel();
    }

    void IUiInputSink.Pan(int pixelsX, int pixelsY, int x, int y)
    {
        FlushMove();
        _interaction.Pan(pixelsX, pixelsY, x, y);
    }

    void IUiInputSink.Key(UiKey key, UiModifiers modifiers, int text, bool down)
    {
        FlushMove();
        if (!down)
        {
            if (key == _historyKeyUp)
                _historyKeyUp = null;
            else
                _interaction.KeyUp(key, modifiers, text);
            return;
        }
        // The viewer's own keys (Interaction-Plan.md §4.5): back and forward through the history, where there is a step that way.
        int steps = key == UiKey.ArrowLeft ? -1 : 1;
        if (modifiers == UiModifiers.Alt && key is UiKey.ArrowLeft or UiKey.ArrowRight && History?.CanGo(steps) == true)
        {
            _navigation = (null, steps);
            _historyKeyUp = key;
            return;
        }
        _interaction.KeyDown(key, modifiers, text);
    }

    /// <summary>The timestamp (Stopwatch ticks) of the oldest input not yet shown in a frame; 0 when none.</summary>
    public long OldestInput { get; set; }

    /// <summary>The caret's blink: milliseconds until the page next changes by itself, or -1 when it does not.</summary>
    public int Tick() => _interaction.Tick();
}


/// <summary>
/// What frames cost (Interaction-Plan.md U3.7): the app thread's time from bringing the page up to date to the present
/// call's return, and for frames that showed input, the time from the oldest such input's timestamp (when the input service
/// took it) to that present. Kept in arrays made up front, so measuring allocates nothing; reported at the end.
/// </summary>
public sealed class FrameTimings
{
    private readonly double[] _frames = new double[8192], _inputs = new double[1024];
    private int _frameCount, _inputCount;

    public void Frame(long start, long presented, long input)
    {
        if (_frameCount < _frames.Length)
            _frames[_frameCount++] = Stopwatch.GetElapsedTime(start, presented).TotalMilliseconds;
        if (input != 0 && _inputCount < _inputs.Length)
            _inputs[_inputCount++] = Stopwatch.GetElapsedTime(input, presented).TotalMilliseconds;
    }

    public void Report(string app)
    {
        if (_frameCount > 0)
            Console.WriteLine($"{app}: frame on the app thread (update to presented): median {Percentile(_frames, _frameCount, 0.5):F3} ms, p90 {Percentile(_frames, _frameCount, 0.9):F3} ms over {_frameCount}");
        if (_inputCount > 0)
            Console.WriteLine($"{app}: input to presented: median {Percentile(_inputs, _inputCount, 0.5):F2} ms, max {Percentile(_inputs, _inputCount, 1):F2} ms over {_inputCount} (the display adds its present to shown)");
    }

    private static double Percentile(double[] values, int count, double p)
    {
        Array.Sort(values, 0, count);
        return values[Math.Min(count - 1, (int)(p * count))];
    }
}


/// <summary>
/// The viewer's documents (Interaction-Plan.md §4.5): the one shown, and the history behind and ahead of it. Links load
/// relative to the current document; a document that cannot be loaded is reported and nothing changes.
/// </summary>
public sealed class UiSession(UiPage first, string app)
{
    private readonly List<string> _back = new List<string>(), _forward = new List<string>();
    private UiPage _current = first;
    private string _currentUrl = first.Path;

    public UiPage Follow(string href)
    {
        string url = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_current.Path) ?? "/", Uri.UnescapeDataString(href)));
        UiPage next = Load(url);
        if (next == null)
            return null;
        _back.Add(_currentUrl);
        _forward.Clear();
        return Show(next, url);
    }

    /// <summary>Whether there is a document <paramref name="steps"/> away: back (-1) or forward (+1).</summary>
    public bool CanGo(int steps) => (steps < 0 ? _back : _forward).Count > 0;

    /// <summary>Back (-1) or forward (+1) through the history; null at its end.</summary>
    public UiPage Go(int steps)
    {
        List<string> from = steps < 0 ? _back : _forward, to = steps < 0 ? _forward : _back;
        if (from.Count == 0)
            return null;
        string url = from[^1];
        UiPage next = Load(url);
        if (next == null)
            return null;
        from.RemoveAt(from.Count - 1);
        to.Add(_currentUrl);
        return Show(next, url);
    }

    private UiPage Show(UiPage page, string url)
    {
        (_current, _currentUrl) = (page, url);
        return page;
    }

    private UiPage Load(string url)
    {
        int hash = url.IndexOf('#');
        string path = hash >= 0 ? url[..hash] : url, fragment = hash >= 0 ? url[(hash + 1)..] : null;
        if (!File.Exists(path))
        {
            Console.WriteLine($"{app}: no document {path}");
            return null;
        }
        long start = Stopwatch.GetTimestamp();
        var page = new UiPage(path, _current.Text, (GlyphCache)_current.Glyphs) { Fragment = fragment };
        foreach (Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{app}: {diagnostic}");
        Console.WriteLine($"{app}: loaded {url} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
        return page;
    }
}


/// <summary>What one frame cost on the app thread, in milliseconds (<see cref="UiPage.Presented"/>); layout 0 for a paint-only one.</summary>
public readonly record struct FrameCosts(double Style, double Layout, double Paint, double Instances, double Frame);
