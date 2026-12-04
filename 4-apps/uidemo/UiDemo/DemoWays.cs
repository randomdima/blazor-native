namespace UiDemo;

/// <summary>The ways to run the demo that the Modes tab lists: commands run in the project's folder, and how each stops or turns off.</summary>
public static class DemoWays
{
    public sealed record Way(string Title, string Text, string[] Commands, string Off);

    public static readonly Way[] All =
    [
        new Way("Native window", null, ["dotnet run -c Release"], "Stop: close the window, or Ctrl+C."),
        new Way("Web mirror, beside the window",
            "On by default in this demo, on 127.0.0.1 at a free port: open the URL the app prints, or the one shown here. Another address or port:",
            ["BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:8123 dotnet run -c Release"],
            "Off: BLAZOR_NATIVE_WEB_MIRROR=off; or remove AddWebMirror from Program.cs; -p:BlazorNativeWebMirror=false builds without it."),
        new Way("Headless, a server for browsers", null, ["BLAZOR_NATIVE_PLATFORM=Headless dotnet run -c Release"],
            "No window; browsers use it through the mirror. Stop: Ctrl+C."),
        new Way("Other machines", null, ["BLAZOR_NATIVE_WEB_MIRROR=0.0.0.0:8123 dotnet run -c Release"],
            "Every interface: anyone on the network can see and use the app. Plain HTTP, no login."),
        new Way("WebAssembly, in any browser", null, ["dotnet publish -c Release -p:BlazorNative=false -o out-web"],
            "Serve out-web/wwwroot with any static file server. Each browser runs its own copy; nothing native runs."),
        new Way("All at once", null, ["dotnet run -c Release -p:UiDemoWeb=true"],
            "The window, the mirror at the URL it prints, and the WebAssembly build at /web/ on the same address. Add BLAZOR_NATIVE_PLATFORM=Headless for no window."),
    ];
}
