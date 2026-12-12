# common — what spans the layers

| | Holds |
| --- | --- |
| Docs | [Design.md](Design.md) (the foundations: goals, rules, licences), [Structure-Plan.md](Structure-Plan.md) (layout and its rules), [Performance-Plan.md](Performance-Plan.md), [HiDPI-Plan.md](HiDPI-Plan.md), [Tooling-Plan.md](Tooling-Plan.md), [Hosting-Model-Plan.md](Hosting-Model-Plan.md) (Blazor Native as a Blazor hosting model, HM0–HM9), [Mirror-Plan.md](Mirror-Plan.md) (apps shown inside another app's page, N1–N6) with [Embedding-Requirements.md](Embedding-Requirements.md), [Browser-Requirements.md](Browser-Requirements.md) (what a web browser on the engine needs from it) with [Web-Pages-Plan.md](Web-Pages-Plan.md) (the engine's side of it, by stage: WE1), [Web-Mirror-Plan.md](Web-Mirror-Plan.md) (a native app's page live in browsers too, WM1–WM6), [Review-Plan.md](Review-Plan.md) (fixes from the review of 2026-12-02), [Tech-Debt.md](Tech-Debt.md), [Engineering-Notes.md](Engineering-Notes.md) (gotchas, oracles, tools) |
| [build/](build/) | The targets `BlazorNative.proj` imports: `Release.targets` (Release, Sdk, SdkAot, Android, Pack), `Tests.targets` (Test, UiReference, UiReferenceCheck, Perf) |
| [tools/](tools/) | `tree-check.cs` (links, host code apart, folder and layer rules), `perf.cs` (the Performance plan's measurements) |
| [tests/](tests/) | `BlazorNative.Tests` (the tests of every layer, one runner); `perf/` (the benchmarks `Perf` runs, with the U1 spike) |

The layers' own plans sit in their folders: [1-engine](../1-engine/README.md), [2-platforms](../2-platforms/README.md), [3-framework](../3-framework/README.md), [4-apps](../4-apps/README.md).
