# 1-engine — the engine

The portable engine: it parses HTML and CSS, styles, lays out and paints a document, and draws it with Vulkan. Depends on nothing of this repository; layers 2–4 build on it (layers: [Structure-Plan.md](../common/Structure-Plan.md)).

| Slice | Holds |
| --- | --- |
| [common/](common/) | `BlazorNative` (DOM, markup, CSS, style, layout, paint, view); `tests/` (the reference pages, Chromium's renderings of them and their harness); `tools/` (the source generators, the CSS colour snapshot) |
| [text/](text/) | `BlazorNative.Text` (fonts, shaping, line breaking, glyphs); `fonts/` (Liberation, vendored); `tests/` (the text references and their harness); `tools/` (the Unicode snapshot) |
| [vulkan/](vulkan/) | `BlazorNative.Vulkan` (the renderer: `renderer/`, its device glue `glue/`, `shaders/`); `tools/Shaders.targets` (GLSL to SPIR-V) |

Plans: [UI-Engine-Plan.md](UI-Engine-Plan.md) (U1, static HTML on screen), [Interaction-Plan.md](Interaction-Plan.md) (U3, interactive HTML without script). The engine's halves of [Mirror-Plan.md](../common/Mirror-Plan.md) (nested documents, the feed, the mirror and the applier: N1–N5) and [Hosting-Model-Plan.md](../common/Hosting-Model-Plan.md) (HM4–HM7) land here; both plans sit in `common/`, as they span layers.
