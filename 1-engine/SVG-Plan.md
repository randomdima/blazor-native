# SVG-Plan — inline SVG as part of the document

Stages SV1–SV7. Results go in §9. **Status (2026-12-18):** SV1 to SV5 done (SV4 in the browser); SV6 in part: text, nested svg, dashes, use and symbol, gradients, clip paths (§9); §2's speed criterion adjusted by SV1's profile.

## 1. Problem

Inline `svg` is drawn as an image of its own subtree (Web-Pages-Plan WE12, WE14; Tech-Debt E13). Speedometer 3.1 measured the cost:
- the browser's stock-chart suite is 6.1 times Chromium;
- a probe saw frames of about a second while the chart was drawn;
- the chart's zoom is anchored wrong, because script gets no geometry for SVG elements.

The browser's Tech-Debt records these as W44, W46 and W37.

How it works today, as found in the code on 2026-12-18:
- **A whole re-serialisation at every box-tree build.**
  - `BoxTreeBuilder.InlineSvg` makes the outer `svg` one replaced box; its descendants make no boxes.
  - `ImageStore.InlineSvg` writes the whole subtree out as XML at every build. The computed `fill`, `stroke` and similar are written in place of what cascaded.
  - It then uses that string as the cache key, and on a miss parses it again with `SvgParser` into an `SvgDocument`.
  - The rasteriser then draws that document as an image at the drawn size in device px.
- **Cost grows with the whole drawing, not with the change.**
  - A style change on any SVG element lays out again, and an attribute change does the same.
  - Any change writes out, hashes and re-parses the whole drawing, then rasterises it again.
- **No geometry below the outer `svg`.**
  - There is no box per shape.
  - Hit-testing ends at the outer `svg`, so events never target a shape and `pointer-events` is not honoured.
  - The browser cannot answer `getBoundingClientRect`, `getBBox` or `getScreenCTM` for shapes, and resize observers see 0 × 0.
- **The style engine's work is thrown away.**
  - SVG elements are styled like any element.
  - Only a few properties survive the trip through XML.
  - Classes and `<style>` sheets don't reach the drawing.
- **A small subset.** Missing:
  - `text`/`tspan`, `use`/`symbol`, nested `svg`, `image`;
  - gradients and patterns, `clipPath`, `mask`, `filter`, markers;
  - `stroke-dasharray`, `transform` on the root, SMIL.

  Charts lose their labels, and icon sprites built on `use` are blank. YouTube's icons are inline SVG.

## 2. Goal

- An inline SVG's elements are part of the document's styled, laid-out and painted tree.
- A change costs what it touches.
- Script and events see each element's geometry.
- The feature set covers what charts and icon sets use.

Success criteria:
- The SVG pipeline's share of the Speedometer stock-chart suite's UI-thread time falls from 11% to under 2%. SV1's profile set this target in place of "the suite's time against Chromium falls substantially from 6.1×": script is 82% of that time (the browser's Tech-Debt W46), so the suite alone can fall by about a tenth through this plan, from 5.6× Chromium's mean (run alone) to about 5×.
- The chart's zoom anchor matches Chromium's: the zoomed chart has Chromium's element count (442).
- No frame above 100 ms while the chart redraws.
- `getBBox`, `getCTM`, `getScreenCTM`, `getBoundingClientRect` and `createSVGPoint` agree with Chromium on reduced pages, to within rounding.
- A click on a shape targets that shape.
- Text labels, `use` sprites, gradients and clips render as Chromium does on reference pages.
- No regression: UiReferenceCheck, Templates, and SVG in `img` or as backgrounds.

## 3. Options

| Option | For | Against |
|---|---|---|
| A. Keep the image model; cache smarter (hash the DOM instead of serialising it, patch the `SvgDocument` in place) | Small; no layout change | Still no per-element geometry or hit-testing; the style engine's work still lost; each feature written twice (`SvgParser` and the DOM) |
| **B. SVG elements as nodes of the render tree (recommended)** | Geometry, hit-testing, invalidation and style come from the machinery HTML already uses; one feature implementation; the browser's W44 and W37 fall out of it | Larger; a new layout mode inside the outer `svg` (SVG has no box layout: the user coordinate system, viewBox, transforms) |
| C. A separate retained SVG scene graph beside the box tree, mirrored from the DOM | Isolated from HTML layout | A second tree to keep in sync, as in A; duplicate invalidation |

**Recommendation: B.** The outer `svg` stays a replaced-like box in CSS layout. Inside it, elements get SVG geometry rather than CSS boxes:
- the user space comes from `viewBox` and `preserveAspectRatio`;
- each element has a transform and a path or bounds;
- paint and hit-testing walk that geometry.

`SvgParser` and the rasteriser stay for SVG as `img` and backgrounds, and can later share the new code's geometry and paint (SV7).

## 4. Design constraints

- **Engine-generic.** Nothing names a site or library. Reduced pages and tests come from what charts and icons do.
- **Style from the style engine.**
  - SVG properties are ordinary computed style: `fill`, `stroke`, `stroke-*`, opacities, `transform`, `visibility`, `display`, `pointer-events` and the rest.
  - Presentation attributes enter the cascade at the right level.
  - Classes and `<style>` sheets apply because they already do for these elements.
- **Invalidation at element granularity.**
  - An attribute or style change on a shape updates that shape's geometry and paint, and its ancestors' bounds.
  - It must not rebuild the outer `svg`'s whole content, and must not re-layout the page unless the outer `svg`'s size changes.
- **Geometry is the engine's, exposed to consumers** (the browser binds it). The engine offers per element:
  - the bounding box in user space;
  - the transform to the outer `svg`'s viewport and to the page;
  - a hit test per shape.

  Which form this takes is an open decision (§8).
- **Paint at device resolution as vectors,** not a bitmap scaled.
  - Each element's commands are retained so a change repaints only what changed.
  - Path coverage reuses what the engine has (the canvas's path coverage, `SvgPath`) unless SV1 shows a reason not to.
- **Portable IL only:** it runs on os.net. No native libraries.
- **Folder rules** (Structure-Plan): the new code gets its own subfolder of `BlazorNative` (`paint/` is near its file limit). Its placement is an implementation decision.
- **Fails soft.** An unsupported element or feature is skipped with one diagnostic, as today. It never stops the rest of the drawing.

## 5. Stages

| Stage | What | Layer | Size | Depends |
|---|---|---|---|---|
| SV1 | Profile: the stock chart's steps and an icon-heavy page. Split time between write-out/re-parse, rasterising, layout and the rest; count rebuilds per step. Reference pages for what follows | engine | S | — |
| SV2 | SVG elements in the render tree: user space from `viewBox`/`preserveAspectRatio`, transforms, shapes' geometry from attributes and style; the outer `svg` no longer re-serialised; invalidation per element. Paint at first may still go through today's rasteriser, fed from the tree | engine | L | SV1 |
| SV3 | Geometry and hit-testing: per-element bounds and transforms; events target shapes; `pointer-events`; the API the browser binds | engine | M | SV2 |
| SV4 | The browser's bindings: `SVGGraphicsElement` geometry (`getBBox`, `getCTM`, `getScreenCTM`); `SVGSVGElement`'s `createSVGPoint`/`createSVGMatrix`; `getBoundingClientRect` and observers for SVG elements; the matching `SVGAnimated*` properties as needed. Closes the browser's W44 and W37's SVG part | browser | M | SV3 |
| SV5 | Paint retained per element at device resolution; a change repaints its area only | engine | M | SV2 |
| SV6 | Features, in order of use: `text`/`tspan` through the text port; `use`/`symbol`; nested `svg`; `stroke-dasharray`/`-dashoffset`, line caps and joins; linear and radial gradients; `clipPath`; then `mask`, `pattern`, markers, `image` | engine | M, then S each | SV2 |
| SV7 | Optional: SVG in `img` and backgrounds on the same geometry and paint, replacing the parallel subset in `SvgParser`/`SvgRasterizer` | engine | M | SV5, SV6 |

SV4 to SV6 can run in parallel once SV2/SV3 land.

## 6. Risks

- **Layout mode boundary.**
  - CSS boxes inside SVG (`foreignObject`) and SVG inside HTML inside SVG are out of scope.
  - `foreignObject` stays skipped, with its Tech-Debt item.
- **Text in SVG.** `x`/`y`/`dx`/`dy` per character, `text-anchor` and baseline alignment differ from CSS inline layout. Start with single runs; per-character positioning comes later.
- **Pixel differences** from the old rasteriser in existing reference pages. They are reviewed, and accepted only if closer to Chromium.
- **Memory:** retained per-element commands for large charts (thousands of elements). Measure in SV5.
- **Hit-testing cost** on dense charts. Use bounds first, then exact fill/stroke tests.
- **Concurrency with other work in the engine:** YouTube's YT5 (stacking and layout) and YT3 (templates) run at the same time. Keep the change to box-tree building narrow and rebase often.
- **os.net:** CPU cost there is several times the desktop's. Measure the chart there once the browser runs the suite on the device (browser W45).

## 7. Test intentions

- **Reduced reference pages against Chromium:**
  - shapes under nested transforms and `viewBox`;
  - each SV6 feature;
  - class- and `<style>`-styled SVG;
  - a chart-like page with axes and labels.
- **Invalidation:** changing one attribute of one shape among thousands updates only it. Assert by counting rebuilt or repainted elements, not by timing alone.
- **Geometry:** bounds and transforms per element against values taken from Chromium.
- **Hit-testing:** a click on a shape, on a stroke only, on a `pointer-events: none` shape, and on a shape under a transform.
- **Browser:**
  - WPT `svg/` subsets the browser runs, with gains recorded and nothing lost;
  - the Speedometer stock-chart suite's time and element counts against Chromium.
- **No regression for SVG as `img` or background** (existing pages).

## 8. Open decisions (to implementation)

- The geometry API's form for consumers: queries on the element, or a geometry object per element.
- Whether SVG geometry lives on layout boxes of a new kind or in a parallel structure owned by the outer `svg`'s box.
- Path coverage: share the canvas's or `SvgPath`'s, or unify them.
- How far presentation-attribute parsing is shared with `SvgParser` before SV7.
- Whether paint goes to the GPU path renderer on os.net later (with Canvas), or stays CPU coverage.

## 9. Results

### SV1 (2026-12-18): the profile and the reference pages

**The stock chart.** The browser at its `f78f8ad` on Blazor Native's `130b6b5`, headless at 1280×800, `?suites=React-Stockcharts-SVG&iterationCount=10&startAutomatically`, with the Speedometer probe of the browser's Engineering-Notes ("Running Speedometer 3.1"), in one session with Chromium 159 over the DevTools protocol:
- **Time:** a mean of 626.8 ms against Chromium's 112.6 ms run alone the same way, 5.6×; the first two iterations 1,284–1,625 ms (the workload's JIT), the last six 267–361 ms against Chromium's 91–138 ms.
- **Where the UI thread's time goes** (EventPipe's sample profiler, 8,960 busy samples from the suite's start, a throwaway program after the browser's JF7 one): script 82.2% (the compiled workload, the JS runtime and the compiler), SVG rasterising 5.5%, re-parsing the written-out markup 3.6%, DOM bindings 2.6%, writing the markup out and hashing it 2.2%, style 1.6%, the renderer 1.3% (of which the raster's premultiply and upload), layout 0.5%. **The SVG pipeline is 11.3%, not the cost the plan assumed**: the suite's 6.1× is the browser's script (W46).
- **Rebuilds per step** (a private build counting `ImageStore.InlineSvg` calls, not committed): Render builds the box tree once (one parse of 139 K characters of markup); PanTheChart builds it 11 times and parses twice; ZoomTheChart builds it 15 times and parses 15 times, 1.4 MB of markup written, hashed and parsed for one step. Each step rasterises once (784×500 device px, about 16 ms). The builds come from script reading layout between its mutations (each read lays the frame's document out again, `EnsureLayout`), and each build writes the whole drawing out.
- **Memory:** every distinct markup string stays in the image store as its key, with its parsed document and rasters, for the document's life: 1.4 MB a zoom step, never released (Tech-Debt E13).
- **Frames:** one to ten frames a second while a step runs (the UI thread is in script), the longest 74 ms under the profiler; no frame near a second outside the first iteration's JIT.
- **The zoom step's element count:** 448 against Chromium's 442 (W44), unchanged.
- **Labels:** the chart's 2,744 characters of SVG text are not drawn (`text` is outside the subset).

**An icon-heavy page** (a throwaway program on the engine alone: N rows, each an inline octicon `svg` and its text): one path's `fill` attribute changed costs a whole layout and every icon's markup written out again, 1.4 ms an update at 300 icons and 5.6 ms at 3,000 (after warm-up; the first update 61 and 147 ms). A row's colour class changed (`currentColor`) costs the same.

**The plan adjusted:** §2's first criterion is now the SVG share of the suite's time (11% to under 2%), not the suite's ratio, which script bounds. The rest stands: the rebuild per forced layout (SV2), the geometry and zoom anchor (SV3, SV4), labels (SV6). Rasterising stays a cost per step where a pan or zoom moves every element (SV5's damage cannot help there); it is measured again at SV5.

**Reference pages** (Chromium 159; the engine joins them as stages land): `80-svg-transforms` (every basic shape under nested transform attributes, viewBox and `preserveAspectRatio` meet, slice and none), `81-svg-styled` (class, id, structural and style-attribute rules over presentation attributes, `currentColor`, group opacity, `display: none`, `visibility`), `82-svg-chart` (a chart's axes, dashed grid, candles, series, area and labels). The harness (`ui-reference.cs`) now also writes `NAME.svg.json` for a page with inline SVG: each SVG element's `getBoundingClientRect`, `getBBox`, `getCTM` and `getScreenCTM` as Chromium gives them, measured before the dump switches transforms off; its hash is in the manifest as `svg_sha256`, checked by `UiReferenceCheck`. `59-inline-svg` and `63-svg-css-paint` gained theirs; their screenshots and geometry did not change.

**Gates:** `Test` (3,152 passed; `ReferenceSetTests` skips the `.svg.json` files in its 1/64 px grid check, as their values are script's floats); `UiReferenceCheck` 121 of 121. `82-svg-chart` gives its dashes, joins and caps as presentation attributes: the engine's CSS does not have those properties yet (SV6), and a reference page's sheet must be in the subset.

**Found in Chromium's geometry:** an SVG element's client rect is the bounds of its object bounding box's corners carried through its screen CTM, without the stroke (a 2 px stroked rect's rect is its fill's) and not the tight bounds of a transformed curve (a circle under a skew gives its bounding square's corners); a group's `getBBox` is the union of its children's in its own user space.

### SV2 (2026-12-18): SVG elements retained beside the box tree

**What changed.** An outer `svg` stays a replaced box in CSS layout; its elements are retained by an `SvgScene` (`paint/svg/`), one per outer svg element, kept with the element. The scene holds a node per rendered element in tree order (groups `g` and `a`; `path`, `rect`, `circle`, `ellipse`, `line`, `polyline`, `polygon`), each with its transform attribute, its path in its own user units and its object bounding box (curves bounded at their extrema), and draws them at the svg's content box in device px into a live image (premultiplied RGBA, as a canvas's), which the svg's box shows. The drawing is made when the renderer sizes the image (`ImageStore.SizedFor`), so a nested document's svg, whose image the host's store adopts, draws through the host's renderer too. `ImageStore.InlineSvg` and its write-out are gone, and with them the markup kept as keys.

**Invalidation per element.** An attribute of an element inside the svg marks that element's node and repaints the svg; a presentation attribute restyles the element first; a restyle of an element inside the svg is a repaint, never a layout, and the scene sees the replaced style object when it draws; an insertion or removal under an SVG element rebuilds the scene's node list (keeping each node's geometry) and repaints. Only the outer svg's `width`, `height`, `viewBox` and `preserveAspectRatio` lay it out. `fill`, `stroke`, `stroke-width` and the opacities are paint properties now (`properties.txt`). Measured by `SvgSceneTests` on 2,000 rects: one rect's `y` reads one node, rebuilds nothing, rasterises once and leaves layout's pass count alone; a class on the svg that recolours every rect repaints without layout; an inserted circle rebuilds the list once and reads one node.

**The decisions of §8 taken here:**
- *Where geometry lives:* in a structure parallel to the box tree, owned by the outer svg element (`SvgScene`), not on layout boxes of a new kind. SVG has no box layout, and the box tree is built again at every layout (Tech-Debt S51), where the scene must outlive layouts for a change to cost what it touches; a box per SVG element would also make every SVG change a layout.
- *Path coverage:* the scene paints with `PathRasterizer`, the scanline coverage `SvgRasterizer` and the canvas already share, so SVG in an `img` and inline SVG cover pixels the same way; no new coverage code.
- *Presentation attributes:* lengths, `viewBox`, `preserveAspectRatio`, transform lists, path data and the basic shapes are parsed by `SvgParser`'s and `SvgPath`'s code, shared; every property comes from the style engine. Until SV6 gives CSS the properties, caps, joins, the miter limit and the fill rule are read from presentation attributes by the scene, inherited through its nodes.
- *Paint:* CPU coverage into a live image, uploaded by the renderer as a canvas's frame is. A GPU path renderer is left for os.net with the canvas, as the plan's last open decision allows.

**Measured.** The icon page (300 and 3,000 inline octicons, the engine alone, no renderer): a path's `fill` attribute changed costs 0.20 ms an update at 300 icons (1.4 ms before) and 0.76 ms at 3,000 (5.6 ms), the rest being the page's repaint; a row's colour class 0.24 and 0.49 ms. The stock chart (the browser on private packages of this stage, alone, 10 iterations, alternated with the SV1 build in one session): 622.5 ms against 629.7 ms, within the run-to-run noise (other agents' builds moved the machine's load between 4 and 15); its profile puts the SVG pipeline at 6.5% of the UI thread's busy samples, from 11.3%, all of it rasterising (`PathRasterizer.Cover`): the write-out and the re-parse are gone. The zoom step still ends with 448 elements (SV4).

**References.** The harness's SVG dump now includes the outer svg itself, and `80-svg-transforms` gained an svg with padding and a border: Chromium's `getScreenCTM` starts at the content box (Engineering-Notes). The five SVG pages' `.svg.json` were written again; their screenshots and geometry did not change but 80's, which the engine matches.

**Gates:** `Test` (3,249: 3,248 passed and `WebMirrorTests.AStalledViewerNeitherBlocksTheAppNorGrowsPastItsLimit` failed under a load average of 19, Tech-Debt S129, passing alone after); `UiReferenceCheck` 122 of 122; `Templates -p:TemplatesRun=true` passed; the packages packed. The browser at its `99416aa` on private packages of this stage: `Test` 378 of 378; `Wpt` lost two, neither this stage's: `timer-nesting-not-inherited-in-microtask.html` (the browser's W14 flake, passing alone) and `xhr/send-timeout-events.htm` (harness OK to TIMEOUT, which fails the same way on packages of master's `eeb0535` without this stage, while the browser's own build on older packages passes it: a change in the engine between them, not looked into here).

**Found:** the browser shows a page as a nested document, whose image ids its host's store adopts by copying the decoded image; the first version kept scenes in a dictionary of the store that made them, so the host's renderer never drew them. The scene rides on the decoded image now (`DecodedImage.Scene`), and `SvgSceneTests.AnAdoptedDrawingIsDrawnThroughTheHostsStore` covers it.

### SV3 (2026-12-18): geometry and hit-testing

**The API the browser binds** (`DocumentView`, queries on the element, the open decision of §8): `TryGetSvgBox` (`getBBox`: the object bounding box in the element's own user units; a group's and the outer svg's the union of their rendered children's, each through its transform), `TryGetSvgMatrix` (`getCTM` to the outer svg's content box in CSS px, or with `screen` `getScreenCTM` to the viewport, through the scroll offsets and the CSS transforms around the svg), `TryGetBoundingClientRect` for an element inside an svg (its box's corners through its screen CTM, as Chromium measures it), `HitTest` (the display list's hit refined inside an svg to the element drawn under the point) and `ElementsAt` (the shape before its svg). Interaction targets events and `:hover` through `HitTest`. Queries were chosen over a geometry object per element: the browser binds each SVG method to one call, nothing is allocated per element, and the scene stays the one owner of the geometry; an element its svg does not draw, or one in an svg that is not rendered, answers false. An element left out of rendering (`display: none`, its own or an ancestor's) has an empty box and client rect at 0, 0, as in Chromium.

**Hit-testing** follows `pointer-events` (SVG 2 §15.6): its SVG values are in the registry now (`visiblePainted` to `bounding-box`; an HTML box takes them as `auto`). A shape is tested topmost first in paint order, by its transformed bounds first, then by its fill under its fill rule and its stroke's outline through the same `PathRasterizer` edges that cover it (`Contains` takes the even-odd rule now). Nothing drawn under the point hits the svg itself.

**Agreement with Chromium** (`SvgGeometryTests.GeometryMatchesChromiums`, against each page's `.svg.json`): every element of `80-svg-transforms` and `81-svg-styled`, the outer svgs included, within 0.02 px for client rects, 0.01 user units for boxes and 0.001 for matrices, under nested translate, rotate, scale, skew and matrix transforms, viewBoxes under every `preserveAspectRatio` kind, an svg with padding and a border, `display: none` and `visibility: hidden`. `82-svg-chart` joins with text (SV6). Hit tests: a fill, a stroke whose fill is none (hit on the stroke, not inside), two shapes with `pointer-events: none` over each other, a shape under a rotation (hit at its turned corner, missed at its unturned one), a fill-less shape with `pointer-events: all`, and the pointer over a shape hovering it and its group.

**The stock chart's zoom** now ends with 442 elements and 2,781 characters of text, Chromium's counts: the library maps the wheel event through an SVG element's `getBoundingClientRect`, which the existing binding answers from the engine now. The browser's W44 needs no binding for its anchor; SV4 binds the rest. Its time is unchanged (607.6 ms a mean over 10 iterations under the profiler, the SVG share 6.9% against SV2's 6.5%, within noise).

**Gates:** `Test` 3,257 passed; `UiReferenceCheck` 122 of 122; `Templates -p:TemplatesRun=true` passed; packed. The browser on private packages of this stage: `Test` 377 of 378 (`ViewTests`' page in a view failed once, Ended for Closed, and passes alone); `Wpt` lost the timer-nesting flake, `module/evaluation-error-3.html` (passing alone twice) and SV2's `xhr/send-timeout-events.htm`.

**Found:** a scene measured by the renderer at whole device px and by script's queries at layout's fractions undid each other's size at each call, reading every element again: the stock chart took 2.2 s a mean over three iterations until a size within a device px of the last stopped counting as a change (and with a viewBox, where percentages do not refer to the box, none does).

### SV5 (2026-12-18): retained paint per element, a change repainting its area

**Damage.** Each node keeps the device px it may paint as last drawn (its box's corners through its transform, grown by what its stroke can reach and a pixel of anti-aliasing; a group's the union of its children's). A drawing paints again only the union of the old and new bounds of the nodes read again since the last one, and everything under a group that was; the whole drawing after a resize or an insertion or removal, or when the union passes half of it. The painter clears and covers only that rectangle (`PathRasterizer.Clip`), passes over a node or group whose bounds miss it, composites layers within it, and the frame is set with it as its changed rectangle, so the renderer uploads only it. `SvgSceneTests`: one rect of 2,000 moved repaints a rectangle of at most 12 × 8 px holding where it was and where it is, one to four shapes, and the drawing then equals a fresh one of the same markup byte for byte; a group's opacity repaints the whole drawing (its bars cover it) and equals a fresh one too.

**Coverage made cheaper** (in `PathRasterizer`, which the canvas shares; its tests pass unchanged): a rect, and a stroke of a rect or of a path of separate horizontal and vertical segments (a `line`, a candle's wicks) with butt or square caps, under a transform that keeps axes aligned, is covered exactly as rectangles (`CoverRect`) without its edges; a row's coverage visits only the pixels a span touched and the runs between them, each touched pixel once (a stamp per pixel), so a long stroke that turns back costs its crossings rather than its width; and the active edges stay in the last sub-scanline's order of x, so each sub-scanline's insertion sort moves little.

**Measured** on the stock chart's own markup (captured from the workload's frame, 784 × 500 px, 773 elements; a throwaway program on the engine alone): a whole redraw (its first group's transform changed) 5.4–6.8 ms, from 11–16 ms at SV2; one rect's `y` changed 0.6–0.8 ms an update, layout and style included, from 11.5 ms. In the browser (the profile of SV1, under a load average of 10–15): the SVG pipeline is 4.1% of the UI thread's busy samples (11.3% at SV1, 6.5% at SV2), the zoom step ends with 442 elements, the longest frame 46 ms (74 ms at SV1). The suite's mean under the profiler was 811 ms, within the noise of the machine's load; a pan or zoom moves every element, so each such frame is a whole redraw. §2's 2% is not met: the rest is `PathRasterizer.Cover`'s 16 sub-scanlines a row, which an exact area coverage (as font rasterisers accumulate signed areas) would cut by about that factor; Tech-Debt E13 holds it.

**Gates:** `Test` 3,259 passed; `UiReferenceCheck` 122 of 122 (the reference pages' SVG and canvas frames within their budgets with the new coverage); `Templates -p:TemplatesRun=true` passed; packed. The browser's gates ran with SV4's bindings on this stage's packages (its commit).

**Memory** (§6's risk): a node holds its path's verbs and points, its box, bounds and stroke properties, about 100 bytes plus 8 a point; the drawing is the content box's RGBA twice (the scene's buffer and the live image's), 3 MB for the chart, where the picture before kept its markup string, document and rasters for every distinct markup.

### SV6, first part (2026-12-18): text, nested svg, dashes

**Text** (`SvgText`): a `text` element is a node of its scene, its `tspan`s standing for it (their attributes and restyles mark it). Its characters, white space collapsed as `white-space: normal` does across its pieces, are shaped by the layout's text port in each piece's font (family, weight, slant and size from the computed style), from its current text position: the first value of `x`, `y`, `dx` and `dy` on the text and on each tspan (`em` and `ex` of the element's font size), an `x` starting a chunk that `text-anchor` (from attributes, inherited through the nodes) moves by its advance. Glyph outlines from the text port, placed at the pen on the alphabetic baseline, are filled (and stroked) in their piece's element's paint. The box is the union of the glyphs' cells, each its advance wide and the face's ascent and descent tall; a tspan's is its own runs'. A text node's characters changed under an SVG element mark its text and repaint, with no layout (`ATextsCharactersChangedRepaintWithoutLayout`). Hit-testing takes a text by its box. `82-svg-chart` (its labels, anchors and `dy` in ems) joins the painted pages and the geometry test; Chromium's text boxes agree to within 1.05 px: advances differ by up to about 1.2%, and a tspan placed by `x` or `dy` at a text's end is a px narrower than Chromium's, not explained (Tech-Debt E13).

**Nested svg**: a group whose transform places it at its `x` and `y` and fits its viewBox into its `width` and `height` (100% of the viewport around it where absent) by its preserveAspectRatio. Its content is not clipped to it, percentages inside it still refer to the outer viewport, and `getCTM` inside it runs to the outer svg, not to it.

**Dashes**: `stroke-dasharray` (an odd count repeated, a negative value or a zero sum drawing solid) and `stroke-dashoffset`, from presentation attributes, inherited through the nodes, drawn through `PathRasterizer`'s dashes (the canvas's); a dashed stroke takes the outline path, not the rectangle one.

**Found and fixed: strokes at a device pixel ratio.** Computed lengths are device px (style zooms absolute lengths by the ratio), and SV2 to SV5 took `stroke-width` as user units, so strokes were twice as wide at ratio 2. The scene divides by the ratio now. `81-svg-styled` and the new `86-svg-text-nested` are rendered at 2 and 1.5 by the harness and match there.

**Reference page** `86-svg-text-nested`: tspans in their own fill, weight and size, `dx` and `dy`, a new chunk by `x`, the three anchors, a `font-size` attribute below a class's rule, two nested svgs, dashed lines with an offset and a pattern of four, round caps and joins, a bevel join.

**The stock chart** with its labels drawn (2,781 characters of text, which SV1 to SV5 skipped): the SVG share of the UI thread's busy samples 6.6% (4.1% at SV5 without text), the zoom step 442 elements, the longest frame 79 ms under the profiler. Alone, alternated in one session with Chromium 159 and with SV1's build: 670.0 ms against 453.2 and Chromium's 69.1, then 574.0 against 538.6 and Chromium's 58.6; the last five iterations of the second pair 249–341 ms against 239–335. The suite stays script's (W46): this plan's work does not move its time beyond the noise of the first iterations' JIT, which it does not touch.

**Gates:** `Test` 3,347: 3,346 passed and `WebMirrorTests`' stalled viewer failed once (Tech-Debt S129); `UiReferenceCheck` 129 of 129 (with 82 regenerated for its svg's background, which `PaintTests` needs, and 81 and 86 at ratios 2 and 1.5); `Templates -p:TemplatesRun=true` passed; packed.

**Left of SV6** (Tech-Debt E13): `use` and `symbol`, gradients and patterns, `clipPath`, `mask`, markers, `image`; `stroke-dasharray`, `-dashoffset`, `-linecap`, `-linejoin`, `-miterlimit`, `fill-rule` and `text-anchor` as CSS properties (adding them changes every reference page's style dump, so they come together); per-character text positions, `textPath`, baselines other than alphabetic. The stock chart defines six `clipPath`s it never references, and its labels draw now.

### SV6, use and symbol (2026-12-20)

**Instances.** A `use` is a group of its scene; the element its `href` or `xlink:href` names (by id, anywhere in the document: a hidden sprite svg of symbols is YouTube's pattern, and its illustrations reference masks and clip paths in another svg) is instanced under it as nodes of their own, a `symbol` or `svg` taking a viewport the use's `width` and `height` size (100% where absent) and its viewBox fits, the use's `x` and `y` a translation on the instance (so the use's `getCTM` leaves them out and its `getBBox` includes them, as Chromium's do). An instance's paint inherits from the use where the referenced element inherits from its own parent: the engine styles the referenced element where it is, not a copy under the use, so an inherited value is told by its equalling its parent's (`SvgPaint`; a value set equal to the parent's also takes the use's). A hit on an instance targets the use. Uses nest up to 16 deep; one that reaches itself is cut there. Any change under an svg whose elements another scene instances rebuilds and repaints that scene (a registry of dependents by outer svg); a change of an instanced element in the same svg rebuilds its own.

**Geometry of what is not drawn.** An element in `defs`, a `symbol` not instanced, or a `use` inside one now answers `getBBox` and `getCTM` from its attributes read on the spot (its matrix through its ancestors' transforms), with an empty client rect, as Chromium does; a container's box leaves out what is drawn only through a reference (symbols, clip paths, masks, markers, patterns, gradients).

**Percentages** inside a nested svg or an instanced symbol now refer to its viewport (its viewBox, else its width and height), not the outer svg's.

**Reference page** `87-svg-use`: a hidden sprite svg of symbols, a shape and a group in `defs`, used from other svgs by `xlink:href` and `href`; `fill="currentColor"` and `fill` inherited from the use, a symbol's viewBox fitted into the use's size and by `preserveAspectRatio`, a use's `x`, `y`, `transform` and `opacity`, a use of a group of the same svg, and a use nested in a symbol. Its frame matches Chromium's within the budgets, and every element's geometry, the sprite's included, agrees with Chromium's (`GeometryMatchesChromiums`). `SvgSceneTests`: a symbol of another svg drawn through a use in the use's `currentColor`, redrawn when its path changes in the sprite; a hit on the instance targets the use.

**Gates:** `Test` 3,390 of 3,391 (S129's stalled-viewer flake); `UiReferenceCheck` 131 of 131; `Templates -p:TemplatesRun=true` passed; packed.

**Left:** an instance is styled where its element is, so a rule that matches only under the use (`use .x`) does not reach it, and `:hover` on an instance's elements is the original's; instances have no DOM for script (`instanceRoot` is not bound).

### SV6, gradients (2026-12-20)

`fill` and `stroke` take a paint server's `url()` now (the `svg-paint` grammar; the url is kept as the value's object, as a background image's is). A `url()` naming a `linearGradient` or `radialGradient` by its fragment paints it (`SvgGradient`): its attributes and stops each from the first gradient of its `href` chain that has them; `gradientUnits` (the object bounding box's by default, so an empty box paints nothing), `gradientTransform`, `spreadMethod` pad, reflect and repeat; a radial gradient's centre, radius and focal point (a focal point outside the circle moved onto it); colours interpolated unpremultiplied and kept as a table of 256 premultiplied ones, each pixel's from its place in the gradient through the inverse of its shape's device transform. A `url()` naming nothing paints nothing. A stop's `stop-color` and `stop-opacity` are read from its attributes and style attribute until they are CSS properties. A change to a gradient, a stop or any element of the svg the scene does not draw now rebuilds and repaints the drawing whole. Painting covers through the gradient's sink as through the colour's, the rectangle paths included.

**Reference page** `88-svg-gradients`: horizontal and vertical linear gradients, one by a class rule, userSpaceOnUse with a translucent stop, a rotated one, reflect and repeat (the latter taking the former's stops through `href`), a radial gradient, one with a focal point, a gradient stroke and a `url()` to nothing. Its frame matches Chromium's within the budgets.

**Gates:** `Test` 3,411 passed; `UiReferenceCheck` 132 of 132; `Templates -p:TemplatesRun=true` passed; packed. The geometry test now passes over Chromium's nulls (a gradient or a stop is not an `SVGGraphicsElement`) and finds elements by tag without case (the strict parser keeps names lower case).

**Left:** a paint's fallback colour (`url(#g) red`) is not read, so a missing server paints nothing rather than the fallback; `fr`; patterns.

### SV6, clip paths and viewports (2026-12-20)

An element's `clip-path` (its attribute, or its style attribute's declaration, as the engine's CSS has no such property) naming a `clipPath` by `url(#id)` clips what it paints (`SvgClip`): the union of the clip path's shapes and of the shapes its uses reference (YouTube's illustrations clip through a `use` of a path in `defs`), each through its own transform, under the clip path's transform and, for `clipPathUnits="objectBoundingBox"`, the element's box, each by its `clip-rule`. The element paints into a layer of its own, which is composited through the clip's coverage as a mask (the union's anti-aliased edges); a group's opacity shares the layer. A hit outside the clip of the element or of an ancestor misses it. A nested `svg` whose overflow is not visible, and a symbol a use instances unless its `overflow` attribute is visible, now clip their content to their viewport the same way (a use's `x` and `y` moving the rectangle). A change of a clip path's shapes rebuilds the drawing, marking every clipped node for reading again.

**Reference page** `89-svg-clip`: a circle clipping a group, a rotated rect in the box's units, an even-odd ring, a use of a path in defs inside a clip path, a nested svg clipping what overflows its viewBox and one with `overflow: visible`, and a symbol drawn through a use clipped to its viewport; its frame matches Chromium's within the budgets (the clip's edges differ from Skia's anti-aliasing by up to about 168 of 255 in a few pixels), and its geometry agrees (a clip does not change a box, as in Chromium). `SvgSceneTests.AClipPathClipsPaintAndHitsAndFollowsItsShapes`.

**Gates:** `Test` 3,431 of 3,432 (`AsyncResourceTests`' background fetch, Tech-Debt S135, failing once); `UiReferenceCheck` 133 of 133; `Templates -p:TemplatesRun=true` passed; packed.

**Left:** a clip path's own `clip-path`, text in a clip path, a viewport clip beside an element's own clip-path (the latter wins), `clip-path` as a CSS property and its basic shapes (E31); a clip does not shrink the bounds damage and culling use.

### SV6, masks, patterns, markers and images (2026-12-20)

What is drawn only through a reference is painted on the spot from its elements (`SvgScenePainter.PaintSubtree`): shapes, text, groups (their opacity folded into their shapes), uses and images, each read as the geometry of what is not drawn is read; nested masks, markers and clips inside such content are left out.

**Masks.** An element's `mask` (attribute or style attribute) naming a `mask` composites its layer through the mask's luminance times its alpha (`mask-type: luminance`, sRGB weights), inside the mask's region (`maskUnits`, by default 10% around the box) and with its content in the box's units for `maskContentUnits="objectBoundingBox"`; a clip path on the same element multiplies in.

**Patterns.** A `url()` fill or stroke may name a `pattern` (`SvgPattern`; gradients and patterns share `SvgPaintServer`): its tile from `x`, `y`, `width`, `height` in `patternUnits` (the box's by default), `patternTransform`, a `viewBox` fitted by `preserveAspectRatio` or `patternContentUnits`, each from the first of its `href` chain that has it, the content from the first with children. The tile is painted once per shape at the device resolution of the pattern's space, clipped to the tile, then sampled bilinearly through the inverse of its placement and repeated both ways; patterns nest up to 4 deep.

**Markers.** `marker-start`, `marker-mid`, `marker-end` and `marker` (attributes or style attribute, inherited down the tree) place a marker's content at a shape's vertices (`SvgMarkers`): at the start along the first segment, at the end along the last, between along the bisector; `orient` as an angle, `auto` or `auto-start-reverse`; scaled by the stroke width unless `markerUnits="userSpaceOnUse"`; its `viewBox` fitted into `markerWidth` × `markerHeight` with `refX`, `refY` at the vertex; clipped to that viewport unless its `overflow` is visible.

**Images.** An `image` is a node of its own (`SvgNodeKind.Image`): its picture from a `data:` URL decoded by the image store, fitted into its rectangle by `preserveAspectRatio` (meet, slice, none; a missing width or height takes the picture's), sampled bilinearly, slice's samples kept inside the part drawn as Chromium's source rectangle keeps them.

**Invalidation.** A restyle of an element inside an svg that is not one of its scene's nodes (mask, pattern or marker content, a stop, an instanced element) now rebuilds and repaints the drawing whole (`SvgScene.Restyled`, called by the style engine), so a change of a mask's fill by attribute or by a rule is followed.

**Reference page** `90-svg-mask-pattern`: a luminance mask from a gradient, a mask with content in the box's units, patterns in the box's units, in user space under a patternTransform and with a viewBox, as fill and as stroke, start, mid and end markers with arrow, dot and square shapes in both marker units, and an image fitted by meet, slice and none. Its frame matches Chromium's within the budgets once the picture's colours are blocks: a 4 × 2 picture scaled 25 times showed Chromium's bilinear ramp to step every 8 px where ours is smooth (up to 7 of 255 off, 3% of pixels past 8). Its geometry agrees with Chromium's, which puts a pattern's content in the space its `patternTransform` gives. `SvgSceneTests`: a mask's luminance, a pattern's tile repeating, and each following a change of its content; a marker turned along a path; marker angles bisecting a vertex.

**Gates:** `Test` 3,456 passed; `UiReferenceCheck` 134 of 134; `Templates -p:TemplatesRun=true` passed; packed.

**Left:** `mask-type: alpha`, masks and markers inside referenced content, a mask's own mask; `image` from anything but a `data:` URL (the image store's fetches are not wired to the scene) and an SVG picture in it; patterns' `overflow: visible`; a marker's direction at a vertex is taken from the neighbouring vertices, not from a curve's tangent; hit-testing ignores masks; markers are outside a node's drawn bounds, so a repaint of part of the drawing may cut one; a picture is decoded again whenever its element is read again.

### SV6, stroke and text properties as CSS (2026-12-20)

`stroke-linecap`, `stroke-linejoin`, `stroke-miterlimit`, `stroke-dasharray`, `stroke-dashoffset`, `fill-rule`, `clip-rule`, `text-anchor` (inherited) and `stop-color`, `stop-opacity` (not) are CSS properties now, in a computed-style group of their own (`svg`), and their attributes are presentation hints with the others. `stroke-dasharray` is none or lengths separated by commas, spaces or both (a number is px; kept as given, an odd count repeated where it is drawn), `stroke-dashoffset` a length that may be negative. The scene reads them from the computed style: caps, joins, limit, rule, dashes (device px back to user units, a percentage of the viewport's normalised diagonal as `stroke-width`'s) and anchor; in an instance a value equal to its element's parent's is the use's, as paint is. A clip path's shapes take their `clip-rule` and a gradient's stops their colour and opacity (with `currentcolor`) from their styles.

Every reference page's style dump was made again with the new properties (90 dumps; no frame changed). `82-svg-chart` now sets the grid's dashes, the series' joins and caps and the title's anchor by rules, its ticks' anchors still by attributes; its frame is unchanged. `SvgSceneTests.StrokeAndTextPropertiesComeFromRulesAndAttributes`. The 18th group adds a slot to each computed style: Bootstrap's restyle, which cascades every element's two pseudo-elements again (Tech-Debt S100), went from under 700 to 704 B an element, and its bound is 725.

**Gates:** `Test` 3,456 of 3,457 (S129's stalled-viewer flake, passing alone); `UiReferenceCheck` 134 of 134; `Templates -p:TemplatesRun=true` passed; packed.

**Left:** `clip-path`, `mask` and `marker-*` stay attributes and style attributes (the engine's CSS `mask` is the HTML one; `clip-path` waits for basic shapes, E31); `paint-order`, `vector-effect`, `dominant-baseline` and `alignment-baseline` are not read; `miter-clip` and `arcs` joins are not taken (Chromium takes neither).

### SV6, closing measurement (2026-12-20)

On the browser built from these packages (its `Test` 406 of 407, `AppTests`' slow-image page passing alone; `Wpt` nothing lost, `apis/svg` 408 of 1,033 as at SV4), the Speedometer stock chart takes 641 and 661 ms against 646 ms for the build before SV1 run in the same minutes, on a machine loaded to about 8 (Chromium 69.1 and 58.6 ms, SV1): it stays script-bound, the profile 87.7% script and 5.7% SVG rasterising. The longest frame is 64 and 67 ms against that build's 82 ms; the zoom ends with Chromium's 442 elements.
