# 4-apps — the samples

Apps on Blazor Native, written as an app developer would. Depends on layers 1–3 (layers: [Structure-Plan.md](../common/Structure-Plan.md)).

| Slice | Holds |
| --- | --- |
| [uidemo/](uidemo/) | `UiDemo`: the widgets, forms, events, scrolling and the Tests tab, a benchmark ([README](uidemo/UiDemo/README.md)) |
| [htmlview/](htmlview/) | `HtmlView` (`htmlview`): the viewer of an HTML file, used by the benchmarks and os.net's GPU harness |
| [settings/](settings/) | A settings panel, in the C# DOM API (`Settings`) and in Razor (`RazorSettings`) |
| [tasks/](tasks/) | A task list, in the C# DOM API (`TaskList`) and in Razor (`RazorTasks`) |
| [shell/](shell/) | `Shell` (`shell`): other apps' pages as views in a strip of tabs (Mirror-Plan N6); `Counter` (`counter`): a template-shaped app, in a window or a view ([README](shell/README.md)) |
| [android/](android/) | `AndroidHost`: one app as an APK, with the Android platform (the `Android` target) |

[BlazorNative.Samples.csproj](BlazorNative.Samples.csproj), the layer's root project, packs the samples published and the reference pages, for a runtime that tests itself with them (os.net's image).
