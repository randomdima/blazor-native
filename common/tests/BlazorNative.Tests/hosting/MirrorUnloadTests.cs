using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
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
        ClearFrameworkCaches();
        for (int i = 0; i < 20 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive, "the guest's load context is still alive");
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
        builderType.GetProperty("HostPageMarkup")!.SetValue(builder, app.GetType("UiDemo.DemoShell")!.GetField("Html")!.GetValue(null));
        object roots = builderType.GetProperty("RootComponents")!.GetValue(builder)!;
        roots.GetType().GetMethod("Add", [typeof(Type), typeof(string)])!.Invoke(roots, [app.GetType("UiDemo.DemoRoot"), "#app"]);
        object guest = builderType.GetMethod("Build")!.Invoke(builder, null)!;
        // The guest's end made again in its own context from BCL parts alone: its channel type is not ours.
        (var inbox, var outbox, var arrived, var peerArrived) = host.GuestChannel.PeerParts;
        object channel = Activator.CreateInstance(mirrorAssembly.GetType("BlazorNative.Mirror.MirrorChannel")!, outbox, inbox, peerArrived, arrived)!;
        guest.GetType().GetMethod("StartMirrored")!.Invoke(guest, [channel]);
        return guest;
    }

    /// <summary>
    /// Blazor's static caches by component type (activators, property writers, render modes, cascading parameters, change
    /// detection) hold a guest's component types for the process's life: a hot reload clears them only when metadata updates
    /// are on, which they are not here. A guest's entries are removed from every static dictionary of the default context's
    /// assemblies (Tech-Debt W35), after the handlers a hot reload calls.
    /// </summary>
    private static void ClearFrameworkCaches()
    {
        foreach (Assembly assembly in AssemblyLoadContext.Default.Assemblies)
        {
            foreach (MetadataUpdateHandlerAttribute handler in assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
                handler.HandlerType.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])])?.Invoke(null, [null]);
            string name = assembly.GetName().Name!;
            if (name.StartsWith("BlazorNative", StringComparison.Ordinal) || name.StartsWith("xunit", StringComparison.Ordinal) || name == "uidemo")
                continue;
            foreach (Type type in assembly.GetTypes())
            {
                if (type.ContainsGenericParameters)
                    continue;
                foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (field.FieldType.ContainsGenericParameters || field.GetValue(null) is not System.Collections.IDictionary dictionary)
                        continue;
                    var stale = new List<object>();
                    foreach (System.Collections.DictionaryEntry entry in dictionary)
                    {
                        if (OfGuest(entry.Key) || OfGuest(entry.Value))
                            stale.Add(entry.Key);
                    }
                    foreach (object key in stale)
                        dictionary.Remove(key);
                }
            }
        }
    }

    private static bool OfGuest(object value) => value switch
    {
        null => false,
        Type type => type.Assembly.IsCollectible || type.IsGenericType && type.GetGenericArguments().Any(a => a.Assembly.IsCollectible),
        Assembly assembly => assembly.IsCollectible,
        ITuple tuple => Enumerable.Range(0, tuple.Length).Any(i => OfGuest(tuple[i])),
        _ => value.GetType().Assembly.IsCollectible,
    };
}
