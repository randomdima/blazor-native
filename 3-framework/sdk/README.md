# uidemo: a Blazor Native example (preview)

Build desktop apps from Razor components that run on Blazor Native's own HTML and CSS engine. There is no browser, WebView or JavaScript: the engine lays out and draws everything itself through Vulkan. The same build runs on Linux (Wayland or X11) and on Windows.

This folder is a complete .NET project. It shows what the engine can do: dashboards, forms, a data grid, widgets, events, scrolling, and the scenarios its performance was tested with, each showing what a change cost. It does not need the Blazor Native sources.

## What is in this folder

- `UiDemo.csproj` and the `.cs` and `.razor` files: the example app.
- `lib/`: the Blazor Native assemblies with their XML docs, `Vortice.Vulkan.dll`, the fonts, `BlazorNative.targets`, and `BlazorNative.Fonts.targets`, which it imports to choose the fonts. The project file imports `BlazorNative.targets`, and that is all it needs to use the assemblies.
- `Directory.Build.props` and `Directory.Build.targets`: empty. They keep the build settings of any folder above this one out of this project.
- `.vscode/`: for Visual Studio Code with the C# extension. Launch profiles run the app in Release (the default) or Debug under the debugger; tasks build it, publish it with NativeAOT into `out/`, and run that executable.

## Requirements

- **The .NET 11 SDK.** Run `dotnet --list-sdks` to check: it should list `11.0.x`.
- **A GPU driver with Vulkan.** Current AMD, NVIDIA and Intel drivers include it.
- **Windows:** Windows 10 or 11, x64.
- **Linux:** a desktop session, either Wayland (GNOME, KDE) or X11 (Xfce, MATE, Cinnamon).

## Running the example

In a terminal in this folder:

```sh
dotnet run
```

`dotnet run -- 10` closes the app after 10 seconds. To stop it earlier, close the window or press Ctrl+C.

The Tests tab shows what each change cost. Those figures come from the engine's diagnostics, which uidemo turns on in the first line of `Program.cs`. They are off in every other app unless you turn them on: remove that line when you copy this project for your own app.

If something the app needs is missing, the app says what is missing and how to install it, then stops. To list everything it found, set `BLAZOR_NATIVE_CHECK=1` before starting it (`BLAZOR_NATIVE_CHECK=1 dotnet run` on Linux; `set BLAZOR_NATIVE_CHECK=1` first on Windows).

## Starting your own app

The quickest way is to copy this folder and change it: rename `UiDemo.csproj` and its `AssemblyName`, and replace the `.cs` and `.razor` files with your own. Keep `lib/`.

From scratch, an app needs three files, plus the `lib/` folder from here.

`MyApp.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
  <Import Project="lib/BlazorNative.targets" />
</Project>
```

The import references the UI assemblies and the ASP.NET Core shared framework, and copies the fonts next to your app. Do not add a `FrameworkReference` to `Microsoft.AspNetCore.App` yourself: the import already does, and a second one is an error.

`Program.cs`, with the page the app renders into:

```csharp
using BlazorNative.Components;

const string Shell = """
    <!DOCTYPE html>
    <html><head><style>
    body { margin: 0; font-family: sans-serif; }
    .box { margin: 40px; padding: 20px; border-radius: 8px; background: #eef2ff; }
    </style></head>
    <body><div id="app"></div></body></html>
    """;

return RazorHost.Run<MyApp.Counter>("myapp", Shell, seconds: 0);
```

`Counter.razor`, the root component:

```razor
@using Microsoft.AspNetCore.Components.Web
<div class="box">
    <p>Clicked @count times</p>
    <button @onclick="() => count++">Click</button>
</div>
@code {
    int count;
}
```

`RazorHost.Run` renders the component into the element with id `app` (change it with `containerId`) and runs until the window closes, or for `seconds` when that is above 0. Its `configureServices` argument registers the services your components `@inject`. It prints startup and frame timings to the console.

## What works, and what does not

Components work as in Blazor: parameters, child content, `@bind`, `EventCallback`, cascading values, `@key`, lifecycle methods, and async handlers. These events are raised: `onclick`, `oninput`, `onchange`, `onfocus`, `onblur`, `onkeydown`, `onkeyup`, `onwheel`, and the `onmouse…` and `onpointer…` families. `:preventDefault` and `:stopPropagation` work.

The engine supports a large part of CSS, including flexbox, transitions, animations, transforms, `position`, `overflow` scrolling, `:hover`, `:focus-visible` and `:target`. UiDemo is the best guide to what renders well: if something you need is not in it, try it in a small page first.

Not available:

- JavaScript and JS interop (`IJSRuntime`): there is no script engine.
- `NavigationManager` and routing, and `HeadOutlet`.
- Images other than PNG.

Style sheets (`<link rel="stylesheet" href="app.css">` in the page's `<head>`) and images (`<img src="logo.png">`) load from files next to the app. Add them to your project with `CopyToOutputDirectory="PreserveNewest"` so that they land there.

Known limitations:

- **Windows:** the window's content does not update while you drag or resize it.
- **High-DPI screens (scaling above 100 %):** on Linux under Wayland the app draws at the screen's scale, and text is sharp. On Windows, on X11 and on Android it draws at 100 %, so it looks small or is enlarged by the system and soft.
- **Copy and paste** works only inside the app.
- **Typing:** input methods (for Chinese, Japanese or Korean) are not supported. Dead keys and compose sequences are supported under Wayland, not on X11.

## Shipping your app

`UiDemo.csproj` sets `PublishAot`: `dotnet run` and `dotnet build` run the app under the JIT as usual, and `dotnet publish` compiles it with NativeAOT into one executable that needs no .NET installed.

On Linux:

```sh
dotnet publish -c Release -r linux-x64 -o out
```

On Windows:

```sh
dotnet publish -c Release -r win-x64 -o out
```

NativeAOT compiles only for the system it runs on: build the Windows executable on Windows and the Linux one on Linux. Ship `out/uidemo` (`uidemo.exe` on Windows) with the `fonts` folder next to it; the other files in `out` (`uidemo.dbg`, or `uidemo.pdb` on Windows) are debug symbols, not needed to run it. Users start it as any program: `./uidemo` on Linux.

uidemo's executable is about 6.6 MB on linux-x64, and its fonts 1.2 MB; zipped with this README, about 3.7 MB. Its first frame is up about 60–70 ms after the program starts, against 270 ms under the JIT, since nothing is compiled while it runs.

What NativeAOT needs to build:

- **Linux:** clang and zlib's development files (`sudo dnf install clang zlib-devel` on Fedora, `sudo apt install clang zlib1g-dev` on Debian and Ubuntu).
- **Windows:** Visual Studio 2022 or later, or its Build Tools, with the "Desktop development with C++" workload.
- **Both:** the first publish downloads the NativeAOT compiler's packages from NuGet.

What `lib/BlazorNative.targets` does for NativeAOT: it shows trim warnings one by one, so that your code's show where they arise, but folds and silences those of ASP.NET Core's Components assembly, which reads component types back by reflection. That is safe here because every component is made through Razor's typed calls. It also keeps your app's assembly whole, so that a component only reached by reflection (`DynamicComponent`) is not trimmed away. If your app uses reflection itself and the publish warns about it, fix the warnings: what they name may be missing from the executable.

The executable keeps every desktop platform it was built with, so the Linux one chooses Wayland or X11 when it starts, as under the JIT.

`BlazorNativeFonts` in the project file lists the fonts the app uses (file names in `lib/fonts` without `.ttf`); only those are copied next to it. Leave it out to copy them all. An app that takes Blazor Native from its packages instead of `lib/` sets it the same way. uidemo uses no italics, so it leaves out the italic faces; a missing italic is drawn with the upright face.

Two switches make the executable smaller, at a cost. Add them to the project file to use them:

- `<InvariantGlobalization>true</InvariantGlobalization>`: numbers and dates are formatted the same way whatever the user's language, and the program no longer needs the system's ICU library on Linux.
- `<StackTraceSupport>false</StackTraceSupport>`: about 0.25 MB smaller; a crash shows addresses instead of method names.

To ship without NativeAOT instead, as files that run on the .NET 11 runtime and ASP.NET Core 11 runtime your users install from Microsoft's .NET download page:

```sh
dotnet publish -c Release -p:PublishAot=false -o out
```

Users start that build with `dotnet uidemo.dll`. Keep the `fonts` folder next to it. That one folder runs on both Linux and Windows. To open its window faster (about 40% less time to the first frame), publish it for one system with ReadyToRun; the folder then runs on that system only:

```sh
dotnet publish -c Release -r linux-x64 --self-contained false -p:PublishAot=false -p:PublishReadyToRun=true -o out
```

Use `-r win-x64` for Windows.

## Licences

The fonts in `lib/fonts/` are the Liberation fonts, under the SIL Open Font License (`lib/fonts/LICENSE`). `Vortice.Vulkan.dll` is under the MIT licence.
