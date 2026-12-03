using System.Reflection;
using System.Runtime.ExceptionServices;
using Android.Content;
using BlazorNative.App;

namespace BlazorNative.AndroidHost;

/// <summary>
/// The app this APK packs (the runtime option <see cref="AppData"/>, from the `Android` target's `App`): its assembly is in the
/// APK; its files, which the engine reads from disk, are assets copied into the app's files directory once per install.
/// </summary>
internal static class PackedApp
{
    private const string AppData = "BlazorNative.Android.App";
    private const string Stamp = ".installed";

    public static string Name => AppContext.GetData(AppData) as string ?? throw new InvalidOperationException($"the APK names no app ({AppData})");

    /// <summary>
    /// Copies the assets (the fonts, the app's wwwroot) where the engine looks for the app's files, when this install has
    /// not yet; a wwwroot of an earlier install goes first, so no file it dropped stays.
    /// </summary>
    public static void Prepare(Context context)
    {
        string directory = context.FilesDir!.AbsolutePath;
        string installed = File.GetLastWriteTimeUtc(context.ApplicationInfo!.SourceDir!).Ticks.ToString();
        string stamp = Path.Combine(directory, Stamp);
        if (!File.Exists(stamp) || File.ReadAllText(stamp) != installed)
        {
            if (Directory.Exists(Path.Combine(directory, "wwwroot")))
                Directory.Delete(Path.Combine(directory, "wwwroot"), recursive: true);
            foreach (string folder in (string[])["fonts", "wwwroot"])
                Copy(context.Assets!, folder, directory);
            File.WriteAllText(stamp, installed);
        }
        AppContext.SetData(UiHost.AppDirectoryData, directory);
    }

    /// <summary>An asset folder and its subfolders into <paramref name="directory"/>: a name the asset manager lists children of is a folder.</summary>
    private static void Copy(Android.Content.Res.AssetManager assets, string folder, string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, folder));
        foreach (string name in assets.List(folder) ?? [])
        {
            string path = $"{folder}/{name}";
            if (assets.List(path) is { Length: > 0 })
            {
                Copy(assets, path, directory);
                continue;
            }
            using Stream asset = assets.Open(path);
            using FileStream copy = File.Create(Path.Combine(directory, path));
            asset.CopyTo(copy);
        }
    }

    /// <summary>Runs the app's entry point on this thread; its exit code.</summary>
    public static int Run()
    {
        MethodInfo main = Assembly.Load(Name).EntryPoint ?? throw new InvalidOperationException($"{Name} has no entry point");
        try
        {
            object code = main.Invoke(null, main.GetParameters().Length == 1 ? [Array.Empty<string>()] : []);
            return code is int exit ? exit : 0;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }
}
