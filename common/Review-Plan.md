# Blazor Native — fixes from the review of 2026-12-02 (Review Plan)

A whole-project review on 2026-12-02 (seven readers, one per area: CSS and style, markup and view, layout and paint, text and Vulkan, platforms and host, build and tests, docs) found about 110 defects, inconsistencies, duplications and stale docs, none of them in [Tech-Debt.md](Tech-Debt.md). This plan fixes them in eight stages, Q1–Q8, one area each.

**Status (2026-12-02):** Q1 and Q2 done (§9); Q3–Q8 open.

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

- Whether password masking is built in Q3 or registered. Build it if it stays an S: bullets laid out per code point, caret mapped, copy and cut refused.
- The key-event rule at the seam: delivering down and up for such keys, as Wayland and X11 do, is the likely choice.
- ~~How `Test` is told that a device and Chromium are required (a property, an environment variable), and what a developer without them runs.~~ Decided in Q1 (§9): required by default; `BLAZOR_NATIVE_REQUIRE_VULKAN=0` and `BLAZOR_NATIVE_REQUIRE_CHROMIUM=0` let a machine without them pass.
- Whether `Viewer` keeps an entry of its own on `UiHost`, or `UiHost.Run` takes the viewer's off-screen fallback.
- ~~Where shared test support and HtmlSpike's corpus live before R3 splits the runner.~~ Decided in Q2 (§9): both in `common/tests/BlazorNative.Tests/support/`, HtmlSpike linking `Corpus.cs` from there; R3 splits the support by layer.
- Whether Mirror-Plan moves to `common/` or records why it stays.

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
