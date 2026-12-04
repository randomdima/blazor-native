# 3-framework — the UI host and Razor

What an app references. Depends on 1-engine and 2-platforms (layers: [Structure-Plan.md](../common/Structure-Plan.md)).

| Slice | Holds |
| --- | --- |
| [common/](common/) | `BlazorNative.App`: the UI host (`UiHost`, `UiStartup`), which finds the platform, opens the window and runs the frame loop; the fonts, copied beside the app |
| [components/](components/) | `BlazorNative.Components`: stock Blazor's `Renderer` on the engine's DOM, and Blazor's hosting services natively (`BlazorNativeHostBuilder`: navigation, the head, `IJSRuntime`, the error UI); what a Razor app references. `BlazorNative.Sdk`: the MSBuild project SDK that builds a stock Blazor app natively by a property; `tests/hosting-templates.cs`, which checks it on Blazor's templates (the `Templates` target) |
| [webmirror/](webmirror/) | `BlazorNative.WebMirror`: a native app's window document served live to browsers on the loopback, with the viewer's applier script as a static web asset ([Web-Mirror-Plan.md](../common/Web-Mirror-Plan.md)) |
| [sdk/](sdk/) | The zip SDK for app developers without a package feed ([README](sdk/README.md)); made by the `Sdk` target |

Plan: [Components-Plan.md](Components-Plan.md) (U4). The framework's halves of [Hosting-Model-Plan.md](../common/Hosting-Model-Plan.md) (HM1–HM3) and [Mirror-Plan.md](../common/Mirror-Plan.md) (the view seam, N6) land here.
