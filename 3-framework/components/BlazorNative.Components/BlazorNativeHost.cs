using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using BlazorNative.Parsing;
using BlazorNative.Text;

namespace BlazorNative.Components;

/// <summary>
/// A native Blazor app built by <see cref="BlazorNativeHostBuilder"/>: its page with the root components mounted, Blazor's
/// hosting services, and <see cref="UiHost"/>'s loop (Hosting-Model-Plan.md HM2). What blazor.web.js does in a browser
/// beyond the renderer, and what the browser does around it, the host does natively: a click on a link within the app
/// navigates in place, Alt+Left and Alt+Right and a mouse's back and forward buttons step through the history, the page's
/// title becomes the window's, an unhandled error shows <c>#blazor-error-ui</c>, and a forced load or the error UI's
/// Reload loads the app again: its root components removed and rendered anew in a new scope.
/// </summary>
/// <remarks>
/// <para>
/// The window's title is the text of the head's last <c>title</c>, where HTML takes the first: in a browser
/// <c>HeadOutlet</c> removes the host page's own title through Blazor's script, which does not run here, and puts the
/// page's after it.
/// </para>
/// <para>Used on the UI thread only; <see cref="Run"/> runs on the thread that calls it until the window closes.</para>
/// </remarks>
public sealed class BlazorNativeHost : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// The one origin of every native app on a machine (Hosting-Model-Plan.md §4): an app's base is its root, and apps shown
    /// in another's page live under <c>/apps/{name}/</c> (Mirror-Plan.md). https, because <c>HttpClient</c> takes no other
    /// scheme for a base address; under <c>.invalid</c> (RFC 6761), so a request that escapes the app's own handler fails
    /// at name resolution instead of reaching a host.
    /// </summary>
    public const string Origin = "https://blazor-native.invalid/";

    private const string ErrorUiId = "blazor-error-ui";

    /// <summary>The DOM's buttons a browser steps back and forward by.</summary>
    private const int BackButton = 3, ForwardButton = 4;

    private readonly ServiceProvider _provider;
    private AsyncServiceScope _scope;
    private readonly UiRootComponents _roots;
    private readonly string _app, _hostPage;
    private string _hostPageMarkup;
    private readonly Action<UiEventArgs> _onClick, _onKeyDown, _onPointerUp;
    private Element _listened;
    private string _titleText;
    private bool _failed, _disposed;
    private (string Uri, string State)? _load;
    private MirrorChannel _channel;

    private readonly UiViewConnection _view;
    private readonly BlazorNativeViews _views;

    internal BlazorNativeHost(ServiceProvider provider, IConfiguration configuration, UiNavigationManager navigation, UiRootComponents roots, string app,
        string hostPage, string hostPageMarkup, StaticWebAssets assets, UiViewConnection view, BlazorNativeViews views)
    {
        (_view, _views) = (view, views);
        _provider = provider;
        // The app's one scope, as a WebAssembly app's or a Blazor Server circuit's: scoped services live as long as the app.
        _scope = provider.CreateAsyncScope();
        Configuration = configuration;
        Navigation = navigation;
        StaticWebAssets = assets;
        (_roots, _app, _hostPage, _hostPageMarkup) = (roots, app, hostPage, hostPageMarkup);
        (_onClick, _onKeyDown, _onPointerUp) = (OnClick, OnKeyDown, OnPointerUp);
        navigation.Loading = Load;
        navigation.RefreshesInPlace = roots.Document != null;
        if (assets.Labels.Count > 0)
            _resourceAssets = new ResourceAssetCollection([.. assets.Labels.Select(asset => new ResourceAsset(asset.Route,
                [new ResourceAssetProperty("label", asset.Label), new ResourceAssetProperty("integrity", asset.Integrity ?? "")]))]);
    }

    private readonly ResourceAssetCollection _resourceAssets;

    /// <summary>What URLs on the app's base resolve to: the page's resources, <c>@Assets[...]</c>, the app's <c>HttpClient</c>s.</summary>
    public StaticWebAssets StaticWebAssets { get; }

    /// <summary>The app's services, from its scope.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    public IConfiguration Configuration { get; }

    public UiNavigationManager Navigation { get; }

    /// <summary>The renderer of the root components, once started.</summary>
    public DomRenderer Renderer { get; private set; }

    /// <summary>The page, once started.</summary>
    public UiPage Page { get; private set; }

    /// <summary>
    /// Runs the app in a window until it is closed, or for <paramref name="seconds"/> when above 0; returns the exit code
    /// (<see cref="UiHost.Run"/>'s: 3 without a display or Vulkan).
    /// </summary>
    public int Run(int seconds = 0)
    {
        if (_view != null)
            return RunAsView(seconds);
        UiStartup.Mark("runtime");
        UiSystemCheck.Begin();
        (TextPort text, GlyphCache glyphs) = UiHost.LoadText();
        UiStartup.Mark("fonts");
        long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        UiPage page = Start(text, glyphs);
        foreach (Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{_app}: {diagnostic}");
        Console.WriteLine($"{_app}: page and first render {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024} KiB allocated");
        UiStartup.Mark("components");
        try
        {
            return UiHost.Run(_app, page, seconds);
        }
        finally
        {
            Dispose();
        }
    }

    /// <summary>
    /// The app as the view its builder was given (Mirror-Plan.md N6): its static web assets registered with the host, then
    /// headless over the view's channel until either side closes it, or for <paramref name="seconds"/> when above 0.
    /// </summary>
    private int RunAsView(int seconds)
    {
        _view.Register(StaticWebAssets);
        Console.WriteLine($"{_app}: a view at {_view.BaseAddress}, no window");
        using var timeout = seconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds)) : null;
        RunMirrored(_view.Channel, timeout?.Token ?? default);
        return 0;
    }

    /// <summary><see cref="Run"/> until the window is closed, its exit code the process's: <c>await builder.Build().RunAsync()</c>, as WebAssembly's.</summary>
    public Task RunAsync()
    {
        Environment.ExitCode = Run();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Builds the page and mounts the root components into it, without a window (<see cref="Run"/> shows it). A component
    /// rendering the whole document renders first, and the page takes its stylesheets from what that render put in the head;
    /// else the host page is read, and the components are mounted into it by selector.
    /// </summary>
    public UiPage Start(TextPort text, GlyphCache glyphs)
    {
        if (Page != null || Mirror != null)
            throw new InvalidOperationException("the host has started");
        var rendered = new List<Task>();
        Document document = NewDocument(out string location, rendered, channel: null);
        var page = new UiPage(location, document, _views?.Resources(StaticWebAssets) ?? StaticWebAssets, text, glyphs);
        _views?.Attach(page, text);
        Page = page;
        Wire();
        Mount(rendered);
        page.WantsFrame = _views != null ? () => Renderer.Window.FrameRequested || _load != null || _views.WantsFrame : () => Renderer.Window.FrameRequested || _load != null;
        page.BeforeFrame = Pump;
        page.WhileSuspended = () =>
        {
            _views?.Take();
            Renderer.RunQueued();
        };
        Follow();
        AttachCompanions(page);
        return page;
    }

    /// <summary>
    /// The variable that turns the web mirror on for an app whose startup does not register it (Web-Mirror-Plan.md WM1):
    /// <c>on</c>, a port, or <c>address:port</c> to serve on. Its assembly must be beside the app (BlazorNative.Sdk references it).
    /// </summary>
    public const string WebMirrorVariable = "BLAZOR_NATIVE_WEB_MIRROR";

    private readonly List<IUiPageCompanion> _ownCompanions = new List<IUiPageCompanion>();

    /// <summary>
    /// The app's <see cref="IUiPageCompanion"/> services attached to the page, and the web mirror when
    /// <see cref="WebMirrorVariable"/> asks for it and the app registered none.
    /// </summary>
    private void AttachCompanions(UiPage page)
    {
        // The address bar's URL, a fragment link's included, as the history's entries hold it.
        var app = new UiAppPage(_app, page, StaticWebAssets, () => Navigation.Address)
        {
            HostPage = _roots.Document == null ? _hostPageMarkup : null,
            HostPageUrl = _roots.Document == null ? HostPageLocation : null,
            MarkEvents = MarkEvents,
            Navigate = NavigateFromViewer,
            Views = _views?.Mirror,
            HistoryIndex = () => Navigation.HistoryIndex,
            Navigating = () => Navigation.Navigating,
        };
        var companions = new List<IUiPageCompanion>(_provider.GetServices<IUiPageCompanion>());
        if (WebMirrorAsked(Environment.GetEnvironmentVariable(WebMirrorVariable)))
        {
            Type type = WebMirrorType();
            if (type == null)
                Console.WriteLine($"{_app}: {WebMirrorVariable} is set, but the web mirror (BlazorNative.WebMirror) is not beside the app");
            else if (!companions.Any(companion => companion.GetType() == type))
            {
                var mirror = (IUiPageCompanion)Activator.CreateInstance(type);
                _ownCompanions.Add(mirror);
                companions.Add(mirror);
            }
        }
        foreach (IUiPageCompanion companion in companions)
            companion.Attach(app);
    }

    private bool _eventsMarked;

    /// <summary>The document's event attributes written from now on, the root's click among them (<see cref="Listen"/>), for a companion that mirrors it.</summary>
    private void MarkEvents()
    {
        _eventsMarked = true;
        Renderer.MarksEvents = true;
        _listened?.SetAttribute("onclick", "");
    }

    /// <summary>
    /// A viewer's history step or address (Web-Mirror-Plan.md WM3): Back or Forward when the entry that way has that URL,
    /// else a navigation there; one outside the app's base is dropped. Run at once, so the viewer's next batch says where
    /// the app is.
    /// </summary>
    private void NavigateFromViewer(string url)
    {
        if (url == null || !Navigation.IsWithinBase(url))
            return;
        IReadOnlyList<string> history = Navigation.History;
        int at = Navigation.HistoryIndex;
        if (at > 0 && history[at - 1] == url)
            Navigation.Go(-1);
        else if (at + 1 < history.Count && history[at + 1] == url)
            Navigation.Go(1);
        else if (url != Navigation.Address)
            Navigation.NavigateTo(url);
        Renderer.RunQueued();
    }

    internal static bool WebMirrorAsked(string value)
        => value is { Length: > 0 } && value.Trim().ToLowerInvariant() is not ("0" or "off" or "false" or "no");

    /// <summary>The web mirror's type when its assembly is beside the app; a constant name, so trimming keeps it where it is referenced.</summary>
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    private static Type WebMirrorType() => Type.GetType("BlazorNative.WebMirror.WebMirrorService, BlazorNative.WebMirror", throwOnError: false);

    /// <summary>
    /// Starts the app headless, as a view another app's page shows (Mirror-Plan.md N5): the root components render into a
    /// private document that is never styled or laid out, and <see cref="Mirror"/> sends its changes over
    /// <paramref name="channel"/> and dispatches the host's events on its elements. <see cref="PumpMirrored"/> runs it, on
    /// the thread that called this.
    /// </summary>
    public MirrorGuest StartMirrored(MirrorChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (Page != null || Mirror != null)
            throw new InvalidOperationException("the host has started");
        var rendered = new List<Task>();
        _channel = channel;
        NewDocument(out _, rendered, channel);
        Mirror.NavigationRequested += url => Navigation.NavigateTo(url);
        Wire();
        Mount(rendered);
        Follow();
        Mirror.SetLocation(Navigation.Address, Navigation.BaseUri);
        Mirror.Flush();
        return Mirror;
    }

    /// <summary>The mirror of a headless app (<see cref="StartMirrored"/>); null for one in a window.</summary>
    public MirrorGuest Mirror { get; private set; }

    /// <summary>
    /// One step of a mirrored app: the host's messages (events dispatched on the app's elements), the components' queued
    /// work, a load of the app asked for, the frame callbacks when the host showed a frame, then one batch of what changed,
    /// with where its navigation is. Whether anything was received or sent.
    /// </summary>
    public bool PumpMirrored()
    {
        int handled = Mirror.Receive();
        Renderer.RunQueued();
        LoadIfAsked();
        Follow();
        if (Mirror.TakeFrameShown())
        {
            Renderer.JSRuntime.RunPending();
            Renderer.Pump();
        }
        Mirror.SetLocation(Navigation.Address, Navigation.BaseUri);
        bool sent = Mirror.Flush(wantsFrame: Renderer.Window.FrameRequested);
        return handled > 0 || sent;
    }

    /// <summary>
    /// Runs a mirrored app on the calling thread until its view is closed, by the host or the app
    /// (<see cref="UiWindow.Close"/>), or <paramref name="stop"/> is cancelled: <see cref="PumpMirrored"/> whenever the host
    /// sends something or work is queued for the components from another thread, which signal the channel's wait; an idle
    /// guest does not wake. Then the mirror closes and the app is disposed.
    /// </summary>
    public void RunMirrored(MirrorChannel channel, CancellationToken stop = default)
    {
        try
        {
            StartMirrored(channel);
            using CancellationTokenRegistration stopping = stop.Register(channel.Wake);
            while (!Mirror.Closed && !stop.IsCancellationRequested)
            {
                PumpMirrored();
                if (!Mirror.Closed)
                    channel.Wait(Timeout.Infinite);
            }
        }
        catch (Exception e)
        {
            MirrorGuest.Close(channel, MirrorGuest.FailedReason(e));    // before the mirror's own close says only that it closed
            throw;
        }
        finally
        {
            Mirror?.Dispose();
            channel.Close();
            Dispose();
        }
    }

    /// <summary>
    /// The document the root components render into, with its renderer (and its mirror over <paramref name="channel"/>,
    /// subscribed before any render): empty for a component that renders the whole document, which renders here; else the
    /// host page.
    /// </summary>
    private Document NewDocument(out string location, List<Task> rendered, MirrorChannel channel)
    {
        Document document;
        if (_roots.Document is { } whole)
        {
            location = Navigation.BaseUri;
            document = new Document(new AtomTable());
            if (channel != null)
                Mirror = new MirrorGuest(document, channel);
            Renderer = NewRenderer(document);
            rendered.Add(Renderer.AddComponentAsync(whole.ComponentType, document, whole.Parameters));
            return document;
        }
        location = HostPageLocation;
        document = ParseHostPage(location, new AtomTable());
        if (channel != null)
            Mirror = new MirrorGuest(document, channel);
        Renderer = NewRenderer(document);
        return document;
    }

    private string HostPageLocation => StaticWebAssets.Locate(_hostPage, Navigation.BaseUri);

    /// <summary>The host page parsed with <paramref name="atoms"/>, its diagnostics printed: read through the static web assets once, then kept for a load again.</summary>
    private Document ParseHostPage(string location, AtomTable atoms)
    {
        _hostPageMarkup ??= HostPage(location);
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(_hostPageMarkup, Path.GetFileName(location), atoms, diagnostics);
        foreach (Diagnostic diagnostic in diagnostics)
            Console.WriteLine($"{_app}: {diagnostic}");
        return document ?? throw new InvalidOperationException($"the host page {location} is not markup the engine reads (Design.md §3.5): {diagnostics[diagnostics.Count - 1]}");
    }

    /// <summary>The renderer's ties to the page or the view: its queued work wakes the loop; in a window, its interaction and window.</summary>
    private void Wire()
    {
        if (Page != null)
        {
            Renderer.UiDispatcher.Queued = Page.Wake;
            Renderer.Interaction = Page.Interaction;
            Renderer.Window.Page = Page;
        }
        else
            Renderer.UiDispatcher.Queued = _channel.Wake;       // RunMirrored's wait ends for work queued from other threads
    }

    /// <summary>Mounts the root components by selector, then reports any first render that failed.</summary>
    private void Mount(List<Task> rendered)
    {
        foreach (UiRootComponent root in _roots)
        {
            if (Mount(root) is { } task)
                rendered.Add(task);
        }
        foreach (Task task in rendered)
        {
            if (task.IsFaulted)
            {
                Console.WriteLine($"{_app}: a root component's first render failed: {task.Exception.InnerException}");
                OnUnhandledException(task.Exception.InnerException);
            }
        }
    }

    private DomRenderer NewRenderer(Document document)
    {
        var renderer = new DomRenderer(document, Services) { ResourceAssets = _resourceAssets, Mirror = Mirror, MarksEvents = _eventsMarked };
        renderer.UnhandledException += OnUnhandledException;
        Navigation.Attach(renderer);
        return renderer;
    }

    /// <summary>The host page read through the static web assets: the build's copy, its placeholders filled (Hosting-Model-Plan.md §9, HM1).</summary>
    private string HostPage(string location)
    {
        try
        {
            string markup = Encoding.UTF8.GetString(StaticWebAssets.Load(location, null));
            return markup.StartsWith('﻿') ? markup[1..] : markup;
        }
        catch (IOException e)
        {
            Console.WriteLine($"{_app}: no host page: {e.Message}: the root components have an empty page");
            return "<!DOCTYPE html><html><head></head><body></body></html>";
        }
    }

    /// <summary>Renders <paramref name="root"/> into the first element its selector matches; null, reported, when none does.</summary>
    private Task Mount(UiRootComponent root)
    {
        const string After = "::after";
        string selector = root.Selector;
        bool append = selector.EndsWith(After, StringComparison.Ordinal);
        Element container = UiQuery.First(Renderer.Document, append ? selector[..^After.Length] : selector);
        if (container == null)
        {
            Console.WriteLine($"{_app}: no element matches '{root.Selector}': {root.ComponentType.Name} is not rendered");
            return null;
        }
        if (!append)
        {
            while (container.FirstChild != null)
                container.RemoveChild(container.FirstChild);
        }
        return Renderer.AddComponentAsync(root.ComponentType, container, root.Parameters);
    }

    /// <summary>
    /// Before each frame (the page's <see cref="UiPage.BeforeFrame"/>): the components' queued work, a load of the app asked
    /// for (<see cref="UiNavigationManager"/>), the window's title from the page's, the listeners on the document's root
    /// element, a focus by selector that waited for the first frame, then the window's frame callbacks. What the host's
    /// views' guests sent is taken first, as on a suspended pass, so a minimised host, which draws nothing, bounds it too.
    /// </summary>
    public void Pump()
    {
        _views?.Take();
        Renderer.RunQueued();
        LoadIfAsked();
        Follow();
        Renderer.JSRuntime.RunPending();
        Renderer.Pump();
    }

    private void Follow()
    {
        Element root = Renderer.Document.DocumentElement;
        if (root != _listened)
        {
            Listen(_listened, false);
            Listen(root, true);
            _listened = root;
        }
        FollowTitle(root);
    }

    /// <summary>
    /// The listeners blazor.web.js and the browser have on the document, on its root element: a link's click, and the
    /// history's keys and buttons. A mirrored root says so in its attributes, so the host sends those events back
    /// (Mirror-Plan.md N5); a window's mirrored to browsers, only the click.
    /// </summary>
    private void Listen(Element root, bool on)
    {
        if (root == null)
            return;
        if (!on)
        {
            root.RemoveEventListener(UiEventType.Click, _onClick);
            root.RemoveEventListener(UiEventType.KeyDown, _onKeyDown);
            root.RemoveEventListener(UiEventType.PointerUp, _onPointerUp);
            return;
        }
        root.AddEventListener(UiEventType.Click, _onClick);
        root.AddEventListener(UiEventType.KeyDown, _onKeyDown);
        root.AddEventListener(UiEventType.PointerUp, _onPointerUp);
        if (Mirror != null || _eventsMarked)
            root.SetAttribute("onclick", "");
        // A browser takes its history's keys and buttons itself, and says so by popstate (Web-Mirror-Plan.md WM3).
        if (Mirror != null)
        {
            root.SetAttribute("onkeydown", "");
            root.SetAttribute("onpointerup", "");
        }
    }

    /// <summary>The window's title from the head's last <c>title</c> (the class's remarks say why the last), when its text changed.</summary>
    private void FollowTitle(Element root)
    {
        Element title = null;
        for (Element head = root?.FirstElementChild; head != null; head = head.NextElementSibling)
        {
            if (head.Tag != KnownAtoms.Head)
                continue;
            for (Element e = head.FirstElementChild; e != null; e = e.NextElementSibling)
            {
                if (e.Tag == KnownAtoms.Title)
                    title = e;
            }
            break;
        }
        if (title == null)
            return;
        string text = title.FirstChild is TextNode { NextSibling: null } only ? only.Data : title.TextContent;
        if (text == _titleText)
            return;
        _titleText = text;
        Renderer.Window.Title = StripAndCollapse(text);
    }

    /// <summary>HTML's <c>document.title</c>: ASCII whitespace stripped at the ends and collapsed to a space within.</summary>
    private static string StripAndCollapse(string text)
    {
        var collapsed = new StringBuilder(text.Length);
        foreach (string word in text.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries))
            collapsed.Append(collapsed.Length > 0 ? " " : "").Append(word);
        return collapsed.ToString();
    }

    /// <summary>
    /// A click that reached the document's root, as blazor.web.js's listener on the document: on the error UI's dismiss it
    /// hides the error UI, on its Reload it loads the app again; on a link within the app's base it navigates in place
    /// (<see cref="UiNavigationManager"/>: one to a fragment of the page adds an entry and targets its element), its URL
    /// resolved against the base as the browser resolves it against the document's; a link elsewhere, or for another
    /// window, does nothing and is reported once. A component that prevented the click's default keeps it.
    /// </summary>
    private void OnClick(UiEventArgs e)
    {
        if (e.DefaultPrevented || ErrorUiClick(e))
            return;
        Element anchor = e.Target;
        while (anchor != null && !anchor.IsLink)
            anchor = anchor.Parent as Element;
        string href = anchor?.GetAttribute(KnownAtoms.Href);
        if (href == null)
            return;
        // Never the engine's own following, which loads a file as the document (htmlview's).
        e.PreventDefault();
        if (!Uri.TryCreate(new Uri(Navigation.BaseUri), href, out Uri resolved))
        {
            Navigation.ReportUnopened(href, "is not a URL");
            return;
        }
        string absolute = resolved.AbsoluteUri;
        if (anchor.GetAttribute("target") is { Length: > 0 } target && target != "_self" || anchor.GetAttribute("download") != null
            || e.Button != Interaction.PrimaryButton || e.Modifiers != UiModifiers.None)
        {
            Navigation.ReportUnopened(absolute, "is for another window or a download");
            return;
        }
        if (!Navigation.IsWithinBase(absolute))
        {
            Navigation.ReportUnopened(absolute);
            return;
        }
        Navigation.Follow(absolute);
    }

    /// <summary>The browser's back and forward keys (Alt+Left, Alt+Right), where the page did not prevent them and the history goes that way.</summary>
    private void OnKeyDown(UiEventArgs e)
    {
        if (e.DefaultPrevented || e.Modifiers != UiModifiers.Alt || e.Key is not (UiKey.ArrowLeft or UiKey.ArrowRight))
            return;
        int steps = e.Key == UiKey.ArrowLeft ? -1 : 1;
        if (!Navigation.CanGo(steps))
            return;
        e.PreventDefault();
        Navigation.Go(steps);
    }

    /// <summary>A mouse's back and forward buttons on their release, as Chromium steps there, where the page did not prevent it.</summary>
    private void OnPointerUp(UiEventArgs e)
    {
        if (!e.DefaultPrevented && e.Button is BackButton or ForwardButton)
            Navigation.Go(e.Button == BackButton ? -1 : 1);
    }

    /// <summary>
    /// blazor.web.js's error UI: <c>#blazor-error-ui</c> shown (its inline <c>display</c> set to <c>block</c>) when an error
    /// is not handled. The components keep running, as WebAssembly's do.
    /// </summary>
    private void OnUnhandledException(Exception exception)
    {
        _failed = true;
        if (Renderer?.Document.GetElementById(ErrorUiId) is { } errorUi)
            SetDisplay(errorUi, "block");
    }

    /// <summary>Once an error was shown, a click on its <c>.dismiss</c> hides it; one on its <c>.reload</c> loads the app again, as <c>location.reload()</c>.</summary>
    private bool ErrorUiClick(UiEventArgs e)
    {
        if (!_failed || Renderer.Document.GetElementById(ErrorUiId) is not { } errorUi)
            return false;
        for (Element element = e.Target; element != null && element != errorUi; element = element.Parent as Element)
        {
            if (!element.HasClass("dismiss") && !element.HasClass("reload"))
                continue;
            if (!IsInside(element, errorUi))
                return false;
            e.PreventDefault();
            if (element.HasClass("dismiss"))
                SetDisplay(errorUi, "none");
            else
                Navigation.Reload();
            return true;
        }
        return false;

        static bool IsInside(Element element, Element ancestor)
        {
            for (ParentNode p = element.Parent; p != null; p = p.Parent)
            {
                if (p == ancestor)
                    return true;
            }
            return false;
        }
    }

    /// <summary>The navigation's ask to load the app again (<see cref="UiNavigationManager.Loading"/>): done before the next frame or pump, out of any event's dispatch.</summary>
    private void Load(string uri, string state)
    {
        _load = (uri, state);
        if (Page != null)
            Page.Wake();
        else
            _channel?.Wake();
    }

    /// <summary>
    /// The app loaded again, as a browser loads the page again: its root components removed with their renderer and their
    /// scope's services, the document emptied and built again (the host page parsed again, or the whole document rendered
    /// anew) in the same page or view, and the root components rendered in a new scope at the location asked for. An app
    /// that failed starts again; singletons stay, as they are the process's natively.
    /// </summary>
    private void LoadIfAsked()
    {
        if (_load is not { } load)
            return;
        _load = null;
        Console.WriteLine($"{_app}: loaded again at {load.Uri}");
        DomRenderer old = Renderer;
        Document document = old.Document;
        old.Dispose();
        old.Window.Detach();
        old.JSRuntime.Detach();
        _scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _scope = _provider.CreateAsyncScope();
        while (document.FirstChild != null)
            document.RemoveChild(document.FirstChild);
        Navigation.Restart(load.Uri, load.State);
        Renderer = NewRenderer(document);
        Wire();
        var rendered = new List<Task>();
        if (_roots.Document is { } whole)
            rendered.Add(Renderer.AddComponentAsync(whole.ComponentType, document, whole.Parameters));
        else
            Copy(ParseHostPage(HostPageLocation, document.Atoms), document, document);
        (_failed, _titleText) = (false, null);
        Mount(rendered);
        Follow();
    }

    /// <summary><paramref name="from"/>'s children copied into <paramref name="to"/>, made by <paramref name="document"/>, whose atoms they were parsed with.</summary>
    private static void Copy(ParentNode from, ParentNode to, Document document)
    {
        for (Node child = from.FirstChild; child != null; child = child.NextSibling)
        {
            switch (child)
            {
                case Element element:
                {
                    Element copy = document.CreateElement(element.Tag);
                    for (int i = 0; i < element.AttributeCount; i++)
                        copy.SetAttribute(element.AttributeName(i), element.AttributeValue(i));
                    to.AppendChild(copy);
                    Copy(element, copy, document);
                    break;
                }
                case TextNode text:
                    to.AppendChild(document.CreateText(text.Data));
                    break;
                case Comment comment:
                    to.AppendChild(document.CreateComment(comment.Data));
                    break;
            }
        }
    }

    /// <summary>Sets the element's inline <c>display</c>, as the CSSOM's <c>style.display = …</c>: its other declarations kept.</summary>
    internal static void SetDisplay(Element element, string display)
    {
        var style = new StringBuilder();
        foreach (string declaration in (element.GetAttribute(KnownAtoms.Style) ?? "").Split(';'))
        {
            ReadOnlySpan<char> trimmed = declaration.AsSpan().Trim();
            int colon = trimmed.IndexOf(':');
            if (trimmed.IsEmpty || (colon > 0 && trimmed[..colon].Trim().Equals("display", StringComparison.OrdinalIgnoreCase)))
                continue;
            style.Append(trimmed).Append("; ");
        }
        element.SetAttribute(KnownAtoms.Style, style.Append("display: ").Append(display).ToString());
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (IUiPageCompanion companion in _ownCompanions)
            companion.Dispose();
        _views?.Dispose();
        Listen(_listened, false);
        _listened = null;
        if (Renderer != null)
            await Renderer.DisposeAsync();
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
