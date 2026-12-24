using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;
using BlazorNative.App;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Mirror;

namespace BlazorNative.Components;

/// <summary>
/// A host app's views of other apps (Mirror-Plan.md N6): apps registered by name, each started as a view (its startup
/// unchanged, <see cref="UiViewConnection"/>) on a thread of its own when a frame of the host's page first shows
/// <c>/apps/{name}/</c>, or when <see cref="Open"/>ed; shown through the page's <see cref="MirrorViews"/>, whose batches wake
/// the host; closed from either side.
/// </summary>
/// <remarks>
/// <para>
/// The host app's native startup registers its apps (<see cref="BlazorNativeHostBuilder.Views"/>) and reaches the views
/// through its own services, never its components, which show a view with an <c>iframe</c> alone (Hosting-Model-Plan.md §2).
/// URLs under <c>/apps/{name}/</c> on the host's page, a view's own sheets, images and fonts among them, are read through
/// the guest's static web assets (Embedding-Requirements.md ER18); the rest through the host's.
/// </para>
/// <para>
/// The guests run in the host's process: an app added by path in a collectible load context of its own, with its own copy
/// of the engine, unloaded after its view closes (<see cref="BlazorStaticCaches.Forget"/>); one added by assembly or by
/// its startup in the host's context, sharing the engine's statics. Another process is not reached (Tech-Debt W36).
/// </para>
/// <para>Used on the host's UI thread; apps are added before it starts.</para>
/// </remarks>
public sealed class BlazorNativeViews : IDisposable
{
    private readonly Dictionary<string, Registered> _apps = new Dictionary<string, Registered>(StringComparer.Ordinal);
    private readonly Dictionary<string, UiView> _open = new Dictionary<string, UiView>(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IResourcePort> _assets = new ConcurrentDictionary<string, IResourcePort>(StringComparer.Ordinal);
    private MirrorViews _mirror;
    private readonly List<(string Name, string Start)> _openAtAttach = new List<(string, string)>();
    private UiPage _page;
    private ITextPort _text;

    /// <summary>An app: its startup in the host's context, or its main assembly's path for a context of its own.</summary>
    private sealed record Registered(Func<string[], int> Main, string AppName, string AppDirectory, string Path);

    /// <summary>The views open, in the order they were opened.</summary>
    public IReadOnlyList<UiView> Views => _views;

    private readonly List<UiView> _views = new List<UiView>();

    /// <summary>The names of the apps that can be opened.</summary>
    public IReadOnlyCollection<string> Apps => _apps.Keys;

    /// <summary>Raised on the host's UI thread when a view opened, its title, icon or URL changed, or it closed or ended.</summary>
    public event Action<UiView> Changed;

    /// <summary>
    /// Adds the app named <paramref name="name"/> by its startup, in the host's own context: <paramref name="main"/> runs, as
    /// the view, on a thread of its own each time the view opens, and its return ends it. <paramref name="appName"/> and
    /// <paramref name="appDirectory"/> say where its static web assets are (<see cref="UiViewConnection"/>), which it
    /// registers as it starts. It shares the engine's statics with the host.
    /// </summary>
    public void Add(string name, Func<string[], int> main, string appName = null, string appDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(main);
        _ = new UiViewConnection(name, MirrorChannel.CreatePair().Guest);           // the name checked
        _apps[name] = new Registered(main, appName, appDirectory, null);
    }

    /// <summary>Adds the app whose entry point is <paramref name="app"/>'s, in the host's own context (<see cref="Add(string, Func{string[], int}, string, string)"/>).</summary>
    public void Add(string name, Assembly app)
    {
        MethodInfo entry = app.EntryPoint ?? throw new ArgumentException($"{app.GetName().Name} has no entry point", nameof(app));
        Add(name, args => Invoke(entry, args), app.GetName().Name, Path.GetDirectoryName(app.Location));
    }

    /// <summary>
    /// Adds the app built at <paramref name="appPath"/> (its main assembly): each time its view opens, it is loaded into a
    /// collectible load context of its own with the engine's assemblies beside it, as os.net loads each app (only the
    /// framework is shared: .NET's and ASP.NET Core's), and its entry point runs as the view; the host reads its static web
    /// assets from its directory. After the view closes the context is unloaded (<see cref="UiView.Unloaded"/>).
    /// </summary>
    [RequiresUnreferencedCode("loads an app's assemblies and runs its entry point by reflection")]
    public void Add(string name, string appPath)
    {
        _ = new UiViewConnection(name, MirrorChannel.CreatePair().Guest);
        string path = Path.GetFullPath(appPath);
        _apps[name] = new Registered(null, Path.GetFileNameWithoutExtension(path), Path.GetDirectoryName(path), path);
    }

    private static int Invoke(MethodInfo entry, string[] args)
    {
        try
        {
            object result = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [args]);
            return result switch
            {
                int code => code,
                Task<int> task => task.GetAwaiter().GetResult(),
                Task task => Done(task),
                _ => 0,
            };
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }

        static int Done(Task task)
        {
            task.GetAwaiter().GetResult();
            return Environment.ExitCode;
        }
    }

    /// <summary>The open view named <paramref name="name"/>, if any.</summary>
    public UiView this[string name] => _open.TryGetValue(name, out UiView view) ? view : null;

    /// <summary>
    /// Opens the view of the app named <paramref name="name"/>, starting it at <paramref name="startPath"/> (relative to the
    /// view's base; its base when null), or gives the one open; null for an app not added. Frames whose <c>src</c> is under
    /// <see cref="UiView.Source"/> show it, its guest following the rest of their <c>src</c>. Asked before the host's page
    /// exists (a component rendering the whole document is made before it), it opens once the page does, and is null now.
    /// </summary>
    public UiView Open(string name, string startPath = null)
    {
        if (_open.TryGetValue(name, out UiView open))
            return open;
        if (!_apps.TryGetValue(name, out Registered app))
            return null;
        if (_mirror == null)
        {
            if (!_openAtAttach.Exists(waiting => waiting.Name == name))
                _openAtAttach.Add((name, startPath));
            return null;
        }
        (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
        AssemblyLoadContext context = app.Path != null ? new GuestContext(name, app.AppDirectory) : null;
        var connection = new UiViewConnection(name, guest, app.AppName, app.AppDirectory) { AssetsRegistered = assets => _assets[name] = assets, StartPath = startPath };
        StaticWebAssets found = context != null ? StaticWebAssets.Find(app.AppDirectory, app.AppName, connection.BaseAddress) : null;
        if (found is { Layout: StaticWebAssetsLayout.None })
        {
            _assets[name] = new ViewFiles(connection.BaseAddress, app.AppDirectory);    // a DOM-API app's files beside it
            found = null;
        }
        else if (found != null)
            _assets[name] = found;                                  // paths the host reads (ER18)
        string start = string.IsNullOrEmpty(startPath) ? null : connection.BaseAddress + startPath.TrimStart('/');
        var applier = new MirrorApplier(host, _text, _page.Diagnostics, _page.Resources, connection.BaseAddress, start);
        if (found != null)
            applier.LocationChanged += based => _assets[name] = found.At(based.Location);     // its host page's base, below the view's root
        var view = new UiView(this, name, applier, context);
        applier.HeadChanged += _ => Changed?.Invoke(view);
        applier.UrlChanged += _ => Changed?.Invoke(view);
        applier.Trouble += (_, trouble) => Troubled(view, trouble);
        view.Arrivals = host.OnArrival(_page.Wake);
        _open.Add(name, view);
        _views.Add(view);
        _mirror.Add(view.Source, applier);
        var parts = host.PeerParts;
        Func<int> run = context == null ? () => UiViewConnection.Run(connection, () => app.Main([]))
            : () => RunInContext(context, app, name, startPath, parts);
        view.Thread = new Thread(() => RunGuest(name, run, guest))
        {
            IsBackground = true,
            Name = "view " + name,
        };
        view.Thread.Start();
        Changed?.Invoke(view);
        return view;
    }

    /// <remarks>
    /// An app that did not close its view says why it ended through <paramref name="channel"/>, the guest's end in the
    /// host's context, so its reason is the host's encoding even where the app's engine never loaded. A view the app's
    /// mirror closed has its end of the queues closed already, and the host reads nothing after that.
    /// </remarks>
    private static void RunGuest(string name, Func<int> run, MirrorChannel channel)
    {
        string reason = null;
        try
        {
            int code = run();
            if (code != 0)
                Console.WriteLine($"view {name}: its app ended with {code}");
            reason = MirrorGuest.EndedReason(code);
        }
        catch (Exception e)
        {
            Console.WriteLine($"view {name}: its app failed: {e}");
            reason = MirrorGuest.FailedReason(e);
        }
        finally
        {
            MirrorGuest.Close(channel, reason);
        }
    }

    /// <summary>
    /// The app's entry point in its own context, as the view: the guest's end of the channel and the connection made there
    /// from the BCL's parts alone (<see cref="MirrorChannel.PeerParts"/>), as its engine's types are not the host's.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "a context exists only for an app added by path, which requires unreferenced code")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "as above: the app's own copies of the engine's types, found by name")]
    private static int RunInContext(AssemblyLoadContext context, Registered app, string name, string startPath,
        (ConcurrentQueue<byte[]> Inbox, ConcurrentQueue<byte[]> Outbox, ManualResetEventSlim Arrived, ManualResetEventSlim PeerArrived) parts)
    {
        try
        {
            Assembly main = context.LoadFromAssemblyPath(app.Path);
            Type channelType = context.LoadFromAssemblyName(new AssemblyName("BlazorNative.Mirror")).GetType("BlazorNative.Mirror.MirrorChannel", throwOnError: true);
            object channel = Activator.CreateInstance(channelType, parts.Inbox, parts.Outbox, parts.Arrived, parts.PeerArrived);
            MethodInfo entry = main.EntryPoint ?? throw new InvalidOperationException($"{app.Path} has no entry point");
            Func<int> startup = () => Invoke(entry, []);
            Assembly components = context.LoadFromAssemblyName(new AssemblyName("BlazorNative.Components"));
            if (AssemblyLoadContext.GetLoadContext(components) != context)
            {
                // An app on the DOM API has no components beside it, and would get the host's: its own engine's seat instead.
                Type seatType = context.LoadFromAssemblyName(new AssemblyName("BlazorNative.App")).GetType("BlazorNative.App.UiViewSeat", throwOnError: true);
                object seat = Activator.CreateInstance(seatType, channel, UiViewConnection.ViewBase(name));
                return (int)seatType.GetMethod(nameof(UiViewSeat.Run))!.MakeGenericMethod(typeof(int)).Invoke(null, [seat, startup])!;
            }
            Type connectionType = components.GetType("BlazorNative.Components.UiViewConnection", throwOnError: true);
            object connection = Activator.CreateInstance(connectionType, name, channel, app.AppName, app.AppDirectory);
            connectionType.GetProperty(nameof(UiViewConnection.StartPath))!.SetValue(connection, startPath);
            return (int)connectionType.GetMethod(nameof(UiViewConnection.Run))!.MakeGenericMethod(typeof(int)).Invoke(null, [connection, startup])!;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }

    private void Troubled(UiView view, MirrorTrouble trouble)
    {
        switch (trouble)
        {
            case MirrorTrouble.Ended:
                Console.WriteLine($"view {view.Name}: ended: {view.Applier.EndReason}");
                Forget(view);
                break;
            case MirrorTrouble.Refused:
                Console.WriteLine($"view {view.Name}: closed: {view.Applier.EndReason}");
                Forget(view);
                break;
            case MirrorTrouble.Hung:
                Console.WriteLine($"view {view.Name}: its app has not answered for {view.Applier.HangMilliseconds} ms");
                break;
            case MirrorTrouble.Flooding:
                Console.WriteLine($"view {view.Name}: its app sends more than the host applies: closed");
                view.Close();
                break;
        }
    }

    /// <summary>Closes the view from the host's side: the guest is told and ends; its context, if it has one, unloads after.</summary>
    internal void Close(UiView view)
    {
        if (!_open.TryGetValue(view.Name, out UiView open) || open != view)
            return;
        view.Applier.Close();
        Forget(view);
    }

    private void Forget(UiView view)
    {
        _open.Remove(view.Name);
        _views.Remove(view);
        _mirror.Remove(view.Source);
        _assets.TryRemove(view.Name, out _);
        view.Arrivals?.Dispose();
        Changed?.Invoke(view);
        if (view.Context is { } context)
            view.Unloaded = Task.Run(() => Unload(view.Thread, context));
        else
            view.Unloaded = Task.Run(() => view.Thread.Join());
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "a context exists only for an app added by path, which requires unreferenced code")]
    private static void Unload(Thread thread, AssemblyLoadContext context)
    {
        thread.Join();
        BlazorStaticCaches.Forget(context);
        context.Unload();
    }

    /// <summary>The views' resource port over the host page's: URLs under <c>/apps/{name}/</c> to that guest's static web assets.</summary>
    internal IResourcePort Resources(IResourcePort host) => new AppsResources(host, _assets);

    /// <summary>Shows the views in <paramref name="page"/>'s frames, laid out with <paramref name="text"/>: applied before each update, told after it, the host woken by their batches.</summary>
    internal void Attach(UiPage page, ITextPort text)
    {
        if (_mirror != null)
            throw new InvalidOperationException("the views are shown in a page already");
        (_page, _text) = (page, text);
        _mirror = new MirrorViews(page.Interaction) { Opening = OpenAt };
        Action before = page.BeforeUpdate, after = page.AfterUpdate;
        page.BeforeUpdate = () =>
        {
            before?.Invoke();
            _mirror.Apply();
        };
        page.AfterUpdate = () =>
        {
            after?.Invoke();
            _mirror.Shown();
        };
        foreach ((string name, string start) in _openAtAttach)
            Open(name, start);
        _openAtAttach.Clear();
    }

    /// <summary>
    /// On a pass of the host's loop, drawing or not: what the guests sent taken, so a host that does not draw (minimised,
    /// suspended) still bounds it (<see cref="MirrorViews.Take"/>).
    /// </summary>
    internal void Take() => _mirror?.Take();

    /// <summary>The page's views by source, once attached.</summary>
    internal MirrorViews Mirror => _mirror;

    /// <summary>Some view has something to apply or tell its guest: the host should draw a frame.</summary>
    internal bool WantsFrame => _mirror?.WantsFrame == true;

    private const string AppsPrefix = "/apps/";

    /// <summary>A frame's path no view holds: the app it names under <c>/apps/{name}/</c>, opened at the rest of the path.</summary>
    private void OpenAt(string path)
    {
        if (!path.StartsWith(AppsPrefix, StringComparison.Ordinal))
            return;
        int end = path.IndexOf('/', AppsPrefix.Length);
        string name = Uri.UnescapeDataString(end < 0 ? path[AppsPrefix.Length..] : path[AppsPrefix.Length..end]);
        if (name.Length > 0)
            Open(name, end < 0 ? null : path[(end + 1)..]);
    }

    /// <summary>Closes every view (the host is ending); their guests end on their threads.</summary>
    public void Dispose()
    {
        foreach (UiView view in _views.ToArray())
            view.Close();
    }

    /// <summary>A guest's context: the framework is the host's; the app's assemblies, the engine's among them, come from its directory.</summary>
    private sealed class GuestContext(string name, string directory) : AssemblyLoadContext("view " + name, isCollectible: true)
    {
        private static readonly HashSet<string> Shared = SharedNames();

        protected override Assembly Load(AssemblyName assembly)
        {
            if (Shared.Contains(assembly.Name))
                return null;
            string path = Path.Combine(directory, assembly.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }

        /// <summary>The framework's assemblies (.NET's, ASP.NET Core's): the platform's trusted assemblies not beside the host.</summary>
        private static HashSet<string> SharedNames()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string own = Path.GetFullPath(AppContext.BaseDirectory);
            foreach (string file in (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Path.GetFullPath(file).StartsWith(own, StringComparison.Ordinal))
                    names.Add(Path.GetFileNameWithoutExtension(file));
            }
            return names;
        }
    }

    /// <summary>The host page's port, with each guest's static web assets under its view's base.</summary>
    private sealed class AppsResources(IResourcePort host, ConcurrentDictionary<string, IResourcePort> guests) : IResourcePort
    {
        public byte[] Load(string url, string documentLocation) => PortFor(url, documentLocation).Load(url, documentLocation);

        public string Locate(string url, string documentLocation) => PortFor(url, documentLocation).Locate(url, documentLocation);

        public void Forget(string url, string documentLocation) => PortFor(url, documentLocation).Forget(url, documentLocation);

        public int Version => host.Version;

        public int VersionOf(string location) => PortFor(location, null).VersionOf(location);

        private IResourcePort PortFor(string url, string documentLocation)
        {
            if (guests.IsEmpty || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return host;
            Uri absolute = documentLocation != null && Uri.TryCreate(documentLocation, UriKind.Absolute, out Uri at) && Uri.TryCreate(at, url, out Uri resolved) ? resolved
                : Uri.TryCreate(url, UriKind.Absolute, out Uri plain) ? plain : null;
            if (absolute == null || !absolute.AbsoluteUri.StartsWith(BlazorNativeHost.Origin + "apps/", StringComparison.Ordinal))
                return host;
            string path = absolute.AbsolutePath;
            int end = path.IndexOf('/', AppsPrefix.Length);
            return end > AppsPrefix.Length && guests.TryGetValue(Uri.UnescapeDataString(path[AppsPrefix.Length..end]), out IResourcePort guest) ? guest : host;
        }
    }
}

/// <summary>
/// A view a host app shows (<see cref="BlazorNativeViews"/>): another app's page under <see cref="Source"/>, its window's
/// concepts as the host sees them.
/// </summary>
public sealed class UiView
{
    private readonly BlazorNativeViews _views;

    internal UiView(BlazorNativeViews views, string name, MirrorApplier applier, AssemblyLoadContext context)
        => (_views, Name, Applier, Context) = (views, name, applier, context);

    /// <summary>The app's name among the host's views: the view is <c>/apps/{name}/</c>.</summary>
    public string Name { get; }

    /// <summary>The path frames name the view by, <c>/apps/{name}/</c>.</summary>
    public string Source => "/apps/" + Name + "/";

    /// <summary>The applier that shows the guest's document in the host's frames.</summary>
    public MirrorApplier Applier { get; }

    /// <summary>The guest's title: its head's (<c>PageTitle</c>); null before its first batch, or without one.</summary>
    public string Title => Applier.Title;

    /// <summary>
    /// The guest's icon (its <c>link rel="icon"</c>), which the host's page reads through the guest's assets; null for none.
    /// On the views' origin it is a path (<c>/apps/{name}/icon.svg</c>), so an <c>img</c> of the host's page shows it both
    /// natively and in a web mirror's viewer, where that origin is not reached (Tech-Debt W51); elsewhere (a <c>data:</c>
    /// URL) it is the URL as the guest's head resolves.
    /// </summary>
    public string Icon => Applier.Icon is { } icon && icon.StartsWith(BlazorNativeHost.Origin, StringComparison.Ordinal) ? icon[(BlazorNativeHost.Origin.Length - 1)..] : Applier.Icon;

    /// <summary>Where the guest's navigation is (its address, under <see cref="Source"/>), as a browser's frame's <c>contentWindow.location</c>; null before its first batch.</summary>
    public string Url => Applier.Url;

    /// <summary>Whether the host showed the view in its last frame (Embedding-Requirements.md ER8).</summary>
    public bool Visible => Applier.Visible;

    /// <summary>Open, closed by the host, or ended by the guest.</summary>
    public MirrorState State => Applier.State;

    /// <summary>Done once the guest's thread has ended and, for an app loaded by path, its context was unloaded; null while open.</summary>
    public Task Unloaded { get; internal set; }

    /// <summary>Closes the view from the host's side: the guest is told, and ends.</summary>
    public void Close() => _views.Close(this);

    internal AssemblyLoadContext Context { get; }
    internal Thread Thread { get; set; }
    internal IDisposable Arrivals { get; set; }
}
