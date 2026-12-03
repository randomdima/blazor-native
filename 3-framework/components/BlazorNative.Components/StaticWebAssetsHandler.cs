using System.Net;
using System.Net.Http.Headers;
using BlazorNative.App;

namespace BlazorNative.Components;

/// <summary>
/// An <see cref="HttpClient"/> handler for a native app's own base address (Hosting-Model-Plan.md HM3): a GET or HEAD of a
/// URL on the base is answered from the app's static web assets (the WebAssembly template's Weather page reads
/// <c>sample-data/weather.json</c> so), 404 when there is none; every other request goes to the inner client, as plain .NET.
/// </summary>
/// <remarks>
/// <see cref="BlazorNativeHostBuilder.Build"/> puts it under every <see cref="HttpClient"/> the app registers, so the
/// template's <c>AddScoped(sp => new HttpClient { BaseAddress = ... })</c> works unchanged (<see cref="Wrap"/>).
/// </remarks>
public sealed class StaticWebAssetsHandler(StaticWebAssets assets, HttpMessageInvoker inner = null) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _inner = inner ?? new HttpClient();

    /// <summary>
    /// A client that serves <paramref name="assets"/> and sends the rest through <paramref name="client"/>: its base address,
    /// timeout, buffer size, version and default headers copied. Disposing it disposes <paramref name="client"/>.
    /// </summary>
    public static HttpClient Wrap(HttpClient client, StaticWebAssets assets)
    {
        var wrapped = new HttpClient(new StaticWebAssetsHandler(assets, client))
        {
            BaseAddress = client.BaseAddress,
            Timeout = client.Timeout,
            MaxResponseContentBufferSize = client.MaxResponseContentBufferSize,
            DefaultRequestVersion = client.DefaultRequestVersion,
            DefaultVersionPolicy = client.DefaultVersionPolicy,
        };
        foreach (KeyValuePair<string, IEnumerable<string>> header in client.DefaultRequestHeaders)
            wrapped.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        return wrapped;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Local(request) is { } local ? Task.FromResult(local) : _inner.SendAsync(Copy(request), cancellationToken);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        => Local(request) ?? _inner.Send(Copy(request), cancellationToken);

    /// <summary>The answer from the assets for a request on the base; null for one that goes to the network.</summary>
    private HttpResponseMessage Local(HttpRequestMessage request)
    {
        string url = request.RequestUri?.AbsoluteUri;
        if (url == null || !assets.IsWithinBase(url))
            return null;
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed) { RequestMessage = request };
        if (!assets.TryFind(url, out string file, out string contentType))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request, ReasonPhrase = $"not among the app's static web assets ({assets.Layout})" };
        HttpContent content = request.Method == HttpMethod.Head ? new ByteArrayContent([]) : new ByteArrayContent(File.ReadAllBytes(file));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        if (request.Method == HttpMethod.Head)
            content.Headers.ContentLength = new FileInfo(file).Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content };
    }

    /// <summary>The request as a new message: an <see cref="HttpClient"/> refuses one another client has sent.</summary>
    private static HttpRequestMessage Copy(HttpRequestMessage request)
    {
        var copy = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Content = request.Content,
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (KeyValuePair<string, object> option in request.Options)
            ((IDictionary<string, object>)copy.Options)[option.Key] = option.Value;
        return copy;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}
