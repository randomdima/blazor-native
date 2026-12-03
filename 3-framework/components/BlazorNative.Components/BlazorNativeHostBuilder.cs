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

namespace BlazorNative.Components;

/// <summary>
/// A Blazor app's native startup (Hosting-Model-Plan.md §4, HM2), shaped as WebAssembly's <c>WebAssemblyHostBuilder</c>: the
/// app's services, configuration, logging and root components, then <see cref="Build"/> and run. An app's <c>Program.cs</c>
/// changes in a short <c>#if BLAZOR_NATIVE</c> block: the builder's type, and for an app whose <c>App</c> renders the whole
/// document, <see cref="UiRootComponents.AddDocument{TComponent}"/> in place of the web host's pipeline.
/// </summary>
/// <remarks>
/// Hosting behaves as Blazor WebAssembly, or Server with one user: every component interactive, in process, whatever its
/// render mode; scoped services live as long as the app; no <c>HttpContext</c>.
/// </remarks>
public sealed class BlazorNativeHostBuilder
{
    private BlazorNativeHostBuilder(string[] args)
    {
        HostEnvironment = new BlazorNativeHostEnvironment(EnvironmentName(), BlazorNativeHost.Origin);
        Configuration = new ConfigurationManager();
        // As WebAssembly reads wwwroot's settings, and Server the content root's: both, the environment's after.
        foreach (string folder in (string[])[UiHost.AppDirectory, Path.Combine(UiHost.AppDirectory, "wwwroot")])
        {
            Configuration.AddJsonFile(Path.Combine(folder, "appsettings.json"), optional: true, reloadOnChange: false);
            Configuration.AddJsonFile(Path.Combine(folder, $"appsettings.{HostEnvironment.Environment}.json"), optional: true, reloadOnChange: false);
        }
        Configuration.AddCommandLine(args);
        Services = new ServiceCollection();
        Logging = new LoggingBuilder(Services);
        Services.AddLogging(logging => logging.AddConfiguration(Configuration.GetSection("Logging")).SetMinimumLevel(LogLevel.Information)
            .AddProvider(new ConsoleLoggerProvider()));
    }

    /// <summary>A builder with the defaults: settings from <c>appsettings.json</c> beside the app and in its <c>wwwroot</c>, and from <paramref name="args"/>; logging to the console.</summary>
    public static BlazorNativeHostBuilder CreateDefault(string[] args = null) => new BlazorNativeHostBuilder(args ?? []);

    /// <summary>What the app's components and services inject.</summary>
    public IServiceCollection Services { get; }

    public ConfigurationManager Configuration { get; }

    public ILoggingBuilder Logging { get; }

    /// <summary>The components rendered into the page: by selector into a host page, or one rendering the whole document.</summary>
    public UiRootComponents RootComponents { get; } = new UiRootComponents();

    public BlazorNativeHostEnvironment HostEnvironment { get; }

    /// <summary>The app's name in the window and its messages: the entry assembly's, unless set.</summary>
    public string AppName { get; set; } = Assembly.GetEntryAssembly()?.GetName().Name ?? "app";

    /// <summary>
    /// The host page the root components are mounted in by selector, relative to the app's directory: <c>wwwroot/index.html</c>,
    /// as WebAssembly's. Its stylesheets and images resolve beside it; so do a whole document's.
    /// </summary>
    public string HostPage { get; set; } = "wwwroot/index.html";

    /// <summary>The host page's markup, in place of reading <see cref="HostPage"/> (which still places it).</summary>
    public string HostPageMarkup { get; set; }

    /// <summary>The host: the services built, with Blazor's hosting services that the app has not registered itself.</summary>
    public BlazorNativeHost Build()
    {
        var navigation = new UiNavigationManager(HostEnvironment.BaseAddress, HostEnvironment.BaseAddress);
        Services.AddUiComponents();
        Services.TryAddSingleton(navigation);
        Services.TryAddSingleton<NavigationManager>(navigation);
        Services.TryAddSingleton<INavigationInterception>(navigation);
        Services.TryAddSingleton<IScrollToLocationHash>(navigation);
        Services.TryAddSingleton<IConfiguration>(Configuration);
        Services.TryAddSingleton(HostEnvironment);
        AddResourcePreloading(Services);
        ServiceProvider provider = Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = HostEnvironment.IsDevelopment() });
        return new BlazorNativeHost(provider, Configuration, navigation, RootComponents, AppName, HostPage, HostPageMarkup);
    }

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

    /// <summary>The app's base URI, ending in '/', as WebAssembly's <c>BaseAddress</c>: what an <c>HttpClient</c> for the app's own files is based on.</summary>
    public string BaseAddress { get; } = baseAddress;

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
