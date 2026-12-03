using System.Diagnostics;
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
/// beyond the renderer, the host does natively: a click on a link within the app navigates in place, the page's title
/// becomes the window's, and an unhandled error shows <c>#blazor-error-ui</c>.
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

    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    private readonly UiRootComponents _roots;
    private readonly string _app, _hostPage, _hostPageMarkup;
    private readonly Action<UiEventArgs> _onClick;
    private Element _listened;
    private string _titleText;
    private bool _failed, _reloadReported, _disposed;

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
        _onClick = OnClick;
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
        Renderer.UiDispatcher.Queued = page.Wake;
        Renderer.Interaction = page.Interaction;
        Renderer.Window.Page = page;
        Mount(rendered);
        page.WantsFrame = _views != null ? () => Renderer.Window.FrameRequested || _views.WantsFrame : () => Renderer.Window.FrameRequested;
        page.BeforeFrame = Pump;
        page.WhileSuspended = Renderer.RunQueued;
        Page = page;
        Follow();
        return page;
    }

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
        NewDocument(out _, rendered, channel);
        Renderer.UiDispatcher.Queued = channel.Wake;            // RunMirrored's wait ends for work queued from other threads
        Mirror = Renderer.Mirror;
        Mount(rendered);
        Follow();
        Mirror.Flush();
        return Mirror;
    }

    /// <summary>The mirror of a headless app (<see cref="StartMirrored"/>); null for one in a window.</summary>
    public MirrorGuest Mirror { get; private set; }

    /// <summary>
    /// One step of a mirrored app: the host's messages (events dispatched on the app's elements), the components' queued
    /// work, the frame callbacks when the host showed a frame, then one batch of what changed. Whether anything was
    /// received or sent.
    /// </summary>
    public bool PumpMirrored()
    {
        int handled = Mirror.Receive();
        Renderer.RunQueued();
        Follow();
        if (Mirror.TakeFrameShown())
        {
            Renderer.JSRuntime.RunPending();
            Renderer.Pump();
        }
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
            Renderer = NewRenderer(document, channel);
            rendered.Add(Renderer.AddComponentAsync(whole.ComponentType, document, whole.Parameters));
            return document;
        }
        location = StaticWebAssets.Locate(_hostPage, Navigation.BaseUri);
        var diagnostics = new Diagnostics();
        document = MarkupParser.Parse(_hostPageMarkup ?? HostPage(location), Path.GetFileName(location), new AtomTable(), diagnostics);
        foreach (Diagnostic diagnostic in diagnostics)
            Console.WriteLine($"{_app}: {diagnostic}");
        if (document == null)
            throw new InvalidOperationException($"the host page {location} is not markup the engine reads (Design.md §3.5): {diagnostics[diagnostics.Count - 1]}");
        Renderer = NewRenderer(document, channel);
        return document;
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

    private DomRenderer NewRenderer(Document document, MirrorChannel channel)
    {
        var renderer = new DomRenderer(document, Services) { ResourceAssets = _resourceAssets };
        if (channel != null)
            renderer.Mirror = new MirrorGuest(document, channel);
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
    /// Before each frame (the page's <see cref="UiPage.BeforeFrame"/>): the components' queued work, the window's title from
    /// the page's, the link handling on the document's root element, a focus by selector that waited for the first frame,
    /// then the window's frame callbacks.
    /// </summary>
    public void Pump()
    {
        Renderer.RunQueued();
        Follow();
        Renderer.JSRuntime.RunPending();
        Renderer.Pump();
    }

    private void Follow()
    {
        Element root = Renderer.Document.DocumentElement;
        if (root != _listened)
        {
            _listened?.RemoveEventListener(UiEventType.Click, _onClick);
            root?.AddEventListener(UiEventType.Click, _onClick);
            if (Mirror != null)
                root?.SetAttribute("onclick", "");                     // the host sends clicks back for the links (Mirror-Plan.md N5)
            _listened = root;
        }
        FollowTitle(root);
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
    /// hides the error UI; on a link within the app's base it navigates in place (<see cref="UiNavigationManager"/>); a link
    /// elsewhere, or for another window, does nothing and is reported once. A component that prevented the click's default
    /// keeps it; a link to a fragment of the page is the engine's (<c>:target</c>, scrolled into view).
    /// </summary>
    private void OnClick(UiEventArgs e)
    {
        if (e.DefaultPrevented || ErrorUiClick(e))
            return;
        Element anchor = e.Target;
        while (anchor != null && !anchor.IsLink)
            anchor = anchor.Parent as Element;
        string href = anchor?.GetAttribute(KnownAtoms.Href);
        if (href == null || href.StartsWith('#'))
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
        Navigation.Navigate(absolute, null, intercepted: true);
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

    /// <summary>Once an error was shown, a click on its <c>.dismiss</c> hides it; its <c>.reload</c> cannot load the app again here and is reported once.</summary>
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
            else if (!_reloadReported)
            {
                _reloadReported = true;
                Console.WriteLine($"{_app}: the error UI's reload does nothing natively: restart the app (reported once)");
            }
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
        _views?.Dispose();
        _listened?.RemoveEventListener(UiEventType.Click, _onClick);
        _listened = null;
        if (Renderer != null)
            await Renderer.DisposeAsync();
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
