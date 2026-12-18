# Blazor Native — design

The engine's foundations: what it is built from, the rules it is built to, and why. The plans build on it, each in the layer it is about or in `common/` when it spans layers ([README.md](../README.md), Layout): UI-Engine-Plan U1 and Interaction-Plan U3 in `1-engine/`, Cross-Platform-Plan X0–X5 in `2-platforms/`, Components-Plan U4 in `3-framework/`, Hosting-Model-Plan HM0–HM9, Mirror-Plan N1–N6 and the project-wide ones here.

This started as os.net's UI-Plan.md (§2–§4 and §6–§8), where the engine was designed for os.net's own UI, and moved here with the engine on 2026-11-29. The phases U1–U4 keep their names. os.net's UI-Plan keeps os.net's side: the phases as a whole, input devices (U2), the system UI (U5) and the browser (U6). Where a rule below cites os.net's costs, it is because they shaped the engine. The engine is portable .NET and runs on any runtime with a Vulkan driver.

## 1. Goals

- **Managed only.** Everything that runs on the CPU is .NET: no native engine, no WebView, no script. The web mirror ([Web-Mirror-Plan.md](Web-Mirror-Plan.md)) shows an app's document in browsers too: its applier script runs only in the viewer's browser, as `blazor.web.js` does for Blazor Server, while the engine and the app's native code run none and only send and take bytes over a socket (the user accepted this distinction on 2026-12-04).
- **Vulkan is the platform.** The engine draws only through Vulkan, on whatever device the runtime offers. Without a working Vulkan device an app has no UI: os.net shows its text console, a desktop app reports why (`UiSystemCheck`). There is no CPU or software fallback renderer (Tech-Debt S42).
- **No work when nothing changes,** and no allocations per frame once warm. Style, layout and display-list building run on change, never every frame.
- **Engine logic tested on stock .NET,** the Vulkan backend included, through lavapipe.
- **A Blazor hosting model, beside Server, WebAssembly and Hybrid** (the user, 2026-12-03; [Hosting-Model-Plan.md](Hosting-Model-Plan.md)). A stock Blazor app builds natively by changing its startup and DI registrations only; its components, pages and services reference nothing of Blazor Native. Components get what a browser gives them, minus JS, plus nothing: Blazor's .NET API and HTML and CSS as Chromium renders them, so what runs natively runs in a browser. The engine's own API serves startup and DI code and apps written against the C# DOM API, never components.
- **Real web pages, for a browser** (the user, 2026-12-12; [Browser-Requirements.md](Browser-Requirements.md)). A browser built on the engine (its own project, `blazor-native-browser`) shows pages from the network: the spec HTML parser beside the strict one, asynchronous loading, the DOM's events and the surface its bindings call, and the CSS its target sites use. The engine still runs no script; the browser's bindings call its C# DOM. Apps pay nothing for it (Browser-Requirements §3).

**Not goals:** JavaScript and the browser's own APIs, in any form (Blazor's two focus calls apart, Hosting-Model-Plan §3.3); a window system or compositor (an app's page may nest other documents in `iframe`s, [Mirror-Plan.md](Mirror-Plan.md), but the app draws one frame), a fallback renderer without Vulkan, conformance to the full web platform (the web is in scope as far as the browser's target sites use it, not the whole platform), accessibility trees and screen readers (later), right-to-left and complex-script UI before a stage needs it (§2.3), printing.

## 2. Options considered

### 2.1 The engine: native, or managed

- **Existing native engines** (Chromium, WebKit, Servo, Ultralight, litehtml, Sciter): rejected. They are native code and need POSIX, GL or both, which os.net lacks and §1 rules out.
- **A managed engine, assembled from packages and our own code.** Chosen. The split by layer follows.

### 2.2 Which layers to take from packages

| Layer | Option | How it works | Fit here | Choice |
|---|---|---|---|---|
| HTML parsing and DOM | AngleSharp (MIT) | Spec HTML5 tokenizer and tree builder with full error recovery; a W3C DOM behind interfaces, an object per node, events | Every DOM access is an interface call (§3.2); a large footprint per node; error recovery is unneeded for markup apps write | Its DOM not in the engine. Its tree builder ported onto the engine's DOM for the web's parser (`BlazorNative.Html`, Web-Pages-Plan WE2); a host-side test oracle |
| CSS | AngleSharp.Css (MIT) | Spec CSS parsing into a CSSOM of boxed, untyped values; computed styles by matching elements against the sheets | Cost grows with elements × rules and allocates per value, which restyling on every hover cannot afford | Our own; AngleSharp.Css as an oracle |
| Layout | HTML-Renderer and its PeachPDF fork (BSD-3) | A CSS 2.1 subset (block, inline, float, table) over a drawing adapter; properties kept as strings and parsed during layout; text measured word by word; not incremental; no flex or grid | Not a base for a modern, incremental engine | Our own. HTML-Renderer is a reference for CSS 2.1 edge cases. Taffy (Rust, MIT) is a reference for flex and grid; its algorithms port directly, and its tests are generated from fixtures rendered in Chrome |
| Fonts, shaping, bidi, line breaking | SixLabors.Fonts (Six Labors Split License) | Managed OpenType with GSUB/GPOS shaping, Unicode data, outlines | Its licence is conditional and 3.x needs a licence key: excluded by §4 | Not used |
| | StbTrueTypeSharp (MIT; a C# port of stb_truetype, public domain or MIT) | TrueType parsing, glyph lookup, metrics, `kern` and GPOS pair kerning, outlines, an anti-aliasing rasteriser; no GSUB | Latin UI text needs no more; pointer-based ported C | A candidate for U1, behind the text port, or a reference for our own reader |
| | Typography (LayoutFarm, MIT; sources only, no maintained package) | Managed OpenType reader, partial GSUB/GPOS | Licence of every file to be checked | A reference, or sources to port |
| | HarfBuzz and HarfRust (MIT) | The reference shaping engine and its Rust port | Native or Rust; too large to port for U1 | The reference for complex-script shaping later |
| Image decoding | Our own (ImageSharp's split licence is excluded) | — | PNG needs only inflate, which os.net's guest lacks; JPEG, WebP and GIF written from their specifications (Web-Pages-Plan.md WE29); SVG (a subset for icons) parsed and rasterised by our own code since Hosting-Model-Plan.md HM5 | Decided; inflate's source open (§7) |

**Why so much of our own:** the parts that decide performance are style matching, the cascade, the computed-style layout and incremental layout. Packages model them as interface-based or boxed object graphs. On os.net those run worst (os.net's UI-Plan §1: interface and virtual calls 4.8–7.7 ns against 0.2–0.3 ns on stock, delegates 7 ns, LINQ about 20 times as slow, until its guarded devirtualisation), and they are slower than they need be on stock .NET too. Text is ours as well: no managed shaping package meets §4's licence rule. U1 needs Latin shaping only (kerning, simple ligatures), with Unicode data generated from the Unicode Character Database. Complex scripts come later, ported from HarfBuzz or HarfRust (MIT).

**Rough size of our own parts:** a strict markup parser and the DOM are small. CSS parsing, selector matching and the cascade are medium. Layout (block, inline, flex, then grid, incremental) is large. The display list and the Vulkan renderer are medium.

**Measured by the spike** ([common/tests/perf/HtmlSpike](tests/perf/HtmlSpike/README.md), in os.net's guest under KVM):

- A prototype written to §3.2's rules styles a page of 2,852 elements in 1.08 ms, within 1.1–1.3 times stock .NET.
- AngleSharp.Css takes 52.7 ms through its best API and 1.05 s through `GetComputedStyle`, at 2.6 times stock.
- SixLabors.Fonts 3.x shapes 10,000 characters in 1.76 ms, but it is excluded by its licence (§4); its first call also costs 1.8 s in the guest.

The split above stands, with text moved to our own code.

### 2.3 Text

- **Shaping, Unicode algorithms and glyph rasterising are ours.** Each glyph is rasterised once on the CPU, by size and subpixel position (and under a transform at rest, by the transform's linear part: §3.3), into a coverage atlas that the GPU samples. That is preparation of data, not rendering of frames, and a compute shader may take it over later.
- **Fonts:** Liberation Sans (Regular, Bold, Italic) and Liberation Mono (Regular), OFL-1.1 with TrueType outlines, in `1-engine/text/fonts/` with notices. That is the minimum: more families and scripts are added later as files. Noto Sans Symbols 2 (OFL-1.1) joined them as the symbols face of font fallback (Hosting-Model-Plan HM7): a character a style's fonts lack is drawn from the next of its families that has it, then from the vendored faces, then from the system's (fontconfig's directories on Linux, read in managed code), each choice cached per character.
- **Our own shaper** covers Latin first (kerning, ligatures). Complex-script shaping is HarfBuzz-sized: it comes later, ported from HarfBuzz or HarfRust (MIT), not written from scratch.
- **Unicode data** (line-break, bidi and script classes) is generated at build time from the Unicode Character Database (Unicode License v3), since a runtime in invariant globalization mode (os.net's) brings none.

### 2.4 Rendering

- **A. The CPU, into the screen's rows.**
  - For: works on every display; about 3 ms from present to shown on os.net; testable without a GPU.
  - Against: CPU cost grows with resolution and motion: full-screen animation at 1440p or 4K would take whole cores. It is what other systems fall back to, not their main path.
- **B. Vulkan, through Vortice. Chosen, as the only renderer.**
  - For: little CPU per frame; smooth at high resolution; effects (shadows, blur, transforms, layers) are natural.
  - The CPU path's advantages are matched by design (§3.3): no work when nothing changes, frames shown when ready instead of queued, a retained GPU scene, damage tracking, and tests on lavapipe.
  - Against: no UI where Vulkan does not work (on os.net, its native AMD backend before G7); frame times under os.net's Venus move with the host's GPU load.
- **C. A compute rasteriser in the style of Vello** (Apache/MIT).
  - For: the best vector quality; compute was os.net's most mature Vulkan path.
  - Against: about 10–15 dispatches per frame, roughly 1.5–2 ms through Venus; atomics and subgroups make it a hard input for a shader compiler of one's own. Kept as a later option inside B if vector-heavy content needs it.
- **Fallbacks, rejected for now:**
  - **A CPU backend for the display list** (C# twins of the shaders, about 1–1.5k lines): a second implementation of every paint rule, kept in step forever. Low-priority tech debt (S42).
  - **A software Vulkan device** (on os.net, a backend under its `IGpuBackend`): it would have to execute every Vulkan structure and compile SPIR-V to IL, which is much larger.
  - **GPU paths other than Vulkan:** on os.net none removes what limits the Vulkan path, which is Venus and presentation, not the API.

### 2.5 Control logic (U4)

- **Razor components (`Microsoft.AspNetCore.Components`) with a custom renderer.**
  - How it works: Razor compiles to C# at build time. Components write render-tree frames into pooled arrays, the renderer diffs them into batches of edits, and an abstract `Renderer` subclass applies the edits to its target. Events go back through the renderer's dispatch. BlazorWebView and bUnit are existing non-browser targets.
  - For: official source, struct-based and pooled on its hot path, with error boundaries, DI integration and CSS isolation. Reflection runs only when a component is created or its parameters are set.
  - Against: it brings Blazor's concepts and a dependency on ASP.NET Core's shared framework. Its event model assumes browser-style events, which our DOM has to provide.
- **Our own C# API over the DOM**, imperative or declarative.
  - For: no dependency, and shaped exactly to the engine.
  - Against: a component and diffing model of our own is a worse copy of one that exists.
- **Both, layered:** a direct C# DOM API is the engine's own surface in any case, and a Razor renderer sits on it.
- **Decided** (user, 2026-11-29, from U4.3's numbers): both, layered (Components-Plan.md).

## 3. Key design decisions and constraints

### 3.1 Layers

The engine is a library with layers that do not reach past their neighbours:

- **document:** the DOM, and a strict parser for markup files;
- **style:** CSS parsing, selector matching, the cascade, computed values;
- **layout:** the box tree, formatting contexts, text layout through the shaping port;
- **paint:** a display list of rectangles, borders, rounded rectangles, glyph runs, images, clips and layers;
- **render:** the Vulkan renderer, which turns the display list into GPU work and presents it;
- **input routing (U3):** hit testing on the layout, focus, pointer capture, default actions.

The display list stays free of Vulkan types, so the paint layer is testable alone and a fallback (S42) could be added later without touching layout. The authoring layer (Razor or the direct API) sits above the document. A browser would add a parser and script beside it.

### 3.2 Performance rules

- **The core is sealed classes, structs, arrays and spans.** No interface hierarchy for nodes, no LINQ on hot paths (§2.2's call costs). This was a choice for os.net's runtime and holds for any runtime: it is also what fast engines do.
- **Computed styles are typed and shared.** Elements with equal styles share one computed style, as Blink and Servo do.
- **Selector matching is indexed** by id, class and tag, and matched right to left.
- **Layout is incremental:** dirty flags up the tree, cached results keyed by the constraints they were computed under. A change to one element re-lays out only what depends on it. (Not yet: Tech-Debt S51.)
- **Diagnostics cost nothing when off.** A measurement (bytes allocated per stage, counters, what an event cost Razor) runs only with `PerformanceDiagnostics` on, a `static readonly` read once per process that the JIT folds; off, its readers give 0 and the path is the one that ran before it was added. Off is the default everywhere; only an explicit setting turns it on (Engineering-Notes.md, Measuring). Stage times and the host's frame timings are not diagnostics: they predate them, a `Stopwatch` read per stage, and `UiPage.Presented` and `BLAZOR_NATIVE_METRICS` report them.
- **The display list is rebuilt only for damaged subtrees,** from pooled storage. Nothing allocates per frame once warm. (In part: a repaint writes the whole list, but only what the viewport can show, and between layouts classifies only the boxes of what changed; partitions are not spliced: Performance-Plan.md P15, Tech-Debt S50.)

### 3.3 Rendering on Vulkan

- **Render on change.** There is no frame loop. A change to the document asks for a frame; a running transition or animation keeps asking until it ends; an idle screen submits and presents nothing.
- **Show when ready.** A frame is shown as soon as it is ready, capped at the display's rate, instead of queuing two frames in FIFO order. Continuous motion uses mailbox presentation. Where mailbox alone would draw past the display's rate, the platform paces the host by the display's own signal (`UiPlatform.FrameWaitMilliseconds`): on Wayland a frame callback asked for with each frame, with a fallback so a hidden window never blocks (Performance-Plan.md P8). A platform without such a signal draws each frame once the one before it is shown (VK_KHR_present_wait, where the device offers it), so a frame shows a refresh after its present, not behind FIFO's queue (Tech-Debt S64); Wayland keeps its callbacks, as present wait there halves the rate while the compositor paints early in the refresh (S82). (os.net paces presents with its own timer, since virtio-gpu has no vertical blank; its S41.)
- **A retained GPU scene.** Instance data lives in mapped buffers, and only the entries of changed nodes are rewritten. Command buffers are recorded again only when the structure changes. (So far for transforms: every instance refers to a table of matrices, and a change of transforms alone rewrites their entries in the display list and the renderer, nothing painted, Performance-Plan.md P18. Any other change paints the list again and rebuilds the instances: Tech-Debt S50.)
- **Few pipelines with analytic coverage.** Rectangles and rounded rectangles with borders, glyphs, images and gradients, each anti-aliased by distance in its fragment shader rather than by multisampling. A frame is a handful of draws.
- **Shade only what can be covered** (Performance-Plan.md P12). A vertex shader reads its instance and hands it to the fragments as flat inputs, member by member (a struct between stages crashes some Android 10 drivers): a fragment shader reads no instance buffer per pixel. Borders and outer shadows are drawn as the strips around their holes, and a fragment that the shape cannot cover leaves before the costly part (a shadow's blur, a border's sides). Each such remedy draws the same pixels, compared exactly.
- **Text under a transform is rasterised under it, unless the transform moves** (Tech-Debt S77, 2026-12-01). At rest, each glyph is rasterised under the matrix's linear part (its masks keyed by the matrix, in steps of 1/4096) and placed untransformed where the matrix takes its laid-out origin, as Skia draws it. A transform whose matrix changes in two consecutive builds moves: its text is its upright mask sampled through the matrix, so an animation rasterises nothing per frame, the atlas does not grow with it, and a change of transforms alone stays a rewrite of the table (Performance-Plan.md P18). Once the moving transforms have stood still for 100 ms the host asks for one more frame (`UiRenderer.SettleMilliseconds`, `Settle`), which rasterises that text under its final matrix, as Chromium rasterises again a layer it composited while it animated. A build places at most about an atlas page of such text (in em squares), and a build after the atlas started again samples it all, so transformed text alone never makes one frame's masks overflow the atlas. Upright text can: a build after the atlas started again grows it, to four times its pages, rather than start it again, and past that leaves the glyphs that do not fit out of the frame (Tech-Debt S79).
- **Damage.** Redraw only the damaged rectangles over a persistent target, and pass the damage on to the display where the platform supports it. (Not yet: Tech-Debt S50.)
- **Layers are cached** in images where it pays (scrolled content, animated transforms and opacity), so motion recomposites instead of redrawing. (Not yet: S50.)
- **The device glue** (`1-engine/vulkan/BlazorNative.Vulkan/glue/`: device, presentation, pipelines; `1-engine/vulkan/tools/Shaders.targets`) began as a copy of os.net's Vulkan sample glue at the split and is the renderer's own. os.net's samples are driver tests and keep theirs (os.net's OS-Plan D65), so the two may diverge; a fix found in one is checked against the other.
- **Device loss.** The scene is rebuilt from the display list on a new device. When no device can be opened, the app reports it (os.net returns the screen to its text console).

### 3.4 Supported CSS is an explicit subset

- The engine supports a stated list of properties, values, selectors and units, which grows by stage, and by what the browser's target sites use (Browser-Requirements.md WR9).
- Anything outside it is reported as a diagnostic, not silently approximated.
- U1's list covers at least:
  - type, class, id, attribute, descendant and child selectors, and simple pseudo-classes;
  - the cascade, inheritance and custom properties;
  - the box model, `display` (block, inline, inline-block, none, flex, and `contents`, whose element's content is laid out as its parent's, its children blockified by the nearest ancestor that makes a box: Hosting-Model-Plan HM9, Tech-Debt E23);
  - tables (Hosting-Model-Plan HM6): `display: table`, `inline-table` and their parts, anonymous table objects, captions, `colspan` and `rowspan`, `border-collapse` (separate with `border-spacing`, collapse with CSS 2.1's conflict resolution), `table-layout` (auto and fixed), `caption-side`, `empty-cells`, `vertical-align` in cells; laid out as Chromium's TableNG lays them out (Tech-Debt E19–E21 for what is left);
  - `position` (static, relative, absolute, fixed), `overflow` clipping;
  - colours, borders, rounded corners, opacity;
  - backgrounds (Hosting-Model-Plan HM4): layers of `url()` images (files and `data:` URLs, PNG and SVG) and linear gradients, with `background-size` (lengths, percentages, `auto`, `cover`, `contain`), `background-position` (keywords, lengths, percentages, the four-value form, and the `-x`/`-y` longhands), `background-repeat` (`repeat`, `no-repeat`, `repeat-x`, `repeat-y`, `space`, `round`), `background-origin` and `background-clip` (border, padding and content boxes), `background-attachment` (`scroll`, `fixed`; `local` as `scroll`), and the `background` shorthand; the root's background over the whole canvas. A layer of an image is one display-list command however many tiles it has, the renderer finding each pixel's tile; a gradient layer is a fill per tile (Tech-Debt E22 for what is left);
  - fonts, `@font-face` (family, `src` with `url()`, `format()` and `local()`, weight or a weight range, style; TrueType outlines from local URLs, Hosting-Model-Plan HM7), text alignment, `white-space` per inline run, soft wrap opportunities between runs as Chromium places them (Tech-Debt E26 for what is left), and decoration: `text-decoration-line` and `-color` (solid lines, thickness and offset auto; Tech-Debt E11 for what is left);
  - images: PNG, and SVG as an image (`img`, files and `data:` URLs) in a subset for icons, rasterised on the CPU at the drawn size in device px: `svg` with `viewBox`, `width`, `height` and `preserveAspectRatio`; `path` (the whole grammar), `rect`, `circle`, `ellipse`, `line`, `polyline`, `polygon`; `g` and `a` with `transform`; fill and stroke in solid colours and `currentColor` (black in an image), `fill-rule`, stroke width, caps, joins and miter limit, `opacity`, `fill-opacity`, `stroke-opacity`; presentation attributes and `style` attributes. Other SVG elements and properties are skipped with a diagnostic (Hosting-Model-Plan.md HM5, Tech-Debt E13 for what is left); inline `svg` is parsed, not drawn; live images, an `img` whose `src` is `bn-live:NAME`, pixels the host's producer sets (Mirror-Plan.md N7), in the engine only;
  - `cursor`: its keywords (CSS UI 4 §5.1, without the zoom keywords and the single-direction resizes), and `url()` images each with an optional hot spot before the keyword, in the standard grammar. Only the host's cursor images show, `url(bn-cursor:NAME)` (Mirror-Plan.md N9); any other URL falls to the next as one that fails to load does (Tech-Debt E28). Standard syntax was chosen over an engine API naming an element: the element side is plain CSS the page already writes, the hot spot works as CSS defines it for a cursor file that carries its own, and a browser (a web build, the web mirror's viewers) shows the keyword;
  - stylesheets from `link` and `style` in the head, and `@import` at a sheet's start without conditions (Hosting-Model-Plan HM3), each URL relative to its sheet;
  - frames: `iframe` shows a nested document in its content box, resolved from its `src` by the host ([Mirror-Plan.md](Mirror-Plan.md) N1); `srcdoc`, `sandbox` and script are not read;
  - `@media`: the types `all` and `screen`, `not`, `only` and `and`; `width`, `height` (with min-/max- and the range forms) and `orientation`; and the user preferences `prefers-color-scheme`, `prefers-reduced-motion` and `prefers-contrast`, with a value or alone (Mirror-Plan N3). Preferences are set per document: from the platform for a page, from the host for a nested one. The `color-scheme` property is not supported (Tech-Debt S99);
  - px, em, rem, %, vw and vh, angles (deg, rad, grad, turn), and `calc()`, `min()`, `max()`, `clamp()`, `sin()`, `cos()`, `tan()`, `asin()`, `acos()`, `atan()` and `atan2()` over them, with `e` and `pi` (Tech-Debt E9 for what is left).

  Grid, floats and filters come when a stage needs them; transforms came with U3.6 and `box-shadow` with Tech-Debt E5.

### 3.5 Markup files are strict

- The engine loads markup that apps write. The parser accepts well-formed HTML and rejects the rest with a location, not HTML5's error recovery. Inside `svg` and `math` any element may close itself (`<circle />`), as in HTML's foreign content. An element the engine does not know is kept as a plain element with a warning; a valid custom element name (`nav-menu`: a hyphen, HTML §4.13.3) is accepted silently, as such elements are styled and laid out as any other.
- The web's markup goes through the spec parser (`BlazorNative.Html`, Web-Pages-Plan WE2–WE4: WHATWG HTML §13.2 with its error recovery, incremental, with script points), a library of its own that apps on the strict parser never load. Both feed the same DOM.

### 3.6 Device pixels: the ratio is zoom at style

A page is drawn at the display's native resolution, one buffer pixel per device pixel, while a CSS px keeps the size the user chose for the desktop ([HiDPI-Plan.md](HiDPI-Plan.md), done 2026-12-01). Blink's design ("zoom for DSF"), and the only one with an oracle: Chromium at `--force-device-scale-factor`.

- **Three units, two boundaries.** *CSS px* are what the page writes and reads, and equal the compositor's logical px. *Device px* are what style computes to and what layout, paint, hit testing, glyphs, the renderer and the swapchain use. *Logical surface coordinates* are the platform protocol's (Wayland's sizes, regions and pointer positions). The page boundary converts CSS ↔ device, the platform converts logical ↔ device, and nowhere else converts: logical coordinates never reach the engine, CSS px never reach the renderer.
- **The ratio is zoom at style.** Absolute lengths are multiplied by the device pixel ratio where style computes them (`ValueComputer`), px inside transforms, origins, shadows, gradients and math functions included; em, rem, percentages and viewport units resolve against bases already in device px and are not zoomed again. `@media` compares the viewport divided back to CSS px. Layout, paint, glyphs and the renderer know no ratio: they work in device px exactly as they did in px. Border widths and font metrics round in device px, as Chromium's do.
- **The engine's own lengths are CSS px**, multiplied where they are used (`LayoutUnits.DevicePixels`, `DeviceLine`): scroll steps, scrollbars, the caret, form controls' marks and lists, images' natural sizes, the window frame. Where Chromium does not zoom one (an outside list marker's offsets), the oracle decides.
- **The page sees CSS px.** Points reach `Interaction` in device px; event coordinates (`double`, fractional at a ratio), client rects and the window's inner size are divided by the ratio on the way out, once.
- **The ratio belongs to a document view** (`StyleEngine.DeviceScale`, set through `DocumentView`/`UiPage.DeviceScale`). A change of ratio restyles and lays out the whole document, as a font load would: it happens when a window changes outputs, not per frame. Scroll offsets are rescaled so the page stays where it was in CSS px, and nothing transitions.
- **The platform reports the ratio** (`UiPlatform.DeviceScale`, 1 by default) and its size in device px; a platform that has not been taught one reports 1. `BLAZOR_NATIVE_RATIO` replaces the platform's ratio, for tests and for displays a heuristic gets wrong. On a display without a compositor the ratio comes from the display's physical size against CSS's 96 dpi reference (`UiDisplay`).
- **No per-frame cost.** The ratio is applied when styles are computed and when input arrives; at ratio 1 everything is a multiplication by one. At a ratio, a transform, origin or shadow whose lengths are all px is zoomed once per declared object and shared (`ZoomedValues`), as the declared object is shared at 1 (§3.2).

## 4. Licences

- Blazor Native is MIT ([LICENSE](../LICENSE)); third-party components are listed in [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).
- **Dependencies and ported code must be under an open-source licence with no further conditions.** Packages that need a licence key, a registration, a revenue tier or a commercial licence alongside a conditional open-source one are not used. One example is the Six Labors Split License (SixLabors.Fonts, ImageSharp). Permissive licences (MIT, BSD, Apache-2.0, zlib, Unicode, OFL for fonts) may be ported or vendored, with notices. Copyleft code (MPL, LGPL) is read, never copied; GPL code is never copied or linked.
- Every dependency and ported source is checked against this rule before it is used; a package whose terms change is replaced behind its port.

## 5. Risks and failure modes

- **Scope creep in CSS.** Without a stated subset, "make this page look right" grows without end. Mitigation: §3.4's list, diagnostics for anything outside it, and reference pages chosen in advance.
- **Collections during motion.** A full collection costs two to three frames (23–57 ms on os.net). Mitigation: no allocations per frame (§3.2), restyle and relayout only on change, and per-frame allocation counted in tests.
- **Interface-heavy code paths.** Packages or our own code built on interfaces and LINQ pay 10–30 times the stock call cost on os.net. Mitigation: §3.2, and the spike measured before any package was adopted.
- **No UI without Vulkan.** Accepted; a fallback renderer is S42.
- **Text quality.** Without hinting, small text can look soft at 96 dpi. Mitigation: fonts designed for unhinted rendering, careful gamma and coverage handling; subpixel rendering is a later decision.
- **Reference differences.** A browser engine renders text with its own rasteriser, and pixels differ slightly between Vulkan drivers (RADV, lavapipe, others). Mitigation: compare layout geometry exactly, and pixels with a tolerance or with text masked.

## 6. Test intentions

On stock .NET (the `Test` target):

- the markup parser: accepts the documents it should, and rejects malformed ones with locations;
- CSS parsing and the cascade: computed styles match an oracle (AngleSharp.Css, or Chromium's computed styles) for a corpus of documents;
- layout: box geometry matches Chromium's for reference pages, exactly where the subset is meant to match;
- the display list: the primitives and their order for reference pages;
- the Vulkan renderer on lavapipe: frames match stored references within a tolerance;
- incremental layout: after a change, the result equals a full layout of the changed document;
- input routing: hit testing, focus order and default actions on synthetic event sequences (U3).

On a runtime's own screen (os.net's `VenusTest`, a desktop window): reference pages shown and read back, relayout on resize, an idle page presenting nothing, no allocation per frame once warm.

Measured and recorded: time to first frame for a reference page (cold and warm), restyle and relayout after a hover change, input to shown, and frame times under scrolling.

## 7. Open decisions

- **Fonts:** which sizes the default UI uses; which families join Liberation later.
- **Image formats:** decided 2026-12-18 (Web-Pages-Plan.md WE29): PNG, JPEG, WebP and GIF, written here. Still open: whether inflate comes from the runtime's `System.IO.Compression` (os.net's guest lacks its native shim) or privately in the engine.
- **Glyph rasterising:** on the CPU into the atlas (the starting point), or in a compute shader later.
- **Threads:** whether shaping and display-list building run off the UI thread, or only when measurements ask for it.
- **Decided:** references are Chromium's (UI-Engine-Plan.md); the authoring model is Razor layered on the direct API (§2.5).
