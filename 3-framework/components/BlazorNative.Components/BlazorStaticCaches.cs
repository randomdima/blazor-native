using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace BlazorNative.Components;

/// <summary>
/// Blazor's static caches by component type (Mirror-Plan.md N5, N6): activators, property writers, render modes, cascading
/// parameters, change detection and the router's route tables keep a guest's component types for the process's life, so a
/// guest's load context would never unload. A hot reload clears them only while metadata updates are on, which they are not
/// in an app.
/// </summary>
public static class BlazorStaticCaches
{
    private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const BindingFlags Instances = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>How far into Blazor's objects a cache is looked for, and into a key or value for the context's parts.</summary>
    private const int Depth = 2;

    /// <summary>
    /// Removes what <paramref name="context"/>'s assemblies left in Blazor's static caches, so the context can unload once its
    /// app has ended: every hot reload handler's <c>ClearCache</c> in the default context first (reflection's caches among
    /// them), then every entry of a dictionary of Blazor's assemblies (<c>Microsoft.AspNetCore.Components*</c>) held by a
    /// static field, or by an instance field of an object of Blazor's that a static field holds (a singleton's cache, such as
    /// <c>RouteTableFactory.Instance</c>'s route tables), whose key or value is the context's: a type, an assembly, an
    /// object, or a tuple, a struct of Blazor's or a set holding one. By name rather than by field, so a release that moves a
    /// cache is still covered; <c>MirrorUnloadTests</c> checks each release, with a guest that routes and one that does
    /// not. The number of entries removed.
    /// </summary>
    /// <remarks>Call after the app's last render, on any thread; Blazor's caches are concurrent dictionaries, and another app's entries are kept.</remarks>
    [RequiresUnreferencedCode("reads Blazor's private static fields")]
    public static int Forget(AssemblyLoadContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        int removed = 0;
        foreach (Assembly assembly in AssemblyLoadContext.Default.Assemblies)
        {
            // The runtime's own (reflection's) caches too, which hold the types the caches below held.
            foreach (MetadataUpdateHandlerAttribute handler in assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
                handler.HandlerType.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])])?.Invoke(null, [null]);
        }
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (Assembly assembly in AssemblyLoadContext.Default.Assemblies)
        {
            if (!IsBlazors(assembly))
                continue;
            foreach (Type type in assembly.GetTypes())
            {
                if (type.ContainsGenericParameters)
                    continue;
                foreach (FieldInfo field in type.GetFields(Statics))
                {
                    if (!field.FieldType.ContainsGenericParameters && !field.IsLiteral)
                        removed += Clean(context, field.GetValue(null), seen, 0);
                }
            }
        }
        return removed;
    }

    /// <summary>The context's entries removed from <paramref name="held"/> if it is a dictionary, else from the dictionaries an object of Blazor's holds.</summary>
    [RequiresUnreferencedCode("reads Blazor's private instance fields")]
    private static int Clean(AssemblyLoadContext context, object held, HashSet<object> seen, int depth)
    {
        if (held == null || held.GetType().IsValueType || !seen.Add(held))
            return 0;
        if (held is IDictionary dictionary)
        {
            var stale = new List<object>();
            foreach (DictionaryEntry entry in dictionary)
            {
                if (Of(context, entry.Key, 0) || Of(context, entry.Value, 0))
                    stale.Add(entry.Key);
            }
            foreach (object key in stale)
                dictionary.Remove(key);
            return stale.Count;
        }
        if (depth >= Depth || !IsBlazors(held.GetType().Assembly))
            return 0;
        int removed = 0;
        for (Type type = held.GetType(); type != null && IsBlazors(type.Assembly); type = type.BaseType)
        {
            foreach (FieldInfo field in type.GetFields(Instances))
                removed += Clean(context, field.GetValue(held), seen, depth + 1);
        }
        return removed;
    }

    private static bool IsBlazors(Assembly assembly) => assembly.GetName().Name!.StartsWith("Microsoft.AspNetCore.Components", StringComparison.Ordinal);

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "a struct of Blazor's own, read only as Forget reads its caches")]
    private static bool Of(AssemblyLoadContext context, object value, int depth) => value switch
    {
        null or string => false,
        Type type => Of(context, type.Assembly, depth) || type.IsGenericType && type.GetGenericArguments().Any(a => Of(context, a, depth)),
        Assembly assembly => AssemblyLoadContext.GetLoadContext(assembly) == context,
        ITuple tuple => Enumerable.Range(0, tuple.Length).Any(i => Of(context, tuple[i], depth)),
        _ when AssemblyLoadContext.GetLoadContext(value.GetType().Assembly) == context => true,
        // A key such as the router's RouteKey: the app's assembly and a set of the others.
        _ when depth < Depth && value.GetType().IsValueType && IsBlazors(value.GetType().Assembly)
            => value.GetType().GetFields(Instances).Any(f => Of(context, f.GetValue(value), depth + 1)),
        ISet<Assembly> assemblies => assemblies.Any(a => Of(context, a, depth)),
        _ => false,
    };
}
