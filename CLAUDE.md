# Blazor Native — working here

Instructions for agents and contributors. What the project is and how it is laid out: [README.md](README.md). Its design and plans: [docs/](docs/).

## Knowledge lives in the repository

Put what you learn where the next person will look, not in an agent's private memory:

| What | Where |
|---|---|
| A design choice, rule or decision | [docs/Design.md](docs/Design.md), or the section of the plan it belongs to |
| A stage's result and measurements | the plan's results section (UI-Engine-Plan §11, Interaction-Plan §9, Components-Plan §9, Cross-Platform-Plan §9, Performance-Plan §9, HiDPI-Plan §9, Tooling-Plan §9) |
| A defect, gap or cleanup | [docs/Tech-Debt.md](docs/Tech-Debt.md), under its rules |
| A gotcha, oracle finding, tool or environment fact | [docs/Engineering-Notes.md](docs/Engineering-Notes.md) |
| How to work here | this file |

Update the doc in the same commit as the change that taught it. A doc that has gone stale is fixed when found.

## How work is done

- **By stages.** Each plan in `docs/` has stages (U1.x–U4.x, U5.8–U5.9, X0–X5, P0–P22, H1–H5, T1–T5). Commit on `master` after each completed stage, once its gate is green, without waiting to be asked. The commit body says in full prose what was done and what was found. `.claude/` and `.tmp/` are never committed.
- **Temporary files** go in `.tmp/` (ignored).
- **The build** is `BlazorNative.proj` (targets in `tools/build/`; README.md, Building): `dotnet build BlazorNative.proj -t:TARGET`. Name the file: `BlazorNative.slnx` beside it, kept for the IDE, makes a bare `dotnet build` fail with MSB1011. Results dated before Tooling-Plan T4 say `make test`, `make pack`, `make perf` and the like: the targets of the same names (`make window` is `dotnet run`).
- **Before a commit:**
  - always `dotnet build BlazorNative.proj -t:Test`: the tree check (the docs' links, host code apart), `BlazorNative.Tests` (the renderer on lavapipe);
  - pages, CSS or text changed: `-t:UiReferenceCheck` (needs Chromium); new references only through `-t:UiReference`, looked at before committing;
  - a platform or the UI host changed: run an app in a window (`dotnet run --project apps/UiDemo -c Release`) and say what was tried by hand;
  - packaging changed: `-t:Pack`, and build a consumer (os.net, below).
- **os.net is a consumer.** Its checkout, when present, is `../os.net`. After `dotnet build BlazorNative.proj -t:Pack` here, `dotnet build -t:Unit` and `dotnet build -t:VenusTest` there (under the lock its QEMU tiers share, Engineering-Notes "This machine") (its test tiers are MSBuild targets since its Build-Plan M3; older docs here say `make unit` and `make venus-test`) exercise the engine in its guest. A new version is pinned there (`BlazorNativeVersion` in its `Directory.Packages.props`); packing the same version again replaces it.

## Rules

- **Design.md holds the engine's rules:** goals (§1), performance rules (§3.2: sealed classes, structs, arrays, spans; nothing allocated per frame), rendering (§3.3), the explicit CSS subset (§3.4), strict markup (§3.5), and licences (§4: no dependency or ported code under a licence with conditions beyond open source; GPL never).
- **No runtime is special.** Nothing here references os.net. The only os.net names are the AppContext key `OsNet.System` and the platform name `OsNet`, by which `UiHost` finds the platform os.net brings. Per-OS code lives in a platform assembly behind `BlazorNative.Platform`.
- **Host code apart from runtime code** (Tooling-Plan §4.4). What runs only on the development machine (generators, tools, tests, benchmarks, spikes, build glue) lives under `tools/` or `tests/`; `Directory.Build.props` marks it `BlazorNativeHost` from its path, builds it into `build/host/` and never packs it. `engine/`, `framework/`, `platforms/` and `apps/` hold what ships and the samples, and reference host code only as a source generator (`OutputItemType="Analyzer"`, `ReferenceOutputAssembly="false"`). A program is a C# project or a file-based C# program under `tools/` or `tests/`, never a Python or shell script. `tools/tree-check.cs`, run by `Test`, enforces all three.
- **Every UI is built on Blazor Native** (os.net's OS-Plan D65). Vulkan and driver tests are not UIs and do not depend on it.
- **Vulkan 1.1 is the floor** (Android 10). Newer features are used where they are worth it, detected at startup, and the 1.3 path is never degraded for old devices; a 1.1 fallback sits beside it only when small.
- **Verified on target.** Code for a platform is done only once it has run there. Until then its Tech-Debt item says "never run" and what was checked instead (today W1 Win32, W20 X11, W22 Android). No new target starts while two targets have never run, so macOS (W18) waits.
- **Scope: this machine's Wayland session** (user, 2026-11-29). Runs happen in the local sandbox only. Win32, X11 and Android stay built and unit-tested, kept compiling, not extended; work that needs them (W1, W2, W20–W22) waits. Engine work goes into the portable layers, with the Wayland side where a platform part is needed.
- **UiDemo's Tests tab is a benchmark** (user, 2026-12-01). Its scenarios are written plainly, the way an app would write them, with no more than basic Razor practice: they are not tuned to be fast. A cost a scenario shows is the engine's to fix, not the demo's to work around; a workaround in the demo hides what the benchmark is there to measure.
- **Be honest about gaps.** Existing Blazor component libraries need JS interop and CSS the engine lacks; say so when it matters.
