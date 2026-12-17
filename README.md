# Blazor Native

Desktop and mobile apps from Razor components, without a browser, WebView or JavaScript. The engine parses HTML and CSS, styles, lays out and paints the page itself, and draws it through Vulkan, in the app's own process and thread. Stock Blazor's `Renderer` drives it: components, parameters, `@bind`, events and lifecycle work as in Blazor.

It runs on any .NET 11 runtime with a Vulkan driver:

| Runtime | Platform assembly | State |
|---|---|---|
| Linux, Wayland | `BlazorNative.Platform.Wayland` | Runs; tested here. |
| Linux, X11 | `BlazorNative.Platform.X11` | Built; never run (Tech-Debt W20). |
| Windows | `BlazorNative.Platform.Win32` | Built; never run (W1). |
| Android | `BlazorNative.Platform.Android` | An APK; run by hand on an Android 10 and an Android 13+ phone, not here (W22). |
| os.net | `BlazorNative.Platform.OsNet`, in os.net | Full screen, os.net's input service. |
| Any, no window | `BlazorNative.Platform.Headless` | Frames drawn off screen through Vulkan, input only by script: tests and gates (`BLAZOR_NATIVE_PLATFORM=Headless`). |

Pages are drawn at the display's native resolution, a CSS px as large as the desktop's scale makes it: on Wayland at the output's scale, fractional ones included, and on a display without a compositor at a ratio from its physical size; `BLAZOR_NATIVE_RATIO` forces one ([HiDPI-Plan.md](common/HiDPI-Plan.md)). Windows, X11 and Android draw at ratio 1 (Tech-Debt W4).

The UI host finds the platform at startup, by name (`UiHost.PlatformName`): os.net where its kernel sets the AppContext data `OsNet.System`, else Windows, Android, Wayland (`WAYLAND_DISPLAY`) or X11 (`DISPLAY`); `BLAZOR_NATIVE_PLATFORM` names one instead (`Headless` for none). A platform is an assembly beside the app; a runtime brings its own the same way os.net does.

The engine started as os.net's UI (os.net's UI-Plan.md, phases U1–U4) and was moved here to stand on its own, with its design ([common/Design.md](common/Design.md)). os.net consumes it as packages. Where it stands, with the last milestone's gate results: [Status.md](Status.md).

## Ways to run an app

One Blazor app, unchanged components, three ways; UiDemo shows all three, and its Modes tab says which one it is in ([4-apps/uidemo/UiDemo/README.md](4-apps/uidemo/UiDemo/README.md)):

- **Native:** the app in its own process, drawn by the engine through Vulkan: in a window (`dotnet run`), or headless with no window (the setting `BlazorNative:Platform=Headless`, or `BLAZOR_NATIVE_PLATFORM=Headless`).
- **Web mirror:** the native app also serves its live page to browsers. Every browser shows the same controls in the same state, and its input acts on the one app. Offered only by the app's native startup (`builder.Services.AddWebMirror()`); its settings (`BlazorNative:WebMirror`, from `appsettings.json`, the environment or the command line; `BLAZOR_NATIVE_WEB_MIRROR` an alias) turn it off or move it, and never start one the app does not offer. No login, so bind it as wide as you mean it to reach ([Web-Mirror-Plan.md](common/Web-Mirror-Plan.md)). Headless with the mirror on, the app is a server for browsers.
- **WebAssembly:** the same project built as a stock Blazor WebAssembly app (`-p:BlazorNative=false`), each browser running its own copy; no native code ([Hosting-Model-Plan.md](common/Hosting-Model-Plan.md) HM8). The one build switch: each build's startup is a file of its own (`Program.Native.cs`, `Program.Web.cs`), the rest of a mode is configuration (Hosting-Model-Plan §4).

They run at once: UiDemo's `dotnet run --project 4-apps/uidemo/UiDemo -c Release -p:UiDemoWeb=true` opens the window, mirrors it on 127.0.0.1, and serves its WebAssembly build at `/web/` on the mirror's address.

## Layout

Four layers, each depending only on the ones below it, split into feature slices, and a root `common/` for what spans them; the rules are in [Structure-Plan.md](common/Structure-Plan.md), and `Test` checks them. Each folder's README lists its slices.

| Folder | Holds | Docs |
|---|---|---|
| [1-engine/](1-engine/README.md) | The engine (`BlazorNative`), text (`BlazorNative.Text`, the fonts), the Vulkan renderer (`BlazorNative.Vulkan`), the mirror (`BlazorNative.Mirror`), the web's HTML parser (`BlazorNative.Html`), the canvas's 2D context (`BlazorNative.Canvas`); the reference pages | [UI-Engine-Plan.md](1-engine/UI-Engine-Plan.md), [Interaction-Plan.md](1-engine/Interaction-Plan.md) |
| [2-platforms/](2-platforms/README.md) | The platform seam (`BlazorNative.Platform`) and the platforms: Wayland, Win32, X11, Android, headless | [Cross-Platform-Plan.md](2-platforms/Cross-Platform-Plan.md) |
| [3-framework/](3-framework/README.md) | The UI host (`BlazorNative.App`), Razor on the engine (`BlazorNative.Components`), the zip SDK | [Components-Plan.md](3-framework/Components-Plan.md) |
| [4-apps/](4-apps/README.md) | The samples, the Android APK host, the samples' package | |
| [common/](common/README.md) | The build's targets, `tree-check.cs` and `perf.cs`, `BlazorNative.Tests`, the benchmarks | [Design.md](common/Design.md) (the foundations: options, rules, licences), [Structure-Plan.md](common/Structure-Plan.md) (the layout and its rules), [Performance-Plan.md](common/Performance-Plan.md), [HiDPI-Plan.md](common/HiDPI-Plan.md), [Tooling-Plan.md](common/Tooling-Plan.md), [Hosting-Model-Plan.md](common/Hosting-Model-Plan.md), [Mirror-Plan.md](common/Mirror-Plan.md) with [Embedding-Requirements.md](common/Embedding-Requirements.md), [Browser-Requirements.md](common/Browser-Requirements.md) (what a web browser on the engine needs), [Review-Plan.md](common/Review-Plan.md), [Tech-Debt.md](common/Tech-Debt.md), [Engineering-Notes.md](common/Engineering-Notes.md) (gotchas, oracles, tools) |

Host code, everything in a `tools/` or `tests/` folder, runs on the development machine, builds into `build/host/` and never ships; the rest builds into `build/bin/` (Structure-Plan §3, rule 7).

## Building

What the repository needs (the one list; other docs link here):

- every build: the .NET 11 SDK, git and `glslc` (shaderc);
- `Test` and `Perf`: lavapipe (Mesa's software Vulkan); `Test` also `spirv-opt` (SPIRV-Tools), which measures the shaders' sizes;
- the Chromium references and the colour snapshot: Chromium;
- the text references and the Unicode snapshot: the host's ICU, HarfBuzz and FreeType;
- `wayland-info`: libwayland-client;
- `SdkAot`: clang and zlib's headers;
- `Android`: the android workload and SDK.

The build's root is `BlazorNative.proj`; its targets are in `common/build/`. `BlazorNative.slnx` beside it lists the projects for the IDE and for the build, so a command names the file: a bare `dotnet build` at the root fails with MSB1011.

| Command | Does |
|---|---|
| `dotnet build BlazorNative.proj` | Builds everything but Android, in Release (`-c Debug` for Debug). |
| `dotnet build BlazorNative.proj -t:Test` | The tree check (the docs' links, host code apart, the folder, layer and project rules, the samples' components free of Blazor Native's names) and `BlazorNative.Tests`, in Release (`-c Debug` for Debug); results in `build/test-results`. |
| `dotnet run --project 4-apps/uidemo/UiDemo -c Release` | Runs a sample in a window (`-- ARGS` its arguments). UiDemo builds natively by default (`BlazorNative=true` in its project); `dotnet publish 4-apps/uidemo/UiDemo -c Release -p:BlazorNative=false -o DIR` builds the same components as a Blazor WebAssembly app, `DIR/wwwroot` for any static file server (Hosting-Model-Plan HM8). |
| `BLAZOR_NATIVE_PLATFORM=Headless dotnet run --project 4-apps/uidemo/UiDemo -c Release -- 5` | Runs it headless for 5 s: no window, every frame drawn off screen through Vulkan at 1280×800 CSS px, at most 60 a second, no input; it stops on its time or SIGTERM and exits as from a window. `BLAZOR_NATIVE_HEADLESS_SIZE=WxH` (CSS px) and `BLAZOR_NATIVE_RATIO` set the size and ratio; `BLAZOR_NATIVE_HEADLESS_PNG=FILE` writes the last frame there; `BLAZOR_NATIVE_HEADLESS_INPUT="wait 500; click X,Y; key Alt+ArrowLeft"` clicks (`click X,Y 3`: the back button), drags (`down X,Y; move X,Y; up X,Y`), presses keys (`key Control+a`) and types (`type Jane Doe`) after the first frame; `BLAZOR_NATIVE_START=counter` starts an app built on `BlazorNativeHostBuilder` at that route. |
| `dotnet build BlazorNative.proj -t:Release -p:App=UiDemo` | A framework-dependent zip of one app, ReadyToRun for `Rid` (linux-x64; `-p:Rid=any`: IL for Linux and Windows). |
| `dotnet build BlazorNative.proj -t:Sdk` | The zip SDK: UiDemo as a standalone project with the assemblies in `lib/`; `-t:SdkAot` also publishes it NativeAOT and zips the executable. |
| `dotnet build BlazorNative.proj -t:Android -p:App=UiDemo` | An APK of one app (needs the android workload and SDK). |
| `dotnet build BlazorNative.proj -t:Pack` | The packages, in `build/packages`. |
| `dotnet build BlazorNative.proj -t:Templates` | Packs, then builds Blazor's templates (`blazorwasm`, `blazor` on WebAssembly and on Server) as web apps with and without `BlazorNative.Sdk`, and natively; in `build/templates`. `-p:TemplatesRun=true` also runs each headless and proves it against Chromium: each page natively and served as a web app in headless Chromium, the frames compared with the reference budgets, Counter's button clicked in both (Hosting-Model-Plan HM9; frames, diffs and `proof.md` in `build/templates/proof`; `-p:TemplatesRatio=2` at another ratio). |
| `dotnet build BlazorNative.proj -t:UiReference`, `-t:UiReferenceCheck` | Renders the reference pages in Chromium, or checks them for drift; some also at device pixel ratios 2 and 1.5 (`-p:Ratio="2 1.5"` for those alone, `-p:Pages="02-text 08-states"` for some pages). |
| `dotnet build BlazorNative.proj -t:Perf` | The Performance plan's measurements on lavapipe, kept in `.tmp/perf` (`-p:PerfDiagnostics=0` without the engine's diagnostics). |
| `dotnet clean BlazorNative.proj` | Deletes `build/`. |

A gate that cannot run fails rather than passes: without a Vulkan device the render tests fail, and without Chromium `UiReferenceCheck` fails. On a machine without them, `BLAZOR_NATIVE_REQUIRE_VULKAN=0` and `BLAZOR_NATIVE_REQUIRE_CHROMIUM=0` (environment variables, for the targets and a plain `dotnet test` alike) let those runs pass, saying what they left out; such a run is not a gate.

Debug and Release are the SDK's in every project, so a configuration means the same in every layer; the `Release` target publishes without symbols.

In VS Code ([.vscode/launch.json](.vscode/launch.json)), the default profile `UiDemo (release)` builds UiDemo optimised, as shipped, with symbols, and starts it under the debugger; `UiDemo (debug)` builds it in Debug. The tasks also build everything and run the tests; the C# extension opens `BlazorNative.slnx` ([.vscode/settings.json](.vscode/settings.json)).

How to work here (stages, gates, rules, where knowledge goes): [CLAUDE.md](CLAUDE.md).

## Packages

`dotnet build BlazorNative.proj -t:Pack` writes `build/packages/*.<version>.nupkg` (the version is in `Directory.Build.props`):

- `BlazorNative`, `BlazorNative.Text`, `BlazorNative.Vulkan`: the engine;
- `BlazorNative.Platform` and `BlazorNative.Platform.Wayland`, `.Win32`, `.X11`: the seam and the desktop platforms;
- `BlazorNative.App`: the UI host, with the fonts, which its build targets copy beside the app;
- `BlazorNative.Components`: Razor components on the engine; what a Razor app references;
- `BlazorNative.Sdk`: an MSBuild project SDK that builds a stock Blazor app natively. The app's project adds `<Sdk Name="BlazorNative.Sdk" Version="…" />` beside its own SDK and builds with `-p:BlazorNative=true`, which defines `BLAZOR_NATIVE` for its startup code; without the property its web build is unchanged ([Hosting-Model-Plan.md](common/Hosting-Model-Plan.md) §9, HM1);
- `BlazorNative.Samples`: the sample apps, published, and the reference pages, for a runtime that tests itself with them (os.net's image).

An app adds `build/packages` as a package source and references `BlazorNative.Components` (Razor) or `BlazorNative.App` (the C# DOM API). Packing a version again drops it from the NuGet cache, so consumers restore the new contents.

## Licence

MIT ([LICENSE](LICENSE)); the fonts are under the SIL Open Font License. Third-party components: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
