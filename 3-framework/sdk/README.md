# uidemo: a Blazor Native example (preview)

Build desktop apps from Razor components that run on Blazor Native's own HTML and CSS engine. There is no browser, WebView or JavaScript: the engine lays out and draws everything itself through Vulkan. The same build runs on Linux (Wayland or X11) and on Windows.

This folder is a complete .NET project. It shows what the engine can do: dashboards, forms, a data grid, widgets, events, scrolling, the scenarios its performance was tested with, each showing what a change cost, and the three ways an app runs: natively, mirrored live to browsers, and as a Blazor WebAssembly app. It does not need the Blazor Native sources.

## What is in this folder

- `UiDemo.csproj`, the `.cs` and `.razor` files and `wwwroot/` (its host page and stylesheets): the example app. Its components use only Blazor's API; what they ask of the engine (measuring, frame callbacks, the Tests tab's figures, how the app runs) is behind its own interfaces, `IDemoPage`, `IDemoCosts` and `IDemoHost`, which `EngineServices.cs` implements on the engine and `BrowserServices.cs` in a browser. The project builds natively by default; `-p:BlazorNative=false` builds the same files as a stock Blazor WebAssembly app from Microsoft's packages, into `obj/web` and `bin/web`.
- `lib/`: the Blazor Native assemblies with their XML docs (the web mirror's, `BlazorNative.WebMirror.dll`, among them, its browser script embedded in it), `Vortice.Vulkan.dll`, the fonts, `BlazorNative.targets`, and `BlazorNative.Fonts.targets`, which it imports to choose the fonts. The project file imports `BlazorNative.targets` for the native build, and that is all it needs to use the assemblies.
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

## Ways to run the example

The app's Modes tab shows how it was started, the web mirror's address and its viewers, and these commands; the header shows the short form on every tab. Commands are for Linux, in this folder; on Windows, `set NAME=value` first, then the command.

**Native, in a window:**

```sh
dotnet run -c Release
```

**The web mirror**, on in every native run of uidemo. The app prints `uidemo: web mirror at http://127.0.0.1:PORT/`: open it in a browser on this machine. The browser shows the app's page live, with the same controls in the same state, and a click, a typed value or a key there acts on the app; the window follows. Every browser and the window share one session. uidemo listens on 127.0.0.1 at a free port, so nothing outside this machine reaches it unasked: the mirror has no login. Elsewhere:

```sh
BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:8123 dotnet run -c Release    # a fixed port
BLAZOR_NATIVE_WEB_MIRROR=0.0.0.0:8123 dotnet run -c Release      # every interface: anyone on the network can see and use it
```

**Headless, a server for browsers:** no window, frames drawn off screen through Vulkan; browsers use the app through the mirror. Ctrl+C stops it.

```sh
BLAZOR_NATIVE_PLATFORM=Headless dotnet run -c Release
```

**WebAssembly:** the same components as a stock Blazor WebAssembly app, from Microsoft's packages (the first build downloads them from NuGet). Each browser runs its own copy; nothing native runs.

```sh
dotnet publish -c Release -p:BlazorNative=false -o out-web
```

Serve `out-web/wwwroot` with any static file server.

**All at once:** the window, the mirror, and the WebAssembly build served by the mirror at `/web/` on its address (`http://127.0.0.1:PORT/web/`). The native build publishes the WebAssembly one into `web/` beside it first.

```sh
dotnet run -c Release -p:UiDemoWeb=true
BLAZOR_NATIVE_PLATFORM=Headless dotnet run -c Release -p:UiDemoWeb=true    # the same with no window
```

**Turning the mirror off:**

- for one run: `BLAZOR_NATIVE_WEB_MIRROR=off dotnet run -c Release`;
- in code: remove the `AddWebMirror` call from `Program.cs`;
- in the build: `dotnet run -c Release -p:BlazorNativeWebMirror=false` leaves `BlazorNative.WebMirror.dll` out, and `Program.cs` and `EngineServices.cs` compile without it (`WEB_MIRROR`, which the project defines otherwise).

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

### A Blazor app's startup

An app written for Blazor WebAssembly or Server starts the same way with `BlazorNativeHostBuilder`, which has the shape of WebAssembly's host builder: `Services`, `Configuration`, `Logging`, `HostEnvironment.BaseAddress`, `RootComponents`, then `Build().RunAsync()`. Its components, pages and services stay as they are; only `Program.cs` changes, behind the `BLAZOR_NATIVE` constant. A WebAssembly app keeps its root components, mounted by selector into `wwwroot/index.html`:

```csharp
#if BLAZOR_NATIVE
using BlazorNative.Components;
var builder = BlazorNativeHostBuilder.CreateDefault(args);
#else
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
var builder = WebAssemblyHostBuilder.CreateDefault(args);
#endif
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
await builder.Build().RunAsync();
```

A Blazor Web App, whose `App.razor` renders the whole document (`html`, `head`, `body`), replaces its web host's startup:

```csharp
#if BLAZOR_NATIVE
var builder = BlazorNative.Components.BlazorNativeHostBuilder.CreateDefault(args);
builder.RootComponents.AddDocument<App>();
await builder.Build().RunAsync();
#else
// the web host's startup, unchanged
#endif
```

URLs on the app's address are its static web assets, as the build lays them out: in a `dotnet build` or `run`, the files the development manifest names (`wwwroot`, the scoped CSS bundle, `_content/{Library}/` from referenced libraries); in a `dotnet publish`, the `wwwroot/` beside the app. Stylesheets (with their `@import`s), images and `iframe`s load through them, those a component renders later too; `@Assets["css/app.css"]` gives the fingerprinted name; the WebAssembly host page is the build's copy of `wwwroot/index.html`; and every `HttpClient` the app registers reads the app's own files on its address (the template's `sample-data/weather.json`) and goes to the network for any other host. Nothing from another origin loads into the page.

Natively every component is interactive in the app's process, whatever its `@rendermode` (`[StreamRendering]` too); scoped services live as long as the app. The app's address is `https://blazor-native.invalid/`, one origin for every native app: `NavigationManager`, `Router`, `NavLink`, `FocusOnNavigate` and a not-found page work, and a click on a link within the app navigates in place. Navigation keeps a history as a browser does: Alt+Left and Alt+Right and a mouse's back and forward buttons step through it, each entry keeps its `HistoryEntryState` and its scroll position, and `NavigationLock` holds back and forward too; a navigation to another page scrolls to its top, or to its fragment's element; `NavigateTo` changes the location after it returns, as Blazor WebAssembly's does. A forced load (`forceLoad: true`, `Refresh(true)`) and the error UI's Reload load the app again: its root components rendered anew in a new scope (singletons stay). A host page's `<base href>` sets the app's base, as WebAssembly's does. `PageTitle` sets the window's title (`HeadOutlet`, `HeadContent`), an unhandled error shows `#blazor-error-ui`, and an `AuthenticationStateProvider` registered at startup is what `AuthorizeView` sees. The app starts at its base, or at the route `BlazorNativeHostBuilder.StartPath` names (`BLAZOR_NATIVE_START=counter` in the environment), as a browser's address bar would start it. Its culture is the process's (`LANG` on Linux), as a Blazor Server app's is the server's, where a WebAssembly app takes the browser's language.

Blazor's own templates (`dotnet new blazorwasm`, `dotnet new blazor` with WebAssembly or Server interactivity), changed only as above, render their Home, Counter and Weather pages natively as Chromium renders them, within the engine's reference budgets, and Counter's button counts in both.

### The app's page in a browser too (preview)

A native app can serve its live page to browsers while its window stays open: the web mirror. Each browser shows the same controls in the same state and follows every change. A click, a typed value or a key in the browser runs the app's handlers, and the window follows. Layout, fonts and pixels are each side's own. Turn it on in the native startup:

```csharp
#if BLAZOR_NATIVE
var builder = BlazorNative.Components.BlazorNativeHostBuilder.CreateDefault(args);
BlazorNative.WebMirror.WebMirrorServices.AddWebMirror(builder.Services);   // or options => { options.Address = IPAddress.Loopback; options.Port = 8123; }
#endif
```

An app whose startup should stay as it is turns it on with `BLAZOR_NATIVE_WEB_MIRROR=on` in its environment, with a port number (`BLAZOR_NATIVE_WEB_MIRROR=8123`), or with an address and port (`127.0.0.1:8123`, `[::1]:8123`). Without an address it listens on every interface. For an app that registers it, the variable wins over the startup's options: `off` (or `0`, `false`, `no`) turns it off, a port or an address replaces the one set, and `on` keeps them. Either way the app prints the URLs to open when it starts: `http://127.0.0.1:PORT/`, and when it listens on every interface the machine's other IPv4 addresses. Open one in a browser. The mirror is in the `BlazorNative.WebMirror` package, which `BlazorNative.Sdk` adds to every native build; `<BlazorNativeWebMirror>false</BlazorNativeWebMirror>` leaves it out (in this folder, `lib/BlazorNative.targets` reads the same property). Its browser script is a static web asset of the package, and embedded in its assembly for a project like this one, whose `lib/` references bring no static web assets. Pages, components and services do not change, and the web build is unaffected.

`WebMirrorOptions.WebAppFolder` serves a published Blazor WebAssembly build of the app beside the mirror, read-only, at `WebAppPath` (`/web/`), as uidemo does with `-p:UiDemoWeb=true`. Built for `/` as Blazor's templates are, its pages get `/web/` as their `<base href>`. `WebMirrorService` tells the app where it serves (`Urls`, `WebAppUrl`), how many viewers it has (`Viewers`), and when that changes (`Changed`, on the UI thread), as uidemo's Modes tab shows.

Security. The mirror has no authentication: anyone who can reach its port can see and use the app, and the printed line says so. It is off unless you turn it on, and where it listens is your choice: bind the loopback (`127.0.0.1:PORT`) to keep it to this machine, as uidemo does. An app that needs authentication brings its own login flow. Traffic is plain HTTP, unencrypted. The WebSocket accepts only the page's own origin, so another website open in the same browser cannot drive the app. The page in the browser runs one script, the mirror's, which applies the app's changes and sends input back; the app itself still runs no script. Each browser keeps its own hover, scrolling, focus and layout, and the app's own focus and scroll calls reach every browser; a browser that loses its connection reconnects and shows the page as it is then.

## What works, and what does not

Components work as in Blazor: parameters, child content, `@bind`, `EventCallback`, cascading values, `@key`, lifecycle methods, and async handlers. These events are raised: `onclick`, `oninput`, `onchange`, `onfocus`, `onblur`, `onkeydown`, `onkeyup`, `onwheel`, and the `onmouse…` and `onpointer…` families. `:preventDefault` and `:stopPropagation` work, read after the element's handler as Blazor WebAssembly reads them: a flag the handler sets acts on its own event, so a component chooses by key (UiDemo's sliders: the arrows step them, Tab still moves on).

The engine supports a large part of CSS, including flexbox, transitions, animations, transforms, `position`, `overflow` scrolling, `:hover`, `:focus-visible` and `:target`. UiDemo is the best guide to what renders well: if something you need is not in it, try it in a small page first.

Not available:

- JavaScript: there is no script engine. `IJSRuntime` is there, but every call completes at once with its result's default value and is reported once by name; only Blazor's own focus calls (`FocusAsync`, `FocusOnNavigate`) are answered.
- Images other than PNG and SVG (SVG in a subset for icons): JPEG, GIF and WebP do not decode.
- `ImportMap` and `ResourcePreloader` render nothing (there is no script to import or preload for); a page's `link rel="icon"` does not become the window's icon; clients from `IHttpClientFactory` (`AddHttpClient`) do not read the app's own files.
- Yet: links leaving the app, or opening another window (`target="_blank"`), do nothing (reported once); `scroll-behavior: smooth` (Bootstrap sets it on the root) is not animated: a navigation's scroll to the top, or to its fragment, jumps; in an app shown as a view of another, navigations neither reset nor restore its scroll position.

What every app that builds natively accepts:

- JS does not run: an app's own interop (unless behind its own DI interface with a native implementation), `<script>` behaviour, and component libraries built on JS.
- Blazor's components that need JS do nothing natively: `Virtualize`, `InputFile`, and `NavigationLock`'s prompt on leaving the app (`ConfirmExternalNavigation`); its hold on navigation within the app works.
- No `HttpContext` in components: cookie authentication, static server forms and prerendering need DI alternatives at native startup.
- Scoped services live as long as the app, so a `DbContext` is made by a factory, as Blazor Server's guidance says.
- Resources are local: a stylesheet, font or image from another origin does not load.
- Only the engine's CSS subset renders; what it lacks is dropped with a diagnostic. This limit shrinks; the others stay.

In an app started by `RazorHost.Run`, style sheets (`<link rel="stylesheet" href="app.css">` in the page's `<head>`) and images (`<img src="logo.png">`) load from files next to the app. Add them to your project with `CopyToOutputDirectory="PreserveNewest"` so that they land there. An app started by `BlazorNativeHostBuilder` reads its static web assets instead (above).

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

NativeAOT compiles only for the system it runs on: build the Windows executable on Windows and the Linux one on Linux. Ship `out/uidemo` (`uidemo.exe` on Windows) with the `fonts` and `wwwroot` folders next to it; the other files in `out` (`uidemo.dbg`, or `uidemo.pdb` on Windows) are debug symbols, not needed to run it. Users start it as any program: `./uidemo` on Linux. With `-p:UiDemoWeb=true` the publish also puts the WebAssembly build in `out/web/`; ship that folder too for the mirror's `/web/`.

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

Users start that build with `dotnet uidemo.dll`. Keep the `fonts` and `wwwroot` folders next to it. That one folder runs on both Linux and Windows. To open its window faster (about 40% less time to the first frame), publish it for one system with ReadyToRun; the folder then runs on that system only:

```sh
dotnet publish -c Release -r linux-x64 --self-contained false -p:PublishAot=false -p:PublishReadyToRun=true -o out
```

Use `-r win-x64` for Windows.

## Licences

The fonts in `lib/fonts/` are the Liberation fonts and Noto Sans Symbols 2, under the SIL Open Font License (`lib/fonts/LICENSE`). `Vortice.Vulkan.dll` is under the MIT licence. The WebAssembly build takes Microsoft's ASP.NET Core packages from NuGet, under the MIT licence.
