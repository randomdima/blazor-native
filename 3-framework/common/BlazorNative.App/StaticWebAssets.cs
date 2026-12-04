using System.IO.Enumeration;
using System.Text.Json;
using BlazorNative.Images;

namespace BlazorNative.App;

/// <summary>How an app's static web assets are laid out beside it (<see cref="StaticWebAssets"/>).</summary>
public enum StaticWebAssetsLayout
{
    /// <summary>Neither layout: no asset is found.</summary>
    None,

    /// <summary>A build's (<c>dotnet build</c>, <c>run</c>): <c>{App}.staticwebassets.runtime.json</c> maps URLs into the project, <c>obj/</c>, the NuGet cache and libraries.</summary>
    Development,

    /// <summary>A publish's: the files under <c>wwwroot/</c> beside the app.</summary>
    Published,
}

/// <summary>
/// The resolver from URLs on an app's base to its static web assets, as its build laid them out (Hosting-Model-Plan.md
/// HM3, §9 HM1): the app's own <c>wwwroot</c>, its scoped CSS bundle, libraries' assets under <c>_content/{Library}/</c>
/// and the framework's, by the development manifest or under the published <c>wwwroot/</c>, whichever is beside the app.
/// A route of the endpoints manifest, fingerprinted ones among them, names its file; compressed variants are skipped.
/// </summary>
/// <remarks>
/// <para>
/// It is the page's resource port: stylesheets, their <c>@import</c>s, images and frames load through it; the host's
/// <c>HttpClient</c> handler reads the same files. A URL elsewhere (another origin, outside the base) is not served:
/// resources are local (Hosting-Model-Plan.md §2).
/// </para>
/// <para>Read once at startup and immutable after, so it is read from any thread (images decode on the thread pool).</para>
/// </remarks>
public sealed class StaticWebAssets : IResourcePort
{
    private readonly Uri _base;
    private readonly string[] _roots = [];                      // the development manifest's content roots
    private readonly Node _tree;                                // its tree by URL segment
    private readonly string _webRoot;                           // the published wwwroot
    private readonly Dictionary<string, Endpoint> _routes = new Dictionary<string, Endpoint>(StringComparer.OrdinalIgnoreCase);
    private readonly List<StaticWebAssetLabel> _labels = new List<StaticWebAssetLabel>();

    private StaticWebAssets(string baseAddress, string runtimeManifest, string webRoot, string endpointsManifest)
    {
        _base = new Uri(baseAddress.EndsWith('/') ? baseAddress : baseAddress + "/", UriKind.Absolute);
        if (runtimeManifest != null)
        {
            Layout = StaticWebAssetsLayout.Development;
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(runtimeManifest));
            _roots = [.. manifest.RootElement.GetProperty("ContentRoots").EnumerateArray().Select(root => root.GetString())];
            _tree = Node.Read(manifest.RootElement.GetProperty("Root"));
        }
        else if (webRoot != null)
        {
            Layout = StaticWebAssetsLayout.Published;
            _webRoot = Path.GetFullPath(webRoot);
        }
        if (endpointsManifest != null)
            ReadEndpoints(endpointsManifest);
    }

    /// <summary>
    /// The assets of the app named <paramref name="appName"/> in <paramref name="appDirectory"/>, served at
    /// <paramref name="baseAddress"/>: the development layout when its runtime manifest is there, else the published
    /// <c>wwwroot/</c>, else none (<see cref="StaticWebAssetsLayout.None"/>); with the routes of the endpoints manifest if any.
    /// </summary>
    public static StaticWebAssets Find(string appDirectory, string appName, string baseAddress)
    {
        string runtime = Path.Combine(appDirectory, appName + ".staticwebassets.runtime.json");
        string webRoot = Path.Combine(appDirectory, "wwwroot");
        string endpoints = Path.Combine(appDirectory, appName + ".staticwebassets.endpoints.json");
        return new StaticWebAssets(baseAddress, File.Exists(runtime) ? runtime : null, Directory.Exists(webRoot) ? webRoot : null, File.Exists(endpoints) ? endpoints : null);
    }

    private StaticWebAssets(StaticWebAssets assets, string baseAddress)
    {
        _base = new Uri(baseAddress.EndsWith('/') ? baseAddress : baseAddress + "/", UriKind.Absolute);
        (_roots, _tree, _webRoot, _routes, _labels, Layout) = (assets._roots, assets._tree, assets._webRoot, assets._routes, assets._labels, assets.Layout);
    }

    /// <summary>The same assets served at <paramref name="baseAddress"/>: an app whose host page's <c>base</c> moves it (Tech-Debt W31).</summary>
    public StaticWebAssets At(string baseAddress) => string.Equals(baseAddress, BaseAddress, StringComparison.Ordinal) ? this : new StaticWebAssets(this, baseAddress);

    public StaticWebAssetsLayout Layout { get; }

    /// <summary>The URL the assets are served at, ending in '/': the app's base.</summary>
    public string BaseAddress => _base.AbsoluteUri;

    /// <summary>
    /// The fingerprinted routes by label, from the endpoints manifest: what <c>@Assets["css/app.css"]</c> maps to
    /// (<c>css/app.k0efxlh1wi.css</c>), relative to the base.
    /// </summary>
    public IReadOnlyList<StaticWebAssetLabel> Labels => _labels;

    /// <summary><paramref name="url"/> as an absolute URL, relative to <paramref name="documentLocation"/> (else the base); its fragment dropped.</summary>
    public string Locate(string url, string documentLocation)
    {
        if (DataUrl.Is(url))
            return url;
        Uri relativeTo = documentLocation != null && Uri.TryCreate(documentLocation, UriKind.Absolute, out Uri document) ? document : _base;
        if (!Uri.TryCreate(relativeTo, url, out Uri absolute))
            return url;
        string located = absolute.AbsoluteUri;
        int fragment = located.IndexOf('#');
        return fragment >= 0 ? located[..fragment] : located;
    }

    /// <inheritdoc/>
    /// <remarks>A <c>data:</c> URL is its own content (<see cref="DataUrl"/>), for the loaders that do not read it themselves (sheets, fonts, frames).</remarks>
    /// <exception cref="FileNotFoundException">The URL is not one of the app's assets, or not on its base.</exception>
    /// <exception cref="IOException">A <c>data:</c> URL that does not decode.</exception>
    public byte[] Load(string url, string documentLocation)
    {
        if (DataUrl.Is(url))
        {
            try
            {
                return DataUrl.Decode(url, out _);
            }
            catch (InvalidDataException e)
            {
                throw new IOException(e.Message, e);
            }
        }
        string located = Locate(url, documentLocation);
        return File.ReadAllBytes(FindFile(located) ?? throw new FileNotFoundException(
            IsWithinBase(located) ? $"{located} is not among the app's static web assets ({Layout})" : $"{located} is not on the app's base {BaseAddress}: resources are local", located));
    }

    /// <summary>Whether <paramref name="url"/>, absolute, lies under the base (its scheme, host and port, and path below it).</summary>
    public bool IsWithinBase(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri absolute) && Uri.Compare(absolute, _base, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0
           && absolute.AbsolutePath.StartsWith(_base.AbsolutePath, StringComparison.Ordinal);

    /// <summary>The file an absolute URL on the base names, or null: its route's asset file, else its path, found in the layout.</summary>
    public string FindFile(string url) => Find(url, out _);

    /// <summary>
    /// The file and its media type (the endpoint's <c>Content-Type</c>, else one by the file's extension) an absolute URL
    /// on the base names; false when there is none.
    /// </summary>
    public bool TryFind(string url, out string file, out string contentType)
    {
        file = Find(url, out Endpoint endpoint);
        contentType = file == null ? null : endpoint?.ContentType ?? ContentTypeOf(file);
        return file != null;
    }

    private string Find(string url, out Endpoint endpoint)
    {
        endpoint = null;
        if (!IsWithinBase(url))
            return null;
        var absolute = new Uri(url);
        string path = Uri.UnescapeDataString(absolute.AbsolutePath[_base.AbsolutePath.Length..]);
        string asset = _routes.TryGetValue(path, out endpoint) ? endpoint.AssetFile : path;
        if (asset.Length == 0)
            return null;
        return Layout switch
        {
            StaticWebAssetsLayout.Development => FindDevelopment(asset.Split('/')),
            StaticWebAssetsLayout.Published => FindPublished(asset),
            _ => null,
        };
    }

    /// <summary>
    /// A path in the development manifest's tree: the asset at its node, else the deepest pattern on the way that
    /// matches what follows it (a library's <c>_content/{Library}/**</c>, the app's <c>wwwroot/**</c> at the root).
    /// </summary>
    /// <remarks>An asset wins over a pattern: <c>index.html</c> is the build's filled-in copy, not the project's own under the root's pattern.</remarks>
    private string FindDevelopment(string[] segments)
    {
        string matched = null;
        Node node = _tree;
        for (int i = 0; node != null && i < segments.Length; i++)
        {
            foreach (Pattern pattern in node.Patterns)
            {
                if (pattern.Depth > i || pattern.Root >= _roots.Length)
                    continue;
                string rest = string.Join('/', segments, pattern.Depth, segments.Length - pattern.Depth);
                if (Matches(pattern.Glob, rest) && Under(_roots[pattern.Root], rest) is { } file && File.Exists(file))
                    matched = file;
            }
            node = node.Children != null && node.Children.TryGetValue(segments[i], out Node child) ? child : null;
        }
        if (node?.Asset is { } asset && asset.Root < _roots.Length && Under(_roots[asset.Root], asset.SubPath) is { } found && File.Exists(found))
            return found;
        return matched;
    }

    private string FindPublished(string asset)
        => Under(_webRoot, asset) is { } file && File.Exists(file) ? file : null;

    /// <summary><paramref name="relative"/> under <paramref name="root"/>; null if it would leave it.</summary>
    private static string Under(string root, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(root, relative));
        string prefix = Path.GetFullPath(root);
        if (!prefix.EndsWith(Path.DirectorySeparatorChar))
            prefix += Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>A manifest's glob: <c>**</c> any path; otherwise <c>*</c> and <c>?</c> as in file names.</summary>
    private static bool Matches(string glob, string path)
        => glob == "**" || FileSystemName.MatchesSimpleExpression(glob.Replace("**", "*", StringComparison.Ordinal), path, ignoreCase: false);

    private void ReadEndpoints(string manifest)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(manifest));
        foreach (JsonElement endpoint in document.RootElement.GetProperty("Endpoints").EnumerateArray())
        {
            if (endpoint.TryGetProperty("Selectors", out JsonElement selectors) && selectors.EnumerateArray().Any(s => s.GetProperty("Name").GetString() == "Content-Encoding"))
                continue;                                       // a compressed variant of the route's file
            string route = endpoint.GetProperty("Route").GetString(), contentType = null, label = null, integrity = null;
            foreach (JsonElement header in Items(endpoint, "ResponseHeaders"))
            {
                if (header.GetProperty("Name").GetString() == "Content-Type")
                    contentType = header.GetProperty("Value").GetString();
            }
            foreach (JsonElement property in Items(endpoint, "EndpointProperties"))
            {
                switch (property.GetProperty("Name").GetString())
                {
                    case "label": label = property.GetProperty("Value").GetString(); break;
                    case "integrity": integrity = property.GetProperty("Value").GetString(); break;
                }
            }
            _routes[route] = new Endpoint(endpoint.GetProperty("AssetFile").GetString(), contentType);
            if (label != null)
                _labels.Add(new StaticWebAssetLabel(label, route, integrity));
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string name)
        => element.TryGetProperty(name, out JsonElement items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];

    /// <summary>A media type by extension, for a file no endpoint names.</summary>
    private static string ContentTypeOf(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".css" => "text/css",
        ".html" or ".htm" => "text/html",
        ".js" or ".mjs" => "text/javascript",
        ".json" => "application/json",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".txt" => "text/plain",
        _ => "application/octet-stream",
    };

    private sealed record Endpoint(string AssetFile, string ContentType);

    private readonly record struct Pattern(int Root, string Glob, int Depth);

    /// <summary>A node of the development manifest's tree: <c>{"Children": {...}, "Asset": {...}, "Patterns": [...]}</c>.</summary>
    private sealed class Node
    {
        public Dictionary<string, Node> Children;
        public (int Root, string SubPath)? Asset;
        public Pattern[] Patterns = [];

        public static Node Read(JsonElement element)
        {
            var node = new Node();
            if (element.TryGetProperty("Children", out JsonElement children) && children.ValueKind == JsonValueKind.Object)
            {
                node.Children = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty child in children.EnumerateObject())
                    node.Children[child.Name] = Read(child.Value);
            }
            if (element.TryGetProperty("Asset", out JsonElement asset) && asset.ValueKind == JsonValueKind.Object)
                node.Asset = (asset.GetProperty("ContentRootIndex").GetInt32(), asset.GetProperty("SubPath").GetString());
            if (element.TryGetProperty("Patterns", out JsonElement patterns) && patterns.ValueKind == JsonValueKind.Array)
                node.Patterns = [.. patterns.EnumerateArray().Select(p => new Pattern(p.GetProperty("ContentRootIndex").GetInt32(), p.GetProperty("Pattern").GetString(), p.GetProperty("Depth").GetInt32()))];
            return node;
        }
    }
}

/// <summary>A fingerprinted route of an app's static web assets and the plain path it stands for (its label), with its integrity.</summary>
public sealed record StaticWebAssetLabel(string Label, string Route, string Integrity);
