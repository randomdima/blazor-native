using System.Security.Claims;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Tests.Components;
using BlazorNative.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace BlazorNative.Tests;

/// <summary>
/// Blazor's hosting services natively (Hosting-Model-Plan.md HM2): a stock app's router, links, head, render modes, JS calls,
/// error UI and authorization, in both template shapes, off screen at 800×600.
/// </summary>
[Collection(TextPorts.Collection)]
#pragma warning disable BL0016 // the test calls the runtime to see what it answers
public class HostingModelTests
{
    /// <summary>The WebAssembly template's index.html, its loading circle left out (Tech-Debt E14) and its stylesheets inline.</summary>
    private const string HostPage = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <title>Hosted</title>
            <base href="/" />
            <style>#blazor-error-ui { display: none; }</style>
            <script type="importmap"></script>
        </head>
        <body>
            <div id="app"><div class="loading-progress-text">Loading</div></div>
            <script src="_framework/blazor.webassembly.js"></script>
        </body>
        </html>
        """;

    private const int Width = 800, Height = 600;

    private static BlazorNativeHost Start(Action<BlazorNativeHostBuilder> configure = null)
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.HostPageMarkup = HostPage;
        builder.RootComponents.Add<HostedRoutes>("#app");
        builder.RootComponents.Add<HeadOutlet>("head::after");
        configure?.Invoke(builder);
        BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        FirstFrames(host);
        return host;
    }

    /// <summary>The window's first frame, then a pass of its loop.</summary>
    private static void FirstFrames(BlazorNativeHost host)
    {
        host.Page.View.Update(Width, Height);
        Frame(host);
    }

    /// <summary>What the host does before a frame, then the page brought up to date.</summary>
    private static void Frame(BlazorNativeHost host)
    {
        host.Pump();
        host.Page.View.Update(Width, Height);
    }

    private static Element Id(BlazorNativeHost host, string id) => host.Page.Document.GetElementById(id);

    private static void Click(BlazorNativeHost host, Element element)
    {
        Frame(host);
        Layout.LayoutRect box = host.Page.View.Layout.BoxOf(element);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        host.Page.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        host.Page.Interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Frame(host);
    }

    private static void Navigate(BlazorNativeHost host, string uri)
    {
        host.Renderer.Dispatcher.InvokeAsync(() => host.Navigation.NavigateTo(uri)).GetAwaiter().GetResult();
        Frame(host);
    }

    /// <summary>Pumps as the host's loop would until <paramref name="done"/>, for work that continues off the UI thread.</summary>
    private static void PumpUntil(BlazorNativeHost host, Func<bool> done)
    {
        for (int i = 0; i < 400 && !done(); i++)
        {
            Thread.Sleep(5);
            Frame(host);
        }
        Assert.True(done());
    }

    private static bool Shown(Element element) => element.Style is { } style && style.Display.Keyword != Css.CssKeywords.None;

    [Fact]
    public void AnAppStartsAtItsBaseOnTheFixedOrigin()
    {
        using BlazorNativeHost host = Start();
        Assert.Equal("https://blazor-native.invalid/", host.Navigation.BaseUri);
        Assert.Equal(host.Navigation.BaseUri, host.Navigation.Uri);
        Assert.Equal("Hello, world!", Id(host, "home").TextContent);
        Assert.Null(host.Page.Document.GetElementById("app")!.FirstElementChild!.GetAttribute("class"));      // the loading text replaced
        Assert.Equal("Home", host.Renderer.Window.Title);                         // HeadOutlet's title, after the host page's own
        Assert.True(Id(host, "nav-home").HasClass("active"));
        Assert.Same(Id(host, "home"), host.Page.Interaction.Focused);             // FocusOnNavigate at the start, once laid out
        Assert.Equal("https://blazor-native.invalid/", host.Services.GetRequiredService<BlazorNativeHostEnvironment>().BaseAddress);
    }

    /// <summary>
    /// What the host does before each frame allocates nothing while nothing happens: a focus by selector's lambda made its
    /// closure at every pass (an idle page's 102 KiB in 20 s of jsfiddle, Jsfiddle-Plan JF6).
    /// </summary>
    [Fact]
    public void AnIdleHostsPumpAllocatesNothing()
    {
        using BlazorNativeHost host = Start();
        for (int i = 0; i < 10; i++)
            Frame(host);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            host.Pump();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>A start route (BLAZOR_NATIVE_START, Tech-Debt W31) is where the router starts, as a browser's address would be; one leaving the app is not.</summary>
    [Fact]
    public void AnAppStartsAtTheRouteItIsGiven()
    {
        using (BlazorNativeHost host = Start(builder => builder.StartPath = "/counter"))
        {
            Assert.Equal("https://blazor-native.invalid/counter", host.Navigation.Uri);
            Assert.Equal("Counter", Id(host, "counter").TextContent);
            Assert.Equal("Counter", host.Renderer.Window.Title);
            Assert.True(Id(host, "nav-counter").HasClass("active"));
        }
        using (BlazorNativeHost host = Start(builder => builder.StartPath = "https://example.com/counter"))
        {
            Assert.Equal(host.Navigation.BaseUri, host.Navigation.Uri);
            Assert.Equal("Hello, world!", Id(host, "home").TextContent);
        }
    }

    [Fact]
    public void ALinkWithinTheAppNavigatesInPlaceAndFocusesTheHeading()
    {
        using BlazorNativeHost host = Start();
        var followed = new List<string>();
        host.Page.Interaction.NavigationRequested += followed.Add;
        Click(host, Id(host, "nav-counter"));
        Assert.Equal("https://blazor-native.invalid/counter", host.Navigation.Uri);
        Assert.Empty(followed);                                                   // not the engine's viewer, which loads files
        Assert.Equal("Counter", Id(host, "counter").TextContent);
        Assert.Equal("Counter", host.Renderer.Window.Title);
        Assert.True(Id(host, "nav-counter").HasClass("active"));
        Assert.False(Id(host, "nav-home").HasClass("active"));
        Element heading = Id(host, "counter");
        Assert.Same(heading, host.Page.Interaction.Focused);                      // FocusOnNavigate, by selector
        Assert.Equal("-1", heading.GetAttribute("tabindex"));
    }

    [Fact]
    public void LinksLeavingTheAppDoNothing()
    {
        using BlazorNativeHost host = Start();
        var followed = new List<string>();
        host.Page.Interaction.NavigationRequested += followed.Add;
        Click(host, Id(host, "external"));
        Click(host, Id(host, "blank"));
        Assert.Equal(host.Navigation.BaseUri, host.Navigation.Uri);
        Assert.Empty(followed);
        Assert.NotNull(Id(host, "home"));
    }

    [Fact]
    public void AFragmentLinkTargetsItsElement()
    {
        using BlazorNativeHost host = Start();
        Click(host, Id(host, "fragment"));
        Assert.Same(Id(host, "end"), host.Page.Interaction.Target);
        Assert.Equal(host.Navigation.BaseUri, host.Navigation.Uri);
    }

    [Fact]
    public void AComponentWithARenderModeIsInteractive()
    {
        using BlazorNativeHost host = Start();
        Navigate(host, "counter");
        Click(host, Id(host, "increment"));
        Click(host, Id(host, "increment"));
        Assert.Equal("Current count: 2", Id(host, "count").TextContent);
    }

    [Fact]
    public void ANavigationLockHoldsALinkWithinTheApp()
    {
        using BlazorNativeHost host = Start();
        Navigate(host, "locked");
        Click(host, Id(host, "nav-counter"));
        Assert.Equal("https://blazor-native.invalid/locked", host.Navigation.Uri);
        Assert.NotNull(Id(host, "locked"));
        Assert.False(Shown(Id(host, "blazor-error-ui")));
    }

    [Fact]
    public void AStreamRenderedPageFinishesThroughThePump()
    {
        using BlazorNativeHost host = Start();
        Navigate(host, "weather");
        Assert.Equal("Loading...", Id(host, "forecast").TextContent);
        PumpUntil(host, () => Id(host, "forecast").TextContent == "Mild");
        Assert.Equal("Weather", host.Renderer.Window.Title);
    }

    [Fact]
    public void AnUnknownRouteShowsTheNotFoundPage()
    {
        using BlazorNativeHost host = Start();
        Navigate(host, "nowhere");
        Assert.Equal("Not Found", Id(host, "not-found").TextContent);
        Assert.Equal("https://blazor-native.invalid/nowhere", host.Navigation.Uri);
    }

    [Fact]
    public async Task AnUnknownJSCallCompletesWithItsDefault()
    {
        using BlazorNativeHost host = Start();
        IJSRuntime js = host.Services.GetRequiredService<IJSRuntime>();
        Assert.Null(await js.InvokeAsync<string>("prompt", "name?"));
        Assert.Equal(0, await js.InvokeAsync<int>("localStorage.length"));
        IJSObjectReference module = await js.InvokeAsync<IJSObjectReference>("import", "./app.js");
        await module.InvokeVoidAsync("start");
        var runtime = (UiJSRuntime)js;
        Assert.Contains("prompt", runtime.Unanswered);
        Assert.Contains("import: start", runtime.Unanswered);
        Assert.Contains("Blazor._internal.PageTitle.getAndRemoveExistingTitle", runtime.Unanswered);   // HeadOutlet's, completed
        Assert.DoesNotContain("Blazor._internal.domWrapper.focusBySelector", runtime.Unanswered);
    }

    [Fact]
    public void AnUnhandledErrorShowsTheErrorUi()
    {
        using BlazorNativeHost host = Start();
        Element errorUi = Id(host, "blazor-error-ui");
        Assert.False(Shown(errorUi));
        Navigate(host, "broken");
        Click(host, Id(host, "fail"));
        Assert.True(Shown(errorUi));
        Assert.Equal("color: red; display: block", errorUi.GetAttribute("style"));
        Click(host, Id(host, "dismiss"));
        Assert.False(Shown(errorUi));
        Click(host, Id(host, "nav-counter"));                                     // the app goes on, as WebAssembly's does
        Assert.NotNull(Id(host, "counter"));
    }

    private static void Key(BlazorNativeHost host, UiKey key, UiModifiers modifiers)
    {
        host.Page.Interaction.KeyDown(key, modifiers);
        host.Page.Interaction.KeyUp(key, modifiers);
        Frame(host);
    }

    private static void Button(BlazorNativeHost host, int button)
    {
        host.Page.Interaction.PointerDown(button, 400, 500);
        host.Page.Interaction.PointerUp(button, 400, 500);
        Frame(host);
    }

    private static void NavigateTo(BlazorNativeHost host, string uri, NavigationOptions options)
    {
        OnUi(host, () => host.Navigation.NavigateTo(uri, options));
        Frame(host);
    }

    /// <summary>Runs <paramref name="action"/> as the components' own work, on the UI thread under the dispatcher.</summary>
    private static void OnUi(BlazorNativeHost host, Action action) => host.Renderer.Dispatcher.InvokeAsync(action).GetAwaiter().GetResult();

    private const string Base = "https://blazor-native.invalid/";

    /// <summary>
    /// Back and forward (Tech-Debt W30) through the host's keys and a mouse's buttons, as a browser's: Alt+Left and Alt+Right,
    /// buttons 3 and 4 on their release; LocationChanged says intercepted, as Blazor's popstate handler does; at the
    /// history's end the key is the page's.
    /// </summary>
    [Fact]
    public void BackAndForwardStepThroughTheHistoryByKeysAndButtons()
    {
        using BlazorNativeHost host = Start();
        var changes = new List<(string Uri, bool Intercepted)>();
        host.Navigation.LocationChanged += (_, e) => changes.Add((e.Location, e.IsNavigationIntercepted));
        Click(host, Id(host, "nav-counter"));
        Click(host, Id(host, "nav-weather"));
        Assert.Equal([Base, Base + "counter", Base + "weather"], host.Navigation.History);
        Assert.Equal(2, host.Navigation.HistoryIndex);

        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal(Base + "counter", host.Navigation.Uri);
        Assert.Equal("Counter", Id(host, "counter").TextContent);
        Button(host, 3);
        Assert.Equal(Base, host.Navigation.Uri);
        Assert.Equal("Hello, world!", Id(host, "home").TextContent);
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);                              // the history's start: nothing
        Assert.Equal(Base, host.Navigation.Uri);
        Key(host, UiKey.ArrowRight, UiModifiers.Alt);
        Button(host, 4);
        Assert.Equal(Base + "weather", host.Navigation.Uri);
        Assert.Equal(2, host.Navigation.HistoryIndex);
        Assert.All(changes, change => Assert.True(change.Intercepted));
        Assert.Equal([Base + "counter", Base + "weather", Base + "counter", Base, Base + "counter", Base + "weather"], changes.Select(change => change.Uri));

        // A new navigation drops what was ahead.
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Click(host, Id(host, "nav-home"));
        Assert.Equal([Base, Base + "counter", Base], host.Navigation.History);
        Assert.False(host.Navigation.CanGo(1));
    }

    /// <summary>
    /// As Blazor WebAssembly's: NavigateTo returns before the location changes, which then changes with
    /// <see cref="NavigationManager.LocationChanged"/> raised after <see cref="NavigationManager.Uri"/> is set; each entry
    /// keeps its <see cref="NavigationManager.HistoryEntryState"/>, and a replacing navigation keeps what is ahead.
    /// </summary>
    [Fact]
    public void NavigationByCodeChangesTheLocationLaterAndEachEntryKeepsItsState()
    {
        using BlazorNativeHost host = Start();
        string seenInEvent = null;
        host.Navigation.LocationChanged += (_, e) => seenInEvent = $"{host.Navigation.Uri} {host.Navigation.HistoryEntryState} {e.HistoryEntryState}";
        string during = null;
        OnUi(host, () =>
        {
            host.Navigation.NavigateTo("counter", new NavigationOptions { HistoryEntryState = "a" });
            during = host.Navigation.Uri;
        });
        Assert.Equal(Base, during);
        Assert.Null(seenInEvent);
        Frame(host);
        Assert.Equal($"{Base}counter a a", seenInEvent);

        NavigateTo(host, "weather", new NavigationOptions { HistoryEntryState = "b" });
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal("a", host.Navigation.HistoryEntryState);
        NavigateTo(host, "secret", new NavigationOptions { HistoryEntryState = "c", ReplaceHistoryEntry = true });
        Assert.Equal([Base, Base + "secret", Base + "weather"], host.Navigation.History);
        Key(host, UiKey.ArrowRight, UiModifiers.Alt);
        Assert.Equal(Base + "weather", host.Navigation.Uri);
        Assert.Equal("b", host.Navigation.HistoryEntryState);
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal("c", host.Navigation.HistoryEntryState);
    }

    /// <summary>
    /// The document's scroll position across navigations (Tech-Debt W30), as Blazor WebAssembly's script with Chromium's
    /// <c>history.scrollRestoration</c> <c>auto</c> (probed on the template made long, Engineering-Notes.md): a new entry at
    /// another path starts at the top, or at its fragment's element; a query alone or a replacement of the same path keeps
    /// the position; back and forward restore each entry's, a fragment's entry too; a forced load starts at the top.
    /// </summary>
    [Fact]
    public void NavigationsScrollToTheTopOrTheFragmentAndTheHistoryRestoresEachEntrysPosition()
    {
        using BlazorNativeHost host = Start(builder => builder.HostPageMarkup = HostPage.Replace("<style>", "<style>article { padding-bottom: 3000px; } "));
        Element root = host.Page.Document.DocumentElement;
        int ScrollY() => host.Page.View.Scroll.Offset(root).Y;
        void ScrollTo(int y)
        {
            host.Page.View.Scroll.ScrollTo(root, 0, y);
            Frame(host);
            Assert.Equal(y, ScrollY());
        }

        ScrollTo(1000);
        NavigateTo(host, "weather", new NavigationOptions());
        PumpUntil(host, () => Id(host, "forecast")?.TextContent == "Mild");
        Assert.Equal(0, ScrollY());
        ScrollTo(500);
        NavigateTo(host, "weather?day=2", new NavigationOptions());
        Assert.Equal(500, ScrollY());
        NavigateTo(host, "weather?day=3", new NavigationOptions { ReplaceHistoryEntry = true });
        Assert.Equal(500, ScrollY());

        int EndY() => Math.Min(host.Page.View.Layout.BoxOf(Id(host, "end")).Y / 64, host.Page.View.Scroll.Range(root).Y);
        NavigateTo(host, "counter#end", new NavigationOptions());                 // another path with a fragment: its element
        Assert.True(EndY() > 1000);
        Assert.Equal(EndY(), ScrollY());
        ScrollTo(200);

        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal(Base + "weather?day=3", host.Navigation.Uri);
        Assert.Equal(500, ScrollY());
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal(Base + "weather", host.Navigation.Uri);
        Assert.Equal(500, ScrollY());
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal(Base, host.Navigation.Uri);
        Assert.Equal(1000, ScrollY());
        for (int i = 0; i < 3; i++)
            Key(host, UiKey.ArrowRight, UiModifiers.Alt);
        Assert.Equal(Base + "counter#end", host.Navigation.Uri);
        Assert.Equal(200, ScrollY());                                             // the entry's position, not its fragment's

        NavigateTo(host, "#end", new NavigationOptions());                        // a fragment of another page (the base's): its element
        Assert.Equal(EndY(), ScrollY());

        NavigateTo(host, "counter", new NavigationOptions { ForceLoad = true });
        Assert.Equal(0, host.Page.View.Scroll.Offset(host.Page.Document.DocumentElement).Y);
    }

    /// <summary>Location-changing handlers (NavigationLock's) hold back and forward too, told the target's state and that it was not intercepted.</summary>
    [Fact]
    public void LocationChangingHandlersHoldBackAndForward()
    {
        using BlazorNativeHost host = Start();
        NavigateTo(host, "counter", new NavigationOptions { HistoryEntryState = "kept" });
        Click(host, Id(host, "nav-weather"));
        var asked = new List<(string Target, string State, bool Intercepted)>();
        bool hold = true;
        using IDisposable handler = host.Navigation.RegisterLocationChangingHandler(context =>
        {
            asked.Add((context.TargetLocation, context.HistoryEntryState, context.IsNavigationIntercepted));
            if (hold)
                context.PreventNavigation();
            return ValueTask.CompletedTask;
        });
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal(Base + "weather", host.Navigation.Uri);
        Assert.Equal(2, host.Navigation.HistoryIndex);
        hold = false;
        Button(host, 3);
        Assert.Equal(Base + "counter", host.Navigation.Uri);
        NavigateTo(host, "secret", new NavigationOptions());                     // as WebAssembly's: the URL as the caller gave it
        Assert.Equal([(Base + "counter", "kept", false), (Base + "counter", "kept", false), ("secret", null, false)], asked);
    }

    /// <summary>
    /// A forced load (Tech-Debt W30) renders the root components anew in a new scope at its URL, in a new history entry
    /// (the same URL's own); back to an entry of the earlier load loads the app again there.
    /// </summary>
    [Fact]
    public void AForcedLoadRendersTheAppAgainInANewScope()
    {
        using BlazorNativeHost host = Start(builder => builder.Services.AddSingleton<HostedFragile.Switch>().AddScoped<HostedFragile.Scoped>());
        Navigate(host, "counter");
        Click(host, Id(host, "increment"));
        Assert.Equal("Current count: 1", Id(host, "count").TextContent);
        Guid first = host.Services.GetRequiredService<HostedFragile.Scoped>().Id;
        Element app = Id(host, "app");

        NavigateTo(host, "counter", new NavigationOptions { ForceLoad = true });
        Assert.Equal("Current count: 0", Id(host, "count").TextContent);
        Assert.NotSame(app, Id(host, "app"));                                     // the host page built again
        Assert.NotEqual(first, host.Services.GetRequiredService<HostedFragile.Scoped>().Id);
        Assert.Equal([Base, Base + "counter"], host.Navigation.History);         // the URL it was at: its entry replaced
        Assert.Equal("Counter", host.Renderer.Window.Title);

        NavigateTo(host, "fragile", new NavigationOptions { ForceLoad = true });
        Click(host, Id(host, "nav-counter"));
        Assert.Equal([Base, Base + "counter", Base + "fragile", Base + "counter"], host.Navigation.History);
        Guid third = host.Services.GetRequiredService<HostedFragile.Scoped>().Id;
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);                              // the same load's entry: in place
        Assert.Equal(third.ToString(), Id(host, "load").TextContent);
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);                              // the second load's: loaded again
        Assert.Equal("Current count: 0", Id(host, "count").TextContent);
        Assert.NotEqual(third, host.Services.GetRequiredService<HostedFragile.Scoped>().Id);
        Key(host, UiKey.ArrowLeft, UiModifiers.Alt);
        Assert.Equal("Hello, world!", Id(host, "home").TextContent);
        Assert.Equal(0, host.Navigation.HistoryIndex);
        Assert.Equal(4, host.Navigation.History.Count);
    }

    /// <summary>An app that failed as it started starts again from the error UI's Reload, as a browser's location.reload().</summary>
    [Fact]
    public void TheErrorUisReloadStartsAFailedAppAgain()
    {
        var failing = new HostedFragile.Switch { Fail = true };
        using BlazorNativeHost host = Start(builder => builder.Services.AddSingleton(failing).AddScoped<HostedFragile.Scoped>());
        Navigate(host, "fragile");
        Element errorUi = Id(host, "blazor-error-ui");
        Assert.True(Shown(errorUi));
        Assert.Null(Id(host, "fragile"));

        failing.Fail = false;
        Click(host, errorUi.FirstElementChild!);                                  // its Reload
        Assert.Equal("Recovered", Id(host, "fragile").TextContent);
        Assert.False(Shown(Id(host, "blazor-error-ui")));
        Assert.Equal(Base + "fragile", host.Navigation.Uri);
        Assert.Equal([Base, Base + "fragile"], host.Navigation.History);
        Click(host, Id(host, "nav-counter"));                                     // and goes on
        Assert.Equal("Counter", Id(host, "counter").TextContent);
    }

    /// <summary>
    /// A host page's base (Tech-Debt W31), as WebAssembly takes document.baseURI: the navigation's base, the routes matched
    /// under it, the host environment's address and the static web assets'.
    /// </summary>
    [Fact]
    public void AHostPagesBaseIsTheAppsBase()
    {
        using BlazorNativeHost host = Start(builder => builder.HostPageMarkup = HostPage.Replace("<base href=\"/\" />", "<base href=\"/tools/notes/\" />"));
        const string Tools = Base + "tools/notes/";
        Assert.Equal(Tools, host.Navigation.BaseUri);
        Assert.Equal(Tools, host.Navigation.Uri);
        Assert.Equal(Tools, host.Services.GetRequiredService<BlazorNativeHostEnvironment>().BaseAddress);
        Assert.Equal(Tools, host.StaticWebAssets.BaseAddress);
        Assert.Equal("Hello, world!", Id(host, "home").TextContent);
        Click(host, Id(host, "nav-counter"));
        Assert.Equal(Tools + "counter", host.Navigation.Uri);
        Assert.Equal("Counter", Id(host, "counter").TextContent);
        Assert.True(Id(host, "nav-counter").HasClass("active"));
    }

    private sealed class SignedIn : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Jane Doe")], "native"))));
    }

    [Fact]
    public void AuthorizeViewSeesTheUserNativeStartupProvides()
    {
        using BlazorNativeHost anonymous = Start(builder => builder.Services.AddAuthorizationCore().AddCascadingAuthenticationState()
            .AddScoped<AuthenticationStateProvider, NoOne>());
        Navigate(anonymous, "secret");
        Assert.Equal("Not signed in", Id(anonymous, "who").TextContent);

        using BlazorNativeHost signedIn = Start(builder => builder.Services.AddAuthorizationCore().AddCascadingAuthenticationState()
            .AddScoped<AuthenticationStateProvider, SignedIn>());
        Navigate(signedIn, "secret");
        Assert.Equal("Signed in as Jane Doe", Id(signedIn, "who").TextContent);
    }

    private sealed class NoOne : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    /// <summary>
    /// <c>FocusAsync</c> from a whole-document component's first render, made before the page and its interaction exist,
    /// focuses once they do (os.net's desktop waited for the first layout in its own code), and its task completes.
    /// </summary>
    [Fact]
    public void AWholeDocumentsFirstRenderFocusesItsField()
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.RootComponents.AddDocument<HostedFocusingDocument>();
        using BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        FirstFrames(host);
        Assert.Same(Id(host, "field"), host.Page.Interaction.Focused);
        Assert.Equal("focused", Id(host, "done").TextContent);
    }

    [Fact]
    public void ARootComponentRendersTheWholeDocument()
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.RootComponents.AddDocument<HostedDocument>();
        using BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        FirstFrames(host);
        Document document = host.Page.Document;
        Element html = document.DocumentElement!;
        Assert.Equal("html", document.Atoms.Name(html.Tag));
        Assert.Same(html, document.FirstChild);                                  // the doctype and the line breaks around html dropped
        Assert.Equal(["head", "body"], Children(html));
        Assert.Equal("/", html.FirstElementChild!.FirstElementChild!.NextElementSibling!.NextElementSibling!.GetAttribute("href"));   // BasePath's base
        Assert.Equal("Home", host.Renderer.Window.Title);
        Element heading = Id(host, "home");
        Assert.Equal(0x0A141EFFu, heading.Style!.Color.Rgba);                    // the head's stylesheet applies: rgb(10, 20, 30)
        Assert.Same(heading, host.Page.Interaction.Focused);                      // focused once the page had its interaction
        Click(host, Id(host, "nav-counter"));
        Click(host, Id(host, "increment"));
        Assert.Equal("Current count: 1", Id(host, "count").TextContent);
        Assert.Equal("Counter", host.Renderer.Window.Title);

        // A Web App's Refresh() stays in place, as blazor.web.js's enhanced refresh keeps interactive components; Refresh(true) loads it again.
        OnUi(host, () => host.Navigation.Refresh());
        Frame(host);
        Assert.Same(html, document.DocumentElement);
        Assert.Equal("Current count: 1", Id(host, "count").TextContent);
        OnUi(host, () => host.Navigation.Refresh(forceReload: true));
        Frame(host);
        Assert.NotSame(html, document.DocumentElement);
        Assert.Same(document, host.Page.Document);
        Assert.Equal("Current count: 0", Id(host, "count").TextContent);
        Assert.Equal(0x0A141EFFu, Id(host, "counter").Style!.Color.Rgba);        // the new head's stylesheet
        Assert.Equal([BlazorNativeHost.Origin, BlazorNativeHost.Origin + "counter"], host.Navigation.History);

        static List<string> Children(Element element)
        {
            var names = new List<string>();
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                names.Add(element.Document.Atoms.Name(child.Tag));
            return names;
        }
    }
}
