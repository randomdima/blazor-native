# 1-engine — the engine

The portable engine: it parses HTML and CSS, styles, lays out and paints a document, and draws it with Vulkan. Depends on nothing of this repository; layers 2–4 build on it (layers: [Structure-Plan.md](../common/Structure-Plan.md)).

| Slice | Holds |
| --- | --- |
| [common/](common/) | `BlazorNative` (DOM, markup, CSS, style, layout, paint, view); `tests/` (the reference pages, Chromium's renderings of them and their harness); `tools/` (the source generators, the CSS colour snapshot) |
| [text/](text/) | `BlazorNative.Text` (fonts, shaping, line breaking, glyphs); `fonts/` (Liberation, vendored); `tests/` (the text references and their harness); `tools/` (the Unicode snapshot) |
| [vulkan/](vulkan/) | `BlazorNative.Vulkan` (the renderer: `renderer/`, its device glue `glue/`, `shaders/`); `tools/Shaders.targets` (GLSL to SPIR-V) |
| [mirror/](mirror/) | `BlazorNative.Mirror` (Mirror-Plan.md N5: a document's changes as versioned bytes, the applier that builds a nested document from them, events back as data, the in-process channel) |
| [canvas/](canvas/) | `BlazorNative.Canvas` (Web-Pages-Plan.md WE23: a `canvas` element's 2D context, rasterised on the CPU over the core's path coverage, its frames shown by the element through the core's `CanvasImage`); its tests are in the root `common/tests` (`CanvasTests`) |
| [web/](web/) | `BlazorNative.Html` (Web-Pages-Plan.md WE2–WE4: the web's HTML parser, `tokenizer/`, `tree/`, `encoding/`, `api/`); `tests/` (the html5lib-tests runner and its baseline, the parser's bench) |

Plans: [UI-Engine-Plan.md](UI-Engine-Plan.md) (U1, static HTML on screen), [Interaction-Plan.md](Interaction-Plan.md) (U3, interactive HTML without script), [SVG-Plan.md](SVG-Plan.md) (SV1–SV7, inline SVG as part of the document), [Memory-Plan.md](Memory-Plan.md) (ME1–ME9, what the engine keeps and how to keep less). The engine's side of [Web-Pages-Plan.md](../common/Web-Pages-Plan.md) (WE2–WE4: the HTML parser) lands in `web/`. The engine's halves of [Mirror-Plan.md](../common/Mirror-Plan.md) (nested documents, the feed, the mirror and the applier: N1–N5) and [Hosting-Model-Plan.md](../common/Hosting-Model-Plan.md) (HM4–HM7) land here; both plans sit in `common/`, as they span layers.
