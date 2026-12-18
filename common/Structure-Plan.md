# Blazor Native — repository structure (Structure Plan)

How the repository is laid out and the rules that keep it so. It applies a project-independent structure template (shared with os.net, whose Restructure-Plan made the same move) to this repository: layers that depend only downwards, feature slices inside them, folder rules a tool checks, and docs beside what they describe.

**Status (2026-12-02):** R1, R2 and R6 done (§8). The tree is in layers and slices, `docs/` is gone, and `common/tools/tree-check.cs` enforces the folder and layer rules in the `Test` target (the project rules too, since Review-Plan Q1). Open: R3 (a test runner per layer), R4 (a prerequisites manifest), R5 (central package versions).

## 1. Layers

Four layers, each depending only on the ones below it, and a root `common/` for what spans them. A layer is defined by what it may depend on.

| Folder | Holds | Built as | May depend on |
| --- | --- | --- | --- |
| [1-engine/](../1-engine/) | The engine: DOM, markup, CSS, style, layout, paint, view; text; the Vulkan renderer | portable libraries, packed | itself, packages (Vortice.Vulkan) |
| [2-platforms/](../2-platforms/) | The platform seam and the per-OS platforms | libraries, packed | layer 1 |
| [3-framework/](../3-framework/) | The UI host, Razor components on the engine, the zip SDK | libraries, packed | layers 1–2 |
| [4-apps/](../4-apps/) | The samples, the Android APK host, the samples' package | apps, packed as samples | layers 1–3 |
| [common/](.) | The project-wide docs; `build/` (the build's targets); `tools/` (tree check, perf); `tests/` (the test runner, the benchmarks) | host code | anything |

- **Dependencies point down only (enforced).** A project in layer N references layers up to N, and never the root `common/`, which only references into the layers.
- **The seam is a contract.** `BlazorNative.Platform` (2-platforms/common) is what the engine's users see of a platform; a platform is found by name at startup (`UiHost.PlatformName`), so nothing above layer 2 names a platform type.
- **The composition point** is `BlazorNative.App` (3-framework/common): it references the desktop platforms and the headless one so that they are copied beside every app. Android's is `AndroidHost` (4-apps/android), which packs one app with the Android platform.
- **A sample's components name nothing of Blazor Native (enforced)** (Hosting-Model-Plan §2, HM8), so they run in a browser too: in a `4-apps` project with Razor components, no `.razor` file and no component class (a class deriving from `ComponentBase`, `LayoutComponentBase` or `OwningComponentBase` or implementing `IComponent`, or a `.razor` file's partial class) names the `BlazorNative` namespace, and the project adds no global using of it. Startup and DI code may (`Program.cs`, the native implementations of an app's own interfaces). Apps written against the C# DOM API (no `.razor` files) use the engine's API as before.
- **Portable code names nothing platform-specific.** Layers 1 and 3 run on any .NET 11 runtime with a Vulkan driver; per-OS code lives in layer 2 (Design.md §1, CLAUDE.md "No runtime is special").

## 2. Slices

Each layer is split into slices by feature; a feature keeps its slice name in every layer it reaches. Each layer's `common/` slice holds what its other slices share, which here is the layer's base assembly: every other slice of the layer references it.

| Feature | 1-engine | 2-platforms | 3-framework | 4-apps |
| --- | --- | --- | --- | --- |
| document, CSS, layout, paint, interaction | `common/` | | | |
| text, fonts | `text/` | | | |
| rendering | `vulkan/` | `common/` (surfaces, pacing) | | |
| views of other apps (mirror) | `mirror/` | | `components/` (a Razor app headless, `BlazorNativeHost.StartMirrored`; the view seam, `UiViewConnection`, `BlazorNativeViews`) | `shell/` (the sample shell) |
| an app's page in browsers (web mirror) | `mirror/` (`MirrorFanOut`) | | `webmirror/` (the server, the viewer page and its applier script) | |
| web pages (the HTML parser, Web-Pages-Plan WE2–WE4) | `web/` (`BlazorNative.Html`) | | | |
| the canvas's 2D context (Web-Pages-Plan WE23) | `canvas/` (`BlazorNative.Canvas`) | | | |
| platform seam | | `common/` | | |
| Wayland, Win32, X11 | | `wayland/`, `win32/`, `x11/` | | |
| no window (headless) | | `headless/` | | |
| Android | | `android/` (the platform) | | `android/` (the APK host) |
| UI host | | | `common/` | |
| Razor | | | `components/` | |
| SDK | | | `sdk/` | |
| samples | | | | `uidemo/`, `htmlview/`, `settings/`, `tasks/`, `shell/` (6 slices with `android/`: the folder limit) |

- **A new file goes in the slice of its feature, in the lowest layer that can hold it.**
- **A slice never references a sibling slice (enforced).** What two slices need moves to the layer's `common/`. A layer's root projects compose its slices and may reference any of them: `4-apps/BlazorNative.Samples.csproj` packs every sample.
- `AndroidHost` takes the app it packs as a property (`BlazorNativeAppProject`, UiDemo by default): the one reference between 4-apps' slices, made at build time by the `Android` target.

### Slice template

```text
<slice>/
  README.md        what it is, entry points (optional for a small slice)
  *.md             plans, results, flows for this slice
  <Project>/       one or more projects, each in a folder named for it (no generic src/)
  tests/           reference data and the harnesses that make it (host code)
  tools/           generators, snapshot tools, build glue, spikes (host code)
```

Every project sits in a folder named for the project, so a slice that gains `tests/` or `tools/` keeps its paths (§3, rule 4).

## 3. Folder rules

These hold at every level, from the root to inside a project. Those marked *(enforced)* are what `common/tools/tree-check.cs` checks in the `Test` target, over the files git tracks or would track, each check reported with its count; the others are kept by review.

1. **At most 6 subfolders per folder** *(enforced)*. Dot-folders (`.git`, `.github`, `.vscode`, `.claude`, `.tmp`) and ignored output (`build/`, `bin/`, `obj/`) do not count.
2. **A folder with subfolders holds only index files and docs of its own level** *(enforced)*: `README.md` and other `*.md`; build manifests that compose the subfolders (`*.csproj`, `*.proj`, `*.props`, `*.targets`, `*.slnx`); dot-files. At the root also `LICENSE` and `global.json`. Code, scripts and data go into a subfolder. A project's `wwwroot/`, its static web assets beside its code by the web SDKs' convention, does not make its folder one with subfolders (UiDemo since Hosting-Model-Plan HM8); it counts toward rule 1, and inside it the rules hold.
3. **At most 15 files per folder.** Past that, group the files into subfolders by what they are about, the way a slice groups its code, rather than piling them up; a new file that would be the 16th is the moment to regroup. Every tracked file counts, docs and manifests included. The one exception is a set of test cases or their reference output, one file per case, written or read by one harness (`1-engine/common/tests/reference/pages`, `reference/expected`, `1-engine/common/tests/decodes`, `common/tests/BlazorNative.Tests/snapshots`). Kept by review, not yet by `tree-check.cs`: the folders over the limit when the rule was made (2026-12-05) are Tech-Debt S125, regrouped when next worked on.
4. **Each project sits in a folder named for it** *(enforced)*, but a layer's root projects (`4-apps/BlazorNative.Samples.csproj`), and **no two projects share a name** *(enforced)*: their output folders (`build/bin/<name>`, `build/host/<name>`) would be one.
5. **Tests live in the highest layer they depend on**, so building layer N never needs layer N+1. `BlazorNative.Tests` spans all four (§5), so it sits in the root `common/tests/`. Reference data sits with the slice it describes, below its consumers. The layer check (§1, §2) holds a project in a layer to the layers below; what tests a layer is not checked.
6. **Vendored data and tools live next to their single consumer;** with several, in the nearest common ancestor's `common/`. The fonts are the text slice's; the generators serve all of 1-engine, so they are in `1-engine/common/tools/`.
7. **Host code is apart from shipped code** *(enforced)* (decided in Tooling-Plan §4.4). What runs only on the development machine (generators, tools, tests, benchmarks, spikes, build glue) is host code, and everything under a `tools/` or `tests/` folder, at any depth, is: `Directory.Build.props` marks it `BlazorNativeHost` from its path, builds it into `build/host/` and never packs it; the rest builds into `build/bin/`. A shipped project references it only as a source generator (`OutputItemType="Analyzer"`, `ReferenceOutputAssembly="false"`). A program is a C# project or a file-based C# program in a `tools/` or `tests/` folder; no Python or shell script anywhere.

- **A move is a renames-only commit first, then the path fixes** (R1, R2).
- **Every relative link in Markdown resolves** *(enforced)*.

## 4. Build

What the template asks, and where this repository stands:

- **One entry point:** `BlazorNative.proj` at the root; test tiers and maintenance actions are its targets (`Test`, `UiReference`, `Perf`, `Pack`, `Release`), options are properties (README.md, Building). Its targets are `common/build/*.targets`; a slice's own build glue sits in its `tools/` (`1-engine/vulkan/tools/Shaders.targets`).
- **Glue is MSBuild and C#**, no shell scripts (Tooling-Plan).
- **Settings by role:** `Directory.Build.props` derives host or shipped from a project's path and sets output folders accordingly; it also sets what was copied per project: implicit usings for all but the engine (1-engine), no native launcher for executables. Optimize and DebugType are left to the SDK's Configuration, so Debug means the same in every layer; `Test` runs in Release unless told otherwise.
- **All output under the ignored `build/`**, named by project, so moving a project does not move its output; test results in `build/test-results/`.
- **The structure check** runs first in `Test`.
- **Open:** a prerequisites manifest that lists every external program of README.md's list (Building) with its role and is checked before the build and against README and CI (R4); package versions in one `Directory.Packages.props` (R5).

## 5. Tests

| Kind | Where | Runs |
| --- | --- | --- |
| Unit and render | `common/tests/BlazorNative.Tests` (one runner) | this machine, on lavapipe; `Test` |
| Chromium references | `1-engine/common/tests/reference` (pages, expected), harness in `1-engine/common/tests/harness` | `UiReference`, `UiReferenceCheck` |
| Text references | `1-engine/text/tests` (data and its harness) | by hand, after a font or page text change |
| Benchmarks | `common/tests/perf`, run by `common/tools/perf.cs` | `Perf` |
| On a target | a consumer's own pipeline (os.net's guest), from the packages; not a gate here (CLAUDE.md) | the consumer's |

The template's goal is unit tests per slice (`<slice>/tests/unit`), gathered by one runner per layer in `<layer>/common/tests`. `BlazorNative.Tests` is one project that reaches every layer: some of its engine tests load UiDemo or a `UiWindow`, the hosting tests reference the Wayland platform and the app, the Razor tests the samples. Splitting it is R3.

## 6. Where knowledge lives

CLAUDE.md's table is the rule. In short: project-wide design, rules and decisions in `common/Design.md`; a plan beside the layer it is about (`1-engine/UI-Engine-Plan.md`, `2-platforms/Cross-Platform-Plan.md`, `3-framework/Components-Plan.md`), or in `common/` when it spans layers (Performance, HiDPI, Tooling, Mirror, Review, this plan); defects in `common/Tech-Debt.md`; gotchas and environment facts in `common/Engineering-Notes.md`.

- **Names and IDs are stable:** docs cite each other by file name and ID (`Tech-Debt S68`, `Performance-Plan P9`), so file names stay unique across the tree and are never renamed.
- `Tech-Debt.md` stays one file while it is short; it splits per layer, indexed by ID in `common/`, when it grows.
- No separate status file: each plan's head carries its status.

## 7. Stages

- **R1 — moves only.** Every file to its layer and slice, `git mv` only, in one commit; the tree does not build until R2. `BlazorNative.Vulkan` regrouped into `glue/`, `renderer/`, `shaders/` (rule 2).
- **R2 — path fixes and checks.** Project references, build targets, the tools' and tests' paths, every doc link and path mentioned in prose; host code detected at any depth; `tree-check.cs` gains the folder and layer checks; layer READMEs; README, CLAUDE.md and this plan. Gate: `Test`, `UiReferenceCheck`, `Pack`, UiDemo run in a window.
- **R3 — a test runner per layer.** Split `BlazorNative.Tests` so that each layer's tests build without the layers above it; the tests that need UiDemo or the platforms move up. The shared support in `common/tests/BlazorNative.Tests/support/` (gathered there by Review-Plan Q2) splits by the lowest layer each part needs, each part a host project in that layer's `common/tests`:
  - the engine: `Repository`, `Png`, `TextPorts`, `Tree`, `MarkupPage`, `ReferencePages`, `StyleComparison`, `BoxTreeDump`, and `Corpus`, which HtmlSpike links;
  - the renderer (`BlazorNative.Vulkan`, still layer 1): `RenderDevice`, `ChromiumFrames`, `RenderDump`;
  - the platform seam (`BlazorNative.Platform`, layer 2): `FramelessPlatform`;
  - UiDemo (layer 4): `Demo`.

  Gate: the same tests pass, none lost.
- **R4 — prerequisites manifest** (§4), checked before the build.
- **R5 — central package versions** (§4).
- **R6 — consistency pass** after R2: the one project not in a folder named for it moved (renames, then fixes), the solution's folders by layer, stale paths in data files, the root README's layout table cut to a line per layer. Gate: `Test`, `Perf`'s spike build.

## 8. Results

### R1, R2 (2026-12-02)

- The root holds five folders (`common/`, `1-engine/` … `4-apps/`) where it held seven (`apps`, `docs`, `engine`, `framework`, `platforms`, `tests`, `tools`); 552 files moved, none changed in R1.
- Paths were rewritten by a one-off program from R1's rename list: relative links and project paths re-resolved from each file's old place to its new one, root-relative paths in prose and code mapped by file or by whole folder. Mentions of paths that no longer existed before the move (history in Tooling-Plan §1, os.net's old layout in UI-Engine-Plan) were left as written.
- `BlazorNativeHost` was a prefix test (`tools/`, `tests/` at the root); it is a segment test now, since tools and tests sit in slices.
- `tree-check.cs`: four checks (links, host, folders, layers), each reported with its count. Planted violations (a file beside subfolders, ten subfolders, a project referencing up, a sibling slice and the root `common/`) were each reported.
- Gate: `Test` (the four checks clean; `BlazorNative.Tests` 1,568 passed, 1 skipped); `UiReferenceCheck` 56 of 56 pages match (one run before it timed out in Chromium on `07-images`, which matched alone and in the full rerun); `Pack` makes the same ten packages, the samples' with its 39 pages; UiDemo started from its new path, ran 25 s without an error, and its output has the fonts beside it (nothing tried by hand: no project code changed); os.net's `Unit` passes on the new packages (`VenusTest` not run: no engine code changed).
- Found: `AndroidHost`'s default app path pointed at `platforms/apps/UiDemo` (two folders up from `platforms/android/AndroidHost` is `platforms/`), a path that never existed; unused, since the `Android` target always passes the app.

### R6 (2026-12-02)

- `common/tests/perf/u1-html/HtmlSpike` was the one project not in a folder named for it, its report one level up; both are `common/tests/perf/HtmlSpike/` now, the report its README, so the four benchmarks are siblings. Renames in one commit, the paths in the next.
- `BlazorNative.slnx` grouped its projects by the old top-level folders (`engine`, `framework`, `platforms`, `apps`, `tools`, `tests`); its folders are the layers and `common/` now. Its list is unchanged: the Android projects (they need the workload) and the spike (AngleSharp) stay out, built by their targets.
- The headers of `named-colors.txt`, `line-break.txt` and `properties.txt` named their writers by R2's old paths: R2's rewrite skipped data files. The snapshot tools already wrote the new paths, so a run of them would have changed the headers alone.
- The root README's layout table repeated each layer's README slice by slice; it has a line per layer now, and the layer READMEs are the one list of slices.
- Gate: `Test` (the four checks clean; 1,568 passed, 1 skipped); the solution and the spike build. The first runs failed on the sandbox's task limit while an os.net session built beside them (Engineering-Notes, This machine), not on the change.
