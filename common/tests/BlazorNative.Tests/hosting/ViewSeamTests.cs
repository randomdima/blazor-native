using System.Diagnostics;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using BlazorNative.Platform.Headless;
using BlazorNative.Tests.Components;
using BlazorNative.Text;

namespace BlazorNative.Tests;

/// <summary>
/// The view seam and the sample shell (Mirror-Plan.md N6, Embedding-Requirements.md ER8, ER15, ER17, ER18): stock apps
/// started by their own startup as views of 4-apps/shell's page, off screen; titles and icons from their heads, close from
/// either side, hidden views, the guest's resources through the resolver, and the signals that replaced polling (S101).
/// </summary>
[Collection(TextPorts.Collection)]
public class ViewSeamTests
{
    private const int Width = 1280, Height = 800;

    /// <summary>
    /// An app's main assembly in the build's output beside the tests' (build/bin/{Project}/{Configuration}/{TargetFramework}),
    /// in the folder of this machine's portable runtime for an app built by BlazorNative.Sdk (UiDemo since Hosting-Model-Plan HM8).
    /// </summary>
    internal static string Built(string project, string assembly)
    {
        string here = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string framework = Path.GetFileName(here), configuration = Path.GetFileName(Path.GetDirectoryName(here))!;
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string runtime = $"{os}-{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        string path = Repository.Path("build", "bin", project, configuration, framework, runtime, assembly + ".dll");
        if (!File.Exists(path))
            path = Repository.Path("build", "bin", project, configuration, framework, assembly + ".dll");
        Assert.True(File.Exists(path), $"{path} is not built");
        return path;
    }

    internal static BlazorNativeHost StartShell(Action<BlazorNativeHostBuilder> configure)
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        configure(builder);
        ShellStartup.Configure(builder);
        BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        return host;
    }

    /// <summary>A frame of the host's loop off screen: its pump, the views applied, the page brought up to date, the views told.</summary>
    internal static void Frame(BlazorNativeHost host)
    {
        host.Pump();
        UiPage page = host.Page;
        page.BeforeUpdate?.Invoke();
        page.Refresh();
        page.View.Update(Width, Height);
        page.AfterUpdate?.Invoke();
    }

    /// <summary>Host frames until <paramref name="done"/>, the guests running on their threads meanwhile.</summary>
    internal static void Until(BlazorNativeHost host, Func<bool> done, string what, int milliseconds = 20_000)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Frame(host);
            if (done())
                return;
            Assert.True(clock.ElapsedMilliseconds < milliseconds, $"timed out waiting for {what}");
            Thread.Sleep(5);
        }
    }

    /// <summary>Whether <paramref name="task"/> ends within 20 s: a guest's thread, a wait on another thread.</summary>
    internal static bool Ended(Task task) => ((IAsyncResult)task).AsyncWaitHandle.WaitOne(20_000);

    internal static BlazorNativeViews Views(BlazorNativeHost host) => host.Services.GetService(typeof(BlazorNativeViews)) as BlazorNativeViews;

    private static IEnumerable<Element> Class(Document document, string name)
        => Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass(name));

    private static IEnumerable<Element> Images(Document document)
        => Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.Tag == KnownAtoms.Img);

    private static string[] Tabs(BlazorNativeHost host) => [.. Class(host.Page.Document, "title").Select(e => e.TextContent)];

    /// <summary>A click on a nested element, through the host's interaction at the point the frame shows it.</summary>
    private static void Click(BlazorNativeHost host, UiView view, Element element)
    {
        Layout.LayoutRect frame = host.Page.View.Layout.BoxOf(view.Applier.Frame!), box = view.Applier.View!.Layout.BoxOf(element);
        int x = (frame.X + box.X + box.Width / 2) / 64, y = (frame.Y + box.Y + box.Height / 2) / 64;
        host.Page.Interaction.PointerMove(x, y);
        host.Page.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        host.Page.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
    }

    [Fact]
    public void UiDemoAndATemplateAppAreViewsOfTheShellTitledFromTheirHeadsAndClosedByTheHost()
    {
        using BlazorNativeHost host = StartShell(builder =>
        {
            builder.Configuration["Apps:uidemo"] = Built("UiDemo", "uidemo");
            builder.Configuration["Apps:counter"] = Built("Counter", "counter");
        });
        BlazorNativeViews views = Views(host);
        Until(host, () => views["uidemo"]?.Title != null && views["counter"]?.Title != null, "both views' titles");
        UiView uidemo = views["uidemo"], counter = views["counter"];

        // Titles from the guests' heads: the template's PageTitle, UiDemo's window title (document.title in a view). The
        // configuration lists the apps by name, so the template's tab is first and shown, UiDemo's hidden (display: none):
        // its guest is told, and its edits are still applied.
        Until(host, () => Tabs(host).SequenceEqual(["Counter: 0", "UI demo: Dashboard"]), "the tabs' titles");
        Assert.True(counter.Visible);
        Assert.False(uidemo.Visible);
        Assert.Contains("page-dashboard", FeedReplica.Describe(uidemo.Applier.Document));

        // The template's icon (its link rel="icon") reaches the host's tab through the guest's static web assets (ER18),
        // as its sheet and its image reach its view.
        Assert.Equal("/apps/counter/icon.svg", counter.Icon);
        Element icon = Class(host.Page.Document, "icon").Single();
        Until(host, () => host.Page.Images.TryGet(icon, out _, out _), "the tab's icon");
        Element button = Class(counter.Applier.Document, "primary").Single();
        Assert.Equal(0x2563EBFFu, button.Style!.BackgroundColor.Rgba);                  // wwwroot/app.css
        Element image = Images(counter.Applier.Document).Single();
        Until(host, () => counter.Applier.View!.Layout.Images!.TryGet(image, out _, out _), "the template's own image in its view");

        // A click in the view runs the guest's handler; its PageTitle comes back to the tab.
        Click(host, counter, button);
        Until(host, () => Tabs(host).Contains("Counter: 1"), "the new title");

        // The host's shortcuts are taken before the view, where the focus is: Ctrl+Tab shows UiDemo, Ctrl+Shift+Tab goes back.
        host.Page.Interaction.KeyDown(UiKey.Tab, UiModifiers.Control, 0);
        host.Page.Interaction.KeyUp(UiKey.Tab, UiModifiers.Control);
        Until(host, () => uidemo.Visible && !counter.Visible, "the second tab shown");
        host.Page.Interaction.KeyDown(UiKey.Tab, UiModifiers.Control | UiModifiers.Shift, 0);
        host.Page.Interaction.KeyUp(UiKey.Tab, UiModifiers.Control | UiModifiers.Shift);
        Until(host, () => counter.Visible && !uidemo.Visible, "the first tab shown again");
        Assert.Equal("Counter: 1", counter.Title);

        // Ctrl+W: the shown view closes from the host's side; its guest ends and its context unloads.
        host.Page.Interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'w');
        host.Page.Interaction.KeyUp(UiKey.Other, UiModifiers.Control);
        Until(host, () => views["counter"] == null && Tabs(host).SequenceEqual(["UI demo: Dashboard"]), "the tab closed");
        Assert.Equal(MirrorState.Closed, counter.State);
        Assert.True(Ended(counter.Unloaded!), "the guest's thread did not end, or its context did not unload");
        Until(host, () => uidemo.Visible, "the other tab shown");

        // The close button of the last tab: the shell has none open, and offers both apps again.
        Click(host, Class(host.Page.Document, "close").Single());
        Until(host, () => views.Views.Count == 0 && Class(host.Page.Document, "open").Count() == 2, "every tab closed");
        Assert.True(Ended(uidemo.Unloaded!));
    }

    private static void Click(BlazorNativeHost host, Element element)
    {
        Layout.LayoutRect box = host.Page.View.Layout.BoxOf(element);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        host.Page.Interaction.PointerMove(x, y);
        host.Page.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        host.Page.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
    }

    [Fact]
    public void AViewWakesForWorkQueuedFromAnotherThreadAndClosesItself()
    {
        using BlazorNativeHost host = StartShell(builder => builder.Views.Add("closer", _ =>
        {
            BlazorNativeHostBuilder guest = BlazorNativeHostBuilder.CreateDefault();
            guest.HostPageMarkup = "<!DOCTYPE html><html><head></head><body><div id=\"app\"></div></body></html>";
            guest.RootComponents.Add<ViewCloser>("#app");
            using BlazorNativeHost app = guest.Build();
            return app.Run();
        }));
        BlazorNativeViews views = Views(host);
        // The title after an await: its continuation is queued from a timer's thread and wakes the guest's loop, which no longer polls.
        Until(host, () => Tabs(host).SequenceEqual(["Closer: done"]), "the title set after an await");
        UiView closer = views["closer"];
        Assert.Equal(BlazorNativeHost.Origin + "apps/closer/", closer.Applier.Location);

        // UiWindow.Close in the guest: the view ends from its side and the tab goes.
        Click(host, closer, closer.Applier.Document.GetElementById("close")!);
        Until(host, () => views["closer"] == null && Tabs(host).Length == 0, "the view closed by its app");
        Assert.Equal(MirrorState.Ended, closer.State);
        Assert.Equal("the app closed its view", closer.Applier.EndReason);
        Assert.True(Ended(closer.Unloaded!));
    }

    [Fact]
    public void ABlazorViewSuppliesItsOwnFramesDocumentThroughItsWindowsMirror()
    {
        using BlazorNativeHost host = StartShell(builder => builder.Views.Add("framing", _ =>
        {
            BlazorNativeHostBuilder guest = BlazorNativeHostBuilder.CreateDefault();
            guest.HostPageMarkup = "<!DOCTYPE html><html><head></head><body><div id=\"app\"></div></body></html>";
            guest.RootComponents.Add<FramingView>("#app");
            using BlazorNativeHost app = guest.Build();
            return app.Run();
        }));
        BlazorNativeViews views = Views(host);
        Until(host, () => views["framing"]?.Applier.FrameDocuments.Count == 1, "the frame's document");
        UiView framing = views["framing"];
        MirrorApplier page = Assert.Single(framing.Applier.FrameDocuments);
        Until(host, () => page.View != null && framing.Applier.View.Frames.ViewOf(framing.Applier.Document.GetElementById("page")!) == page.View, "the frame showing it");
        Assert.Equal("Supplied", page.Document.GetElementById("supplied")!.TextContent);

        // A link followed in the frame reaches the view's resolver, on its thread, with the link's absolute URL.
        Element link = page.Document.GetElementById("link")!;
        Layout.LayoutRect frame = host.Page.View.Layout.BoxOf(framing.Applier.Frame!), box = page.View!.Layout.BoxOf(link);
        int x = (frame.X + box.X + box.Width / 2) / 64, y = (frame.Y + box.Y + box.Height / 2) / 64;
        host.Page.Interaction.PointerMove(x, y);
        host.Page.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        host.Page.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Until(host, () => framing.Applier.Document.GetElementById("asked")?.TextContent == "page:1 https://pages.test/next.html", "the link's URL at the resolver");
        Assert.Same(page, Assert.Single(framing.Applier.FrameDocuments));     // the same document: its lane kept
    }

    [Fact]
    public void AViewsFontsImagesAndIconComeFromItsOwnStaticWebAssets()
    {
        string root = Directory.CreateTempSubdirectory("bn-view-assets-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "wwwroot", "fonts"));
            File.Copy(Repository.ReferencePages("fa-solid-900.ttf"), Path.Combine(root, "wwwroot", "fonts", "icons.ttf"));
            File.WriteAllText(Path.Combine(root, "wwwroot", "app.css"),
                "@font-face { font-family: \"Icons\"; src: url(\"fonts/icons.ttf\") format(\"truetype\"); font-weight: 900; }\n.icon { font-family: \"Icons\"; font-weight: 900; font-size: 24px; }\n");
            File.WriteAllText(Path.Combine(root, "wwwroot", "mark.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 8 8\" width=\"8\" height=\"8\"><rect width=\"8\" height=\"8\" fill=\"#15803d\" /></svg>");
            using BlazorNativeHost host = StartShell(builder => builder.Views.Add("assets", _ =>
            {
                BlazorNativeHostBuilder guest = BlazorNativeHostBuilder.CreateDefault();
                guest.HostPageMarkup = """
                    <!DOCTYPE html>
                    <html><head><title>Own assets</title><link rel="stylesheet" href="app.css" /><link rel="icon" href="mark.svg" /></head>
                    <body><span class="icon">&#xf015;</span><img src="mark.svg" alt="" /></body></html>
                    """;
                using BlazorNativeHost app = guest.Build();
                return app.Run();
            }, appName: "assets", appDirectory: root));
            BlazorNativeViews views = Views(host);
            Until(host, () => Tabs(host).SequenceEqual(["Own assets"]), "the view's title");
            UiView view = views["assets"];
            Assert.Equal("/apps/assets/mark.svg", view.Icon);
            Element image = Images(view.Applier.Document).Single();
            Until(host, () => view.Applier.View!.Layout.Images!.TryGet(image, out _, out _), "the view's image");
            // Its @font-face face: the icon's glyph is the face's, not .notdef (no other face has it).
            Assert.IsType<FontScope>(view.Applier.View!.Layout.Text);
            Assert.NotEmpty(view.Applier.View.List.Glyphs);
            Assert.All(view.Applier.View.List.Glyphs, glyph => Assert.NotEqual(0, glyph.Glyph & 0xFFFF));
            Element icon = Class(host.Page.Document, "icon").Single();
            Until(host, () => host.Page.Images.TryGet(icon, out _, out _), "the tab's icon");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// An app on the DOM API that calls <see cref="UiHost.Run"/> itself (the C# samples' shape, Tech-Debt S103) runs as the
    /// view it was started as, with no window: its page mirrored, its listeners run by clicks in the view, its title and an
    /// image beside its page read by the host; closed from the host, its run returns.
    /// </summary>
    [Fact]
    public void AnAppOnTheDomApiRunsAsItsViewThroughUiHostRun()
    {
        string root = Directory.CreateTempSubdirectory("bn-view-dom-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "mark.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 8 8\" width=\"8\" height=\"8\"><rect width=\"8\" height=\"8\" fill=\"#15803d\" /></svg>");
            int code = -1;
            using BlazorNativeHost host = StartShell(builder => builder.Views.Add("dom", _ =>
            {
                var text = (TextPort)TextPorts.Vendored;
                var page = new UiPage(Path.Combine(root, "dom.html"), """
                    <!DOCTYPE html>
                    <html><head><title>Clicks: 0</title></head>
                    <body><button id="more">More</button><img src="mark.svg" alt="" /></body></html>
                    """, text, new GlyphCache(text));
                int clicks = 0;
                Element title = page.Document.DocumentElement!.FirstElementChild!.FirstElementChild!;
                page.Document.GetElementById("more")!.AddEventListener(UiEventType.Click, _ => title.TextContent = $"Clicks: {++clicks}");
                return code = UiHost.Run("dom", page);
            }));
            BlazorNativeViews views = Views(host);
            Until(host, () => Tabs(host).SequenceEqual(["Clicks: 0"]), "the DOM app's title in its tab");
            UiView view = views["dom"];
            Assert.Equal(BlazorNativeHost.Origin + "apps/dom/", view.Applier.Location);
            Element image = Images(view.Applier.Document).Single();
            Until(host, () => view.Applier.View!.Layout.Images!.TryGet(image, out _, out _), "the image beside its page");

            Click(host, view, view.Applier.Document.GetElementById("more")!);
            Until(host, () => Tabs(host).SequenceEqual(["Clicks: 1"]), "its listener's new title");

            view.Close();
            Assert.True(Ended(view.Unloaded!), "the DOM app's run did not return when its view closed");
            Assert.Equal(0, code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A guest loaded by path whose host page's <c>&lt;base href&gt;</c> is not <c>/</c> (Tech-Debt S103) has its static
    /// web assets read by the host under that base, where the guest resolves them: UiDemo published with
    /// <c>&lt;base href="/sub/"&gt;</c> gets its own sheet at <c>/apps/uidemo/sub/uidemo.css</c>.
    /// </summary>
    [Fact]
    public void AGuestLoadedByPathHasItsAssetsReadUnderItsHostPagesBase()
    {
        string built = Path.GetDirectoryName(Built("UiDemo", "uidemo"))!;
        string root = Directory.CreateTempSubdirectory("bn-view-base-").FullName;
        try
        {
            // Published, as a publish lays it out: the app's wwwroot beside it, no development manifest.
            foreach (string file in Directory.EnumerateFiles(built, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(built, file);
                if (relative.StartsWith("uidemo.staticwebassets.", StringComparison.Ordinal))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, relative))!);
                File.Copy(file, Path.Combine(root, relative));
            }
            string source = Repository.Path("4-apps", "uidemo", "UiDemo", "wwwroot"), web = Path.Combine(root, "wwwroot");
            Directory.CreateDirectory(web);
            foreach (string sheet in (string[])["uidemo.css", "pointer-zones.css"])
                File.Copy(Path.Combine(source, sheet), Path.Combine(web, sheet), overwrite: true);
            File.WriteAllText(Path.Combine(web, "index.html"), File.ReadAllText(Path.Combine(source, "index.html")).Replace("<base href=\"/\" />", "<base href=\"/sub/\" />"));

            using BlazorNativeHost host = StartShell(builder => builder.Configuration["Apps:uidemo"] = Path.Combine(root, "uidemo.dll"));
            BlazorNativeViews views = Views(host);
            Until(host, () => views["uidemo"]?.Applier.View != null, "the view");
            UiView view = views["uidemo"];
            Assert.Equal(BlazorNativeHost.Origin + "apps/uidemo/sub/", view.Applier.Location);
            Element body = view.Applier.Document.DocumentElement!.FirstElementChild!.NextElementSibling!;
            Assert.Equal(KnownAtoms.Body, body.Tag);
            Until(host, () => body.Style?.BackgroundColor.Rgba == 0xEEF1F6FFu, "uidemo.css read under the base");
            view.Close();
            Assert.True(Ended(view.Unloaded!));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The settings sample (a DOM-API app without the components) loaded by path, in a context of its own: its engine's
    /// own seat runs it as the view, and a click in the view runs its listener.
    /// </summary>
    [Fact]
    public void TheDomApiSampleLoadedByPathRunsAsAView()
    {
        using BlazorNativeHost host = StartShell(builder => builder.Configuration["Apps:settings"] = Built("Settings", "settings"));
        BlazorNativeViews views = Views(host);
        Until(host, () => views["settings"]?.Applier.Document.GetElementById("larger") != null && views["settings"].Applier.View != null, "the settings view");
        UiView view = views["settings"];
        Click(host, view, view.Applier.Document.GetElementById("larger")!);
        Until(host, () => view.Applier.Document.GetElementById("size")!.TextContent == "18", "the size its listener set");
        view.Close();
        Assert.True(Ended(view.Unloaded!), "the guest's thread did not end, or its context did not unload");
    }

    /// <summary>
    /// A frame's <c>src</c> below <c>/apps/{name}/</c> (Tech-Debt S103) opens the view at that route, and is followed both
    /// ways while it is open: the guest navigating is what the host sees (<see cref="UiView.Url"/>), its own links and
    /// history its own; the host naming another route has the guest go there. A view's <c>&lt;base href="/"&gt;</c> is its
    /// own root.
    /// </summary>
    [Fact]
    public void AViewOpensAtItsFramesRouteAndFollowsItBothWays()
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.HostPageMarkup = """
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } iframe { display: block; border: 0; width: 800px; height: 600px; }</style></head>
            <body><iframe id="view" src="/apps/routes/counter"></iframe></body></html>
            """;
        builder.Views.Add("routes", _ =>
        {
            BlazorNativeHostBuilder guest = BlazorNativeHostBuilder.CreateDefault();
            guest.HostPageMarkup = """
                <!DOCTYPE html>
                <html><head><base href="/" /><style>#blazor-error-ui { display: none; }</style></head>
                <body><div id="app"></div></body></html>
                """;
            guest.RootComponents.Add<HostedRoutes>("#app");
            guest.RootComponents.Add<Microsoft.AspNetCore.Components.Web.HeadOutlet>("head::after");
            using BlazorNativeHost app = guest.Build();
            return app.Run();
        });
        using BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        BlazorNativeViews views = Views(host);
        const string Routes = BlazorNativeHost.Origin + "apps/routes/";
        Until(host, () => views["routes"] is { } opened && opened.Url == Routes + "counter" && opened.Applier.Document?.GetElementById("counter") != null
            && opened.Applier.View != null, "the view at its frame's route");
        UiView view = views["routes"];
        Assert.Equal(Routes, view.Applier.Location);
        Assert.Equal("Counter", view.Title);
        Element frame = host.Page.Document.GetElementById("view")!;
        DocumentView shown = host.Page.View.Frames.ViewOf(frame);

        // The guest follows a link of its own: the host sees where it is; its frame neither loads the link nor changes its src.
        Click(host, view, view.Applier.Document.GetElementById("nav-weather")!);
        Until(host, () => view.Url == Routes + "weather" && view.Applier.Document.GetElementById("forecast") != null, "the guest's navigation");
        Assert.Same(shown, host.Page.View.Frames.ViewOf(frame));
        Assert.Equal("/apps/routes/counter", frame.GetAttribute("src"));

        // Back and forward in the view, by the host's keys (FocusOnNavigate put the focus in it) and a mouse's buttons over it.
        Until(host, () => host.Page.Interaction.InnermostFocused?.Document == view.Applier.Document, "the focus in the view");
        host.Page.Interaction.KeyDown(UiKey.ArrowLeft, UiModifiers.Alt);
        host.Page.Interaction.KeyUp(UiKey.ArrowLeft, UiModifiers.Alt);
        Until(host, () => view.Url == Routes + "counter", "back by Alt+Left");
        host.Page.Interaction.PointerMove(400, 300);
        host.Page.Interaction.PointerDown(4, 400, 300);
        host.Page.Interaction.PointerUp(4, 400, 300);
        Until(host, () => view.Url == Routes + "weather", "forward by the mouse's button");

        // The host's frame names another route under the view: the guest goes there, in the same view.
        frame.SetAttribute("src", "/apps/routes/");
        Until(host, () => view.Url == Routes && view.Applier.Document.GetElementById("home") != null, "the frame's new route");
        Assert.Same(shown, host.Page.View.Frames.ViewOf(frame));
    }

    /// <summary>
    /// A guest sending garbage and one ending at once, each in a plain <c>iframe</c> of the host's page (Tech-Debt W55, W56;
    /// os.net's Desktop-Plan DN2, DN3): the first's view is closed and reported, never the host; both are forgotten and
    /// started once, not again by their frames at every frame; the first opens again when the host asks.
    /// </summary>
    [Fact]
    public void GarbageOrAnEndClosesAViewOnceWhichOpensAgainOnlyWhenAsked()
    {
        int bad = 0, quitter = 0;
        byte[] garbage = [.. "BNMR"u8, 4, 0, (byte)MirrorMessage.Batch, 0, 1, 0, 200];
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.HostPageMarkup = """<!DOCTYPE html><html><head></head><body><iframe src="/apps/bad/"></iframe><iframe src="/apps/quitter/"></iframe></body></html>""";
        builder.Views.Add("bad", _ =>
        {
            Interlocked.Increment(ref bad);
            UiViewConnection.Current!.Channel.Send(garbage);
            return 0;
        });
        builder.Views.Add("quitter", _ =>
        {
            Interlocked.Increment(ref quitter);
            return 0;
        });
        using BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        BlazorNativeViews views = Views(host);
        var seen = new List<UiView>();
        views.Changed += view =>
        {
            if (!seen.Contains(view))
                seen.Add(view);
        };
        Until(host, () => seen.Count >= 2 && views.Views.Count == 0, "both views opened and gone");
        UiView first = seen.First(view => view.Name == "bad");
        Assert.Equal(MirrorState.Closed, first.State);
        Assert.Equal("a batch was refused: a batch holds an unknown record (200)", first.Applier.EndReason);
        Assert.True(Ended(first.Unloaded!), "the refused view's guest did not end");
        for (int i = 0; i < 50; i++)
        {
            Frame(host);
            Thread.Sleep(2);
        }
        Assert.Equal((1, 1), (Volatile.Read(ref bad), Volatile.Read(ref quitter)));
        Assert.Null(views["bad"]);

        UiView again = views.Open("bad");
        Assert.NotSame(first, again);
        Until(host, () => again.State != MirrorState.Open, "the view opened again and refused again");
        Assert.Equal(2, Volatile.Read(ref bad));
    }

    /// <summary>
    /// An app whose startup fails, added by its startup or loaded by path (its load failing before any engine type exists
    /// in its context), that fails while its view runs, or that returns a code without a view: its view's end reason says
    /// so and why, not only the console (Tech-Debt W61, os.net's desktop).
    /// </summary>
    [Fact]
    public void AnAppThatFailsAtStartSaysWhyInItsViewsEndReason()
    {
        string root = Directory.CreateTempSubdirectory("bn-view-broken-").FullName;
        try
        {
            string broken = Path.Combine(root, "broken.dll");
            File.WriteAllBytes(broken, [.. "not an assembly"u8]);
            BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
            builder.Views.Add("thrower", _ => throw new PlatformNotSupportedException("no display here"));
            builder.Views.Add("coder", _ => 3);
            builder.Views.Add("broken", broken);
            var text = (TextPort)TextPorts.Vendored;
            builder.Views.Add("running", _ =>
            {
                var page = new UiPage(Path.Combine(root, "running.html"), "<!DOCTYPE html><html><head></head><body></body></html>", text, new GlyphCache(text))
                {
                    WantsFrame = () => throw new InvalidOperationException("lost its state\nat a second line"),
                };
                return UiHost.Run("running", page);
            });
            using BlazorNativeHost host = builder.Build();
            host.Start(text, new GlyphCache(text));
            BlazorNativeViews views = Views(host);
            UiView thrower = views.Open("thrower"), coder = views.Open("coder"), loaded = views.Open("broken"), running = views.Open("running");
            Until(host, () => views.Views.Count == 0, "the four views ended");

            Assert.Equal(MirrorState.Ended, thrower.State);
            Assert.Equal("the app failed: PlatformNotSupportedException: no display here", thrower.Applier.EndReason);
            Assert.Equal("the app ended with code 3", coder.Applier.EndReason);
            Assert.Equal(MirrorState.Ended, loaded.State);
            Assert.StartsWith("the app failed: BadImageFormatException: ", loaded.Applier.EndReason);
            Assert.DoesNotContain("\n", loaded.Applier.EndReason);
            // Failed while mirrored: its reason goes before its mirror's own close, and only its message's first line.
            Assert.Equal("the app failed: InvalidOperationException: lost its state", running.Applier.EndReason);
            Assert.True(Ended(loaded.Unloaded!), "the broken app's context did not unload");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ArrivalsAndWakesEndTheWaitsThatReplacedPolling()
    {
        (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
        using var arrived = new ManualResetEventSlim();
        using (host.OnArrival(arrived.Set))
        {
            guest.Send("BNMR\u0002\0\u0004\0\u0001"u8);
            Assert.True(arrived.Wait(5_000), "the host was not told of the guest's message");
            arrived.Reset();
            guest.Close();
            Assert.True(arrived.Wait(5_000), "the host was not told of the guest's close");
        }

        var waiting = Task.Run(() => host.Wait(Timeout.Infinite));
        Thread.Sleep(20);
        host.Wake();
        Assert.True(Ended(waiting), "a wake did not end the channel's wait");

        using var platform = new HeadlessPlatform();
        var clock = Stopwatch.StartNew();
        var idle = Task.Run(() => platform.Idle(30_000, platform.Stopping));
        Thread.Sleep(20);
        platform.Wake();
        Assert.True(Ended(idle), "a wake did not end the host's idle wait");
        Assert.True(clock.ElapsedMilliseconds < 10_000);
    }
}
