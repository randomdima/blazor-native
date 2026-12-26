# Blazor Native — Performance plan

How the engine is brought back within its own performance rules (Design.md §1, §3.2, §3.3) and then made cheaper where the measurements say it matters: per frame first, then per change, then per load. Stages P0–P8, then a second round, P9–P16, from what P0–P8 left (§1.2) and what the second round found, and a third, P17–P22, for styles that change on every pointer move (§1.3), a fourth, P23–P28, for the size of the fragment shaders on small GPUs (§1.4), and P29 alone, for the UI thread's waits on the GPU (§1.5).

**Status (2026-12-26): fourth round open** (P23–P28, Tech-Debt S124; P28 is left); P29 is done. The first three rounds are done (P0–P22, §9; P13 measured and not needed, P22 dropped), and after them Tech-Debt S56, S58, S60, S64, S80 and W23 were taken the same way (§9, their results). What is left from them is in Tech-Debt: S50 (damage-limited redraw), S51 (layout by dirty subtree), S56, S60, S80, S82 and W23.

## 1. Starting point

A review of the engine on 2026-11-30 (style, layout and text, paint, render, interaction and hosting) and measurements on this machine: stock .NET, lavapipe, 1280×800 off screen, on the U1 spike's page of 2,852 elements and 341 rules (`htmlspike 4 1 page PATH`), and on razortasks' 1,000-row bench. These are host numbers; os.net's guest numbers in the other plans are a different machine and runtime.

| Case | Style | Layout | Paint | Allocated |
|---|---|---|---|---|
| First load (cold) | 34 ms | 64 ms | 10.4 ms | — |
| Steady frame (`--frames 200`), instances, record, submit, wait | — | — | — | 1.92 ms, 16 B |
| Paint-only change on `body` | 4.57 ms | 0 | 0.67 ms | 2.42 MB |
| Layout change on `body` | 5.15 ms | 6.07 ms | 0.66 ms | 8.01 MB |
| Paint-only change on `section#p4` | 0.48 ms | 0 | 0.72 ms | 158 KB |
| Layout change on `section#p4` | 0.31 ms | 5.11 ms | 0.66 ms | 5.75 MB |
| razortasks: one of 1,000 rows' text | — | 1.67 ms (update) | — | 3.76 MB |

What it shows:

- **A steady frame keeps the rule** (16 B). Changes do not: a layout change allocates megabytes whatever its size (Tech-Debt S51), and a paint-only change on a panel of 178 elements (`section#p4`, not a leaf) still allocates 158 KB, all of it in style (P0).
- **Restyle is by subtree** (`StyleEngine.Visit` forces every descendant of a dirty element), so a change on a container costs the container's whole subtree.
- **The host loop breaks "no work when nothing changes"** in cases no test covers (§2, P1).

### 1.1 Findings

**Per frame, against Design.md §1 and §3.2:**

- `UiHost`'s loop spins a core (S53) while `Animations.NeedsFrames` holds but an update changes nothing (a transition's delay, `steps()` easing): it waits 0 ms and loops.
- `UiWindowFrame` builds its style string on every pass of the loop.
- `UiRenderer.SetWindowFrame` and `SetDisplayList` each rebuild both instance lists, twice when both change.
- Paint allocates per gradient (`Painter`, the stops' array) and per sticky box (a capturing delegate, twice per paint).
- `Animations` expands an implicit `none` transform endpoint every frame. The zero-allocation test gives an explicit `from` and misses it.
- On the Vulkan 1.1 path, a framebuffer is created and destroyed every frame.
- The loop queries the surface's capabilities on every pass, although `UiTargets` says it is polled on change.
- The root's scroll range walks the whole box tree on every paint, wheel step and scrollbar-drag move (`ScrollState.Range` → `LayoutEngine.OverflowRange`).
- `DocumentView.RefreshStyles` walks all boxes on every repaint, including scroll and caret repaints.
- Suspected: animations on Wayland are unpaced under MAILBOX, with no frame callbacks (W9, W23).

**Per change, style:**

- Every element whose style changed allocates an animation record and two closures before the animator checks for anything to animate (`Animations.OnRestyled`): 392 B per element. P0 measured it as 30% of the first load's style allocation (1.12 of 3.71 MB), but not most of a restyle's: only elements whose style changed reach it, one per change on the measured pages. A subtree restyle's ~850 B per element comes from the cascade's misses (P0).
- Every list item allocates a new marker style on each restyle.
- The cascade walks every declaration three times: custom, important and normal. `var()` substitution allocates per cache miss. `CustomProperties.With` copies both arrays per declaration, which is quadratic in a root's variables.
- A resize restyles the whole document even when no `@media` flips and nothing uses viewport units.
- Invalidation is coarse:
  - a state change tested only on its subject (`.card:hover`) restyles the subtree;
  - any attribute change marks the element style-dirty, even for attributes no selector tests;
  - `::before` and `::after` rules are tested against every element, unbucketed.
- Suspected correctness bug: the style cache keys on the parent's groups by reference, and an animation writes into the shown style's groups in place. A child of an animated element can therefore take a stale inherited value from the cache (S52).

**Per change, layout:**

- The box tree is rebuilt from scratch (S51). The allocation splits as follows, measured by P0 on the spike page's layout change (5.59 MB) and razortasks' row change (3.74 MB):

  | Source | Spike page | razortasks |
  |---|---|---|
  | Building the box tree: boxes, their child lists, the builder's lists | 38% | 51% |
  | Laying out: fragment and piece lists and their arrays, inline strings and glyph arrays, flex items, again for each repeated layout | 53% | 34% |
  | Placing: the element and fragment maps, a second copy of every text node's fragments in page coordinates | 9% | 15% |

  - Lazy lists: 56% of the fragment, piece and ellipsis lists made stay empty (3,806 of 6,836), but as empty objects they weigh about 2%. Most of the cost is the arrays behind the lists that are used.
  - White-space-only text nodes that get a box before being dropped: none on either bench page, whose markup has no white space between elements. Hand-written pages drop 8–27 per page, as many as the boxes they keep (`01-boxes.html`: 14 dropped, 13 kept).

- Shaping and line breaking are cached by text (`TextPort`); measuring is not.
  - A flex item has its intrinsic widths computed twice, then is laid out twice more. A column item does a full layout for each intrinsic width. Nesting compounds this, and an absolutely positioned descendant is queued and laid out once per repeat. P0 confirmed it on the spike page: block-level boxes are laid out 1.76 times each per pass, 40% of them more than once and one 32 times; boxes measured are measured 2.28 times each, one 24 times. The bench pages have no positioned boxes, so the repeated queueing is unmeasured.
  - `OuterIntrinsicWidths` writes the box model into the box it measures, so a cached measurement would leave stale margins. This must be fixed before anything is cached.
- Numbered list markers count their previous siblings, which is quadratic in a list's length. Line breaking rescans the line's items per candidate break, which is quadratic in the spans of rich text.

**Per change, framework:**

- `DomRenderer` finds a sibling's index by `IndexOf` and removes by value, so inserting n siblings is quadratic.
- Every logical node allocates a child list.

**Measured as fine:** fences, semaphores and command buffers are not created per frame; events are reused in dispatch; the style attribute is parsed again only when its text changes; an idle page wakes four times a second and submits nothing; shaping and line breaks are cached.

### 1.2 After P8: the second round

`make perf` on 4d367f5, and the spike's warm loops (`htmlspike 4 25 style`, `htmlspike 4 25 layout 1-engine/text/fonts`):

| Case | Now |
|---|---|
| First load: style, layout, paint, instances | 35.5, 52.0, 10.5, 11.1 ms (the instances include the first frame's pipelines) |
| The same work warm (spike, best of 25) | style 3.0 ms, layout 4.6 ms, paint 3.0 ms; medians 8.6, 10.8 and 3.2 ms, so tiering is still running |
| Layout change on `body` | 2.06 ms, 1.8 KB |
| Paint-only change: paint, frame | 0.69 ms, 1.80 ms |
| razortasks, update after editing every row, µs per row at 1,000 → 10,000 rows | Razor append 3.1 → 5.7, prepend 3.6 → 13.6; direct API prepend 3.3 → 6.3 |

What it shows:

- **The first load is about 90% compiling the engine.** The same work warm takes a tenth of the time. Nothing ahead-of-time compiles the engine today: no ReadyToRun, no NativeAOT on the desktop (it is proven; since 2026-12-01 the SDK's project publishes it, Cross-Platform-Plan.md §9).
- **An update after editing every row grows faster than the rows.** The edits themselves are flat since P7; the style and layout that follow are not. P3 left inserts restyling the parent's subtree when any selector looks at siblings, which is a lead.
- **A layout change is a full pass** (S51 option A). At 2 ms for 2,852 elements, a list of 10,000 rows would take about 13 ms per one-row change, most of a 60 Hz frame. P13 measures that before it builds anything.
- **A frame costs 1.8–2.0 ms on lavapipe whatever changed:** every pixel is redrawn (S50). Where that time goes on the GPU is not measured.
- **S55,** found in P6, is a correctness bug in absolutely positioned layout.

### 1.3 After P15: the third round, styles that change every move

UiDemo's pointer scenario (Tests tab) turns up to a million arrows toward the cursor two ways (2026-11-30, commits 1f4b3ba, ce26a2a):

- **Inline styles, through Razor:** C# computes each arrow's angle, and Razor writes `transform: rotate(…)` into each arrow's `style`. A move re-renders the field, diffs it, makes one attribute edit per arrow, and the engine parses each new style attribute.
- **Pure CSS:** 32×12 hover zones (`.pzC-R:hover ~ .ptrfield { --cx; --cy }`) pass the cursor's position, and each arrow turns by `rotate(atan2(…))` over its own `--x`/`--y`. A move runs no C#; the engine substitutes every arrow's `var()`s and parses the result.

| Arrows, per move | Inline styles | Pure CSS |
|---|---|---|
| 240 | 0.6 ms, 0.7 MB | 1.9 ms, 2.3 MB |
| 100,000 | 0.6 s, 0.29 GB | 0.8 s, 1.0 GB |
| 1,000,000 | — | 8–9 s, 10 GB |

Pure CSS should be the cheaper of the two and is the dearer: it does no Razor work at all.

Leads, from the code and the stages before; the spikes of P17 confirm or refute them:

- **S60:** a declaration with `var()` is substituted as text and parsed again for every element, about 10 KB an arrow. Every arrow's text differs (its own `--x`/`--y`), so no cache by text can help.
- **S56:** `~` walks back over every earlier sibling for each rule. The zones' rules cost rules × zones per restyle of the field: 0.07 ms at 16×6, 0.7 ms at 32×12, 11 ms at 64×24, 185 ms at 128×48. That keeps the cursor coarse.
- **Style attributes:** each arrow's new style attribute is parsed on its own, and elements with a style attribute are kept out of the shared-style cache (P2), although the inline mode writes at most 3,600 distinct strings (angles to 0.1°).
- **Transforms repaint:** a change of `transform` alone is paint-only (P3), but paint then writes the arrows' commands again, and transformed boxes are never culled (P15). Interaction-Plan.md §3.1–3.2 planned a transform per partition, changed in place without repainting (its option B); whether partitions carry their transforms that far is not known.
- **Razor:** the field renders a frame per arrow and the diff compares every arrow's string; its share of the 0.6 s is not measured.

### 1.4 After P22: the fourth round, shaders too big for small GPUs

A report (user, 2026-12-05; Tech-Debt S124): on a small tile-based GPU, a PowerVR BXE-2-32 with Mesa, the box fragment shader overflows the GPU's registers, takes over 2 s to compile, and a full page costs about 220 ms of GPU time. Older builds ran there; the shader grew with box shadows (bd3a927), border styles (d65a66d), border corner blending (b543092), rounded clips (0447077) and transformed edges (7617773). The other two fragment shaders (`glyph.frag`, `image.frag`) are about 750–800 SPIR-V instructions each.

`quad.frag` draws every kind of box in one pipeline: fills, gradients, borders, outer and inset shadows. The kind is read per pixel from the instance. Only the clip and transform tests are a specialization constant (`Tests` in `ui.glsl`). A driver compiles every kind's code into every quad pipeline, so it allocates registers for the costliest kind, borders, even where a batch has only plain fills. Measured on 2026-12-05 (`glslc -O`, Vulkan 1.1, `Tests` folded as a driver folds it; prototypes in `.tmp/shx/`):

| `quad.frag`, `Tests` 0 | SPIR-V instructions / blocks | `length()` | divisions |
|---|---|---|---|
| All kinds (what each pipeline compiles today) | 3,433 / 555 | — | — |
| All kinds, `Tests` 3 | 3,830 / 601 | — | — |
| Fill alone | 362 / 43 | 8 | 12 |
| Gradient alone | 492 / 55 | 8 | 15 |
| Border alone | 2,521 / 426 | 25 | 102 |
| Shadow alone (outer or inset) | 820 / 110 | 16 | 29 |

Unfolded, as shipped, the module is 3,960 instructions in 612 blocks, with 146 divisions and 49 `length()` calls. The causes, from the code:

- **Inlined calls copied many times.** `sidePaint` picks a side's arguments with a four-way ternary, and each branch calls `borderPattern`. It is called for the nearest side and for the next one, so the dash, dot and double logic is inlined 8 times, each copy with its own `dashGap`. `roundedBox` tests its four corners in four `if` branches, each with its own inlined `ellipse` (two `length()` calls and several divisions). It is called for the fill, the border's outer and inner edges, the shadow's cut and shape, and each rounded clip.
- **Per-box maths done per pixel.** The border's inner box and radii, the side styles, the dash period of each side (`dashGap`, the same for every pixel of a side), the unpacked colours, and the shadow's radii and sigma depend only on the instance, but each pixel works them out again.
- **Every box is blended and may `discard`.** All quads draw with source-over blending, and the rectangle clip is tested per pixel with `discard`. On a tile-based GPU, `discard` turns off hidden-surface removal, and blending reads the tile back, so overdraw is paid in full.
- **No pipeline cache.** `GraphicsPipelines` creates pipelines with `VkPipelineCache.Null`. P9 found no need on RADV (2–5 ms, Mesa keeps its own shader cache) or lavapipe (12–16 ms). On the PowerVR, compiling costs seconds at every launch.

Two prototypes measured in `.tmp/shx/`, not yet checked against the references: one `borderPattern` call per `sidePaint`, with its arguments selected first (border 2,521 → 1,424), and one `ellipse` per `roundedBox` (fill 362 → 275, shadow 820 → 643). Together, all kinds 3,433 → 1,957 and 555 → 327 blocks. The `roundedBox` prototype picked the corner by the box's quadrant, which is wrong when one corner's radius exceeds half the box (radii of 80 and 20 on a 100 px side are valid CSS). The real change keeps today's first-corner-that-contains-p test and calls `ellipse` once.

### 1.5 The browser's profile: the UI thread waits for each new image

A profile of Speedometer 3.1 in the browser (2026-12-26, headless, RADV) found 1,602 of the UI thread's 41,643 busy samples (3.8%) in `UiRenderer.UploadImages`, nearly all of them waiting: each build of instances with an image not yet on the GPU made a staging buffer, a command pool and a fence, submitted the copy by itself and waited for it, 333 times in 983 frames, about 5 ms each. 1,490 of the samples were in the TodoMVC suites, whose items' icons are images. The canvas's and the inline SVGs' uploads were already recorded in the frame's own commands and waited for nothing.

## 2. Goal and success criteria

- **No work when nothing changes, and no allocations per frame once warm, proved by tests,** not by review:
  - an animation that changes nothing does not spin;
  - a frame through `UiRenderer` (rebuild and record), with gradients, sticky boxes, the window frame and a running animation, allocates nothing;
  - an idle page submits nothing.
- **Changes cost what they change:**
  - a paint-only change on a leaf allocates near nothing;
  - a hover tested only on its element restyles that element;
  - a layout change's allocation no longer follows the page (S51's allocation half closed by P5).
- **Times do not regress:** each stage measures before and after, on the same machine and in the same process where it can (A/B switches, as `StyleEngine.UseMatchedPropertiesCache` does).
- **Correctness is unchanged:** reference geometry, display-list snapshots and rendered frames pass as they are. `IncrementalTests` (a changed page against a fresh full pass) guards everything that reuses state across passes.

Targets are set by P0's numbers (§9), not guessed here: a paint-only change on an element under 16 KB; a layout change under 5% of today's bytes after P5; the first load not slower.

## 3. Options and recommendations

### 3.1 Order: by how often the cost is paid

- **A. Biggest numbers first** (S51's megabytes, S43's restyle).
- **B. Per frame, then per change, then per load. Recommended.** A per-frame cost is paid 60 times a second and breaks the engine's first goal. The fixes are small and independent. Per-change costs come next, cheapest first, so the large items (box recycling, invalidation) start from a measured, trimmed base.

### 3.2 Layout: recycle, memoise, or go incremental

- **A. Incremental layout** (Interaction-Plan.md §3.1 option B: keep the box tree, rebuild dirty subtrees, cache results by constraints).
  - Fixes time and allocation.
  - But it is the largest change and the riskiest: percentage heights, positioned containing blocks, sticky boxes, ellipsis, flex stretch.
- **B. Recycle the boxes. Recommended first.** Pool the previous tree's boxes and their lists, and reset each box when it is rented. Layout stays a full pass, so its logic is untouched.
  - This takes allocation per change to about zero once warm.
  - It does not take time.
- **C. Memoise measurements within a pass.** Intrinsic widths and repeated identical layouts, stamped per pass. This takes the time that nesting multiplies.
- **Recommended:** B, then C. A stays in S51 for when a budget needs a layout's time to follow the change. B and C are its foundations, not throwaway work.

### 3.3 Style: invalidation before a new cascade

- S43's typed cascade (declarations compiled into setters) is the large step and stays in S43.
- First, restyle fewer elements: self-only invalidation, and attributes that no selector tests not dirtying anything. This also makes S43's eventual gain apply to less work.

## 4. Key design decisions and constraints

- **Measure in one process, A/B where possible.** Lavapipe and the host's load move timings, so a stage's claim is measured with its switch on and off in one run, or over repeated runs. A stage records its before and after in §9.
- **Measurements are diagnostics, off by default** (Design.md §3.2, user 2026-11-30: "We are fine with diagnostic options as long as they don't affect release flow"). P0's bytes and counters run only with `PerformanceDiagnostics` on, which the measuring tools and the tests turn on; the release path is the one before them.
- **Allocation is a gate, time a measurement.** Allocation tests are exact (`GetAllocatedBytesForCurrentThread`) and go in the `Test` target. Times go in §9.
- **Reuse never leaks state.** Anything recycled across passes (boxes, lists, glyph arrays) is either reset completely or immutable. `IncrementalTests`' full-pass oracle covers each new reuse, and gains cases where needed: text edits, inserts and removes, `display` toggles.
- **Public API holding recycled objects.** `DocumentView.BoxFor` and anything else that hands out layout boxes says how long a box is valid. Callers inside the engine (`Painter`'s canvas source) do not hold one across passes.
- **No new interfaces or delegates on hot paths** (Design.md §3.2). The existing `ITextPort` calls per item and line are measured in P6; any change to them is decided there.
- **Platform work is Wayland only** (CLAUDE.md scope). Pacing (P8) is Wayland's. Win32, X11 and Android keep compiling and their items stay open.

## 5. Stages

Each stage ends with the `Test` target green, its results in §9, Tech-Debt updated (rows closed or narrowed), and a commit.

- **P0. Measurement and gates.**
  - A reproducible way to run this plan's measurements: the spike page, htmlview's `--frames` and `--changes` on a leaf and on `body`, and razortasks' bench, with one command and its output kept in `.tmp/`.
  - Bytes per stage (style, layout, paint, instances) beside the existing milliseconds.
  - Counters to confirm or rule out §1.1's suspicions: layout calls per box per pass, whitespace boxes, the style cache's hit rate.
  - No behaviour changes. §9 records the confirmed baseline and the targets.
- **P1. Per frame.** Every per-frame item in §1.1 except Wayland pacing and the scroll range:
  - the loop's spin;
  - the window frame's string;
  - the double rebuild;
  - gradient and sticky allocations;
  - the implicit `none` keyframe;
  - the 1.1 framebuffer;
  - the surface query;
  - `RefreshStyles` on repaints that changed no style.

  New tests: a frame through `UiRenderer` with gradients, sticky boxes, the window frame and an animation allocates 0 B; an animation in its delay does not spin.
- **P2. Style, allocation and the cache bug.**
  - S52 reproduced by a test, then fixed.
  - Then the cheap allocation wins:
    - the animation record created only when needed;
    - marker styles shared;
    - cascade walks skipped by flags precomputed per rule;
    - `var()` results cached by reference;
    - custom properties merged once per element;
    - a resize restyling only when media or viewport units say so.
  - Gate: a full restyle's allocation falls by the measured share, and a restyle-allocation test bounds it.
- **P3. Style invalidation.**
  - Self-only restyle where a state or class is tested only on its subject, going into the children only when inherited groups changed.
  - Attribute changes dirty only for attributes some selector tests (plus the ones the engine reads itself).
  - Pseudo-element rules bucketed.
  - Tests: restyle counts tightened (InteractionTests' hover, StyleTests); every reference page's computed styles unchanged under changes against a full restyle.
- **P4. Layout trims.**
  - Lazy lists stay null.
  - One pooled list of page-coordinate fragments.
  - No string per container.
  - Glyph arrays cached by font, size and text where a whole run is used.
  - Whitespace tested before a box is made.
  - Markers counted in one pass, their text cached.
  - Scratch lists for flex, `TextWidth` and breaks.
- **P5. Box recycling (S51's allocation).**
  - The previous tree's boxes and lists pooled and reset on rent, per §3.2 B.
  - Gate: a leaf's layout change and razortasks' row change allocate under the P0 target. `IncrementalTests` extended.
- **P6. Layout time.**
  - `OuterIntrinsicWidths` made pure.
  - Intrinsic widths and identical repeat layouts memoised per pass.
  - Line breaking with a running width.
  - Absolutely positioned descendants laid out once.
  - The scroll range kept from layout instead of walked per paint.
  - `ITextPort` call costs measured.
- **P7. Framework.** `DomRenderer` inserts and removes by known index; logical nodes allocate child lists lazily. A bench of 10,000 inserted rows, before and after.
- **P8. Wayland pacing (W9, W23).** First measure an animation's frame count and CPU under MAILBOX (`BLAZOR_NATIVE_METRICS`). If it draws more than the display shows, pace by `wl_surface.frame` and drop the host's 16 ms wait for frame callbacks. Tried by hand in a window.

**The second round (§1.2):**

- **P9. The first frame.**
  - Measure first: time to the first frame, cold, for htmlview on the spike page and for UiDemo. Split it into compiling, the engine's own startup (fonts, Unicode and entity tables, the user-agent sheet), and the work itself, with the runtime's switches (tiered compilation, quick JIT for loops, PGO) as A/B.
  - Then the remedy the numbers choose: ReadyToRun for the apps' builds and releases, ReadyToRun in the packages, startup work made lazy or precomputed.
  - Constraints: a consumer whose runtime cannot use the precompiled code (os.net's guest) must still run, falling back to the JIT, and that fallback must be checked, not assumed. Cross-RID packaging must stay what the `Pack` target makes today unless the change is worth it.
  - Target set by the measurement, proposed: the cold first frame halved.
- **P10. Updates after many edits.**
  - Find what makes the style and layout after editing every row grow faster than the rows: inserts restyling the parent's subtree (P3), sibling selectors, anything else.
  - Fix it so the update costs the same per row at 10,000 as at 1,000, as P7 did for the edits themselves.
- **P11. S55.** An absolutely positioned box resolves percentages against its containing block, checked against a Chromium reference page.
- **P12. The frame's GPU time (S50's first step).**
  - GPU timestamp queries around the frame's draws, reported by the `Perf` target and `BLAZOR_NATIVE_METRICS`.
  - Then the cheap remedies the numbers support: fragment-shader early exits for border interiors and shadow insides, which are suspected costly under the window frame's whole-window shadow.
  - Damage-limited redraw and layers stay in S50 unless the numbers ask for them.
- **P13. Layout by dirty subtree (S51 option A), if a budget needs it.**
  - First measure a one-row change in a 10,000-row list through the direct API. If it fits a frame with room for paint and present, record that, and S51 stays Later.
  - Otherwise keep the clean subtrees' boxes, lay out again only the dirty ones, and stop going up where a box's outer size, margins and baseline are unchanged. P5's reset path and P6's memoisation are the foundations.
- **P14. A hidden window draws nothing (W9).** A minimised window still draws 10 frames a second (P8). Stop drawing on xdg-shell's `suspended` state where the compositor sends it, and keep the 100 ms fallback where it does not.

- **P15. Paint follows the change, not the page** (found by P13).
  - At 10,000 rows the painter writes 30,001 commands for a frame that draws 36 quads and 165 glyphs. A paint-only change on one row takes 2.6–3.1 ms, over U3's 2 ms budget for a paint-only change.
  - Options:
    - culling what no scroller can show at its current offset, repainting as scrolling reveals it;
    - repainting only the partitions a change touches and splicing them (S50's partitions);
    - both.
  - Choose by measurement. Scrolling, sticky boxes, transforms, hit testing and the select list must see a complete list wherever they look.
  - Target: a paint-only change on one row of 10,000 within 2 ms, the spike page's changes not slower, and 0 B per change kept.
- **P16. The window's opaque region (W24).** The surface has alpha and declares no opaque region, so Mutter never treats it as covering another window. Declare the opaque part (all of it but the frame's shadow and rounded corners) and keep it current on resize and maximise. Checked in a window by a covered probe getting `suspended` (P14's probe).

**The third round (§1.3): styles that change every move.** Both of the pointer scenario's flows, Razor writing styles and pure CSS, cost what their change costs. The numbers decide the order of P18–P22; a spike that refutes its lead drops its stage. P17 measured them (§9): the order is P21, P19, P18, P20, and P22 is dropped.

- **P17. Measure, and spike each lead.**
  - A pointer bench in the `Perf` target: a move at 10,000 and 100,000 arrows in both modes, off screen, split into Razor (render, diff, edits), the edits applied, style-attribute parsing, restyle (matching, cascade, substitution, values), paint, instances and the GPU, with bytes for each.
  - Spikes are throwaway code (in `.tmp/` or a branch), each answering one question with a number, recorded in §9:
    - **A. Transforms in place:** do display-list partitions carry their transform to the renderer, so that a change of `transform` alone could rewrite one matrix instead of repainting? What would a transform-only restyle need to skip paint, and what does it save at 100,000 arrows?
    - **B. Typed substitution:** can a declaration whose `var()`s sit inside math functions be parsed once into an expression with slots, then evaluated per element from its custom properties without text? What does an arrow's restyle cost then?
    - **C. `~` by state:** when the left side of `~` needs a state (`:hover`, `:focus`, `:active`), its candidates are the few elements in that state, not every earlier sibling. What does a field restyle cost at 128×48 zones that way?
    - **D. Style attributes by text:** what share of the inline mode's parses would a cache of parsed style attributes by text save, and would those elements then share computed styles?
    - **E. Razor's share:** how much of a move is the field's render and diff, and how much would precomputed strings (no formatting per arrow) or a reference-equal fast path in the diff save?
  - Targets for P18–P22 are set from these numbers.
- **P18. Transform changes without repaint** (if spike A holds). A restyle that changes only transforms updates their partitions' matrices and the renderer's instance data, without painting, in the spirit of Interaction-Plan.md option B. Hit testing and client rects see the new transforms.
- **P19. Typed `var()` substitution (S60)** (if spike B holds). Declarations whose `var()`s sit inside math functions are compiled once and evaluated per element without text; others keep today's path. Nothing allocated per element on a custom-property change.
- **P20. `~` and `+` by state (S56)** (if spike C holds). State-bearing left compounds look their candidates up instead of walking. The pure-CSS mode then takes the finest zone grid that keeps a move cheap.
- **P21. Style attributes by text** (if spike D holds). Parsed style attributes are shared by text, and elements whose only difference is a shared style attribute share computed styles.
- **P22. Razor's side** (if spike E finds a share worth it; dropped by P17, §9: 4–5% of a move, and the fast path skips nothing). The cheapest of: strings made once, a reference-equal fast path in `DomRenderer`'s attribute edits, or an engine API to set one property without text. That last would be an escape hatch beside Razor, as `style.setProperty` is in browsers.

**The fourth round (§1.4): shaders small GPUs can run.** The goal is a quad pipeline that a small GPU compiles without spilling registers. For a batch of plain fills it should be no bigger than `glyph.frag` or `image.frag` (about 800 instructions), and the costliest pipeline (borders with clip and transform tests) should be at most half of today's 3,830. Pixels must not change: the `UiReferenceCheck` and `Templates -p:TemplatesRun=true` comparisons stay where they are. Each stage records SPIR-V sizes and lavapipe's GPU time per kind (`Perf`) before and after. P24–P26 change the same shader, so they run in order; P27 is independent.

- **P23. Size as a gate.**
  - A way to measure each pipeline variant's fragment shader as a driver sees it: specialization constants folded, one row per variant the renderer can create. A tool under `tools/` or a test, decided in the stage.
  - A test in `Test` that holds every variant to a budget, so that a later feature cannot grow a shader past what small GPUs run without a test failing. The budgets start at today's sizes; each later stage tightens them to what it reaches.
  - §9 records the baseline: sizes per variant, and lavapipe's GPU time on the `Perf` pages.
- **P24. One copy of each piece of maths.** A refactor only; pixels stay the same.
  - `sidePaint` selects a side's arguments first and calls `borderPattern` once.
  - `roundedBox` finds the corner containing p (today's order and conditions, which handle a radius over half the box) and calls `ellipse` once.
  - Then look for other repeated inlining the size report shows (the border's side and next-side search, `clipCover`'s loop, the shadow's two `roundedBox` calls).
  - Expected from the prototypes: all kinds about 1,950 instructions with `Tests` 0.
- **P25. Kinds as specialization constants.**
  - Each batch records which kinds its quads use (gradient, border, shadow; fills always), and its pipeline is specialized for that set, as `Tests` is today. Batches split exactly as before: a new kind widens the batch's set instead of starting a new batch. The draw count must not change.
  - A batch of plain fills compiles only the fill path (about 275 instructions after P24).
  - More pipeline variants: they are created on first use, as `Tests`' are, and P27's cache keeps them across launches. Which kinds get a bit of their own (gradient apart from fill? outer and inset shadows as one?) is decided by the size report.
- **P26. Per-box maths in the vertex shader.**
  - What depends only on the instance moves to the vertex shader and reaches the fragments as flat inputs, which arrive unchanged (`ui.glsl`'s note on instances). Candidates: the border's inner box and radii, each side's dash period, the unpacked colours, the shadow's radii and sigma, reciprocals the fragments divide by.
  - Limits: 16 vec4 locations between stages are guaranteed (9 used), and no structs between stages (Android 10, Engineering-Notes.md). If something does not fit, keep the moves that save the most per pixel.
  - Gate: fewer divisions per kind in the size report, and lavapipe's fill time not worse.
- **P27. A persistent pipeline cache.**
  - Pipelines are created through one `VkPipelineCache`, loaded at startup from the app's local data and saved when it changes. The first launch on a device pays the compile; later launches do not.
  - Vulkan validates a cache's header against the device and driver. A file that is wrong or from another driver still must not break startup: it is dropped and rebuilt.
  - Where the file lives is the platform's choice (a per-user cache folder on Linux, the app's cache on Android); the renderer only takes its bytes. os.net, which brings its own platform, may have nowhere to keep it and runs without one.
  - Reverses P9's "no pipeline cache" for small GPUs (§8).
- **P28. Less discard and less blending** (if P23's GPU times, or a run on a small GPU, still ask for it).
  - The rectangle clip of an untransformed quad applied in the vertex shader (the quad shrunk to its clip) instead of `discard` per pixel. This also rasterizes less area.
  - Opaque boxes (opaque colour, opacity 1, no corners or rounded clip in the way) drawn without blending.
  - Whether opaque boxes also get a depth value per instance, so a tile-based GPU's hidden-surface removal shades only what is seen, is decided by the measurements. It changes the draw order and overlaps with S50's "fills wholly covered by a later opaque one".
- **P29. New images are uploaded by the frame that draws them** (§1.5).
  - The copy is recorded in the frame's command buffer before its render pass, as the atlas's and the live images' are: the build of instances submits nothing and waits for nothing.
  - What the copy reads lives until the frame's fence says the GPU finished it, and an idle page keeps no large staging.
  - An image released or dropped between the build and the frame (Memory-Plan ME12, ME15), a build no frame follows (a hidden window), another document and a lost device leave nothing stale.
  - Gate: the uploads' tests on both Vulkan paths and under the validation layer; Speedometer's TodoMVC suites in the browser, alternated.

**Later, outside this plan's stages:** damage-limited redraw and layers (S50), unless P12 asks for them; S43's typed cascade; sibling style sharing to skip matching (measured in P0, decided after P3); hit testing's per-region matrix inverse.

## 6. Risks and failure modes

- **Stale state from reuse:** a box field not reset, a cached glyph array mutated, a memoised measurement taken under other constraints. Mitigation: one reset path per recycled type; immutable caches; the full-pass oracle.
- **Invalidation too narrow:** a self-only restyle that misses a child whose style depends on the change (inheritance of a non-inherited property through `inherit`, sibling combinators, `:has()` later). Mitigation: fall back to the subtree whenever any rule could see past the subject; an A/B test against a full restyle over the reference pages and synthetic changes.
- **Chromium parity in line breaking:** a running width must reproduce today's rounding exactly. Mitigation: reference geometry, and the line breaker's oracle tests.
- **Measurement noise** hides small wins or invents them. Mitigation: §4's A/B in one process; allocation as the gate.
- **A shader refactor changes pixels** (P24–P26). Moved maths rounds differently, or a corner is picked differently where radii overlap. Mitigation: `UiReferenceCheck` and the Templates comparison at every stage. Radii over half a box must be checked even if no reference page has them yet; if none does, the stage adds a page.
- **Pipelines multiply** (P25). Kinds × `Tests` × three shaders: each new pipeline is a compile on first use, and a stall where it first appears. Mitigation: P27's cache, and kind bits only where the size report shows they pay.
- **Never run on the target.** No PowerVR or other tile-based GPU is here (CLAUDE.md, Verified on target). The size report and lavapipe stand in for it, and S124 stays open until a run on such a GPU.
- **Pacing on Wayland** can stall a hidden window if frame callbacks are waited for unconditionally (why MAILBOX was chosen). Mitigation: a timeout fallback, and no frames at all once the compositor says the window is suspended (P14); tried by hand minimised and covered, not on another workspace.

## 7. Test intentions

- Zero bytes per frame through `DocumentView.Update` and `UiRenderer` (rebuild, record) for pages with gradients, sticky boxes, transforms, the window frame, and running transitions and animations, including implicit endpoints.
- No spin: an animation in its delay, or one whose sampled value does not change, waits rather than loops.
- S52: a child of an element animating an inherited property shows the animated value on every frame.
- Restyle counts: a subject-only hover restyles one element; an untested attribute restyles none; results equal a full restyle.
- Layout reuse: after text edits, inserts, removes and `display` toggles, the tree equals a fresh full pass (geometry, fragments, ellipses, markers).
- Allocation bounds per change, at the targets P0 sets, so a regression fails the `Test` target.
- Shader size per pipeline variant within its budget (P23), each stage tightening the budget to what it reaches.
- A batch's draw count is the same with kind specialization as without it (P25); a batch of fills gets the fill-only pipeline.
- A corrupt, truncated or foreign pipeline cache is dropped and startup continues (P27).

## 8. Open decisions

- The targets' exact numbers: proposed in P0 (§9), to be confirmed by the user.
- The mechanism for the loop's wait during animations: the next sample time, a fixed 16 ms, or the display's pace once P8 lands (P1). **Decided in P1:** the next sample time where it is known (a delay's end), 16 ms after a frame whose running values did not change (`steps()`, a value too slow to move), 0 while a value moves, paced by presentation until P8 (since P8, on Wayland, by the display's frame callbacks).
- How a rule records that it sees past its subject, and how attribute names that selectors test are collected (P3). **Decided in P3:** not per rule but per name: the rule set indexes each class, id, attribute and state its selectors test with where the testing compound sits from the subject (`StyleInvalidation`, `StateTest`); a child that takes a non-inherited value with `inherit` is recorded on its style (`ComputedStyle.TakesParentsNonInherited`), whatever gave it the keyword.
- Whether box recycling pools per type or reuses the previous tree in place by DOM node (P5). The second leads towards S51 option A. **Decided in P5:** one pool of boxes, rented in the order the build asks for them. A tree of the previous one's shape so gets every box back in the same place, its lists' capacity fitting, which is what reuse by node would give for allocation, without keys for the boxes no node owns alone (anonymous blocks, text runs, markers, generated content, a control's text) and without deciding which subtrees are still valid, which is option A's work and its risk. Option A keeps the reset path when it comes; it will key the boxes it keeps by node itself.
- Where measurements live: decided in P0 (§9), one command over the apps' own options; since Tooling-Plan T3 and T4 the `Perf` target, over `pagebench` and `rowsbench` (`common/tests/perf`), which took those options out of htmlview and razortasks.
- How Wayland paces frames (P8): frame callbacks, wp_fifo_v1 with FIFO, or wp_presentation. **Decided in P8:** MAILBOX, with a `wl_surface.frame` asked for before each present and the next frame drawn when it comes, or 100 ms after the present if it does not (`FramePacer`). FIFO through wp_fifo_v1 (offered here, used by Mesa 26 for FIFO) would pace in the driver, but it queues frames, which §3.3 of Design.md rules out for latency, it blocks the UI thread in the present or acquire while it waits, and a compositor without the protocol makes Mesa fall back to waiting on frame callbacks that a hidden window never gets. Frame callbacks are core protocol, so every compositor has them, and the host keeps taking input while it waits. wp_presentation (feedback with each frame's real presentation time) and commit-timing are not needed to pace; presentation feedback is the way to measure input to shown later. **Revisited in S64** (§9): present wait (VK_KHR_present_wait, on wp_presentation in Mesa) shows a frame 8.3 ms after its present against the callbacks' 13–17 ms, but halves the rate while Mutter paints early in the refresh, so the callbacks stay; present wait paces the platforms without a signal of their own.
- Whether `ITextPort` stays an interface on the inline path (P6, by measurement). **Decided in P6:** it stays. Dispatch was 0–0.7 ns of a call's 5.5–8 ns (against the sealed class); the cost was the port's dictionary lookups behind `MatchFont` and `Metrics`, about 11,000 of each per pass on the spike page (8% of layout), 21,000 on rich text (11%). `InlineLayout` keeps the port's last four answers of each, keyed by the call's own arguments, so they cannot go stale: 0 and 347 calls per pass on the spike page (0.1%), 0 and 1,805 on rich text (0.4%). Shaping and breaks were already cached by text.
- Whether damage-limited redraw and layers (S50) are built now (P12). **Decided in P12: not now.** On a GPU a whole frame is a few hundredths of a millisecond: 0.025–0.043 ms at 1280×800 on RADV off screen, 0.047 ms in a window with the frame's shadow, under 1% of a 120 Hz frame, so redrawing less would save nothing anyone sees. On lavapipe, after P12's remedies, a frame takes 0.77–1.9 ms on the pages measured (from 1.7–8.0), and most of what is left is fills at about 0.4 ms per screen of their area. The next lever there is overdraw: fills wholly under a later opaque fill left out, which is cheaper than damage and keeps every frame whole. Damage comes back when a budget needs it: a software-rendered host at a larger size, or os.net's native backend (G7) measuring a frame in milliseconds. S50 holds the numbers.
- How the first frame is made cheaper (P9): ReadyToRun where, the runtime's switches, startup data, a pipeline cache. **Decided in P9,** by the split in §9:
  - **ReadyToRun in release builds, per RID** (the `Release` target, `Rid` linux-x64 by default), with crossgen2's `--opt-cross-module:*` and `--non-local-generics-module:*`, which compile the framework's generics over the engine's structs (`List<DisplayCommand>` and the like) into its images: without them ReadyToRun left 858 methods to the JIT, with them 117. The runtime checks each such body's IL against the framework it runs on (its `VERIFY_IL_BODY` check) and compiles it itself when they differ. An image is for one OS: another OS's runtime refuses it (`BadImageFormatException`, tried with a win-x64 image here), so the one zip for Linux and Windows is now `RID=any`, without ReadyToRun.
  - **Not in the packages.** An app's `PublishReadyToRun` compiles the packages' assemblies with its own; images in a package would have to be one per RID or break the other OSes; os.net's guest cannot run them (its object model is NativeAOT's, OS-Plan.md). The `Pack` target is unchanged.
  - **Not in `dotnet run`, the SDK's lib or the tests:** they are builds to change and debug, where publishing would cost each change seconds; the JIT's first frame stays measured beside the release's in `Perf`.
  - **The runtime's switches stay as they are:** without tiered compilation, quick JIT for loops or quick JIT the first frame is slower (370–454 ms against 272–297); without tiered PGO, 30 ms faster under the JIT and no different with ReadyToRun, so it is left on for steady frames.
  - **The startup check probes Vulkan on another thread** (`UiSystemCheck.Begin`) while the app loads its fonts and page: 30–35 ms off UiDemo's first frame, whose page and components take long enough to hide it; htmlview, whose page loads in 20–25 ms with ReadyToRun, still waits 12–13 ms for it.
  - **No pipeline cache:** the renderer's pipelines take 2–5 ms on RADV, where Mesa keeps its own shader cache; 12–16 ms only on lavapipe. Reversed by P27 for drivers without such a cache (below).
  - **Startup data stays as it is:** with ReadyToRun the page's parse, sheets and tables take 9–10 ms, the fonts 11–13 ms.
- Whether layout by dirty subtree (S51 option A) is built now (P13). **Decided in P13: not now.** The budget, one row's text in a 10,000-row list within a 60 Hz frame (16.7 ms) with layout at most half of it, is met by the full pass: 8.4–9.3 ms in all, layout 5.2–5.7 ms (§9). It comes back when a budget needs it: 120 Hz at 10,000 rows (8.3 ms: missed by 0.1–1.0 ms on lavapipe, and on RADV, whose frame takes 0.5 ms, met in two runs of three), or 60 Hz at 20,000 (20–22 ms). Paint, a full pass too, is then a third of what is left, so the two go together.
- How parsed style attributes are kept and when they go (P21). **Decided in P21:** by text, in two generations of 4,096 texts each. A text not in the newer generation is looked up in the older and moved to the newer; when the newer is full it becomes the older, and the older is dropped. So at most 8,192 texts are held, a working set of up to 4,096 is never lost at once (a cache that empties itself when full drops every text in use and parses them all again on the next move, as `TextCache` found in P10), and nothing is allocated once the two dictionaries have grown. A text whose parse reported a diagnostic is not kept (Engineering-Notes.md). The matched-properties cache stays one dictionary emptied when full, starting at 512 entries and doubled, up to 8,192, each time it fills having hit at least as often as it holds entries. A fixed 8,192 cost the spike page's first load 547 KB of keys (style 2.20 → 2.75 MB, over P2's 2.5 MB target) for 3 more hits of 2,853; grown by hits, the page stays at 512 and the arrows reach 8,192 within their first move. At 100,000 arrows by inline styles, fixed capacities of 4,096, 8,192 and 16,384 gave 96,566, 96,649 and 96,941 hits of 100,197 elements a move and style in 176, 174 and 171 ms (within the runs' spread): the area's custom properties change with the cursor, so each move's keys are new and the cache has to hold one move's 3,000–3,500, not every move's. 8,192 leaves room for a page whose keys last from move to move (the arrows' 3,601 texts and the rest of the page); its cost is up to 8,192 keys of about 80 B and the styles they keep alive.
- How paint follows the change (P15): culling, partition splicing, or both. **Decided in P15: culling, with classification following the change; no splicing.** At 10,000 rows the list has one partition (the root's stacking context holds every row), so repainting the partitions a change touches repaints the page; finer partitions would need every side array (glyphs, runs, borders, stops, hit regions, transforms) spliced and renumbered, and still leave each scroll step, which repaints the list since offsets are baked into it (Interaction-Plan.md U3.3), and every repaint after a layout, a full pass. Culling makes any repaint cost what the viewport shows. Measured on the 10,000-row page: the painter's 2.3 ms went to writing 30,001 commands, 30,003 hit regions and 78,890 glyphs (about 1.85 ms) and to classifying all 30,004 boxes (0.43 ms). Culled, a repaint writes 110–115 commands. Classification then dominates, so it follows the change too: after a layout every box is classified, between layouts only the boxes of elements marked for paint. No margin: since every scroll step repaints, painting past the viewport would cost without saving a repaint.

- The fourth round's open decisions:
  - how the size report counts (SPIR-V instructions after `spirv-opt` with constants folded, or something closer to a driver's own count, such as Mesa's NIR statistics on lavapipe), and the budgets' figures (P23). **Decided in P23: SPIR-V after `spirv-opt`,** with the variant's specialization constant set, frozen and folded, then `-O` (`ShaderSizeTests`), every instruction of the module counted, with blocks, divisions and `length()` beside it. It measures the words the renderer ships (`Shaders.QuadFrag` and the rest), not a recompile with a macro, and the variants come from the renderer's own list (`UiRenderer.PipelineVariants`), so a new variant is measured without the test knowing of it. Mesa's statistics would be closer to one driver but are not there: lavapipe (Mesa 26.2.8) lacks `VK_KHR_pipeline_executable_properties`, which RADV has, and `NIR_DEBUG` printing is output to scrape, not an API; a driver's count is also that driver's, while the target is another (PowerVR), so a driver-neutral count serves as well. `spirv-opt` is SPIRV-Tools, beside `glslc` on every machine that builds the shaders. Budgets are each variant's size when its stage lands, exactly: a growth of one instruction fails, and the test prints every variant's size to see by how much;
  - which kinds get specialization bits (P25). **Decided in P25: three,** gradients, borders and shadows (outer and inset together), above `Tests`' two flags in the same specialization constant 0, fills in every pipeline. Each bit pays by the size report (P25, §9): gradients add 155 instructions to a fill-only pipeline, borders 734, shadows 444; outer and inset shadows are one code path whose kind is a branch, so a bit each would only double their pipelines. One constant keeps `GraphicsPipelines.Create` as it is. Up to 32 quad pipelines, each made on first use and kept by P27's cache;
  - which per-box values move to the vertex shader (P26). **Decided in P26:** those quad.vert can work out by the same operations the fragments did, so the pixels stay the same: the first colour unpacked (a fill's, a shadow's tint), each side's dash or dot period, the border's inner edge and radii, a shadow's shape radii and its blur's 1 / (sigma √2) and sigma √(2π); five locations, 14 of 16 used, a border's and a shadow's values sharing three. Not moved: the side colours (four locations for one colour a pixel), and reciprocals the fragments divide by: `x / w` and `x * (1 / w)` round differently, so they would change pixels;
  - where the pipeline cache lives per platform, and when it is saved: at exit, after first use, or both (P27). **Decided in P27:**
    - **The platform places it; the engine takes bytes.** `UiPlatform.PipelineStore` (an `IUiPipelineStore`: bytes by key, saved atomically) is null by default, which means nowhere, and the device then compiles at every launch. Wayland, X11 and Headless keep it in `$XDG_CACHE_HOME/blazor-native/APP` (else `~/.cache/…`), Win32 in `%LOCALAPPDATA%\BlazorNative\APP`, Android in the app's cache directory (`blazor-native/`); `BLAZOR_NATIVE_PIPELINE_CACHE` names another folder, or `none`. os.net's platform gives none until it has somewhere to put it.
    - **One file per GPU** (`pipelines-VENDOR-DEVICE.bin`), so a machine with two GPUs, or lavapipe beside one, does not thrash a single file.
    - **Saved after the first frame and at exit, each only when the cache gained entries** (pipelines were made and the data's size changed). The first frame makes most of an app's pipelines, and a process the system kills (Android) never reaches its exit; pipelines first used later are saved at exit. Never per frame, and never from a lost device; the next device loads again what was saved before the loss.
    - **A bad file is dropped before the driver sees it.** The file wraps Vulkan's data in an envelope (magic, version, length, a 64-bit FNV-1a hash), so a cut or changed file is caught by length and hash, and the Vulkan header (`VkPipelineCacheHeaderVersionOne`: vendor, device, `pipelineCacheUUID`) is checked against the device; a file that passes but that the driver refuses is dropped too. The app starts with an empty cache, says why on one line, and saves a good file over the bad one.
  - whether P28 is needed, and whether it brings depth.

## 9. Results

(Each stage adds its result here: what was done, what was found, before and after.)

**P0 result (done, 2026-11-30).** The plan's measurements run as one command, with each stage's bytes and the counters that test §1.1. No behaviour changed.

- **`make perf`** builds in Release, writes the spike's page to `.tmp/perf/spike-page.html`, and runs, off screen on lavapipe at 1280×800:
  - htmlview `--frames 200 --changes 50` on `body` (the element under the viewport's middle);
  - htmlview `--changes 50 --target p4`;
  - razortasks `--bench 200`.

  It prints them and keeps them as `.tmp/perf/<time>-<commit>.txt`. A dirty tree's runs are named `-dirty`, so a stage's before and after sit side by side. (§8's open decision: a `make` target over htmlview's and razortasks' own options; no bench project.) Since Tooling-Plan.md T3 (2026-12-01) the same measurements run from `common/tests/perf`, out of the shipped samples: htmlview's runs as `pagebench` (htmlview's viewer with the change options), razortasks' bench as `rowsbench 200` and its page as `rowsbench --page`; their lines start `pagebench:` and `rowsbench:`.
- **Bytes per stage:**
  - `DocumentView.StyleBytes`, `LayoutBytes` and `PaintBytes`, and `UiPage.LastInstancesBytes`, over the same spans as their milliseconds;
  - `LayoutCounters.BuildBytes`, `FlowBytes` and `PlaceBytes`, which split layout into building the box tree, laying it out and placing it in the page.

  htmlview prints them for the first load and per change, with what the change allocated outside the stages (the attribute, the frame). razortasks prints the direct API's split.
- **Counters,** each an increment where it is counted:
  - `LayoutEngine.Counters`: boxes, white-space text boxes made and dropped, block-level layouts, intrinsic measurements and out-of-flow deferrals per pass. With `PerBox` on, which costs a dictionary and is used only in an extra pass after the measured ones, it also counts each box apart (average, most, how many more than once) and the lazy lists made and left empty.
  - `StyleEngine.ElementsChanged`, and `RestyledBytes`: what the animator's `Restyled` callback allocated. `ElementsStyled` and `CacheHits` were already there.
- **Baseline confirmed** (three runs, times as their range; bytes are exact and the same in every run):

  | Case | Style | Layout | Paint | Allocated | Of which |
  |---|---|---|---|---|---|
  | First load (cold) | 34.5–38.0 ms | 64.4–70.6 ms | 10.4–11.9 ms | 16.0 MB | style 3.71 MB, layout 7.19 MB, paint 3.66 MB, instances 1.44 MB |
  | Steady frame (instances, record, submit, wait) | — | — | — | 2.03–2.23 ms, 14–18 B | — |
  | Paint-only change on `body` | 4.72–4.78 ms | 0 | 0.74–0.82 ms | 2,417,400 B | all style: 2,849 elements restyled, 58 from the cache |
  | Layout change on `body` | 5.25–5.43 ms | 6.32–6.49 ms | 0.68–0.70 ms | 8,006,772 B | style 2,417,268 B, layout 5,589,504 B |
  | Paint-only change on `section#p4` | 0.48–0.51 ms | 0 | 0.74–0.82 ms | 158,300 B | all style: 178 elements restyled, 2 from the cache |
  | Layout change on `section#p4` | 0.32–0.34 ms | 5.13–5.38 ms | 0.65–0.69 ms | 5,747,608 B | style 158,104 B, layout 5,589,504 B |
  | razortasks: one of 1,000 rows' text, direct API | — | 1.69–1.70 ms (update) | — | 3,739,521 B | all layout; the Razor path 3,763,552 B |

- **Found:**
  - **Paint and instances allocate nothing per change.** Every byte of a paint-only change is style; a layout change adds layout's. The rest (the attribute, the frame) is 0–21 B.
  - **A restyle costs ~850 B per element restyled** (body 849 B, `p4` 889 B), and restyle is by subtree. `section#p4` is a panel of 178 elements, not a leaf, as §1 had it.
  - **The animator is not most of a restyle** (§1.1 corrected). It allocates 392 B per element whose style changed: 1.12 MB of the first load's 3.71 MB of style (30%), but 280–392 B per change, as only the changed element reaches it.
  - **The shared-style cache hits 2%** on the spike page (61 of 2,853 on the first load), whose generated markup gives nearly every element its own random class, so matched rules rarely repeat. Hand-written reference pages hit 6–47% (`01-boxes` 1 of 17, `08-states` 5 of 18, `12-selectors` 25 of 53, `21-lists` 14 of 41). So a restyle's ~850 B is mostly the cascade's misses: the style, its groups and custom properties, and the cache's key. P2 splits it.
  - **A layout change's bytes do not depend on the change** (S51): 5,589,504 B whether on `body` or `p4`. Of it, 38% builds the box tree (6,102 boxes, ~350 B each), 53% lays it out and 9% places it. On razortasks it is 51%, 34% and 15%. §1.1's split was corrected with these numbers.
  - **Flex re-measurement is confirmed.** Of 3,072 block-level boxes, each is laid out 1.76 times per pass on average, 1,214 more than once, one 32 times. 1,694 boxes are measured 2.28 times each, one 24 times. razortasks' list lays each of its 2,005 blocks out once and measures none.
  - **Lazy lists:** 3,806 of the 6,836 fragment, piece and ellipsis lists made stay empty: about 120 KB (2%) as objects. The rest of their share is the arrays of the lists that are used.
  - **White-space boxes are page-dependent:** none on the spike page, 1 in razortasks, but on hand-written pages 8–27 a page, up to as many as the boxes kept.
  - **Unmeasured here:** positioned boxes queued per repeat (neither bench page has any; `04-panel` defers 2), gradients and sticky boxes in paint (none on the spike page).
- **Targets for the later stages** (§2, §8), on `make perf`'s numbers. Bytes are gates; times must not regress past the ranges above:

  | Stage | Target |
  |---|---|
  | P1 | Steady frames 0 B through `UiRenderer`, with gradients, sticky boxes, the window frame and an animation (a test). htmlview's loop at most its 14–18 B (`UiOffscreen`). |
  | P2 | First load's style ≤ 2.5 MB (from 3.71; the animator's 1.12 MB gone). A restyle ≤ 450 B per element restyled (from ~850), bounded by a test. |
  | P3 | A paint-only change on `section#p4` or `body` restyles 1 element and allocates ≤ 16 KB (from 158 KB and 2.42 MB). |
  | P4 | A layout change ≤ 4.5 MB on the spike page (from 5.59 MB), each trim measured on its own. |
  | P5 | A layout change ≤ 5% of today's: ≤ 280 KB on the spike page, ≤ 190 KB for razortasks' row. |
  | P6 | ≤ 1.1 layouts and ≤ 1 measurement per box per pass on the spike page (from 1.76 and 2.28). A layout change on `body` ≤ 5 ms (the U1 budget; 6.3–6.5 ms now). First load not slower. |
  | P7 | 10,000 inserted rows linear: the bench's time per row flat between 1,000 and 10,000. |

- **Checks:** `make test` passes (659, 1 skipped). Only the UI host's reporting changed, nothing a window shows, so no app was run in a window.

**P1 result (done, 2026-11-30).** Every per-frame item of §1.1 but Wayland's pacing (P8) and the scroll range (P6) is fixed, each at the place the review named.

- **The loop's spin (S53, closed).** `Animations.NextFrameMilliseconds` says how long until a frame can show something new: the end of the first delay while everything waits in one, 16 ms after a frame in which no running value changed (`steps()`, a value too slow to move), 0 while a value moves (presentation paces it, as before). `UiHost.PassWait` waits that long, capped by the caret and the idle quarter second. §8's decision is recorded there. A delay's end is rounded up and kept at least a millisecond ahead, so float rounding cannot make a spin either.
- **The window frame** builds its style string only when its rectangle changes.
- **The renderer rebuilds once.** `SetDisplayList` and `SetWindowFrame` only note what changed; `UiRenderer.BuildInstances` (called by `UiPage.Render`, else by the frame's recording) rebuilds each list once, and only the page's when the frame is unchanged, keeping the frame's instances at the start of each list.
- **Paint:** a gradient's stop offsets go through a scratch array of the painter's; a sticky box's offset reads the `ScrollState` directly (`LayoutEngine.StickyOffset(box, scroll)`), with no delegate.
- **Animations:** a transform keyframe whose other end is `none` (implicit or written) expands it once per restyle, cached on the running animation, not each frame. Kept off the per-element record so a restyle allocates no more than before.
- **The 1.1 framebuffers** belong to the target now (`Framebuffers` in the glue): one per swapchain image view, made on first use and destroyed with the views when the swapchain is made anew; the offscreen target keeps one. `IScene.Record` takes it.
- **The surface query** runs when the requested extent changed since the last query, after an out-of-date or suboptimal present (as before), and otherwise at most every 250 ms (`ScreenPresenter.SurfacePollMilliseconds`): the fallback for os.net's display, whose mode change nothing signals, and for a size a platform missed. Every desktop platform reports its size through `UiPlatform.Size` (Wayland's configure, Win32's `WM_SIZE`, X11's ConfigureNotify, Android's surface callback), which `UiScreen.Resize` turns into a requested extent at once.
- **`RefreshStyles`** runs on a repaint only when a style object may have been replaced since the boxes last took theirs: a restyle (`StyleEngine.ElementsStyled`) or the animator swapping a shown style (`Animations.StylesReplaced`). Scroll and caret repaints skip it.
- **`Interaction.PositionAt`** finds the line with a loop, not a capturing `FindIndex` lambda.
- **Tests (§7):**
  - `FrameCostTests.AnAnimatedFrameInAWindowFrameAllocatesNothingOnceWarm`, on lavapipe through Vulkan 1.3 and 1.1: the window frame laid out and rendered, the page updated and its instances rebuilt and recorded, every frame, with gradients, a scrolled sticky header, a transform, a running transition and an animation with an implicit `none` end. 0 B over 60 warm frames. With the gradient's array put back it fails (10,080 B).
  - `FrameCostTests.TheLoopWaitsOutADelayAndAStepThatHoldsRatherThanSpinning`: the host's wait over 3 s of a fake clock, a pass that drew taking 16 ms; with the old wait it never moves the clock (10,000 passes at 0 ms).
  - `AnimationTests`: the wait through a delay, a held step and a moving transition; an implicit `none` endpoint allocating nothing per frame.
  - All of these pass under the validation layer, which reports nothing (and nothing for a window's run).
- **Before and after** (`make perf`, three runs each, `.tmp/perf/…-6b87dc1-dirty.txt`; times as ranges, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | Steady frame (instances, record, submit, wait) | 1.976–2.011 ms, 14–15 B | 1.934–1.944 ms, 0 B |
  | First load | style 34.3–35.4, layout 65.5–68.3, paint 10.5–11.4 ms; 16.0 MB | style 34.0–37.6, layout 64.5–67.2, paint 10.3–10.7 ms; the same bytes |
  | Paint-only change on `body` | style 4.68–4.73, paint 0.77–0.85 ms; 2,417,400 B | style 4.55–4.56, paint 0.67–0.71 ms; 2,417,400 B |
  | Layout change on `body` | layout 6.18–6.46 ms; 8,006,772 B | layout 6.08–6.19 ms; 8,006,772 B |
  | Paint-only change on `section#p4` | paint 0.72–0.78 ms; 158,302–158,304 B | paint 0.70–0.74 ms; 158,280 B |
  | razortasks' row, direct API | 1.71–1.75 ms; 3,739,521 B | 1.68–1.71 ms; 3,739,521 B |

  The steady frame's 14–15 B were `UiOffscreen` making a scene object per frame; it keeps one now. Nothing regressed; the per-change bytes are P2's.
- **In a window** (Wayland, RX 9070 XT, `BLAZOR_NATIVE_METRICS`): htmlview on a page with an opacity animation in `steps(2)` over 4 s (each value held 2 s) and another in a 30 s delay took 100–103% of a core before, allocating about 310–340 MB every 2 s in the spin (18–21 gen-0 collections); after, 1–4% (startup's JIT in the first interval) and 0 KiB per frame. UiDemo opened, drew its opening animation and idled at 0% (2–4% before), allocating 2 KiB per animated frame against 42–79 KiB before. Not tried: resizing, minimising or maximising (nothing here drives the pointer), so the surface query's resize path ran only at startup.
- **Found:**
  - **A gradient with an unpositioned stop before a positioned one threw** (`linear-gradient(red, green, blue 80%)`): the fix-up took the maximum with the unpositioned stop's NaN, which `Math.Max` returns, and ran off the array. Fixed (the largest position given so far), with a test.
  - **Wayland's MAILBOX draws unpaced (W9):** UiDemo's hover transitions (120–400 ms) drew 244–287 frames in one second, before and after P1. Measured for P8.
  - The first frame's "instances" now include the window frame's first build (htmlview in a window: 9 ms of title glyphs), which `SetWindowFrame` did outside the timed span before.
- **Checks:** `make test` passes (665, 1 skipped). The 1.1 path's per-image framebuffers have run off screen only (on lavapipe), as all of the 1.1 path has (W22).

**P2 result (done, 2026-11-30).** Style allocates only what a change makes new, and S52 is fixed. Both targets are met: the first load's style allocates 2.20 MB (target ≤ 2.5 MB), and a restyle 0.65 B per element restyled (target ≤ 450 B).

- **Where a restyle's ~850 B went** (an allocation probe around each step, on the spike page's paint-only change on `body`, 2,564 elements restyled by `StyleEngine` alone): 728 B per element were the new style's groups (the groups array, the `ComputedStyle`, and a new `StyleGroup` for each group the element's own rules touch, which `Share` could match only against the parent's and the initial groups); 60 B `var()` substitution; 41 B the cache key's copy on insert; 36 B list markers; 20 B custom properties. Matching, the cascade and value computation allocated nothing. So the large item was not on the review's list: every restyle rebuilt groups equal to the ones the element already had.
- **S52, reproduced and fixed** (Tech-Debt row removed). `AnimationTests.AChildDeclaringInItsParentsAnimatedGroupFollowsItEveryFrame`: children declaring `text-align` under an animated `color`, and `font-style` and an em margin under an animated `font-size`, kept the first frame's values (at 200 ms the parent's colour was `#003300`, the children's `#000000`); with the cache off it passed. The animator's private groups are marked (`StyleGroup.IsPrivate`, `ComputedStyle.HasPrivateGroups`); a child whose parent's text, font or visual group is private is not cached, and no private group is shared by value. Children that declare nothing in the animated group still take it whole and follow it, as before.
- **Groups and styles reused.** `Share` also takes the element's present style's group and its previous sibling's when equal, and `ComputeValues` returns the present style itself when every group is the same object. A restyle that changes nothing now allocates nothing, and `ComputedStyle.Compare` sees one object. Markers and `::before`/`::after` styles reuse theirs the same way (the marker's was rebuilt on every restyle).
- **The animator** makes its record only when a transition or animation starts (the 392 B per changed element, 1.12 MB of the first load, are gone), with loops in place of the capturing `RemoveAll`, `Find` and `Exists` lambdas.
- **The cascade:** rules carry `HasCustom` and `HasLonghands` beside `HasImportant`, and the passes skip rules that cannot apply. Custom properties are merged in scratch once per element and allocated only when they differ from the parent's and the previous ones (`CustomProperties.With`, which copied both arrays per declaration, is gone). `var()` results are cached by the identities of the declared value and the custom properties, so a hit allocates nothing; the text-keyed parse cache stays behind it. Cache keys copy their rule indices into an arena reset with the cache. `InheritedPartIsInitial` compares slots without building values; an image's ratio hint is made once per restyle, not twice.
- **A resize** restyles only when an `@media` flips or a viewport unit (vw, vh, vmin, vmax) appears anywhere in a sheet or a style attribute, by token (`CssSyntax.HasViewportUnits`), so a custom property's text that a `var()` could bring in counts. `DocumentView.Update` lays out on a resize even when nothing is dirty, which it relied on the restyle for before.
- **Left:** `Animations.Apply` still restyles every child when an animation ends, whether or not an inherited property was animated: that restyle is what corrects a child's `inherit` of a non-inherited animated property, which no frame updates (new Tech-Debt S54, from reading). An image with `width` and `height` attributes allocates its ratio list and that group on each restyle (the list compares by reference). Markers still cascade on every restyle, allocating nothing. Invalidation (P3) and S43's typed cascade are untouched.
- **Tests:**
  - `CascadeTests.ARestyleAllocatesWithinItsBoundPerElementOnTheReferencePages` and `…OnASpikeLikePage`: a warm paint-only change on `body`, with the animator attached, allocates at most 450 B per element restyled. Against the code before P2 all but two of the 23 reference pages failed (478–1,857 B), and the spike-like page (409 elements, own classes, overridden custom properties, markers, `::before`) allocated 823 B.
  - `IncrementalTests.AResizeRestylesOnlyWhatViewportUnitsOrMediaCanChange`: no restyle without viewport units; a restyle, with the new values, for vw in a rule, vh through a custom property, vmax in a keyframe, and vw in a style attribute. The first case failed before.
  - `AnimationTests.AnAnimatedGradientOnAnElementWithoutOneKeepsItsValue` (found below).
- **Before and after** (`make perf`, three runs each, `.tmp/perf/…-e217d48-dirty.txt`; times as ranges, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | First load | style 34.4–34.9 ms; style 3,711,368 B (the animator 1,118,424 B), 61 cache hits | style 34.7–35.5 ms; style 2,201,776 B (the animator 0), 80 hits |
  | Paint-only change on `body` | style 4.60–4.67 ms; 2,417,400–2,417,429 B; 2,849 restyled, 58 hits | style 3.07–3.12 ms; 1,843 B (the style attribute's parse); 78 hits |
  | Layout change on `body` | style 5.17–5.19, layout 6.14–6.25 ms; 8,006,772 B | style 3.09–3.13, layout 4.81–4.96 ms; 5,591,279 B |
  | Paint-only change on `section#p4` | style 0.46–0.49 ms; 158,247–158,280 B; 178 restyled, 2 hits | style 0.076–0.085 ms; 1,824 B; 177 hits |
  | Layout change on `section#p4` | layout 5.17 ms; 5,747,608 B | layout 4.90–5.01 ms; 5,591,264 B |
  | Steady frame, razortasks' row | 1.94–1.95 ms, 0 B; 1.69–1.71 ms, 3,739,521 B | the same bytes; 1.94–1.96 ms, 1.68–1.78 ms |

  The first load's style time is within P0's and P1's ranges (34.0–38.0 ms; it includes JIT). The cache hits more because restyled parents keep their style objects, so their children's keys match earlier entries (177 of 178 under `p4`). Layout's time fell without a change to layout, probably from fewer gen-0 collections now that a change allocates 2.4 MB less (not measured); P6's targets are unchanged. Between runs the first load's layout allocated 7,192,312 or 7,198,504 B, which no earlier run showed and no change here touches.
- **Found:**
  - **An animated gradient on an element without one threw in paint:** the animator's private group copied a null objects array, so the keyframe's gradient was written without its object. Fixed (private groups always have one), with the test above.
  - htmlspike's `ui.style_all` used `SetViewport` to restyle everything; it calls `StyleEngine.RestyleAll` now, which empties the cache, and since P2 reuses the elements' present styles, so it is no longer a cold pass.
- **Checks:** `make test` passes (696, 1 skipped); `make ui-reference-check` matches 23 of 23 pages. UiDemo opened in a window (Wayland), drew its opening animation and idled at 0–1% of a core; a resize was not tried (nothing here drives the pointer), so the resize path ran in tests only.

**P3 result (done, 2026-11-30).** A change restyles what it reaches, not its element's subtree. The target is met: a paint-only change on `section#p4` or `body` restyles 1 element (from 178 and 2,849) and allocates 1,824 B (target ≤ 16 KB); its style takes 0.016–0.022 ms (from 0.074–0.088 and 3.04–3.11).

- **Self-only restyle.** `NodeFlags.SelfStyleDirty` restyles an element alone; `StyleDirty` keeps meaning its subtree. After restyling an element, `StyleEngine.Visit` goes into its children only for what they take from it (`ChildrenAffected`, what the shared-style cache keys on): a changed inherited group (text, font, visual), custom properties or flex-ness restyles every child, each going further only as its own style changed; a change to any other group restyles only children that took a non-inherited value with `inherit` (`ComputedStyle.TakesParentsNonInherited`, set while computing, so a `var()` that substitutes `inherit` counts too). Groups and styles are compared by reference, which P2 made stable. A root whose font size changes restyles everything (rem).
- **Where a change reaches** (`StyleInvalidation`, built with the rule set): for each class, id and attribute some selector tests, and for each compound that tests a state (`StateTest`), the compound's position from the subject: the subject's compound restyles the element alone, an ancestor's its subtree, a sibling's the next sibling or every later one with their subtrees. Inside a functional pseudo-class's argument the argument's own position is composed with the outer one (`.title:is(.card:hover *)` reaches the card's subtree, not its later siblings as before); inside `:nth-child(An+B of S)`, every sibling. A state is invalidated only on an element that can match the compound testing it, the argument's own compound when the argument relates other elements.
- **Attributes:** a class change looks up the classes added and removed, an id change the old and new ids; an attribute no selector tests restyles nothing. The engine's own reads (`EngineReads`): `style` and an image's `width` and `height` restyle the element; generated content's `attr()`, `li[value]`, `ol[start]`, a text area's `rows`, `cols` and `placeholder`, an input's `size` and `placeholder` and a select's `size` lay out, which none of them did before (found below).
- **Pseudo-element rules bucketed:** `::before` and `::after` rules sit in buckets by subject key like the element's own (`RuleBuckets`), not in one list tested against every element restyled.
- **The universal bucket (suspected S2) is not split:** the spike page has no author rule whose subject has no id, class or tag; only the user agent's `[hidden]` and `:focus-visible` are tested on every element.
- **The animator** marks children `SelfStyleDirty`: every child when an inherited value moves or the animation ends, and per frame those taking a non-inherited animated value with `inherit`, which closes S54. A style holding an animated element's private group restyles all its children whenever it is restyled, even as the same object, since the group's values moved in place.
- **The switch:** `StyleEngine.UseNarrowInvalidation` off restyles every change's subtree, as before, for A/B. P2's per-element bound runs with it off.
- **Tests:**
  - `InvalidationTests.ChangesRestyleWhatAFullRestyleWouldOnTheReferencePages` (23 pages) and `…OnASyntheticPage`: on every element in turn, each state set and cleared, each class, id and attribute the sheets test added and removed, an untested attribute, and style attributes changing inherited and non-inherited values, custom properties, flex-ness, the font size and `display: none`; after each change, the incremental restyle's styles (own, `::before`, `::after`, marker) equal `RestyleAll`'s. The synthetic page has descendant, child, `+` and `~` combinators, `+ … +` chains, `:is()` over several compounds, `:not()`, `:nth-child(… of S)`, `:disabled`, `:any-link`, `inherit` of non-inherited properties, `var()` under overridden custom properties, `em` and `rem`, a flex parent, and `::before`/`::after` with `attr()`. With the restyle of children taking non-inherited values left out, or an argument's ancestor position composed as its outer one, they fail. The synthetic page restyles 38% fewer elements than with the switch off over the same changes (10,211 against 16,469), most of whose names it tests in ancestor or sibling positions.
  - `InvalidationTests.ASubjectOnlyChangeRestylesOneElementAndAnUntestedAttributeNone`, `InteractionTests.AStateChangeRestylesOnlyWhatASelectorCanNowMatch` (a `.box:hover` restyles the box, not its children), `CascadeTests.GroupsAreSharedAndRestylingFollowsTheDirtyFlags` (an untested attribute restyles nothing), `CascadeTests.APaintOnlyChangeOnBodyRestylesBodyAloneOnTheReferencePages` and `…ARestyleAllocatesWithinItsBoundsOnASpikeLikePage` (1 element, ≤ 16 KB).
  - `IncrementalTests.AnAttributeLayoutReadsLaysOutAgain`, `InvalidationTests.ATextChangeThatEmptiesAnElementRestylesWhatEmptyMatches`, `AnimationTests.AChildInheritingANonInheritedAnimatedPropertyFollowsItEveryFrame` (S54) and `…AGrandchildDeclaringInItsAncestorsAnimatedGroupFollowsItEveryFrame`: each failed before its fix.
- **Before and after** (`make perf`, three runs each, `.tmp/perf/…-da9d8ed-dirty.txt`; times as ranges, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | First load | style 34.7–35.8 ms; 2,201,776 B | style 35.4–37.2 ms; 2,201,752 B |
  | Paint-only change on `body` | style 3.04–3.11 ms; 2,849 restyled, 78 from the cache; 1,843 B | style 0.016–0.018 ms; 1 restyled; 1,824 B |
  | Layout change on `body` | style 3.05–3.10, layout 4.92–5.07 ms; 5,591,279 B | style 0.011–0.013, layout 4.85–4.94 ms; 5,591,264 B |
  | Paint-only change on `section#p4` | style 0.074–0.088 ms; 178 restyled, 177 from the cache; 1,824 B | style 0.018–0.022 ms; 1 restyled; 1,824 B |
  | A click handler's change (update) | `body` 3.74–3.85 ms, `p4` 0.95–0.98 ms | `body` 0.82–0.84 ms, `p4` 0.81–0.83 ms |
  | razortasks' row, direct API | 1.67–1.72 ms; 3,739,521 B | 1.70–1.74 ms; the same bytes |

  The first load's style is within P0–P2's ranges (34.0–38.0 ms) but at their top. A full restyle is unchanged in one session, A/B against the previous commit's build (htmlspike `4 25 style`, three runs each): `ui.style_all` warm 2.925–2.955 against 2.938–2.966 ms at best, cold 32.4–33.8 against 33.2–34.2 ms; `ui.restyle_subtree` (a class an ancestor's compound tests: its 178-element subtree, as before) 0.053–0.054 against 0.054–0.056 ms warm, and 0.45 against 0.82–0.92 ms on its first call, which compiles the invalidation path.
- **Found:**
  - **Class and attribute changes did not reach siblings:** `SetAttribute` marked its element's subtree only, so `.tip.on + .note` missed the note when `on` changed. A state in the third compound of `.a + .b + .c` marked only the next sibling, and a state inside `:nth-child(… of S)` none of the siblings it counts. Found by reading; fixed by the positions above, and covered by the A/B tests.
  - **Attributes layout reads changed nothing:** a change of a generated `attr()`'s attribute, `ol[start]` or `textarea[rows]` restyled the element to the same style and laid nothing out.
  - **`:empty` did not follow text:** a text node's data emptied or filled, or a text inserted or removed, did not restyle what `:empty` matches (and an element's change of emptiness did not reach its siblings for `:empty + …`).
  - S54 confirmed by its test before the fix.
- **Left:** inserting or removing a child still restyles the parent's whole subtree when any selector is structural; a change tested in an ancestor's compound restyles the whole subtree, not only the elements a selector names below it (invalidation sets by descendant compound, as Blink's); S43's typed cascade.
- **Checks:** `make test` passes (748, 1 skipped); `make ui-reference-check` matches 23 of 23 pages. UiDemo opened in a window (Wayland), drew its opening animation (style 0.01 ms per frame) and idled at 0% of a core; hover in a window was not tried (nothing here drives the pointer), so the narrowed hover ran in tests only (`InteractionTests`).

**P4 result (done, 2026-11-30).** Layout allocates less than half of what it did, against the same page and the same full pass. The target is met: a layout change on the spike page allocates 2,438,992 B (target ≤ 4.5 MB, from 5,589,504 B), and razortasks' row 2,482,840 B (from 3,739,521 B). What is left is the box tree itself, P5's.

- **How the trims were found:** each allocating type's share of a layout change, sampled with the runtime's allocation events (Engineering-Notes.md, "Measuring"), then each trim measured alone, in the order made, by exact bytes on the spike page's layout change:

  | Trim | Spike page, per change | Other pages |
  |---|---|---|
  | Lazy fragment, piece and ellipsis lists stay null: layout clears them only if made, readers get spans | −121,792 B | razortasks −128,000 B (4,000 empty lists) |
  | One array of page-coordinate fragments, a range per text node, reused each pass | −506,240 B (placing 0 B) | razortasks −560,000 B (placing 0 B) |
  | The container's text in a char buffer, not a string per inline layout or measurement | −382,976 B | — |
  | Glyph arrays cached by font, size and run text; items and fragments slice them | −1,461,856 B (whole runs −1,372,304 B, then runs of several items −89,552 B) | — |
  | Flex items and lines as stacks reused at every nesting level | −334,152 B | — |
  | The box tree builder's child and run lists, one per depth, kept with the engine | −343,496 B | — |
  | Text measured apart (markers, options, `ch`) through one scratch list | 0 | a 1,000-item ordered list −154,024 B |
  | Markers numbered by a running count; markers' and generated content's text nodes kept on the element while their text is the same | 0 | the same list −483,056 B |
  | `break-all` and `anywhere` merging breaks into a scratch list | 0 (not measured: neither bench page breaks so) | — |

  The 1,000-item list (`ol start`, `upper-roman`, `::before` with `attr()`) went from 4,975,296 to 2,801,448 B per layout, and from about 4.6 to 2.3–2.8 ms in one process: its numbering walked back over the previous items for each item.
- **Not done, measured:**
  - White-space-only text tested before a box is made: none on either bench page; 8–27 boxes (2–7 KB) on hand-written pages. Deciding it before the box needs the builder's run logic ahead of time; P5's recycling takes those boxes with every other.
  - Lazy child lists: about 200 KB of the spike page's change are `List<LayoutBox>` objects, one per box, used or not. P5 recycles them with their boxes, so making them lazy now would be undone; the public `Children` list would also have to change type.
  - Sizing child lists exactly: no effect (most boxes are adopted one at a time).
- **What remains** on the spike page's change (2.44 MB) is all P5's: the 6,102 boxes (about 1.36 MB), their child lists and arrays, and the fragment and piece lists of the boxes that have them.
- **Correctness:** layout's results are the same: `make test` and the Chromium references are unchanged. What layout now keeps across passes is written down in Engineering-Notes.md (code gotchas): cached glyph arrays are never written (an item with letter- or word-spacing copies its glyphs), a fragment's clusters are relative to its first glyph, `FragmentsOf` is valid until the next layout, generated text nodes are checked on every pass.
- **Tests:**
  - `LayoutTests.ALayoutChangeOnTheSpikePageAllocatesWithinItsBound`: the spike's page (`Corpus.cs` linked into the tests), a warm layout change on `body` allocates at most 2.7 MB in layout. Before P4 it allocated 5,589,504 B.
  - `IncrementalTests.ReusedTextGlyphsAndScratchMatchAFullPassAfterEachChange`: an ordered list with `start`, `value`, `attr()` in `::before`, a counter style, a letter-spaced span inside a run, nested flex rows and columns; after each of nine changes (attributes, an item inserted and removed, a text edit, a flex item hidden and shown in another size) the view equals a fresh one given every change so far. With the marker's cache keyed without its number it fails.
- **Before and after** (`make perf`, three runs each: after `.tmp/perf/…-dbb526e-dirty.txt` from 13:28 on, before `…-131625-dbb526e-dirty.txt` and two runs of a clean worktree of the previous commit, `…-dbb526e.txt`, interleaved with the after runs; times as ranges, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | First load | layout 63.7–69.0 ms; layout 7,192,312 B | layout 58.8–61.0 ms; layout 4,791,096 B |
  | Layout change on `body` | layout 4.97–5.18 ms; 5,591,264 B (box tree 2,129,608, flow 2,953,656, placing 506,240) | layout 3.17–3.31 ms; 2,440,752 B (box tree 1,786,112, flow 652,880, placing 0) |
  | Layout change on `section#p4` | layout 5.00–5.12 ms; 5,591,264 B | layout 3.24–3.33 ms; 2,440,752 B |
  | razortasks' row, direct API | 1.70–1.71 ms; 3,739,521 B (box tree 1,892,560, flow 1,286,961, placing 560,000) | 1.54–1.57 ms; 2,482,840 B (box tree 1,682,840, flow 800,000, placing 0) |
  | razortasks' row, Razor | 3,763,552 B | 2,506,968 B |
  | Paint-only changes, steady frame | 1,824 B; 0 B | the same |

  Layout's time fell with its bytes: a run laid out again (every pass, and each time a flex item is measured or laid out) now takes its glyphs from the cache without shaping, and fewer gen-0 collections run. A layout change on `body` is within the U1 budget (5 ms) that P6 targets, though P6's layouts and measurements per box are unchanged (1.76 and 2.28).
- **Checks:** `make test` passes (750, 1 skipped); `make ui-reference-check` matches 23 of 23 pages. Only layout and the readers of its lists changed, not the host, so no app was run in a window.

**P5 result (done, 2026-11-30).** Layout recycles the box tree, and a layout change allocates nothing once warm. Both targets are met: a layout change on the spike page allocates 0 B in layout (target ≤ 280 KB, from 2,438,992 B), and razortasks' row change 0 B through the direct API (target ≤ 190 KB, from 2,482,840 B).

- **The pool** (`BoxTreeBuilder.Rent`): every box made so far, rented again in the order the build asks for them; §8 records why one pool in build order rather than reuse by node. A tree of the previous one's shape gets each box back in the same place, so its child, fragment, piece and ellipsis lists, emptied with their capacity, fit and grow no array. A reshaped tree shifts boxes between places; their lists grow where a place needs more than the box had, and then hold: inserting a row near the top of a 1,000-row list allocated 4,648 B in layout the first time and 0 after, inserts and removes alternating. A tree that shrinks below a quarter of the pool gives back what lies beyond twice its size.
- **One reset path** (`LayoutBox.Reset`), which the constructor also takes: every field as a new box has it, whatever set it last. The fields set only on some paths (`CollapsesThrough`, `RelativeX`/`RelativeY`, `LastBaseline`, `StaticX`/`StaticY`, `StickyX`/`StickyY`, `HiddenByEllipsis`, `InlineContent`, the collapsed margins, the image and control fields, `PaintFlags`) are reset with the rest; `Element` and `Text` are set there only.
- **Holders across passes:** the painter dropped its canvas source and open select list after each paint. Everything else that reaches a box looks it up again when it needs one: `DocumentView.TryGetClientRect`, `ScrollState` (scrollers, ranges, the clamp after a layout), `Interaction`'s caret placing, client sizes and scrolling into view, the X3 calls in `UiElements`, and the select list, caret, selection, focus, hover and hit testing, which hold elements and display-list regions, not boxes. Layout's own scratch (flex items, inline items, the deferred queue, the per-box counters) is emptied or overwritten each pass. `LayoutEngine.Root`, `BoxFor` and `LayoutBox` document that a box is valid until the next layout.
- **A form control's text node** is kept on its element while its text is the same (`GeneratedText.Control`), as P4 kept generated content's; it was a new node per control per layout.
- **Poisoning** (`LayoutEngine.PoisonRecycledBoxes`, or `BLAZOR_NATIVE_POISON_BOXES=1` for every engine): each layout fills the previous tree's boxes with garbage (null styles, a styleless parent and child, impossible geometry, filled lists) and builds from the boxes released a layout before, so a field the reset misses, or a box kept across a layout, shows. The whole suite passes with it on. With `CollapsesThrough`'s reset left out, 3 tests fail with it off (the reset's own, the reshaping on one reference page, the poisoned synthetic case) and 32 with it on (the reshaping on all 23 pages, P4's and P3's incremental cases, five UiDemo tests).
- **Tests:**
  - `BoxRecyclingTests.ResetLeavesEveryFieldAsANewBoxHasIt`: each field, found by reflection, set away from a new box's value, every list made and filled; after `Reset` it is a new box's. A field added and not reset fails it, as does `CollapsesThrough` left out. `…ATreeOfTheSameShapeIsBuiltFromTheSameBoxes`, `…APoisonedBoxKeptAcrossALayoutShowsIt`.
  - The full-pass oracle compares box trees (`BoxTreeDump`: every field of every box by reflection, elements by path, fragments, pieces and ellipses with their glyphs, markers and generated text) beside the display list, in every `IncrementalTests` case.
  - `IncrementalTests.RecycledBoxesMatchAFullPassAfterEachChange`, poisoned and not: 29 changes in a row (a text edit, list items inserted and removed, `upper-roman`, `display` through none, block, flex and inline-block, generated `attr()`, an ellipsis widened and narrowed, an image hidden and shown, a text field's, select's and text area's values, an input inserted, sticky and absolute offsets, a relative box hidden and made flex, items appended and a list emptied, a flex row's children changed and the row made a block), each against a fresh view given every change so far. `…TreeReshapingChangesOnTheReferencePagesMatchAFullPass`: on the 23 reference pages, `display` toggled through the four values on every other target, children removed and inserted, text edited.
  - `LayoutTests.ALayoutChangeOnTheSpikePageAllocatesWithinItsBound` tightened to 280 KB; `…ARowChangeInAThousandRowListAllocatesWithinItsBound` new, at 190 KB (the bench's markup, direct API, the whole update).
- **Before and after** (`make perf`, three runs each, `.tmp/perf/…-bda1921-dirty.txt`: before 13:34, after 13:41; times as ranges, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | First load | layout 59.9–65.3 ms; layout 4,791,096 B (box tree 1,787,552) | layout 59.5–67.2 ms; layout 4,922,424 B (box tree 1,918,880) |
  | Layout change on `body` | layout 3.30–3.55 ms; 2,440,752 B (layout 2,438,992: box tree 1,786,112, flow 652,880) | layout 2.85–2.87 ms; 1,760 B (layout 0) |
  | Layout change on `section#p4` | layout 3.22–3.27 ms; 2,440,752 B | layout 2.81–2.97 ms; 1,760 B (layout 0) |
  | razortasks' row, direct API | 1.53–1.55 ms; 2,482,840 B | 1.39–1.45 ms; 0 B |
  | razortasks' row, Razor | 2,506,968 B | 24,128 B (the renderer's diff and edits) |
  | Paint-only changes, steady frame | 1,824 B; 0 B, 1.95–2.09 ms | the same bytes; 1.95–2.04 ms |

  The first load allocates 131,328 B more: the pool's list of 6,102 boxes, grown by doubling. A layout change's 1,760 B left are the style attribute's parse. Layout's time fell 0.4–0.6 ms with its bytes (fewer collections, warm boxes); P6's layouts and measurements per box are unchanged (1.76 and 2.28).
- **Left:** a layout is still a full pass (S51's time half, option A); the pool keeps up to twice the largest recent tree.
- **Checks:** `make test` passes (779, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 23 of 23 pages. Only layout and the painter changed, not the host or the framework, so no app was run in a window.

**P6 result (done, 2026-11-30).** Each box's work is done once a pass. Every target is met: on the spike page each box's content is laid out 1.01 times per pass (target ≤ 1.1, from 1.76; at most twice, from 32) and measured 1.00 times (target ≤ 1, from 2.28; at most once, from 24); a layout change on `body` takes 1.95–1.99 ms (target ≤ 5 ms, from 2.82–2.95 after P5); the first load's layout takes 51.6–53.0 ms (from 59.1–63.5).

- **Measurement made pure, then memoised.** `OuterIntrinsicWidths` wrote the box model it measured with (percentages of 0) into the box; it resolves margins, borders and padding into locals now. With that write left in, the memoised pass differs from an unmemoised one (a column item measured after its layout, then laid out again at the same width, kept its inline-block's margins at 0). `IntrinsicContentWidths` then keeps its result on the box, stamped with the pass (`LayoutBox.Memo`, a `LayoutMemo`), and measures once.
- **A content layout repeated under the same constraints is skipped** (`BlockLayout.LayoutContent`). The key is the content width, the definite height as the content sees it, and the content box's offsets and bottom edge (padding percentages can move them under the same width). Inline content and replaced boxes see no definite height; block children see it only when one of them has a percentage height, min- or max-height or relative offset, or the box a percentage min-height; flex content always does. So a flex item stretched to its line, or a column item laid out once to measure and again at its main size, lays its content out once. A skip leaves the subtree as the last layout left it: nothing but a box's own content layout writes into its descendants, and measuring writes nothing. What the content layout left on the box itself is put back: the content height, the margins of children collapsing through its top and bottom (`LayoutChildren` returns them now rather than writing them), whether it collapses through. Only the last constraints are kept, so a different repeat in between makes the next one a real layout (since S59, below, a flex item's sizing layout has a slot of its own).
- **Out-of-flow boxes are queued once a pass** (`PositionedLayout.Defer`), with the static position the last of their parent's layouts gave them; they were laid out once per queueing, with the same result each time.
- **The switch:** `LayoutEngine.UseMemoisation` off measures, lays out and queues as before, for A/B and tests. In one process on the spike page (a throwaway probe in `.tmp/`, 100 passes a round): 1.65–1.81 ms on, 2.45–2.74 ms off.
- **Line breaking is linear.** It summed every item of the container for each candidate break (`Width`), found an inline box's opening by a scan (`OpensAt`), and a position's item by another (`ItemAt`, per space skipped), so a paragraph's breaking was quadratic in its spans. Measured first, on generated rich text (4,000 spans of plain and `b`, `i`, `a`, `em`, `code` and 15 px text, in paragraphs of 5 to 1,000 spans, 900 px wide): 0.77 µs per span at 5 spans a paragraph, 2.55 at 80, 7.9 at 320, 23.9 at 1,000. Now a cursor follows the line's first item, a running width from the line's start sums the items each candidate passes (`WidthTo`), and a close knows where its box opened: 0.57–0.61 µs per span at every size (80 spans a paragraph: 10.2 to 2.27 ms a pass). Each item's share is rounded alone, as before, so the sum is the same exactly (§6).
- **`ITextPort`:** measured and decided (§8): it stays an interface; its lookups are cached in `InlineLayout`.
- **The scroll range** is worked out once a layout and kept on the box (`LayoutEngine.ScrollRange`); painting a hovered root, wheel steps and thumb drags walked the whole tree each time. `ScrollState.Clamp` reuses a list rather than copying the offsets' keys after each layout.
- **Tests:**
  - `LayoutTests.OnTheSpikePageEachBoxIsLaidOutAboutOnceAndMeasuredOnce`: per-box counts at the targets; unmemoised, P0's counts exactly (5,413 layouts of 3,072 boxes, 3,854 measurements of 1,694), and the two box trees equal.
  - `IncrementalTests.MemoisedLayoutMatchesAnUnmemoisedPassOnTheReferencePages` (23 pages, as given and after each of P5's reshaping changes) and `…OnNestedFlex` (rows and columns three deep, stretch, fit-content columns, percentage heights and offsets under a stretched height, margins collapsing through, positioned boxes in repeated items, an ellipsis, markers, inline-blocks; nine changes): the display list and every box field equal. With the measurement's write put back, with block children always taken as blind to the height, or without the collapsed margins put back on a skip, the nested case fails.
  - `LayoutTests.AnAbsolutelyPositionedBoxInRepeatedFlexItemsIsQueuedOnce`.
  - `LayoutTests.RichTextBreaksAsTheSnapshotHasIt`: rich text (inline boxes with edges, empty ones, spaces before their ends, fonts, spacing, inline-blocks, forced breaks, an indent, `break-word` and `anywhere` cuts, an ellipsis) at 27 widths against `snapshots/rich-text.lines.txt`, written by the breaker before P6. With a text item ending at a candidate counted as done before it (its trailing spaces not trimmed), it fails.
- **Before and after** (`make perf`, three runs each, `.tmp/perf/…-e54903f-dirty.txt`: before 13:45, after 14:05; times as ranges, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | First load | layout 59.1–63.5 ms; layout 4,922,424 B (box tree 1,918,880); 5,413 layouts, 3,854 measurements | layout 51.6–53.0 ms; layout 5,411,704 B (box tree 2,407,040); 3,110 layouts, 1,694 measurements |
  | Layout change on `body` | layout 2.82–2.95 ms; 1,760 B; per box 1.76 layouts (at most 32), 2.28 measurements (at most 24) | layout 1.95–1.99 ms; 1,760 B; per box 1.01 (at most 2), 1.00 (at most 1) |
  | Layout change on `section#p4` | layout 2.85–3.66 ms | layout 1.91–2.00 ms |
  | razortasks' row, direct API | 1.40–1.43 ms; 0 B | 1.26–1.31 ms; 0 B |
  | Paint-only changes, steady frame | 1,824 B; 0 B, 1.97–2.17 ms | the same bytes; 1.94–2.00 ms |

  The first load allocates 489,280 B more: the memo, 80 B on each of 6,102 boxes (488,160 B), and the font caches. razortasks' list has no flex and no measurements; its gain is the port's lookups and breaking.
- **Found:**
  - **Line breaking was quadratic** in a paragraph's spans (above): a 1,000-span paragraph took 24 µs a span.
  - **An absolutely positioned box resolves its percentage width, margins and padding against the width between its insets,** not its containing block's: `PositionedLayout` computes the box model against the block, then `BlockLayout.Layout` again against what the insets leave (Tech-Debt S55: found by reading, reproduced in the engine, 180 px for a CSS 200).
- **Left:** a layout is still a full pass (S51, option A). A flex container laid out under another definite height (a stretched row, a column given its main size) lays its items out again, as it must: 38 boxes on the spike page. Nested, each level doubled the layouts under it, until S59 (below).
- **Checks:** `make test` passes (806, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 23 of 23 pages. No host or framework file changed; as the scroll range moved, UiDemo was opened in a window (Wayland) and drew its opening animation, idling at 0–1% of a core. Scrolling, hover and thumb drags were not tried by hand (nothing here drives the pointer); `ScrollTests` and `UiDemoTests` cover them.

**P7 result (done, 2026-11-30).** `DomRenderer`'s edits cost the same per row at 1,000 and 10,000 rows. The target is met: with the collector's pauses taken out, appending, prepending, shuffling by key and removing cost per row at 10,000 what they cost at 1,000 or less, through Razor with rows as elements and as a component each, but for removing component rows (15% more; table below). Before, a keyed shuffle and a removal cost 4× as much per row at 10,000, and appending elements 2.4×.

- **The bench** (`razortasks --bench`, after the row change; `make perf` runs it): on a fresh page, n rows appended to an empty keyed list, n more prepended, all 2n put in a random order by key, then all removed; through Razor with rows as `<li>` elements, Razor with a component a row (whose static `<span>` comes as a markup frame), and the direct API. Each step's edits (Razor: render, diff and DOM edits) and the update after them, per row, the median of three rounds, with the collector's pauses inside the edits and the bytes. It adds about 8 s to `make perf`.
- **Quadratic before, found by it:**
  - `NextDom` found the inserted node's index by `IndexOf`, so appending n rows walked n²/2 siblings; for a row component also its parent's index among the list, and then every following sibling component, still empty while the batch's earlier diff has inserted them and their own diffs have not yet rendered.
  - Removal and a permutation's detach were `List.Remove` by value.
  - A run of insertions at the start or removals at one index moved the rest of the list once per row.
  - A component row with static HTML parsed its markup again for every row: about 4 µs and 600 B a row more than the copy that replaces it.
- **Now:**
  - Inserts pass their index down. A node's index among its parent's is kept as a hint (`Logical.Index`), checked on use and renumbered all at once when stale (`IndexIn`).
  - Where a node goes is looked for behind first: the nearest earlier DOM node, when in the DOM, gives its `NextSibling`, so the empty components ahead are not walked; else ahead, as before. That needs every DOM node in the DOM to be in logical order, so everything put back is attached last first (Engineering-Notes.md, code gotchas).
  - Consecutive insertions are built apart and inserted as one range (`InsertRun`); removals at one index are one `RemoveRange`. A permutation captures its nodes, writes them to their new indices and attaches them from the last.
  - Logical nodes make their child list on first use, sized from the element's child frames; text nodes have none.
  - Event listeners are a method of the binding, not a closure; `@on…:preventDefault` and `:stopPropagation` look their binding up by span, without a substring.
  - Markup frames are parsed once per text and copied for each use, the cache emptied at 256 texts (a `MarkupString` made at run time need not repeat).
- **Engine side, checked:** `InsertBefore`, `AppendChild` and `RemoveChild` are linked-list operations; the checks they make walk the ancestors and the parent's first children up to the first element or non-empty text (`IsEmpty`), so they do not grow with the list. The direct API's edits do not grow (0.18 µs a row at 1,000, 0.05 at 10,000). The update after an edit is a full pass over all rows (P5, P6): per row of the list it is flat, so per row inserted it doubles when prepending n rows to n.
- **Before and after** (`make perf`, three runs each, alternated in one session, `.tmp/perf/20261130-1422…–1424…-2d20065-dirty.txt`; µs per row, ranges of the medians; "−GC" takes the collector's pauses inside the edits out):

  | Edits, per row | Before, 1,000 | Before, 10,000 | After, 1,000 | After, 10,000 |
  |---|---|---|---|---|
  | Razor elements: append | 1.11–1.13 | 2.69–2.74 | 0.53–0.57 | 1.25–1.45 (−GC 0.42–0.57) |
  | prepend | 1.28–1.39 | 4.32–4.38 (−GC 3.6) | 0.69–0.70 | 0.62–0.67 |
  | keyed shuffle | 1.83–1.84 | 7.19–7.51 | 0.62–0.63 | 0.63–0.68 |
  | remove all | 0.23–0.24 | 0.95–0.97 | 0.10 | 0.12–0.13 |
  | Razor, a component a row: append | 9.31–9.50 | 10.84–11.45 (−GC 8.7–9.3) | 2.23–2.39 | 4.01–4.26 (−GC 1.98–2.19) |
  | prepend | 9.67–9.81 | 11.13–11.47 (−GC 9.5–9.8) | 7.61–8.02 (−GC 2.9–3.1) | 2.56–2.73 (−GC 0.88–0.95) |
  | keyed shuffle | 1.90–2.04 | 7.15–7.27 | 0.65–0.68 | 0.38–0.41 |
  | remove all | 0.81–0.86 | 1.64–1.68 | 0.63–0.68 | 0.74–0.76 |

  Bytes per row: elements 756 to 708 B; a component row 3,693 to 3,006 B at 1,000 and 4,307 to 3,619 B at 10,000, the rest Blazor's own (component state and its render tree builders). A component row's 1,000-row prepend paid a gen-2 collection in every run (4.6–4.9 µs a row). razortasks' row change is unchanged: Razor 0.058 against 0.060–0.061 ms, 24,216 B; its update 1.27–1.30 against 1.30–1.31 ms.
- **Tests:** `ListEditTests.InsertsRemovalsAndKeyedMovesInALongListKeepTheDomInTheComponentsOrder`, for rows as elements, as components, and as components rendering two rows: in a 1,500-row keyed list between static markup, rows inserted at the start, middle and end, removed there, reversed, swapped, moved, shuffled; every third component rendering nothing, rows inserted after those, half shown again in place after inserts before them, a part reversed across them; three rounds of random removals, inserts and partial shuffles; emptied and filled again. After each, the list's DOM equals what the direct API builds from the component's order. `…AKeyedMoveKeepsTheRowsElementsAndTheirHandlers`: after a shuffle every row is the same element, and a click reaches the moved row's handler. They pass on the previous renderer too; without the in-DOM check behind, or with the index hint trusted unchecked, they fail.
- **Left:** removing component rows costs 15% more per row at 10,000 (0.74–0.76 against 0.63–0.68 µs), not traced further (Blazor disposes each component in the same batch); a component row costs about 3 KB and 2 µs in Blazor itself, and at 10,000 rows the collector's pauses are up to half the edits' time.
- **Checks:** `make test` passes (810, 1 skipped). In a window (Wayland): RazorTasks and RazorSettings rendered and presented their first frame, and UiDemo drew its opening animation (24 frames in 4 s); no input was driven by hand, so events went through the renderer only in `RazorTests` and `ListEditTests`.

**P8 result (done, 2026-11-30).** Wayland paces frames by the display's frame callbacks. In a window on this session's 120 Hz output, animations and transitions draw 120 frames a second, one per refresh; a minimised window draws 10, and its loop keeps running.

- **Measured first** (`BLAZOR_NATIVE_METRICS=2`; the compositor is Mutter, the window on its 120 Hz output, the other output 60 Hz; Engineering-Notes.md, This machine). Under MAILBOX nothing tied frames to the display:
  - htmlview on a page spinning and pulsing for ever drew 88–93 frames a second, at whatever times the loop woke (the swapchain's buffer releases woke it about 2.7 times a frame), so not one per refresh;
  - a 400 ms transition toggled every second (a throwaway host in `.tmp/`, Engineering-Notes.md, Measuring) drew about 110 frames a second while it ran;
  - a minimised window went on drawing 86–92 frames a second, all of them unseen;
  - P1 had UiDemo's hover transitions at 244–287 a second, each pointer move waking the loop and drawing.

  So it drew more than the display shows wherever input or a 60 Hz output set the pace, and out of step with it elsewhere: worth pacing.
- **The mechanism** (§8): MAILBOX stays, so the present never blocks. The platform seam gains `UiPlatform.FrameWaitMilliseconds`, `Presenting()` and `Presented(shown)`, which do nothing by default, so Win32, X11, Android and os.net keep their pacing. `WaylandPlatform.Presenting` sends `wl_surface.frame` just before the host presents: Mesa's WSI commits the surface inside vkQueuePresentKHR, so the request rides on that commit (Engineering-Notes.md, Platforms, from Mesa 26.2.6's source). `FramePacer`, in the seam, holds the state: after a present the next frame waits for the callback, or 100 ms after the present without it (`FallbackMilliseconds`); one request is outstanding at a time, so a hidden window holds one, not one a frame; a present that found the swapchain out of date has not committed and waits for nothing (`UiScreen.LastShown`). The host's loop waits for the larger of its own wait and the display's (`UiHost.PassWait`), the callback ending the poll early, and while the display has not taken the last frame it takes input but draws nothing and runs no frame callbacks (`page.BeforeFrame`), so a component's frame callback that changes the page is paced by the display too, not by the 16 ms wait (W23).
- **Input times (W7, Wayland's half):** pointer, wheel and key events are dated by their own time, mapped to `Stopwatch` ticks (`WaylandKeys.TimestampOf`), so input to presented counts the compositor's delivery. Mutter's frame callback times read 0–1 ms from `Stopwatch` (CLOCK_MONOTONIC), the clock its input events carry; a time ahead or over a second old is taken as another clock's and the dispatch time used.
- **Before and after, in a window:**

  | Case | Before (MAILBOX alone) | After |
  |---|---|---|
  | htmlview, a spinning and pulsing page (A/B: HEAD's build in a worktree) | 177–186 frames per 2 s; CPU 2% of a core | 240 per 2 s every interval; CPU 2% |
  | Rotation, in the host directly | 76–98 frames a second, 200–257 passes of the loop; CPU 2% | 118–120 frames, as many passes; gaps median 8.3 ms; CPU 1–2% |
  | A 400 ms transition each second | 36–49 frames a second, about 110 a second while it runs; CPU 2–3% | 48–61 a second, gaps median 8.3 ms; CPU 1% |
  | Minimised (`xdg_toplevel.set_minimized` from the page) | 86–92 frames a second | callbacks stop 0.4 s after (Mutter's animation); then 10 frames a second, gaps 99–101 ms, the loop running; CPU 1% |
  | Maximised, then restored (`set_maximized`, `unset_maximized`) | — | laid out at 1920×1041 and back at 628×428, 120 frames a second throughout |
  | UiDemo's opening (a 180 ms animation), then idle | 29 frames in the first second; idle 0–1% | 18 frames; idle 0–1% |

  CPU is no lower for an animation already under the rate, whose frames cost 0.05–0.15 ms; what pacing saves is frames over the rate: a minimised window's (87 to 10 a second) and input's. Once a second the transition's first two frames came 0.4–0.5 ms apart: after an idle spell Mutter answers the first frame at once.
- **Tests:**
  - `PacingTests.AFrameWaitsForItsSignalOrTheFallbackAndAsksForOneSignalAtATime`: the pacer's states, the fallback, the outstanding request reused, a present not shown.
  - `…AnAnimationDrawsAtTheDisplaysRateAndAtTheFallbackWhileHidden` and `…InputChangingThePageEveryPassIsTakenAtOnceAndDrawnAtTheDisplaysRate`: the host's wait and its "no frame while the display waits" on a fake clock, a frame costing 1 ms, a 120 Hz display signalling at the vertical blank after each frame, hidden for the last of 3 s; an animation, and a pointer changing a hover style every 2 ms. 230–242 frames in the 2 s shown, 9–11 in the hidden second, no pass waiting past the fallback, all 1,500 moves taken. Unpaced, the same loop draws over 3–4 times as many; with the display's wait left out of `PassWait` it never moves the clock.
  - `…WaylandEventTimesBecomeStopwatchTicksAcrossTheWrapAndElseTheDispatchTime`.
- **Not tried:** input-driven frames by hand (nothing here drives the pointer: `PacingTests` only), a window on another workspace or covered by another, the 60 Hz output, other compositors. A hidden window still draws its 10 frames a second; xdg-shell 6's `suspended` state could stop them (W9). A component frame callback that changes nothing still waits 16 ms, there being no frame to pace by (W23).
- **Checks:** `make test` passes (814, 1 skipped). `make perf` is unaffected off screen (`.tmp/perf/20261130-144154-b16c6d9-dirty.txt`): steady frame 1.948 ms, 0 B; the changes' bytes the same; razortasks' row 1.26 ms, 0 B. `2-platforms/wayland/tools/wayland-info.cs` lists the compositor's globals and outputs.

**P9 result (done, 2026-11-30).** A release build's cold first frame takes less than half as long as before, by ReadyToRun with the framework's generics compiled in, and by the startup check probing Vulkan while the page loads. The target, set from the measurement as the cold first frame of a release build halved, is met: htmlview on the spike page 111–121 ms (from 272–297; target ≤ 140), UiDemo in a window 96–107 ms (from 255–265; target ≤ 130). Under the JIT alone (`make window`, os.net's guest) htmlview is unchanged and UiDemo takes 221–230 ms.

- **The split** (`UiStartup`: each app prints `startup: first frame N ms after the process started: phase ms (JIT ms), …` with the first frame; a phase's JIT is the app thread's compiling inside it). Before, five runs of each, cold, Release:

  | Phase | htmlview, spike page, off screen on lavapipe | UiDemo, a window on RADV |
  |---|---|---|
  | Runtime: process start to `Main` | 11–22 ms | 15–21 ms |
  | Fonts (`TextPort.Load`) | 15 (JIT 6) | 14 (JIT 6) |
  | Page: markup, user-agent and author sheets, style and layout engines | 45–47 (JIT 37) | 46 (JIT 41) |
  | Components: Razor's services and first render | — | 40–43 (JIT 18) |
  | Startup check (`VulkanSupport.Probe`: a Vulkan instance and every GPU) | 31–33 (JIT 9) | 32–33 (JIT 10) |
  | Window, device, renderer's pipelines, swapchain | —, 29–30 (JIT 9), 15–16 (JIT 5), — | 5–6, 25–26 (JIT 8), 5 (JIT 5), 3 |
  | Update: style, layout, paint, instances | 110–123 (JIT 48–53) | 61–62 (JIT 52) |
  | Frame: record, submit, wait or present | 12–17 (JIT 5–8) | 6–7 (JIT 6) |
  | First frame | 272–297 | 255–265 |
  | JIT, all threads | 2,263 methods, 121–130 ms | 3,006 methods, 154–155 ms |

  So 45–50% of the time is the app thread compiling, and much of the rest is code running at tier 0 before it is compiled again: the update's stages took 35.5, 52 and 10.4 ms against 13, 20 and 4 ms with the same code precompiled. Native work is the rest: a Vulkan instance with its GPUs costs 20 ms the first time in a process and 13 ms after (timed through ctypes), and the check and the device each make one; lavapipe's pipelines take 12 ms, RADV's 2.
- **The runtime's switches, A/B** (htmlview, five runs each): tiered compilation off 448–451 ms; quick JIT off 439–454; quick JIT for loops off 370–376; tiered PGO off 244–258; the framework's own ReadyToRun off (`DOTNET_ReadyToRun=0`) 390–399, which shows what precompiled code is worth. None of them is a remedy (§8).
- **ReadyToRun, step by step** (htmlview, `dotnet publish -r linux-x64`, five runs each): plain 151–157 ms, still compiling 858 methods (28 ms): framework generics over the engine's structs (`List<DisplayCommand>`, `Dictionary<CacheKey, …>`), which a per-assembly version bubble keeps out of its images. With `--opt-cross-module:*` 118–129 ms, 309 methods; with `--non-local-generics-module:*` too, 110–121 ms, 117 methods in 4–5 ms. The whole test suite passes on such images (814, 1 skipped), also with tiered compilation off, so that the precompiled code is what runs.
- **The check on another thread** (`UiSystemCheck.Begin`, which `RazorHost.Run`, htmlview, tasklist and settings call first; `Run` takes its result, printing on the app thread, and waits for it even when it checked something else, so two probes never initialise Vortice's loader at once): UiDemo's check went from 27–33 ms to 0–1, its first frame under the JIT from 255–265 to 221–230 ms. htmlview gains nothing under the JIT (the threads' compiling contends) and waits 12–13 ms for the probe with ReadyToRun. Nothing changes on os.net, which is not checked.
- **What changed:**
  - `make release` publishes for `RID` (linux-x64 by default) with ReadyToRun and the two crossgen2 options (`READY_TO_RUN` in the Makefile), as `<app>-<date>-<commit>-<rid>.zip`; `RID=any` makes the IL zip for Linux and Windows as before. Releases of UiDemo: 2.95 MB zipped against 1.98 MB.
  - `make perf` ends with htmlview's cold first frame as a release has it (`htmlview, ReadyToRun (linux-x64):`), and every htmlview run prints the startup line.
  - The SDK's README shows the ReadyToRun publish: the SDK's UiDemo, published so, opened in 125–135 ms (plain ReadyToRun).
  - `make window`, `make sdk`, the tests and the packages are unchanged (§8).
- **After** (`make perf`, three runs, `.tmp/perf/…-d7059b7-dirty.txt` from 15:00; UiDemo from `make release APP=UiDemo`, six runs in a window):

  | Case | Before | After |
  |---|---|---|
  | htmlview's first frame, ReadyToRun | — | 111–121 ms: runtime 10–19, fonts 12–13, page 9–10, check 12–13, device 21, renderer 12, update 26–27, frame 7–8; JIT 117 methods in 4 ms |
  | Its first load's style, layout, paint, instances | 35.5–39.7, 52.3–58.9, 10.4–12.3, 10.7–12.0 ms (the JIT) | 8.4–8.5, 13.2–13.8, 2.0, 1.8–2.1 ms |
  | htmlview's first frame, the JIT (`dotnet run`) | 272–297 ms | 245–290 ms |
  | UiDemo's first frame, release | 255–265 ms | 96–107 ms: runtime 12–20, fonts 11, page 9, components 33–40 (JIT 12), window 2–3, device 16–17, renderer 2, update 8, present 1; JIT 355 methods in 16 ms |
  | Steady frame; changes; razortasks' row | 1.95–2.0 ms, 0 B; P8's | 1.93–2.67 ms, 0 B; the same bytes and times |

- **Left:** UiDemo's largest phase is Razor's own start (33–40 ms: its service provider and renderer, generics compiled at first use); the host's runtime start (10–20 ms); two Vulkan instances (the check's and the device's, about 13 ms that one shared instance would save); the fonts (11–13 ms). NativeAOT (59 ms to UiDemo's first frame, Cross-Platform-Plan.md) is the step after, waiting for the platforms to be found without reflection (W12; since 2026-12-01 they are, and the SDK's project publishes NativeAOT: 61–70 ms, Cross-Platform-Plan.md §9). A win-x64 release (`RID=win-x64`) is built by crossgen2 here but never run (W1).
- **os.net, the consumer under the JIT:** the packages hold IL as before (`make pack`: `BlazorNative.dll` 509,952 B). With them, os.net's `make unit` passes, and `make venus-test` passes (165 tests; every UI step: htmlview's pages, settings, tasklist, desktop, razorsettings, uidemo, razortasks, the harness's page dumps). In the guest the startup line prints, its JIT counters at 0 (NativeAOT's CoreLib), and its phases after the first: fonts 6–22, page 28–107, device 24–34, update 28–71 ms; `UiSystemCheck.Begin` does nothing there.
- **Checks:** `make test` passes (815, 1 skipped). UiDemo opened in a window (Wayland) for a second at a time, from the JIT's build, the release and the SDK's publish, and htmlview from the JIT's build, each drawing its first frame (UiDemo its opening animation); no input was driven.

**P10 result (done, 2026-11-30).** The update after editing every row grew faster than the rows for three reasons besides the collector, and P3's restyle of the parent's subtree on an insert was not one of them: neither the bench's sheet nor the user agent's has a structural selector, so an insert restyled only the new row (10,000 restyled for 10,000 appended). Two of the reasons are fixed, and structural selectors, which the bench lacks, were measured apart and fixed where they were quadratic. The target is met for appending Razor rows as elements (1.85–1.90 µs a row at 1,000, 1.75–1.98 at 10,000, the collector's pauses taken out). It is not met elsewhere: prepending, reordering and component rows still cost 1.3–2.6 times as much per row at 10,000, and what is left is memory locality, not work (below).

- **Measured first.** The bench prints the update's split beside the edits': style, layout and paint, the collector's pauses inside the update, the update without them (per round, then the median), and the elements restyled (`razortasks --bench`; Engineering-Notes.md, Measuring). It found:
  - **The bench measured 1,000 rows cold.** Its 1,000-row rounds ran first, after one warm round, while the JIT was still tiering what full restyles and layouts of new rows run: style took 1.3–1.5 µs a row at 1,000 against 0.2 at 10,000, the per-row update 5.3–6.7 µs against 2.7–7.0. And every round reused the texts `Row 0` onwards, which the 1,000-row rounds found shaped by earlier rounds. Now a round of each form at both sizes warms first, and each round's rows have texts no earlier round shaped (`RazorBench.FirstKey`), so new rows pay their shaping at both sizes. §1.2's 3.1 → 5.7 and 3.6 → 13.6 were partly these; the table below starts from the corrected bench at the previous commit.
  - **Layout's text caches started again when full.** The runs' glyphs (P4) and the containers' break opportunities (through the text port) were cached by text, 16,384 entries each, and emptied on filling up. A page with more distinct texts than that missed every one on every pass, shaping and breaking every row again: a one-row change in a 20,000-row list allocated 10.9 MB and took 34 ms (1.71 µs a row of the list, in order) against 19 ms (0.95 µs) now, 48 against 34 ms with the rows shuffled (a throwaway probe in `.tmp/`). In the bench it is the 10,000-row prepend and reorder, which lay out 20,000 rows.
  - **Structural selectors** (not in the bench; the same probe, its list given one rule): `:nth-child()` counted each element's earlier siblings when matched, so restyling a list's rows was quadratic in its length. With `li:nth-child(odd)`, the style after appending n rows to n took 0.80 µs a row at 1,000 and 6.20 at 10,000, after prepending 2.90 and 26.9. A `~` whose left compound matches nothing walks back over every earlier sibling the same way: `.x ~ li` 2.3 and 22.1, 8.6 and 85 (S56, left).
  - **What remains is locality.** A warm one-row change, which allocates nothing and lays out each box once (the counters' 1.00), costs per row of the list 0.64, 0.71, 0.88 and 1.03 µs at 1,000, 10,000, 20,000 and 40,000 rows in allocation order, and 0.71, 0.94, 1.73 and 2.04 µs with the rows shuffled; with every row the same text, 0.58, 0.67, 1.08 and 1.52 shuffled. The same work grows per row as the list's nodes, boxes, texts and glyph arrays leave the cache (32 MB of L3 here), most where they are visited out of allocation order: after a prepend or a reorder, and with a component's Blazor state (3.6 KB a row) between one row's nodes and the next's. A prepend's update lays out the old rows again; S51 option A (P13) is what would take that away.
- **Fixes:**
  - **Text caches keep what passes use** (`TextCache`): past their limit (16,384 at first) they drop the entries neither this pass nor the one before used, and the limit becomes twice what is left. The run glyphs and break opportunities are both cached so in layout; the text port's own caches see only layout's misses.
  - **Positions numbered once** (`Element.Positions`): an element's position among its element siblings from the first and from the last, and among those of its type, worked out for every child of the parent at once and again only after its children change (`ParentNode.ChildrenVersion`). `:nth-child()`, `:nth-last-child()`, `:nth-of-type()`, `:nth-last-of-type()`, `:first-of-type` and `:last-of-type` read them; `of S` still counts (S56). Each element is 16 B larger and each parent 8 B: the edits' bytes per row rise by 24 B (708 to 732 B for an element row).
  - **Inserts and removes restyle the siblings selectors reach**, not the parent's subtree (`Selector.SiblingReach`, `ParentNode.SiblingsChanged`). Each selector says how many elements after and before an inserted or removed one may match differently: `:first-child` one after, `:last-child` one before, `:only-child` both, `:nth-child()`, `:nth-of-type()`, `:first-of-type` and `~` every one after, the `nth-last` ones and `:last-of-type` every one before; a compound left of `+` carries its reach one further (`li:first-child + li` reaches two after), and sibling combinators reach after by themselves, since the inserted element may be what their left compound matches. The rule set keeps the most any selector reaches (since the S58 result below, per key a sibling must have). An insert or removal marks that many siblings each with its subtree; past 16 on a side it marks the parent's subtree as before, and once the parent is so marked, later edits there mark nothing until the restyle, so n inserts mark at most 16 siblings each, not n² in all. A change of `:empty` marks the element and its siblings the same way, where it marked the grandparent's subtree. With `UseNarrowInvalidation` off, the parent's subtree, as before.
- **Tests:**
  - `InvalidationTests.InsertsAndRemovesRestyleWhatAFullRestyleWouldWithStructuralSelectors`: 24 rules, each alone on a page of seven lists (`:first-child`, `:last-child`, `:only-child` and in an ancestor's compound, `:nth-child(odd)`, `:nth-last-child(2)`, `:nth-last-child(odd of .sel)`, `:nth-child(2 of .sel)`, `:nth-of-type()`, `:nth-last-of-type()`, `:first-of-type`, `:last-of-type`, `+`, `.a + .b + li`, `~`, `:empty`, `:empty + li`, structural compounds in an ancestor's place, `li:first-child + li`, `li:nth-last-child(3) + li`, `:not(:last-child)`, `:is(:first-child + li)`). In each list an item, plain, with each tested class and empty, inserted at every place and removed; each item removed and put back, its text emptied and written again; the first item moved to the end, into the next list and back; a text inserted; the list emptied one by one and filled again. After each, every element's styles equal `RestyleAll`'s. Without `+` carrying a compound's reach, without sibling combinators' own reach, with the `nth-last` ones reaching one, without the siblings of an element whose emptiness changed, or without the positions renumbered on an unlink, they fail.
  - `InvalidationTests.AnInsertOrRemoveRestylesOnlyTheSiblingsTheSelectorsReach`: with `:first-child`, `:last-child` and `li + li` on 100 items, an append restyles 2 elements, an insert at the start 2, after the first item 3, a removal of the last 1, 100 inserts at the start 101; with `:nth-child(odd)`, an append 1, an insert before the third last 4, an insert at the start the list (104).
  - `LayoutTests.ARowChangeInATwentyThousandRowListShapesNothingElseAgain`: at most 190 KB a change (0 B in layout); with the caches starting again when full, 10.9 MB.
  - `IncrementalTests` and `ListEditTests` pass unchanged, as does the suite with poisoned boxes.
- **Before and after** (`make perf`, three runs each, alternated in one session: before from a worktree of the previous commit with this bench, `.tmp/perf/…-153910…-154035-90c080e-dirty.txt` after; µs per row inserted, for reorder per row; ranges of the medians, "without" the collector's pauses inside the update):

  | Update after | Before, 1,000 | Before, 10,000 (without) | After, 1,000 (without) | After, 10,000 (without) |
  |---|---|---|---|---|
  | Razor elements: append | 1.64–2.23 (1.64–1.94) | 2.58–2.86 (1.76–1.94) | 1.86–2.03 (1.85–1.90) | 2.75–3.99 (1.75–1.98) |
  | prepend | 2.22–2.31 | 5.11–5.20 (3.50–3.61) | 6.90–14.06 (2.76–3.17) | 4.15–5.12 (3.42–4.18) |
  | reorder | 0.83–0.87 | 2.46–2.64 (2.33–2.58) | 0.89–1.01 (0.89–0.97) | 2.13–2.55 (2.13–2.55) |
  | Razor, a component a row: append | 2.64–2.81 | 6.84–8.66 (4.67–5.91) | 2.70–8.53 (2.70–2.98) | 7.07–8.51 (5.05–5.58) |
  | prepend | 7.54–8.17 (3.96–4.04) | 13.74–14.69 (9.36–10.71) | 3.97–14.10 (3.97–4.19) | 12.27–13.75 (8.45–10.46) |
  | reorder | 1.53–1.54 | 5.24–5.77 (4.35–4.86) | 1.52–1.54 | 3.90–4.11 |
  | Direct API: append | 1.62–1.82 (1.55–1.75) | 2.61–2.88 (1.96–2.15) | 1.68–1.77 | 4.69–5.95 (2.00–2.77) |
  | prepend | 2.17–2.26 | 4.79–5.43 (3.46–4.22) | 2.33–2.35 | 3.51–4.03 (3.02–3.42) |
  | reorder | 0.80–0.83 | 2.92–3.09 (2.17–2.36) | 0.79–0.81 | 1.83–2.63 (1.83–2.63) |

  At 1,000 rows a blocking collection lands in one step of each run, a different one before and after (component prepend before, Razor prepend after), and slows that step's update beyond its own pause, by 0.5 µs a row. Removing costs nothing to update at either size. The rest of `make perf` is unchanged: steady frame 1.96–2.03 ms, 0 B; the spike page's changes the same bytes and times; razortasks' row change 1.24–1.29 ms (before 1.27–1.30), 0 B. With a structural rule the probe's style after appending and prepending (µs a row, 1,000 → 10,000): `:nth-child(odd)` 0.23 → 0.37 and 0.37 → 0.41 (from 0.80 → 6.20 and 2.90 → 26.9); `:last-child` prepending 0.21–0.27, restyling only the new rows (0.30, the old ones too).
- **Left:** memory locality, as above, for P13 to take on with S51 option A; `~` and `:nth-child(… of S)` matching walk earlier siblings, quadratic in a long list (S56); a change tested in an ancestor's compound still restyles its whole subtree (P3's).
- **Checks:** `make test` passes (841, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 23 of 23 pages. Neither a platform nor the host changed, so no app was run in a window.

**P11 result (done, 2026-11-30).** S55 is fixed, and with it four more mismatches the new reference page found. `24-positioned.html` holds absolute and fixed boxes with and without opposing insets, percentage widths, heights, margins, padding and insets on both axes, auto margins with one inset and with two, top and bottom with an auto height and with an aspect-ratio, a positioned box inside another, a containing block whose height is its content's, and a static position. Chromium matched CSS on every case: `left: 20px; right: 20px; width: 50%; margin-left: 10%` in a 400 px padding box is 200 px wide with a 40 px margin; the engine gave 180 and 36.

- **Before, the engine differed on 19 of the page's boxes, and on the static position's case, added after them:**
  - widths, margins and padding, vertical ones too, resolved against what the insets leave (S55);
  - an auto margin beside a single inset took the room left, where CSS makes it 0;
  - auto top and bottom margins between two insets stayed 0, where CSS centres the box;
  - an auto height between top and bottom took its content's, where CSS stretches it;
  - a box without left or right shrank to fit the whole containing block, where CSS fits it in what its static position leaves (CSS 2.1 §10.3.7): 220 px against 110.
- **The fix:** `BlockLayout.Layout` is split into `UsedWidth` (percentages of the containing block, an auto width filling or shrinking within a separate available width, auto margins only when asked) and `LayoutAtContentWidth`, which flex items' `LayoutAt` shares. `PositionedLayout` resolves the box model against the containing block once, gives auto margins the rest only between two insets, stretches an auto height between top and bottom unless the box is replaced or has an aspect-ratio (`StretchedHeight`, clamped by min and max), and centres auto vertical margins (`AutoMarginsBetween`). P6's memoisation is untouched: a positioned box is still queued once a pass, and a stretched height is part of the content layout's key as any definite height is.
- **Tests:** `LayoutTests.BoxesMatchChromiumExactly` and the paint, background and incremental tests over the new page (`snapshots/24-positioned.paint.txt`, new); the first fails on the cases above without the fix.
- **Found:** an inline-block's auto margins take the room its shrink-to-fit width leaves, where CSS makes them 0 (Tech-Debt S57, by reading, not checked against Chromium).
- **Checks:** `make test` passes (857, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 24 of 24 pages. `make perf` is unchanged (`.tmp/perf/20261130-155249-d580a87-dirty.txt`): the spike page has no out-of-flow box; steady frame 1.97 ms, 0 B; a layout change on `body` 1.94 ms, 1,760 B; razortasks' row 1.31 ms, 0 B. No platform or host changed, so no app was run in a window.

**P12 result (done, 2026-11-30).** The renderer times its frames on the GPU, and a frame on lavapipe costs less than half what it did, with the same pixels: the spike page 0.77 ms (from 1.79), UiDemo's tabs 1.16–1.72 ms (from 3.29–5.20), the window frame's shadow around an empty page 1.25 ms (from 7.98). On RADV a whole frame is 0.025–0.047 ms. Damage-limited redraw is not built (§8).

- **GPU timestamps.** `UiRenderer.MeasureGpu()` makes a query pool of three timestamps per renderer slot (vkCmdWriteTimestamp, core since 1.0, so the 1.1 path has it too): the frame's start (top of pipe, before any atlas upload), the render pass cleared, and the draws done (both bottom of pipe). A slot's results are read without waiting (`vkGetQueryPoolResults` with no wait flag) when the slot is next recorded, three frames on, by which time its frame has finished: the presenter waits for the frame two back before recording. `Timestamps.TryCreate` returns null where the queue family's `timestampValidBits` is 0 or the driver lacks the entry points (os.net's front end has null ones for what it does not forward), and nothing is timed; a counter that wraps short of 64 bits is masked. Timing is off until asked for: by `make perf` (htmlview's `--frames` and `--changes` print the GPU's median and p90 per frame and per change's frame) and by `BLAZOR_NATIVE_METRICS` in a window (a `GPU` figure per line). `GpuTimes` gathers them without allocating; `FrameCostTests` now times the GPU through its 120 frames on 1.3 and 1.1, still 0 B, and reads 117 of them (each slot's last frame is never read). Under the validation layer, the tests and a window's run report nothing.
- **Split by pipeline.** Per-draw timestamps were not used (Engineering-Notes.md, Measuring); instead `UiRenderer.Drawn` leaves kinds of command out of the instances, and `UiPage.MeasureGpuByKind` times frames drawing nothing (the clear alone), each kind alone, and all. On lavapipe the in-frame split agrees with it: start to cleared 0.12–0.14 ms, the empty frame 0.14–0.16.
- **Measured first** (lavapipe off screen at 1280×800, GPU medians over 200 frames; a throwaway probe in `.tmp/` drew UiDemo's tabs and `UiWindowFrame` around an empty page off screen):

  | Frame | All | Clear | Fills | Borders | Shadows | Glyphs |
  |---|---|---|---|---|---|---|
  | Spike page | 1.74 | 0.14 | 1.55 | 0.24 | — | 0.22 |
  | UiDemo, dashboard / form / data / widgets / events / scroll | 3.29 / 4.31 / 4.34 / 3.51 / 4.37 / 5.20 | 0.14 | 2.1–2.7 | 0.94–2.20 | — | 0.18–0.51 |
  | The window frame around an empty page, 1308×828 | 7.98 | 0.15 | 2.67 | 0.27 | 5.48 | 0.18 |

  Fills and borders cost about 1.2–1.5 ms per screen of their area, ten times a clear; the frame's two shadows, each a quad over the whole window computing an eight-sample blur at every pixel and then multiplying it by 0 inside the window, cost 5.5 ms. On RADV the same frames took 0.028, 0.042–0.061 and 0.109 ms (the shadows 0.081).
- **Where a fill's time went** (lavapipe, the spike page's fills alone, quad.frag cut down by hand): the whole shader 1.55 ms; a constant colour 0.40; the colour read from the instance and nothing else 0.48; the fill's own path (coverage, clip, opacity) with the rest of the shader skipped 1.46; that same path from flat inputs 0.43. So the cost was the fragment shader loading its 128-byte instance from the storage buffer at every pixel, not the arithmetic or the other kinds' branches.
- **Remedies, each drawing the same pixels** (GPU medians on lavapipe, ms):

  | Frame | Before | Instances as flat inputs | And early exits | And strips |
  |---|---|---|---|---|
  | Spike page | 1.74 | 0.79 | 0.77 | 0.77 |
  | UiDemo dashboard / form / data | 3.29 / 4.31 / 4.34 | 1.46 / 1.84 / 1.99 | 1.36 / 1.69 / 1.92 | 1.16 / 1.29 / 1.44 |
  | UiDemo widgets / events / scroll | 3.51 / 4.37 / 5.20 | 1.75 / 1.99 / 2.52 | 1.49 / 1.67 / 2.26 | 1.26 / 1.26 / 1.72 |
  | Window frame, empty page | 7.98 | 4.86 | 1.97 | 1.25 |

  - **Instances as flat inputs.** quad.vert, glyph.vert and image.vert read their instance and pass it whole to the fragments as flat inputs (8, 4 and 3 locations), which arrive unchanged; the fragment shaders no longer index the storage buffers. Fills alone on the spike page went from 1.55 to 0.62 ms. (Since 2026-12-03 member by member rather than as one struct, at the same locations: an Android 10 phone's driver crashed on the struct, Cross-Platform-Plan.md §9.)
  - **Early exits.** An outer shadow's fragment works out its cut first and, where the cut box covers it fully, leaves without the blur; an inset shadow does the same outside its cut box; a zero result is discarded rather than blended (the same pixel: blending with alpha 0 leaves the target as it was). A border's fragment inside its hole is discarded before its sides and patterns. The frame's shadows went from 3.79 to 1.12 ms.
  - **Strips** (`UiRenderer.AddAround`): an untransformed border or outer shadow is drawn as up to four quads around its hole, where quad.frag covers nothing: a border's padding box, an outer shadow's cut box, each less its corners' radii, rounded inwards to whole pixels so that every pixel centre in it is half a pixel or more inside, and only when the hole is 16 px or more each way. The strips' edges are whole pixels, so they rasterise the pixels the whole quad did. A border's box moves into the instance's `line`, which only gradients used, since its `rect` may now be one strip. Transformed rings stay whole: their quads are drawn a pixel larger all round and strips would overlap. The frame's shadows went to 0.37 ms, UiDemo's borders from 0.94–2.20 to 0.22–0.27 ms.
- **Pixels unchanged,** checked three ways: the probe's frames (the spike page, UiDemo's six tabs, the window frame) written before and after and compared byte for byte, on lavapipe and on RADV; `BLAZOR_NATIVE_RENDER_DUMP=1` frames of every reference page and of UiDemo's tabs at four sizes from a worktree of the previous commit and from this one, all 62 the same; and `RenderTests.RingsDrawnAsStripsMatchWholeQuadsExactly`, which compares strips with whole quads word for word, alpha included, through 1.3 and 1.1, on every reference page and a page of uneven and elliptical radii, radii past the border widths, dashed, dotted and double sides, offset, spread and clipped shadows (24 quads whole, 53 as strips). With the hole made 2 px larger it fails on 12 of its 25 cases.
- **Before and after** (`make perf`, two runs each, alternated, the previous shaders restored for "before": `.tmp/perf/…-160842…-160958-456ea9d-dirty.txt`):

  | Case | Before | After |
  |---|---|---|
  | Steady frame (instances, record, submit, wait) | 2.25–2.28 ms, 0 B | 1.19–1.24 ms, 0 B |
  | Its GPU time (of which clear) | 1.79–1.80 ms (0.13–0.14) | 0.77 ms (0.12–0.13) |
  | By kind: clear, fills, borders, glyphs, all | 0.15, 1.71–1.72, 0.24–0.25, 0.22–0.23, 1.82–1.83 | 0.15, 0.63–0.64, 0.19–0.21, 0.25–0.26, 0.78–0.80 |
  | A change's frame (body, `p4`; paint-only and layout) | 1.87–2.09 ms; GPU 1.64–1.82 | 0.87–1.24 ms; GPU 0.70–0.82 |

  Every change's bytes, the layout and style times and razortasks' row (1.29–1.32 ms, 0 B) are unchanged.
- **In a window** (Wayland, RX 9070 XT, RADV): htmlview on the spike page in its frame with the shadow (`--frames 200`), before and after: GPU 0.152 ms per frame (shadows alone 0.115) and 0.047 ms (shadows 0.016). UiDemo (`make window`, `BLAZOR_NATIVE_METRICS=1`) drew its opening animation, 19 frames, at a GPU median of 0.18 ms before and 0.07 after. Not tried: UiDemo's other tabs or input in a window (nothing here drives the pointer; the probe drew the tabs off screen on both drivers), the 1.1 path in a window (W22: it runs off screen only), os.net's guest (its packages were not rebuilt; timing is off there unless asked for, and skipped where the front end lacks the entry points).
- **Left:** fills, 0.6–1.0 ms of a lavapipe frame at about 0.4 ms per screen of their area, which overdraw multiplies (§8, S50); glyphs on text-heavy pages (a frame of UiDemo's scroll tab drawing its 1,406 glyphs alone takes 0.51 ms, 0.36 more than the clear).
- **Checks:** `make test` passes (883, 1 skipped). Pages, CSS and text did not change, so `make ui-reference-check` was not run; the render tests compare every frame with Chromium's as before.

**P13 result (measured, not needed, 2026-11-30).** One row's text changed in a 10,000-row list fits a 60 Hz frame with a full layout pass, so layout by dirty subtree (S51 option A) is not built (§8). The budget: the whole change, update and frame, within 16.7 ms, layout at most half of it (8.35 ms). Measured: 8.4–9.3 ms, layout 5.2–5.7 ms.

- **The measurement.** `razortasks --bench-page ROWS PATH` writes the bench's page (its sheet and markup, rows of `Row n` text) with ROWS rows, the middle one `li#row`; htmlview's `--changes N` now also changes the target's text when its first child is text, as the direct API does (`TextNode.Data`), between two texts, after as many changes to warm up. Off screen on lavapipe at 1280×800, 50 changes, four runs at 10,000 rows (one of them `make perf`'s) and three at 1,000 and 20,000:

  | Rows | Layout | Paint | Instances | Frame (record, submit, wait) | Whole change | Layout per row |
  |---|---|---|---|---|---|---|
  | 1,000 | 0.60–1.08 ms | 0.19–0.21 ms | 0.03 ms | 0.70–0.80 ms | 1.6–2.0 ms | 0.60–1.08 µs |
  | 10,000 | 5.17–5.70 ms | 2.26–2.57 ms | 0.11 ms | 0.87–0.92 ms | 8.4–9.3 ms | 0.52–0.57 µs |
  | 20,000 | 13.2–14.4 ms | 5.89–6.29 ms | 0.22 ms | 0.93–0.96 ms | 20.3–21.7 ms | 0.66–0.72 µs |

  Style is 0 (a text change restyles nothing) and every change allocates 0 B. Layout lays each block out once (10,004 layouts of 30,004 boxes at 10,000 rows) and measures nothing: the cost is the pass's size, not repeats. Per row it is flat between 1,000 and 10,000 (the 1,000-row figure moves with the JIT still tiering after 50 changes) and grows past it as the list leaves the cache (P10). On RADV off screen the frame takes 0.49–0.55 ms (GPU 0.023 ms) and the whole change 7.9–9.2 ms.
- **Against the budgets:**
  - 60 Hz (16.7 ms): met at 1,000 and 10,000 rows, with layout at 31–34% of the frame at 10,000; missed at 20,000, by layout alone (13–14 ms against 8.35).
  - This machine's 120 Hz (8.3 ms): met at 1,000; missed at 10,000 by 0.1–1.0 ms on lavapipe, layout taking 62–68% of it; on RADV met in two runs of three (7.9 and 8.0 ms, 9.2 in the third).
- **Found: paint is a full pass too, a third of the change.** At 10,000 rows the painter writes 30,001 commands for a frame whose renderer draws 36 quads and 165 glyphs (it culls to the viewport, the painter does not): 2.3–2.6 ms per change, and a paint-only change on the row takes 2.6–3.1 ms of paint (6 ms at 20,000), past U3's 2 ms for a paint-only change. So option A alone would leave a 10,000-row change at about 3.5 ms, and a list twice as long would still pay 6 ms of paint; when a budget brings S51 back, painting only what changed or what is visible (S50's partitions) belongs with it. Recorded in S50 and S51.
- **`make perf`** writes `.tmp/perf/rows-10000.html` and runs the 10,000-row changes after razortasks' bench (`.tmp/perf/20261130-161853-5df0417-dirty.txt`), about 3 s more. Nothing else changed: the spike page's changes allocate the same bytes; their times, with layout's code unchanged, move as runs do (layout change on `body` 2.23 ms and on `p4` 2.05 ms against P11's 1.94 ms, under this session's load; steady frame 1.13 ms; razortasks' row 1.29 ms, 0 B).
- **Checks:** `make test` passes (882, 1 skipped). No engine, platform or host code changed (htmlview's and razortasks' measuring options only), so `make ui-reference-check` was not needed and no app was run in a window.

**P14 result (done, 2026-11-30).** A window the compositor suspends draws nothing. On this session's Mutter a minimised window, and one covered by another app's window, drew 10 frames a second for as long as it stayed hidden; now it draws 10 a second until Mutter suspends it, 3.0–3.5 s after it stopped painting it, and none after, its loop waking four times a second at 0.0–0.3% of a core.

- **xdg-shell:** Mutter offers xdg_wm_base 7 (`2-platforms/wayland/tools/wayland-info.cs`). `WaylandPlatform` binds up to 7 (`WaylandKeys.XdgShellVersion`), from 2: 6 adds the `suspended` state, 7 the constrained edges, which are ignored. Binding past 3 brings `xdg_toplevel.configure_bounds` (4) and `wm_capabilities` (5), which the listener now takes and ignores, and the protocol tables declare (Engineering-Notes.md, Platforms).
- **The mechanism:** `suspended` becomes `UiWindowState.Suspended` (`WaylandKeys.StateOf`), applied with its configure like the other states, and the seam's `UiPlatform.Suspended` reads it; other platforms never report it, so they keep their behaviour. While it holds, the host's pass (`UiHost.PassWait(platform, …)`, `UiHost.MayDraw`) waits as an idle page does (until input, the caret's blink or 250 ms: no animation, frame callback or display shortens or lengthens it), takes input, and runs the page's queued work (`UiPage.WhileSuspended`; Razor's dispatcher queue through `DomRenderer.RunQueued`), but samples no animation, runs no frame callbacks, takes no navigation and draws nothing. The configure that lifts it ends the wait; the next pass draws at once if anything changed, since `FramePacer`'s last present is long past, with animations sampled at the clock's time and the input and queued work of the hidden spell in it. The outstanding frame request is kept, and answered once the window is painted again. The window frame ignores the state (`UiWindowFrame.Update`). Where a compositor never sends `suspended` (xdg-shell before 6, or one that does not use it), P8's 100 ms fallback is what remains.
- **Before and after, in a window** (a throwaway host in `.tmp/`, a page spinning for ever, the frames, passes, state and the process's CPU printed each second from a thread of its own; before: the previous commit's build in a worktree):

  | Case | Before | After |
  |---|---|---|
  | Shown, animating | 118–120 frames a second; CPU 1.6–2.3% | 120 a second; CPU 0.7–4.1% |
  | Minimised (`set_minimized` at 3 s) | 54 frames in the second of the animation, then 10–11 a second to the end (11 s); CPU 0.2–0.5% | 54, then 8–10 a second; `suspended` 3.5 s after the minimise, then 0 frames, 4 passes a second; CPU 0.0–0.3% |
  | Covered by another app's window (the session was in use) | — (P8: 10 a second) | callbacks stopped at once, 10 frames a second; `suspended` 3.0–3.5 s later in four runs, then 0 frames for the 35 s that followed in one of them; CPU 0.0–0.3%, three seconds of 35 at 1.1–1.7% |
  | Maximised while covered, then suspended | — | laid out at 1920×1041 and back at 628×428 while drawing on the fallback; `suspended` kept with the maximised state |

  UiDemo (`make window`, `BLAZOR_NATIVE_METRICS=1`): its opening animation drew 19 frames, then idle at 0–1 frames a second until stopped with SIGTERM.
- **Tests** (`PacingTests`, the host's pass on a fake platform with P8's fake clock and 120 Hz display; the P8 tests now run through the same helpers):
  - `…ASuspendedWindowDrawsNothingAndOnResumeDrawsTheAnimationAtItsTime`: an animation suspended for 1 s of 3.5 draws no frame then (P8's loop drew 10), wakes 4 times, each running the queued work, and on resume draws at once, at 3,000 ms, a 2 s fade at opacity 0.5, then 120 frames a second.
  - `…InputToASuspendedWindowIsTakenAndItsFirstFrameOnResumeShowsIt`: 499 pointer moves while suspended all reach the page, none is drawn, and on resume one frame shows the last one's hover colour.
  - `…XdgToplevelStatesBecomeTheWindowsStatesWithSuspendedAndTheConstrainedOnesIgnored`.

  With `UiPlatform.Suspended` forced false the first two fail (10 frames while hidden).
- **Found:** a Blazor Native window never covers another for Mutter: its surface has alpha and no opaque region, so a probe maximised over another left it drawing at 120 frames a second (Tech-Debt W24).
- **Not tried:** a controlled resume: nothing here can show a minimised or covered window again (no Shell D-Bus from the sandbox, no input to drive). It was seen once, uncontrolled: `suspended` lifted while covered and frames came again within the second, 15–22 a second, so likely in part or in a preview. A window on another workspace (not scriptable for the same reasons), the screen locked, the 60 Hz output, other compositors. Maximise and restore at the display's rate were not seen again, the window being covered during those runs (P8 saw them). The 10 frames a second before Mutter suspends remain (W9).
- **Checks:** `make test` passes (885, 1 skipped). UiDemo ran in a window as above; no input was driven by hand. Pages, CSS and text did not change, so `make ui-reference-check` was not run.

**P15 result (done, 2026-11-30).** Paint writes what the viewport can show and classifies what changed. The target is met: a paint-only change on one row of 10,000, the row in view, takes 0.13–0.15 ms of paint and instances together (target ≤ 2 ms, from 2.4–2.6 ms with the row out of view and 2.0–2.1 ms with it in view), and its frame 0.71–0.98 ms; it classifies 2 boxes (the row's and its marker's) and writes 115 commands. §8 records the choice: culling, no splicing.

- **Where paint's time went** (a probe in `.tmp/` on the 10,000-row page, warm): 2.3 ms a repaint, of which classifying every box 0.43 ms and the rest writing 30,001 commands, 30,003 hit regions and 78,890 glyphs for a frame that draws 36 quads and 165 glyphs. Outside paint, `RefreshStyles` walked every box for 0.16 ms and clearing the paint flags every node for 0.03 ms.
- **Culling** (`Painter.Culls`, on by default; `DocumentView.Culls`, htmlview's `--whole` turns it off). Each box has an ink (`LayoutBox.InkLeft` … `InkBottom`): the bounds of all that it and its subtree can paint, from where it is painted. Its own part is its border box grown by its outer shadows' and outline's reach, an inline box's pieces grown the same (a marker's by twice its font size, as its bullet is placed by the ascent), a text run's fragments, a container's ellipses. Its children's ink is added where the box paints them; a clipping box adds none (it is inside its padding box, moved by the scroll offset), or unbounded where a layer below it could escape the clip; transforms, fixed and sticky boxes, a text field that does not clip and an open select (its list goes over the page) are unbounded. The painter keeps a cull rectangle, the viewport within the overflow clips pushed since the innermost transform, as the renderer clips, with a pixel of slack for snapping; under a transform it starts again unbounded, as the renderer's clip does. A block child, an atomic one, an inline box or a layer whose ink misses it is skipped whole; a text fragment or an inline piece that misses it is skipped alone. Since the renderer drops the same commands, the frame is the same. A layer flag (`HoldsLayers`) lets the stacking context's collection of layers skip subtrees without one, which was a walk of the whole tree too.
- **Classification follows the change.** After a layout (`LayoutEngine.Pass` moved) every box is classified, flags and ink bottom-up; between layouts only the boxes of elements marked for paint (the path of `ChildPaintDirty` from the root), their ink grown into their ancestors' until nothing grows. Every element whose style changed is marked (StyleEngine), and so is what changes a select's list or a field's caret. The flags read only the box's own non-inherited values and its parent's display: a child taking an animated parent's inherited group whole follows it unrestyled and unmarked (Engineering-Notes.md), so whether a background or border shows is now read as it is painted (visibility, currentcolor), not classified. Ink only grows between layouts: a shadow taken away leaves its box painted where its shadow was, never less. A text field's caret is revealed while classifying (it was while painting), so a field out of view still follows its caret. Paint flags are cleared along the marks' path after a repaint, and over every node after a layout, whose parse appends mark nodes without the path.
- **Consumers:** hit regions are recorded for what is painted, so every point of the viewport hits what the whole list hits; a point outside it may find nothing (`DisplayList.HitTest`). Placing a caret in a field that scrolled out of view since the press uses its client rectangle (`Interaction.PositionAt`). Scrolling, focus scrolling into view and `getBoundingClientRect` read layout, not the list. Each scroll step repaints, so a culled region is painted as it is revealed.
- **Tests (`CullingTests`):**
  - a long page (shadows, outlines, bullets, a positioned row with an absolute child past its edge, a turned row, a translucent one, ellipses, decorated inline boxes, a sticky header, a fixed box inside a positioned row, a scroller with a sticky heading and an absolute box escaping its clip, a select, a field) scrolled through 10 viewport offsets and 3 of the scroller's: the culled list draws the whole list's frame exactly on lavapipe and hits what it hits at every fifth pixel, with under a quarter of its commands;
  - every reference page and its scroll states: the culled frame is the whole frame;
  - rows scrolled into places culled before, in the viewport and in the scroller, are hit;
  - a one-row paint-only change at 1,000 and 10,000 rows classifies 2 boxes, writes the same 115 commands and hit regions at both sizes, and allocates 0 B in paint;
  - changes between layouts on two views of the long page, one culled and classified incrementally, the other painted whole by a new painter each step: a shadow cast into view from below and taken away, a row made translucent, a row moved into view by a transform and back, an outline reaching down from above, a hidden row with a visible child, currentcolor behind a child, an open select scrolled out of view with its list still showing, typing into a field in view and out of it, an opacity transition followed by a child with `opacity: inherit`: the frames and hits are the same at every step, and so is the field's scroll.
  - With the reach left out, a transform bounded, an open select bounded, fixed and sticky boxes bounded, an escaping layer's clip trusted, or layers held one level up, a test fails; without the caret's reveal while classifying, `EditingTests` does. `DisplayListsMatchSnapshots` and `BackgroundsFillChromiumsSnappedBoxes` paint whole lists (their snapshots are unchanged); `IncrementalTests` compare the culled lists and every box field, ink included, with a fresh pass.
- **Before and after** (`make perf`, off screen on lavapipe; "whole" is `--whole` in the same build, run alternately; `.tmp/perf/…-163700-…` before, `…-170846-…` and `…-171220-…` after, `.tmp/p15-ab.log`):

  | Case | Before | Whole, this build | After |
  |---|---|---|---|
  | 10,000 rows: paint-only change on the row, paint + instances | 2.41 + 0.14 ms (out of view) | 1.85–1.96 + 0.11 ms (in view) | 0.13–0.15 + 0.006–0.024 ms; frame 0.71–0.98 ms |
  | 10,000 rows: a click handler's paint-only change, update | 2.57 ms | 2.04–2.21 ms | 0.18–0.21 ms |
  | 10,000 rows: layout or text change, paint + instances | 2.26–2.35 + 0.13 ms | 2.75–2.92 + 0.11 ms | 1.12–1.21 + 0.007 ms |
  | 10,000 rows: first load's paint | 28.5 ms, 30,001 commands | — | 15.6–16.8 ms, 110 commands |
  | Spike page: paint-only change on `body`, paint + instances | 0.81 + 0.06 ms | 0.48–0.49 + 0.05 ms | 0.029–0.035 + 0.007 ms |
  | Spike page: layout change on `body`, paint | 0.63 ms | 0.78–0.79 ms | 0.32–0.37 ms |
  | Spike page: paint-only change on `p4`, paint + instances | 0.88 + 0.08 ms | — | 0.05–0.07 + 0.02–0.06 ms |
  | Steady frame (instances, record, submit, wait) | 1.11 ms, 0 B | 1.10 ms (spike), 0.88–0.92 ms (rows) | 0.93–1.18 ms (spike), 0.79–0.80 ms (rows), 0 B |

  Layout, style, every change's bytes (1,824 B and 1,760 B, all style; 0 B in paint and instances) and razortasks' row (1.06–1.12 ms, 0 B) are unchanged; layout at 10,000 rows was 5.8–6.4 ms in both this build and the previous commit's, run alternately. The spike page's list has 52 of its 1,048 partitions in view and 135 of 7,591 commands. Classifying every box costs more than before, 1.04–1.10 ms at 30,004 boxes against 0.43 (ink and the layer flag), which culling pays back: a repaint after a layout costs half what it did. "Whole" costs more than before for the same reason; it is for comparison only. `p4` is now measured scrolled into view, a heavier part of the page for the GPU (frame 1.4–2.4 ms).
- **Measuring:** htmlview's `--changes` scrolls an element entirely out of view to its top first (P13's row was out of view), aims the click at the element's middle within the viewport, and warms up for at least half a second before counting: with fast repaints, 50 changes ended before the JIT's tier-1 code was in, and style, layout and the frame read 2–4 times their warm cost (Engineering-Notes.md).
- **Left:** `RefreshStyles` still walks every box when a style object was replaced (0.16 ms at 10,000 rows, outside paint's time), and finding the marked elements walks the siblings along their path (10,000 rows' flags). A repaint after a layout classifies every box (1.1 ms at 30,004 boxes). Partitions are not spliced; S50 keeps them, with damage and layers, for when a budget needs them.
- **Checks:** `make test` passes (913, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 24 of 24 pages. UiDemo ran in a window (Wayland, `BLAZOR_NATIVE_METRICS=1`): its opening animation, 19 frames, then idle. Scrolling, hovering, the select and typing were not tried by hand in a window (nothing here drives the pointer); `CullingTests`, `ScrollTests`, `SelectTests`, `EditingTests` and `UiDemoTests` drive them off screen.

**Diagnostics off (done, 2026-11-30).** The measurements P0–P15 added ran on every update in every app; they are now diagnostics behind `PerformanceDiagnostics`, off by default (§4, Design.md §3.2, Engineering-Notes.md). Off, the tier-1 code has none of them: `DocumentView.Run` drops from 3,685 to 2,059 bytes of code with its six allocation-counter calls gone, and `BlockLayout.LayoutContent` from 964 to 853 with the per-box counters gone (`DOTNET_JitDisasm`). A/B with one Release build, five alternated runs each on lavapipe, medians off vs on: razortasks' one-row change through the direct API 1.096 vs 1.081 ms (within the runs' spread); htmlview on the spike page, steady frame 1.006 vs 0.986 ms, layout change's layout 1.943 vs 1.965 ms; on the 10,000-row page, a text change's layout 5.46 vs 5.57 ms and paint 1.13 vs 1.16 ms (30,004 boxes' counters and classification count). Bytes were and stay 0 per change where they were. `make perf` turns them on and prints the same lines.

**P17 result (measured, 2026-11-30).** A pointer move in UiDemo's scenario is split by stage in `make perf`, and each lead was spiked. Four of the five hold; Razor's share is too small for an engine stage (P22 dropped). Style is most of a move in both modes, and the collector's pauses a fifth of it. The order is P21, P19, P18, P20.

- **The bench.** `pointerbench MOVES` (`common/tests/perf/PointerBench`, in `make perf` with 10 moves) builds UiDemo's page and components as `UiDemoTests.Demo` does, off screen on lavapipe at 1280×800 with the renderer and GPU timestamps, goes to the pointer scenario by the keyboard, and commits 10,000 then 100,000 arrows. Each mode is warmed for a second of moves, then measured: pure CSS moves the pointer from hover zone to hover zone (each move another zone), inline styles to the same points. A move is split as the host runs it. Diagnostics-gated counters were added for the split, each folded away when off (`PerformanceDiagnostics`): `StyleEngine.Phases` (each style phase's time, bytes and runs) and `DomRenderer.Totals` (every event's cost summed, with the edits' share); `PerformanceDiagnosticsTests` checks both read 0 when off. The phases' clocks cost about 4% of a restyle of 100,000 arrows (style 0.81 s on and 0.78 s off, two runs each). The bench is a project of its own beside the spike, not an option of uidemo, whose entry point must turn the diagnostics on first.
- **The split** (means of 10 moves, `make perf`, `.tmp/perf/20261130-220839-8f6a54a-dirty.txt`; two more runs of each agree within 6%). Nothing is laid out in any of them:

  | Per move | Pure CSS, 10,000 | Inline, 10,000 | Pure CSS, 100,000 | Inline, 100,000 |
  |---|---|---|---|---|
  | Whole move | 106 ms, 100 MB | 84 ms, 30 MB | 1.03 s, 1.01 GB | 0.78 s, 302 MB |
  | The collector's pauses in it | 21 ms | 22 ms | 196 ms | 207 ms |
  | Input (hit test, hover, dispatch) | 0.08 ms | 0.01 ms | 0.04 ms | 0.01 ms |
  | Razor: handlers, render, diff; edits | 0.07 ms; 0 | 1.9 ms, 1.4 MB; 9,999 | 0.04 ms; 0 | 30 ms, 16 MB; 99,981 |
  | Razor: the edits applied | — | 0.9 ms | — | 3.4 ms |
  | Style, elements restyled | 82 ms, 100 MB; 10,349 | 58 ms, 29 MB; 10,065 | 853 ms, 1.01 GB; 100,470 | 568 ms, 286 MB; 100,197 |
  | · style attributes parsed | — | 9,999: 23 ms, 20 MB | — | 99,981: 228 ms, 203 MB |
  | · matching | 2.4 ms | 1.1 ms | 16 ms | 11 ms |
  | · cascade | 2.0 ms | 1.8 ms | 22 ms | 18 ms |
  | · custom properties | 1.3 ms, 2.0 MB | 0.4 ms | 19 ms, 20 MB | 4 ms |
  | · var() substitution | 10,001: 51 ms, 89 MB | — | 100,001: 518 ms, 900 MB | — |
  | · computing values besides | 22 ms, 8.7 MB | 28 ms, 8.6 MB | 239 ms, 87 MB | 273 ms, 84 MB |
  | · the rest (the walk, comparing, the animator) | 3.5 ms | 3.6 ms | 41 ms | 35 ms |
  | Between the stages (`RefreshStyles`) | 0.7 ms | 0.7 ms | 6.3 ms | 6.3 ms |
  | Paint (commands; boxes classified) | 8.0 ms (40,129; 20,001) | 8.0 ms | 79 ms (400,130; 200,001) | 77 ms |
  | Instances | 0.7 ms | 1.6 ms | 5.8 ms | 5.4 ms |
  | Frame (record, submit, wait); GPU median | 14 ms; 12.6 ms | 14 ms; 13.3 ms | 89 ms; 84 ms | 86 ms; 83 ms |

  Paint, instances and the frame allocate nothing. The GPU's time is lavapipe's drawing 200,000 rotated quads (each arrow and its head; a transformed ring is drawn whole, not as strips), Tech-Debt S50; RADV was not measured here. By `GCAllocationTick`, half of the pure CSS move's bytes are the tokenizer's `CssToken[]` and most of the rest `CalcNode`s, strings and `char[]` (S60); in the inline mode the tokens (20%), groups arrays (10%) and values arrays (9%) lead.
- **A. Transforms in place: holds.** *Question:* do partitions carry their transforms to the renderer, and what does skipping paint save? *From the code:* partitions do not, but they need not. The display list keeps every transform's composed matrix in a table (`DisplayList.Transforms`, one entry per `PushTransform`, in order), hit regions refer to it by index, and the renderer copies it into a table of its own (`_transformInstances`, a storage buffer) that every quad, glyph and image instance refers to by index, uploading it whole each frame. So Interaction-Plan.md §3.2's option B is there down to the GPU: what is missing is knowing that a restyle changed only transforms, a way back from an element to its entry, and a path that rewrites entries without painting. *Built:* (throwaway, a worktree in `.tmp/`) the style engine noted elements whose change was their transform alone (a transform before and after, nothing else in any group, no generated style changed); the painter kept per entry its element, its own matrix, its box's snapped rectangle and its parent entry; an update whose every change was such rewrote those elements' own matrices and recomposed the entries from the first changed one, and the renderer rewrote its table's entries in place. Checked against a fresh paint after each run: the same 100,002 matrices exactly and the same commands. *Number:* at 100,000 arrows paint 76–84 ms became 13–19 ms and instances 5.7 ms became 0.8 ms in both modes (10,000: 7–9 ms and 0.7–2.3 ms became 1.6 ms and 0.1–0.3 ms); about 65–70 ms of a move, 7–9% now and the largest CPU part once P19 and P21 have taken style down. The prototype's paint still spends its time on a dictionary lookup and a transform origin resolved per element, and on clearing the paint flags along 100,000 marks. *A real implementation must keep right:* hit testing (it reads the list's matrices, so it follows; their inverse per region is still computed per test), client rects (untransformed today, unchanged), culling (P15: a transformed box's ink is unbounded and the cull starts again inside it, so nothing culled depends on the matrix; a change to or from `none` makes or loses a stacking context and must paint), sticky and fixed boxes under a transform, nested transforms (a parent's change recomposes every descendant's entry, which follow it in the table), text under a uniform scale (the renderer rasterises it at the scaled size, `ScaledText`, so a scale change must rebuild those glyphs' instances), borders and shadows drawn as strips only when untransformed (`AddAround`, so a transform appearing must repaint), the window frame's entries before the page's, a transition or animation of `transform` (the animator writes groups in place: the same path should take its frames), `transform-origin` changes, the instance ranges (entries are rewritten, never added or removed), and the paint flags, which must still be cleared. *Target for P18:* a restyle that changes only transforms costs at most 5 ms of paint and instances together at 100,000 arrows (from 80–90 ms), 0 B, and the frames and hits equal a full repaint's (a `CullingTests`-like A/B).
- **B. Typed substitution: holds.** *Question:* can a declaration whose var()s sit inside math functions be compiled once and evaluated per element without text, and what does an arrow's restyle cost then? *Built:* an expression compiled once per declared value (rotate(), atan2(), calc() with + − × ÷, numbers and px, var() slots by atom), evaluated per element by reading each slot's custom property as a number or a px length, giving the `TransformList` the parser gives. Checked against the text path on every 997th substitution: 0 of 692 differed (to 0.001°). *Number:* at 100,000 arrows the substitution went from 456–518 ms and 900 MB a move to 71–73 ms and 14.5 MB (each arrow's new transform), style from 0.83 s to 0.55 s, the move from 1.0 s to 0.73 s; at 10,000 from 48 ms and 89 MB to 6.8 ms and 1.5 MB, the move from 104 to 70 ms. Per arrow: about 4.6 µs and 9 KB became 0.7 µs and 145 B. The collector's pauses fell less (182 → 141 ms, 61 → 8 gen-0 collections): they follow what survives (Engineering-Notes.md). *Found:* a slot can hold an expression (`--angle: atan2(-1, 1)`, `26-trig.html`), which the prototype read wrong until it fell back to text; and computing values copies every transform and transform origin with closures allocated per call (new Tech-Debt S63: 29 MB and 8 MB a move at 100,000; returning the value as it is took the move from 0.73 to 0.68 s in the spike). What is left per arrow after B: its custom properties (200 B), its and its `::after`'s new style and groups arrays (the `::after` reads no custom property but gets a new style when they change, S60), the transform's group and list. *Target for P19:* at 100,000 arrows in pure CSS, substitution at most 75 ms and 15 MB a move (from 0.46–0.52 s and 0.90 GB), and with S63 the move at most 0.7 s; slots holding expressions, units, fallbacks and the invalid-at-computed-value case keep their text path's results (StyleTests' `26-trig` among them).
- **C. `~` by state: holds.** *Question:* what does a field restyle cost when a `~` left compound needing a state looks its candidates up among the elements in that state? *Built:* the document kept the hovered elements; matching `~` with a left compound testing `:hover` tried those of them that are earlier siblings, instead of walking every earlier sibling. `InvalidationTests`, `SelectorTests`, `InteractionTests` and the pointer tests passed with it. *Number,* one arrow so that the field is what is measured, the matching phase per move: 32 × 12 zones 0.72 → 0.06 ms, 64 × 24 10.4 → 0.15 ms, 128 × 48 187 → 0.84 ms (style 190 → 3.9 ms, the move 193 → 6.5 ms). What is left at 128 × 48: a zone change restyles every later zone (3,900 elements), since a `~` left compound's change marks every later sibling though only `.ptrfield` matches the subject (S56). *Target for P20:* matching linear in the zones (at most 1 ms at 128 × 48) and the marking narrowed to later siblings that can match the subject, so a zone change at 128 × 48 costs at most 2 ms of style; then UiDemo takes the finest grid that keeps a move's zones under a millisecond.
- **D. Style attributes by text: holds.** *Question:* what share of the inline mode's parses would a cache by text save, and would those elements then share computed styles? *Instrumented:* a move changes 9,999 of 10,000 and 99,981 of 100,000 style attributes, each a string of its own (Razor formats every one), with 1,800–2,100 and 3,000–3,500 distinct texts (of the 3,601 that 0.1° steps make). *Built:* parsed declarations cached by text (up to 16,384), then elements whose style attribute came from that cache admitted to the shared-style cache, keyed by the declarations' identity, with its capacity raised from 512 to 16,384 (3,500 distinct keys would empty a cache of 512 over and over). *Number,* at 100,000 arrows: the text cache alone took the parses from 99,981 to 0 a move once warm and style from 556 ms and 286 MB to 390 ms and 84 MB, the move from 763 to 600 ms; with shared styles, 96,956 of 100,197 elements came from the cache and style took 169 ms and 21 MB, the move 384 ms and 36 MB (at 10,000: style 55 → 30 → 18 ms, the move 85 → 54 → 41 ms). *Target for P21:* in the inline mode at 100,000 arrows, a move parses no attribute whose text was seen (0 once warm), and style takes at most 200 ms and 25 MB (from 556–568 ms and 286 MB); the cache's capacity decided by measurement, its keys' cost included.
- **E. Razor's share: refuted for an engine stage.** *Question:* how much of a move is the field's render and diff, and what would precomputed strings or a reference-equal fast path in `DomRenderer`'s attribute edits save? *Instrumented:* the field's `BuildRenderTree` timed inside itself. *Number,* at 100,000 arrows: Razor's handlers, render and diff 30–34 ms and 13.5–16 MB a move, of which the field's render 30 ms and 13.5 MB (formatting each arrow's string), so the diff about 3 ms; applying the 99,981 edits 3.0–3.4 ms. Precomputed strings (a table of the 3,601 texts) took the render to 3.7 ms and 0 B and Razor to 6.5 ms. The fast path skipped 0 edits: Blazor's diff emits an attribute edit only for a value that changed, comparing strings by value after reference, so nothing reaches the edits equal. Razor's whole share is 4–5% of an inline move. *Verdict:* P22 is dropped as an engine stage: the fast path saves nothing, and an engine API to set one property without text (`style.setProperty`) is not needed while P21 makes attributes by text cheap. Formatting once is the app's to do: UiDemo's strings made once (27 ms a move at 100,000), best with P21, where the same string objects would let the text cache hit by reference.
- **Proposed order and targets** (by the saving measured at 100,000 arrows):

  | Stage | Saves a move (spike) | Target |
  |---|---|---|
  | P21 Style attributes by text | inline 0.38 s and 265 MB (0.76 → 0.38 s) | no warm text parsed again; style ≤ 200 ms, ≤ 25 MB |
  | P19 Typed substitution (with S63) | pure CSS 0.26–0.35 s and 0.87–0.91 GB (1.0 → 0.68–0.74 s) | substitution ≤ 75 ms, ≤ 15 MB; move ≤ 0.7 s |
  | P18 Transforms in place | both, 65–70 ms (paint and instances 80–90 → 14–20 ms) | ≤ 5 ms of paint and instances, 0 B; frames and hits equal |
  | P20 `~` by state | 0.7 ms at 32 × 12 zones, 186 ms at 128 × 48 | matching ≤ 1 ms, a zone change ≤ 2 ms of style at 128 × 48 |
  | P22 Razor's side | dropped (an app change: 27 ms inline) | — |

  P21 and P19 are each one mode's largest cost; P18 then matters to both, as paint becomes the largest CPU stage left; P20 is small at the demo's grid and is what lets it be finer. What none of them touches: the collector's pauses (180–210 ms a move at 100,000), which follow the objects each restyled element keeps (S60, S61), and lavapipe's 83–89 ms frame (S50).
- **Checks:** `make test` passes (1,004, 1 skipped); `make perf` runs with the pointer lines (`.tmp/perf/20261130-220839-8f6a54a-dirty.txt`), the other lines' bytes unchanged. The spikes lived in a detached worktree in `.tmp/p17/` (their diff kept there as `spikes.patch`), removed afterwards; only the bench and the counters are in the code. Nothing a window shows changed, so no app was run in a window.

**P21 result (done, 2026-11-30).** Style attributes are parsed once per text, and elements holding the same text share computed styles. The target is met: at 100,000 arrows by inline styles a move parses no text it has seen (1 parse a move, the area's own `--dx`/`--dy` for a point not visited before), and style takes 172–174 ms and 21.5 MB (target ≤ 200 ms and ≤ 25 MB; from 553 ms and 298 MB), the move 0.38 s (from 0.75 s).

- **Blocks by text.** `StyleEngine.StyleAttribute` looks a changed text up before parsing it; a parsed `CssDeclaration[]` is kept by text and handed to every element given that text, so nothing writes into it. Two generations of 4,096 texts each bound the store (§8). A text whose parse reported a diagnostic is not kept, so an invalid style attribute is parsed, and reports, for each element as before; a kept text's viewport units need nothing more, since the flag they set lasts as long as the blocks. `StyleEngine.StyleAttributesShared` counts the texts found.
- **Shared computed styles.** An element whose declarations came from the store (`Element.StyleAttributeShared`) is let into the matched-properties cache, its key holding the declarations' identity (none for an empty attribute, whose parse is an array of its own). A text met only once, like each arrow's own `--x` in the pure CSS mode, keeps its element out, so a page of unique texts builds no keys. An image with width and height (its aspect-ratio hint), an animated parent's private groups and the root stay out as before. The cache now starts at 512 entries and doubles, up to 8,192, each time it fills having hit at least as often as it holds (§8).
- **The switch:** `StyleEngine.UseStyleAttributeCache` off parses each element's text and keeps such elements out of the cache, as before, for A/B. `pointerbench` prints the shared-style cache's hits and the texts shared.
- **Tests:**
  - `StyleAttributeTests.SharingByTextChangesNothingOnTheReferencePages` (26 pages) and `…OnASyntheticPage`: with both caches off, the matched-properties cache alone, and both on, every element's styles (own, `::before`, `::after`, marker) and the number of diagnostics are equal after loading and after each of seven rounds that give every element a text, three elements in a row alike, each a string of its own: inherited and non-inherited values, custom properties and var() over them, `inherit` on non-inherited properties directly and through a var() fallback, `!important`, an invalid value, `display: flex`, an em-relative font size, an empty attribute and none, two rounds coming back to earlier texts. The synthetic page has parents differing only in non-inherited values, overridden custom properties, flex and em parents and images with and without a ratio hint. With the declarations' identity left out of the key, 27 of the 30 cases fail; with texts kept despite diagnostics, 28; with the animated-parent check removed, 1.
  - `StyleAttributeTests.AnInvalidTextReportsForEachElementGivenIt`, `…AWarmMoveParsesNoTextSeenBeforeAndSharesStyles` (2,000 elements over 600 texts made anew each move: 0 parses, every style from the cache, ≤ 1 KB of style) and `…ChildrenSharingATextInTheirParentsAnimatedGroupFollowItEveryFrame` (S52 through style attributes).
  - `UiDemoTests.AnInlineMoveToAPointSeenBeforeParsesNoStyleAttribute`: in UiDemo's inline mode at 240 arrows a move back to a point seen parses no style attribute, and style allocates at most half of what it does with the switch off (232 KB against 727 KB measured: most arrows' styles are still computed, as the area's custom properties change with the cursor).
  - `InvalidationTests` pass unchanged.
- **Before and after** (`make perf`, `.tmp/perf/20261130-221401-333e094-dirty.txt` before, `…-222532-…` after, with a run between them agreeing; times as ranges of the runs, bytes exact):

  | Case | Before | After |
  |---|---|---|
  | Inline, 100,000: move | 0.75 s, 314 MB; GC pauses 199 ms | 0.38–0.39 s, 38 MB; GC pauses 63–69 ms |
  | Inline, 100,000: style | 553 ms, 298 MB; 99,981 parsed; 0 from the cache | 172–174 ms, 21.5 MB; 1 parsed, 99,985 shared; 96,649–96,839 from the cache |
  | Inline, 10,000: move; style | 79 ms, 31 MB; 55 ms, 30 MB | 41–45 ms, 4.9 MB; 19–20 ms, 3.5 MB |
  | Pure CSS, 100,000: move; style | 0.98 s; 814 ms, 1.018 GB | 0.95–1.01 s; 780–841 ms, 1.007 GB |
  | Pure CSS, 10,000: move; style | 104 ms; 82 ms, 101 MB | 103–106 ms; 80–84 ms, 100 MB |
  | Spike page: a change on `body` or `p4` (paint-only, layout) | 1,824 B and 1,760 B (the attribute's parse) | 0 B, from the cache |
  | 10,000 rows: a change on a row | 1,824 B and 1,760 B | 0 B |
  | Spike page: first load's style | 2,201,752 B, 80 hits | 2,215,352 B, 80 hits |

  Pure CSS is unchanged (its arrows' texts are unique and never change), within the runs' spread; layout, paint, the frame, razortasks and the first frames are unchanged. The first load's 13.6 KB are probably the store's dictionaries and the spike page's attribute texts, once. A fixed 8,192-entry cache had cost it 547 KB (§8).
- **Found:**
  - **A var() whose fallback is `inherit` was shared wrongly** (from reading, then the synthetic test): `.v { width: var(--none, inherit) }` under two parents of 300 px and 100 px, equal in their inherited groups, both took 300 px with the matched-properties cache on. The rules' check (`RuleEntry.InheritsNonInherited`) sees only `inherit` written as such. A style that took a non-inherited value with `inherit` (`ComputedStyle.TakesParentsNonInherited`) is now never kept in the cache, whatever brought the keyword; equal keys take it alike, so nothing is looked up in vain. That also covers `width: inherit` in a shared style attribute. Without it the synthetic page and two reference pages fail.
  - **What is left of an inline move** at 100,000 is computing values (0.12 s, 21 MB): by the counts, mostly the 100,000 `::after` styles, which no cache shares and which are made anew each move as the area's custom properties change, and the 3,400 arrows a move computed once per text, the same change giving every key new custom properties (Tech-Debt S60). Paint (77 ms, P18) and lavapipe's frame (S50) are now the larger parts of the move.
- **Checks:** `make test` passes (1,035, 1 skipped); `make ui-reference-check` matches 26 of 26 pages. Nothing a window shows changed, so no app was run in a window.

**P19 result (done, 2026-11-30).** A declaration whose var()s sit inside math functions is compiled once and evaluated per element without text, and computed transforms, transform origins and shadows are no longer copied (Tech-Debt S63). Every target is met: at 100,000 arrows in pure CSS a move substitutes in 66–67 ms and 13.6 MB (target ≤ 75 ms and ≤ 15 MB; from 479 ms and 900 MB) and takes 0.55 s (target ≤ 0.7 s; from 0.95 s).

- **Templates.** `VarTemplate.Compile` parses the declared value once by the property's own grammar (`CssValueParser.ParseTemplate`), each var() inside a math function parsed as a slot (`CalcOp.Var`: a custom property's atom and its fallback, each pair once) and each math function holding slots kept as a hole: its expression, the type it must come to where it stands, whether it has a percentage. The template hangs on the declaration's `UnresolvedValue` (outside the record's equality), so it is compiled once per declaration for every engine and element, and a value that does not compile is tried once (`VarTemplate.None`). Per element (`StyleEngine.Typed`):
  - each slot's custom property, or its fallback, is read as a number, a px length or an angle by a scanner that follows the tokenizer's number grammar (`VarTemplate.ReadNumber`), else as one math operand parsed once and kept by text (`atan2(-1, 1)`, `pi`, `calc(10deg + 5deg)`). A slot is read again only when its text is another string than at the last evaluation: the field's six shared custom properties are read once a move, an arrow's `--x` and `--y` each time (substitution 83 ms before this, 66 ms with it);
  - each hole is evaluated over the slots' values (`CalcNode.Evaluate` with slots) and checked as the parser checks it (`CssValueParser.Fits`), a hole that does not fit making the value unset, as the text's parse would fail;
  - the value is the hole's itself where it is the whole value (a width: nothing allocated), else the transform's functions or the list's items rebuilt around the holes' values; equal to the element's present value, that value is returned, so an unchanged transform allocates nothing.
- **What keeps the text path.** Per declaration: a var() anywhere but inside a math function (`rotate(var(--angle))`, `translate(var(--dx), var(--dy))`, `color: var(--accent)`, decided by a scan of the text before any parse); a shorthand; a hole beside a relative length, or where a check or a choice of grammar follows the math function (`line-height`'s number or length, a hue, a gradient's angle, a ratio); a hole no rebuild reaches (a shadow, a gradient's stops); a var() not set apart from its neighbours by white space, a parenthesis, a comma, `*` or `/`; a comment, string or escape anywhere in the value; a var() in a fallback. Per element: a custom property that is not one operand (`1 + 2`, which as text makes `calc(var(--a) * 2)` 5), or holds a var(), a relative length, a percentage or a keyword (`inherit`), or is empty. A missing custom property without a fallback is unset in both paths. Engineering-Notes.md says why each is left out. `StyleEngine.UseTypedSubstitution` turns the path off for A/B, `TypedSubstitutions` counts its evaluations, and `pointerbench` prints them (`POINTERBENCH_TYPED=0` for its A/B).
- **S63, fixed** (row removed): `ValueComputer.Absolute` returns the value itself when no transform argument, origin item or shadow length is relative, and resolves the rest with loops, without closures. Computed values are never written into (the animator rewrites only its own copy), so sharing the declared or substituted object is safe.
- **S60's `::after`, fixed:** a pseudo-element's or marker's style that reads no custom property keeps none (`CustomProperties.Empty`), so a change of its element's custom properties alone leaves it the same object. Its rules are still matched and cascaded on each restyle of the element, which costs no bytes (about 0.8 µs an arrow). S60 keeps the rest (below).
- **Tests:**
  - `TypedSubstitutionTests` (94 cases): the scanner against the tokenizer's grammar (7 texts read, 11 refused); 8 values that compile and 11 that do not; 29 declarations under custom properties with the same computed value typed and as text, and whether the template evaluated them: slots holding expressions, constants, radians, NaN (`acos(2)`, taken as 0), a sum only text reads right, a length where an angle is wanted (unset), a missing property with and without fallbacks, a nested var(), `inherit`, `!important`, a division by zero, percentages, em and vw (text), transform origins, widths, a sum with a percentage, border widths, a negative letter-spacing, an empty value.
  - `…TypedSubstitutionChangesNothingOnTheReferencePages` (26 pages; 26-trig's arrows and bars typed): the same styles (own, `::before`, `::after`, marker) and diagnostics typed and as text, once loaded and after every element is hovered and left. `…OnASyntheticPage`: arrows on a field, custom properties from the root, the field and a container, `inherit` as a value and as a fallback, `!important` over a style attribute, `width: inherit` and `transform: inherit` under typed parents, and a running animation of a transform driven by var()s, over seven rounds of custom properties (numbers, angles, expressions, sums, percentages, em, keywords, nested var()s, none). Reading every slot that is not a number as 0 (the spike's error, generalised) fails 13 of the 94; dropping the type check 3; taking an operand with tokens after it, or a var() not set apart, 3.
  - `…ACustomPropertyChangeAllocatesAtMostTheNewValues`: 500 widths by var() substitute with 0 B, 500 transforms with at most 160 B each, and with 0 B when the angles come out the same; the arrows' `::after` keeps its style.
  - `UiDemoTests.APureCssMoveAllocatesWithinItsBoundPerArrow`: UiDemo's pure CSS mode at 240 arrows evaluates every arrow typed on a move to another zone, keeps the `::after` styles, and allocates at most 400 B of style an element restyled (266 B measured; 618 B as text, whose parses moves between two zones find again).
  - `InvalidationTests`, `StyleAttributeTests`, `StyleTests` and `CascadeTests` pass unchanged.
- **Before and after** (`make perf`, `.tmp/perf/20261130-223705-3206efb.txt` before, from a worktree at 3206efb; `…-225046-3206efb-dirty.txt` and `…-225127-…` after; times as ranges of the runs, bytes as measured):

  | Case | Before | After |
  |---|---|---|
  | Pure CSS, 100,000: move | 0.95 s, 1.007 GB; the collector's pauses 183 ms, 61 gen-0 collections | 0.55 s, 65 MB; 76–78 ms, 4 |
  | Pure CSS, 100,000: style; var() substitution | 781 ms, 1.007 GB; 479 ms, 900 MB | 379–384 ms, 64.9 MB; 66–67 ms, 13.6 MB (100,001 typed) |
  | Pure CSS, 100,000: computing values besides | 207 ms, 87 MB | 196–210 ms, 31 MB |
  | Pure CSS, 10,000: move; style; substitution | 101 ms; 80 ms, 100 MB; 48 ms, 89 MB | 55–57 ms; 34–35 ms, 6.5 MB; 3.6–4.6 ms, 1.36 MB |
  | Inline, 100,000: move; style | 0.38 s; 167 ms, 21.5 MB | 0.33 s; 126 ms, 1.1 MB |
  | Inline, 10,000: move; style | 42 ms; 19 ms, 3.5 MB | 39 ms; 16–17 ms, 0.76 MB |
  | Spike page: first load's style | 2,215,352 B | 2,215,952–2,222,144 B |

  With the typed path off in the same build (`POINTERBENCH_TYPED=0`, `.tmp/perf/20261130-225200-pointerbench-typed-off.txt`), S63 and the `::after` kept, a pure CSS move at 100,000 takes 0.87 s, substitution 424 ms and 902 MB: of the 0.40 s saved, typed substitution is 0.32 s, S63 and the `::after` 0.08 s. In the inline mode, S63 and the `::after` take style from 21.5 MB to 1.1 MB. The custom properties phase reads 30–46 ms (from 19 ms) with the same 20 MB: the collector's four pauses a move now fall mostly in it, as its sets are most of what a move allocates. Layout, paint, the frames, razortasks, the rows page and the spike page's changes are unchanged within the runs' spread.
- **Found:**
  - **A compile try costs a parse,** once per declaration but once per element for style attributes of their own: the first version added 65 KB to the spike page's first load by parsing its 45 `color: var(--accent)` to learn they do not compile. A scan of the text (`VarTemplate.VarsInMath`) now refuses a var() outside every math function before any parse (0.6 KB).
  - **What is left of a pure CSS move** at 100,000 (650 B an arrow): each arrow's custom properties merged anew (200 B), its new style, groups array and transform group (310 B), the transform (136 B), and the collector's pauses that follow them; each `::after`'s cascade (0.08 s). Tech-Debt S60, narrowed to these. Of the move's 0.55 s, style is 0.38 s, paint 73–75 ms (P18's) and lavapipe's frame 83–84 ms (S50).
- **Checks:** `make test` passes (1,130, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 26 of 26 pages. Nothing a window shows changed, so no app was run in a window.

**P18 result (done, 2026-11-30).** A restyle or animation frame that changes nothing but transforms rewrites the matrices of the display list's transform table and of the renderer's, nothing painted and no other instance rebuilt (Interaction-Plan.md §3.2's option B, as spike A found it already built down to the GPU). At 100,000 arrows a move's paint and instances fall from 75–94 ms to 3.9–6.5 ms, 0 B. The target (≤ 5 ms, 0 B, frames and hits equal to a repaint's) is met by the inline mode (3.9–4.3 ms, medians of four runs) and by the transitions' frames (4.3–4.6 ms in three runs of four); the pure CSS mode reaches 4.9–5.2 ms in three runs and 6.5 ms in one, over the target by up to a fifth: its arrows' transforms are new objects each move, so reading them misses the cache (below).

- **Which changes.** `ComputedStyle.Compare` returns `StyleChange.Transform` when only `transform` and `transform-origin` changed and the style has a transform before and after; to or from `none` (a stacking context made or lost) stays `Paint`, and so does such a change in a `::before`, `::after` or marker, whose box is not its element's. The style engine keeps those elements in `StyleEngine.TransformsChanged`, flagged `NodeFlags.TransformChanged` (once each), instead of marking them for paint; the animator does the same for a frame that moved only transforms (`Animations.Write`), so transitions and animations of `transform` take the path every frame. Any other mark, a layout, a scroll or a new size paints as before, and the kept elements are dropped with it.
- **The painter** keeps, per entry of `DisplayList.Transforms`, the entry it composes with, the box's own matrix and snapped border box, its box and element, and each box its entry (`LayoutBox.TransformEntry`). `Painter.RewriteTransforms` reads each kept element's matrix from its style now and recomposes the entries from the first that moved, each with its parent's new matrix, so an ancestor's change carries to every transform inside it. Many elements (an eighth of the entries or more) are found by scanning the entries for the flag, the rest by `LayoutEngine.BoxFor`. It refuses, and the view paints, when the list was painted since, a layout ran, a box was painted twice, or an element has no entry of its own (an inline element's transform, which paints nothing). `DocumentView.Update` returns `ViewChange.Transformed`, or `None` when no matrix moved (a transition starting where it was). Hit testing reads the table, so it follows; client rects are untransformed, as before; culling never depended on a matrix (a transformed box's ink is unbounded and the cull starts again inside it), nor do clips under a transform, sticky offsets (a scroll paints) or an open select's list (painted outside every transform).
- **The renderer** rewrites its table's entries for the page's list in place when the list moved only in `DisplayList.TransformsRewritten` since it built its instances (same list, same `Painted`), the window frame's entries before them untouched; `UiRenderer.TransformsRewritten` says how many, -1 for a build. An entry under which text is drawn rebuilds the instances when its matrix only scales and moves, before or after: such text is rasterised at its scale and placed by the matrix (`ScaledText`). (Since Tech-Debt S77 text under any transform is placed by it, and an entry holding it rebuilds the instances when it changes, twice for a moving transform: Design.md §3.3.) Borders and shadows go into strips only when untransformed, and a transform appearing paints, so nothing else in the instances depends on a matrix.
- **Where the time went.** The spike's 13–19 ms was the per-element dictionary lookup, the computed value read through `CssValue`s, and the paint flags cleared along 100,000 marks. Now the elements carry a flag, the scan reads the transform group directly, and nothing is marked, so nothing is cleared. Boxes keep their old style objects until the next repaint's `RefreshStyles` (writing 100,000 boxes' styles cost 0.6–1.0 ms of cache misses), which also takes `RefreshStyles` itself (6.1–6.3 ms a move at 100,000 before) off a move. What is left is about 45 ns an arrow: the rotation's sine and cosine in double (about 20 ns, `Math.SinCos` now: bit for bit the values of `Math.Sin` and `Math.Cos`, checked over 2,000,000 angles), the rest of `Affine.Of`, and the reads of each arrow's new style, group, transform list and function, which the pure CSS mode allocates anew each move and the inline mode shares by text (P21): 1.0–1.3 ms between the two modes.
- **The switch:** `DocumentView.TransformsInPlace` (on; `StyleEngine.KeepsTransformChanges` beneath it) off paints as before, for A/B; `pointerbench` reads `POINTERBENCH_INPLACE=0`, counts the moves rewritten in place and prints the median of paint and instances, and each count now ends with the arrows eased (`transition: transform 300ms`, a rule of the bench's own): frames of 100,000 running transitions.
- **Tests:**
  - `TransformInPlaceTests` run two views of a page changed alike, one in place and drawn through one renderer kept across the steps, the other repainting: the same matrices exactly, the same hits, and the same frame exactly on lavapipe after every step. `11-transforms` and `26-trig`: every transformed box turned, moved, skewed, scaled uniformly (whose text makes the renderer rebuild), given matrices and origins, then one to none and back. A synthetic page: nested transforms (an ancestor's turn rewrites its 8 entries), a scroller under a transform with a sticky heading and a turned row in its clip, scaled text, an open select in a transformed box, a translucent and an absolute transformed box, an inline element's transform (painted), to none and back, a transition's frames. UiDemo's pointer scenario at 2,000 arrows, pure CSS and inline, against a repainting demo: 7 of 8 moves in place in each mode (the first after switching paints). A change to one of 20 transformed rows rewrites its 2 entries in the list and the renderer, classifies and paints nothing, allocates 0 B once warm, and the pointer finds the row where it went.
  - `FrameCostTests.TransformAnimationsRewriteTheirMatricesInPlaceAndAllocateNothing`: under the window frame, nested animations of transforms rewrite 3 entries every frame, 0 B over 60 warm frames, the list never painted.
  - `AnimationTests`' transform cases now expect `Transformed`. Without the recomposition of entries inside a changed one, 2 of the tests fail; without the renderer's rebuild for scaled text, `11-transforms` does.
- **Before and after** (`make perf`, off screen on lavapipe; before: a worktree at e3a6358 with this stage's bench, `.tmp/p18/base-perf-2.log`, `base-pointer-3.log`; after: four runs, `.tmp/perf/20261130-233301-…`, `…-233356-…`, `…-233745-…`, `…-233835-…`; paint and instances as means and as the median of their sum; `POINTERBENCH_INPLACE=0` in the same build agrees with before):

  | Per move or frame | Before | After | Target |
  |---|---|---|---|
  | Pure CSS, 100,000: paint + instances | 82–89 + 5.3–5.4 ms (median 87–94) | 4.3–5.8 + 0.7 ms (median 4.9–6.5), 0 B | ≤ 5 ms, 0 B |
  | Inline, 100,000: paint + instances | 69–71 + 5.4 ms (median 75–77) | 3.2–3.6 + 0.7 ms (median 3.9–4.3), 0 B | ≤ 5 ms, 0 B |
  | Pure CSS, 100,000: the move | 0.57–0.59 s | 0.485–0.491 s | — |
  | Inline, 100,000: the move | 0.36 s | 0.27 s | — |
  | Eased, 100,000: a transitions' frame, the update; paint + instances | 101–107 ms; 92–97 + 5.3–5.4 ms | 11.8–15.6 ms; 3.6–6.9 + 0.7 ms | — |
  | Pure CSS and inline, 10,000: paint + instances (median) | 6.2–7.4 ms | 0.40–0.81 ms | — |
  | Eased, 10,000: the update | 8.8–8.9 ms | 1.4–2.2 ms | — |
  | Between the stages (`RefreshStyles`), 100,000 | 6.1–6.3 ms | 0.00 ms | — |

  The animator's values and style for 100,000 transitions are 8–10 ms a frame before and after; lavapipe's frame is 83–84 ms in all (S50). Steady frames (0.91–1.02 ms, 0 B), the spike page's and the rows page's changes, layout, razortasks and the first frames are unchanged within the runs' spread.
- **Found:** the first version timed `RefreshStyles` inside paint, so the spike page's paint-only changes read 0.08 ms of paint against 0.03 (and the rows page's 0.36 against 0.13); it runs before paint's clock again. A transition starting from where it is moves no matrix, so its first update is `None`.
- **Left:** a move in pure CSS at 100,000 is still style (0.38 s, S60) and lavapipe's frame (83 ms, S50). Opacity and colour changes, scrolling and every other paint-only change still paint the list whole (culled) and rebuild every instance (S50).
- **Checks:** `make test` passes (1,136, 1 skipped), and with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 26 of 26 pages. UiDemo ran in a window (Wayland, `BLAZOR_NATIVE_METRICS=1`, about 20 s): its opening animation (opacity with a transform, so painted), 23 frames, then idle; nothing was done by hand in it (nothing here drives the pointer), so the pointer scenario and the transitions in a window were not tried; `TransformInPlaceTests` and `UiDemoTests` drive them off screen.

**P20 result (done, 2026-12-01).** A `~` whose left compound needs a hover, active or focus state is matched against the few elements in one, and a state change through a sibling combinator restyles only the siblings that can match the compound it reaches. Both targets are met: at 128 × 48 zones a zone change costs 0.01 ms of matching (target ≤ 1 ms) and 0.05–0.06 ms of style (target ≤ 2 ms), restyling 5 elements, from 6.0 ms of matching and 9.0–9.3 ms of style over 3,786–3,845 elements walking (with a rule per zone, as UiDemo had: 197 ms and 200 ms). UiDemo's pure CSS mode now has 128 × 48 zones (from 32 × 12), with no cost to the demo's first load.

- **Matching by state.** The document lists the elements with one of the transient states (`Element.TransientStates`: hover, active, focus, focus-visible, focus-within; `Document.InTransientState`), kept by `Element.SetState`, through which every state change already went. A selector marks, when built, each compound left of a `~` that needs one of them, directly or as every argument of `:is()`/`:where()` (`Selector.NeedsTransientState`). Matching such a `~` tries the listed elements that share the element's parent and come before it by position (`Element.Positions`, P10), and walks as before where the element has fewer earlier siblings than the list holds. With the pointer and the focus the list holds their chains to the root, 10–20 elements. `+` was one step already. `:checked` and `:target` are not listed and walk: a form may check many, and neither is a chain.
- **Removed elements.** Nothing clears states on removal, so an element removed while hovered stays listed. When the list reaches 64 (then twice what it kept) the disconnected ones are dropped and lose their transient states, which interaction has forgotten anyway (`ForgetRemoved`); one removed and put back in between keeps them, so a keyed reorder of a hovered row does not lose its hover.
- **Invalidation by the subject.** Each state test reaching siblings carries the compound that ends its run of sibling combinators towards the subject (`SiblingTarget`): `.a:hover ~ .b` marks only the later `.b` elements, alone (their children follow what they take from them, P3); `.a:hover ~ .b .c` the later `.b` with their subtrees. Inside `:is()` the target composes as `StyleInvalidation.Compose` does: an argument's subject or a run continuing the outer one keeps the outer target, an argument relating siblings under the subject or an ancestor brings its own, and an nth's S none. A sibling that cannot match now is marked by its own change if one makes it match (a class, an insert before it), since each of those marks its element.
- **State tests by key.** `StyleEngine.StateChanged` looked at every state test for every element whose state changed: 6,144 zone tests for each hover change anywhere in the demo, had the zones kept a rule each. They are bucketed by their compound's id, class or tag (`StateTestBuckets`), as rules are.
- **The switch:** `StyleEngine.UseSiblingsByState` off walks and marks every sibling in reach, as before, for A/B. `pointerbench` now starts with the demo's startup to the scenario (cold), what the zones cost while shown, and a zone change with one arrow, the switch on and off.
- **UiDemo's zones by column and row.** A rule per zone (`.pzC-R:hover ~ .ptrfield`) made 12,289 rules at 128 × 48, a 677 KB sheet parsed in 47–64 ms warm and a rule set of 13 ms, on the demo's every start (cold, the page and its sheet 138 ms against 59 at 32 × 12). Each zone now has its column's class and its row's, and a rule per column sets `--zx`, a rule per row `--zy` (`.pzc5:hover ~ .ptrfield`, `.pzr7:hover ~ .ptrfield`): 353 rules, 38 KB. The arrows point where they did (`UiDemoTests`' pure CSS tests pass at the new grid). Without the lookup those 176 rules would still walk 6,144 zones (the 6.0 ms above).
- **The grid** is the finest the target allows, but costs the zones' elements while the scenario is shown (`pointerbench`, medians; 32 × 12 in the same build):

  | | 32 × 12 | 128 × 48 |
  |---|---|---|
  | Cold: the page and its sheet; the pointer scenario opened | 55–56 ms; 40–41 ms | 56–58 ms; 116–118 ms |
  | Warm: the scenario opened again | 13 ms | 66–85 ms |
  | A layout change beside the zones: layout; paint | 1.35 ms; 0.8 ms | 1.7–4.4 ms; 5.0–5.3 ms |
  | A zone change, one arrow: input; style | 0.006–0.010 ms; 0.03 ms | 0.04–0.07 ms; 0.05–0.06 ms |

  64 × 24 cost about a quarter of that (the scenario 48 ms cold, a layout 2.9 ms with paint 1.8 ms before warming). 128 × 48 was kept: a move's zones cost 0.1 ms, and the cost of opening the scenario (about 0.1 s) is paid once, not per move; the area's 8–10 px zones make the arrows follow the pointer closely.
- **Tests:**
  - `InvalidationTests.StatesThroughSiblingCombinatorsRestyleWhatAFullRestyleWouldAndMatchAsTheWalkDoes`: a 45-item list and another parent, with 22 rules: `:hover`, `:focus`, `:focus-visible` and `:active` left of `~` and `+`, `:is()` and `:where()` of one compound and of several (at the subject, at an ancestor, continuing a run), `.a:hover ~ .b .c` and `.a:hover ~ .w .d` (an ancestor's sibling), `:is(.a:focus ~ .w) .d`, a state on the subject too, `::after`, a custom property inherited below, an nth's S, `:not(:hover)`, `:checked` and `:target`. The hover chain moved over every element, the focus with its focus-within chain over every element, the active chain over every third with the hover held, four items checked, the hovered item removed and put back. After each, the incremental restyle equals `RestyleAll`, and a full restyle by state equals one walking. With the candidates' position check off by one it fails; with every target marked alone, it fails on `:is(.a:focus ~ .w) .d`.
  - `InvalidationTests.AZoneChangeRestylesOnlyTheSiblingsItsRulesCanMatch`: 200 zones with rules per column and row and a `+` between zones: a zone change restyles the next zone and its child, the field and its two children (5), and over 350 walking.
  - `SelectorTests.SiblingCombinatorsByStateMatchAsTheWalkDoes`: 15 selectors on every element, with no state, a hover chain at the start and in the middle, a focus and focus-within chain, an active chain, every `.a` hovered (more than the early items' earlier siblings), a hover in another parent, a hovered item removed and put back, two checked.
  - `SelectorTests.ElementsRemovedInAStateAreForgottenPastABound`.
  - `UiDemoTests.APureCssMoveAllocatesWithinItsBoundPerArrow` now bounds bytes per arrow (≤ 800 B; 668 B typed, 1,556 B as text), not per element restyled: the zones restyled after the hovered one, which allocated nothing, had made the per-element figure look smaller.
- **Before and after** (`make perf`, `.tmp/p20/base-perf-1.log` before, `.tmp/perf/20261201-001832-ed983d6-dirty.txt` after): a pure CSS move at 10,000 arrows restyles 10,064 elements (from 10,341) with 1.35 ms of matching (from 2.16) at a grid 16 times finer, and the move takes 47.6 ms (47.5 before); at 100,000 0.49–0.50 s as before, matching 13.3 ms (14.2). The inline mode, the eased frames, the spike page, the rows page, razortasks and the first frames are unchanged within the runs' spread.
- **Found:** a hovered element removed by a handler leaves its former ancestors hovered once the pointer moves elsewhere (`ForgetRemoved` drops the chain's start without clearing it; confirmed by a throwaway test): Tech-Debt S67, fixed the same day.
- **Left (S56):** a `~` whose left compound needs no listed state walks (`.x ~ li`, `:checked ~`, `:target ~`), `of S` counts, and class, id and attribute changes in a sibling compound still restyle every sibling in reach with its subtree.
- **Checks:** `make test` passes (1,140, 1 skipped); `make ui-reference-check` matches 26 of 26 pages. UiDemo ran in a window (Wayland, `BLAZOR_NATIVE_METRICS=1`, about 25 s): its opening animation, 22 frames, then idle, first frame 245 ms under the JIT; nothing was done by hand in it, so the zones in a window were not tried; `UiDemoTests` drive them off screen.

**The third round (P17–P22), wrapped up.** UiDemo's pointer scenario, a move (`make perf`; before: P17's bench at 8f6a54a, now: P20's run):

| Per move | Before P17 | Now |
|---|---|---|
| Pure CSS, 10,000 arrows | 106 ms, 100 MB | 47.6 ms, 6.5 MB |
| Inline styles, 10,000 arrows | 84 ms, 30 MB | 33.1 ms, 2.3 MB |
| Pure CSS, 100,000 arrows | 1.03 s, 1.01 GB; the collector's pauses 196 ms | 0.50 s, 65 MB; 75 ms |
| Inline styles, 100,000 arrows | 0.78 s, 302 MB; 207 ms | 0.27 s, 18 MB; 22 ms |
| The pure CSS zones | 32 × 12, 0.7 ms of matching | 128 × 48, 0.01 ms |

P21 shared style attributes by text, P19 evaluated var() inside math functions without text, P18 rewrote transforms without painting, P20 made the zones linear; P22 was dropped (Razor's share 4–5%). What is left at 100,000 arrows: in pure CSS, style 0.41 s, of it values 0.21 s, custom properties 59 ms and substitution 61 ms, each arrow's custom properties, style, groups and transform made anew (S60's remainder), with the collector's pauses that follow what survives (75 ms, 4 gen-0 collections); by inline styles, style 0.14 s and Razor's render and diff 38 ms. In both, lavapipe's frame, 82–83 ms of drawing 200,000 rotated quads (S50), is now as large as everything but style.

**P16 result (done, 2026-12-01).** A Blazor Native window declares its opaque region, so Mutter hides what it covers: a window under one maximised over it stops getting frame callbacks within a refresh or two and is suspended 3 s later, where before it went on drawing at the display's rate for as long as it was covered. W24's inference held, for every window but a fullscreen one, which covers what is under it with or without the region.

- **The mechanism:** the seam gains `UiPlatform.SetOpaqueRegion(PixelRect?)`, a no-op by default, so Win32, X11, Android and os.net are unchanged. `WaylandPlatform` sends it as `wl_surface.set_opaque_region` with a one-rectangle `wl_region` (null for none), only when it changed. It is computed where the frame's geometry is (`UiWindowFrame.Layout`, which the host's `Fit` runs on every pass that may draw, as it does `SetWindowGeometry`), so it goes out before the present, and Mesa's commit inside vkQueuePresentKHR applies it with the frame's size (P8's note): the protocol log shows `set_opaque_region`, then the `frame` request, then Mesa's `commit`.
- **One rectangle** (`UiWindowFrame.OpaqueRegion`), by the user's choice for simplicity: a floating window with a shadow claims the window inside the shadow's margin below its rounded top corners' radius, so the title bar's 12 rows beside the corners are left out (the bottom corners are square, W14); a window without a margin (maximised, tiled, fullscreen, or a surface that cannot blend) claims the whole surface; with server-side decorations the host claims the whole surface the same way.
- **How the host knows the page is opaque** (decided here): `UiPage.CanvasOpaque`, the page's canvas background as CSS propagates it (the root's, else the body's) has alpha 255, or there is none and the painter fills the canvas white. A translucent page claims nothing. It reads the computed styles, so it is false before the page's first update: the host runs `Fit` again after the first frame's update, which is what puts the region on the first present. A restyle that makes the background translucent later is claimed one frame late, the pass's `Fit` coming before its update. The frame paints the window white under the page, so even a translucent page is drawn opaque inside it; the check is kept anyway, as the single rule for a page.
- **In a window** (the P14 probe with a fullscreen-on-an-output option, `.tmp/p16/probe`; Engineering-Notes.md, Measuring: windows here open behind the session's focused window, so each probe was put on the 60 Hz output, fullscreen from before its first buffer; the covering one then maximised and out of fullscreen there; before: HEAD's build in a worktree):

  | The covered window, spinning, under a static maximised one for 20 s | Before (no region) | After |
  |---|---|---|
  | Frames a second | 59–61 throughout (two runs) | 22–24 in the second it was covered, then 10 (the fallback), then 0 once suspended, 3.0–3.4 s later (four runs) |
  | CPU | 0.7–1.0% of a core | 0.0–0.3% while suspended |
  | When the window over it closed | — | `suspended` lifted and it drew 33–44 frames in that second, then 60 (a controlled resume, W9) |

  In one run of the four the covered window was shown again for 2.4 s while still covered, uncontrolled (the session was in use), then suspended again. The fullscreen phase before the maximise hid the covered window in the before runs too (38–39 frames in that second), and a fullscreen window over another without the region left it suspended (one run): Mutter's fullscreen handling, not read.
- **The region on each change** (`WAYLAND_DEBUG=client`): floating at 600×400, `(14, 26, 600, 388)`; maximised, `(0, 0, 1920, 1041)`; restored, the floating one again; fullscreen on the 60 Hz output, `(0, 0, 1280, 720)`; UiDemo at 1280×800, `(14, 26, 1280, 788)` on its first present; htmlview on a page with `html { background: rgba(0, 0, 255, 0.5) }`, none ever sent. The shadow and corners are drawn as before (the region changes nothing drawn); a read-back of a floating frame over grey shows them blending, and the test below holds every claimed pixel opaque. Mutter's own blending of them was not looked at: nothing here can take a screenshot of the desktop.
- **Tests** (`PlatformTests`): `TheOpaqueRegionIsTheWindowBelowItsCornersOrTheWholeSurfaceAndNoneForATranslucentPage` (the function), `TheFrameSendsTheOpaqueRegionWithItsLayout` (floating, maximised, tiled, fullscreen, a translucent page, restored), `APageIsOpaqueUnlessItsCanvasBackgroundHasAlpha` (none, the body's, the root's, alpha 0.5 and 0.99, and before the first update), `EveryPixelOfAFloatingFramesOpaqueRegionIsDrawnOpaque` (on lavapipe: every claimed pixel has alpha 255, the corner and the shadow left out have less; `BLAZOR_NATIVE_RENDER_DUMP=1` draws it to `.tmp/ui-render/frame.opaque.png`). `FrameCostTests` still allocate nothing per frame in a window frame.
- **Not tried:** tiling and a resize by the edges (no input here; only maximise and restore changed the size, W3), the server-side decorations path in a window (Mutter offers no xdg-decoration), other compositors.
- **Checks:** `make test` passes (1,148, 1 skipped); one run of four failed `CssValueTests.EvaluatingAnExpressionAllocatesNothing`, which nothing here touches (Tech-Debt S68). UiDemo ran in a window (`make window APP=UiDemo`, 8 s): its opening animation, 5 frames, the region on its first present; no input was driven by hand. Pages, CSS and text did not change, so `make ui-reference-check` was not run.

**S59 result (done, 2026-12-01).** Nested stretched flex containers lay each box out at most twice a pass, at any depth. P6 kept only a box's last content layout, so a flex item sized at one height and laid out at another (a row's item measured and then stretched to its line, a column's item sized by a layout without a height and then laid out at its main size) was laid out twice in each layout of its container, and the container itself twice in each of its own container's: each level of nesting doubled the layouts of the boxes under it.

- **Chosen: a sizing slot beside the last layout** (`LayoutMemo.Last`, `LayoutMemo.Sizing`, a `ContentLayout` each). Blink keeps a measure result and a layout result; here only the last layout's results are in the subtree, so a second slot can serve only a caller that reads nothing but the box's height and baselines and lays the box out again before anything reads the rest: `FlexLayout` marks those calls (`sizing`), the column item's layout without a height in `ContentMainSize`, and a row's first layout of an item that stretches. A sizing call takes the last layout's results when they match, else the last sizing layout's, which puts back only what the content layout left on the box itself; the layout that follows puts the subtree right, by a skip of the last layout or by a real one. P6's invariant holds: nothing but a box's own content layout writes into its subtree. The other option, laying a stretched item out once at its line's height, needs the line's height before its items are laid out and was not needed: this one bounds the repeats at two whatever the depth.
- **Baselines are in each slot** (b70c448, 28c9075 made them content layout results): a skip of the last layout now puts its baselines back too, since a sizing skip may have left a sizing layout's there. A centred column stretched by a taller sibling has another baseline at its final height; without the restore the rows around it take the sized one, which `LayoutTests.NestedStretchedFlexLaysEachBoxOutAtMostTwice` and `IncrementalTests.MemoisedLayoutMatchesAnUnmemoisedPassOnNestedFlex` catch.
- **Measured** (Release, off screen at 1280×800, diagnostics on; before: HEAD's build in a worktree, runs alternated; UiDemo's nested-flex scenario by a probe in `.tmp/` changing the deep leaf's text, the median of 200 changes after a second's warm-up):

  | Case | Before | After |
  |---|---|---|
  | UiDemo's nested flex (rows and columns four deep), a text change | 221 layouts of 106 boxes (2.08 each), at most 8; layout 0.096–0.097 ms | 135 (1.27 each), at most 2; 0.066–0.069 ms |
  | The test's fixture (six deep, centred columns, a taller sibling) | 499 layouts of 24 boxes, at most 128 | 35, at most 2 |
  | Spike page, a layout change on `body` | 3,110 layouts, 1.01 a box, at most 2; 1.94–1.98 ms | the same counts; 1.96–1.97 ms |
  | Spike page, first load | box tree 2,553,488 B | 2,944,016 B: the second slot, 64 B on each of 6,102 boxes |

  A layout change still allocates 0 B. Unmemoised, the scenario lays its boxes out 169 times each (at most 576).
- **Left:** each nested flex item is still laid out twice, sized and then at its size (29 of the scenario's 106 boxes, 38 of the spike page's); laying a stretched item out once would need its line's height first.
- **Checks:** `make test` passes (1,342, 1 skipped), also with `BLAZOR_NATIVE_POISON_BOXES=1`; `make ui-reference-check` matches 34 of 34 pages. Only layout changed, not the host or the framework, so no app was run in a window.

**S58 result (done, 2026-12-01).** An insertion or removal restyles only the siblings that can match a rule reaching them, not as far as the most-reaching rule of the document reaches for every list. In UiDemo's large list, whose rows match none of the page's structural rules (its zebra list's `.zitem:nth-child(odd)` and `.mark ~ .zitem` reached them before), appending or prepending 1,000 rows restyles the new rows alone.

- **Reach by key.** Each selector's reach (P10) is now kept per compound it reaches, with that compound's key: the id, class or tag of the compound ending the run of sibling combinators towards the subject, or none (`Selector.AddSiblingReaches`). An argument's reach whose run ends at its own subject takes the outer compound's place and key; one that ends further left (`:is(.a:first-child span) + span`) keeps its own key and reaches no further, since its element holds the outer one in its subtree. The rule set keeps the most reach for any sibling and for each key (`SiblingReaches`), and an insertion marks a sibling within 16 of the place only when one reaches it. P20's sibling target (`SiblingTarget`, the compound ending the run) is the same idea for states; its matching of the whole compound was not reused, since the compound's structural tests are what the insertion changes: reach is narrowed by keys alone, which a later class or id change restyles for on its own path.
- **Far reaches.** Past 16 on a side a reach without a key restyles the parent's subtree, as before; a keyed one lists the parent (`Document.SiblingsToCheck`), and before its next pass the style engine marks the parent's children with a key reaching that far, one walk a pass however many insertions listed it. Walking every sibling at each insertion instead would cost a long list's length per insertion.
- **Runs attached last first.** `DomRenderer` attaches a run of rows each before the one attached just before it, so each insertion but the first meets new rows after it. An insertion or removal just before the element inserted last since the last pass (`Document.LastInserted`) marks nothing after the place: that insertion marked what follows it under the same rules. Measured apart (the probe below), on this page the keys alone already restyle 1,002 elements for either change, and the last insertion alone restyles 1,003 for an append (the old last row, which `.zitem:last-child` reaches, being keyless then) and still 12,003 for a prepend; the keys alone spend 0.36–0.38 ms of style on an append in the check walk over the list, both together 0.27–0.29 ms. Both are kept: the last insertion is what keeps an append to a list whose rows do match (the zebra list) from restyling the list.
- **Before and after** (Release, off screen at 1280×800, diagnostics on; a probe in `.tmp/` driving the Tests tab's large list by keys as the render dump does; each round from "10,000 again", rounds 2–7 of 8; before: the previous commit, the same probe):

  | Change | Before | After |
  |---|---|---|
  | Append 1,000 rows to 10,000 | 11,003 restyled, style 1.72–2.03 ms | 1,002 restyled, 0.27–0.29 ms |
  | Prepend 1,000 rows to 11,000 | 12,003 restyled, 1.90–2.16 ms | 1,002 restyled, 0.35–0.51 ms |
  | Shuffle 12,000 rows | 12,003 restyled, 2.73–3.44 ms | 11,999–12,001, 2.33–2.41 ms: every moved row is an insertion |

  The two elements beside the rows are the button pressed and the one the focus left.
- **Tests:** `InvalidationTests.AnInsertRestylesOnlyTheSiblingsThatCanMatchARuleReachingThem` counts: with `.zitem` and `.other` rules, an insertion into a list of other items restyles 1, a run of 50 attached last first at either end 50, an append of 50 to the `.zitem` list 51, a prepend every item. `KeyedStructuralRulesRestyleWhatAFullRestyleWouldAsSiblingsGainKeys` compares with a full restyle for 13 keyed rules (`nth` from both ends, `:last-of-type`, `~`, `+`, a compound left of `+`, `:not()`, `of S`, `:is()` with a `+` inside, a compound in an ancestor's place, an argument whose run ends left of its subject, an id) on a short list and one of 40 items: runs inserted last first at the start, middle and end; an item inserted and a sibling 1, 2, 5 or 20 away given a tested class, before the restyle and after; an insertion before one inserted just before, with a later sibling removed between, and before one inserted before the last pass; an id given; items removed. It fails with the listed parents left unchecked (5 rules), with keyed reach left out (9), with an argument's reach given the outer key (the `:is(.a:first-child span) + span` rule), and with `LastInserted` kept across passes (5; and `li:empty + li` of P10's test). `AnInsertOrRemoveRestylesOnlyTheSiblingsTheSelectorsReach` now restyles the 103 items of a prepend to an `li:nth-child(odd)` list, not the list too.
- **Checks:** `make test` passes (1,356, 1 skipped); `make ui-reference-check` matches 34 of 34 pages. Neither a platform nor the host changed, so no app was run in a window.

**S56 result (done, 2026-12-01).** Matching `~` and `:nth-child(… of S)`/`:nth-last-child(… of S)` across a long list is linear in a style pass, where each element walked every earlier (or later) sibling; and a class, id or attribute change tested left of `~` or `+` restyles only the later siblings that can match what the rule reaches, where it restyled every one with its subtree.

- **Answers carried forward** (`Css.SiblingScans`, kept by the document, begun and ended by `StyleEngine.Style`; `StyleEngine.UseSiblingScans`). Per selector and compound left of a `~` (an `of S`: per argument list and end) and per parent, the pass keeps the child asked last and its answer: whether a sibling before it matches the left compound, or how many before (after) it match S. The next child asked carries that answer forward over the siblings between, so matching a list in order tries each child once per rule. The first child asked walks, as before. A child asked before the last one (an `of S` counted from the end matches its argument against later siblings first; a `~` left of another `~` walks back over its candidates) turns that parent's slot into a scan by position (`Element.Positions`, P10) for the rest of the pass: the first child matching, or the counts up to each position, numbered once. P20's lookup by state is tried first, unchanged. The scans hold only while nothing changes, so outside a pass (queries, tests) matching walks; slots and count arrays are kept from pass to pass and a warm pass allocates nothing. A first version scanned by position always and cost a single append to 10,000 rows twice the walk (0.20 against 0.10 ms), the children being numbered again after each insertion; carrying the previous answer needs no positions.
- **Sibling targets per name.** P20's targets (`SiblingTarget`, the compound ending the run of sibling combinators towards the subject) are now kept per class, id and attribute in the invalidation index beside the scope each name reaches untargeted (`StyleInvalidation.NameReach`). A change marks the later siblings (or the next) that can match a target, its state tests taken as true, matched with the sibling scans on; one that cannot now is restyled by its own change if one makes it match, as for states and for S58's keys.
- **Found:** a class, id or attribute change inside an nth's `of S` whose argument relates other siblings (`li:nth-last-child(odd of :not(.a ~ *))`) restyled every sibling but the element changed, though its count reads its later siblings' S: `Invalidation.AllSiblings` now marks the element too. It predates this change (it failed with the walk too).
- **Before and after** (Release; a probe in `.tmp/s56probe`, P10's having not been kept: a list of n items, each with a span, styled, then n more appended or prepended and the style timed; µs per row, median of 5 after a warm round; the class change: 7 rounds):

  | Rule | Append 1,000 | Prepend 1,000 | Append 10,000 | Prepend 10,000 |
  |---|---|---|---|---|
  | `.x ~ li` (no `.x`), before | 6.53 | 8.81 | 98.3 | 125.3 |
  | after | 0.26 | 0.47 | 0.29 | 0.48 |
  | `li:nth-child(odd of .sel)`, before | 1.15 | 1.68 | 14.2 | 19.0 |
  | after | 0.27 | 0.71 | 0.31 | 0.72 |
  | `li:nth-last-child(odd of .sel)`, before | 1.83 | 1.80 | 32.0 | 30.9 |
  | after | 0.74 | 0.55 | 0.75 | 0.49 |

  A class `.a` given to the second of 1,000 (10,000) items with `.a ~ .b`, every 100th item a `.b`: 1,996 (19,996) elements restyled in 0.20 (4.76) ms of style before, 20 (200) in 0.014 (0.17) ms now; the marking itself takes 0.025 (0.082) ms, from 0.003 (0.050), matching each later item against `.b`. One row appended to 10,000 with `.x ~ li`: 0.115 ms of style, 0.103 before (the first row asked walks, as before, and the pass's lookups cost the rest).
- **Tests:** `InvalidationTests.SiblingScansMatchAsTheWalkDoesAndChangesRestyleWhatAFullRestyleWould`: 18 rules one at a time (`~` at the subject, in an ancestor's place, chained, after `+`, in `:is()`, with an id and an attribute left of it, `of S` from both ends with `~` and `:not(… ~ …)` inside, `of S` left of `~`, `::after`, `:not()` before `>`), on a list of 60 items, some holding lists of 12, and a list whose first `.a` is the 21st item: classes toggled near the start, in the middle and at the end, an id and an attribute given and taken, items inserted and removed. After each the incremental restyle equals a full one, and a full one with the scans equals one walking. It fails with a `~`'s positional answer counting the element itself, with an `of S` carried forward without the one asked last, with a positional count including the element, with a `~` carried forward without the one asked last, and with the targets left unmarked. `MatchingALongListTriesEachSiblingOnceAPassPerSelector` counts the siblings tried (`SiblingScans.Tried`, with the diagnostics on) for `.x ~ li` and `of S` from both ends on 2,000 items: at most 4 a row for a full restyle, an append and a prepend of as many again, and over 2 million walking. `AClassIdOrAttributeChangeRestylesOnlyTheSiblingsItsRulesCanMatch`: in 200 items, a class, an id and an attribute given to the second restyle the 10 `.b` items (alone, or with their spans where a value inherits or the rule reaches them), and 396 elements with the targets off. `ASubjectOnlyChangeRestylesOneElementAndAnUntestedAttributeNone` now expects 7, the two `.later` siblings and not every later one.
- **S58 kept:** UiDemo's large list (S58's probe, rounds 2–7) still restyles 1,002 elements for an append or a prepend of 1,000 rows, in 0.28–0.43 and 0.35–0.45 ms of style; a shuffle 11,999–12,001 in 2.51–2.64 ms.
- **Left (S56, Later):** answers last one pass, so a pass restyling one element late in a long list tries every sibling before it per rule, as walking did; rules whose left compounds name ids scan rather than look the id up; a name tested left of `~` in several rules walks the later siblings once per rule.
- **Checks:** `make test` passes (1,376, 1 skipped); `make ui-reference-check` matches 34 of 34 pages. Neither a platform nor the host changed, so no app was run in a window.

**S60 result (done in part, 2026-12-01).** Custom properties are layers held by the element, a style object is kept whenever its values are, and a `::before`, `::after` or marker reading none of what changed is not matched or cascaded again. A pure CSS move of UiDemo's pointer scenario at 100,000 arrows allocates 488 B an arrow (from 650 B) and takes 0.35–0.37 s (from 0.48–0.52 s); what it still allocates is the transform that changed and the immutable style made around it (Tech-Debt S60, kept for that).

- **Layers** (`CustomProperties.Layer`). An element that declares custom properties gets a layer of its own over its parent's set, not a merged copy: the parent's set itself when its own add nothing, its previous layer when over the same set, else a new 48 B layer over its previous arrays. An arrow's merged copy (its own `--x` over its row's `--y` and the field's eight, 216 B) is now that layer. A lookup walks the layers; past 8 a layer goes over a merged copy of the rest, so lookups stay short and only a deep page pays a copy. Sets compare by identity as before (children restyled, the matched-properties cache's key, the text path's cache).
- **Held by the element** (`Element.CustomProperties`). A style no longer holds a set, so `Values` keeps the previous style object whenever its groups are the same, whatever the custom properties: an element that only inherits a changed set and whose values stay allocates nothing. The matched-properties cache keeps each style with the set it was computed under; a hit takes the element's previous layer where it is the same, so its children are not restyled for a copy. Children follow when the set's identity changed, compared beside the style (`Visit`).
- **Generated styles kept** (`GeneratedKept`). An element restyled from its parent alone (no change of its own, so its pseudo-elements match the same rules) keeps each generated style whose inputs are the same: the element's inheriting groups and flex-ness the same objects and none an animation's own, its custom properties the same or not read by the generated style (`ComputedStyle.ReadsCustom`, which replaces P19's `CustomProperties.Empty`), and every group the same where the generated style took one with `inherit`. Each arrow's `::after` was matched and cascaded on every move (P19 kept its object, not its work).
- **Keywords.** `initial`, `inherit`, `unset` and `revert` on a custom property now act as CSS Variables 1 §2 says (invalid; the parent's value), resolved while merging the layer; before, their text was pasted where var() stood, so `--a: inherit` made `width: var(--a)` `width: inherit`. Found while writing the layers' tests (one `TypedSubstitutionTests` case had pinned the old result).
- **Transforms in place: not done.** The task's idea of reusing the transform object when its group is kept does not arise: an arrow's group is never kept, as its transform is the value that changed. Rewriting it in place needs styles owned by their element (S60's remaining fix): `ComputedStyle.Compare`, transitions and the boxes holding a style until `RefreshStyles` all read the style before.
- **The text path's parse** (S60's third lead) was not done: the scenario substitutes every var() typed, and a parse is paid once per new substituted text, not per element.
- **The bench:** `POINTERBENCH_TYPES=1` adds each count's bytes by type, from `GCAllocationTick` (Engineering-Notes.md).
- **Before and after** (`pointerbench`, Release, off screen on lavapipe; before: a worktree at dff49dd, three runs `.tmp/s60/before-*.txt`; and its `make perf`, `.tmp/s60/base/.tmp/perf/20261201-142044-dff49dd-dirty.txt`; after: four runs, `.tmp/s60/element-1.txt`, `after-*.txt` and `make perf`'s `.tmp/perf/20261201-141958-dff49dd-dirty.txt`; times as ranges, bytes exact):

  | Per move | Before | After |
  |---|---|---|
  | Pure CSS, 100,000: the move | 0.48–0.52 s, 64.9 MB; the collector's pauses 70–81 ms, 4.1 gen-0 collections | 0.35–0.37 s, 48.8 MB; 55–58 ms, 3.1 |
  | Pure CSS, 100,000: style | 390–424 ms | 260–277 ms |
  | its custom properties | 42–62 ms, 20.0 MB | 16–25 ms, 4.8 MB |
  | its var() substitution (100,001 typed) | 56–69 ms, 13.6 MB | 63–75 ms, 13.6 MB |
  | computing values besides; the cascade | 202–223 ms, 31.2 MB; 18–20 ms | 123–126 ms, 30.4 MB; 11 ms |
  | Pure CSS, 10,000: the move; style | 45–49 ms, 6.5 MB; 32–34 ms | 34–36 ms, 4.9 MB; 21–22 ms |
  | Inline styles, 100,000 and 10,000: the move | 0.28–0.30 s; 35 ms | 0.27–0.28 s; 32–36 ms |
  | First load's style: the spike page; the 10,000-row page | 2,215,952–2,222,144 B; 1,923,392 B | 2,213,344–2,219,536 B; 1,843,432 B (a style is 8 B smaller) |

  By type at 100,000 (`POINTERBENCH_TYPES=1`), what an arrow allocates, worked out from the fields: before, its merged custom properties (32 B, a 72 B names array, a 112 B values array), its style (40 B), groups array (152 B), transform group (120 B) and transform (136 B); after, a 48 B layer, a 32 B style (no set), and the rest as before. Substitution reads three layers (the arrow's, its row's, the field's) where it read one merged array: its time is within the runs' spread of before, 5–10 ms more in most. The inline mode is unchanged: its arrows are restyled by their own style attributes, so their `::after` is still cascaded (Tech-Debt S80: a probe keeping them took that mode's style from 138 to 36 ms a move at 100,000; done since, S80 result below). Layout, paint, the eased frames, razortasks, the rows page and the spike page's changes are unchanged within the runs' spread, and still allocate 0 B per change.
- **Tests** (`CustomPropertyTests`):
  - `CssWideKeywordsOnACustomPropertyActAsCssVariablesSays` (13 cases, typed and as text, the element and its `::after`): inherit, unset, revert and upper case take the parent's value, initial the fallback, the later declaration wins, `!important` over a later initial, nothing to inherit is invalid, a var() whose custom property is invalid takes its fallback.
  - `ChangesRestyleToWhatAFreshStyleGives`: after each of 27 changes, every element's styles (own, `::before`, `::after`, marker) and custom properties equal a fresh style of the same document by a new engine from no styles: a chain of 12 elements each declaring its own (past the merge depth), a list of items with and without their own `--x`, inherit, initial and unset on them, fallbacks, a `::before` taking `margin-left` with `inherit`, a `::after` reading `--x`, list markers, flex and em sizes from var(), classes on the list setting custom properties only (so items are restyled from their parent alone). Fails with the generated styles kept though they read a changed set, kept though they take a changed group with `inherit`, kept though an inheriting group changed, with children not restyled for a new set, and with a cache hit keeping the element's old set or taking another element's layer over another set.
  - `ACustomPropertyChangeOnAListAllocatesOnlyTheNewLayers`: a change on the parent of 1,000 items, warm: items that only inherit keep their style objects, 0 B; items with their own `--x` get a new layer over the same arrays, at most 56 B each, and keep their styles and both generated styles (one reading `--x`, one reading none).
  - `UiDemoTests.APureCssMoveAllocatesWithinItsBoundPerArrow` bounds 560 B an arrow (492 B measured at 240 arrows, from 668 B).
  - `InvalidationTests`, `StyleAttributeTests` and `TypedSubstitutionTests` compare custom properties by content beside the styles.

**S80 result (done in part, 2026-12-01).** An element restyled by its style attribute alone keeps its `::before`, `::after` and marker styles without matching or cascading them again when nothing they read of the element changed, as S60 made a restyle from the parent alone do. UiDemo's inline mode at 100,000 arrows, where each move changes every arrow's style attribute, takes 34 ms of style a move instead of 139 ms, and the move 0.17 s instead of 0.27–0.28 s.

- **Why it is safe.** A pseudo-element's style depends on which rules match it, what it inherits from its element, and the custom properties it reads. A style attribute takes no part in a pseudo-element's cascade (its declarations are the element's alone), and changes what matches only through a selector testing `style`. So when the element's only mark is its style attribute's and no selector tests `style`, the element and its pseudo-elements match what they matched; S60's checks then cover the rest (`GeneratedKept`): the element's inheriting groups and flex-ness the same objects and none an animation's own, the custom properties the same or not read by the generated style, and every group the same where it took a value with `inherit`.
- **The reason a mark was made** (`NodeFlags.StyleAttributeOnly`, beside `SelfStyleDirty`; `NodeFlags` is a `ushort` now). `StyleInvalidation.AttributeChanged` sets it for a change of `style` that reaches the element alone, when the rule set tests `style` nowhere and the element was not marked for restyle before or was marked only so. Every other mark goes through `Node.MarkDirty`, which clears it when it marks for restyle: a class, id, attribute or state change, a sibling's, an insertion, an animation's children. An ancestor's mark of its subtree restyles the element as a subtree, which keeps nothing. The style pass reads it (`Visit`'s `matchUnchanged`) and clears it with the other style flags. A class, id, attribute or state change of the element's own still matches and cascades its pseudo-elements, whether or not a pseudo-element's rule tests it (Tech-Debt S80, shrunk to that).
- **Before and after** (`pointerbench`, Release, off screen on lavapipe, three runs each; before: the previous commit, `.tmp/s80/before-*.txt`; after: `.tmp/s80/after-*.txt`; times as ranges):

  | Per move | Before | After |
  |---|---|---|
  | Inline styles, 100,000: the move | 0.27–0.28 s, 17.8 MB; the collector's pauses 24–25 ms | 0.17 s, 17.8 MB; 24–26 ms |
  | its style | 139 ms, 1.11–1.14 MB | 34 ms, 1.10–1.14 MB |
  | matching; cascade; computing values besides | 8.4 ms; 8.0–8.4 ms; 88–89 ms | 5.0–5.3 ms; 0.4 ms; 4.6–5.1 ms |
  | Inline styles, 10,000: the move; style | 33 ms; 16–17 ms, 0.67–0.68 MB | 23 ms; 6.4–6.6 ms, 0.78–0.82 MB |
  | Pure CSS, 10,000 and 100,000: the move | 36 ms; 0.36 s | 36 ms; 0.36–0.37 s |

  The rest of style (32–33 ms before, 23–25 ms after) is the walk and the shared-style cache's lookups. Matching still runs for `::before`: an arrow has none, and a null generated style is not kept, since it may be null for a reason it does not record (no rule, or `content: none`). The 10,000 inline mode's style bytes rose because its moves found fewer styles in the matched-properties cache (7,361–7,516 hits a move against 7,848–7,889), which generated styles never touch: the bench warms for a second and its measured points continue from the warm-up's count, so faster moves measure other points (9,981–9,983 edits a move against 9,986–9,990) at another point of the cache's clearing (Engineering-Notes.md, Measuring). At 100,000 the hits (96,462–96,573 against 96,455–96,560) and bytes are as before. The eased frames and the other scenarios are unchanged within the runs' spread.
- **Tests:** `CustomPropertyTests.GeneratedStylesFollowAStyleAttributeChangeAsAFreshStyleDoes`, with and without a rule testing `style`: after each of 24 changes every style equals a fresh style of the document. A style attribute changing an inherited value (`color`), a custom property `::after` reads and one it reads beside a value it does not, a value it does not read (and with `[style]` tested, one the rule matches), a non-inherited value `::after` takes with `inherit`, the font size its `em` reads, flex-ness, a list item's colour, marker type and display; and a transform alone in the same pass as a change of what `::after` matches, before and after it: a class, `:hover`, an attribute `::after` shows with `attr()` and its rule tests, the parent's class, the previous sibling's class, several style changes around a class. Without the rule the `::after` reading nothing changed keeps its object. It fails with `MarkDirty` leaving the flag (a class after the style attribute), with the flag set though `style` is tested, with it set over an earlier mark of another kind (a class before the style attribute), and with every self-restyle keeping the generated styles (the probe S60 made).
- **Found:** generated content showing `attr(style)` does not update its text when the style attribute changes without a layout (Tech-Debt S81); it predates this change. Fixed since: `EngineReads` lays out for `style` too when generated content shows it (`IncrementalTests.AnAttributeLayoutReadsLaysOutAgain`).
- **Checks:** `make test` passes (1,394, 1 skipped); `make ui-reference-check` matches 34 of 34 pages. Neither a platform nor the host changed, so no app was run in a window.

**S64 result (done in part, 2026-12-01).** Where the platform has no signal of its own from the display (os.net, Win32, X11, Android), each frame of continuous motion is drawn once the one before it is shown (VK_KHR_present_wait), so it shows a refresh after its present rather than behind FIFO's queue. Wayland keeps P8's frame callbacks: present wait shows a frame sooner there, but halves the rate while Mutter paints early in the refresh (Tech-Debt S82). Nothing here runs the new default path unforced; os.net's guest is its first user (S64 kept for that).

- **The mechanism:** a device made to present enables VK_KHR_present_id and VK_KHR_present_wait with their feature structures where it offers both extensions and both features (`Gpu.PresentWait`, asked through `vkGetPhysicalDeviceFeatures2`, a 1.1 call; lavapipe offers neither, RADV both); without them it is made as before. Each present that reaches the surface carries the next id of its swapchain, from 1 on each new swapchain (`PresentIds`). The host chooses the pacing once (`UiHost.Pacing`): the platform's own where it has one (`UiPlatform.PacesFrames`, Wayland's), else present wait where the device has it, else none, as before. With present wait the loop, once a pass may draw, waits until the last present is shown (`UiScreen.WaitForShown`), at most `FramePacer.FallbackMilliseconds`, before it samples animations and draws, so the frame's content is as fresh as it can be; each present is waited for once, so an idle page or a pass after a shown frame does not wait. The platform is then not told of presents, so its pacing never starts. `BLAZOR_NATIVE_PACING=display|present-wait|none` picks one, for comparing; MAILBOX stays wherever the platform prefers it, but for `none`.
- **Measured** (`BLAZOR_NATIVE_METRICS`, which now gives the refreshes that showed a frame and the time from its present to then, where the device has present wait: a thread waits for each id, `ShownMeter`, Engineering-Notes.md, Measuring; Mutter, its 120 Hz output, RADV, the window visible in these runs):

  | htmlview, `1-engine/common/tests/reference/motion/motion.html`, 1280×760, three intervals of 2 s | Frames per 2 s (refreshes showing one) | Present to shown, median (p90) |
  |---|---|---|
  | Frame callbacks, MAILBOX (Wayland's default) | 240–241 (239–241) | 14.1–16.0 ms (14.3–16.5) |
  | Present wait, FIFO (the other platforms' default, forced) | 239–241 (239–240) | 8.29–8.31 ms (8.32–8.33) |
  | Present wait, MAILBOX (forced) | 239–241 (239–241) | 8.31–8.32 ms (8.34–8.35) |
  | None, FIFO (as before on the other platforms; image wait 8.05 ms) | 241–242 (239–241) | 21.1–21.2 ms (21.1–21.2) |

  Neither pacing draws a frame that is not shown, and both draw at the display's rate; present wait shows each frame 6–8 ms sooner than the frame callbacks, and 13 ms sooner than FIFO. But on Wayland it can miss Mutter's paint: a probe (`.tmp/s64/probe`, 800×460, eight runs of 8 s alternated) drew 120–121 frames a second at 8.27–8.32 ms after the first second in every run (105–106 frames, p90 15–16 ms, in the first), while the frame callbacks drew 119–121 every second at 13.3–16.4 ms, falling about 0.4 ms each second as Mutter's paint moved later. With two windows animating at once present wait drew 59–80 frames a second at 16.5–16.6 ms for the first 1–4 s (two runs), the callbacks 119–121 throughout at 13.6–17.4 ms; and one single-window run drew 53–72 a second for 6 s. UiDemo's 180 ms opening drew 18 frames by the callbacks (18.1 ms to shown), 9 by present wait (16.1 ms) and 20 by FIFO (25.8 ms, p90 33.2). The cause, from the times: Mutter sends the frame callback when it paints, early in the refresh by its estimate of its own render time, so a frame drawn then has a whole refresh to reach the next paint; present wait returns after the flip (Mesa completes the id on wp_presentation's `presented`), leaving what is left of the refresh before that paint, which while the estimate is large is less than a frame needs. The callbacks' frames show 5–8 ms later but never at half the rate, so Wayland keeps them.
- **Hidden and resized, present wait forced** (the probe, MAILBOX): minimised, 10 frames a second (each wait gives up after 100 ms; Mutter discards a hidden frame when the next commits, so the meter reads about 101 ms) until Mutter suspended it about 3 s later, then none (P14); maximised and restored, 95–120 frames in the seconds of the change, 8.3 ms to shown, laid out at 1920×1001 and back.
- **The open question** (S64: frame loops besides the presenter's): `UiHost.Show` is the only one; every app's window runs through it (`UiHost.Run`, Razor's `RazorHost`, htmlview), and the wait is in it. htmlview's `--frames` and `--changes` (`UiPage.MeasureFrames`, `MeasureGpuByKind`, `MeasureChanges`) present back to back on purpose, to time the app thread, and stay unpaced. os.net's platform has no loop of its own (`OsNetPlatform.Wait` takes input).
- **Tests** (`PresentWaitTests`): `PresentWaitIsUsedOnlyWithBothExtensionsAndBothFeatures`; `EachPresentThatReachesTheSurfaceTakesTheNextIdAndIsWaitedForOnce` (an out-of-date present takes no id, a suboptimal one does, a new swapchain counts from 1); `TheHostPacesByThePlatformElsePresentWaitElseNothing` (nine cases with the variable); `ADeviceToPresentEnablesPresentWaitWhereOfferedAndIsMadeWithoutIt` (lavapipe and the machine's GPU, at 1.3 and kept to 1.1: here lavapipe without, RADV with, both made; a device without a swapchain never asks).
- **Not tried:** os.net's guest, Win32, X11, Android (S64, W1, W20, W22); input to shown by hand (no input is driven here; the metrics' input to presented plus present to shown would give it); the 60 Hz output; other compositors.
- **Checks:** `make test` passes (1,406, 1 skipped). In a window (`make window APP=UiDemo`, 6 s, each pacing; htmlview and the probe as above): no input driven by hand; windows covered by the session in use fell to 10 frames a second under either pacing, as P8's fallback. Pages, CSS and text did not change, so `make ui-reference-check` was not run.

**W23 result (measured, not done, 2026-12-01).** A component's frame callback that changes nothing is still paced by the host's 16 ms wait, not by the display: the fix the row proposed, a frame callback asked for on a commit without a buffer, is answered by Mutter but does not pace.

- **The probe:** a static page in a Wayland window whose `UiPage.WantsFrame` is always true and whose `BeforeFrame` only records the time, as a `requestAnimationFrame` chain that measures and changes nothing; Mutter, its 120 Hz output, RADV, three runs of 6 s.
- **Before** (as committed): 62–63 callbacks a second, 16.07–16.10 ms apart (median; p5 16.04–16.07, p95 16.37–16.51), unaligned to the display; no frame presented after the first.
- **Tried:** after a pass that drew nothing while the page wanted a frame, `wl_surface.frame` and `wl_surface.commit` without a buffer, the next pass waiting for its `done` as for a present's (`FramePacer`). 750–1,240 callbacks a second: Mutter answered 8–10 requests in a row within a round trip (0.03 ms, the `done` time the current millisecond), then one at the next refresh, 8.0–8.3 ms later (about 110 a second). So the change was not kept, and the 16 ms wait stands (Tech-Debt W23, Engineering-Notes.md, Platforms).
- **Not tried:** pacing by time (the last frame callback's time and wp_presentation's refresh interval, with a commit timed by wp_commit_timing_v1 or a host timer), or a fifo-v1 barrier, which needs the surface's one wp_fifo_v1 that Mesa's WSI may hold; the 60 Hz output; other compositors.

**P27 result (done, 2026-12-05).** Every pipeline the renderer makes goes through one `VkPipelineCache` per device, loaded at startup from bytes the platform keeps and saved back when it gained entries (§8 has the decisions). S124 stays open: no PowerVR or other small GPU is here, so whether its driver fills a pipeline cache is not known (lavapipe's does not, below).

- **The mechanism:** `UiDevice.Create(…, pipelineStore)` opens the cache from the store's bytes under the device's key (`pipelines-VENDOR-DEVICE`) before any pipeline exists; `GraphicsPipelines.Create` passes it to `vkCreateGraphicsPipelines` and times each creation. `UiDevice.SavePipelineCache` gets the data (`vkGetPipelineCacheData`) only when pipelines were made since the last save and the data's size changed, wraps it, and hands it to the store. `UiHost.WithDevice` gives the device the platform's store (`UiPlatform.PipelineStore`, null by default) and saves at exit; `UiHost.Show` saves after the first frame. The file store (`PipelineCacheFolder`, BlazorNative.Platform) writes a file beside the old one, flushes it to disk, and renames it over the old, so a reader sees one whole file or the other. The engine knows no path: 1-engine has only the interface. Nothing runs per frame; the only allocations are the file's bytes, at startup and at the two saves.
- **A bad file** is dropped before the driver sees it (`PipelineCache.Check`): too short or another magic ("not a pipeline cache file"), another version, a length that disagrees ("truncated"), a hash that disagrees ("corrupt"), no or a malformed Vulkan header, another vendor or device ("another device's"), another `pipelineCacheUUID` ("another driver's", which is how a driver update shows). A file that passes but that `vkCreatePipelineCache` refuses is dropped too. The app prints `APP: the pipeline cache at PATH was dropped (REASON): its pipelines are compiled again`, starts with an empty cache, and the next save writes a good file over the bad one. A store that throws leaves the device without a store.
- **What an app prints** (UiDemo, headless, twice from an empty folder): `the pipeline cache: none yet at ~/.cache/blazor-native/uidemo/pipelines-1002-7550.bin`, after the first frame `5 pipelines made in 0.7 ms; 65 KiB saved to …`, at exit `5 pipelines made in 0.7 ms, none new`; the second run `65 KiB loaded from …`. Without a store, the exit line is `N pipelines made in X ms, no pipeline cache kept`.
- **Measured** (UiDemo headless for 2 s, the time `vkCreateGraphicsPipelines` took for all its pipelines, three runs each, `.tmp/p27-measure.sh`; `MESA_SHADER_CACHE_DISABLE=true` turns Mesa's own disk cache off, `BLAZOR_NATIVE_PIPELINE_CACHE=none` ours):

  | Driver, pipelines | Neither cache | Mesa's disk cache only | This cache only |
  |---|---|---|---|
  | RADV (RX 9070 XT), 6 | 75.7–79.6 ms | 0.6 ms | 0.2–0.5 ms |
  | lavapipe, 5–6 | 44.5–45.4 ms | 44.4–45.6 ms | 44.2–45.3 ms |

  RADV's compiles are about 13 ms a pipeline once nothing caches them; its file is 65 KiB after the first frame's 5 pipelines and 69 KiB with the sixth, which one run makes after the first frame and saves at exit. P9's 2–5 ms on RADV was Mesa's disk cache at work; a driver without one, or with it off, pays the compile at every launch, which is the PowerVR's case. lavapipe gains nothing: its pipeline cache data is its 32-byte header alone, and it keeps no disk cache of pipelines, so its 44–45 ms (P9 measured 12–16 ms, before the shaders grew) is paid at every launch either way.
- **Tests** (`PipelineCacheTests`, 17): the envelope and header checks, each way a file can be wrong; on lavapipe a cache saved by one device and loaded by the next, which draws the same and saves nothing new; a corrupt, truncated, cut-at-the-header, random, other-vendor, other-device and other-driver file each dropped with its reason, the frame drawn and a good file saved over it; noise under a good header passed to the driver without harm; a failing store; no store; a device lost after making its pipelines, whose cache is not saved, the next device loading again and saving at exit; the user's folder from `XDG_CACHE_HOME`, `HOME` and the variable; a folder store's whole-file replace. The tests' apps keep their caches under `build/test-results/pipeline-cache` (`TestEnvironment`), not in the user's folder.
- **For os.net:** its platform keeps no cache until it overrides `UiPlatform.PipelineStore`, so nothing changes for it but two things: pipelines are created through an (empty) `VkPipelineCache` instead of `VK_NULL_HANDLE`, which its Vulkan path must accept, and the host prints one more line at exit (`N pipelines made in X ms, no pipeline cache kept`). A store of its own is an `IUiPipelineStore`, or a `PipelineCacheFolder` on a writable folder.

**P23 result (done, 2026-12-05).** Every pipeline's fragment shader is held to a size budget by a test in `Test`, measured as a driver sees it (§8).

- **The measure:** `ShaderSizeTests` takes each pipeline the renderer can create from `UiRenderer.PipelineVariants()` (a name, the fragment shader's shipped SPIR-V, its specialization constant), runs `spirv-opt --set-spec-const-default-value 0:N --freeze-spec-const --fold-spec-const-op-composite -O` on it through stdin and stdout, and counts the result's instructions, blocks (`OpLabel`), divisions (`OpFDiv`) and `length()` calls. It fails when a variant is over its budget or when the renderer has a variant without one. Its counts equal the throwaway `glslc -DTESTS` measurements of §1.4 for `Tests` 0 (3,433 / 555); for `Tests` 3 they are 3,824 / 601 against §1.4's 3,830, the folding order differing slightly.
- **Baseline and budgets** (instructions / blocks / divisions / `length()`; the budgets are the instructions):

  | Fragment shader, tests | None | RoundedClips | Transforms | Both |
  |---|---|---|---|---|
  | Quad | 3,433 / 555 / 134 / 41 | 3,797 / 601 / 146 / 49 | 3,481 / 557 / 134 / 41 | 3,824 / 601 / 146 / 49 |
  | Glyph | 148 / 9 / 0 / 0 | 516 / 53 / 12 / 8 | 321 / 25 / 0 / 0 | 664 / 69 / 12 / 8 |
  | Image | 301 / 42 / 3 / 0 | 667 / 86 / 15 / 8 | 381 / 42 / 3 / 0 | 725 / 86 / 15 / 8 |

  The rounded clips cost every shader about 365 instructions: `clipCover` inlines `roundedBox`, whose four corners each inline `ellipse` (P24).
- **Lavapipe's GPU time per kind** (`Perf` on 4a35d27, `.tmp/perf/20261205-154456-4a35d27.txt`, and pagebench `--frames 200` on four reference pages that have the kinds the spike page lacks, two runs each; medians in ms, 1280×800):

  | Page | Clear | Fills | Gradients | Borders | Shadows | Glyphs | Images | All |
  |---|---|---|---|---|---|---|---|---|
  | Spike page | 0.150 | 0.612 | — | 0.175 | — | 0.229 | — | 0.755 |
  | 13-shadows | 0.139–0.148 | 0.558–0.560 | — | 0.165–0.170 | 0.310–0.313 | 0.172–0.179 | — | 0.757–0.771 |
  | 15-border-styles | 0.141–0.142 | 0.560–0.565 | — | 0.177–0.181 | — | — | — | 0.591–0.599 |
  | 51-background-gradients | 0.139–0.141 | 0.580–0.581 | 1.143–1.154 | 0.164–0.175 | — | — | 0.222–0.233 | 1.635–1.639 |
  | 27-rounded-clips | 0.136–0.138 | 0.676–0.680 | 0.214–0.217 | 0.179–0.181 | 0.185–0.186 | 0.187 | 0.173 | 0.744–0.745 |
  | 11-transforms | 0.138–0.147 | 0.578–0.580 | — | 0.188–0.191 | — | 0.171–0.172 | — | 0.618–0.619 |

  pointerbench's transformed arrows (`Perf`): 10,000 arrows 13.0–15.6 ms of GPU a frame, 100,000 84.5–84.9 ms. Draws: the spike page 30, 13-shadows 18, 15-border-styles 1, 51-background-gradients 4, 27-rounded-clips 19, 11-transforms 12 (P25 must keep these).
- **Needs:** `spirv-opt` for `Test` (README.md, Building). A newer SPIRV-Tools may fold a few instructions differently; the test then prints every size, and a budget is re-measured, not raised blindly.

**P24 result (done, 2026-12-05).** Each piece of `quad.frag`'s maths is inlined once, with the same pixels. The quad pipelines are less than half their size.

- **The changes:**
  - `sidePaint` selects the side's arguments (along, across, length, width) and calls `borderPattern` once.
  - `roundedBox` works out the four corners' centres and their "radii's rectangle holds p" tests as vectors, takes the first corner that holds p in today's order (top left, top right, bottom right, bottom left), and calls `ellipse` once. The prototype's quadrant (§1.4) was not used: a corner may reach past the middle when its neighbour's radius is small.
  - The nearest side's and the next side's paint come from a loop of two passes over one `sidePaint`, and an outer or inset shadow's cut and sharp shape from a loop over one `roundedBox`. A driver may unroll them again, which costs it what today's code did.
  - Left as they are: the side and next-side searches (loops, one copy each), `clipCover`'s loop (one `roundedBox`), the border's outer and inner `roundedBox` (two boxes every border pixel needs).
- **Sizes** (`ShaderSizeTests`, instructions / blocks / divisions; the budgets tightened to them):

  | Variant | Before | After |
  |---|---|---|
  | Quad, tests None | 3,433 / 555 / 134 | 1,591 / 220 / 39 |
  | Quad, RoundedClips | 3,797 / 601 / 146 | 1,839 / 242 / 42 |
  | Quad, Transforms | 3,481 / 557 / 134 | 1,659 / 222 / 39 |
  | Quad, both | 3,824 / 601 / 146 | 1,886 / 242 / 42 |
  | Glyph, RoundedClips; both | 516; 664 | 495; 643 |
  | Image, RoundedClips; both | 667; 725 | 646; 704 |

  Each kind alone (the kind forced, a throwaway in `.tmp/`, `Tests` 0): fill 362 → 275, gradient 492 → 402, border 2,521 → 963, shadow 820 → 546. The rounded clips still add about 250 instructions to each shader: `clipCover`'s `roundedBox`. The plan's goal for the costliest pipeline, half of 3,830, is met (1,886); a fill-only pipeline (P25) is 275.
- **Pixels:** the frames of `BLAZOR_NATIVE_RENDER_DUMP=1` (every reference page, UiDemo's tabs and Tests scenarios at four sizes) are byte for byte P23's, 271 of 326; the other 55, UiDemo's Tests scenarios, differ between two runs of the same tree too (Engineering-Notes.md). No reference page had a radius over half its box, so `57-large-radii.html` is new: fills, rings of one colour and of four, elliptical radii, sharp outer and inset shadows, a rounded clip and a turned box with corners of 80 and 20 px on 100 px sides. The old shader draws it byte for byte as the new one does. Its first version also had a blurred shadow and a dashed ring with such corners, which the engine draws differently from Chromium with either shader (0.74% of pixels by more than 32): Tech-Debt S127.
- **Lavapipe** (pagebench `--frames 200`, two runs each, ms): no change beyond the runs' spread, as llvmpipe runs every kind's code under a mask either way. 13-shadows' shadows 0.310–0.313 → 0.328–0.341, its fills 0.558–0.560 → 0.534–0.579; 15-border-styles' borders 0.177–0.181 → 0.181–0.184; 51-background-gradients' gradients 1.143–1.154 → 1.168–1.186; 27-rounded-clips all 0.744–0.745 → 0.739–0.743. The shadows' few percent may be the shape's radii now unpacked before the cut's early exit.
- **Gates:** `Test` 2,554 passed; `UiReferenceCheck` 90 of 90 pages match; `Templates -p:TemplatesRun=true` (with a worktree's own `NUGET_PACKAGES`) 3 templates passed, 78 proof steps equal, exit 0.

**P25 result (done, 2026-12-05).** Each quad pipeline compiles only the kinds its batch draws: a batch of fills gets a 276-instruction shader where every batch had 1,591, with the same batches, draws and pixels.

- **How:** `quad.frag` reads three flags above `Tests`' two in specialization constant 0, gradients (4), borders (8) and shadows (16), and tests `kind` only behind them: with a flag off its kind's code folds away, with all on the shader is P24's to the instruction. `UiRenderer` keeps a `QuadKinds` set per batch: `Extend` merges as before (the same kind of instance, texture and tests) and ORs the quad's kind into the batch's set, so a border after a fill widens the batch instead of starting one. `Pipeline(kind, tests, kinds)` looks up one of up to 32 quad pipelines (and 4 each for glyphs and images), made on first use through P27's cache; the startup still makes the plain ones, now fill-only for quads. Which kinds have a bit: §8.
- **Sizes** (instructions, `ShaderSizeTests`' budgets; tests None / RoundedClips / Transforms / both):

  | Quad kinds | Instructions |
  |---|---|
  | Fills | 276 / 525 / 348 / 576 |
  | Gradients | 431 / 680 / 502 / 730 |
  | Borders | 1,010 / 1,259 / 1,077 / 1,305 |
  | Gradients, borders | 1,159 / 1,408 / 1,226 / 1,454 |
  | Shadows | 720 / 968 / 792 / 1,019 |
  | Gradients, shadows | 869 / 1,117 / 941 / 1,168 |
  | Borders, shadows | 1,442 / 1,690 / 1,510 / 1,737 |
  | All | 1,591 / 1,839 / 1,659 / 1,886 |

  A batch of fills is now smaller than `glyph.frag` and `image.frag` with the same tests, the plan's goal. Correction to P24's table: the glyph and image shaders with rounded clips were measured before `roundedBox`'s final form; at P24 they were already 408 / 553 (glyph) and 559 / 617 (image), from 516 / 664 and 667 / 725, and their budgets are those now.
- **Batches and draws unchanged:** `RenderTests.QuadBatchesCompileOnlyTheirKinds` pins five pages' batch counts at P23's pagebench draws (11-transforms 12, 13-shadows 18, 15-border-styles 1, 27-rounded-clips 19, 51-background-gradients 4) and their quad batches' kinds (11-transforms: five of fills alone and one with borders; 51-background-gradients: gradients, gradients and borders, gradients). The spike page still makes 30 draws.
- **Pixels:** the `BLAZOR_NATIVE_RENDER_DUMP=1` frames are byte for byte P23's (and P24's), 271 of 326; the 55 UiDemo Tests scenarios vary between runs anyway.
- **Lavapipe** (pagebench `--frames 200`, two runs each, ms; before is P24): llvmpipe runs a branch's code under a mask whether taken or not, so compiling the other kinds out pays even there.

  | Page | Fills | Gradients | Borders | Shadows | All |
  |---|---|---|---|---|---|
  | Spike page (P23's `Perf`) | 0.612 → 0.462–0.470 | — | 0.175 → 0.165–0.170 | — | 0.755 → 0.642–0.663 |
  | 13-shadows | 0.534–0.579 → 0.458–0.469 | — | 0.164–0.174 → 0.173–0.180 | 0.328–0.341 → 0.350–0.370 | 0.751–0.799 → 0.741–0.780 |
  | 15-border-styles | 0.547–0.552 → 0.466–0.473 | — | 0.181–0.184 → 0.188–0.190 | — | 0.581–0.590 → 0.546–0.563 |
  | 51-background-gradients | 0.578–0.594 → 0.450 | 1.168–1.186 → 1.059–1.060 | 0.172–0.174 → 0.162–0.163 | — | 1.607–1.615 → 1.465–1.479 |
  | 27-rounded-clips | 0.660–0.671 → 0.556–0.562 | 0.226–0.231 → 0.213–0.214 | 0.185–0.201 → 0.176 | 0.199–0.203 → 0.187–0.192 | 0.739–0.743 → 0.621–0.633 |
  | 11-transforms | 0.563–0.624 → 0.446–0.459 | — | 0.185–0.212 → 0.180–0.187 | — | 0.617–0.669 → 0.482–0.494 |

  Shadows alone on 13-shadows run in a "shadows" pipeline when other kinds are left out, and a few percent dearer, within what two runs spread; the rest is cheaper by up to a fifth.
- **Found:** `LiveImageTests.AProducerThreadSetsFramesWhileTheUiThreadRenders` failed twice in five full runs with 120 B on its producer thread, both under `BLAZOR_NATIVE_RENDER_DUMP=1`, and passed five times alone: Tech-Debt S126. Nothing here touches live images.
- **Gates:** `Test` 2,559 passed (run with `-m:1`: the sandbox's 2,048 tasks were exhausted once by builds in other worktrees, Engineering-Notes.md, This machine); `UiReferenceCheck` 90 of 90 pages match; `Templates -p:TemplatesRun=true` (own `NUGET_PACKAGES`) 3 templates passed, 78 proof steps equal, exit 0.

**P26 result (done, 2026-12-05).** What depends only on the instance is worked out once per vertex instead of at every pixel, with the same pixels; the quad shaders shrink by 20–90 instructions and borders and shadows divide less.

- **Moved** (§8), as five flat inputs at locations 9–13, so the quad stages use 14 of the 16 locations every device has, none a struct: `qPaint`, the first colour unpacked (a fill's colour, a shadow's tint); `qPeriods`, each side's dash or dot period (`dashPeriod`, with `dashGap` moved into ui.glsl for it), or for a shadow its sigma, 1 / (sigma √2) and sigma √(2π), which the blur's eight rows divided by; `qInner`, `qInnerRadiiX` and `qInnerRadiiY`, a border's inner edge and radii, or for a shadow its shape's radii unpacked from halves. Each is the same expression quad.frag evaluated, so the values are bit for bit the same. `ShaderInterfaceTests.VertexOutputsFitSixteenLocations` holds every vertex shader to locations 0–15.
- **Not moved:** the side colours (four locations for the one or two a pixel uses) and reciprocals: a division turned into a multiplication by a reciprocal rounds differently and would change edges' coverage.
- **Sizes** (instructions / divisions, tests None; `ShaderSizeTests`' budgets tightened for all 32 quad variants, glyph and image unchanged):

  | Quad kinds | P25 | P26 |
  |---|---|---|
  | Fills | 276 / 3 | 256 / 3 |
  | Gradients | 431 / 6 | 417 / 6 |
  | Borders | 1,010 / 28 | 956 / 25 |
  | Shadows | 720 / 11 | 676 / 10 |
  | All | 1,591 / 39 | 1,502 / 35 |
  | All, both tests | 1,886 / 42 | 1,797 / 38 |

  Counted statically: a blurred shadow's pixel now makes eight fewer divisions (one per row of its blur), and a dashed or dotted side's pixel skips `dashGap`'s three. The fills' three divisions are `ellipse`'s, per pixel by nature.
- **Pixels:** the `BLAZOR_NATIVE_RENDER_DUMP=1` frames are byte for byte P23's, 271 of 326 (the other 55 vary between runs).
- **Lavapipe:** the host was loaded by other worktrees' builds (the clear alone 0.14–0.20 ms where it had been 0.14), so P25 and P26 were measured alternately from two trees, three rounds (pagebench `--frames 200`, ms, P25 → P26): spike page fills 0.516–0.540 → 0.502–0.543, all 0.721–0.769 → 0.723–0.747; 13-shadows shadows 0.357–0.374 → 0.358–0.404, all 0.770–0.787 → 0.778–0.876; 15-border-styles borders 0.192–0.199 → 0.185–0.221; 51-background-gradients gradients 1.165–1.214 → 1.040–1.158. No difference beyond the rounds' spread, fills included: on llvmpipe the saved arithmetic is small beside each pixel's loads, and the five inputs cost a fill-only pipeline nothing that shows. What it saves is registers and work on a GPU whose shader must hold them, which only a run there can show (S124).
- **Gates:** `Test` 2,560 passed (`-m:1`); `UiReferenceCheck` 90 of 90 pages match; `Templates -p:TemplatesRun=true` (own `NUGET_PACKAGES`) 3 templates passed, 78 proof steps equal. Its first run exited 1 when the proof's headless Chromium did not answer DevTools at launch (`TaskCanceledException` in `DevToolsPage.Launch`, under the other worktrees' load); the rerun passed unchanged.

**Queued work while the display has not taken the last frame (2026-12-18).** The browser's Speedometer-Plan SM4 found a `setTimeout(f, 0)` set in an animation frame callback running 250 ms later whenever that frame drew something, and 0–3 ms when it drew nothing (a reduced page alternating no change, a change in the page and a change in a frame: `none:3 none:0 page:255 frame:252`). The timer fired on the thread pool while the frame was drawn and its work was queued for the UI thread, which woke the loop; but after a present the display had not taken the frame yet (`UiPlatform.FrameWaitMilliseconds` above 0, P8's pacing, headless as on Wayland), so the next pass skipped the frame and with it the page's queued work, and with no frame asked for the pass after it waited the idle wait's 250 ms. Speedometer's every step that changes the page measures such a timer: TodoMVC's steps took 250 ms each of waiting, with the UI thread idle (a profile: 360–830 ms busy in each 5 s).

- **Fix:** `UiHost.MayDraw` runs the page's queued work (`UiPage.WithoutFrame`, which was `WhileSuspended`: the same work, without what waits for a frame) on every pass that may not draw, the display's wait as well as a suspended window's; and the loop's next wait after such a pass is no longer than the display's, so a change that work made is drawn as soon as the display takes a frame.
- **Measured** in the browser, headless: the reduced page's timers run 1–5 ms after the frame in every case (`none:3 none:0 page:5 frame:1 …`); Speedometer's ES5 TodoMVC suite went from 455–465 ms an iteration to 198–255 ms and its Vue suite from 464 to 73–76 ms.
- **Proof:** `PacingTests.QueuedWorkRunsWhileTheDisplayHasNotTakenTheLastFrame` (no queued work ran before); the suspended-window tests now count the queued work of hidden passes only.
- **Gate:** `Test` 3,125 of 3,125; `Templates -p:TemplatesRun=true` 3 of 3; UiDemo headless drew its first frame in 577 ms and ran its five seconds. A consumer that set `UiPage.WhileSuspended` sets `WithoutFrame`; nothing here or in the browser did, and os.net's apps do not.

**P29 result (done, 2026-12-26).** A new image is copied to the GPU by the first frame that draws it, and the UI thread waits for no upload.

- **How.** `UiRenderer.FindImages` notes, after each build of instances, the images the batches draw that have no texture. `Record` makes their textures and records barrier, copy and barrier before the render pass (`UploadImages`), so the same submission's draws sample them; the pixels are premultiplied straight into the staging.
- **Staging.** A frame's new images of up to 256 KiB in all share the slot's staging with the live images' (Memory-Plan ME14), so an icon costs no buffer, pool or fence. More than that gets a buffer of its own, freed once the frame's fence signalled (`Finished`), as retired textures are: in the slot it would stay for as long as the page draws nothing more. While one waits, `LiveImagesWaiting` has the host look again within a display interval, so an idle page frees it too.
- **What comes between a build and its frame.** The pixels are read when the frame is recorded. An image the store released, or whose pixels it dropped, has none by then and is left out, as one without pixels is at the build. A build no frame follows uploads nothing: a hidden window's images reach the GPU only when it is drawn. `SetImages` and a new device start from no textures and no noted images, and the next build notes all it draws.
- **Failures.** A failed upload (no memory) now fails inside the present, which reports it as `VulkanException`, where it left the build as an internal exception.
- **Measured** in the browser (headless, RADV on a Radeon RX 9070 XT, both engines at 71857d3 apart from this change, alternated, one run at a time; the machine shared, load average 6–16):

  | Speedometer 3.1 | Before | After |
  |---|---|---|
  | Four TodoMVC suites (JavaScript-ES5, React-Complex-DOM, Vue, jQuery), 10 iterations, 5 runs each | 5.61 (5.28–5.97) | 6.65 (6.30–6.93), +19% |
  | — an iteration's time over the last five of ten | 686 ms (646–733) | 575 ms (535–627) |
  | All suites, 2 runs each | 8.60 (8.56, 8.63) | 9.93 (9.66, 10.2), +15% |
  | UI-thread samples in `UploadImages`, the four suites under EventPipe for 50 s, one run each | 445 of 13,384 busy (3.3%), 410 of them waiting | 10 of 12,612, none waiting |

  The score gains more than the samples freed (3.3%), which the profile alone does not explain; that the waits fell inside the short timed steps is likely, not measured.
- **The other waits on the frame's path** (counted in the same profile): the wait for the frame before (`OffscreenPresenter.WaitForFrame`; a swapchain's slot fence) is the pace of frames in flight, not an upload's. `vkDeviceWaitIdle` when the glyph atlas grows a layer count (`UploadAtlas`), when a document replaces another (`SetImages`) and when the swapchain is made anew are rare and did not show in the profile: Tech-Debt S193.
- **Proof:** `ImageUploadTests` (9, lavapipe): on Vulkan 1.3's and 1.1's paths the build of four new images makes no submission and no wait, and their frame one of each, showing all four (the build made one of each before); 24 frames through a swapchain, two in flight, each the first to show another image, show their own; a large upload's staging is gone once its frame finished; builds never drawn upload nothing; pixels dropped before the frame leave out that image alone; another document's images. They and the image and live-image tests are clean under the Khronos validation layer with synchronization validation. `ImageReleaseTests.AFramesUnusedImageLeavesItsHostsStoreToo` counted textures of builds it never drew; it draws them now.
- **Gate:** `Test` 3,527 of 3,527 (`LiveImageTests.AProducerThreadSetsFramesWhileTheUiThreadRenders` failed once in a later run of the image tests alone, Tech-Debt S126, and passed in the next); `UiReferenceCheck` 135 of 135 pages match; `Templates -p:TemplatesRun=true` 3 of 3. The browser against these packages: `Sites` passes; `Test` 507 of 509 and 508 of 509, the failures two its register knows as intermittent, passing three runs alone: `ViewTests.APageShowsInTheContentFrameOfAViewAndALinkInItNavigatesAndBackReturns` (its Tech-Debt B6; it failed the same way in a whole run on the engine without this change) and `CodeCacheTests.ModuleRunsTheSameFromItsImage` (J29, once).
- **For a consumer:** no public member changed. os.net's device records the same copy for canvases and inline SVG today; this path has never run there (Tech-Debt S192).
