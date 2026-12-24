# Blazor Native — working here

Instructions for agents and contributors. What the project is and how it is laid out: [README.md](README.md). Its layout and rules: [common/Structure-Plan.md](common/Structure-Plan.md); its design: [common/Design.md](common/Design.md); each plan sits in the layer it is about, the project-wide ones in [common/](common/README.md).

## Knowledge lives in the repository

Put what you learn where the next person will look, not in an agent's private memory:

| What | Where |
|---|---|
| A design choice, rule or decision | [common/Design.md](common/Design.md), or the section of the plan it belongs to |
| A stage's result and measurements | the plan's results section (UI-Engine-Plan §11, Interaction-Plan §9, Components-Plan §9, Cross-Platform-Plan §9, Performance-Plan §9, HiDPI-Plan §9, Tooling-Plan §9, Structure-Plan §8, Review-Plan §9, Hosting-Model-Plan §9, Mirror-Plan §9, Web-Mirror-Plan §9, Web-Pages-Plan §6, SVG-Plan §9, [Memory-Plan](1-engine/Memory-Plan.md) §9) |
| A defect, gap or cleanup | [common/Tech-Debt.md](common/Tech-Debt.md), under its rules |
| A gotcha, oracle finding, tool or environment fact | [common/Engineering-Notes.md](common/Engineering-Notes.md) |
| Where a file goes | [common/Structure-Plan.md](common/Structure-Plan.md): its layer, its slice, the folder rules |
| How to work here | this file |

Update the doc in the same commit as the change that taught it. A doc that has gone stale is fixed when found.

## How work is done

- **By stages.** Each plan has stages (U1.x, U3.x and U4.x, the U phases os.net's UI-Plan left here, U2 being its own; X0–X5, P0–P28, H1–H5, T1–T5, R1–R6, Q1–Q8, HM0–HM9, N1–N10, WM1–WM6, WE1–WE4, SV1–SV7, ME1–ME11). Commit on `master` after each completed stage, once its gate is green, without waiting to be asked. The commit body says in full prose what was done and what was found. `.claude/` and `.tmp/` are never committed.
- **Temporary files** go in `.tmp/` (ignored).
- **The build** is `BlazorNative.proj` (targets in `common/build/`; README.md, Building): `dotnet build BlazorNative.proj -t:TARGET`. Name the file: `BlazorNative.slnx` beside it, kept for the IDE, makes a bare `dotnet build` fail with MSB1011. Results dated before Tooling-Plan T4 say `make test`, `make pack`, `make perf` and the like: the targets of the same names (`make window` is `dotnet run`).
- **Before a commit:**
  - always `dotnet build BlazorNative.proj -t:Test`: the tree check (the docs' links, host code apart, the folder, layer and project rules, the samples' components free of Blazor Native's names), `BlazorNative.Tests` (the renderer on lavapipe);
  - pages, CSS or text changed: `-t:UiReferenceCheck` (needs Chromium); new references only through `-t:UiReference`, looked at before committing;
  - the HTML parser (`1-engine/web`) changed: `-t:Html5Lib`, html5lib-tests against its baseline (needs the network on its first run); a run that only improves is recorded with `-p:Html5LibAccept=true` in the same commit, and a speed change measured with `1-engine/web/tests/bench/parse-bench.cs`;
  - a platform or the UI host changed: run an app headless (`BLAZOR_NATIVE_PLATFORM=Headless dotnet run --project 4-apps/uidemo/UiDemo -c Release -- 5`: no window, its frames drawn off screen through Vulkan; README.md, Building) and say what it printed; in a window only when the Wayland platform itself changed or the user asks, since a window opens on the user's desktop (user, 2026-12-03: app tests are headless);
  - packaging changed: `-t:Pack`, and `-t:Templates` (its generated apps build against the packed packages);
  - `BlazorNative.Sdk` changed: `-t:Templates` (it packs first);
  - the hosting model (`BlazorNative.Components`, `BlazorNative.App`, the headless platform) or the engine's layout, style or paint changed: `-t:Templates -p:TemplatesRun=true` (needs Chromium), Blazor's three templates run natively and compared with Chromium page by page (Hosting-Model-Plan HM9); a page that stops matching is the engine's to fix, or an entry of the proof's `Expected` with its Tech-Debt item;
  - UiDemo changed: its web build too (`dotnet publish 4-apps/uidemo/UiDemo -c Release -p:BlazorNative=false -o .tmp/uidemo-web`): its components must build for the browser (Hosting-Model-Plan HM8).
- **os.net is a downstream consumer, not a gate.** It takes the packages (`BlazorNativeVersion` in its `Directory.Packages.props`; packing the same version again replaces it) and checks them in its own pipeline, on its own schedule. Nothing here runs its targets or waits on them: its build changes under its own plans (user, 2026-12-04). A change it must follow is said where it is made, in the commit body and the plan's results; Engineering-Notes, "What a consumer follows", lists the kinds.

## Rules

- **Design.md holds the engine's rules:** goals (§1), performance rules (§3.2: sealed classes, structs, arrays, spans; nothing allocated per frame), rendering (§3.3), the explicit CSS subset (§3.4), strict markup (§3.5), and licences (§4: no dependency or ported code under a licence with conditions beyond open source; GPL never).
- **No runtime is special.** Nothing here references os.net. The only os.net names are the AppContext key `OsNet.System` and the platform name `OsNet`, by which `UiHost` finds the platform os.net brings. Per-OS code lives in a platform assembly behind `BlazorNative.Platform`.
- **Layers, slices and host code:** [Structure-Plan.md](common/Structure-Plan.md) §1–§3 is the one statement of these rules, and `common/tools/tree-check.cs`, run by `Test`, enforces those marked so. In short: `1-engine` → `2-platforms` → `3-framework` → `4-apps`, a project referencing only its own layer and those below, within its layer only its own slice or the layer's `common/`; a new file in the slice of its feature, in the lowest layer that can hold it; at most 6 subfolders and 15 files per folder (files grouped into subfolders, not piled up), and code only in leaf folders; what runs only on the development machine in a `tools/` or `tests/` folder, in C#, never shipped; a move is a renames-only commit, then the path fixes.
- **Every UI is built on Blazor Native** (os.net's OS-Plan D65). Vulkan and driver tests are not UIs and do not depend on it.
- **Vulkan 1.1 is the floor** (Android 10). Newer features are used where they are worth it, detected at startup, and the 1.3 path is never degraded for old devices; a 1.1 fallback sits beside it only when small.
- **Verified on target.** Code for a platform is done only once it has run there. Until then its Tech-Debt item says "never run" and what was checked instead (today W1 Win32, W20 X11; Android has run on phones since 2026-12-03, W22). No new target starts while two targets have never run, so macOS (W18) waits.
- **Scope: this machine's Wayland session** (user, 2026-11-29). Runs happen in the local sandbox only. Win32, X11 and Android stay built and unit-tested, kept compiling, not extended; work that needs them (W1, W2, W20–W22) waits. Engine work goes into the portable layers, with the Wayland side where a platform part is needed.
- **UiDemo's Tests tab is a benchmark** (user, 2026-12-01). Its scenarios are written plainly, the way an app would write them, with no more than basic Razor practice: they are not tuned to be fast. A cost a scenario shows is the engine's to fix, not the demo's to work around; a workaround in the demo hides what the benchmark is there to measure.
- **Be honest about gaps.** Existing Blazor component libraries need JS interop and CSS the engine lacks; say so when it matters.
