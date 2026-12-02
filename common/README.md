# common — what spans the layers

| | Holds |
| --- | --- |
| Docs | [Design.md](Design.md) (the foundations: goals, rules, licences), [Structure-Plan.md](Structure-Plan.md) (layout and its rules), [Performance-Plan.md](Performance-Plan.md), [HiDPI-Plan.md](HiDPI-Plan.md), [Tooling-Plan.md](Tooling-Plan.md), [Mirror-Plan.md](Mirror-Plan.md) (a document mirrored as data, U5.8–U5.9), [Review-Plan.md](Review-Plan.md) (fixes from the review of 2026-12-02), [Tech-Debt.md](Tech-Debt.md), [Engineering-Notes.md](Engineering-Notes.md) (gotchas, oracles, tools) |
| [build/](build/) | The targets `BlazorNative.proj` imports: `Release.targets` (Release, Sdk, SdkAot, Android, Pack), `Tests.targets` (Test, UiReference, UiReferenceCheck, Perf) |
| [tools/](tools/) | `tree-check.cs` (links, host code apart, folder and layer rules), `perf.cs` (the Performance plan's measurements) |
| [tests/](tests/) | `BlazorNative.Tests` (the tests of every layer, one runner); `perf/` (the benchmarks `Perf` runs, with the U1 spike) |

The layers' own plans sit in their folders: [1-engine](../1-engine/README.md), [2-platforms](../2-platforms/README.md), [3-framework](../3-framework/README.md), [4-apps](../4-apps/README.md).
