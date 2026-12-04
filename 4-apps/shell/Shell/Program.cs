using BlazorNative.Components;
using BlazorNative.WebMirror;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shell;

// shell [--Apps:NAME=PATH ...] [--Seconds=N]: a strip of tabs showing other apps' pages as views (Mirror-Plan.md N6). Each
// app is a stock Blazor app found by path, started by its own startup as a view of the shell's page; by default uidemo and
// counter, from beside the shell's build.
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
ShellStartup.Configure(builder);
int seconds = builder.Configuration.GetValue("Seconds", 0);
return builder.Build().Run(seconds);

/// <summary>The shell's native startup: its page, its apps and the native side of <see cref="IAppViews"/>.</summary>
public static class ShellStartup
{
    /// <summary>The apps shown when the configuration names none: (name, project folder, assembly).</summary>
    private static readonly (string Name, string Project, string Assembly)[] Defaults = [("uidemo", "UiDemo", "uidemo"), ("counter", "Counter", "counter")];

    public static void Configure(BlazorNativeHostBuilder builder)
    {
        builder.RootComponents.AddDocument<ShellPage>();
        builder.Services.AddSingleton<IAppViews, NativeAppViews>();
        // The web mirror offered off: configuration turns it on (BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0), each view a frame there.
        builder.Services.AddWebMirror(options => options.Enabled = false);
        var apps = builder.Configuration.GetSection("Apps").GetChildren().Select(app => (app.Key, Path: app.Value)).ToList();
        if (apps.Count == 0)
        {
            foreach ((string name, string project, string assembly) in Defaults)
            {
                if (FindApp(project, assembly) is { } path)
                    apps.Add((name, path));
                else
                    Console.WriteLine($"shell: {assembly}.dll is not beside the shell's build: give its path with --Apps:{name}=PATH");
            }
        }
        foreach ((string name, string path) in apps)
            builder.Views.Add(name, Path.GetFullPath(path, BlazorNative.App.UiHost.AppDirectory));
    }

    /// <summary>
    /// An app's main assembly beside the shell's: in the samples package (<c>apps/{Project}/</c>), or in the build's output
    /// (<c>build/bin/{Project}/{Configuration}/{TargetFramework}/</c>, its runtime's folder first for an app built by
    /// BlazorNative.Sdk, as UiDemo is: <c>…/{TargetFramework}/linux-x64/</c>).
    /// </summary>
    private static string FindApp(string project, string assembly)
    {
        string here = BlazorNative.App.UiHost.AppDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string framework = Path.GetFileName(here), configuration = Path.GetFileName(Path.GetDirectoryName(here));
        string built = Path.GetFullPath(Path.Combine(here, "..", "..", "..", project, configuration, framework));
        string[] candidates =
        [
            Path.Combine(here, "..", project, assembly + ".dll"),
            .. Directory.Exists(built) ? Directory.GetDirectories(built).Order(StringComparer.Ordinal).Select(runtime => Path.Combine(runtime, assembly + ".dll")) : [],
            Path.Combine(built, assembly + ".dll"),
        ];
        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }
}
