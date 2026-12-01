# Blazor Native — the project's tooling on .NET (Tooling Plan)

Move the project's own tools, scripts and build steps to .NET, so the .NET SDK is the only language runtime the repository needs, and keep the code that runs on the development machine apart from the code that ships. Generated C# comes from source generators. This follows os.net's Build-Plan (M1–M16), which made the same move: its conventions are taken where they fit.

**Status (2026-12-01): T1, T2 and T3 done** (§9). T4 and T5 planned (§5).

## 1. Problem

### 1.1 Three languages for one build

- `Makefile` (162 lines) wraps `dotnet` in shell glue: `sed` reads the version from `Directory.Build.props`, `find` locates an app's folder, `zip`, `cp`, `rm`, `date` and `git` name and pack releases, a shell loop clears the NuGet cache after `pack`, and `perf` pipes through `tee` and `grep -v`.
- Ten Python files, about 1,430 lines: five generators in `engine/tools` (`gen-css-properties.py`, `gen-entities.py`, `gen-css-colors.py`, `gen-unicode.py`, `spirv-cs.py`), five tools in `tests/tools` (`check-links.py`, `ui_reference.py`, `text_reference.py`, `ui-test-images.py`, `wayland-info.py`).
- `tests/spikes/u1-html/HtmlSpike/run-guest.sh` calls os.net's `system-test.py`, which os.net replaced with a C# project in its M6: the script no longer works.
- CI installs `python3` and runs `make test` and `make pack`; os.net's CI still runs `make pack` here (its Build-Plan M3 note).

### 1.2 Python in every build

`engine/tools/Shaders.targets` runs `spirv-cs.py` (which calls `glslc`) whenever `BlazorNative.Vulkan`'s shaders or project change: Python is a build prerequisite, not only a tool's.

### 1.3 Generated C# checked in and checked by hand

`Properties.g.cs`, `ComputedStyle.g.cs`, `Entities.g.cs`, `NamedColors.g.cs` and `LineBreakData.g.cs` (about 6,900 lines) are checked in. `make test` runs two generators' `--check` to catch a stale or hand-edited file; the other two need Chromium or ICU and are checked by nobody.

### 1.4 Tools inside the runtime's tree

- `engine/tools/` sits inside `engine/`, beside the assemblies that ship.
- `apps/tasks/RazorTasks` carries a benchmark (`Bench.cs`, `RazorBench.razor`, `BenchRow.razor`, `--bench`, `--bench-page`), and `apps/HtmlView` measurement modes (`--offscreen`, `--frames`, `--changes`, `--target`, `--device`); both apps ship in the `BlazorNative.Samples` package. Only `make perf` uses the bench, `--changes`, `--target` and `--whole`; os.net runs htmlview `--offscreen` with `--dump` and `--frames` (found in T3, §9).

## 2. Goal and success criteria

- No Python or shell script of the project's own: the build, the checks, the generators, the reference harness and the measurements run on the .NET SDK. `python3` leaves CI and the prerequisites.
- No `Makefile`: its targets are MSBuild targets (`dotnet build BlazorNative.proj -t:Test` and the rest), as os.net's are.
- Generated C# comes from source generators at compile time; no generated `.g.cs` is checked in and no `--check` step is needed. What only an outside program can answer (Chromium's colours, ICU's Unicode data) is snapshotted by a tool into a checked-in data file, which a generator turns into code.
- Host code is apart from runtime code by a rule a check enforces (§4.4).
- **Same results.** Generated sources equal today's `.g.cs` but for the header line that names their origin; the checks report the same findings; the reference set is logically the same (§4.5); every former make target produces what it produced.

## 3. Options considered

### 3.1 Generated code

- **Keep the generators as tools, port to C#, keep the `.g.cs` checked in.** Least change; keeps the `--check` step and stale-file risk. Not chosen: the user asked for source generators.
- **Source generators for everything (chosen).** Inputs in the repository become `AdditionalFiles`. A generator cannot run processes (analyzer rule RS1035) and must be deterministic, so Chromium, ICU and `glslc` stay outside it: a tool or an MSBuild step produces a data file, the generator reads it.
- **MSBuild inline tasks that write C# before `CoreCompile`** (os.net's shader step, `SpirvClass.cs`). Works and is proven there, but is a second codegen mechanism beside the generators; not chosen for code. Inline tasks stay available for build glue that is not code generation (§4.3).

### 3.2 The build's entry point

- **Keep make as a thin wrapper.** Leaves sed, find, zip and the shell in the build. Not chosen.
- **A file-based C# "make" (`dotnet run --file make.cs -- test`).** One more convention, unlike os.net's. Not chosen.
- **MSBuild targets on a root project (chosen).** As os.net (`OsNet.proj`, Traversal SDK, targets files). MSBuild already has the version, `ZipDirectory`, `Copy`, `RemoveDir`, `Exec` with captured output.

### 3.3 Where tools live

- **Any `*/tools/` folder is host code** (os.net's rule). Keeps a generator next to what it generates, but leaves tool folders inside the runtime's tree, which is what the user asked to separate.
- **One top-level `tools/` (chosen).** Every host program, generator, build glue file and data-snapshot tool is under `tools/`; test projects and their data stay under `tests/`. `engine/`, `framework/`, `platforms/` and `apps/` hold only what ships and the samples.

## 4. Key design decisions and constraints

### 4.1 Source generators

- One generator project under `tools/` (os.net's name pattern suggests `BlazorNative.Generators`), `netstandard2.0` as Roslyn requires, incremental generators (`IIncrementalGenerator`), one per table.
- Runtime projects reference it as an analyzer only (no reference to its assembly, private assets), so nothing of it enters the packages. A packed engine assembly must contain the generated code exactly as it does today; consumers (os.net) see no change.
- Generators read plain text: `System.Text.Json` and other packages are awkward to load beside an analyzer. Data files are line-based and parsed by hand.
- The tables:
  - **CSS properties** from `engine/BlazorNative/css/properties.txt`, with `KnownAtoms`' names read from the compilation (its syntax or symbols), not from the file system.
  - **Named character references** from a vendored data file in place of Python's `html.entities.html5` (WHATWG's list is frozen; CC BY 4.0, already in THIRD_PARTY_NOTICES, whose row is updated to name the data file and the generator). The data file is produced once from today's `Entities.g.cs` or from WHATWG's `entities.json`; either way the generated arrays must equal today's.
  - **Named colours** from a data file of names and values, which a hand-run tool snapshots from Chromium.
  - **Line-break data** from a data file of runs, which a hand-run tool snapshots from the host's ICU (with the Unicode and ICU versions recorded in it, as the header records them today).
  - **Shaders:** an MSBuild step runs `glslc` per shader into a text file of SPIR-V words; the files are `AdditionalFiles` and the generator writes the class. The step's incremental inputs and outputs keep a no-op build from running `glslc`.
- Generated sources must be inspectable: emitting them (`EmitCompilerGeneratedFiles`) into `build/obj` at least for the stage's comparison against the old `.g.cs`.

### 4.2 Tools

- A single-file tool is a file-based C# program with no project (the user's rule), with a `#!/usr/bin/env -S dotnet run --file` line. At a root that holds a project file, a bare `dotnet run x.cs` takes the project instead (os.net Engineering-Notes), hence `--file`.
- A tool too large or with shared code is a project under `tools/` (the Chromium lookup shared by the reference harness and the colour snapshot may justify one; implementer's call).
- Native libraries (ICU, HarfBuzz, FreeType, libwayland-client) are reached through `NativeLibrary` and function pointers; ICU's exports carry its major version as a suffix, found at run time as the Python does.
- Ports are logically identical, not formatted like Python (the user's rule in os.net): plain .NET formatting and System.Text.Json, with the same checks, options, exit codes, paths and findings.

### 4.3 The build

- A root `BlazorNative.proj` (Traversal SDK, as os.net, or a plain project calling the `MSBuild` task: implementer's call) with targets for everything make did: `Test`, `Pack`, `Release`, `Sdk`, `SdkAot`, `Android`, `UiReference`, `UiReferenceCheck`, `Perf`; make's variables become properties (`App`, `Rid`, `Pages`, `Ratio`, `PerfDiagnostics`). `make window` is not kept: `dotnet run --project apps/UiDemo` is the same, and VS Code's tasks exist.
- Build glue lives in `tools/build/` (targets files, inline tasks if any). `build/` stays the output folder only.
- A file-based program's first run compiles it (about 1 s here); nothing a no-op build runs may be one. `Test` and `Perf` may run them.
- `Test` runs the tree check and the links check, then `BlazorNative.Tests`. `Pack` keeps dropping the packed version from the NuGet cache.
- CI, VS Code's tasks, README, CLAUDE.md ("Before a commit", the os.net consumer steps) and the plans' commands name the targets.

### 4.4 Host code apart from runtime code

- `Directory.Build.props` marks a project under `tools/` or `tests/` as host code from its path (os.net's `OsNetHost`), builds it into `build/host/` and never packs it.
- A tree check (a file-based program under `tools/`, run by `Test`) fails on: any `.py` or `.sh` in the repository; a file-based program outside `tools/` and `tests/`; a runtime project (`engine/`, `framework/`, `platforms/`, `apps/`) referencing a host project other than as an analyzer. Each rule is seen to fail once before the stage is done.
- The benchmarks leave the sample apps for `tests/perf/` beside `PointerBench`: RazorTasks' 1,000-row bench and bench page, and HtmlView's change measurements. The apps keep what a user of them needs (HtmlView still opens a page in a window) and what os.net's harness runs (htmlview off screen with `--dump` and `--frames`, T3). What `Perf` measures stays the same measurement; Performance-Plan's figures remain comparable.

### 4.5 The reference set after the port

The Chromium references (`tests/reference/expected/*.json`) and text references (`tests/reference/text/*.json`) are rewritten once in System.Text.Json's formatting; the manifest's hashes change with them. The screenshots must not change (Chromium draws them). The proof is that every rewritten file parses to the same values as before and `BlazorNative.Tests` passes unchanged.

## 5. Stages

T1, T2 and T3 are independent and may run in parallel; T4 needs all three; T5 needs T4.

- **T1 — Source generators.** The generator project; the five tables (§4.1); the colour and Unicode snapshot tools as file-based programs writing data files; `engine/tools/` and its Python removed; THIRD_PARTY_NOTICES and the docs that name the generators updated. Gate: every generated source equals the old `.g.cs` but for its header; no `.g.cs` left in the tree; the snapshot tools, run here, rewrite their data files unchanged; `make test` (with the generators' `--check` lines gone); `make pack`, and the packed `BlazorNative.dll` holds the same generated types.
- **T2 — Test and reference tools.** `check-links`, the Chromium reference harness, the text references, the test-image writer and `wayland-info` in C# under `tools/`; `tests/tools/` removed; `run-guest.sh` removed (broken, §1.1) with a note in its spike's README; the Makefile's lines call the new tools. Gate: the links check reports the same findings (seen to fail on a planted dangling link); `make ui-reference` rewrites the references to the same values (§4.5), `make ui-reference-check` passes; each text reference regenerates to the same values; `wayland-info` prints what the Python printed; `make test`.
- **T3 — Benchmarks out of the samples.** §4.4's moves; `make perf` runs the new projects. Gate: `make perf` runs end to end and its figures are within run-to-run noise of the last run's; the samples build and run (`make window APP=RazorTasks`, `APP=HtmlView` with a page); `make test`; `make pack`.
- **T4 — make to MSBuild.** The root project and targets (§4.3); `perf` orchestration in C#; `Makefile` removed; CI without Python; docs, CLAUDE.md, VS Code updated. Gate: every target run once and its outputs compared with make's (release zips' file lists, the SDK zip and its NativeAOT build, the packages' contents, the perf report's shape); `Test` and `Pack`; then os.net's `Unit` and `VenusTest` against the packed version.
- **T5 — Host apart, enforced.** Host marking and `build/host/`; the tree check in `Test` (§4.4); README's layout table describes `tools/`. Gate: each tree-check rule seen to fail and then pass; `Test`; `Pack` contains no host assembly.

## 6. Risks and failure modes

- **A generator that differs silently.** The comparison against the old `.g.cs` is the test; it is done before the old files are deleted, on emitted sources.
- **Generator caching.** An incremental generator that reads `KnownAtoms` badly, or captures non-equatable state, regenerates every keystroke or, worse, misses a change. A change to `properties.txt` or `KnownAtoms` must show in the next build.
- **Analyzer reference leaking into packages.** The packed `.nuspec` must not list the generator.
- **A harness port that checks less.** `ui_reference.py` validates the 1/64 grid, viewports, ratios and states; each check is carried and seen to trigger where practical.
- **First-run compile in a target** slows the first `Test`; acceptable, not on a no-op build.
- **Root `.proj` beside `BlazorNative.slnx`:** a bare `dotnet build` at the root fails with MSB1011; commands name the file, or the `.slnx` goes (§7).
- **Parallel stages** touch the Makefile and the docs; conflicts are resolved when they land.

## 7. Open decisions

- Traversal SDK or a plain root project; whether `BlazorNative.slnx` stays for the IDE.
- Where the generator project and data files sit inside `tools/`, and the data files' format.
- Whether the reference harness is one file or a project, and what it shares with the colour snapshot.
- Whether the test-image writer is kept at all (run once; its PNGs are committed and must not be regenerated, as zlib's bytes would differ).
- ~~The new names of the benchmark projects and how HtmlView's measurement code is split from the viewer.~~ Decided in T3 (§9): `PageBench` and `RowsBench`; the viewer stays in HtmlView with hooks.

## 8. Test intentions

- Generated code: equal to what was checked in, for each table, and still equal after a no-op rebuild.
- Checks: same findings; each new rule fails on a planted violation.
- References: logically equal after the one rewrite; screenshots byte-identical.
- Build: every former make target's output compared once; the consumer (os.net) builds and runs its tiers on the packed engine.

## 9. Progress

Each stage's result is added here when it is done.

- **T1 (done).** `tools/BlazorNative.Generators` (netstandard2.0, Roslyn 4.14) holds five incremental generators, one per table; `BlazorNative`, `BlazorNative.Text` and `BlazorNative.Vulkan` reference it as an analyzer only and emit the generated sources under `build/obj`. Their inputs are AdditionalFiles beside the code they become, not under `tools/` (§7's question): `css/properties.txt` with `KnownAtoms.Names` read from the syntax tree; `markup/entities.txt`, WHATWG's 2,231 references (all of `html.entities.html5`, legacy forms included, of which the generator keeps the 2,125 that end in ';'); `css/named-colors.txt` and `BlazorNative.Text/line-break.txt`, written by the file-based `tools/snapshot-css-colors.cs` (Chromium 158) and `tools/snapshot-unicode.cs` (Unicode 17.0.0, ICU 78), each recording its source's version; and the shaders, which `tools/build/Shaders.targets` compiles with glslc into one file of SPIR-V words each. A bad data line is build error BN0001 at its file and line. `engine/tools/`, its five Python scripts and the five checked-in `.g.cs` (6,900 lines) are gone, and with them the generators' `--check` lines in `make test`; Python is now needed only by `tests/tools` (T2).
  - *Same output.* Each of the six generated sources (`Properties`, `ComputedStyle`, `Entities`, `NamedColors`, `LineBreakData`, `Shaders`) equals the old `.g.cs`, or for the shaders what `spirv-cs.py` wrote, line for line past its two header lines. Both snapshot tools, run here, rewrote their data files unchanged. The packed `BlazorNative.dll` and `BlazorNative.Vulkan.dll` list the same types, members, IL sizes, user strings and array data as 1bdbc52's build; `BlazorNative.Text.dll` differs only by the nested class below. No package lists the generator.
  - *Incremental.* A no-op build skips `CompileShaders`; an edited shader runs glslc for that shader alone, an edited `ui.glsl` for all six. An edited initial value in `properties.txt`, and `content` taken out of `KnownAtoms.Names`, each changed the emitted `Properties.g.cs` on the next build (the latter moving `content` to a fresh keyword atom), and putting them back restored it byte for byte. The pipelines carry only strings and arrays compared by value.
  - *Found.* Generated sources come after every file of the project, so a partial class's hand-written static initialisers now run before its generated tables exist: `LineBreakData`'s direct table, built by a field initialiser from `Starts`, failed its type initialiser and 607 tests with it. It is now built on first use in a nested class, as `CssProperties.GroupMembers` already was (Engineering-Notes). File-based tools are compiled with `PublishAot`, so the repository's `TreatWarningsAsErrors` turns `JsonSerializer`'s reflection overloads into errors; the colour snapshot reads Chromium's JSON with `JsonDocument`. `make android` on a fresh tree fails to restore the Android platform project, independently of T1 (Tech-Debt W24); restored by hand, it builds with the generators.
  - `make test` (1,565 passed), `make pack`, `make android` (after W24's restore).
- **T2 (done).** The five tools of `tests/tools` are file-based C# programs under `tools/`, each one file with the `dotnet run --file` line and the executable bit: `check-links.cs`, `ui-reference.cs` (the Chromium harness), `text-reference.cs` (HarfBuzz, FreeType and ICU through `NativeLibrary` and function pointers, HarfBuzz's draw callbacks as `[UnmanagedCallersOnly]` methods, FreeType's records with `CLong` for C's `long`), `ui-test-images.cs` and `wayland-info.cs` (libwayland-client the same way). `make test`, `make ui-reference` and `make ui-reference-check` call them; `tests/tools/` is gone, and so is `run-guest.sh`, whose spike README now says how to run the spike in the guest by hand. The docs and comments that named the scripts name the tools, and README's layout has a `tools/` row. Two open decisions of §7 are settled: the harness is one file (the Chromium lookup it could share with T1's colour snapshot is ten lines, not worth a project), and the test-image writer is kept, ported, never to be run on the committed images. The references keep one item per line, so that a diff names the nodes that moved, with each item in System.Text.Json's compact form, an object's members indented, non-ASCII text left as it is (`UnsafeRelaxedJsonEscaping`) and the manifest's keys sorted as before; the manifest's geometry and style hashes are now taken over that compact form, keys sorted. Results:
  - `check-links` reported the same ten findings, line for line, as the Python on a planted document (anchors, schemes, a fence, CR, CRLF and form-feed line ends), and both exit 1 on them and 0 with `--report`.
  - `make ui-reference` rendered the 56 references in 31 s and rewrote the 91 JSON files; each parses to the same values as before, the manifest's every field but its geometry and style hashes included, and none of the 72 screenshots changed. `make ui-reference-check` found 56 of 56 matching. Every check of the harness was made to fail, with the Python's message: a bad `bn-state`, a viewport Chromium widens (60×40 becomes 500 wide), a value off the 1/64 px grid (an SVG rect), one off the device grid and a dump's viewport at a ratio (a planted page added to a copy's ratio list), and a manifest with a changed geometry hash, screenshot hash and font digest. The state screenshots of `08-states`, `09-scroll`, `10-forms` and a planted page with `hover,active` and a viewport scroll came out byte for byte as the Python's.
  - Each text reference, regenerated by both, is the same value for value (HarfBuzz 15.0.0, ICU 78, FreeType 2.14.3). `fonts` and `masks` regenerate the committed values. `shaping` and `breaks` do not, for either tool: they lag the reference pages and the vendored faces (Tech-Debt S89), so the committed values were kept and only rewritten in the new layout, and `LiberationSans-BoldItalic.json` was not added.
  - The test images, written into a scratch copy of the repository, came out byte for byte as committed: .NET's `ZLibStream` at `SmallestSize` compressed them as Python's zlib had.
  - `wayland-info` prints what the Python printed here (44 globals, the TV's output at 3840×2160, 120 Hz, scale 2), and both exit 1 without a display.
  - `make test`: 1,565 passed, 1 skipped.
  - Found: the sandbox's task cap (2,048, threads included) was near full with other agents' builds; MSBuild's nodes then fail to start threads, and one Chromium run hung until the harness's 120 s timeout (Engineering-Notes, "This machine"). The porting gotchas (the AOT analyzers on file-based programs, a program's own folder, raw values in an indented writer) are in Engineering-Notes.
- **T3 (done).** The benchmarks left the sample apps for `tests/perf/`, beside `PointerBench`, and `make perf` runs them; what they measure is unchanged.
  - **`tests/perf/RowsBench`** (`rowsbench`) holds razortasks' bench as it was: `Bench.cs`, `RazorBench.razor` and `BenchRow.razor`, moved with their history. `rowsbench N [FONTDIR]` is the old `razortasks --bench N`, `rowsbench --page ROWS PATH` the old `--bench-page`. RazorTasks keeps only the task list (`razortasks [SECONDS]`).
  - **`tests/perf/PageBench`** (`pagebench`) references HtmlView and adds `--changes N [--target ID]` and `--whole` to its options. HtmlView's code moved from top-level statements into `Viewer` (`apps/HtmlView/Viewer.cs`), whose `ViewerHooks` let a host see the page once loaded (`--whole` turns culling off there) and measure after the first frame, off screen or in a window, with a function that draws a frame. A test project referencing an app is allowed (as `PointerBench` references UiDemo); the app knows nothing of the bench.
  - **Deviation: HtmlView keeps `--offscreen`, `--size`, `--device`, `--dump` and `--frames`.** §1.4 said os.net used none of the measurement modes; a grep of os.net (2026-12-01) found the packed htmlview run `--offscreen --size 640x400 --dump FILE` for its image references (`4-apps/graphics/tests/reference/references.json`) and `--offscreen --frames 120` for its GPU baseline and a Venus step (`Baselines.cs`, `common/tests/system/Steps.cs`). Taking them out would break the consumer the samples package exists for, so only what `make perf` alone used moved: `--changes`, `--target` and `--whole`. `--device` stays as a viewer's choice of GPU. `make perf`'s last run, htmlview's cold first frame under ReadyToRun, still runs the shipped htmlview.
  - **Same measurements.** `make perf` on the unchanged tree (`.tmp/perf/20261201-200013-1bdbc52.txt`) and after (`…-200422-1bdbc52-dirty.txt`): the same 127 lines, the old prefixes `htmlview:` and `razortasks:` now `pagebench:` and `rowsbench:`. Every per-frame, per-change and per-row byte figure is equal; the first loads' differ by 6,192 B, as two loads of the spike page differed within the baseline run itself (Engineering-Notes' known first-load variance). Steady frames on the spike page 0.993 → 0.946 ms, 0 B; its layout change on `body` 1.996 → 1.975 ms of layout; on `section#p4` 2.125 → 2.066 ms; the 10,000-row page's text change 5.665 → 5.858 ms; one Razor row of 1,000 0.056 → 0.057 ms and its update 1.150 → 1.120 ms, 24,216 B both; ReadyToRun's cold first frame 128 → 126 ms. Of 283 times that differ, 15 moved more than 15%: six in pointerbench, whose code did not change (a style phase, GPU p90s), and nine parts of the moved benches' lines under 2 µs a row or 0.15 ms; the largest, the 10,000-row direct API prepend (0.29 → 0.51 µs a row), reads 0.29 or 0.46–0.47 in both the old `razortasks --bench` and `rowsbench`, run alternately three times each. The page bench's cold start compiles 2,659 methods where htmlview compiled 2,651: its argument loop and the hooks.
  - **Checked:** `make window APP=RazorTasks ARGS=5` and `make window APP=HtmlView ARGS="tests/reference/pages/08-states.html 5 --dump …"` open on this Wayland session (RADV, ratio 2) and present their first frame; htmlview's read-back shows the page in its frame. htmlview's os.net commands (`--offscreen --size 640x400 --dump`, `--offscreen --frames 120`) run as before, and `htmlview --changes` is now an unexpected argument. `make test`; `make pack`, whose `BlazorNative.Samples` holds no `rowsbench`, `pagebench`, `RazorBench` or `--changes`.
