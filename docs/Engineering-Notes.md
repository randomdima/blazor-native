# Engineering notes

Findings, gotchas, tools and environment facts that are not decisions (those are in [Design.md](Design.md) and the plans) and not defects (those are in [Tech-Debt.md](Tech-Debt.md)). Add to it when something costs time to find out.

## Chromium references

`tests/tools/ui_reference.py` renders `tests/reference/pages` in headless Chromium (`make ui-reference`, `make ui-reference-check`).

- It drives Chromium's command line, not the DevTools protocol. A command line cannot force a pseudo-class, so states (`<meta name="bn-state">`) are rendered by rewriting `:hover` and `:active` into attribute selectors (`[data-bn-*]`) and setting those attributes from a script.
- Scroll states use a relatively positioned root: a headless screenshot comes out blank after `window.scrollTo`.
- Geometry is measured on the window's `load`, with transforms turned off, so boxes are the untransformed ones.
- Chromium's preferences pin Liberation Sans and a 16 px monospace size; a private fontconfig file sets `hintnone`, since hinting comes from fontconfig.
- Style dumps (`NAME.style.json`) list the registry's properties: after adding properties, run `make ui-reference`.
- The state rewrite reaches `:hover` inside `:is()` too (`12-selectors.html`'s `hover-card`).

What Chromium does, as matched by the engine:

- **Text:** font metrics are rounded to whole pixels; a run's width is rounded up to 1/64 px; half-leading is floored to a pixel; glyph x positions are quarter pixels even when subpixel positioning is off; a descent rounded down lends its pixel to the ascent (`TextPort`).
- **Flex:** shares are rounded with `FromFloatRound`; with distribution, the start offset is truncated and the gaps are rounded per position; reversed lines are placed from the physical start, last item first; `flex-start` and `flex-end` serialize as `flow-start` and `flow-end`.
- **Shadows:** a blur radius is a Gaussian of half its size (CSS Backgrounds 3 §7.1.1); computed `box-shadow` is written colour first, then x, y, blur and spread, then `inset`. A colour's alpha is written as given (0.35), where the engine keeps a byte (0.349): the tests write the shortest decimal for the byte.
- **text-overflow** changes no layout (CSS Overflow 3 §4.1): Chromium keeps a cut line's fragments and inline boxes whole and paints a truncated copy, so a text node's client rects list the whole fragment, then the cut one; the ellipsis is in none. The engine does the same (`TextFragment.Hidden`, `LayoutBox.Ellipses`). A line too long to fit is start-aligned, whatever text-align says (CSS Text 3 §7.1).
- **Border styles** (read from Chromium's pixels on `15-border-styles.html`): a dash is 3 widths with a gap of 2 under 3 px, else 2 with a gap of 1; dots are a width with a gap of a width, square on whole pixels up to 3 px and round from 4. Each side starts and ends on a dash or dot, the gap fitted to its length as `StrokeData::SelectBestDashGap` does. Dots under 3 px sit at the odd multiples of the width, the corners covered. `double` is two lines of `floor((width + 1) / 3)`, solid under 3 px.
- **Select:** Chromium sizes a drop-down by its widest option's label measured without kerning and rounded up to a whole pixel, and its baseline is its text's, though it clips its overflow. Its user-agent sheet gives options styles (block, 24 px minimums, `gap: 7px`) and a disabled select `opacity: 0.7`; the engine's sheet copies them, so computed styles match, though options make no boxes.
- **Shaping across elements:** Chromium shapes a paragraph's text in one run wherever the font and size stay the same, across inline elements' edges, so a kerning pair that straddles one is kerned (a space before an "A" in the next span: 3.117 px, not 3.89). The engine does the same (InlineLayout `Shape`); it was found with generated content, but any two spans meet it.
- **overflow-wrap: anywhere** breaks between any two characters when Chromium lays a line out, as break-all does, not only when nothing else fits as CSS Text 3 words it; `break-word` cuts only a piece that alone overflows. Chromium's sheet gives `textarea` `overflow-wrap: break-word`.
- **Presentational hints:** Chromium maps an `img`'s `width` and `height` attributes to `aspect-ratio: auto w / h` (HTML §15.4.4), and computes it so; the engine adds the hint under every rule and keeps such images out of the shared-style cache, whose key does not see attributes. Computed `aspect-ratio` is written as given (`16 / 9`, `auto 48 / 48`), `object-position` space-separated.
- **Sticky** boxes are in Chromium's geometry with their offset at load (a `top: 4px` header 4 px down, a `bottom: 0` footer pinned to its scrollport), so layout moves them, and their contents, by that offset; painting adds the change as their scroller scrolls. The reference tool's viewport scroll states move the root rather than scroll, so a sticky test needs an element scroller.
- **List markers** (Chromium's ListMarker, read from its pixels): a bullet is a shape, not a glyph, `(ascent·2/3 + 1)/2` px square (ascent rounded), 1 px into its box and `3·(ascent − ascent·2/3)/2` px below its top. An outside bullet's box starts `ascent·2/3 + 8` px before the content and takes no room; inside, it starts 1 px back and is followed by `ascent·2/3 + 8` px. A numbered marker is its text ("1. "), hung by its width outside; its text is shaped apart from the item's.
- **Generated content** is not in the DOM: the reference tool measures no box for it, so its geometry shows only through its element's box and the frame.
- **Other:** `outline-width` keeps its value when `outline-style` is `none`; `vertical-align: middle` uses half the x-height, rounded; an inline-block whose overflow is clipped has its baseline at its bottom margin edge.

## Oracles and generators

- `tests/tools/text_reference.py fonts|shaping|breaks|masks`: the host's FreeType, HarfBuzz and ICU through ctypes; the engine's font reader, shaper, line breaker and rasteriser match them exactly.
- `engine/tools`: `gen-entities.py`, `gen-css-properties.py` (from `properties.txt`; a `| paint` flag marks a property whose change needs no layout), `gen-css-colors.py` (Chromium's values), `gen-unicode.py` (UCD data from ICU). `make test` runs the first two's `--check`; the other two need Chromium or ICU and have none: run them by hand and diff.

## Tests

- `BLAZOR_NATIVE_UPDATE_SNAPSHOTS=1` rewrites display-list snapshots; `BLAZOR_NATIVE_RENDER_DUMP=1` writes rendered frames to `.tmp/ui-render` (UiDemo's tabs as `uidemo.TAB.png`).
- Layout and paint tests share one xunit collection: `TextPort` is not thread-safe.
- Render tests compare with Chromium's PNGs on lavapipe within budgets (at most 2% of pixels off by more than 8, 0.2% by more than 32).
- An xunit `Assert` inside a measured loop allocates: assert after the loop.
- `BLAZOR_NATIVE_POISON_BOXES=1` makes every `LayoutEngine` fill the previous tree's boxes with garbage on each layout and build from boxes released a layout earlier (`LayoutEngine.PoisonRecycledBoxes`): a field the reset misses, or a box kept across a layout, then fails tests. Run the suite with it after touching `LayoutBox` or anything that holds boxes; it passed at P5 and P6.
- quad.frag draws a box shadow analytically: the shape's rows are integrated exactly along x through `erf` (Abramowitz and Stegun 7.1.27), and the Gaussian along y by eight midpoint samples over ±3σ; each quadrant uses its corner's elliptical radii. The instance packs the shape's radii as halves in fields a fill leaves unused (UiRenderer `Halves`).

## Measuring

- `htmlview PAGE --frames N` (steady frames), `--changes N --target ID` (a paint-only and a layout change, each stage's cost); `razortasks --bench N [FONTDIR]`; `BLAZOR_NATIVE_METRICS=S` prints a performance line every S seconds.
- `make perf` runs the Performance plan's set (Performance-Plan.md §9 P0) in Release on lavapipe and keeps it as `.tmp/perf/<time>-<commit>[-dirty].txt`: each stage's time and bytes, the style counters (elements restyled, shared-style cache hits, the animator's bytes) and `LayoutEngine.Counters` (boxes, dropped white-space boxes, layouts and measurements per box). Bytes are exact run to run (except the first load's layout, seen at 7,192,312 or 7,198,504 B since P2); compare them, and times only as ranges.
- A loop's CPU in a window: `BLAZOR_NATIVE_METRICS=S` with a page whose animation holds its value or waits in a delay (Performance-Plan.md P1's `steps(2)` page). A metrics line prints only for an interval that drew or compiled something, so give the page something that draws now and then.
- The validation layer, also under `dotnet test` (whose output drops the layer's own): `VK_INSTANCE_LAYERS=VK_LAYER_KHRONOS_validation VK_KHRONOS_VALIDATION_DEBUG_ACTION=VK_DBG_LAYER_ACTION_LOG_MSG VK_KHRONOS_VALIDATION_LOG_FILENAME=$PWD/.tmp/validation.log VK_KHRONOS_VALIDATION_REPORT_FLAGS=error,warn`; an empty file is a clean run (`info` in the flags shows the layer was active).
- Per-box layout counts (`LayoutCounters.PerBox`) cost a dictionary: they run in an extra pass after the measured ones, whose bytes they would skew.
- Allocations by type, with no profiler installed: an `EventListener` on `Microsoft-Windows-DotNETRuntime` with keyword `0x1` (GC) at `Verbose` gets `GCAllocationTick` events, one per ~100 KB allocated, each with the type that crossed it (`TypeName`). Over 100 layout passes the counts are each type's share of the bytes to about 1%. Performance-Plan.md P4 found its trims this way, from a throwaway console project in `.tmp/` that links the spike's `Corpus.cs`.
- The spike (`tests/spikes/u1-html`): `htmlspike 4 25 parse|style`, `htmlspike 4 25 layout FONTDIR`, and `htmlspike 4 1 page PATH` writes its 2,852-element page. Its `ui.style_all` restyles every element with the shared-style cache emptied (`StyleEngine.RestyleAll`); since P2 the elements' present styles are reused where equal, so it is no longer a cold pass.
- Compare A and B inside one process: host load moves timings by ±15% between runs.
- Scaling: hold the total work and vary its grouping. Performance-Plan.md P6 found breaking quadratic by laying out 4,000 spans in paragraphs of 5 to 1,000 spans: the time per span grew with the paragraph (0.77 to 23.9 µs) where it should stay flat (0.57–0.61 µs after). Its probe (`.tmp/` console project linking the engine and the spike's `Corpus.cs`) also counted the text port's calls per pass through a counting `ITextPort` wrapper.
- Budgets adopted with the user: style ≤ 5 ms, restyle ≤ 0.15 ms and layout ≤ 5 ms on the spike's page (U1); a paint-only change ≤ 2 ms and a layout change ≤ 8 ms per frame (U3).
- On os.net, interface calls, delegates and LINQ cost far more than on stock .NET (Design.md §2.2); in U1.9, layout in the guest fell from 18.8 to 5.2 ms once the profiler showed a `BinarySearch` comparer left undevirtualised, among text-port caches and pooled inline layout.

## Code gotchas

- A computed `calc()` that mixes a length and a percentage is a `Sum`: px in the compact value's number, the percentage as a 24-bit fixed point (ten-thousandths) in the keyword's and unit's bits, so groups stay 8 bytes a value and compare by memory. `BlockLayout.Resolve` adds the basis's share; an indefinite basis makes it auto, as a percentage.
- A C# lambda that captures a parameter allocates its closure at the method's entry, whether or not the lambda runs: keep such lambdas out of hot methods.
- `Math.Max` and `MathF.Max` return NaN when either argument is NaN (IEEE 754-2019 maximum): a running maximum over values with NaN gaps must skip them (a gradient's unpositioned stops threw before P1).
- Boxes hold their element's style object: anything that replaces `Element.Style` outside a restyle (the animator) must be counted, or a repaint that skips `RefreshStyles` paints the old object (`DocumentView.StylesVersion`).
- Razor: `Renderer.ElementReferenceContext` is a settable property, not a virtual one: `DomRenderer` sets it in its constructor, and every `@ref` it captures carries it.
- Razor: the BL0016 analyser ("JS interop call is not guarded") flags an `IJSRuntime` implementation's own methods; `UiJSRuntime` suppresses it for its class.
- Razor: `@layout` is a directive, so a variable named `layout` in markup breaks the build; `@onpointer*` handlers need `PointerEventArgs` from `DomRenderer`.
- Engine gaps met by the samples are Tech-Debt E1–E8. Programmatic focus, scrolling and measuring from Razor are the X3 calls (`UiElementReferenceExtensions`, `UiWindow`).
- Space is recognised by its HID usage (0x2C), not its text: key releases carry no text.
- Structural selectors cost DOM edits: when any rule tests siblings or children (`:first-child`, `:nth-child()`, `:empty`, `+`, `~`; `RuleSet.StructuralSelectors`), inserting or removing a child restyles its parent's whole subtree, since positions after it move. A change of whether an element is `:empty` (a child or a text's first or last character) restyles its parent's subtree, so its siblings too. A page without such rules (none in the user-agent sheet) pays nothing; uidemo has `:first-child` and `:last-child`.
- Restyle is narrow (Performance-Plan.md P3, `StyleEngine.UseNarrowInvalidation`). A change marks `NodeFlags.SelfStyleDirty` (the element alone) where the selectors test it only on their subject, `StyleDirty` (the subtree) where an ancestor's compound tests it, and later siblings' subtrees for `+` and `~`; `StyleInvalidation` and `StateTest` hold where each class, id, attribute and state is tested. A restyled element's children follow only when what they take from it changed (`StyleEngine.ChildrenAffected`): an inherited group, the custom properties, flex-ness, or any group for a child that took a non-inherited value with `inherit` (`ComputedStyle.TakesParentsNonInherited`). An attribute no selector tests restyles nothing: a test of a restyle must change something a selector or the engine reads.
- A state, class or attribute tested inside a functional pseudo-class's argument of several compounds (`.title:is(.card:hover *)`) reaches what that compound reaches in the argument, composed with the outer compound's position (`StyleInvalidation.Compose`); inside `:nth-child(An+B of S)`, every sibling's subtree, since siblings are counted against S. A state is invalidated only on an element that can match the compound testing it.
- Attributes the engine reads outside selectors are listed in `StyleInvalidation.EngineReads`: `style` and an image's `width` and `height` restyle; generated content's `attr()`, `li[value]`, `ol[start]`, a text area's `rows`, `cols` and `placeholder`, an input's `size` and `placeholder` and a select's `size` lay out. Layout reading another attribute must add it there, or its change does nothing.
- Under an animated element, a style holding one of its private groups restyles all its children whenever it is restyled, even when it is the same object: the group's values moved in place, and children computing from them would keep a past frame's (`AnimationTests.AGrandchildDeclaringInItsAncestorsAnimatedGroupFollowsItEveryFrame`).
- An animated element's shown style has groups of its own (`StyleGroup.IsPrivate`), rewritten in place each frame. Nothing shares them by value or keys on them by reference: the shared-style cache skips a child whose parent's text, font or visual group is private, or it would find a style made from an earlier frame (S52, fixed in Performance-Plan.md P2). A child may still take such a group whole as an inherited group, and then follows the animation without a restyle. A private group always has an objects array, since a frame may write a value with an object (a gradient) into a group that had none.
- A restyle keeps an element's style object when every group is equal to its present one's (groups are compared by value and reused by reference, also from the previous sibling's style), so `ComputedStyle.Compare` sees one object and nothing after style is dirtied. A test of a restyle's effect must change a value, not just mark the element.
- A resize restyles only when an `@media` flips or a viewport unit appears anywhere in a sheet or a style attribute (`CssSyntax.HasViewportUnits`, by token, so a custom property's text counts). `DocumentView.Update` lays out on a resize even when nothing is dirty.
- Layout keeps state across passes (Performance-Plan.md P4); none of it may be written once handed out:
  - glyph arrays are cached per run by font, size and text (`InlineLayout.RunGlyphs`), and items and fragments hold slices of them, so a fragment's clusters are relative to its first glyph, not to anything else. An item with `letter-spacing` or `word-spacing` copies its glyphs before adding the spacing;
  - `LayoutEngine.FragmentsOf` is a slice of one array the next layout overwrites;
  - an element's `::before`, `::after` and numbered marker keep their text nodes (`Element.GeneratedText`) while the text they would make is the same; that is checked on every pass, so nothing has to invalidate them;
  - flex items and lines are stacks with a mark per container (`FlexLayout`), since a container's items are measured and laid out while its own are in use; the box tree builder's child lists are one per depth.
- A box's `Fragments`, `Pieces` and `Ellipses` are spans that make no list when read; layout writes through `FragmentList`, `PieceList` and `EllipsisList`.
- Layout memoises within a pass (Performance-Plan.md P6, `LayoutBox.Memo`, `LayoutEngine.UseMemoisation`): a box's intrinsic widths once, and a content layout under the same constraints as its last one skipped, the subtree left as that layout left it. What keeps that right:
  - measuring writes nothing into a box (`OuterIntrinsicWidths` resolves the box model into locals); a measurement that wrote would leave a later skipped layout's values stale;
  - nothing but a box's own content layout writes into its descendants; anything else that does (a parent setting a child's field after its layout, beyond its position) breaks skipping;
  - an input a content layout reads joins its key (`BlockLayout.LayoutContent`: content width, the definite height as the content sees it, the content box's offsets and bottom edge), and what it writes on the box itself is kept in the memo and put back on a skip. A new reason for blocks to see the definite height belongs in `BlocksSeeHeight`;
  - `IncrementalTests.MemoisedLayoutMatchesAnUnmemoisedPass…` and `LayoutTests.OnTheSpikePageEachBoxIsLaidOutAboutOnceAndMeasuredOnce` compare with the switch off; box tree dumps leave the memo out.
- Line breaking keeps a cursor at the line's first item and a running width (`InlineLayout.WidthTo`): each item's share is rounded alone and summed, as Chromium's per-fragment rounding wants, so a running sum equals the full one exactly; ends must be asked for in increasing order. `snapshots/rich-text.lines.txt` holds the breaker's results before P6: rewrite it only for an intended change of breaking.
- `InlineLayout.FontOf` and `MetricsOf` keep the text port's last four answers, keyed by the call's arguments (the family list by reference, as `TextPort` keys it), so nothing invalidates them.
- `LayoutEngine.ScrollRange` is worked out once a layout and kept on the box; the box's reset on the next layout forgets it.
- Boxes are recycled (Performance-Plan.md P5): each layout rents the previous tree's boxes in build order (`BoxTreeBuilder.Rent`), so a box is valid only until the next layout, which may give it to another element. Nothing keeps a box across a layout: look it up again (`BoxFor`, `Root`). A field added to `LayoutBox` is reset in `LayoutBox.Reset`, the one path; `BoxRecyclingTests` finds a missed one by reflection, and `IncrementalTests` compares whole box trees with a fresh pass (`BoxTreeDump`). A recycled box keeps its fragment, piece and ellipsis lists, emptied, so "lists made" in the counters includes lists kept from an earlier place.
- `An+B` accepts white space anywhere (`2 n+1`), where CSS forbids some; nothing valid is refused.

## Platforms

- libwayland writes a new proxy into its argument array: never pass a constant span.
- `Private="false"` on a reference still flows its assemblies transitively: use `PrivateAssets="all"`.
- SIGINT is ignored by background jobs: test an app's stop with SIGTERM.
- Packaging: the fonts reach an app through `BlazorNative.App`'s `buildTransitive` targets, so `BlazorNative.Components` references the App package with `PrivateAssets="none"` (an excluded `Build` asset would drop them). The samples package publishes from under `BaseIntermediateOutputPath`.

## This machine

- Wayland only: the socket is `/run/grants/wayland-0`; there is no X server or Xwayland, so X11 has never run (W20).
- No Android device or emulator (W22). The `android` workload is user-local (`~/.dotnet`), the SDK is in `~/.local/share/android-sdk`, JDK 25 and adb come from the dev-toolbox image, and the SDK installer needs `USER` set.
- Windows runs are done by hand by the user (W1).
