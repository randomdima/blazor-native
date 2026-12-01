# Blazor Native — native resolution at the desktop's scale (HiDPI Plan)

Draw every app at the output's native resolution, one buffer pixel per device pixel, while CSS px keep the physical size the user chose for their desktop: text at 200 % is twice as many pixels tall, not half as big. This is the HiDPI part of Cross-Platform-Plan.md X4 (Tech-Debt W4), planned on its own because it reaches through style, input and the platform seam.

## 1. Problem

### 1.1 One CSS px is one buffer pixel, and the compositor stretches it

- The engine has no device pixel ratio (Cross-Platform-Plan.md §1.5). Style resolves lengths to px (`ValueComputer.Pixels`), layout counts in 1/64 px (`LayoutUnits.PerPixel`), the painter snaps to whole px (`Painter.Snap`), glyphs are rasterised at the computed font size (`GlyphAtlas`' key is the size in 64ths), and the swapchain is the window's size.
- The Wayland platform never sets a buffer scale and binds neither `wp_fractional_scale_v1` nor `wp_viewporter`, though Mutter offers both (Engineering-Notes.md, Platforms). A 1280×800 window is a 1280×800 buffer.
- Both outputs here are at scale 2. Mutter shows every frame upscaled 2×, so text is always soft, on either monitor. Drawing at native resolution alone, with no scale, would make everything half its intended size: the user's complaint either way.

### 1.2 Sizes are chosen without the output

- A window opens at its page's `bn-viewport`, else 1280×800 (`UiHost.WindowSize`), and keeps what Mutter's configures give it (`WaylandPlatform.OnSurfaceConfigure`).
- `xdg_toplevel.configure_bounds` is ignored (`OnConfigureBounds` is empty). The HP 27xq here is 1280×720 logical at scale 2, shorter than the default window.
- The display path (os.net, VK_KHR_display) takes the first display's first mode (`ScreenPresenter.CreateDisplaySurface`). The kernel lists the preferred mode first, so it is usually native, but Vulkan does not promise it, and nothing there knows the screen's physical size, so a 4K panel would show 16 px text at 4K's density.

### 1.3 Px constants outside the style system

Some lengths are not CSS and would not follow a scale applied to style: the wheel and arrow steps (`Interaction.WheelStep`, `ArrowStep`), the scroll thumb (`ScrollState.ThumbSize`, `ThumbInset`), the window frame's title bar and shadow margin (`UiWindowFrame.TitleHeight`, `Margin`), the default font size (`StyleEngine.DefaultFontSize`, and `CssMedia`'s for `em` in queries), images' natural sizes, and whatever the painter draws on its own (caret, select popup, scrollbars). The full list is part of the work (§5, H2); what H1 found is in §9. (The focus ring is the user-agent sheet's `outline`, so style zooms it.)

## 2. Goal and success criteria

- **Native pixels.** On a scaled output the buffer is the window's logical size times the output's scale, shown without resampling (the compositor's scale is 1:1 against the buffer). On the display path, the display's native mode.
- **The desktop's size.** One CSS px is one logical px of the compositor, so a page is as large as other apps at the user's scale setting. `bn-viewport` and the default window size stay in CSS px, and `vw`, `vh` and `@media` see the viewport in CSS px.
- **Like Chromium at that scale.** A reference page rendered at a device pixel ratio matches headless Chromium with `--force-device-scale-factor` at the same ratio, within the tolerances the ratio-1 references have.
- **Nothing changes at 1.** At ratio 1 every reference, test and frame is identical to today's.
- **Scale follows the window.** A window moved to an output with another scale, or a scale changed in the desktop's settings, is laid out again at the new ratio within a frame or two.
- **Rules kept.** No allocation per frame from the ratio (Design.md §3.2); hand-written protocol tables, no new dependency (Design.md §4).

## 3. Options considered

### 3.1 Where the ratio enters the engine

**A. A scale on the GPU.** Lay out and paint in CSS px as now; the renderer multiplies the whole display list by the ratio. Text would take the renderer's upright-scaled path, rasterised at the scaled size (`UiRenderer.ScalesUniformly`).
- Smallest change, and no DOM-facing conversion.
- Geometry snaps to CSS px, so at 1.25 or 1.5 every edge falls between device pixels and is anti-aliased soft; a 1 px border is 1.5 device px of grey. Text pens stay at CSS quarter pixels.
- It cannot match Chromium at a ratio, so it has no oracle.

**B. The ratio at paint.** Style and layout in CSS px; the painter converts layout units to device px and snaps there; glyphs at size × ratio; hit testing converts back.
- The DOM-facing values stay CSS without conversion.
- Everything layout quantises stays at CSS granularity: border widths floor to whole CSS px (`ValueComputer.BorderWidth`), flex free space rounds to CSS layout units, text is shaped at the CSS size. Chromium does none of that at a ratio, so references diverge wherever the engine has matched Chromium to the pixel (Engineering-Notes.md: border corners, snapping, inline pieces).
- Every place paint and hit testing read layout coordinates must convert: the painter, the display list's hit regions, transforms, scroll offsets, the renderer's culling.

**C. The ratio as zoom at style (recommended).** Absolute lengths are multiplied by the ratio when style resolves them; layout, paint, glyphs and the renderer work in device px exactly as they work in px today; the boundary to the page (events, measured rectangles, scroll positions) divides by it. This is Blink's design: it applies the device scale factor as zoom on all platforms ("zoom for DSF"), so layout runs in device pixels.
- Matches the oracle by construction: border widths floor to device px, text is shaped at the device size, boxes snap to device pixels, as Chromium does.
- The hot paths (layout, paint, renderer, glyph cache) do not change; ratio 1 is a multiplication by one.
- The cost is at the edges: every length style resolves passes through one place (`ValueComputer.Pixels` and its siblings), but every value handed back to the page, and every px constant outside style, must be found. A missed one is wrong by the ratio, which the tests in §8 are built to catch.
- A change of ratio restyles the whole document, as a font load would. It happens when a window changes outputs, not per frame.

**D. Leave it to the compositor.** Today's state: soft text at every ratio but 1.

C is recommended: it is the only option with an oracle at a ratio, it keeps the code that has been tuned pixel by pixel against Chromium unchanged, and its risk is a finite list of conversion points that tests can sweep.

### 3.2 Where the ratio comes from

- **Wayland, recommended:** `wp_fractional_scale_v1`'s preferred scale (in 120ths) with `wp_viewporter`: the buffer is the logical size times the scale, and the viewport's destination is the logical size. It handles 125 %, 150 % and 200 % alike, and Mutter sends it per surface for the output the window is mostly on.
- **Wayland, fallback:** where fractional scale is not offered, an integer buffer scale from `wl_surface.preferred_buffer_scale` (wl_compositor 6), else from the outputs the surface entered; else 1. At a fractional desktop scale this draws at the next integer and the compositor scales down, which is still sharp.
- **Not** a DPI heuristic of our own under a compositor: the user's scale setting is the size they want.
- **The display path:** no compositor speaks for the user. The native mode, and a ratio from the display's physical size (`VkDisplayPropertiesKHR.physicalDimensions`, in mm) against a reference density, rounded to quarter steps. A display that reports no size, or an implausible one, gets 1. Viewing distance is not known (a TV across a room wants more than its density says), so the host can override it (§4).
- **Override everywhere:** an environment variable in the `BLAZOR_NATIVE_*` family forces a ratio, for tests, for comparison runs and for displays the heuristic gets wrong; os.net may set the ratio through the platform it brings.

## 4. Key design decisions and constraints

- **Three units, two boundaries.**
  - *CSS px:* what the page writes and reads; equals the compositor's logical px.
  - *Device px:* what style resolves to and what layout, paint, hit testing, glyphs and the swapchain use.
  - *Logical surface coordinates:* what Wayland requests and events carry (window geometry, input and opaque regions, pointer positions, configure sizes).
  - The page boundary converts CSS ↔ device; the platform converts logical ↔ device. Logical coordinates do not reach the engine, and CSS px do not reach the renderer.
- **The ratio belongs to a document view.** Each `UiPage` (the page and the window frame's chrome alike) is styled at the window's ratio; offscreen rendering takes it as a parameter (HtmlView gains a way to ask for one). Whether it is a property of the view, the style engine or the page is an implementation choice (§7).
- **Zoom applies to absolute lengths only.** `em`, `rem`, percentages and viewport units resolve against values that are already in device px (a zoomed font size, a viewport in device px), so they must not be multiplied again. `@media` compares the viewport divided back to CSS px.
- **px constants outside style are CSS px** and are multiplied where they are used: wheel and arrow steps, scroll thumb, caret, select popup rows, the frame's title bar, shadow margin and grips, default font sizes, images' natural sizes (images are then upscaled: the subset has no `srcset` or `image-set`, Design.md §3.4).
- **The page sees CSS px.** Event coordinates, `GetBoundingClientRect` (and every rectangle the component API returns, Cross-Platform-Plan.md X3), scroll positions read and written, and touch pan distances are divided or multiplied at the page boundary, and nowhere else.
- **The seam carries the ratio.** `UiPlatform` reports the ratio and the size in device px; the platform keeps logical sizes for its protocol. A platform that has not been taught a ratio reports 1, so Win32, X11 and Android keep compiling and behaving as today (the scope rule: they are not extended).
- **The viewport's destination goes with the buffer it describes.** On Wayland the destination is double-buffered state applied at the commit Mesa makes inside `vkQueuePresentKHR`; a request sent on the same thread before the present is in that commit (Engineering-Notes.md, Platforms). It must be sent before every present that brings a new size or ratio. `UiHost.Present` calls `platform.Presenting` only under display pacing, so the hook as it stands is not enough.
- **Opening and bounds.** The window opens at its CSS size in logical px, clamped to `configure_bounds` when the compositor sends them before the first configure (finding 2 of the resolution review, 2026-12-01). `bn-viewport` excluding the title bar stays Tech-Debt W15.
- **No per-frame cost.** The ratio is applied when styles are computed and when input arrives; a frame at ratio 1 does exactly what it does today.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| H1 | The ratio in style: absolute lengths zoomed, the default font sizes, `@media` and viewport units in CSS px, the viewport in device px; offscreen rendering at a ratio (HtmlView); a reference set rendered by Chromium at ratios 2 and 1.5 | Every ratio-1 reference and test unchanged; reference pages at 2 and 1.5 against Chromium within the ratio-1 tolerances |
| H2 | The page boundary and the engine's own px: event coordinates, client rects, scroll offsets and the component API in CSS px; wheel, arrow and pan distances, scrollbars, caret, focus ring, select popup, images, the window frame scaled | UiTests at 2 and 1.5: the same clicks, scrolls and measurements in CSS px as at 1; the conversion sweep of §8 clean |
| H3 | Wayland: the seam's ratio; `wp_fractional_scale_v1` and `wp_viewporter` (hand-written tables in `Native.cs`), the integer fallback; the destination in the present's commit; fractional pointer positions kept to device px; a ratio change at run time; `configure_bounds` at opening | UiDemo on both outputs here at 200 %, and at 125 % and 150 % set in GNOME's displays settings: sharp text, physically the size of other apps; a window dragged between outputs; the read-back frame equals the offscreen render at that ratio and size |
| H4 | The display path: the native mode by the display's physical resolution, a ratio from its physical size, the override | Unit tests for mode choice and the ratio heuristic on recorded properties; after `make pack`, os.net's `make venus-test` runs the engine in its guest at the chosen ratio |
| H5 | Results: measurements and docs | First frame, frame cost on RADV and lavapipe, swapchain and atlas memory, glyph atlas occupancy, at 1 and 2; this plan's results; Design.md, Engineering-Notes.md and Tech-Debt W4 brought up to date |

- H1 and H2 are engine work, done offscreen and testable without a window. H3 needs them. H4 needs only H1–H2 and can follow H3 or run beside it.
- Each stage is committed when its gate is green, as every plan's stages are.

## 6. Risks and failure modes

- **A missed conversion.** A value left in the wrong unit is wrong by exactly the ratio: a scrollbar half as wide, a click landing at twice the distance, `getBoundingClientRect` twice too big. Mitigated by the sweep in §8, which renders and drives the same pages at 1 and at 2.
- **Double zoom.** Relative units resolved against already-zoomed bases, then zoomed again, give text 4× at ratio 2. Caught by the Chromium references at 2.
- **A stretched frame.** A destination committed with a buffer of the old size shows one frame scaled wrongly at every resize and ratio change. The destination must be sent with the matching buffer, on both pacing paths.
- **Flapping ratio.** A window across two outputs of different scales: the compositor chooses one preferred scale, so the engine follows it and does not compute its own.
- **Cost of four times the pixels.** At 2 a frame fills four times the area: on lavapipe fills cost about 0.4 ms per 1280×800 screen of area (Tech-Debt S50), so a maximised 4K window costs several screens' worth per frame. Swapchain and read-back memory grow fourfold. The glyph atlas holds a quarter as many glyphs (Tech-Debt S79). H5 measures all of it; UiDemo's Tests tab numbers shift, and that is recorded, not tuned away.
- **Test time.** UiTests at ratio 2 render four times the pixels on lavapipe; the ratio-2 set is kept to what proves the boundary, not every test twice.
- **Layout range.** Layout units at ratio 2 halve the largest page in CSS px (still far above the 1,000,000-arrow demo, Engineering-Notes.md).
- **Chromium at a ratio.** Odd CSS sizes at 1.5 give half device pixels. H1 found both snap them alike (the pages at 1.5 match Chromium's geometry exactly, odd sizes included); the one difference seen is a dotted border's phase on a side of odd length (Tech-Debt S85). `--force-device-scale-factor` changes the screenshot's size, which the reference tooling expects (§9).
- **Fractional ratios and text.** At 1.25 text sizes become fractional device sizes, and more distinct sizes fill the atlas. Chromium does the same; the oracle decides.
- **The display heuristic.** Physical sizes from EDID are missing or wrong on some displays (projectors, some TVs, virtual GPUs like the Venus guest's). Absent or implausible values give 1, and the override exists.

## 7. Open decisions

- ~~Where the ratio lives, and how a ratio change reaches style.~~ Decided in H1 (2026-12-01): the style engine holds it (`StyleEngine.DeviceScale`), as style is the only stage that reads it; `DocumentView.DeviceScale` and `UiPage.DeviceScale` set it for a view, and H2's page boundary reads it from the view. A change is a full restyle (`SetDeviceScale`: the initial values computed again at the new zoom, the rules matched again for the viewport in CSS px, the shared-style cache emptied, the document marked), as a font or a media flip is: a ratio changes when a window changes outputs, not per frame, and a dedicated path would have to know which computed values hold no length. The viewport style and layout are given is in device px; `@media` divides it back. Offscreen, HtmlView's `--ratio R` draws at R, the size in CSS px and the frame rounded half up to device px, as Chromium sizes its frame (641 px at 1.5: 962; at 1.25: 801).
- Whether the seam reports sizes in device px and converts its own protocol coordinates, or reports logical sizes and a ratio for the host to multiply. §4's rule (logical coordinates do not reach the engine) holds either way. H2 built the engine's side for the first (2026-12-01): `UiWindowFrame` takes `UiPlatform.Size` as device px and passes device px to `SetWindowGeometry`, `SetOpaqueRegion`, `SetMinimumSize` and `ShowWindowMenu`, and `Interaction` takes points and pan distances in device px. The frame and the page are then never given a logical px, and the platform, which alone knows its protocol's units, converts there. H3 confirms it against Wayland or changes the frame.
- ~~How the page boundary converts, and where.~~ Decided in H2 (2026-12-01):
  - *In, once:* points and pan distances reach `Interaction` in device px, the view's, and hit testing, scrolling and the engine's defaults work in them. *Out, once:* `Interaction.Dispatch` divides an event's point by the ratio for the listeners and `Dispatched`; `DocumentView.TryGetBoundingClientRect` divides its bounds; `UiWindow.InnerWidth` and `InnerHeight` divide the viewport. Nothing else converts.
  - Events' coordinates are `double` CSS px (`UiEventArgs.X`, `UiEvent.X`, were `int` screen px), fractional at a ratio: a device px is 1/ratio of a CSS px, and Chromium gives pointer events, click included, fractional coordinates. Blazor's `ClientX` is a double already.
  - Scroll offsets stay whole device px (`ScrollState`), as layout and paint use them. Chromium's are fractional, so a CSS offset that is not a whole device px (25 px at 1.5) lands half a device px off. The component API has no scroll position to read or write yet (no `scrollTop`); one would convert where the client rect does.
- ~~How the engine's own px follow the ratio.~~ Decided in H2 (2026-12-01): they stay constants in CSS px, and are multiplied where used, as §4 says. `LayoutUnits.DevicePixels` rounds a length half up to whole device px (steps, slop, thumbs, insets, padding); `LayoutUnits.DeviceLine` floors a line's width to at least 1 (the caret, a select list's frame), as style floors border widths. Each is a multiplication by one at ratio 1. Where Chromium is the oracle it decides instead: images' natural sizes and size attributes are zoomed unrounded, in layout units (07-images); list markers keep their px in device px but 6 of an inside marker's (21-lists, §9). The ratio reaches layout and paint as `LayoutEngine.DeviceScale`, which `DocumentView` keeps equal to its style's; a change of ratio lays out the whole document too, since images and markers size by it with no style changing.
- The rounding of the buffer size from a logical size and a fractional scale: from `wp_fractional_scale_v1`'s text, and what Mutter accepts without a protocol error.
- How the destination is sent before every present: a hook that runs on both pacing paths, or the destination set by whatever recreates the swapchain.
- Whether pages may see the ratio: a `resolution` media feature or a device pixel ratio in the component API. Adding to the CSS subset is a Design.md §3.4 decision.
- The display path's reference density and rounding steps, and what counts as an implausible physical size.
- The override's name and whether it multiplies the platform's ratio or replaces it.
- Page zoom (Ctrl +/-): it would compose with the ratio, multiplying the same zoom, but changes the CSS viewport. Not in this plan; the design should not preclude it.
- The glyph atlas's size at ratio 2, decided from H5's occupancy.

## 8. Test intentions

- **Ratio 1 is untouched:** `make test` and `make ui-reference-check` pass with no reference regenerated.
- **Oracle at a ratio:** a chosen set of reference pages (boxes, text, flex, borders and triangles, transforms, inline pieces) rendered by Chromium at 2 and 1.5 and compared with the engine's offscreen render at the same ratio, geometry first, then pixels.
- **Conversion sweep:** each page and UiTest scenario in the set run at ratios 1 and 2. What the page sees (event coordinates, client rects, scroll positions, the component API's measurements) must be equal in CSS px, to the rounding of a device pixel. For pages without text, the ratio-2 frame equals the ratio-1 frame upscaled 2×, within anti-aliasing at edges. This catches engine-drawn parts (scrollbars, caret, focus, select popup, the window frame) that never went through style.
- **Units at the boundary:** `em`, `rem`, `%`, `vw`/`vh` and `calc()` mixing them give the same CSS values at 1, 1.5 and 2; `@media` breakpoints switch at the same CSS widths.
- **Wayland:** unit tests for the buffer size from logical size and scale (rounding), and for the destination being sent with every present that changes size or ratio; by hand on both outputs, at 125 %, 150 % and 200 %, with a window moved between outputs and resized during a ratio change.
- **Display path:** mode choice and ratio from recorded display properties (a 4K panel, a 1080p TV, a projector with no size, the Venus guest's display).

## 9. Progress

**H1 result (2026-12-01).** The ratio is zoom at style, and the engine's renders at 2 and 1.5 match Chromium's geometry exactly and its frames within the ratio-1 budgets. Ratio 1 is unchanged: no ratio-1 reference regenerated, `make test` and `make ui-reference-check` green.

*Built.*
- `ValueContext.Zoom` and `CalcBasis.Zoom`: `ValueComputer.Pixels` and a math function's px multiply by the ratio, and only px do; em, rem and the viewport units resolve against bases already in device px (a zoomed font size, the viewport in device px). A math function is zoomed as it is evaluated, so its result is not zoomed again; a sum folded when parsed (`calc(50% - 10px)`) is zoomed as a sum.
- Beyond plain lengths: transform arguments (lengths, sums, and matrix()'s translation, which is two numbers), transform and object origins, shadows, gradient stops, font-size keywords and `medium`, border-width keywords. Border widths floor in device px (`BorderWidth`): 1 px is 1 device px at 1.5, 1.5 px is 3 at 2.
- `StyleEngine`: the initial font size in device px (`_mediumFontSize`, the root's parent's size and rem at the root), the initial values computed per ratio, `@media` and the rule set matched against the viewport divided back to CSS px; `CssMedia`'s em stays 16 CSS px, as the viewport it compares is CSS. `SetDeviceScale` (§7).
- HtmlView `--ratio R` (off screen; a window's ratio is H3's). `UiPage.DeviceSize` rounds a CSS size to device px.
- `tests/tools/ui_reference.py`: pages in its `RATIOS` are also rendered at 2 and 1.5 (`NAME@R.png`, `NAME@R.json`, geometry in device px); `make ui-reference RATIO="2 1.5"` renders only those. `DeviceScaleTests`: geometry exactly and frames within `RenderTests`' budgets at each ratio, relative units and `@media` equal in CSS px at 1, 1.5 and 2, border widths, the px inside transforms, shadows, origins and gradients, and a ratio change against a fresh view.

*References at a ratio.* Nine pages: boxes (01), text (02), flex (03), transforms (11), border styles (15), math functions mixing %, em, rem and vw (18), triangles (25), inline pieces with radii (32) and sliced decorations (34). Their CSS sizes are as at 1, odd ones included. Every box and line matches Chromium's in device 1/64 px at both ratios (text included: 02's html is 472 device px tall at 1.5, not 312 × 1.5 = 468, as both round font metrics in device px). Frames, share of pixels off by more than 8 / more than 32 (budgets 2% / 0.2%):

| Page | 1 | 2 | 1.5 |
|---|---|---|---|
| 01-boxes | 0.067 / 0.003 | 0.037 / 0.004 | 0.044 / 0.008 |
| 02-text | 1.606 / 0.104 | 1.030 / 0.084 | 1.210 / 0.068 |
| 03-flex | 0.301 / 0.019 | 0.169 / 0.014 | 0.218 / 0.014 |
| 11-transforms | 0.432 / 0.012 | 0.258 / 0.010 | 0.329 / 0.010 |
| 15-border-styles | 0.254 / 0.091 | 0.242 / 0.093 | 0.263 / 0.061 |
| 18-calc | 0.157 / 0.004 | 0.104 / 0.024 | 0.146 / 0.009 |
| 25-triangles | 0.469 / 0.017 | 0.218 / 0.010 | 0.274 / 0.014 |
| 32-inline-radii | 0.892 / 0.073 | 0.546 / 0.048 | 0.609 / 0.043 |
| 34-inline-slice | 1.806 / 0.149 | 1.079 / 0.059 | 1.284 / 0.127 |

Shares fall at a ratio, as edges are a smaller part of more pixels. What is left over 32 is glyph edges, and:
- 34 at 1.5: a 5 px spread is 7.5 device px; Chromium fills a square, unblurred shadow without anti-aliasing (7 px, sharp), the engine anti-aliases its half pixel (Tech-Debt S84).
- 15 at 1.5: the 1 px dotted box is 77 device px tall, an odd length the ratio-1 page never has; Chromium starts the side's dots a pixel later (Tech-Debt S85).
- 18 at 2 first showed a translation 10 device px off, within the budgets (0.09% over 32): `translateX(calc(50% - 10px))` is a sum folded when parsed, and transform arguments zoomed only lengths. Geometry references are untransformed and cannot see it, so `DeviceScaleTests` checks the computed values.

*Found for H2* (CSS px outside style, from a sweep of layout, paint, view and the host; §1.3's list confirmed besides): an `<img>`'s `width` and `height` attributes go to layout unzoomed (`BoxTreeBuilder.Dimension`), as natural sizes do; the scroll thumb's 20 px minimum (`ScrollState`); `Interaction.DoubleClickSlop`; the list marker's 8 px and 1 px offsets (`InlineLayout`) and the bullet's inset and ring (`Painter`), whose zoom in Chromium a `21-lists` reference at 2 should settle; the select's chevron, popup padding, frame and row insets, and the check and radio marks' insets (`Painter`); the frame's grips, radius and minimum size, and its CSS written from the window's geometry in px (`WindowFrame`), to be divided if the window is in device px; `DocumentView.TryGetBoundingClientRect` returns device px; the default window size and the 8192 px cap on `bn-viewport` are CSS px. `UiPage` is still made with a 1280×800 style viewport, replaced at the first render.

*Left as it is.* At a ratio other than 1, every transform, shadow and origin holding px is copied when computed, losing P19's sharing (Tech-Debt S83, to measure in H5). A running transition or animation keeps the values it started with across a ratio change (H3, which brings run-time changes).

**H2 result (2026-12-01).** The page sees CSS px and the engine's own px follow the ratio. UiDemo's clicks, scrolls, swipes, measurements and form at 2 and 1.5 do what they do at 1 in CSS px; every client rect on the eleven pages with references at a ratio is Chromium's `getBoundingClientRect()` at that ratio; and a page without text, or the window frame, drawn at 2 averages back to the frame at 1. Ratio 1 is unchanged: no ratio-1 reference regenerated, `make test` (1,532 tests) and `make ui-reference-check` (56 pages) green.

*Built.* The page boundary of §7: `Interaction.Dispatch`, `DocumentView.TryGetBoundingClientRect` and `UiWindow.InnerWidth`/`InnerHeight` divide by the ratio; events' coordinates are `double`. The engine's own CSS px, multiplied where used (§7): the wheel and arrow steps and Page Down's (`Interaction`), the double click's slop, the thumb's thickness, inset and 20 px minimum (`ScrollState.ThumbMinimum`, new) in paint and in the thumb drag's track, the caret's width and the field's reveal of it, the select's chevron, its list's padding, frame, row insets and label offset, the check and radio marks' insets and the checkbox's radius, images' natural sizes and `width`/`height` attributes (`BoxTreeBuilder`), and the inside list marker's padding. `UiWindowFrame.DeviceScale`: its title bar, shadow margin, grips, corner grip, radius (in the opaque region too) and minimum size in device px, its geometry written into its document as CSS px (device px divided back, so style does not zoom them twice), and its title bar's height written as the frame rounds it. A window's ratio stays 1 until H3: nothing sets the frame's or the page's on screen. Beyond H1's list, a sweep of `Interaction`, `Painter`, layout, the components and the frame found: Page Down's step (the client less an arrow step), the field's reveal of its caret (which kept 1 px for it), the checkbox mark's radius, the select list's label offset, the frame's corner grip and its title bar's rounding, and `UiWindow.InnerWidth`. Pan distances need no conversion in the engine: they arrive in device px, as points do.

*References at a ratio, added.* `07-images` and `21-lists` at 2 and 1.5 (`RATIOS`), looked at. Geometry exact at both ratios. Frames, share of pixels off by more than 8 / more than 32 (budgets 2% / 0.2%):

| Page | 1 | 2 | 1.5 |
|---|---|---|---|
| 07-images | 0.239 / 0.020 | 0.175 / 0.006 | 0.240 / 0.010 |
| 21-lists | 0.879 / 0.043 | 0.492 / 0.062 | 0.642 / 0.036 |

*What the oracle settled.* Images: an image px is a CSS px, zoomed unrounded in layout units (a 21 px image is 31.5 device px at 1.5), as Chromium has it. List markers: Chromium does not zoom an outside marker's offsets, a bullet's 1 px inset or a circle's 1 px ring; they stay device px at every ratio (with everything zoomed, `21-lists@2` was 0.459% over 32, bullets 7 device px left and rings 2 px thick). Of an inside marker's 8 px after its bullet, 6 are zoomed: the text after it is 13 device px past bullet and offset at 2 and 10 at 1.5, which no other split of the engine's 1 px back and 8 px after gives at 1, 1.5 and 2. Why Chromium splits them so is not known; the pixels decide.

*The sweep (§8),* in `PageBoundaryTests` and `UiDemoTests`:
- UiDemo at 1, 2 and 1.5 (`Demo(…, ratio)`): the pad's coordinates (the pointer's device px over the ratio) and its dots 10 and 5 CSS px apart; the scroll tab's fragment links, a thumb 8 CSS px thick and 2 in, dragged 30 CSS px in proportion to its track, an arrow key's 40 and a notch's 60 CSS px; the pointer scenario's field fitted from client rects and `InnerWidth`, arrows turned toward a cursor in CSS px; a swipe's threshold; the form with its select's list; the widgets.
- Events (pointer, click, wheel, `Dispatched`) in CSS px; client rects against Chromium on every page with references at a ratio (transformed ones aside, as the geometry is untransformed), and transformed and scrolled bounds against Chromium's at 1; a double click's 4 px slop and the keys' steps at 1, 1.5 and 2.
- Frames at 2 averaged over 2×2 blocks against the frame at 1, a channel more than 32 off (48 at an edge) counting: thumbs, a focused field's caret and focus ring, checked marks, a select's chevron and open list, images at natural size and by attribute, and the window frame. All are 0. With the engine's own px left at 1 (paint's ratio forced to 1, images' natural sizes unzoomed, the frame's px unconverted), the same checks find 15 (the caret) to 2,649 (the images) pixels and the frame's tests fail; with the conversions and steps removed from `Interaction` and the client rect, four of the five ratio tests of UiDemo fail at 2 and three at 1.5 (the swipe passes at 1.5, its 30 px being 45 device px, still short of the threshold).

*What the sweep found besides.* Font metrics round in device px, so a list row's or a line's height at 2 is not twice the one at 1 for most sizes (16 px: rows 2 device px short each), as in Chromium; the sweep's controls use 13 px, whose ascent and descent (11.77, 2.75) round to twice as many device px. The frame's buttons are centred at a half CSS px, snapped at 1 and whole at 2, so the frame is compared with a device px of play. A rounded corner's 45° pixel is 35 off: coverage estimated over one device px at 1 and four at 2.

*Left as it is.* Markers outside the upscaled check (above). Scroll offsets in whole device px (§7; Tech-Debt S87). `InnerWidth` at 1.5 of a 641 px window is 641.33, where Chromium's is a whole 641 (S88).

*For H3.* The platform converts at the seam (§7): pointer positions and pan distances to device px, and from device px the window geometry, opaque region, minimum size and window menu position the frame sends; Android's touch gestures pan in its density-independent px today (W22). The host sets the ratio on the page and on the frame (`UiPage.DeviceScale`, `UiWindowFrame.DeviceScale`) and lays both out at the device size. At a change of ratio the scroll offsets, in device px, are kept unscaled, and the pointer's last device position is stale: both are run-time change, H3's.
