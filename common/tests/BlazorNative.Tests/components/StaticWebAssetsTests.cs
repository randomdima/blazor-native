using System.Net;
using System.Text;
using System.Text.Json;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Tests.Components;
using BlazorNative.Text;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.Tests;

/// <summary>
/// Local URLs (Hosting-Model-Plan.md HM3): an app's and a library's static web assets in the development and published
/// layouts, fingerprinted routes, <c>@Assets[...]</c>, the host page read through the manifests, sheets and images a page
/// gains later, and the app's <c>HttpClient</c>. The layouts are written in a scratch folder as SDK 11.0.100's builds
/// write them (a <c>blazorwasm</c> app referencing a Razor class library, seen at HM1 and again here): the manifests' shapes
/// copied, their lists cut to what the tests read. The <c>Templates</c> target reads real ones end to end.
/// </summary>
[Collection(TextPorts.Collection)]
public sealed class StaticWebAssetsTests : IDisposable
{
    private const string App = "TestApp", Base = "https://blazor-native.invalid/";
    private const string AppCss = "h1 { color: rgb(1, 2, 3); }";
    private const string BuiltIndex = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <title>Built</title>
            <base href="/" />
            <link rel="stylesheet" href="css/app.css" />
            <link rel="stylesheet" href="TestApp.styles.css" />
            <script type="importmap">{"imports":{}}</script>
        </head>
        <body>
            <div id="app">
                <svg class="loading-progress"><circle r="40%" cx="50%" cy="50%" /><circle r="40%" cx="50%" cy="50%" /></svg>
            </div>
            <script src="_framework/blazor.webassembly.ldl9n57ejg.js"></script>
        </body>
        </html>
        """;

    private const int Width = 800, Height = 600;

    private readonly string _root = Directory.CreateTempSubdirectory("bn-static-web-assets-").FullName;
    private readonly string _development, _published;

    public StaticWebAssetsTests()
    {
        string project = Dir("TestApp"), library = Dir("RazorLib"), obj = Dir("TestApp/obj/Debug/net11.0");
        Write("TestApp/wwwroot/css/app.css", AppCss);
        Write("TestApp/wwwroot/css/gallery.css", "#gallery { color: rgb(11, 12, 13); } body { background-color: rgb(20, 21, 22); }");
        Write("TestApp/wwwroot/index.html", BuiltIndex.Replace("Built", "Source").Replace("blazor.webassembly.ldl9n57ejg.js", "blazor.webassembly#[.{fingerprint}].js"));
        Write("TestApp/wwwroot/sample-data/weather.json", """[{"summary":"Mild"}]""");
        WritePng("TestApp/wwwroot/images/picture.png", 3, 2);
        Write("TestApp/obj/Debug/net11.0/staticwebassets/htmlassetplaceholders/build/to0ytz72y2.html", BuiltIndex);
        Write("TestApp/obj/Debug/net11.0/scopedcss/bundle/TestApp.styles.css",
            "@import '_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css';\n\nh2[b-3xxf8rmd9n] { color: rgb(4, 5, 6); }\n");
        WritePng("RazorLib/wwwroot/background.png", 2, 3);
        WritePng("RazorLib/wwwroot/icons/other.png", 1, 1);
        Write("RazorLib/obj/Debug/net11.0/scopedcss/projectbundle/RazorLib.bundle.scp.css", "p[b-xg2wnsb3ka] { color: rgb(7, 8, 9); }\np { color: rgb(7, 8, 9); }\n");

        _development = Dir("TestApp/bin/Debug/net11.0/linux-x64");
        string[] roots =
        [
            project + "/wwwroot/", obj + "/staticwebassets/htmlassetplaceholders/build/", obj + "/scopedcss/bundle/", library + "/wwwroot/",
            library + "/obj/Debug/net11.0/scopedcss/projectbundle/",
        ];
        Write("TestApp/bin/Debug/net11.0/linux-x64/TestApp.staticwebassets.runtime.json", JsonSerializer.Serialize(new
        {
            ContentRoots = roots,
            Root = new
            {
                Children = new Dictionary<string, object>
                {
                    ["index.html"] = Asset(1, "to0ytz72y2.html"),
                    ["css"] = Folder(new() { ["app.css"] = Asset(0, "css/app.css"), ["gallery.css"] = Asset(0, "css/gallery.css") }),
                    ["TestApp.styles.css"] = Asset(2, "TestApp.styles.css"),
                    ["_content"] = Folder(new()
                    {
                        ["RazorLib"] = new
                        {
                            Children = new Dictionary<string, object>
                            {
                                ["background.png"] = Asset(3, "background.png"),
                                ["RazorLib.8ymdjkwkqb.bundle.scp.css"] = Asset(4, "RazorLib.bundle.scp.css"),
                            },
                            Asset = (object)null,
                            Patterns = new[] { new { ContentRootIndex = 3, Pattern = "**", Depth = 2 } },
                        },
                    }),
                },
                Asset = (object)null,
                Patterns = new[] { new { ContentRootIndex = 0, Pattern = "**", Depth = 0 } },
            },
        }));
        Write("TestApp/bin/Debug/net11.0/linux-x64/TestApp.staticwebassets.endpoints.json", Endpoints("Build"));

        _published = Dir("published");
        Write("published/wwwroot/index.html", BuiltIndex);
        Write("published/wwwroot/css/app.css", AppCss);
        Write("published/wwwroot/sample-data/weather.json", """[{"summary":"Mild"}]""");
        Write("published/wwwroot/TestApp.styles.css", File.ReadAllText(Path.Combine(obj, "scopedcss/bundle/TestApp.styles.css")));
        File.Copy(Path.Combine(library, "wwwroot/background.png"), Path.Combine(Dir("published/wwwroot/_content/RazorLib"), "background.png"));
        File.Copy(Path.Combine(library, "wwwroot/icons/other.png"), Path.Combine(Dir("published/wwwroot/_content/RazorLib/icons"), "other.png"));
        Write("published/wwwroot/_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css", File.ReadAllText(Path.Combine(library, "obj/Debug/net11.0/scopedcss/projectbundle/RazorLib.bundle.scp.css")));
        Write("published/TestApp.staticwebassets.endpoints.json", Endpoints("Publish"));

        static object Asset(int root, string subPath) => new { Children = (object)null, Asset = new { ContentRootIndex = root, SubPath = subPath }, Patterns = (object)null };
        static object Folder(Dictionary<string, object> children) => new { Children = children, Asset = (object)null, Patterns = (object)null };
    }

    /// <summary>The endpoints manifest of a build or a publish: each route's plain and compressed endpoints, the compressed listed first.</summary>
    private static string Endpoints(string type)
    {
        var endpoints = new List<object>();
        void Add(string route, string asset, string contentType, string fingerprint = null, string label = null)
        {
            endpoints.Add(Endpoint(route, asset + ".gz", contentType, fingerprint, label, "gzip"));
            endpoints.Add(Endpoint(route, asset, contentType, fingerprint, label, null));
        }
        Add("index.html", "index.html", "text/html");
        Add("css/app.css", "css/app.css", "text/css");
        Add("css/app.k0efxlh1wi.css", "css/app.css", "text/css", "k0efxlh1wi", "css/app.css");
        Add("TestApp.styles.css", "TestApp.styles.css", "text/css");
        Add("TestApp.oz6o3bnsm1.styles.css", "TestApp.styles.css", "text/css", "oz6o3bnsm1", "TestApp.styles.css");
        Add("_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css", "_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css", "text/css", "8ymdjkwkqb", "_content/RazorLib/RazorLib.bundle.scp.css");
        Add("_content/RazorLib/RazorLib.bundle.scp.css", "_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css", "text/css");
        Add("_content/RazorLib/background.png", "_content/RazorLib/background.png", "image/png");
        Add("_content/RazorLib/background.x2rx4ajns0.png", "_content/RazorLib/background.png", "image/png", "x2rx4ajns0", "_content/RazorLib/background.png");
        Add("sample-data/weather.json", "sample-data/weather.json", "application/json");
        return JsonSerializer.Serialize(new { Version = 1, ManifestType = type, Endpoints = endpoints });

        static object Endpoint(string route, string asset, string contentType, string fingerprint, string label, string encoding)
        {
            var properties = new List<object>();
            if (fingerprint != null)
                properties.Add(new { Name = "fingerprint", Value = fingerprint });
            properties.Add(new { Name = "integrity", Value = "sha256-AAAA=" });
            if (label != null)
                properties.Add(new { Name = "label", Value = label });
            return new
            {
                Route = route,
                AssetFile = asset,
                Selectors = encoding == null ? [] : new object[] { new { Name = "Content-Encoding", Value = encoding, Quality = "0.1" } },
                ResponseHeaders = new object[] { new { Name = "Content-Type", Value = contentType }, new { Name = "Vary", Value = "Accept-Encoding" } },
                EndpointProperties = properties,
            };
        }
    }

    private string Dir(string relative) => Directory.CreateDirectory(Path.Combine(_root, relative)).FullName;

    private void Write(string relative, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, relative))!);
        File.WriteAllText(Path.Combine(_root, relative), text);
    }

    private void WritePng(string relative, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, relative))!);
        Png.Write(Path.Combine(_root, relative), width, height, new uint[width * height]);
    }

    private static List<string> Messages(Diagnostics diagnostics)
    {
        var messages = new List<string>();
        foreach (Diagnostic diagnostic in diagnostics)
            messages.Add(diagnostic.ToString());
        return messages;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private StaticWebAssets Development() => StaticWebAssets.Find(_development, App, Base);

    private StaticWebAssets Published() => StaticWebAssets.Find(_published, App, Base);

    private static string Text(StaticWebAssets assets, string url) => Encoding.UTF8.GetString(assets.Load(url, Base));

    [Fact]
    public void EachLayoutIsChosenByWhatIsBesideTheApp()
    {
        Assert.Equal(StaticWebAssetsLayout.Development, Development().Layout);
        Assert.Equal(StaticWebAssetsLayout.Published, Published().Layout);
        Assert.Equal(StaticWebAssetsLayout.None, StaticWebAssets.Find(_root, App, Base).Layout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheAppsAndALibrarysAssetsLoad(bool development)
    {
        StaticWebAssets assets = development ? Development() : Published();
        Assert.Equal(AppCss, Text(assets, "css/app.css"));                                      // the plain route, its gzip variant passed over
        Assert.Equal(AppCss, Text(assets, "css/app.k0efxlh1wi.css"));                           // fingerprinted
        Assert.Equal(AppCss, Text(assets, "/css/app.css?v=2#top"));
        Assert.Contains("<title>Built</title>", Text(assets, "index.html"));                    // the build's copy, not the project's source
        Assert.StartsWith("@import '_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css';", Text(assets, "TestApp.styles.css"));
        Assert.Contains("rgb(7, 8, 9)", Text(assets, "_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css"));
        Assert.Contains("rgb(7, 8, 9)", Text(assets, "_content/RazorLib/RazorLib.bundle.scp.css")); // the plain route of a fingerprinted file
        Assert.Equal(Png.Read(Path.Combine(_root, "RazorLib/wwwroot/background.png")).Width, Images.ImageStore.Decode(assets.Load("_content/RazorLib/background.x2rx4ajns0.png", Base)).Width);
        Assert.NotEmpty(assets.Load("_content/RazorLib/icons/other.png", Base));                // no route: the library's folder
        Assert.True(assets.TryFind(Base + "sample-data/weather.json", out _, out string contentType));
        Assert.Equal("application/json", contentType);
        Assert.Contains("not among the app's static web assets", Assert.Throws<FileNotFoundException>(() => assets.Load("css/missing.css", Base)).Message);
        Assert.Contains("resources are local", Assert.Throws<FileNotFoundException>(() => assets.Load("https://cdn.example.com/site.css", Base)).Message);
        Assert.Throws<FileNotFoundException>(() => assets.Load("../../../etc/passwd", Base));
        Assert.Equal("<svg/>"u8.ToArray(), assets.Load("data:image/svg+xml,%3csvg/%3e", Base));
        Assert.Equal("ab"u8.ToArray(), assets.Load("data:text/plain;base64,YWI=", Base));
    }

    [Fact]
    public void RelativeUrlsResolveAgainstTheDocumentOrSheet()
    {
        StaticWebAssets assets = Development();
        Assert.Equal(Base + "_content/RazorLib/icons/other.png", assets.Locate("icons/other.png", Base + "_content/RazorLib/RazorLib.bundle.scp.css"));
        Assert.Equal(Base + "css/app.css", assets.Locate("/css/app.css", Base + "counter/5"));
        Assert.Equal("https://cdn.example.com/x.css", assets.Locate("https://cdn.example.com/x.css#y", Base));
    }

    [Fact]
    public void LabelsMapToFingerprintedRoutes()
    {
        StaticWebAssets assets = Development();
        Assert.Contains(assets.Labels, l => l.Label == "css/app.css" && l.Route == "css/app.k0efxlh1wi.css");
        Assert.Contains(assets.Labels, l => l.Label == "_content/RazorLib/background.png" && l.Route == "_content/RazorLib/background.x2rx4ajns0.png");
        Assert.DoesNotContain(assets.Labels, l => l.Route == "css/app.css");
    }

    private BlazorNativeHost Start(StaticWebAssets assets, Action<BlazorNativeHostBuilder> configure)
    {
        BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault();
        builder.StaticWebAssets = assets;
        configure(builder);
        BlazorNativeHost host = builder.Build();
        var text = (TextPort)TextPorts.Vendored;
        host.Start(text, new GlyphCache(text));
        Frame(host);
        Frame(host);
        return host;
    }

    /// <summary>What the host does before a frame, then the page brought up to date as <see cref="UiPage.Render"/> does.</summary>
    private static void Frame(BlazorNativeHost host)
    {
        host.Pump();
        host.Page.Refresh();
        host.Page.View.Update(Width, Height);
    }

    private static void Navigate(BlazorNativeHost host, string uri)
    {
        host.Renderer.Dispatcher.InvokeAsync(() => host.Navigation.NavigateTo(uri)).GetAwaiter().GetResult();
        Frame(host);
    }

    private static void PumpUntil(BlazorNativeHost host, Func<bool> done)
    {
        for (int i = 0; i < 400 && !done(); i++)
        {
            Thread.Sleep(5);
            Frame(host);
        }
        Assert.True(done());
    }

    private static Element Id(BlazorNativeHost host, string id) => host.Page.Document.GetElementById(id)!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWholeDocumentLoadsItsAssetsByTheirFingerprintedNames(bool development)
    {
        using BlazorNativeHost host = Start(development ? Development() : Published(), builder => builder.RootComponents.AddDocument<HostedAssets>());
        Element head = host.Page.Document.DocumentElement!.FirstElementChild!;
        string[] links = [.. Children(head).Where(e => e.Tag == KnownAtoms.Link).Select(e => e.GetAttribute(KnownAtoms.Href)!)];
        Assert.Equal(["css/app.k0efxlh1wi.css", "TestApp.oz6o3bnsm1.styles.css"], links);               // @Assets[...]
        Assert.Equal(Base, host.Page.BaseLocation);                                                       // BasePath's <base href="/">
        Assert.Equal(0x010203FFu, Id(host, "home").Style!.Color.Rgba);                                   // css/app.css
        Assert.Equal(0x070809FFu, Id(host, "library").Style!.Color.Rgba);                                // the library's bundle, by the app bundle's @import
        Assert.True(host.Page.Images.TryGet(Id(host, "background"), out _, out Images.DecodedImage image));
        Assert.Equal((2, 3), (image.Width, image.Height));
        Assert.DoesNotContain(Messages(host.Page.Diagnostics), d => d.Contains("static web assets"));
    }

    private static IEnumerable<Element> Children(Element parent)
    {
        for (Element e = parent.FirstElementChild; e != null; e = e.NextElementSibling)
            yield return e;
    }

    [Fact]
    public void TheHostPageIsTheBuildsCopyThroughTheManifest()
    {
        using BlazorNativeHost host = Start(Development(), builder =>
        {
            builder.RootComponents.Add<HostedRoutes>("#app");
            builder.RootComponents.Add<HeadOutlet>("head::after");
        });
        Assert.Equal(Base + "index.html", host.Page.Path);
        Assert.Equal(Base, host.Page.BaseLocation);
        Assert.Equal("Built", host.Page.Document.DocumentElement!.FirstElementChild!.FirstElementChild!.NextElementSibling!.TextContent);
        Assert.Equal(0x010203FFu, Id(host, "home").Style!.Color.Rgba);
        Assert.Equal("Home", host.Renderer.Window.Title);
    }

    [Fact]
    public void SheetsAndImagesAPageGainsLaterLoad()
    {
        using BlazorNativeHost host = Start(Development(), builder => builder.RootComponents.AddDocument<HostedAssets>());
        Element body = host.Page.Document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        Assert.Equal(0u, body.Style!.BackgroundColor.Rgba & 0xFF);
        Navigate(host, "gallery");
        Frame(host);
        Assert.Equal(0x0B0C0DFFu, Id(host, "gallery").Style!.Color.Rgba);                          // HeadContent's link
        Assert.Equal(0x141516FFu, body.Style!.BackgroundColor.Rgba);
        PumpUntil(host, () => host.Page.Images.TryGet(Id(host, "picture"), out _, out _));
        Assert.True(host.Page.Images.TryGet(Id(host, "picture"), out _, out Images.DecodedImage picture));
        Assert.Equal((3, 2), (picture.Width, picture.Height));
        Assert.False(host.Page.Loading);
        Navigate(host, "");
        Frame(host);
        Assert.Equal(0u, body.Style!.BackgroundColor.Rgba & 0xFF);                                   // the sheet went with the page
        Assert.Equal(0x010203FFu, Id(host, "home").Style!.Color.Rgba);
    }

    [Fact]
    public void AnImageWhoseSourceChangesLoadsTheNewOne()
    {
        using BlazorNativeHost host = Start(Development(), builder => builder.RootComponents.AddDocument<HostedAssets>());
        Element background = Id(host, "background");
        background.SetAttribute(KnownAtoms.Src, "images/picture.png");
        Frame(host);
        PumpUntil(host, () => host.Page.Images.TryGet(background, out _, out Images.DecodedImage image) && image.Width == 3);
        background.SetAttribute(KnownAtoms.Src, "images/missing.png");
        Frame(host);
        PumpUntil(host, () => !host.Page.Loading);
        Assert.False(host.Page.Images.TryGet(background, out _, out _));
        Assert.Contains(Messages(host.Page.Diagnostics), d => d.Contains("images/missing.png"));
    }

    /// <summary>The other origin's requests: answered here, so nothing reaches the network.</summary>
    private sealed class Remote : HttpMessageHandler
    {
        public readonly List<Uri> Requests = new List<Uri>();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("remote") });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTemplatesHttpClientReadsTheAppsFiles(bool development)
    {
        var remote = new Remote();
        using BlazorNativeHost host = Start(development ? Development() : Published(), builder =>
        {
            builder.RootComponents.AddDocument<HostedAssets>();
            // The WebAssembly template's line, as it is, but for the handler that keeps the test off the network.
            builder.Services.AddScoped(sp => new HttpClient(remote) { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
        });
        HttpClient client = host.Services.GetRequiredService<HttpClient>();
        Assert.Equal(Base, client.BaseAddress!.AbsoluteUri);
        Assert.Equal("""[{"summary":"Mild"}]""", await client.GetStringAsync("sample-data/weather.json"));
        HttpResponseMessage file = await client.GetAsync("css/app.k0efxlh1wi.css");
        Assert.Equal("text/css", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("sample-data/missing.json")).StatusCode);
        Assert.Equal("remote", await client.GetStringAsync("https://api.example.com/forecast"));
        Assert.Equal([new Uri("https://api.example.com/forecast")], remote.Requests);
    }

    [Fact]
    public async Task AClientRegisteredByTypeIsServedToo()
    {
        using BlazorNativeHost host = Start(Development(), builder =>
        {
            builder.RootComponents.AddDocument<HostedAssets>();
            builder.Services.AddSingleton<HttpClient>();
        });
        var client = host.Services.GetRequiredService<HttpClient>();
        Assert.Equal("""[{"summary":"Mild"}]""", await client.GetStringAsync(Base + "sample-data/weather.json"));
    }
}
