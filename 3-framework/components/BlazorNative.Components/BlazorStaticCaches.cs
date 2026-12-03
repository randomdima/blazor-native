using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace BlazorNative.Components;

/// <summary>
/// Blazor's static caches by component type (Mirror-Plan.md N5, N6): activators, property writers, render modes, cascading
/// parameters and change detection keep a guest's component types for the process's life, so a guest's load context would
/// never unload. A hot reload clears them only while metadata updates are on, which they are not in an app.
/// </summary>
public static class BlazorStaticCaches
{
    /// <summary>
    /// Removes what <paramref name="context"/>'s assemblies left in Blazor's static caches, so the context can unload once its
    /// app has ended: every hot reload handler's <c>ClearCache</c> in the default context first (reflection's caches among them), then every entry of a static dictionary of Blazor's
    /// assemblies (<c>Microsoft.AspNetCore.Components*</c>) whose key or value is the context's (a type, an assembly, an
    /// object, or a tuple holding one). By name rather than by field, so a release that moves a cache is still covered;
    /// <c>MirrorUnloadTests</c> checks each release. The number of entries removed.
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
        foreach (Assembly assembly in AssemblyLoadContext.Default.Assemblies)
        {
            if (!assembly.GetName().Name!.StartsWith("Microsoft.AspNetCore.Components", StringComparison.Ordinal))
                continue;
            foreach (Type type in assembly.GetTypes())
            {
                if (type.ContainsGenericParameters)
                    continue;
                foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType.ContainsGenericParameters || field.IsLiteral || field.GetValue(null) is not IDictionary dictionary)
                        continue;
                    var stale = new List<object>();
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        if (Of(context, entry.Key) || Of(context, entry.Value))
                            stale.Add(entry.Key);
                    }
                    foreach (object key in stale)
                        dictionary.Remove(key);
                    removed += stale.Count;
                }
            }
        }
        return removed;
    }

    private static bool Of(AssemblyLoadContext context, object value) => value switch
    {
        null => false,
        Type type => Of(context, type.Assembly) || type.IsGenericType && type.GetGenericArguments().Any(a => Of(context, a)),
        Assembly assembly => AssemblyLoadContext.GetLoadContext(assembly) == context,
        ITuple tuple => Enumerable.Range(0, tuple.Length).Any(i => Of(context, tuple[i])),
        _ => AssemblyLoadContext.GetLoadContext(value.GetType().Assembly) == context,
    };
}
