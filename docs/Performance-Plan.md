# Blazor Native — Performance plan

How the engine is brought back within its own performance rules (Design.md §1, §3.2, §3.3) and then made cheaper where the measurements say it matters: per frame first, then per change, then per load. Stages P0–P8.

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

- **A steady frame keeps the rule** (16 B). Changes do not: a layout change allocates megabytes whatever its size (Tech-Debt S51), and a paint-only change on a leaf still allocates 158 KB.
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

- Every restyled element allocates an animation record and two closures before it checks for anything to animate (`Animations.OnRestyled`). That is about 400 B per element, likely most of a full restyle's allocation.
- Every list item allocates a new marker style on each restyle.
- The cascade walks every declaration three times: custom, important and normal. `var()` substitution allocates per cache miss. `CustomProperties.With` copies both arrays per declaration, which is quadratic in a root's variables.
- A resize restyles the whole document even when no `@media` flips and nothing uses viewport units.
- Invalidation is coarse:
  - a state change tested only on its subject (`.card:hover`) restyles the subtree;
  - any attribute change marks the element style-dirty, even for attributes no selector tests;
  - `::before` and `::after` rules are tested against every element, unbucketed.
- Suspected correctness bug: the style cache keys on the parent's groups by reference, and an animation writes into the shown style's groups in place. A child of an animated element can therefore take a stale inherited value from the cache (S52).

**Per change, layout:**

- The box tree is rebuilt from scratch (S51). The allocation splits roughly as follows (from the code, to be confirmed by P0):

  | Source | Share |
  |---|---|
  | Boxes and their child lists | ~45% |
  | Fragment and piece lists created lazily on boxes that never use them, plus fresh arrays on those that do | ~20% |
  | A second copy of every text node's fragments in page coordinates | ~13% |
  | A string and a glyph array per inline container | ~7% |
  | Whitespace-only text nodes that get a box before being dropped | the rest |

- Shaping and line breaking are cached by text (`TextPort`); measuring is not.
  - A flex item has its intrinsic widths computed twice, then is laid out twice more. A column item does a full layout for each intrinsic width. Nesting compounds this, and an absolutely positioned descendant is queued and laid out once per repeat.
  - `OuterIntrinsicWidths` writes the box model into the box it measures, so a cached measurement would leave stale margins. This must be fixed before anything is cached.
- Numbered list markers count their previous siblings, which is quadratic in a list's length. Line breaking rescans the line's items per candidate break, which is quadratic in the spans of rich text.

**Per change, framework:**

- `DomRenderer` finds a sibling's index by `IndexOf` and removes by value, so inserting n siblings is quadratic.
- Every logical node allocates a child list.

**Measured as fine:** fences, semaphores and command buffers are not created per frame; events are reused in dispatch; the style attribute is parsed again only when its text changes; an idle page wakes four times a second and submits nothing; shaping and line breaks are cached.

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

Targets are set by P0's numbers, not guessed here. Proposed shape: a leaf's paint-only change under 16 KB; a leaf's layout change under 5% of today's bytes after P5; the first load not slower.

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
- **Allocation is a gate, time a measurement.** Allocation tests are exact (`GetAllocatedBytesForCurrentThread`) and go in `make test`. Times go in §9.
- **Reuse never leaks state.** Anything recycled across passes (boxes, lists, glyph arrays) is either reset completely or immutable. `IncrementalTests`' full-pass oracle covers each new reuse, and gains cases where needed: text edits, inserts and removes, `display` toggles.
- **Public API holding recycled objects.** `DocumentView.BoxFor` and anything else that hands out layout boxes says how long a box is valid. Callers inside the engine (`Painter`'s canvas source) do not hold one across passes.
- **No new interfaces or delegates on hot paths** (Design.md §3.2). The existing `ITextPort` calls per item and line are measured in P6; any change to them is decided there.
- **Platform work is Wayland only** (CLAUDE.md scope). Pacing (P8) is Wayland's. Win32, X11 and Android keep compiling and their items stay open.

## 5. Stages

Each stage ends with `make test` green, its results in §9, Tech-Debt updated (rows closed or narrowed), and a commit.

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

**Later, outside this plan's stages:** S50 (damage-limited redraw, layers), measured first with GPU timestamp queries, including fragment-shader early exits for border interiors and shadow insides (suspected costly on lavapipe under the window frame's shadow); S51 option A; S43's typed cascade; sibling style sharing to skip matching (measured in P0, decided after P3); hit testing's per-region matrix inverse.

## 6. Risks and failure modes

- **Stale state from reuse:** a box field not reset, a cached glyph array mutated, a memoised measurement taken under other constraints. Mitigation: one reset path per recycled type; immutable caches; the full-pass oracle.
- **Invalidation too narrow:** a self-only restyle that misses a child whose style depends on the change (inheritance of a non-inherited property through `inherit`, sibling combinators, `:has()` later). Mitigation: fall back to the subtree whenever any rule could see past the subject; an A/B test against a full restyle over the reference pages and synthetic changes.
- **Chromium parity in line breaking:** a running width must reproduce today's rounding exactly. Mitigation: reference geometry, and the line breaker's oracle tests.
- **Measurement noise** hides small wins or invents them. Mitigation: §4's A/B in one process; allocation as the gate.
- **Pacing on Wayland** can stall a hidden window if frame callbacks are waited for unconditionally (why MAILBOX was chosen). Mitigation: a timeout fallback; tried by hand, minimised and on another workspace.

## 7. Test intentions

- Zero bytes per frame through `DocumentView.Update` and `UiRenderer` (rebuild, record) for pages with gradients, sticky boxes, transforms, the window frame, and running transitions and animations, including implicit endpoints.
- No spin: an animation in its delay, or one whose sampled value does not change, waits rather than loops.
- S52: a child of an element animating an inherited property shows the animated value on every frame.
- Restyle counts: a subject-only hover restyles one element; an untested attribute restyles none; results equal a full restyle.
- Layout reuse: after text edits, inserts, removes and `display` toggles, the tree equals a fresh full pass (geometry, fragments, ellipses, markers).
- Allocation bounds per change, at the targets P0 sets, so a regression fails `make test`.

## 8. Open decisions

- The targets' exact numbers (P0, from the baseline).
- The mechanism for the loop's wait during animations: the next sample time, a fixed 16 ms, or the display's pace once P8 lands (P1).
- How a rule records that it sees past its subject, and how attribute names that selectors test are collected (P3).
- Whether box recycling pools per type or reuses the previous tree in place by DOM node (P5). The second leads towards S51 option A.
- Where measurements live: htmlview's options, a `make` target, or a bench project (P0).
- Whether `ITextPort` stays an interface on the inline path (P6, by measurement).

## 9. Results

(Each stage adds its result here: what was done, what was found, before and after.)
