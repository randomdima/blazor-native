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

Some lengths are not CSS and would not follow a scale applied to style: the wheel and arrow steps (`Interaction.WheelStep`, `ArrowStep`), the scroll thumb (`ScrollState.ThumbSize`, `ThumbInset`), the window frame's title bar and shadow margin (`UiWindowFrame.TitleHeight`, `Margin`), the default font size (`StyleEngine.DefaultFontSize`, and `CssMedia`'s for `em` in queries), images' natural sizes, and whatever the painter draws on its own (caret, focus ring, select popup, scrollbars). The full list is part of the work (§5, H2).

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
- **px constants outside style are CSS px** and are multiplied where they are used: wheel and arrow steps, scroll thumb, caret and focus ring, select popup rows, the frame's title bar, shadow margin and grips, default font sizes, images' natural sizes (images are then upscaled: the subset has no `srcset` or `image-set`, Design.md §3.4).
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
- **Chromium at a ratio.** Odd CSS sizes at 1.5 give half device pixels; reference pages at 1.5 use even CSS sizes. `--force-device-scale-factor` changes the screenshot's size, which the reference tooling must expect.
- **Fractional ratios and text.** At 1.25 text sizes become fractional device sizes, and more distinct sizes fill the atlas. Chromium does the same; the oracle decides.
- **The display heuristic.** Physical sizes from EDID are missing or wrong on some displays (projectors, some TVs, virtual GPUs like the Venus guest's). Absent or implausible values give 1, and the override exists.

## 7. Open decisions

- Where the ratio lives: on the document view, the style engine, or the page; and how a ratio change reaches style (a full restyle, or a dedicated path that skips what cannot change).
- Whether the seam reports sizes in device px and converts its own protocol coordinates, or reports logical sizes and a ratio for the host to multiply. §4's rule (logical coordinates do not reach the engine) holds either way.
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

Nothing built yet.
