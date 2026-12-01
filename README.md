# Blazor Native

Desktop and mobile apps from Razor components, without a browser, WebView or JavaScript. The engine parses HTML and CSS, styles, lays out and paints the page itself, and draws it through Vulkan, in the app's own process and thread. Stock Blazor's `Renderer` drives it: components, parameters, `@bind`, events and lifecycle work as in Blazor.

It runs on any .NET 11 runtime with a Vulkan driver:

| Runtime | Platform assembly | State |
|---|---|---|
| Linux, Wayland | `BlazorNative.Platform.Wayland` | Runs; tested here. |
| Linux, X11 | `BlazorNative.Platform.X11` | Built; never run (Tech-Debt W20). |
| Windows | `BlazorNative.Platform.Win32` | Built; never run (W1). |
| Android | `BlazorNative.Platform.Android` | Built as an APK; never run on a device (W22). |
| os.net | `BlazorNative.Platform.OsNet`, in os.net | Full screen, os.net's input service. |

Pages are drawn at the display's native resolution, a CSS px as large as the desktop's scale makes it: on Wayland at the output's scale, fractional ones included, and on a display without a compositor at a ratio from its physical size; `BLAZOR_NATIVE_RATIO` forces one ([HiDPI-Plan.md](docs/HiDPI-Plan.md)). Windows, X11 and Android draw at ratio 1 (Tech-Debt W4).

The UI host finds the platform at startup, by name (`UiHost.PlatformName`): os.net where its kernel sets the AppContext data `OsNet.System`, else Windows, Android, Wayland (`WAYLAND_DISPLAY`) or X11 (`DISPLAY`); `BLAZOR_NATIVE_PLATFORM` names one instead. A platform is an assembly beside the app; a runtime brings its own the same way os.net does.

The engine started as os.net's UI (os.net's UI-Plan.md, phases U1–U4) and was moved here to stand on its own, with its design ([docs/Design.md](docs/Design.md)). os.net consumes it as packages.

## Layout

| Folder | Holds | Docs |
|---|---|---|
| `engine/` | `BlazorNative` (DOM, markup, CSS, style, layout, paint, view), `BlazorNative.Text` (fonts, shaping, line breaking, glyphs), `BlazorNative.Vulkan` (the renderer and its device glue); `fonts/` (Liberation, vendored); the generators' data files beside the code they become | [UI-Engine-Plan.md](docs/UI-Engine-Plan.md), [Interaction-Plan.md](docs/Interaction-Plan.md) |
| `framework/` | `BlazorNative.App` (the UI host), `BlazorNative.Components` (Razor on the engine's DOM); `sdk/` (the zip SDK) | [Components-Plan.md](docs/Components-Plan.md) |
| `platforms/` | `common/BlazorNative.Platform` (the seam), Wayland, Win32, X11; `android/` (the platform and the APK host) | [Cross-Platform-Plan.md](docs/Cross-Platform-Plan.md) |
| `apps/` | Samples: `UiDemo`, `HtmlView` (the viewer), `settings/`, `tasks/` (each in the C# DOM API and in Razor); `BlazorNative.Samples` (them as a package) | |
| `tests/` | Host code: `BlazorNative.Tests`; `reference/` (pages and Chromium's renderings of them), `motion/`, `perf/` (the benchmarks the `Perf` target runs), `spikes/` | |
| `tools/` | Host code: `BlazorNative.Generators` (the engine's tables as source generators); file-based C# programs: `tree-check.cs` (the docs' links, host code apart), the snapshot tools for Chromium's colours and ICU's Unicode data, the Chromium and text reference harnesses, the test-image writer, `wayland-info`, `perf.cs` (the measurements); `build/` (the build's targets: shaders, releases, packages, tests) | [Tooling-Plan.md](docs/Tooling-Plan.md) |

Host code runs on the development machine and never ships: everything under `tools/` and `tests/` builds into `build/host/`, is never packed, and is referenced by `engine/`, `framework/`, `platforms/` and `apps/` only as a source generator; the rest builds into `build/bin/`. The repository holds no Python or shell scripts.
| `docs/` | [Design.md](docs/Design.md) (the foundations: options, rules, licences), the plans, [Performance-Plan.md](docs/Performance-Plan.md) (the engine held to its performance rules), [Mirror-Plan.md](docs/Mirror-Plan.md) (a document mirrored as data, for os.net's panels), [Tooling-Plan.md](docs/Tooling-Plan.md) (the project's tools, scripts and build on .NET), [Tech-Debt.md](docs/Tech-Debt.md), [Engineering-Notes.md](docs/Engineering-Notes.md) (gotchas, oracles, tools) | |

## Building

Needs the .NET 11 SDK, git and `glslc` (shaderc); the tests draw on lavapipe (Mesa's software Vulkan). The Chromium references need Chromium; the text references and the Unicode snapshot the host's ICU, HarfBuzz and FreeType. The build's root is `BlazorNative.proj`; its targets are in `tools/build/`. `BlazorNative.slnx` beside it lists the projects for the IDE and for the build, so a command names the file: a bare `dotnet build` at the root fails with MSB1011.

| Command | Does |
|---|---|
| `dotnet build BlazorNative.proj` | Builds everything but Android, in Release (`-c Debug` for Debug). |
| `dotnet build BlazorNative.proj -t:Test` | The tree check (the docs' links, host code apart) and `BlazorNative.Tests`. |
| `dotnet run --project apps/UiDemo -c Release` | Runs a sample in a window (`-- ARGS` its arguments). |
| `dotnet build BlazorNative.proj -t:Release -p:App=UiDemo` | A framework-dependent zip of one app, ReadyToRun for `Rid` (linux-x64; `-p:Rid=any`: IL for Linux and Windows). |
| `dotnet build BlazorNative.proj -t:Sdk` | The zip SDK: UiDemo as a standalone project with the assemblies in `lib/`; `-t:SdkAot` also publishes it NativeAOT and zips the executable. |
| `dotnet build BlazorNative.proj -t:Android -p:App=UiDemo` | An APK of one app (needs the android workload and SDK). |
| `dotnet build BlazorNative.proj -t:Pack` | The packages, in `build/packages`. |
| `dotnet build BlazorNative.proj -t:UiReference`, `-t:UiReferenceCheck` | Renders the reference pages in Chromium, or checks them for drift; some also at device pixel ratios 2 and 1.5 (`-p:Ratio="2 1.5"` for those alone, `-p:Pages="02-text 08-states"` for some pages). |
| `dotnet build BlazorNative.proj -t:Perf` | The Performance plan's measurements on lavapipe, kept in `.tmp/perf` (`-p:PerfDiagnostics=0` without the engine's diagnostics). |
| `dotnet clean BlazorNative.proj` | Deletes `build/`. |

In VS Code ([.vscode/launch.json](.vscode/launch.json)), the default profile `UiDemo (release)` builds UiDemo optimised, as shipped, with symbols, and starts it under the debugger; `UiDemo (debug)` builds it in Debug. The tasks also build everything and run the tests; the C# extension opens `BlazorNative.slnx` ([.vscode/settings.json](.vscode/settings.json)).

How to work here (stages, gates, rules, where knowledge goes): [CLAUDE.md](CLAUDE.md).

## Packages

`dotnet build BlazorNative.proj -t:Pack` writes `build/packages/*.<version>.nupkg` (the version is in `Directory.Build.props`):

- `BlazorNative`, `BlazorNative.Text`, `BlazorNative.Vulkan`: the engine;
- `BlazorNative.Platform` and `BlazorNative.Platform.Wayland`, `.Win32`, `.X11`: the seam and the desktop platforms;
- `BlazorNative.App`: the UI host, with the fonts, which its build targets copy beside the app;
- `BlazorNative.Components`: Razor components on the engine; what a Razor app references;
- `BlazorNative.Samples`: the sample apps, published, and the reference pages, for a runtime that tests itself with them (os.net's image).

An app adds `build/packages` as a package source and references `BlazorNative.Components` (Razor) or `BlazorNative.App` (the C# DOM API). Packing a version again drops it from the NuGet cache, so consumers restore the new contents.

## Licence

MIT ([LICENSE](LICENSE)); the fonts are under the SIL Open Font License. Third-party components: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
