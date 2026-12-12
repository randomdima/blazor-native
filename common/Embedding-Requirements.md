# Embedding requirements: apps shown inside another app's page

What the engine and framework must provide so that one app (the host) shows other apps' pages (views) inside its own page, as tabs of a browser-shaped shell, drawn as one frame. Written on 2026-12-03 from os.net's desktop plan (os.net's `4-apps/ui/Desktop-Plan.md`), its first consumer: a strip of tabs, each showing an app's view or a home screen, beside a sidebar of live widgets, every app a separate .NET app, and later web pages in tabs (os.net's U6).

This file states what is needed, with priorities and acceptance; how it is built is [Mirror-Plan.md](Mirror-Plan.md) (stages N1–N10) and [Hosting-Model-Plan.md](Hosting-Model-Plan.md) (stages HM1–HM9), and the "Met by" column names the stage or Tech-Debt item that meets each row. Everything here is portable and tested on stock .NET and this machine's Wayland session. What carries the data between apps on a given runtime (os.net's exports, a socket elsewhere) is the runtime's, not the engine's.

**Status (2026-12-03): approved by the user.** IDs are stable. Since 2026-12-04 (Mirror-Plan N6) every row met by a Mirror-Plan stage is met, ER8's guest told whether its view is shown, ER15 and ER18 with them; the rows met by Hosting-Model-Plan or Tech-Debt items keep their own state. ER37 and ER38 were added on 2026-12-05 from the desktop's apps that present through Vulkan (its §4.8, DN8 and DN9): ER37 met by Mirror-Plan N7 that day, ER38 planned (N8), raised from Could to Should the same day when os.net made import its target (its DT13). ER39 was added that day from the same apps' cursors (DN10) and met by N9.

## 1. Why the engine comes first

The shell can be built today only by workarounds that would be replaced later:

- **No embedding at all.** A `UiPage` holds one `Document`; nothing composes, hit-tests or moves focus across two.
- **A subtree is not a viewport.** An app written for a window uses `vh` and `vw`, `position: fixed`, `@media`, rules on `html` and `body`, root scrolling and the canvas's background; in a host's subtree all of these resolve against the host.
- **Layout is from scratch** (Tech-Debt S51): a clock's tick lays out the whole page, the visible view included.
- **A headless document has no layout,** so focus, scrolling and measuring do nothing useful in a guest that only renders.
- **Stock Blazor apps do not run natively** (no routing, head, static web assets; Hosting-Model-Plan §1), and a guest must be a stock app.

## 2. Terms

- **Host:** the app whose page is on screen (the shell). It owns every element drawn.
- **Guest:** an app that shows a page inside the host's. It owns its state and logic. A stock Blazor app, unchanged (Hosting-Model-Plan).
- **View:** one guest page shown in the host, named by a URL on the shared origin. A guest may show several.
- **Frame element:** the `iframe` in the host's document whose box shows a view.
- **Nested document:** the document a frame element shows, with its own sheets, viewport and scrolling, kept by the host.
- **Private document:** the guest's own, unpainted copy of its page, which its renderer writes to.
- **Mirror:** the guest side, turning the private document's changes into batches of plain data.
- **Applier:** the host side, applying batches to the nested document and sending events back as data.

## 3. Decisions these requirements rest on

- **Nested documents, not scoped subtrees,** with Chromium's `iframe` as the oracle (Mirror-Plan §3.1).
- **DOM edits as data:** the guest renders into its private document, the mirror streams its changes, the applier applies them; events go back as data and run the guest's handlers unchanged (Mirror-Plan §3.2).
- **Apps follow the hosting model's contract:** components use Blazor's API and HTML and CSS only; the host's needs beyond them are its own DI services over the engine's API (Hosting-Model-Plan §2).
- **Priorities.** Must: needed before the shell is built; without it the shell is built in a way that is replaced later. Should: needed before the shell's apps are finished. Could: wanted, not blocking.

## 4. Requirements

### 4.1 Nested documents and composition

| ID | Priority | Requirement | Accepted when | Met by |
|---|---|---|---|---|
| ER1 | Must | An `iframe` shows a nested document in its content box, its `src` resolved by the host. The nested document has its own style sheets, its own viewport (the frame's content box: `vw`, `vh`, `%` of the root, `position: fixed` and `@media` resolve against it), its own root scrolling and its own canvas background. Nothing of the host's style crosses into it but what ER6 passes. | Reference pages with `iframe`s match Chromium: viewport units, fixed and sticky boxes, media queries at the frame's width, scrolling, the canvas's background, at ratios 1, 1.5 and 2 | N1 |
| ER2 | Must | One frame draws the host and every visible nested document: each nested document painted in its frame's box, clipped to it, in the host's paint order (z-index, stacking contexts, an ancestor's opacity). Frames inside transformed ancestors are a Could. | Paint tests and reference pages; a nested document under a translucent or `overflow: hidden` ancestor | N1 |
| ER3 | Must | Input crosses frames as in a browser: pointer events reach the nested document's element under the pointer, in its own coordinates; hover, cursor and the wheel follow; keys go to the focused element in whichever document holds focus. | Interaction tests: hit testing at the frame's edges, hover leaving and entering, the wheel scrolling the innermost scroller | N2 |
| ER4 | Must | Focus traversal crosses frames: Tab enters a frame after the elements before it and leaves after its last; `focus` and `blur` fire in each document as Chromium fires them. | Focus-order tests against an `iframe` reference | N2 |
| ER5 | Must | The host sees keys first: the engine's API lets the host's own services take a key (a shortcut) before the nested document's elements see it. Engine API, reached from the host's DI services, not from components; on the web the host's JS does the same over a same-origin frame. | A host shortcut works whatever element in a view has focus; a key the host does not take reaches the view unchanged | N2 |
| ER6 | Must | The host passes a theme to views by standard means: media features set per nested document (`prefers-color-scheme`, `prefers-reduced-motion`), and a theme sheet the guest links, served by the host and changed live. | A theme change in the host restyles every view at the next frame; a view's own rules win | N3 |
| ER7 | Must | A frame is a layout boundary: a change inside a nested document styles and lays out that document only; a change in the host lays out a nested document only if its frame's size changed. | Costs measured: a widget tick in the host does not grow with the view shown; a view's change does not grow with the host's page | N1 |
| ER8 | Must | A nested document not shown (its frame `display: none`, or detached) costs nothing per frame: no style, layout, paint or animation; edits are still applied to its DOM, and it is brought up to date once when shown again. The guest is told whether its view is visible. | Frame costs with ten hidden views equal those with none; a hidden view shows its latest state on its first frame back | N1, N6, done 2026-12-04 (Mirror-Plan §9) |
| ER9 | Should | Selection and the clipboard work across documents as in a browser: a selection lives in one document at a time; copy and paste go through the host's clipboard (the system's, Tech-Debt W5). | Text selected in a view is pasted into a field in another view | N2 |

### 4.2 The mirror and the applier

| ID | Priority | Requirement | Accepted when | Met by |
|---|---|---|---|---|
| ER10 | Must | A DOM mutation feed on any document: tree, attributes, text and control state, off unless subscribed (one branch on the hot path when off). | A document replayed from its feed equals the original after random edit sequences; the feed's cost when off is not measurable on the Perf scenarios | N4 |
| ER11 | Must | A mirror that runs a guest headless into a private document and emits one batch per settled render. Batches are plain data in a versioned, self-describing encoding that names no engine type; an applier accepts a stated range of versions. | A batch survives a copy as bytes and applies to an equal document; a version outside the range is rejected with a clear error | N5 |
| ER12 | Must | An applier that applies batches to a nested document at the host's next frame, all at once, and sends events back as data (target id, kind, arguments, the control's value), dispatched on the guest's element so handlers, `@bind` and default actions run as today. Events for removed nodes are dropped. When host and guest change a control's value at once, the newer wins without moving the caret. | A Razor app mirrored in process: every UiDemo tab works in a frame as in a window; `@bind` values round-trip; stale events dropped; typing while the guest rewrites the value keeps the caret | N5 |
| ER13 | Must | Default actions happen in the host at once (typing, caret, selection, checking a box, focus, scrolling); a guest handler's changes come back a batch later. Declarative `:preventDefault` and `:stopPropagation` cross as attributes, applied without a round trip. There is no imperative form. | Tests for each kind: typing never waits for the guest; a `:preventDefault` key stays out of a field | N5 |
| ER14 | Must | Calls that need layout work in a guest: Blazor's focus (`FocusAsync`, `FocusOnNavigate`) and the engine's API used by a guest's DI services are sent to the host and applied there; measurements return the host's latest layout, a batch late. | Each call's test in a mirrored app; a field focused when a view opens | N5 |
| ER15 | Must | A view seam: a stock Blazor app becomes a view by its startup (on os.net, its platform's choice) instead of opening a window. Its title comes from `PageTitle`, its icon from its `link rel="icon"`; close requests go both ways; visibility, size, the device pixel ratio and the system scale reach it. | UiDemo and a template app run as views of a sample shell, titles shown, closed from either side | N6, done 2026-12-04 (Mirror-Plan §9) |
| ER16 | Must | Flow control: the applier's work per frame is bounded; batches arriving faster than frames are coalesced; a guest whose queue stays over its bound is reported to the host, which can cut it off. The host's frame time never depends on a guest. | A flooding guest: the host's frame times stay within budget, and the host is told | N5 |
| ER17 | Must | Lifecycle: a view is opened, closed by either side, and torn down when the guest ends or stops answering; the nested document and its ids go with it, leaving the host's other elements, focus and Tab order untouched. Neither side keeps the other's objects, so a guest's code unloads. | Tests for each order (guest ends, host closes, guest hangs, host restarts and the guest opens its view again); a guest in a collectible load context unloads | N5 |
| ER18 | Should | Resources in views: a guest's static web assets (images, fonts, sheets) reach the host through the URL resolver, as bytes in the batch or as paths the host reads, chosen per transport; cached per view. | A guest's icon and a font of its own drawn in its view | N6, HM3, done 2026-12-04 (Mirror-Plan §9) |
| ER19 | Must | An in-process transport for tests and development: host and guests in one process, crossing only through the encoding. | The tests above run over it | N5 |

### 4.3 Content

| ID | Priority | Requirement | Accepted when | Met by |
|---|---|---|---|---|
| ER20 | Must | Icons sharp at any ratio: `@font-face` from a local URL, so an icon font can be used (its licence under Design.md §4). | A page with `@font-face` matches Chromium at ratios 1, 1.5 and 2 | HM7 |
| ER21 | Should | Images from `data:` URLs and static web assets; density variants (`srcset` with `x` descriptors) chosen by the ratio. | Reference pages with `data:` images and `srcset` | HM3, HM4 |
| ER22 | Should | Font fallback: a character the page's fonts lack is drawn from another face, at least the vendored ones and a symbols face. | Symbols and arrows outside Liberation drawn | HM7 (E6) |
| ER23 | Should | SVG as an image, a subset for icons: `path`, basic shapes, fill, stroke, `viewBox`; inline `svg` for simple charts is a Could. | Reference pages against Chromium | HM5 (E13) |

### 4.4 Layout

| ID | Priority | Requirement | Accepted when | Met by |
|---|---|---|---|---|
| ER24 | Should | CSS grid: `grid-template-*`, `repeat()`, `fr`, `minmax()`, `auto-fill`/`auto-fit`, gaps, line placement and areas. | Reference pages against Chromium | E1 |
| ER25 | Could | `contain: layout`, `paint` and `size` as boundaries inside one document. | Costs measured: a change inside a contained box does not grow with the page | Later |
| ER26 | Could | Layout kept between passes, if ER7 and ER25 leave a page over budget. | Measured on the Perf scenarios | S51 |
| ER27 | Should | Tables (`display: table` and its parts); stock apps use them through Bootstrap. | Reference pages against Chromium | HM6, done 2026-12-04 (Hosting-Model-Plan §9) |

### 4.5 Controls and interaction

| ID | Priority | Requirement | Accepted when | Met by |
|---|---|---|---|---|
| ER28 | Should | `input type="range"` and `type="number"`. | Form reference pages against Chromium | E2 |
| ER29 | Should | A `select` whose list scrolls and fits the viewport (and transforms), with type-ahead, `optgroup` labels and keyboard navigation; inside a view its list may extend past the frame, as Chromium's does. | A select of 400 options in a view: opened, scrolled, chosen by typing | E2 |
| ER30 | Should | Pointer capture in the engine's API, for a host's own services (dragging tabs, resizing panes): `pointermove` delivered to the capturing element outside its box, `lostpointercapture`. | A drag leaving the element's box and the window's | N2 |
| ER31 | Should | Scroll offsets in the engine's API, for a host's own services: read and set, with the scroll range, so a log stays pinned to its end unless the user scrolled up (S87 settled with it). | A terminal-like scenario keeps its end in view until scrolled away | S87 |

### 4.6 Costs

The budgets os.net's system UI works to (its System-UI-Plan §2), on its Venus guest; on this machine the Perf scenarios measure the same:

| ID | Priority | Requirement | Met by |
|---|---|---|---|
| ER32 | Must | A host frame with a text change outside every frame (a clock tick) ≤ 2 ms on the UI thread, whatever views are open. | N1 |
| ER33 | Must | A layout change inside a view ≤ 8 ms from the batch's arrival to the frame's submission, for a page of UiDemo's size. | N5 |
| ER34 | Must | A typical batch (tens of edits) encoded and applied in < 1 ms together; an event's crossing < 0.5 ms each way, transport excluded. | N5 |
| ER35 | Must | Idle: no work and no allocation per frame when nothing changes, with views open and hidden. | N1, N5 |
| ER36 | Should | Memory per view stated: the private document and the nested document together, against the same page in a window. | N5 |

### 4.7 Pixels another producer draws

An app that presents through Vulkan itself (os.net's GPU samples) has no document to nest: the host shows its frames in a tab as an image that changes, and the pointer shape the app sets as that image's cursor (os.net's Desktop-Plan §4.8).

| ID | Priority | Requirement | Accepted when | Met by |
|---|---|---|---|---|
| ER37 | Must | A live image: the host registers one by name through the engine's API (its own DI services, never its components) and an `img` shows it by a URL in a scheme the engine owns, which resolves only natively (a browser, the web mirror's viewers included, shows nothing broken). Its pixels and size are set from any thread with a version, copied into the engine's buffer with no allocation per frame once warm; the producer never waits on the UI thread for longer than a copy. A new version wakes the page and is uploaded at its next frame, only its changed rectangle when the producer says which; a new size lays the page out again, a new version of the same size does not; nothing is done while nothing changes. Its natural size is its frame's in device px. Unregistered, or never registered, its `img` draws nothing, without error. | Render tests on lavapipe: a frame drawn at its device-pixel size, opaque; a new version drawn without a layout and only its rectangle uploaded; an unchanged version neither a change nor uploaded; a new size laid out again; an unknown name drawing nothing until registered and nothing once removed; a producer thread setting frames while the UI thread renders, no frame torn and nothing allocated on either thread once warm | N7, done 2026-12-05 (Mirror-Plan §9) |
| ER38 | Should | A live image's source given as a GPU image by handle (memory another app's swapchain was allocated in), sampled in place: acquired by the producer's fence, which the renderer waits on before its first read; released once the renderer's last read of it finished, the host told, in whatever order the reads finish (a newer image may be released before an older one); behind the same name and `img`, so pages do not change. The planned target, the copy (ER37) its fallback, as Wayland's linux-dmabuf with `wl_buffer.release` or explicit sync's release points, Android's BufferQueue acquire and release fences, DXGI's flip model and `CAMetalLayer`'s drawables have it (os.net, 2026-12-05). | A second device or queue's image shown without a copy, not read before its fence signalled; each image released once the frames that sampled it finished, a release after a newer image's allowed; a page written for ER37 unchanged | N8, done 2026-12-11 (Mirror-Plan §9; Tech-Debt E27 for what is left) |
| ER39 | Should | A cursor image: the host sets a pointer shape by name through the engine's API (its own DI services, never its components), from any thread: straight-alpha ARGB pixels, a hot spot, and the device pixel ratio they were drawn for. An element shows it by standard CSS, `cursor: url(NAME-URL) [x y], KEYWORD`, the URL in a scheme the engine owns; a change shows at once while the pointer is over such an element. The platform shows it as the pointer, scaled to the display's ratio as it scales keyword cursors; a platform of keyword cursors, a browser, and a name not set show the keyword. | Interaction and platform tests: the image set from another thread given to the platform, waking the page; a new image at once, an unchanged one not again; the first set image of a list, a hot spot written after the URL; a hidden one hiding the pointer; a removed or unknown name and a keyword-only platform showing the keyword; the grammar parsed and its errors reported | N9, done 2026-12-05 (Mirror-Plan §9) |

## 5. Out of scope

- The runtime's transport and contracts (on os.net: its compositor and view contracts over exports, app manifests, the desktop and its apps; os.net's `Desktop-Plan.md`).
- Web content from the network: the spec parser, JavaScript and fetching (os.net's U6). ER1's nested document is what it will reuse.
- Isolation and security between guests: guests are trusted apps of the same machine. Untrusted content needs its own review when web pages arrive.
- Accessibility (E8) and input methods (E7).
