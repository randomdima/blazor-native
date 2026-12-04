using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Parsing;

namespace BlazorNative.Components;

/// <summary>
/// A Blazor app's native startup (Hosting-Model-Plan.md §4, HM2), shaped as WebAssembly's <c>WebAssemblyHostBuilder</c>: the
/// app's services, configuration, logging and root components, then <see cref="Build"/> and run. An app's startup changes
/// in its native file (<c>Program.Native.cs</c>, which BlazorNative.Sdk compiles only natively) or a short
/// <c>#if BLAZOR_NATIVE</c> block: the builder's type, and for an app whose <c>App</c> renders the whole document,
/// <see cref="UiRootComponents.AddDocument{TComponent}"/> in place of the web host's pipeline.
/// </summary>
/// <remarks>
/// Hosting behaves as Blazor WebAssembly, or Server with one user: every component interactive, in process, whatever its
/// render mode; scoped services live as long as the app; no <c>HttpContext</c>.
/// </remarks>
public sealed class BlazorNativeHostBuilder
{
    private BlazorNativeHostBuilder(string[] args)
    {
        View = UiViewConnection.Current;
        if (View?.AppName is { } viewApp)
            AppName = viewApp;
        HostEnvironment = new BlazorNativeHostEnvironment(EnvironmentName(), View?.BaseAddress ?? BlazorNativeHost.Origin);
        Configuration = new ConfigurationManager();
        AddSettings(Configuration, SettingsFiles(), args);
        Services = new ServiceCollection();
        Logging = new LoggingBuilder(Services);
        Services.AddLogging(logging => logging.AddConfiguration(Configuration.GetSection("Logging")).SetMinimumLevel(LogLevel.Information)
            .AddProvider(new ConsoleLoggerProvider()));
    }

    /// <summary>
    /// A builder with the defaults: settings from <c>appsettings.json</c> beside the app and in its <c>wwwroot</c>, then
    /// <c>appsettings.{Environment}.json</c> in both, the environment's variables and Blazor Native's aliases
    /// (<see cref="BlazorNativeSettings"/>), then <paramref name="args"/>, each later source winning; logging to the console.
    /// </summary>
    public static BlazorNativeHostBuilder CreateDefault(string[] args = null) => new BlazorNativeHostBuilder(args ?? []);

    /// <summary>
    /// The settings files that exist, in their order: as Server reads its content root's and WebAssembly its static web
    /// assets' (<c>wwwroot</c>), both; the environment's after.
    /// </summary>
    private IEnumerable<string> SettingsFiles()
    {
        foreach (string name in (string[])["appsettings.json", $"appsettings.{HostEnvironment.Environment}.json"])
        {
            string beside = Path.Combine(AppDirectory, name);
            if (File.Exists(beside))
                yield return beside;
            if (StaticWebAssets.FindFile(HostEnvironment.BaseAddress + name) is { } file)
                yield return file;
        }
    }

    /// <summary>The configuration's sources, later winning: <paramref name="files"/>, the environment (<paramref name="variables"/> standing in for the process's, for tests), <paramref name="args"/>.</summary>
    internal static void AddSettings(IConfigurationBuilder configuration, IEnumerable<string> files, string[] args, IDictionary variables = null)
    {
        foreach (string file in files)
            configuration.AddJsonFile(file, optional: true, reloadOnChange: false);
        BlazorNativeSettings.AddEnvironment(configuration, variables);
        configuration.AddCommandLine(args);
    }

    /// <summary>What the app's components and services inject.</summary>
    public IServiceCollection Services { get; }

    public ConfigurationManager Configuration { get; }

    public ILoggingBuilder Logging { get; }

    /// <summary>The components rendered into the page: by selector into a host page, or one rendering the whole document.</summary>
    public UiRootComponents RootComponents { get; } = new UiRootComponents();

    public BlazorNativeHostEnvironment HostEnvironment { get; }

    /// <summary>The app's name in the window and its messages: the entry assembly's (a view's: its connection's), unless set.</summary>
    public string AppName { get; set; } = Assembly.GetEntryAssembly()?.GetName().Name ?? "app";

    /// <summary>
    /// The view this app starts as, in place of a window (Mirror-Plan.md N6): the runtime's choice when the builder was made
    /// (<see cref="UiViewConnection.Current"/>), unless set; null for a window. The app's base is then the view's,
    /// <c>/apps/{name}/</c>.
    /// </summary>
    public UiViewConnection View { get; set; }

    /// <summary>Where the app's files are: a view's, else <see cref="UiHost.AppDirectory"/>.</summary>
    private string AppDirectory => View?.AppDirectory ?? UiHost.AppDirectory;

    /// <summary>The host's views of other apps, for a host app that shows them (Mirror-Plan.md N6): made on first use, and registered as a service.</summary>
    public BlazorNativeViews Views => _views ??= new BlazorNativeViews();

    private BlazorNativeViews _views;

    /// <summary>
    /// The host page the root components are mounted in by selector: its URL relative to the app's base, read through its
    /// static web assets: <c>index.html</c>, the build's copy with its placeholders filled, as WebAssembly's.
    /// </summary>
    public string HostPage { get; set; } = "index.html";

    /// <summary>The host page's markup, in place of reading <see cref="HostPage"/> (which still places it).</summary>
    public string HostPageMarkup { get; set; }

    /// <summary>The variable that names the route an app starts at (<see cref="StartPath"/>): an alias of <see cref="BlazorNativeSettings.StartPath"/>.</summary>
    public const string StartVariable = "BLAZOR_NATIVE_START";

    /// <summary>
    /// Where the app starts, relative to its base (<c>counter</c>, <c>/weather?day=2</c>): what a browser's address bar
    /// gives a web app. Unless set, the configuration's <see cref="BlazorNativeSettings.StartPath"/> (<see cref="StartVariable"/>
    /// among its sources) for an app in a window, and a view's <see cref="UiViewConnection.StartPath"/> (the rest of its
    /// frame's <c>src</c>); the base itself when empty. A path that leaves the base is reported, and the app starts at the base.
    /// </summary>
    public string StartPath
    {
        get => _startPath ?? (View != null ? View.StartPath : Configuration[BlazorNativeSettings.StartPath]);
        set => _startPath = value;
    }

    private string _startPath;

    /// <summary>
    /// What URLs on the app's base resolve to (Hosting-Model-Plan.md HM3): its static web assets as its build laid them out
    /// beside it (<see cref="StaticWebAssets.Find"/>, by <see cref="AppName"/>), unless set. The page's stylesheets, images
    /// and frames, <c>@Assets[...]</c> and the app's <c>HttpClient</c>s read through it.
    /// </summary>
    public StaticWebAssets StaticWebAssets
    {
        get => _assets ??= StaticWebAssets.Find(AppDirectory, AppName, HostEnvironment.BaseAddress);
        set => _assets = value;
    }

    private StaticWebAssets _assets;

    /// <summary>
    /// The host: the services built, with Blazor's hosting services that the app has not registered itself. An app in a
    /// window takes its platform from the configuration here (<see cref="BlazorNativeSettings.Platform"/>,
    /// <see cref="UiHost.ConfiguredPlatform"/>), before the host opens one.
    /// </summary>
    public BlazorNativeHost Build()
    {
        if (View == null)
            UiHost.ConfiguredPlatform = Configuration[BlazorNativeSettings.Platform];
        string hostPage = FollowHostPageBase();
        var navigation = new UiNavigationManager(HostEnvironment.BaseAddress, StartUri(HostEnvironment.BaseAddress, StartPath, AppName));
        Services.AddUiComponents();
        Services.TryAddSingleton(navigation);
        Services.TryAddSingleton<NavigationManager>(navigation);
        Services.TryAddSingleton<INavigationInterception>(navigation);
        Services.TryAddSingleton<IScrollToLocationHash>(navigation);
        Services.TryAddSingleton<IConfiguration>(Configuration);
        Services.TryAddSingleton(HostEnvironment);
        Services.TryAddSingleton(StaticWebAssets);
        Services.TryAddSingleton(Views);
        AddResourcePreloading(Services);
        ServeAssetsToHttpClients(Services, StaticWebAssets);
        ServiceProvider provider = Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = HostEnvironment.IsDevelopment() });
        return new BlazorNativeHost(provider, Configuration, navigation, RootComponents, AppName, HostPage, hostPage, StaticWebAssets, View, _views);
    }

    /// <summary>
    /// The host page's <c>base</c> (Tech-Debt W31), as WebAssembly takes its base from <c>document.baseURI</c>: its path,
    /// to its last '/', becomes the app's base under the app's root (the origin's, a view's <c>/apps/{name}/</c>, so a
    /// view's <c>&lt;base href="/"&gt;</c> is its own root), and with it <see cref="HostEnvironment"/>'s base address,
    /// <see cref="StaticWebAssets"/>' and the routes'. The host page's markup, read here; null for an app that renders the
    /// whole document, whose base is its root (<c>BasePath</c> renders it from the navigation's).
    /// </summary>
    private string FollowHostPageBase()
    {
        if (RootComponents.Document != null)
            return HostPageMarkup;
        string root = HostEnvironment.BaseAddress;
        string markup = HostPageMarkup;
        if (markup == null)
        {
            try
            {
                markup = System.Text.Encoding.UTF8.GetString(StaticWebAssets.Load(StaticWebAssets.Locate(HostPage, root), null)).TrimStart('﻿');
            }
            catch (IOException)
            {
                return null;                                    // the host reports it when it reads the page
            }
        }
        if (BaseHref(markup) is not { } href)
            return markup;
        var origin = new Uri(BlazorNativeHost.Origin);
        if (!Uri.TryCreate(new Uri(origin, HostPage), href, out Uri resolved) || !string.Equals(resolved.GetLeftPart(UriPartial.Authority), origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"{AppName}: the host page's <base href=\"{href}\"> is not on the app's origin: the app's base stays {root}");
            return markup;
        }
        string path = resolved.AbsolutePath;
        string baseAddress = root + path[..(path.LastIndexOf('/') + 1)].TrimStart('/');
        if (baseAddress != root)
        {
            HostEnvironment.BaseAddress = baseAddress;
            StaticWebAssets = StaticWebAssets.At(baseAddress);
        }
        return markup;
    }

    /// <summary>The <c>href</c> of the first <c>base</c> element with one in the markup's head, as HTML takes it; null for none, or markup the engine does not read.</summary>
    private static string BaseHref(string markup)
    {
        Document document = MarkupParser.Parse(markup, "host page", new AtomTable(), new Diagnostics());
        for (Element head = document?.DocumentElement?.FirstElementChild; head != null; head = head.NextElementSibling)
        {
            if (head.Tag != KnownAtoms.Head)
                continue;
            for (Element e = head.FirstElementChild; e != null; e = e.NextElementSibling)
            {
                if (e.Tag == KnownAtoms.Base && e.GetAttribute(KnownAtoms.Href) is { } href)
                    return href;
            }
        }
        return null;
    }

    /// <summary><paramref name="path"/> made absolute on <paramref name="baseAddress"/>; the base for none, or for one that leaves it.</summary>
    private static string StartUri(string baseAddress, string path, string app)
    {
        if (string.IsNullOrWhiteSpace(path))
            return baseAddress;
        if (Uri.TryCreate(new Uri(baseAddress), path.Trim().TrimStart('/'), out Uri start)
            && start.AbsoluteUri.StartsWith(baseAddress, StringComparison.OrdinalIgnoreCase))
            return start.AbsoluteUri;
        Console.WriteLine($"{app}: the start '{path}' ({BlazorNativeSettings.StartPath}, {StartVariable}) is not a route within {baseAddress}: the app starts there");
        return baseAddress;
    }

    /// <summary>
    /// Every <see cref="HttpClient"/> the app registered, however (a factory, an instance, the type), served through
    /// <see cref="StaticWebAssetsHandler"/>: requests on the app's base read its files, others go out through the client the
    /// registration makes, so the WebAssembly template's line works unchanged.
    /// </summary>
    /// <remarks>Clients from <c>IHttpClientFactory</c> (<c>AddHttpClient</c>) are not served so (Tech-Debt W33).</remarks>
    private static void ServeAssetsToHttpClients(IServiceCollection services, StaticWebAssets assets)
    {
        for (int i = 0; i < services.Count; i++)
        {
            ServiceDescriptor registered = services[i];
            if (registered.ServiceType != typeof(HttpClient) || registered.IsKeyedService)
                continue;
            Func<IServiceProvider, object> make = registered.ImplementationFactory
                ?? (registered.ImplementationInstance is HttpClient instance ? _ => instance : MakeClient(registered.ImplementationType));
            services[i] = new ServiceDescriptor(typeof(HttpClient), provider => StaticWebAssetsHandler.Wrap((HttpClient)make(provider), assets), registered.Lifetime);
        }
    }

    private static Func<IServiceProvider, object> MakeClient([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type type)
        => type == typeof(HttpClient) ? _ => new HttpClient() : provider => ActivatorUtilities.CreateInstance(provider, type);

    /// <summary>
    /// The service <c>ResourcePreloader</c> (in the web template's <c>App.razor</c>) injects, internal to ASP.NET Core and
    /// registered by its server's <c>AddRazorComponents</c>. Natively nothing asks it to preload, so the component renders
    /// nothing; static web assets are Hosting-Model-Plan HM3's.
    /// </summary>
    private static void AddResourcePreloading(IServiceCollection services)
    {
        Type service = Type.GetType("Microsoft.AspNetCore.Components.Endpoints.ResourcePreloadService, Microsoft.AspNetCore.Components.Endpoints", throwOnError: false);
        if (service != null)
            services.TryAddScoped(service);
    }

    /// <summary>The environment's name, as ASP.NET Core reads it: <c>DOTNET_ENVIRONMENT</c>, else <c>ASPNETCORE_ENVIRONMENT</c>, else Production.</summary>
    private static string EnvironmentName()
        => Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") is { Length: > 0 } dotnet ? dotnet
            : Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } aspnet ? aspnet : "Production";

    private sealed class LoggingBuilder(IServiceCollection services) : ILoggingBuilder
    {
        public IServiceCollection Services => services;
    }

    /// <summary>Log messages to the console, one line each, as the host's own (<c>category: level: message</c>).</summary>
    private sealed class ConsoleLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ConsoleLogger(categoryName);

        public void Dispose()
        {
        }

        private sealed class ConsoleLogger(string category) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (IsEnabled(logLevel))
                    Console.WriteLine($"{category}: {logLevel}: {formatter(state, exception)}{(exception != null ? Environment.NewLine + exception : "")}");
            }
        }
    }
}

/// <summary>Where a native app runs: its environment's name and its base address on the fixed origin.</summary>
public sealed class BlazorNativeHostEnvironment(string environment, string baseAddress)
{
    /// <summary>Development, Staging, Production or another: <c>DOTNET_ENVIRONMENT</c>, else <c>ASPNETCORE_ENVIRONMENT</c>, else Production.</summary>
    public string Environment { get; set; } = environment;

    /// <summary>
    /// The app's base URI, ending in '/', as WebAssembly's <c>BaseAddress</c>: what an <c>HttpClient</c> for the app's own
    /// files is based on. The app's root until <see cref="BlazorNativeHostBuilder.Build"/> reads the host page's <c>base</c>.
    /// </summary>
    public string BaseAddress { get; internal set; } = baseAddress;

    public bool IsEnvironment(string name) => string.Equals(Environment, name, StringComparison.OrdinalIgnoreCase);

    public bool IsDevelopment() => IsEnvironment("Development");

    public bool IsStaging() => IsEnvironment("Staging");

    public bool IsProduction() => IsEnvironment("Production");
}

/// <summary>
/// The components a native app starts with, as WebAssembly's <c>RootComponents</c>: each mounted by a CSS selector into the
/// host page (<c>#app</c>; <c>head::after</c> appends to the element's content, else it replaces it), or one rendering the
/// whole document (<see cref="AddDocument{TComponent}"/>), whose rendered document the selectors are then applied to.
/// </summary>
public sealed class UiRootComponents : IEnumerable<UiRootComponent>
{
    private readonly List<UiRootComponent> _components = new List<UiRootComponent>();

    public void Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(string selector) where TComponent : IComponent
        => Add(typeof(TComponent), selector, ParameterView.Empty);

    public void Add([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, string selector) => Add(componentType, selector, ParameterView.Empty);

    public void Add([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, string selector, ParameterView parameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(selector);
        _components.Add(new UiRootComponent(componentType, selector, parameters));
    }

    /// <summary>
    /// <typeparamref name="TComponent"/> renders the whole document (<c>html</c>, <c>head</c> and <c>body</c>), as the web
    /// template's <c>App.razor</c>: no host page is read. Its stylesheets are those its first render puts in the head.
    /// </summary>
    public void AddDocument<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(ParameterView? parameters = null) where TComponent : IComponent
    {
        if (Document != null)
            throw new InvalidOperationException($"{Document.ComponentType.Name} already renders the document");
        Document = new UiRootComponent(typeof(TComponent), null, parameters ?? ParameterView.Empty);
    }

    /// <summary>The component that renders the whole document, if any.</summary>
    public UiRootComponent Document { get; private set; }

    public int Count => _components.Count;

    public IEnumerator<UiRootComponent> GetEnumerator() => _components.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A root component: its type, where it is mounted (null: the document), and its parameters.</summary>
public sealed class UiRootComponent([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, string selector, ParameterView parameters)
{
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
    public Type ComponentType { get; } = componentType;

    public string Selector { get; } = selector;

    public ParameterView Parameters { get; } = parameters;
}
