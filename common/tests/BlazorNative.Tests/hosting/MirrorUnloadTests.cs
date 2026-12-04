using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using BlazorNative.Components;
using BlazorNative.Mirror;

namespace BlazorNative.Tests;

/// <summary>
/// A guest in a collectible load context (Mirror-Plan.md N5, ER17), as each app on os.net loads the engine in its own: UiDemo
/// and its own copies of the engine's assemblies, reached only by reflection and the channel's BCL parts, shown in a host
/// here; once its view closes, the context unloads.
/// </summary>
[Collection(TextPorts.Collection)]
public class MirrorUnloadTests
{
    private sealed class GuestContext(string directory) : AssemblyLoadContext("guest", isCollectible: true)
    {
        /// <summary>The engine's assemblies and the app load here, each its own copy; the framework and packages come from the default context.</summary>
        protected override Assembly Load(AssemblyName name)
        {
            string path = Path.Combine(directory, name.Name + ".dll");
            return (name.Name!.StartsWith("BlazorNative", StringComparison.Ordinal) && name.Name != "BlazorNative.Tests" || name.Name == "uidemo") && File.Exists(path)
                ? LoadFromAssemblyPath(path) : null;
        }
    }

    [Fact]
    public void AGuestInACollectibleContextUnloadsAfterItsViewCloses()
    {
        WeakReference context = ShowAndClose(out string nested);
        Assert.Contains("page-dashboard", nested);
        for (int i = 0; i < 20 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive, "the guest's load context is still alive");
    }

    /// <summary>
    /// A routed guest (the Counter template: a <c>Router</c> over its assembly) as a view of the shell, by path: its context
    /// unloads too. The router's table is cached on <c>RouteTableFactory.Instance</c>, an instance field of a static singleton,
    /// which held the guest's assembly until <see cref="BlazorStaticCaches.Forget"/> looked inside such objects.
    /// </summary>
    [Fact]
    public void ARoutedGuestUnloadsAfterItsViewCloses()
    {
        WeakReference context = OpenAndCloseRouted();
        for (int i = 0; i < 20 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive, "the routed guest's load context is still alive");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndCloseRouted()
    {
        using BlazorNativeHost host = ViewSeamTests.StartShell(builder => builder.Configuration["Apps:counter"] = ViewSeamTests.Built("Counter", "counter"));
        BlazorNativeViews views = ViewSeamTests.Views(host);
        ViewSeamTests.Until(host, () => views["counter"]?.Title == "Counter: 0", "the routed view's page");
        UiView view = views["counter"]!;
        var context = (AssemblyLoadContext)typeof(UiView).GetProperty("Context", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        view.Close();
        Assert.True(ViewSeamTests.Ended(view.Unloaded!), "the guest's thread did not end, or its context was not unloaded");
        return new WeakReference(context);
    }

    /// <summary>Starts UiDemo in its own context, shows it in a host frame, closes the view from the host; leaves nothing of the guest on the stack.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShowAndClose(out string nested)
    {
        var context = new GuestContext(AppContext.BaseDirectory);
        var host = new MirrorHost(1280, 800);
        object guest = StartGuest(context, host);
        MethodInfo pump = guest.GetType().GetMethod("PumpMirrored")!;
        host.Settle(() => (bool)pump.Invoke(guest, null)!);
        nested = FeedReplica.Describe(host.NestedDocument);
        Assert.NotSame(typeof(Dom.Document).Assembly, guest.GetType().GetProperty("Renderer")!.PropertyType.GetProperty("Document")!.PropertyType.Assembly);
        host.Applier.Close();
        pump.Invoke(guest, null);                                               // the guest sees the close
        object mirror = guest.GetType().GetProperty("Mirror")!.GetValue(guest)!;
        Assert.True((bool)mirror.GetType().GetProperty("Closed")!.GetValue(mirror)!);
        ((IDisposable)mirror).Dispose();
        ((IDisposable)guest).Dispose();
        Assert.True(BlazorStaticCaches.Forget(context) > 0, "Blazor's caches held none of the guest's types");    // the host's call (Mirror-Plan N6)
        context.Unload();
        return new WeakReference(context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object StartGuest(AssemblyLoadContext context, MirrorHost host)
    {
        Assembly components = context.LoadFromAssemblyName(new AssemblyName("BlazorNative.Components"));
        Assembly mirrorAssembly = context.LoadFromAssemblyName(new AssemblyName("BlazorNative.Mirror"));
        Assembly app = context.LoadFromAssemblyName(new AssemblyName("uidemo"));
        Type builderType = components.GetType("BlazorNative.Components.BlazorNativeHostBuilder")!;
        object builder = builderType.GetMethod("CreateDefault")!.Invoke(null, [null])!;
        builderType.GetProperty("HostPageMarkup")!.SetValue(builder, UiDemoPage.Markup);
        app.GetType("UiDemo.DemoServices")!.GetMethod("AddDemoServices")!.Invoke(null, [builderType.GetProperty("Services")!.GetValue(builder)]);
        object roots = builderType.GetProperty("RootComponents")!.GetValue(builder)!;
        roots.GetType().GetMethod("Add", [typeof(Type), typeof(string)])!.Invoke(roots, [app.GetType("UiDemo.DemoRoot"), "#app"]);
        object guest = builderType.GetMethod("Build")!.Invoke(builder, null)!;
        // The guest's end made again in its own context from BCL parts alone: its channel type is not ours.
        (var inbox, var outbox, var arrived, var peerArrived) = host.GuestChannel.PeerParts;
        object channel = Activator.CreateInstance(mirrorAssembly.GetType("BlazorNative.Mirror.MirrorChannel")!, outbox, inbox, peerArrived, arrived)!;
        guest.GetType().GetMethod("StartMirrored")!.Invoke(guest, [channel]);
        return guest;
    }
}
