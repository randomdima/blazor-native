# Native Blazor

Desktop and mobile apps from Razor components, without a browser, WebView or JavaScript. The engine parses HTML and CSS, styles, lays out and paints the page itself, and draws it through Vulkan, in the app's own process and thread. Stock Blazor's `Renderer` drives it: components, parameters, `@bind`, events and lifecycle work as in Blazor.

It runs on any .NET 11 runtime with a Vulkan driver:

| Runtime | Platform assembly | State |
|---|---|---|
| Linux, Wayland | `NativeBlazor.Platform.Wayland` | Runs; tested here. |
| Linux, X11 | `NativeBlazor.Platform.X11` | Built; never run (Tech-Debt W20). |
| Windows | `NativeBlazor.Platform.Win32` | Built; never run (W1). |
| Android | `NativeBlazor.Platform.Android` | Built as an APK; never run on a device (W22). |
| os.net | `NativeBlazor.Platform.OsNet`, in os.net | Full screen, os.net's input service. |

The UI host finds the platform at startup, by name (`UiHost.PlatformName`): os.net where its kernel sets the AppContext data `OsNet.System`, else Windows, Android, Wayland (`WAYLAND_DISPLAY`) or X11 (`DISPLAY`); `NATIVE_BLAZOR_PLATFORM` names one instead. A platform is an assembly beside the app; a runtime brings its own the same way os.net does.

The engine started as os.net's UI (os.net's UI-Plan.md, phases U1–U4) and was moved here to stand on its own. os.net consumes it as packages.

## Layout

| Folder | Holds | Docs |
|---|---|---|
| `engine/` | `NativeBlazor` (DOM, markup, CSS, style, layout, paint, view), `NativeBlazor.Text` (fonts, shaping, line breaking, glyphs), `NativeBlazor.Vulkan` (the renderer and its device glue); `fonts/` (Liberation, vendored); `tools/` (generators, shader build) | [UI-Engine-Plan.md](docs/UI-Engine-Plan.md), [Interaction-Plan.md](docs/Interaction-Plan.md) |
| `framework/` | `NativeBlazor.App` (the UI host), `NativeBlazor.Components` (Razor on the engine's DOM); `sdk/` (the zip SDK) | [Components-Plan.md](docs/Components-Plan.md) |
| `platforms/` | `common/NativeBlazor.Platform` (the seam), Wayland, Win32, X11; `android/` (the platform and the APK host) | [Cross-Platform-Plan.md](docs/Cross-Platform-Plan.md) |
| `apps/` | Samples: `UiDemo`, `HtmlView` (the viewer), `settings/`, `tasks/` (each in the C# DOM API and in Razor); `NativeBlazor.Samples` (them as a package) | |
| `tests/` | `NativeBlazor.Tests`; `reference/` (pages and Chromium's renderings of them), `motion/`, `tools/` (the reference harnesses), `spikes/` | |
| `docs/` | The plans, and [Tech-Debt.md](docs/Tech-Debt.md) | |

## Building

Needs the .NET 11 SDK, `glslc` (shaderc) and Python 3; the tests draw on lavapipe (Mesa's software Vulkan).

| Command | Does |
|---|---|
| `make` | Builds everything but Android. |
| `make test` | The generators' checks and `NativeBlazor.Tests`. |
| `make window APP=UiDemo` | Runs a sample in a window (`ARGS=` its arguments). |
| `make release APP=UiDemo` | A framework-dependent zip of one app for Linux and Windows. |
| `make sdk` | The zip SDK: UiDemo as a standalone project with the assemblies in `lib/`. |
| `make android APP=UiDemo` | An APK of one app (needs the android workload and SDK). |
| `make pack` | The packages, in `build/packages`. |
| `make ui-reference`, `make ui-reference-check` | Renders the reference pages in Chromium, or checks them for drift. |

## Packages

`make pack` writes `build/packages/*.<version>.nupkg` (the version is in `Directory.Build.props`):

- `NativeBlazor`, `NativeBlazor.Text`, `NativeBlazor.Vulkan`: the engine;
- `NativeBlazor.Platform` and `NativeBlazor.Platform.Wayland`, `.Win32`, `.X11`: the seam and the desktop platforms;
- `NativeBlazor.App`: the UI host, with the fonts, which its build targets copy beside the app;
- `NativeBlazor.Components`: Razor components on the engine; what a Razor app references;
- `NativeBlazor.Samples`: the sample apps, published, and the reference pages, for a runtime that tests itself with them (os.net's image).

An app adds `build/packages` as a package source and references `NativeBlazor.Components` (Razor) or `NativeBlazor.App` (the C# DOM API). Packing a version again drops it from the NuGet cache, so consumers restore the new contents.

## Licence

MIT ([LICENSE](LICENSE)); the fonts are under the SIL Open Font License. Third-party components: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
