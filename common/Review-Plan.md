# Blazor Native — fixes from the review of 2026-12-02 (Review Plan)

A whole-project review on 2026-12-02 (seven readers, one per area: CSS and style, markup and view, layout and paint, text and Vulkan, platforms and host, build and tests, docs) found about 110 defects, inconsistencies, duplications and stale docs, none of them in [Tech-Debt.md](Tech-Debt.md). This plan fixes them in eight stages, Q1–Q8, one area each.

**Status (2026-12-03): done** (Q1–Q8, §9, with its closing summary). What it registered rather than fixed is in Tech-Debt: S91–S93, W25, E12, and gaps added to E2 and E3.

## 1. Problem

The findings were made by reading the code; seven were checked again in the source before this plan (marked ✔). The rest are leads: each stage confirms a finding before it fixes it (§4).

### 1.1 Defects that users meet

- ✔ A disabled `<button>` still runs its click handler: `Interaction.Click` checks only `FormControl.Of(target)`, which is null for a button (`1-engine/common/BlazorNative/view/Interaction.cs`, `Click`); `Interaction.IsDisabled` knows buttons but only focus uses it.
- ✔ `input type=password` is an ordinary text field: painted in clear, copied by Ctrl+C and Ctrl+X, words selected by a double click (`markup/FormControl.cs`, `KindOf`).
- An open select keeps its highlight as an index; a render that drops options while it is open, then Enter, throws (`Interaction.cs`, `ChooseOption` and the select keys).
- ✔ `animation: x infinite` with no duration never ends: its active time is 0 × ∞ = NaN (`style/Animations.cs`, `Sample`).
- ✔ Negative transition and animation delays are dropped as invalid (`css/CssValueParser.cs`, `Time`).
- Keyframe values skip font-size resolution and var() substitution (`style/StyleEngine.cs`, `ComputeValue`).
- ✔ Recovery from a lost device fails: `ScreenPresenter.DestroySwapchain` checks `vkDeviceWaitIdle`, which throws on a lost device, past every catch, and leaks the rest of `Dispose` (`1-engine/vulkan/BlazorNative.Vulkan/glue/Presentation.cs`). Past that, the new renderer is given no display list, since the page has not changed, and the window stays blank until input (`3-framework/common/BlazorNative.App/UiHost.cs` `Run`, the same in `4-apps/htmlview/HtmlView/Viewer.cs`).
- A glyph mask taller than an atlas page (about 520 CSS px at ratio 2) throws out of `UiRenderer.BuildInstances` (`1-engine/text/BlazorNative.Text/GlyphAtlas.cs`).
- An exception in an animation-frame callback or a posted continuation (an `async void` handler) ends the app (`UiWindow.BeforeFrame`, `UiDispatcher.Drain`).
- Element calls from Blazor's `OnAfterRender` (`FocusAsync`) dispatch Change, Blur and Focus synchronously inside Blazor's render batch (`3-framework/components/BlazorNative.Components/UiElements.cs` → `Interaction.SetFocus`).
- Wayland: a `repeat_info` with rate 0 while a key repeats divides by zero (`WaylandPlatform.Repeat`).

### 1.2 Engine correctness

- Layout:
  - a stretched flex item ignores its min and max cross size;
  - `position: absolute` among inline content is laid out in flow;
  - the canvas's background gradient is never painted;
  - anonymous blocks inherit the parent's overflow, so they leave the scroll range;
  - min-content is summed across atomic inlines;
  - a fixed `::before`/`::after` is placed at its element;
  - the `<a><div>` diagnostic is added on every layout pass;
  - percentage padding and margin on inline boxes resolve against 0;
  - a negative border-box content height counts as indefinite;
  - inline-block percentage heights never resolve;
  - the flex automatic minimum is not capped by the max;
  - `overflow: clip` establishes a formatting context;
  - the ellipsis ignores `text-indent`;
  - a short PNG header faults every image load.
- CSS and style:
  - numbers interpolate as quantities (`text-decoration-line` is a bit set; `z-index` and `order` must round);
  - gradient stops in em/rem/vw `calc()` stay unresolved;
  - an at-rule with a block inside a style rule swallows the next declaration;
  - `@keyframes` is parsed a second time from a substring, which places its diagnostics wrongly, drops a bad keyframe selector silently, keeps `!important` and ignores the enclosing `@media`;
  - `center left` positions, basis-first `flex`, math in shadow lengths, string animation names and `steps(1, jump-none)` are misparsed.
- Text and Vulkan:
  - gradients interpolate in straight alpha (a dark fringe toward `transparent`);
  - `Kerning` skips the next pair after a failed match;
  - GPOS placements are shaped but dropped;
  - `Font.Load` throws on short tables instead of reporting;
  - `SetImages` leaves stale batches;
  - the in-flight fence is reset before recording rather than before submit;
  - the swapchain asks for transfer usages without checking support;
  - `Gpu` leaks its instance when device creation fails.
- Interaction:
  - a control created after the first style pass sets `:checked` without notifying;
  - a `type` change loses the typed value;
  - `KeyUp`, `PointerCancel` and `Tick` skip `ForgetRemoved`;
  - Space activates on keyup after a prevented keydown;
  - Tab from outside the tab order restarts at the first element;
  - leaving the window sends no `pointerout`;
  - `Dispatched` drops enters but keeps leaves;
  - `RemoveClass` splits on spaces only;
  - a hidden input is labelable through `for`.
- Platforms and host:
  - keys that neither have a name nor type text are delivered differently on each platform (Win32 sends only the up, Android neither);
  - Android has no `WakeWait`, and its `TakeInput` wakes once per item and allocates per pass;
  - event arguments miss `MetaKey`, and `Type` for pointer and mouse events;
  - Alt+Left/Right are taken for history in apps without one and leave a lone key-up.

### 1.3 Allocation against Design.md §3.2

`FormControl.Options()` and `LabelOf` allocate on every layout, box-tree build, open-list paint and pointer move. Spaced text allocates a glyph array per item per layout. `CssMedia.Matches` allocates a closure per `@media` per resize step. Attribute names are interned per call where `KnownAtoms` should hold them.

### 1.4 Duplication and dead code

- Duplicated logic:
  - "disabled" is decided three ways (Interaction, FormControl, Selector), which caused the button defect;
  - `Viewer` copies `UiHost.Run`;
  - app start-up is copied into four apps, two of them with the wrong base directory for the APK;
  - the os.net check is written six times, and the time since start three ways;
  - Wayland and X11 duplicate their libc and xkb interop;
  - font selection is written three ways, and the package's ignores `BlazorNativeFonts`.
- Smaller duplicates: `Snap`, `LineMap`, the unit tables, `Angle`, `PixelRect` and `AtlasEntry`/`GlyphSprite`, `SubpixelSteps`, and the cache key's group list.
- Dead code: the sample glue in `Gpu` and `Presentation` (`Kernel`, `Dispatch`, `Copy`, the compute path, `IScene`'s checks), `FontSet.Shape`, `RuleSet.Entries`, `Easing`'s `beforeFlag`, unreachable marker arms, `UiPage.ElementAt`, and `DomRenderer`'s second constructor.

### 1.5 Build and tests

- ✔ The `Release` target copies `README.md` unconditionally, and only UiDemo has one.
- The `Test` target always builds Debug, while the layers disagree on what Debug means (`Optimize` is set per project in layers 2–4 only).
- `UiReferenceCheck` passes when Chromium is missing. A failed Vulkan device init makes every render test return early as a pass (one guard copied about eight times).
- ✔ `StyleTests` asserts `CacheHits >= 0`.
- `TestResults/` lands in the source tree, unignored.
- `tree-check.cs` does not check that a project's folder carries its name, nor that project names are unique.
- `Shaders.targets` defaults to Vulkan 1.2 against the 1.1 floor.
- `net11.0` is hard-coded in target paths.
- Redundant project references.
- Shared test helpers live inside test classes (`HitTestTests.ById` is used 79 times) and are copied between them.
- Repository paths are repeated as literals.
- The file programs find the root three ways.

### 1.6 Docs

- The UiDemo and SDK READMEs still say HiDPI text is soft and dead keys do not work, both wrong on Wayland.
- `THIRD_PARTY_NOTICES.md` leaves out the shipped Liberation Sans Bold Italic.
- `make` is still given as an instruction outside dated results.
- Docs left stale by the restructure: "the plans in this folder", Tooling-Plan's old folder names, "UiTests".
- Six plans have no status line.
- Cross-Platform-Plan §7 lists as open two decisions that §9 records as taken.
- The three prerequisite lists disagree.
- Python-era leftovers remain.
- Code comments cite os.net's documents (UI-Plan, System-UI-Plan, Input-Plan).
- Stale or duplicated doc comments.
- Tech-Debt rows are out of order.
- Mirror-Plan sits in `1-engine/` though it spans layers 1 and 3.
- The host-code and folder rules are restated in five places.

## 2. Goal and success criteria

- Every finding is fixed, or registered in Tech-Debt.md with its evidence, or dropped with a reason in this plan's results; none is left unaccounted for.
- Each fixed defect has a test that failed before the fix (Tech-Debt.md's rule: a fix cites its evidence). Layout, paint and CSS fixes are judged against Chromium through a reference page where the behaviour is visible.
- No behaviour changes but the fixed ones: the reference set, `Perf`'s figures and the test count hold, apart from tests added or deliberately removed.
- After Q1, a missing tool or device fails a gate instead of passing it.

## 3. Options considered

- **One stage per area, run one after another (chosen).** Each area's files are mostly its own, so a stage reads one area's code in full and its commit is reviewable alone. They run in sequence, not in parallel worktrees: this machine's task limit stops parallel builds (Engineering-Notes, This machine), and every stage writes to the same docs (Tech-Debt, this plan's results).
- **One stage per kind (all bugs, then all duplication, then all docs).** Each kind crosses every area, so each stage would read the whole tree again and conflict with the next. Rejected.
- **Registering everything in Tech-Debt and fixing nothing now.** Most items are S-sized and well located; registering costs nearly as much as fixing. Rejected, except for what turns out larger than a stage should carry (§4).

The infrastructure goes first, so that the later stages' gates are trustworthy. The docs go last, so they describe the code as the other stages leave it.

## 4. Key decisions and constraints

- **Confirm before fixing.** A finding is a lead. A stage reproduces it first: a failing test, a reference page that differs from Chromium, a grep that shows the code dead. A finding that does not reproduce is dropped and its reason recorded.
- **Too large for the stage → Tech-Debt.** A fix that needs design beyond the finding gets a Tech-Debt row with the evidence found, and the stage moves on. Examples: masked password fields if they grow past an S; Win32's key-event rule, which cannot be run here (W1); Android's changes, never run (W22).
- **The seam decides once.** For the key events that type nothing, the rule is set in `BlazorNative.Platform`'s contract and each platform follows it. Win32 and Android are compiled and unit-tested only, as their items say.
- **Design.md's rules hold.** Every class stays sealed. The allocation fixes keep §3.2: no new per-frame allocation, as the allocation-exact tests (S68) prove. The CSS fixes stay inside the explicit subset (§3.4), and anything added to the subset is added to Design.md and `properties.txt` with it.
- **Moves as renames first.** Moving test helpers into `support/` and moving Mirror-Plan are renames-only commits, then the fixes (Structure-Plan §3).
- **No demo workarounds.** UiDemo's Tests tab is a benchmark and is not touched to hide a cost (CLAUDE.md).

## 5. Stages

Each stage reads its area's findings in §1, confirms, fixes, records its results in §9, and commits on `master` once its gate is green. Every gate includes `dotnet build BlazorNative.proj -t:Test`; the extras follow CLAUDE.md "Before a commit".

- **Q1 — build and test infrastructure (§1.5, build half).**
  - `Release` works for every app.
  - `Test` builds the configuration it is given, Release by default.
  - Shipped and host projects take their build settings from `Directory.Build.props` by role, so Debug means the same in every layer.
  - `TestResults/` goes under `build/`.
  - `UiReferenceCheck` fails without Chromium, unless asked not to.
  - Render tests fail without a device when the gate requires one; one shared guard replaces the copies.
  - Fix the tautological assertion and the missing length checks.
  - `tree-check.cs` checks project folder names and unique project names; Structure-Plan §3 says only what is enforced.
  - `Shaders.targets` defaults to Vulkan 1.1.
  - Take the TFM from its property.
  - Drop redundant references.
  - Gate: `Test` (same count, now in Release), `Pack`, `Release` for two apps, `UiReferenceCheck`.
- **Q2 — test support (§1.5, tests half).**
  - Shared helpers move from test classes into `support/`, renames first.
  - The copied comparison helpers become one; the two `ById` semantics are settled.
  - Repository paths come from `Repository`.
  - The skipped `LayoutDebug` and the opt-in PNG dump stop counting as tests.
  - HtmlSpike's `Corpus.cs` moves to where both its users can reach it.
  - Structure-Plan R3's scope is updated to match.
  - Gate: `Test`, the same tests passing (count changes only for the removed non-tests).
- **Q3 — markup, view and forms (§1.1 the first three items, §1.2 interaction, §1.3 forms, §1.4 its duplicates).**
  - One element-level definition each of disabled, link and labelable.
  - The select keeps its highlighted element, not an index.
  - Password fields masked, with copy and cut refused, or registered (§4).
  - `FormControl` options and labels walked and cached without allocation.
  - The attribute atoms in `KnownAtoms`.
  - The remaining interaction defects.
  - Gate: `Test`, `UiReferenceCheck` if a page changed, UiDemo's forms tried in a window.
- **Q4 — CSS and style (§1.1 animations and delays, §1.2 CSS and style).**
  - Each parser fix proved against a Chromium reference page or a parser test.
  - `@keyframes` consumed by the syntax layer as `@media` is, ending its second parse.
  - Interpolation by property type.
  - `CssMedia` without a closure.
  - One unit table and one `Angle`.
  - The cache key built from `InheritingGroups`.
  - The dead `Entries` and `beforeFlag` removed.
  - The comments citing UI-Plan.md repointed.
  - Gate: `Test`, `UiReference` for new pages (looked at before committing), `UiReferenceCheck`.
- **Q5 — layout and paint (§1.2 layout).**
  - Each defect against a reference page where visible, else a layout test.
  - The diagnostic reported once per element.
  - Spaced glyphs without a per-pass array.
  - `PngDecoder` bounds-checked.
  - Duplicate helpers merged; misplaced doc comments fixed.
  - The image and scroll files' namespaces made to match their folders, or the reason recorded.
  - Gate: `Test`, `UiReference` for new pages, `UiReferenceCheck`, `Perf`'s layout and paint figures within noise.
- **Q6 — text and Vulkan (§1.1 device loss in the presenter and oversized glyphs, §1.2 text and Vulkan).**
  - Dispose paths that survive a lost device.
  - Oversized masks left out and counted, as `LeftOut` does.
  - Premultiplied gradient stops, against a reference page with a translucent stop.
  - The kerning, GPOS, font-loading, fence, swapchain-usage and instance-leak fixes.
  - The os.net sample glue's dead code removed.
  - `PixelRect`, `AtlasEntry` and `SubpixelSteps` taken from Paint.
  - Gate: `Test` (both Vulkan paths), `UiReferenceCheck`, UiDemo in a window; os.net's `Unit` and `VenusTest` after `Pack`, under its lock, since the guest is the renderer's other user.
- **Q7 — host, components and platforms (§1.1 the rest, §1.2 platforms, §1.4 host duplicates).**
  - A new renderer starts from the page's display list.
  - Exceptions from callbacks and continuations reported and survived.
  - Element calls queued out of a render batch.
  - Wayland's repeat guarded.
  - The key-event rule set at the seam.
  - Android's wake and input queue.
  - The event arguments' missing fields.
  - Alt+arrows taken only where there is history.
  - `Viewer` on `UiHost`'s loop.
  - One os.net check and one time-since-start.
  - One app start-up helper.
  - Linux interop shared by Wayland and X11.
  - One font-selection targets file for the package and the SDK.
  - The stale comments citing os.net's documents.
  - Gate: `Test`, `Pack` and os.net's `Unit` and `VenusTest` (packaging changed), UiDemo and htmlview in a window by hand, saying what was tried.
- **Q8 — docs (§1.6).**
  - User-facing READMEs per platform.
  - The licence notice.
  - `make` → targets outside dated results.
  - Stale names and paths.
  - Status lines on every plan.
  - Cross-Platform §7.
  - One prerequisite list.
  - Tech-Debt sorted and its os.net ID list completed.
  - Mirror-Plan's place (renames first if it moves).
  - The restated rules cut to one source with links.
  - Gate: `Test` (links).

## 6. Risks

- **Test in Release.** Moving `Test` to Release can surface tests that relied on Debug: timing, inlining in allocation counts. These are real findings, recorded and fixed in Q1, not reverted.
- **Strict gates.** A device or Chromium check that now fails can block a stage on an environment fault (S86). The stage records it and reruns; it does not weaken the gate again.
- **Reference drift.** Parser and layout fixes change what pages render. Every new or changed expected image is looked at before it is committed.
- **Platforms that cannot be run.** Win32 and Android changes cannot be run here. Their Tech-Debt items (W1, W22) gain a line saying what changed and was never run.
- **Conflicts between stages.** Q3 and Q5 both touch `FormControl`'s callers in layout and paint. Q3 owns `FormControl`'s API; Q5 adapts to it.

## 7. Test intentions

- Each defect: a test that fails before its fix and passes after it, at the lowest level that shows it (parser, style, layout, interaction, renderer).
- The allocation fixes: an allocation-exact test over the path (a layout with an open select, a resize across `@media`) showing 0 B.
- Device loss: a lost device simulated at present, showing the screen disposed without a leak and the next renderer drawing the page.
- The gates: a run without Chromium, and a run with Vulkan unavailable, each failing their gate when required.

## 8. Open decisions

- ~~Whether password masking is built in Q3 or registered. Build it if it stays an S: bullets laid out per code point, caret mapped, copy and cut refused.~~ Decided in Q3 (§9): built; it stayed an S.
- ~~The key-event rule at the seam: delivering down and up for such keys, as Wayland and X11 do, is the likely choice.~~ Decided in Q7 (§9): every key the system gives the app, down and up, one with no name and no text as `UiKey.Other` with text 0; keys the system keeps (Android's Back and volume) are not delivered.
- ~~How `Test` is told that a device and Chromium are required (a property, an environment variable), and what a developer without them runs.~~ Decided in Q1 (§9): required by default; `BLAZOR_NATIVE_REQUIRE_VULKAN=0` and `BLAZOR_NATIVE_REQUIRE_CHROMIUM=0` let a machine without them pass.
- ~~Whether `Viewer` keeps an entry of its own on `UiHost`, or `UiHost.Run` takes the viewer's off-screen fallback.~~ Decided in Q7 (§9): the viewer keeps its entry, its off-screen fallback and its measurements, on `UiHost`'s device loop (`WithDevice`) and window loop (`Show`); an app's `Run` has nothing to draw off screen for.
- ~~Where shared test support and HtmlSpike's corpus live before R3 splits the runner.~~ Decided in Q2 (§9): both in `common/tests/BlazorNative.Tests/support/`, HtmlSpike linking `Corpus.cs` from there; R3 splits the support by layer.
- ~~Whether Mirror-Plan moves to `common/` or records why it stays.~~ Decided in Q8 (§9): it moves, as its stages span layers 1 and 3.

## 9. Results

### Q1 (2026-12-02)

Every finding of §1.5's build half held and is fixed; none was dropped or registered.

- **Release for every app.** `Release` copied `README.md` unconditionally, and only UiDemo has one (confirmed in the tree), so every other app failed with MSB3030. The copy now runs only when the file exists. `-p:App=RazorTasks` makes its zip (19 files, no README); UiDemo's lists the same 20 files as Tooling-Plan T4's.
- **Test in its configuration.** `Test` ran `dotnet test` without `-c`, so always in Debug, whatever the root's `Configuration` (Release by default). It passes `-c $(Configuration)` now: Release by default, `-c Debug` for Debug. Both pass. The suite takes 28 s in Release against 1 min 30 s in Debug. No test depended on Debug (§6's risk did not occur).
- **Debug the same in every layer.** 17 projects in layers 2–4 and the benchmarks set `Optimize` true and `DebugType` none in every configuration; the engine and the tests did not. So in Debug, layers 2–4 were optimised and had no symbols, while layer 1 was neither. All 17, the tests and `AndroidHost` also enabled `ImplicitUsings`, 10 set `UseAppHost` false, and `BlazorNative.Vulkan` repeated `AllowUnsafeBlocks`. None of these is set per project now. `Directory.Build.props` sets them by role: implicit usings for all but 1-engine, which keeps its usings explicit; no native launcher (`UseAppHost` false; Engineering-Notes, "The build"); `Optimize` and `DebugType` left to the SDK's configuration. So Release builds now keep portable symbols in `build/`. What ships is unchanged:
  - the ten packages list the same files and their nuspecs the same dependencies;
  - the `Release` target publishes without symbols, as before.

  VS Code's UiDemo tasks lost the overrides that undid the per-project settings. `AndroidHost` keeps `DebugType` none, the APK's own setting. `-t:Android` built an APK of the same size as T4's (3,883,806 B).
- **TestResults.** `dotnet test` writes its results folder beside the project unless told otherwise. One stray `TestResults/<guid>/` from an earlier run sat in `common/tests/BlazorNative.Tests`, unignored. `VSTestResultsDirectory` in `Directory.Build.props` puts it in `build/test-results/<project>/`, for IDE runs as well.
- **Missing tools fail** (§8's open decision, taken). Both checks are required by default, and an environment variable lets a machine without the tool pass. Environment variables reach the targets, a plain `dotnet test` and the IDE alike, with no property to pass through.
  - `ui-reference.cs check` without Chromium printed a line and exited 0. It now exits 1, unless `BLAZOR_NATIVE_REQUIRE_CHROMIUM=0`.
  - The render tests' "no Vulkan → return" guard was copied 15 times in 7 files. `PresentWaitTests`, `TransformInPlaceTests` and the UiDemo render dump each had a check of their own as well. All of them now go through one helper, `RenderDevice` (`common/tests/BlazorNative.Tests/support/RenderDevice.cs`), which holds the shared lavapipe device that `RenderTests.Device` held. `RenderDevice.Get(output)` fails the test when there is no device, unless `BLAZOR_NATIVE_REQUIRE_VULKAN=0`, in which case it returns null and the test passes with a note. `PresentWaitTests` fails only when lavapipe is missing; the machine's other GPU may be absent.
  - Both checks were seen to fail. With the Vulkan loader pointed at no driver (`VK_DRIVER_FILES=/nonexistent.json`), 127 of the 140 render, frame-cost, atlas and present-wait tests failed, each naming the variable; with the variable set, all 140 passed. With Chromium off `PATH`, the check exited 1, and with its variable, 0.
  - README's Building section states the rule.
- **The tautological assertion.** `TheFilterAndTheCacheChangeNothingOnTheReferencePages` asserted `CacheHits >= 0`, which is always true. Neither it nor `TheFilterAndTheCacheChangeNothing` compared the element counts before indexing. Both now assert the counts are equal.
  - *Found:* tightened to `SelectorsRejectedByFilter > 0 && CacheHits > 0`, the assertion failed on 24 of the 34 reference pages. On 24 pages the ancestor filter rejected nothing, and on 3 of those (`06-baselines`, `19-text`, `20-wrap`) the cache served nothing either. This is not a defect. The filter is asked only about rules in the element's own buckets, so a descendant selector is never offered to an element without its subject. The cache hits only on siblings with the same matched rules and the same parent. The synthetic page of `CascadeTests` exercised neither.
  - The page-by-page test now checks only that the styles are alike, and says why. The synthetic test checks that each feature counts exactly when it is on. For that, its page gained a rule that changes nothing (`.d div`) and two identical paragraphs (Engineering-Notes, "Tests").
- **tree-check.cs** has a fifth check, `check-projects`:
  - each project sits in a folder named for it, except a layer's root projects (`4-apps/BlazorNative.Samples.csproj`);
  - no two projects share a name, compared case-insensitively, since their output folders would be one.

  Both were seen to fail, on a misnamed project and a duplicate name planted in `4-apps/`. The file now has the executable bit of the other file programs, and its header cites Structure-Plan §1–§3 instead of §2.

  Structure-Plan §3 now marks each rule *(enforced)* or not. Two of its rules are kept by review only: tests in the highest layer they depend on, and vendored data beside its consumer. The project rule moved there from §2's note.
- **Shaders.** `Shaders.targets` defaulted to `vulkan1.2`, against the 1.1 floor. Its only user, `BlazorNative.Vulkan`, overrode it with 1.1, so the shaders' SPIR-V did not change. The default is now 1.1, and the override is gone.
- **TFM.** `Release.targets` (twice) and `Tests.targets` (once) take `$(TargetFramework)` from `Directory.Build.props`, which the root imports, instead of `net11.0`. `.vscode/launch.json` keeps its literal paths, since JSON has no properties.
- **References.** Several projects referenced projects that a referenced project already brings in. Settings, TaskList and HtmlView now reference `BlazorNative.App` alone. RazorTasks and RowsBench reference `BlazorNative.Components` alone. PointerBench references UiDemo alone, and HtmlSpike `BlazorNative.Text` alone. The solution and the spike build.
  - Left as they are: `BlazorNative.Tests`, which names the layers it tests and which R3 splits; and the libraries (App, Components, Platform), whose direct references are their packages' dependencies.
- **In passing (§1.6):** `README.md` and `Tests.targets` listed two of the tree check's checks; they list all five now.
- **Gate:**
  - `Test`: the five checks clean; 1,568 passed, 1 skipped, in Release. The baseline, in Debug, was the same 1,568 and 1.
  - `-c Debug`: the same.
  - `Pack`: as above.
  - `Release` for RazorTasks and UiDemo.
  - `UiReferenceCheck`: 56 of 56 pages match.
  - The solution builds in Release and in Debug; the spike builds; `-t:Android` builds.
- **For the later stages:** `Test` is Release by default. A render test takes its device from `RenderDevice.Get(output)`. A gate that cannot run its tool fails. `RenderTests.Vulkan11`, `RenderTests.Glyphs` and the other shared helpers stay where they were, for Q2.

### Q2 (2026-12-02)

Every finding of §1.5's tests half held and is fixed; one item was kept as it is, with its reason below. Test behaviour is unchanged: only the non-tests left the count, and a failure's message about differing styles reads differently.

- **Moves.** Only one file moved, `Corpus.cs`, so only it had a renames-only commit first (Q2a). Everything else moved members out of test classes into new files in `support/`, which a renames-only commit cannot show, so they are in the main commit, each a cut and paste plus the renamed calls.
- **Shared helpers into `support/`.** Counted by grep before the move: helpers or data of 13 test classes were called from other test files.
  - `HitTestTests.ById` (79 calls from other files) and `StyleTests.Elements` (39) became `Tree.ById` and `Tree.Elements`.
  - `HitTestTests.Page` (62) became `MarkupPage.Load`.
  - `StyleTests.Style`, `LayoutTests.Layout`, `IncrementalTests.View`, `LayoutTests.ReferenceName` and `LayoutTests.Differences` became `ReferencePages.Style`, `Layout`, `View`, `Name` and `LayoutDifferences`.
  - The theory lists `MarkupParserTests.Pages`, `PaintTests.Pages` and `DeviceScaleTests.Ratios`, and the two aliases of them in `CssValueTests` and `IncrementalTests`, became `ReferencePages.All`, `Painted` and `AtRatios`.
  - `FontFileTests.Fonts` became `TextPorts.Fonts`.
  - `RenderTests.Vulkan11`, `Glyphs` and `Frame` went into `RenderDevice` beside Q1's `Get`.
  - `RenderTests.Render` and `Compare` became `ChromiumFrames`. `DeviceScaleTests` constructed a `RenderTests` to call them, a use that the grep for `Class.Member` missed.
  - The nested `UiDemoTests.Demo` and `PlatformTests.FramelessPlatform` became top-level `Demo` and `FramelessPlatform`.
  - No test class is named from another test file any more, except one case, kept with its reason: `BoundingClientRectTests.Markup` and `Chromium` are that test's page and Chromium's figures for it, which `PageBoundaryTests` runs again at other ratios. They are data of one test, not support.
- **One comparison.** `AssertSameStyles` and its `Differences` were copied in `StyleAttributeTests` and `TypedSubstitutionTests`, the same but for the wording of the message. `InvalidationTests` had `Same` and a third `Differences`. `CustomPropertyTests.AssertFresh` held a fourth copy of the loop. All are now `StyleComparison.Same`, `Differences` and `AssertSame`. The message now reads "got, expected" everywhere, where it said "without the caches", "as text" or "incremental, full".
- **One `ById`.** `HitTestTests.ById` took the single element whose id atom matched (`Single`). `CustomPropertyTests.ById` took the first whose `id` attribute matched (`First`). `Tree.ById` is the `Single` one, so a duplicate id fails rather than picking one. `CustomPropertyTests` passes with it, as its pages repeat no id.
- **Paths.** These literals were spelled out at each use: `reference/expected` 14 times, `reference/pages` 13, `text/fonts` 9, `text/tests` 4, the snapshots folder 2 and `.tmp/ui-render` 5. They now come from members of `Repository` (`ReferencePages`, `ReferenceExpected`, `Fonts`, `TextReferences`, `Snapshots`) and from `RenderDump.Write`. `RenderDump.Requested` replaces the four checks of `BLAZOR_NATIVE_RENDER_DUMP`. `PageBoundaryTests.View` had a `path` parameter that no caller passed; it is gone.
- **Non-tests** (decided):
  - `support/LayoutDebug.cs` is deleted. It was a permanently skipped `[Fact]` that printed a box tree to the console, where xunit does not capture it. `BoxTreeDump` and `DisplayListDump` do the job in tests that run.
  - `EachTabDrawsToAPngOnRequest` is kept as an explicit opt-in: `[RenderDumpTheory]`, whose discoverer finds no cases unless `BLAZOR_NATIVE_RENDER_DUMP=1`. So it no longer passes four times having done nothing, and the frame comparisons that Engineering-Notes describes still have it. It was seen to run, passing and writing its 92 pictures, with the variable set, and to be absent without it ("No test matches").
- **Corpus.** `Corpus.cs` moved from `common/tests/perf/HtmlSpike/` to `common/tests/BlazorNative.Tests/support/` (namespace `BlazorNative.Tests`), and HtmlSpike links it. The test suite no longer compiles a file out of the spike, and Perf still has the spike write the page from the same source. The page it writes is byte for byte the one before.
  - The spike's comments cited `UI-Plan.md`, which is os.net's and not in this repository. The project and `Program.cs` now cite the spike's README, which names os.net's plan. `Corpus.cs` and `Mini.cs` cite Design.md §3.5, strict markup.
  - "Throwaway" is gone: the spike is kept for its page and its figures.
- **The repository root in file programs.** Seven programs found the root, not six, and in three ways:
  - five looked for `global.json`, in two variants;
  - `perf.cs` looked for `BlazorNative.slnx`;
  - `tree-check.cs` asked git.

  `#:include` works in SDK 11.0.100, so all seven now take `Repository.Root` from one file, `1-engine/common/tools/programs/Repository.cs`, which looks for `global.json` as the test suite's `Repository` does. The file sits in 1-engine, the lowest layer of its users, so that no layer reaches up into the root `common/`. All seven build, and `tree-check.cs` runs clean through it.
- **Structure-Plan R3** lists what is now in `support/` and the layer each part needs: most of it the engine, the frame helpers the renderer, `FramelessPlatform` the platform seam, `Demo` UiDemo. R3 splits it accordingly.
- **In passing:** 13 `using`s left unneeded in the touched files are gone (IDE0005, run once with the analyzer on).
- **Gate:**
  - `Test`: the five checks clean; 1,564 passed, 0 skipped, in Release. The baseline was 1,568 passed and 1 skipped. The 4 cases of the dump theory and the skipped `LayoutDebug` are what left.
  - With `BLAZOR_NATIVE_RENDER_DUMP=1`, the dump theory's 4 cases and the opaque-frame test pass.
  - Perf's builds: the solution builds in Release; HtmlSpike builds in Release and writes the spike page, identical to the one before.
- **For the later stages:** the helper names are in Engineering-Notes ("Tests", Test support). A new helper that a second test file needs goes into `support/`.

### Q3 (2026-12-02)

Every finding of the stage held, each shown by a test that failed before its fix (15 new tests, all seen failing first); none was dropped, and nothing was registered but two gaps added to E2.

- **One definition each** (§1.4). `Element.IsDisabled` (a `button`, `input`, `select` or `textarea` with `disabled`), `Element.CanBeDisabled` (those four, for `:enabled`), `Element.IsLink` and `Element.IsLabelable` (a button, select, text area, or an input that is not hidden) replace `Interaction.IsDisabled`, `Interaction.IsLink`, `FormControl.Disabled` (removed) and `Selector`'s two inline tests. Focus, clicks, `:disabled`, `:enabled`, `:any-link`, labels and the host's on-screen keyboard (`UiPage.FocusedText`) all read them.
  - *A1, disabled button:* a click on `<button disabled>`, on its content or through its label ran the button's click listener (2 clicks where 0 were due). `Click` now refuses a target inside a disabled element, the target included.
  - *Labelable:* `<label for>` naming an `input type=hidden` passed it the click, while a nested hidden input was skipped. Both paths read `IsLabelable` now.
- **A3, select highlight.** An open list kept its highlight as an index into the options: removing an option before it moved the highlight (Enter chose Date where Cherry was highlighted), and removing it and those after it made Enter throw. `FormControl.Highlight` is an option element now, read as null once it is no longer one of the select's; `ChooseOption` and the select's keys take elements, and keys step with `NextOption` and `PreviousOption`.
- **A2, password** (§8's decision: built). `FormControl.Masked` for `type=password`. Its box lays out `ShownText`, a U+2022 bullet per code point, made once per value; the painter's caret, selection and caret reveal and the pointer's caret placement convert between shown and value positions (`ToShown`, `FromShown`), so a surrogate pair is one bullet and one caret step. Ctrl+C and Ctrl+X do nothing; word moves, word deletion and a double click take the whole value, so word boundaries are not given away. A change of `type` between text types keeps the value (next item), so a "show password" toggle works. No reference page: a bullet is what Chromium's `-webkit-text-security: disc` draws, but the field's glyph metrics against Chromium were not compared.
- **Allocation** (§1.3, Design.md §3.2). `FormControl.Options()` returns a struct (`OptionList`) walked without a list; `SelectedOption`, `SelectedIndex` and `Value` walk it. `LabelOf` allocates only when an option's text changed: a lone text child already collapsed is its own label, and any other label is kept by its select and checked against the text by walking it, not rebuilt. The open list's paint reused one glyph array per row instead of `ToArray` per row and paint. `SelectTests.AnOpenListIsLaidOutPaintedAndHoveredWithoutAllocating` lays out, paints the open list and moves the highlight six times, with labels that need collapsing and one in an optgroup: 0 B. Before, every layout, list paint and pointer move over it made a list, and every label a split and a join.
- **Atoms.** `KnownAtoms` holds `value`, `checked`, `selected`, `disabled`, `placeholder`, `tabindex`, `for`, `start`, `rows`, `cols` and `size`, used by `FormControl`, `Interaction`, `StyleInvalidation`, `BlockLayout`, `BoxTreeBuilder`, `SelectorParser`, `ImageStore` (`src`, already known) and `UiPage` (`name`, `content`, `style`). Nothing in the engine interns an attribute name per call any more. `lang` and `charset` were unused (grep) and are gone. `start` is also a CSS keyword, so the generator now aliases `CssKeywords.Start` to `KnownAtoms.Start`, as it does `content`.
- **Interaction defects** (§1.2):
  - *A checkbox made after the first style pass:* an `<input type=checkbox checked>` inserted later had its control, and so its `:checked`, made by the box tree builder after style had matched it, with nothing told. The style engine now makes an input's control when it first styles it, which also replaces `FormControl.Initialize`'s walk before the first pass; a control made again later (a type change) tells the style engine.
  - *Type change:* the value typed into a field was lost when its `type` changed; checkedness stayed on an input changed from a checkbox to a text field. `FormControl.Retype` keeps the value between text types and the checkedness between checkbox and radio, and clears `:checked` otherwise.
  - *ForgetRemoved:* `KeyUp`, `PointerCancel` and `Tick` call it now. Seen: a cancel after the pressed element's removal left `:active` on its former parent, and `Tick` kept blinking a removed field's caret.
  - *Space:* it activated on keyup after a prevented keydown, after a keydown elsewhere, and on a removed button. It now activates only the element it went down on, unprevented, if that still has the focus.
  - *Tab from outside the order:* from a `tabindex=-1` element it restarted at the first element. It now continues with the nearest element in the order after (or before) it in tree order, whatever its tabindex, as HTML's DOM selection mechanism says (§6.6.3).
  - *Window leave:* sends `pointerout` to the hovered element before the `pointerleave`s.
  - *Dispatched:* reported `pointerleave` always but `pointerenter` only when some listener existed; it reports both now.
  - *RemoveClass:* splits on all ASCII white space (`Element.Spaces`), as the class list is parsed.
- **Consolidation:** `Interaction.FindById` and `UiPage.FindById` → `Document.GetElementById`, which finds the atom without interning it (a fragment link to no element no longer adds an atom for good); `LayoutUnits.Snap` and `PixelRect.Snap` are the one pixel snapping, used by the painter and by `Interaction.PositionAt`, the shift taken from `PerPixel`; `ScrollIntoView` uses `ClientWidth`; `MarkupParser` locates through `LineMap`; the redundant conditions in `KeyDown`, `SetFocus` and `Element.Control` are gone; the doc comments of `Interaction` (listeners "U4's"), `Selector` (`:disabled` without select) and `FormControl` (dirty value, which the code does not keep: attribute changes after a control is made are not read, now said and registered in E2) are fixed. `MarkupParser`'s and `Diagnostics`' citations of os.net's UI-Plan point at Design.md §3.5.
- **Registered:** E2 gains `:disabled` not reaching options, optgroups and fieldsets, and `value`/`checked` attribute changes not read after a control is made.
- **For the later stages (Q5):** `FormControl` API: `Options()` (a struct enumerable, `foreach` without allocation), `NextOption`, `PreviousOption`, `HasOption`, `SelectedOption`, `SelectedIndex`, `Highlight` (an `Element`), static `LabelOf`, `ValueOf`, `OptionDisabled`; `Masked`, `ShownText`, `ToShown`, `FromShown`. Element-level: `IsDisabled`, `CanBeDisabled`, `IsLink`, `IsLabelable`. Snapping: `LayoutUnits.Snap(units)`, `PixelRect.Snap(x, y, width, height)`. `BoxTreeBuilder.cs:129`'s always-true `!= Img` is left for Q5's dead-code item.
- **Gate:**
  - `Test`: the five checks clean; 1,579 passed, 0 skipped, in Release (Q2's 1,564 and the 15 new tests).
  - `UiReferenceCheck`: 56 of 56 pages match (atoms renumbered, snapping moved, the list's paint changed).
  - UiDemo in a Wayland window (RADV, ratio 2) for 20 s: it opened, drew its first frame 260 ms after start and ran idle with no error. No input can be sent from this sandbox, so its Form tab's select, fields and buttons were not tried by hand; they are exercised by `UiDemoTests` through the same `Interaction` calls.

### Q4 (2026-12-02)

Every finding of the stage held, each shown first by a test that failed before its fix, or for the parser's value forms by Chromium 158's computed values; none was dropped. What Chromium does was read from `getComputedStyle` on probe pages before each fix (Engineering-Notes, "Motion and keyframes"), and a new reference page, `35-value-forms.html`, holds the visible ones.

- **Animations** (§1.1):
  - *A4, zero-duration infinite:* `animation: k infinite` held its first keyframe and asked for frames for ever (0 × ∞ = NaN). The active duration is 0 when either factor is, so it ends at once; filling forwards it holds its last keyframe, reversed or `alternate-reverse` its first, as Chromium shows.
  - *A5, negative delays:* dropped as invalid. `transition-delay` and `animation-delay` have a grammar of their own (`delay-list` in `properties.txt`), which takes negative times; in the shorthands the second time, the delay, may be negative, the first may not, and a bad time in a shorthand now reports its own reason. A transition or an animation starts part way through.
  - *A6, keyframe values:* `font-size: 150%` in a keyframe gave 150 px and `opacity: var(--o)` 0. `StyleEngine.ComputeValue` substitutes var() from the element's custom properties and computes a font size against the parent's.
- **Interpolation by property type.** `z-index` and `order` (the integer grammars) round halfway up; `text-decoration-line`, a set of lines, flips halfway in an animation and does not transition, where it had passed through overline on its way from underline to line-through.
- **Gradients.** A stop in `calc()` of em, rem, vw or vh reached the painter unresolved (NaN). Gradients now go through the path transforms, origins and shadows take (`ValueComputer.Absolute`): stops resolved to px, and the declared object itself when nothing needs resolving, or one zoomed object per declared one at a ratio, where every restyle made a new gradient.
- **Syntax.**
  - *An at-rule with a block inside a style rule* ran on to the next `;`, swallowing the declaration after its block. It ends with its block now (CSS Syntax 3 §5.4.2), as does a nested rule that starts with anything but an identifier (`&:hover { … }`), with a diagnostic of its own. A nested rule that starts with a type selector still runs to the next `;`, as before; CSS nesting is registered in E3.
  - *`@keyframes`* was parsed a second time from a substring, its syntax warnings thrown away and its value warnings placed by the substring's lines. `CssSyntax` consumes its block as rules, as it does `@media`'s, and the sheet reads the keyframes from them: warnings at their places, a keyframe with an invalid selector dropped with a warning (it was silent), an `!important` declaration ignored with a warning (it was kept), an at-rule inside reported.
  - *`@keyframes` in `@media`* was used whatever the viewport. A `Keyframes` keeps its `@media` and counts only while it matches. When the rules are made anew for a new size, every element naming an animation goes to the animator, its style changed or not, which takes the keyframes the size now gives (`MediaTests.KeyframesInAMediaRuleCountWhileItMatches`).
- **Value forms** (each also in `35-value-forms.html`): `center left` and the other keyword pairs in either order in `transform-origin` and `object-position`, and `top 10px` refused as Chromium does; a basis before the factors in `flex` (`flex: 100px 1`), `flex: 1 100px 2` still refused; math functions in a shadow's lengths, a negative blur from one clamped where it is painted; strings as animation names, in the shorthand too; `steps(1, jump-none)` refused.
- **Allocation** (§1.3): `CssMedia.Matches` made a closure per query per call, which every resize step pays per `@media`. It loops now; `MediaTests.MatchingAllocatesNothing` counts 0 B over 1,000 calls.
- **One of each** (§1.4):
  - the length units and the angles' degrees are spelled once, in `CssUnits` (`css/CssValue.cs`), for the parser, `CssMedia`, `CssSyntax.HasViewportUnits` and `VarTemplate`; `HasViewportUnits` counted `vmin` and `vmax`, which are outside the subset and dropped wherever they stand (`IncrementalTests`' keyframe case now uses `vh`);
  - the two `Angle` parsers are one, the one returning a `CssValue` built on the other;
  - the matched-properties cache's key takes the parent's groups that inherit from `InheritingGroups`, not a list of three written out, and `ComputedStyle.IsFlexContainer` replaces the four copies of the test in the style engine and `ValueComputer`.
- **Dead code:** `RuleSet.Entries` (no reader) and `Easing`'s `beforeFlag` (no caller passed it; its doc said the special case was left out) are gone.
- **Docs in the code:** `properties.txt`, `CssValue.cs`, `SelectorParser.cs` and the stylesheet's diagnostic for an unknown property cite Design.md §3.4 instead of os.net's UI-Plan.md §4.5 (`SelectorTests`' summary too); `UserAgentStyleSheet` no longer says lists have no markers; `ValueComputer`'s remark on currentcolor sits on `Compute`, not above `Evaluate`'s summary; `Animations` says how values interpolate.
- **In passing:** `MarkupPage.Load` threw a `NullReferenceException` on markup the strict parser refuses (unquoted attributes); it fails with the parser's diagnostics. The style oracle's formatter writes a computed `calc()` sum as Chromium does, which the new page's gradient needed.
- **Registered:** E3 gains CSS nesting; E12 (new) holds what transitions and animations still lack: a keyframe's own timing function, play state, composition, events, the reversing shortening.
- **Gate:**
  - `Test`: the five checks clean; 1,623 passed, 0 skipped, in Release (Q3's 1,579, 25 new tests, and the new page's 19 cases in the reference theories).
  - `UiReference` for `35-value-forms` alone, its picture looked at; `UiReferenceCheck`: 57 of 57 pages match.
- **For the later stages:** Q5: `ComputedStyle.IsFlexContainer` is there for layout's and paint's copies of the test (`BoxTreeBuilder.IsFlexContainer`, `BlockLayout`, `Painter.IsFlexItem`); `Painter.Shadows` clamps a negative blur. Q8: E12 sits after E10, in the order Q8 sorts.

### Q5 (2026-12-02)

Every finding of the stage held; none was dropped. Each layout defect was seen on a new reference page against Chromium 158, `36-layout-fixes.html`, where the engine differed in 52 boxes before the fixes and in none after; the paint defects, the allocation, the diagnostic, the scroll range and the PNG decoder each have a test that failed first (8 new tests). One gap found on the way was registered: an absolutely positioned box that was block-level before blockification (S91). Another, percentages through anonymous blocks (S92), was found beside a fix.

- **Layout** (§1.2), each in `36-layout-fixes.html` unless said:
  - *Flex stretch:* a stretched item took the line's cross size whatever its `max-height` or `min-height` (60 px for a `max-height: 30px`). It is clamped now (Flexbox §9.4 step 11), as is a column item's width by `min-width` and `max-width` whatever sizes it: stretched, fitted, set, or measured for its height.
  - *Automatic minimum:* not capped by the max main size, so `max-width: 50px` on an unbreakable word gave its 170 px. It is capped now (§4.5).
  - *Absolute among inline content:* such a box (blockified) split the text around it into anonymous blocks, or took room on the line from inside an inline box, and its insets were ignored there. It is out of flow now. The box tree keeps it with the inline content around it, and inline layout queues it for positioned layout at its static position: after the content before it, at its line's top, as Chromium does for an inline (`a::after { position: absolute }` among them). A run of white space and such boxes alone still makes no anonymous block, so margins collapse past it as before. Chromium puts one whose display was block-level before blockification on the next line, which the engine cannot tell (S91).
  - *Min-content across atomic inlines:* the breaks around U+FFFC were never taken in `Intrinsic`, so three inline-blocks in a shrink-to-fit box measured as their sum. They are now, and stack.
  - *Percentage padding and margins on inline boxes* resolved against 0. They take the container's content width now, 0 only when measuring.
  - *Inline-block percentage heights* never resolved: inline layout passed -1. They resolve against the block's definite height now, and that height enters the content layout's memo key only where an atomic inline has a percentage height (`AtomsSeeHeight`), so the memo's hits stay as they were. Through an anonymous block they still do not (S92).
  - *Negative border-box content height:* `height: 10px; padding: 10px` made a definite height of -10, taken as indefinite, so a child's `100%` acted as auto. It is clamped to 0, for a flex-forced height too. getComputedStyle gives the used 20 px there, against the style oracle's set height, so the page holds the box in a flex row (Engineering-Notes).
  - *`overflow: clip`* established a formatting context, so margins did not collapse through it. `BlockLayout.ScrollContainer` (overflow neither visible nor clip) decides it now, and with it a flex item's automatic minimum and the automatic minimum of a box with an aspect-ratio, which both treated clip as a scroll container (seen on the page: 0 against 71.6 px, 25 against 45 px).
  - *Scroll range:* an anonymous block carries its parent's style, so in a scroller it was taken for a clipping box and its text did not count. `ScrollTests`: a nowrap line beside a block scrolled 0 px, against 117 alone.
  - *Ellipsis and text-indent:* the ellipsis was placed as if the line started at the content box's edge, 30 px into the kept text (`PaintTests`).
  - *Canvas gradient:* the root's gradient was never painted. It covers the canvas now, its line from the root's box (`37-canvas-gradient.html`, `PaintTests`). Chromium repeats it past the root's box; the engine has no `background-repeat` (E10).
  - *Fixed `::before`/`::after`:* painted at its element's box, which the painter looked up for any fixed box. A pseudo-element's own page position is taken now (`PositionedLayout.PageOrigin`; `PaintTests`, and the page's corner box).
  - *PNG:* a short IHDR threw `ArgumentOutOfRangeException`, which `ImageStore`'s filter does not catch, and a 16-bit RGBA row of 40,000,000 pixels overflowed its stride (`OverflowException`). The header's length is checked, strides are longs, and the data's length is checked for all passes before the image is allocated: both are `InvalidDataException` (`PngDecoderTests`).
- **The diagnostic** for a block inside an inline element was added on every layout (8 for 2 elements over 4 layouts). `NodeFlags.BlockInInlineReported` makes it once per element; "in U1" left its text.
- **Spaced glyphs** (§1.3): each item with letter- or word-spacing made a glyph array on every pass (6,320 B a layout of a short page). They are slices of one array the root `InlineLayout` keeps, emptied when a layout starts (`RentSpaced`), since fragments are valid until the next layout; `LayoutTests.SpacedTextIsLaidOutAgainWithoutAllocating` counts 0 B.
- **Dead code and duplicates** (§1.4):
  - `BoxTreeBuilder`: the always-true `!= Img` check, and `MarkerText`'s bullet arms, which no caller reaches (bullets are shapes); the display→`BoxKind` switch written twice is `KindOf`.
  - `ComputedStyle.IsFlexContainer` replaces the copies in `BoxTreeBuilder`, `BlockLayout` (four) and `Painter.IsFlexItem`. `PositionedLayout.IsOutOfFlow` is static, the one test the builder and inline layout share.
  - `Painter`: `Shadows.Inner` and `PushOverflowClip.Shrink` are `InnerRadii`; the `CssValue` `ColorOf` calls the `CompactValue` one; `Own` and `TransformOf` are one body; the radii's and `object-position`'s percentage arithmetic is `Pixels`.
- **Doc comments:** the duplicate summary on `BlockLayout.Resolve` is gone; `ReplacedWidth`'s summary, which sat on `ControlWidth`, and `AlignedExtents`', which sat on `LineRelative`, are on their methods; `Painter`'s two `<remarks>` are one.
- **Namespaces and folders:** `ScrollState.cs` moved to `view/` (Q5a, renames only), the folder of its namespace (`BlazorNative`), where `DocumentView` makes it and `Interaction` moves it. `ImageStore.cs` and `PngDecoder.cs` stay in `paint/` in `BlazorNative.Images`, as decided here: the namespace is public API that the renderer, the host and the tests use, `BlazorNative/` already has the six folders Structure-Plan §3 allows, and markup and style hold more than one namespace too.
- **In passing:** `PaintTests`' doc comment on the panel's paint order sat above another test's; `LayoutTests` now also checks `35-value-forms`, which Q4 left out of its list (it matched).
- **Gate:**
  - `Test`: the five checks clean; 1,672 passed, 0 skipped, in Release (Q4's 1,623, 8 new tests, and 41 page cases: the two new pages in the reference theories and `35-value-forms` in the geometry one). With `BLAZOR_NATIVE_POISON_BOXES=1` the same.
  - `UiReference` for the two new pages alone, both pictures looked at; their frames differ from Chromium's in 0.64% and 0.21% of pixels by more than 8, text antialiasing. `UiReferenceCheck`: 59 of 59 pages match. The other pages' display-list snapshots did not change.
  - `Perf`, A/B in one session against e8179c8 (two runs before, three after, os.net's tiers running alongside): a layout change on the spike page's body 2.00–2.40 ms of layout before, 2.01–2.52 after; on its leaf 2.17–2.70, 2.10–2.14; one row of 10,000 changed 6.24–6.36, 6.00–7.52 (its text 6.05–6.88, 5.83–6.55); their paint 0.39–0.45 and 1.28–1.29 ms, 0.38–0.44 and 1.26–1.40; rowsbench's update 1.14–1.16 ms, 1.16–1.18. Within the ±15% noise. Every change still allocates 0 B, and the counters (layouts, measurements, boxes) are the same. The spike page's first layout allocates 6,256 B more in pagebench (2,418,816 B of flow), once, and 64 B more in a test laying the same page out; not traced further.
- **For the later stages:** `InlineLayout.Layout` takes the definite height; `BlockLayout.ScrollContainer` is the scroll-container test; `PositionedLayout.IsOutOfFlow` and `PageOrigin` are static; `ScrollState` is in `view/`. Q8: S91 and S92 follow S87 in the register.

### Q6 (2026-12-02)

Every finding of the stage held, each defect shown by a test that failed before its fix (23 new tests, 13 of them seen failing or hanging first, and a new reference page, `38-gradient-alpha.html`); the GPOS placements were decided rather than fixed and registered (S93), and the instance leak in `Gpu` was confirmed by reading only. The reviewer's smaller items (§1.4, the review's F, G and I) were confirmed by grep and done.

- **Device loss in the presenter** (A7, §1.1). `ScreenPresenter.DestroySwapchain` checked `vkDeviceWaitIdle`, so on a lost device `Dispose` threw `VulkanFailure` (internal, past the host's `catch (VulkanException)`) before it destroyed the swapchain's views, the fences, the command pool and the surface. Shown on lavapipe through `VK_EXT_headless_surface` with `vkDeviceWaitIdle` and `vkWaitForFences` pointed at functions returning `VK_ERROR_DEVICE_LOST` (Engineering-Notes, "Tests"): the present fails with `DEVICE_LOST`, then `Dispose` threw from `DestroySwapchain`. A dispose path now waits unchecked and destroys everything; a counting wrapper shows the swapchain and the surface destroyed. The double `Framebuffers.Drop` in `Dispose` is one. `UiScreen.Dispose` maps a `VulkanFailure` to `VulkanException`, as its other members do. `UiRenderer.Dispose` already waited unchecked; its two walks of the slots are one.
- **The instance on a failed device** (§1.2). `Gpu` left its `VkInstance` behind when `Pick` or `vkCreateDevice` threw (an unknown extension, no graphics queue): the device is now opened in its own method, and the instance destroyed when that throws. By reading; a leaked instance cannot be observed from a test.
- **Oversized glyph masks** (A9). A mask wider or taller than an atlas page threw `ArgumentOutOfRangeException` out of `UiRenderer.BuildInstances`. It is rasterised once, kept as a sentinel entry, left out and counted in `LeftOut` each time it is asked for, so the host's report sees it (`AMaskLargerThanAPageIsLeftOutAndCounted`, `GlyphsLargerThanAPageAreLeftOut`: 150 px text in 64 px pages). The check takes the shelf's rounded height. `Reset` set `_nextShelfY` twice and cleared pages it then dropped; `Add` ignored a failed `TryPlace` after `Reset` (no page at all, `MaxPages` 0), which now counts the glyph as left out. S79 says so.
- **Premultiplied gradients** (§1.2). quad.frag mixed straight colours, so `linear-gradient(red, transparent)` passed through a darker red. It mixes premultiplied and divides back (CSS Images 3 §3.5.1). On `38-gradient-alpha.html` (stops toward `transparent` and translucent stops, over white and over a dark box) the frame differed from Chromium's in 27.8% of pixels by more than 32 (worst 65) before, and is within the budgets after. Opaque stops draw as before (the other pages' frames unchanged within the check).
- **Kerning** (§1.2). `PairAdjustment` set `secondUsed` from the subtable's second value format before looking for the pair, so a covered first glyph with no pair skipped the next pair: on a GPOS table built in the test (`FontRobustnessTests`), glyphs 1, 1, 2 lost the 1–2 kerning. It is set only on a match. Latent with the vendored fonts, whose second value formats are 0. GPOS and `kern` are kept as `ReadOnlyMemory` slices of the file, as `Font` keeps its tables, not copied with `ToArray`.
- **GPOS placements** (decided). They are shaped (`ShapedGlyph.OffsetX`/`OffsetY`, compared with HarfBuzz) and dropped at `TextPort.Shape`. Carrying them needs a wider `TextGlyph` for every shaped glyph, for nothing the vendored fonts use: no 'kern' lookup of theirs has a placement in its value formats, which `Kerning.Places` records and a test asserts per font. An app's own font may have them: S93.
- **Short font tables** (§1.2). `Font.Load` checked only that tables exist, so a short `head`, `hhea`, `maxp`, `hmtx`, `loca`, `name` or GPOS threw out of `FontSet.Load`, whose doc promises a report and a skip: with the new checks taken out, 7 of the test's 9 cut tables threw (the other two, short character maps, are refused by the new `ChooseCmap`, which stayed in; the old one read a 2-byte table's count past its end). `Load` checks the fixed tables' lengths and the long metrics and offsets against them, chooses only a character map whose groups or segments fit its table, and reports anything else a table's offsets point past. At lookup time a format-4 glyph index past the table is .notdef, and a glyph whose `loca` range leaves `glyf` has no outline.
- **Images replaced** (§1.2). `SetImages` destroyed the textures but left the batches naming them, so a frame before the next list threw `KeyNotFoundException` (`NewImagesRebuildTheBatches`). It marks both lists for rebuilding.
- **The in-flight fence** (§1.2). `Present` reset the slot's fence before recording, so a failed recording left it unsignalled and the slot's next frame waited for ever: with `vkBeginCommandBuffer` failing once, the frames after hung. It is reset just before the submit (`AFrameFailedWhileRecordingDoesNotStopTheNext`).
- **Swapchain usage** (§1.2). The swapchain asked for `TRANSFER_SRC` and `TRANSFER_DST` unchecked; nothing copies into a swapchain image. It asks for `TRANSFER_SRC` only where `supportedUsageFlags` has it (`ScreenPresenter.CanReadBack`); elsewhere a present reads nothing back and `UiScreen.FrameRead` is false. Lavapipe's headless swapchain reads back (`TheHeadlessSwapchainCanBeReadBack`).
- **Dead code** (§1.4, review F). Grepped here, in the tests and in os.net, which uses only the App, Components and Platform packages' public API and `UiSurface.Screen`; the glue is internal. Gone: `Kernel`, both `CreateKernel`, `CommandRecorder.Dispatch` and `Copy`, `Gpu`'s `graphics: false` path (a device is always made for a graphics queue now, as `VulkanSupport` requires), `IScene` and `RendererScene` (the glue takes the `UiRenderer`; `IScene`'s `Advance`, `Check` and `Checked` were the samples'), `ImageWrite.Transfer`, `ScreenPresenter.ImageCount`, both display `TryCreate` overloads (the presenter's and `UiScreen`'s public one, which no caller here or in os.net used), the shaders generator's `.comp` branch, and `FontSet.Shape` with its cache (`TextPort` shapes through its own; `ShapedRunsAreCached` went with it).
- **Consolidation** (review G). `Text.PixelRect` and `AtlasEntry` are gone: the atlas keeps `Paint.PixelRect` and returns `GlyphSprite`. One `SubpixelSteps`, `PlacedGlyph`'s, with `SubpixelShift` for the renderer's `>> 2`. `GlyphAtlas.Get` takes the subpixel step as an int, so `GlyphCache` no longer turns it into a fraction for the atlas to turn back. `BreakOpportunity` moved to `BlazorNative.Layout` beside `ITextPort`, whose `FindBreaks` takes a list of them, so the text port stores the breaker's output without copying it into tuples. Image instances carry their transform and rounded clip as integers (`uvec4 paint`, opacity as float bits), as glyphs do; the instance layouts match ui.glsl.
- **Comments** (review I). The atlas's padding "for linear sampling" was wrong (the shaders read masks texel by texel and bound the bilinear taps), so the padding is gone with it, masks packed side by side. The glue's "B8G8R8A8" frames and "samples" are the renderer's format and frames now, and the generator no longer cites os.net's GPU-Plan.
- **Gate:**
  - `Test`: the five checks clean; 1,714 passed, 0 skipped, in Release (Q5's 1,672, 23 new tests, `ShapedRunsAreCached` removed with `FontSet.Shape`, and the new page's 20 cases in the reference theories and its geometry case). Both Vulkan paths: the 1.1 theory covers the new page.
  - `UiReference` for `38-gradient-alpha` alone, its picture looked at (red toward transparent fades to pink, as premultiplied mixing gives); `UiReferenceCheck`: 60 of 60 pages match. No other display-list snapshot changed.
  - UiDemo in a Wayland window (RADV, ratio 2, 2560×1520) for 25 s: it opened, drew its first frame 282 ms after start, presented 17 frames and idled with no error, and stopped on SIGINT. No input can be sent from this sandbox.
  - `Pack`: the ten packages. In os.net (unchanged, at 6b21510): `Unit` stopped at its AMD pipeline check, "amd-shaders: stale: the bundle's ui/quad is not a pipeline of pipelines.txt as it is now" for every `ui/` pipeline, as the shaders changed (Engineering-Notes, "What a consumer follows"); regenerating needs os.net's `AmdPipelines` and a commit there, which is os.net's to make. Its four unit projects run directly against the new packages: 100, 9, 397 and 69 passed. `VenusTest` under the tiers' lock: passed, 174 kernel suites, 27 harness frames within their budgets, the four htmlview pages among them.
- **For Q7** (the host half of A7, A8): the presenter and renderer now dispose cleanly on a lost device, so `UiHost.Run`'s retry reaches its second attempt; there the new renderer gets no display list (`_view.Update` returns `None`), in `UiHost.Run` and `Viewer`. A test of it can use the means here: a lavapipe device on `VK_EXT_headless_surface` and Vortice's entry points replaced by reflection (`DeviceLossTests`). `UiScreen` cannot yet be made on a headless surface (`UiSurfaceKind` has no such kind, and `UiDevice`'s constructor is internal), so a host-level test needs an internal headless `UiSurface`, or the host's loop driven with a `ScreenPresenter` directly.

### Q7 (2026-12-03)

Every finding of the stage held; none was dropped. The four defects users meet each have a test that failed before its fix (A8, A10, A11 by reverting the fix and running it; A12's arithmetic by reading, as no compositor can be scripted here), and so do the key rule on Windows, the event arguments and the history keys. One gap found on the way was registered (W25). A change landed on `master` while the stage ran (1a19bd1, the shaders' interface for Android 10), so the stage builds on it and its baseline is that commit's.

- **A8, a new renderer after a lost device.** `UiHost.Run` and the viewer made a new device and renderer and showed the page again, but the page had not changed, so `UiPage.Render` found nothing to do and gave the new renderer no display list: the window stayed blank until input. `UiPage.Render` now gives the list to a renderer it did not last render to, whatever changed. Shown through the host's own retry, `UiHost.WithDevice` with no platform on lavapipe: the first run draws the page and throws a lost device, the second's frame was white (0xFFFFFF) where the page is #336699 (`AfterALostDeviceTheNextRendererDrawsThePage`). Q6's hint, a headless `UiScreen`, was not needed: the retry is the same loop for a window and off screen. A host loop on a headless swapchain still needs a `UiSurface` kind of its own.
- **A10, callbacks and continuations.** A frame callback that threw ended `UiWindow.BeforeFrame` and the frame; posted work that threw (an `async void` handler's continuation) ended `UiDispatcher.Drain`, the frame and the app (the test's continuation came out of `Pump`). Both are caught and reported through Blazor's `Renderer.UnhandledSynchronizationException` (`Dispatcher.OnUnhandledException`), which `DomRenderer` routes to `HandleException`; the callbacks and work after them run in the same pass. Found on the way: `InvokeAsync(Func<Task>)` from another thread, with a function that throws before it returns a task, threw into the queue and left its task pending for ever; its task faults now (`ThrowingFrameCallbacksAndContinuationsAreReportedAndTheRestRuns`).
- **A11, element calls in a render batch.** `FocusAsync` or `Focus` from `OnAfterRender` dispatched the focus event inside Razor's batch. `Renderer.DispatchEventAsync` clears the batch flag when its handler returns and renders what it queued, so a second batch ran inside the first, and the first then took the second's end for its own: the components were told of their renders out of order and twice ("focuser first", "focuser again", "child first", "focuser again", "child again", …, against "focuser first", "child first", "focuser again", "child again"). `DomRenderer` counts its batches (`ProcessPendingRender`, which every batch goes through, the root's first render too) and runs the calls that raise events, `Focus`, `Blur` and `UiJSRuntime`'s focus, once the outermost ends (`AfterBatch`). Inside a batch `Focus` returns true, as the focus moves after it; `FocusAsync`'s task completes when it has (`AFieldFocusedAfterRenderTakesTheFocusOnceTheBatchEnds`, both calls). The calls that raise no events (measuring, scrolling, selection) still run at once.
- **A12, Wayland's repeat.** A `repeat_info` with rate 0 while a key repeated divided by zero at the next repeat, inside the wait (the rate was checked only when the key went down), and a rate above 1000 gave a 0 ms interval. The repeat is `KeyRepeat` now: a rate of 0 or less stops it and refuses new ones, the interval is at least 1 ms (`WaylandRepeatStopsAtRateZeroAndNeverSpins`).
- **The key rule at the seam** (§8, decided). `IUiInputSink.Key` says it: every key the system gives the app is delivered down and up, one with no name that types nothing (Shift, F1) as `UiKey.Other` with text 0; keys the system keeps are not. Wayland, X11 and os.net's platform (read in its checkout) already did.
  - *Win32* parked a key with no name until its `WM_CHAR`, which Shift, F1, a dead key and Alt+letter never get, so only their ups reached the page; a control character's key (Ctrl+[) lost its down the same way. `Win32KeyInput` takes the key and character messages: at `WM_KEYDOWN` it looks for a queued `WM_CHAR` (`WM_SYSCHAR` after Alt) with `PeekMessageW`, delivers the key at once when none follows, and Alt+letter with its `WM_SYSCHAR`'s text, as Wayland gives it (`Win32DeliversKeysThatTypeNothingDownAndUp`). Never run on Windows: W1 says so.
  - *Android* dropped such keys both ways; it keeps only `KeyEvent.IsSystem` keys now. Built into the APK; not yet on a phone (W22).
- **Android's wait** (§1.2). It had no `WakeWait`, so a lost surface, whose main thread waits for the app to let go, left the app's wait to run out its 250 ms. `UiSurfaceView.Wake` ends it. `TakeInput` waited on a semaphore released once per event, so after a burst of n events the next n − 1 waits returned at once; and it copied the queue into a new list each pass. A reset event set when input comes, and two lists swapped under the lock, allocate nothing per pass, and a wait is skipped while input is queued. Built only (W22).
- **Event arguments.** `MetaKey` was never set, and click, pointer and mouse arguments had no `Type`. Each binding keeps its event's name as the attribute gives it (`mousedown`, `pointerup`), which every argument's `Type` takes, and `MetaKey` comes from the modifiers (`HandlersAreGivenTheEventsTypeAndTheMetaKey`).
- **Alt+Left and Alt+Right** were taken for the history in every app, Razor ones without history included, and their key-ups reached the page alone. `UiInput.History` (the host's `UiSession`, with `CanGo`) decides: the keys step only where there is a step that way, and the step's key-up goes with it (`AltWithArrowsNavigatesTheHistoryWhereThereIsOne`, which replaced the test that asserted the old taking).
- **Consolidation** (§1.4):
  - *The viewer* (§8, decided) kept its own copy of `Run`'s retry with the device and renderer. `UiHost.WithDevice` is the one retry (a lost device made anew once, any other failure reported); `Run` and the viewer, on screen and off, run inside it. The viewer keeps its entry, its off-screen frame and its measurements.
  - *os.net:* `UiPlatform.OnOsNet` replaces six reads of the AppContext key in `UiHost`, `UiSystemCheck` and `UiStartup`. The key and the platform name stay the only os.net names.
  - *Time since start:* `UiStartup.SinceStart` (boot on os.net) serves the host's first-frame line, the startup report and `UiMetrics`, which read `Process.GetCurrentProcess().StartTime` without disposing the process.
  - *App start-up:* `UiHost.LoadPage` (the check begun, the fonts, the page, its diagnostics printed, the startup marks) and `LoadAppPage` (an app's markup as `<app>.html` in `UiHost.AppDirectory`) replace the copies in `RazorHost`, Settings, TaskList and the viewer. Settings and TaskList took `AppContext.BaseDirectory`, not the APK's files directory.
  - *Linux interop:* Wayland and X11 each declared libc's `poll` and friends and libxkbcommon's `xkb_keysym_to_utf32`, and wrote the libxkbcommon line of the startup check. `Libc` and `XkbCommon` are internal to `BlazorNative.Platform` (layer 2's `common/`, which both slices may use), visible to the two platforms; `Keysyms.TextOfKeysym` and `LinuxPackages.Library` serve both, the latter also for libwayland-client and libxcb.
  - *Fonts:* the SDK's targets, `AndroidHost` (by `XmlPeek`) and the package's `buildTransitive` targets each chose the fonts, and the package's took them all whatever `BlazorNativeFonts` said. One file, `BlazorNative.Fonts.targets` beside `BlazorNative.App`, chooses for all three. A consumer of the packed package with `BlazorNativeFonts` set got only those fonts, built and published, and an error for a font there is none of; without it, all five. The SDK's project built from its zip copies its three; the APK holds the same three assets as before.
- **Dead code:** `UiPage.ElementAt` (no caller here or in os.net); `DomRenderer`'s second constructor and its unused `resolved`; the service provider the constructor built when given none, never disposed: the renderer owns it now and disposes it.
- **Comments:** the platform order in `UiPlatform` and `UiHost.OpenPlatform` names all five platforms; `Hosting.cs` and htmlview's `Program.cs` no longer cite os.net's System-UI-Plan and Input-Plan.
- **Registered:** W25, by reading: after a lost device the host shows the page it started with again, losing a document reached by a link and the history.
- **Gate:**
  - `Test`: the five checks clean; 1,726 passed, 0 skipped, in Release. The baseline, 1a19bd1 (Q6's 94689a5 and the shaders' change), runs 1,719 here (it lists 1,714, Engineering-Notes "Tests"): 7 new tests, one test replaced.
  - UiDemo in a Wayland window (RADV, ratio 2, 2560×1520, in the frame it draws) for 25 s: it opened, drew its first frame 264 ms after start, its startup phases as before, and stopped at its time. htmlview on `04-panel.html` in a window for 20 s (first frame at 206 ms, then idle at 1 frame, as at 1a19bd1) and off screen with `--dump`. No input can be sent from this sandbox, so neither keys nor the history keys were tried by hand; `UiInput` and the platforms' translations are tested.
  - `Pack`: the ten packages; the App package carries both targets files. A consumer of it built and published with and without `BlazorNativeFonts` (above). `Sdk`: its project, built from the zip's folder, copies its three fonts. `Android`: an APK of 3,891,998 B with the same three font assets.
  - os.net (unchanged by this stage; its working tree held its own uncommitted AMD bundle for gfx1103): `Unit` stopped at its bundle check ("stale: … amd-gfx1103.pipelines"), as Engineering-Notes says a shader change does. Its four unit projects run directly against the new packages: 100, 9, 411 of 412 (the one failure, `AmdPipelineBundleTests.TheImagesBundleHoldsTheCensus`, counts that uncommitted bundle's sizes) and 69. `VenusTest` under the tiers' lock: passed in 8 min, 174 kernel suites; the system tier ran htmlview on its pages, settings, tasklist, razorsettings, uidemo and razortasks, each up and reporting "after boot" through the new `UiPlatform.OnOsNet`.
- **For Q8:** Cross-Platform-Plan's seam section can state the key rule beside `IUiInputSink.Key`'s; the SDK README lists `BlazorNative.Fonts.targets`. W25 follows W23 in the register.

### Q8 (2026-12-03)

Every finding of §1.6 was checked again by grep, at today's lines, before it was changed; the review's section I and the docs reviewer's notes were the leads. Of the items left to this stage, all but one held and are fixed; the one that did not is below, with those earlier stages had already fixed. Only docs changed.

- **User-facing READMEs.** UiDemo's README and the SDK's said text is not sharp on high-DPI screens and dead keys and compose do not work, both wrong on Wayland since HiDPI-Plan and Cross-Platform-Plan's keyboard work. Both now say it per platform: sharp under Wayland, drawn at 100 % on Windows, X11 and Android (Tech-Debt W4); input methods nowhere, dead keys and compose under Wayland and not on X11 (W6, W21).
- **The licence notice.** `THIRD_PARTY_NOTICES.md` named three of the four Liberation Sans faces; Bold Italic, which the fonts folder holds and the App package and the SDK ship, is named now.
- **`make` outside dated results.** Performance-Plan's P9 constraints (`make pack`), §8's measurements decision (`make perf` over htmlview's and razortasks' options, which are `pagebench` and `rowsbench` since Tooling-Plan T3) and P9's decision (`make release`, `make window`, `make perf`); HiDPI-Plan's H4 row (`make pack`, os.net's `make venus-test`); Cross-Platform-Plan §7's run decision. Each names the target now. Dated results keep the commands they ran, which CLAUDE.md maps.
- **Stale names and paths.**
  - "The plans in this folder" in Design.md and Tech-Debt.md, written when every plan sat in `docs/`: both point at README's Layout, and Design.md says where each plan sits. Tech-Debt's phase list no longer names U2, os.net's, and neither does CLAUDE.md's list of stages ("U1.x–U4.x").
  - Tooling-Plan §4.4 named `engine/` … `apps/`: today's layers, and the section says it is T5's decision with the rule now in Structure-Plan §3.
  - "UiTests", os.net's name for the test project, in Cross-Platform-Plan §1, §5 and §8 and HiDPI-Plan §5 and §6: `BlazorNative.Tests` or the unit tests. The results dated 2026-11-29 in Cross-Platform-Plan and UI-Engine-Plan keep it.
  - Cross-Platform-Plan §4 chose os.net by an `OsNet.Runtime` and knew neither Android nor X11: it says the AppContext data `OsNet.System`, the five platforms in `UiHost`'s order and `BLAZOR_NATIVE_PLATFORM`.
  - Engineering-Notes called the harness's ratio list `RATIOS`, its Python name (`Ratios`), and had a probe link the spike's `Corpus.cs`, in the tests' `support/` since Q2. HtmlSpike's README spoke of `MODE=parse` "for the guest script", gone since T2. `2-platforms/README.md` named a `UiRequirements` type; the type is `UiRequirement` (its file is `UiRequirements.cs`). Tech-Debt S86 placed `Vulkan11` in `RenderTests.cs`; it is in `support/RenderDevice.cs` since Q2.
- **Status lines.** Structure-Plan §6 says each plan's head carries its status; UI-Engine-Plan, Interaction-Plan, Components-Plan, Cross-Platform-Plan, Performance-Plan and Mirror-Plan had none. Each has one now, read from its results: U1, U3 and U4 done; Cross-Platform X0–X3 built, X4 in part, X5 not started; Performance P0–P22 done, with what is left in Tech-Debt; Mirror not started.
- **Cross-Platform §7** listed as open three decisions §9 records as taken in X0 and X1: one assembly per platform, hand-written Wayland protocol tables, and how a run starts (`dotnet run`). They read as decided, as X3's two already did. Windows testing stays open: the scope narrowed instead.
- **The key rule at the seam** (Q7): Cross-Platform §4 states it beside the input bullet, with the decision's date.
- **One prerequisite list.** README's Building section listed what the build and the oracles need, Tooling-Plan's status line that plus libwayland-client, clang, zlib's headers and the android workload, and Structure-Plan §4 R4's planned manifest a third set. README's list is complete now and the other two link to it.
- **Tech-Debt.** S75 sat after S80 and E11 before E10; every table is in ID order now (E12, S91–S93 and W25 included), and the head says rows stay so. The list of os.net's IDs that the plans cite gains E24 (HtmlSpike's README: generic canonical forms its code cache cannot name, os.net's runtime). No other cited ID lacks both a row and a place in that list, except those fixed and cited as history.
- **Mirror-Plan's place** (§8, decided): U5.8 is engine work and U5.9 framework work, so by Structure-Plan §6 the plan belongs in the root `common/`. It moved there in a renames-only commit (Q8a), then README, the layer READMEs and `common/README.md` named its new place. It gained a status line and a results section, which it lacked.
- **The restated rules.** The folder, layer and host-code rules were written out in CLAUDE.md, README, Tooling-Plan §4.4 and Engineering-Notes beside Structure-Plan §3. Structure-Plan §2 and §3 now hold everything the copies said (what host code is, the analyzer reference's attributes, a new file in the lowest layer that can hold it); CLAUDE.md keeps a short summary for agents with the link, README one line, Tooling-Plan and Engineering-Notes a pointer. CLAUDE.md's gate line names the tree check's project rules, which Q1 added.
- **Dropped:** "ctypes" in Engineering-Notes no longer stands there; the word survives only in UI-Engine-Plan's U1.4 result, which is dated and kept.
- **Already fixed by earlier stages** (checked): README's Test row and `Tests.targets` listing the tree check's checks (Q1); `tree-check.cs` citing §2 (Q1); the code comments citing os.net's UI-Plan, System-UI-Plan, Input-Plan and GPU-Plan (Q2, Q3, Q4, Q6, Q7; none left); the stale and duplicated doc comments (Q3–Q7); the namespaces of `paint/` and `ScrollState.cs` (Q5); the SDK README's `BlazorNative.Fonts.targets` (Q7).
- **Consistency over Q1–Q7's docs.** Every §9 entry's notes for the later stages were taken up. The Engineering-Notes entries and Tech-Debt rows those stages added were read against their results: beside the stale S86 and `Corpus.cs` lines above, their names, paths and counts agree (the 1,714 listed and 1,719 run of Q7's baseline among them), and none contradicts another.
- **Gate:** `Test`: the five checks clean, no dangling link; 1,726 passed, 0 skipped, in Release, as at Q7. Q8a alone fails the links check on purpose (its two old links), as R1 did. The first run of this commit aborted when the test host could not start a thread, the sandbox's task cap full with os.net's device tier running beside it (Engineering-Notes, "This machine"); the rerun passed.

### The plan, closed

§1 listed 98 findings, about 110 counting the parts some of them hold. Q1–Q8 fixed all of them but one, GPOS placements, which Q6 decided not to carry and registered (S93). None was dropped whole: of the parts, Q8 found one already gone (ctypes), and Q2 kept one helper case in its test class with the reason. Every defect fixed has a test that failed first, or for the parser's value forms Chromium's computed values: 78 new tests in Q3–Q7, and four new reference pages (`35-value-forms` to `38-gradient-alpha`) where Chromium shows the difference. The suite went from 1,568 passed and 1 skipped to 1,726 passed and none skipped, and the reference set from 56 pages to 60, with `Perf`'s figures within noise where measured (Q5). Gaps found on the way were registered rather than fixed: S91 and S92 (layout), W25 (device loss), E12 (motion), CSS nesting in E3, and in E2 `:disabled` on options and the `value` and `checked` attributes read once. A missing Vulkan device or Chromium now fails its gate (Q1), `Test` runs in Release, and the docs name targets, not make. Commits: 3018a71 (Q1), 5cc4b72 and d62486a (Q2), 03fbaca (Q3), e8179c8 (Q4), a472251 and 79be12f (Q5), 94689a5 (Q6), 365ec55 (Q7), 9903915 and this one (Q8).
