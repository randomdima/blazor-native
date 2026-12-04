using BlazorNative.Images;
using BlazorNative.Mirror;

namespace BlazorNative.App;

/// <summary>
/// The view seam below the components (Mirror-Plan.md N6): an app on the DOM API that calls <see cref="UiHost.Run"/>
/// itself, started as a view of another app's page, runs its page as that view instead of opening a window. The runtime
/// sets it for the app's startup on the app's thread (<see cref="Run"/>); BlazorNative.Components' <c>UiViewConnection</c>
/// sets it with its own, and a host loads an app without the components with this alone.
/// </summary>
/// <param name="channel">The guest's end of the view's channel.</param>
/// <param name="baseAddress">The view's base, <c>{origin}apps/{name}/</c>.</param>
public sealed class UiViewSeat(MirrorChannel channel, string baseAddress)
{
    [ThreadStatic]
    private static UiViewSeat t_current;

    /// <summary>The seat the app starting on this thread is to run as, if any.</summary>
    public static UiViewSeat Current => t_current;

    public MirrorChannel Channel { get; } = channel ?? throw new ArgumentNullException(nameof(channel));

    public string BaseAddress { get; } = baseAddress ?? throw new ArgumentNullException(nameof(baseAddress));

    /// <summary>Called with what serves the page's files under <see cref="BaseAddress"/> as the app starts (Embedding-Requirements.md ER18).</summary>
    public Action<IResourcePort> AssetsRegistered { get; init; }

    /// <summary>Runs <paramref name="startup"/> (an app's entry point) on this thread as the view <paramref name="seat"/> names.</summary>
    public static T Run<T>(UiViewSeat seat, Func<T> startup)
    {
        ArgumentNullException.ThrowIfNull(startup);
        UiViewSeat previous = t_current;
        t_current = seat;
        try
        {
            return startup();
        }
        finally
        {
            t_current = previous;
        }
    }

    /// <summary>
    /// <paramref name="page"/> as this view: the files beside it registered with the host, every event marked for the host
    /// to send back (its listeners are added in code), then its document mirrored over <see cref="Channel"/> until either
    /// side closes the view, or for <paramref name="seconds"/> when above 0. The page is never styled or laid out here: the
    /// host does that. Its address is the view's base, as such an app has no routes.
    /// </summary>
    internal int RunPage(string app, UiPage page, int seconds)
    {
        AssetsRegistered?.Invoke(new ViewFiles(BaseAddress, Path.GetDirectoryName(Path.GetFullPath(page.Path))));
        Console.WriteLine($"{app}: a view at {BaseAddress}, no window");
        if (page.Document.DocumentElement is { } root)
            MirrorGuest.ListenToEverything(root);
        using var timeout = seconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds)) : null;
        using CancellationTokenRegistration stopping = timeout?.Token.Register(Channel.Wake) ?? default;
        var mirror = new MirrorGuest(page.Document, Channel);
        try
        {
            mirror.SetLocation(BaseAddress, BaseAddress);
            mirror.Flush();
            while (!mirror.Closed && timeout?.IsCancellationRequested != true)
            {
                mirror.Receive();
                if (mirror.TakeFrameShown())
                    page.BeforeFrame?.Invoke();
                mirror.Flush(wantsFrame: page.WantsFrame?.Invoke() == true);
                if (!mirror.Closed)
                    Channel.Wait(Timeout.Infinite);
            }
        }
        catch (Exception e)
        {
            MirrorGuest.Close(Channel, MirrorGuest.FailedReason(e));    // before the mirror's own close says only that it closed
            throw;
        }
        finally
        {
            mirror.Dispose();
            Channel.Close();
        }
        return 0;
    }
}

/// <summary>Files under a directory served at a base URL: a view's files when the app has no static web assets (an app on the DOM API).</summary>
public sealed class ViewFiles(string baseAddress, string directory) : IResourcePort
{
    private readonly Uri _base = new Uri(baseAddress.EndsWith('/') ? baseAddress : baseAddress + "/");

    public string Locate(string url, string documentLocation)
    {
        Uri relativeTo = documentLocation != null && Uri.TryCreate(documentLocation, UriKind.Absolute, out Uri document) ? document : _base;
        return Uri.TryCreate(relativeTo, url, out Uri absolute) ? absolute.GetLeftPart(UriPartial.Query) : url;
    }

    /// <exception cref="FileNotFoundException">The URL is not under the base, or names no file there.</exception>
    public byte[] Load(string url, string documentLocation)
    {
        if (DataUrl.Is(url))
            return DataUrl.Decode(url, out _);
        string located = Locate(url, documentLocation);
        if (!Uri.TryCreate(located, UriKind.Absolute, out Uri absolute) || !absolute.AbsoluteUri.StartsWith(_base.AbsoluteUri, StringComparison.Ordinal))
            throw new FileNotFoundException($"{located} is not under the view's base {_base}: resources are local", located);
        string relative = Uri.UnescapeDataString(absolute.AbsolutePath[_base.AbsolutePath.Length..]);
        string file = Path.GetFullPath(Path.Combine(directory, relative));
        if (!file.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new FileNotFoundException($"{located} leaves the view's files", located);
        return File.ReadAllBytes(file);
    }
}
