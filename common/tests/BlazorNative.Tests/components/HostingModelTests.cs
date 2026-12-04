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

        static List<string> Children(Element element)
        {
            var names = new List<string>();
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                names.Add(element.Document.Atoms.Name(child.Tag));
            return names;
        }
    }
}
