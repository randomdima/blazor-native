using BlazorNative.App;
using BlazorNative.Images;
using BlazorNative.Mirror;

namespace BlazorNative.Components;

/// <summary>
/// The view seam (Mirror-Plan.md N6, Embedding-Requirements.md ER15): what a runtime gives an app that is to start as a view
/// of another app's page instead of opening a window. The app's startup is unchanged: <see cref="BlazorNativeHostBuilder"/>
/// and <see cref="RazorHost"/> find the connection (<see cref="Current"/>), base the app at <c>/apps/{name}/</c>, start it
/// headless as a guest over <see cref="Channel"/> and register its static web assets with its host; its run returns when the
/// view closes, from either side.
/// </summary>
/// <remarks>
/// A runtime makes the choice: a host running guests in its own process sets the connection for the guest's startup on the
/// guest's thread (<see cref="Run"/>, as <see cref="BlazorNativeViews"/> does); another transport (a socket, os.net's
/// exports) makes a <see cref="MirrorChannel"/> end of its own and does the same. Window concepts map onto the view: the
/// title is the head's (<c>PageTitle</c>), the icon its <c>link rel="icon"</c>, <c>UiWindow.Close</c> closes the view, the
/// viewport, the device pixel ratio and whether the view is shown come with the host's frames.
/// </remarks>
public sealed class UiViewConnection
{
    [ThreadStatic]
    private static UiViewConnection t_current;

    /// <param name="name">The view's name: its URL is <c>/apps/{name}/</c> on the shared origin.</param>
    /// <param name="channel">The guest's end of the view's channel.</param>
    /// <param name="appName">The app's name, its static web assets' (<c>{appName}.staticwebassets.*.json</c>); null: the entry assembly's.</param>
    /// <param name="appDirectory">Where the app's files are; null: <c>UiHost.AppDirectory</c>.</param>
    public UiViewConnection(string name, MirrorChannel channel, string appName = null, string appDirectory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.AsSpan().IndexOfAny('/', '?', '#') >= 0)
            throw new ArgumentException($"a view's name is one URL segment: '{name}'", nameof(name));
        (Name, Channel, AppName, AppDirectory) = (name, channel ?? throw new ArgumentNullException(nameof(channel)), appName, appDirectory);
    }

    /// <summary>The connection the app starting on this thread is to run as, if any: a runtime's choice (<see cref="Run"/>).</summary>
    public static UiViewConnection Current => t_current;

    public string Name { get; }

    public MirrorChannel Channel { get; }

    public string AppName { get; }

    public string AppDirectory { get; }

    /// <summary>
    /// Where the app starts, relative to the view's base (<c>weather?day=2</c>): the rest of the frame's <c>src</c> below
    /// <c>/apps/{name}/</c>, as a browser's frame loads it (Tech-Debt S103); null or empty for the base.
    /// </summary>
    public string StartPath { get; init; }

    /// <summary>The view's base address, <c>{origin}apps/{name}/</c>: the app's own, its links and assets under it.</summary>
    public string BaseAddress => ViewBase(Name);

    /// <summary>The base address of the view named <paramref name="name"/>.</summary>
    public static string ViewBase(string name) => BlazorNativeHost.Origin + "apps/" + name + "/";

    /// <summary>
    /// Called on the guest's thread as it starts, with what serves its static web assets (Embedding-Requirements.md ER18):
    /// in one process the resolver itself, which the host reads its view's sheets, images and fonts through; another
    /// transport carries it as it chooses (paths the host reads, bytes in the batches).
    /// </summary>
    public Action<IResourcePort> AssetsRegistered { get; init; }

    internal void Register(IResourcePort assets) => AssetsRegistered?.Invoke(assets);

    /// <summary>
    /// Runs <paramref name="startup"/> (an app's entry point) on this thread as the view <paramref name="connection"/> names:
    /// an app on the DOM API that calls <c>UiHost.Run</c> itself runs its page as the view too (<see cref="UiViewSeat"/>).
    /// </summary>
    public static T Run<T>(UiViewConnection connection, Func<T> startup)
    {
        ArgumentNullException.ThrowIfNull(startup);
        UiViewConnection previous = t_current;
        t_current = connection;
        try
        {
            UiViewSeat seat = connection == null ? null : new UiViewSeat(connection.Channel, connection.BaseAddress) { AssetsRegistered = connection.Register };
            return UiViewSeat.Run(seat, startup);
        }
        finally
        {
            t_current = previous;
        }
    }
}
