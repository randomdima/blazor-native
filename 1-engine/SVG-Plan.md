# SVG-Plan — inline SVG as part of the document

Stages SV1–SV7. Results go in §9.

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
- The Speedometer stock-chart suite's time against Chromium falls substantially from 6.1×. The exact target is set from SV1's profile.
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

(Filled in per stage.)
