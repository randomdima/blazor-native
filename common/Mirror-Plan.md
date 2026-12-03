# Mirror plan: apps shown inside another app's page

One app (the host) shows pages of other apps (views) inside its own page, as nested documents in `iframe`s, drawn as one frame. Each guest app renders into a private document; a mirror streams that document's changes as plain data to the host, which applies them to the nested document and sends events back. Neither side holds the other's objects.

os.net needs it first: its desktop shows apps' views as tabs beside a sidebar of widgets (os.net's `4-apps/ui/Desktop-Plan.md`), and later web pages in tabs (its U6). The requirements this plan meets are in [Embedding-Requirements.md](Embedding-Requirements.md) (ER IDs). It builds on [Hosting-Model-Plan.md](Hosting-Model-Plan.md): a guest is a stock Blazor app, a view is a URL, and the host is itself an app under that plan's contract. Everything here is portable and tested on stock .NET.

Moved from os.net's Panels-Plan.md on 2026-11-29 (then stages U5.8–U5.9: a mutation feed and scoped style sheets, mirroring into a subtree of the host's document). Rewritten on 2026-12-03 for nested documents (§3.1); its stages are N1–N6 since, and os.net's plans cite those.

**Status (2026-12-03): not started.**

## 1. Starting point

- **A `UiPage` holds one `Document`** (`3-framework/common/BlazorNative.App/Hosting.cs`); nothing composes, hit-tests or moves focus across two. The engine has no `iframe`.
- **The DOM cannot simply be shared** between apps: on os.net each app loads the engine into its own load context, so one app's `Element` is another type from another's; a host holding a guest's objects would keep it alive and call into it on the wrong thread.
- **A Razor `RenderBatch` cannot cross as it is:** it refers to component instances and delegates.
- **What there is to build on:** `DomRenderer` renders Razor into any `Document`; `Interaction` dispatches events to elements; form controls keep their state on the element (`FormControl`); `Document` reports state changes to an observer (`StateObserver`), not tree or attribute changes.
- **A headless document has no layout,** so focus, scrolling and measuring do nothing useful in a guest that only renders.
- **Layout is from scratch** (Tech-Debt S51): in one document a widget's tick lays out everything, a view included.

## 2. Goal and success criteria

- **An `iframe` shows a nested document** with its own sheets, viewport, root scrolling and canvas, inside the host's frame and paint order; input, focus and selection cross frames as in Chromium (ER1–ER4, ER9).
- **A guest app is unchanged:** a stock Blazor app becomes a view by its startup, its title from `PageTitle`, its icon from its `link rel="icon"` (ER15).
- **Only data crosses:** edits and events are plain values in a versioned encoding, so a runtime's contracts carry them between apps or through a copying proxy without naming the engine's types (ER11).
- **Interaction feels local:** default actions (typing, caret, checking, focus, scrolling) happen in the host at once; a guest handler's changes arrive a batch later (ER13).
- **Costs:** a widget tick in the host does not grow with the views open; a hidden view costs nothing per frame; a typical batch is encoded and applied in under 1 ms (ER7, ER8, ER32–ER35).

## 3. Options considered

### 3.1 Where a view lives in the host

- **A. A scoped subtree** (this plan before 2026-12-03). The view's elements are children of a host element, its sheet scoped to them. One document and one layout pass, but no viewport of its own: `vh`, `position: fixed`, `@media`, root rules and root scrolling resolve against the host, isolation is a new selector rule with leaks to pin, and every view's change lays out the host.
- **B. A nested document in an `iframe` (chosen).** Viewport units, fixed positioning, media queries, root rules, scrolling and backgrounds work as in a window, unchanged; isolation comes from being a separate document; the frame is a layout boundary; it is the standard element, so the host app also runs on the web (Hosting-Model-Plan), and web pages later need exactly this. Against: composing documents, and hit testing, focus and selection across them, are new engine work. Chromium's `iframe` is the oracle.

### 3.2 What crosses

- **A. Shared DOM:** every DOM call becomes a cross-app call on the wrong thread; identity crosses; isolated guests cannot take part.
- **B. Razor render batches as data:** a proven model (Blazor Server), but tied to Razor's frame model, whose types carry an analyser warning (BL0006) and whose writer is internal; non-Razor content would fake frames.
- **C. DOM edits as data (chosen).** The guest renders into a private document (`DomRenderer`, unchanged); a mirror turns its changes into edits (insert, remove, set or remove an attribute, set text, control state); the host's applier applies them to the nested document. Events go back as data and are dispatched on the guest's own element, so Razor's handlers, `@bind` and default actions run as today. The format is the DOM's, which the engine owns. B is the fallback if the feed proves expensive.

## 4. Key design decisions and constraints

- **A view is a URL:** `iframe src` names a path on the shared origin, `/apps/{name}/` and the guest's route (Hosting-Model-Plan §4), resolved by the host to a guest's view. On the web the same URL is a real one; the mapping from names to apps is configuration.
- **The mirror is internal.** Apps never see it: a guest's components are stock Blazor, the host's components use `iframe`. Its code sits in the lowest layer that holds it: the feed, the encoding, the mirror and the applier work on documents alone, so they belong in layer 1; running a guest headless and the view seam belong in layer 3.
- **The host owns the elements; the guest owns the logic.** The applier never calls guest code. Node ids are the guest's, assigned by the mirror, stable for a node's life; the applier maps them to its elements and drops the map with the view.
- **Batches per settled render,** applied at the host's next frame, all at once; bursts coalesce, and the applier's work per frame is bounded (ER16).
- **Control state flows both ways:** typing happens in the host's control and events carry the value back; the guest setting a value sends an edit; when both change at once, the newer wins, without moving the caret the person is typing at.
- **Declarative `:preventDefault` and `:stopPropagation` cross as attributes;** the engine offers components no imperative form (Hosting-Model-Plan).
- **The encoding is versioned with a range:** an applier accepts the versions it lists and rejects others with a clear error, since apps on os.net may load different engine versions.
- **The host's own needs** (keys before a view, a view's title and close requests, the theme) are engine API that the host app reaches through its own DI services, never from its components; on the web the same services are the host app's JS over same-origin frames. Theme reaches a guest by standard means: media features set per nested document (`prefers-color-scheme`, `prefers-reduced-motion`) and a theme sheet the guest links, served by the host.
- **A frame is a layout boundary,** sized by the host; frames sized by their content are a Could.
- **The feed is off unless a mirror subscribes,** one branch on the hot path when off.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| N1 | Nested documents: `iframe` whose `src` the host resolves to a document; its own sheets, viewport, root scrolling and canvas; painted in the host's display list, clipped, in paint order; a layout boundary; a hidden frame costs nothing (ER1, ER2, ER7, ER8) | Reference pages with `iframe`s against Chromium (viewport units, fixed and sticky boxes, media queries at the frame's width, scrolling, canvas, at ratios 1, 1.5, 2); costs measured as ER7 and ER8 state |
| N2 | Input and focus across frames: hit testing, hover, cursor, wheel, keys to the focused document, Tab order through frames, `focus` and `blur` in each document; the host's key filter; selection in one document at a time (ER3–ER5, ER9) | Interaction and focus-order tests against an `iframe` reference |
| N3 | Theme into views: media features per nested document, host-served sheets changed live (ER6); needs HM3's resolver | A host's theme change restyles every view at the next frame; a view's own rules win |
| N4 | The mutation feed: tree, attributes, text, control state, off unless subscribed (ER10) | A document replayed from its feed equals the original after random edits; the feed's cost when off not measurable on the Perf scenarios |
| N5 | The mirror and the applier over an in-process transport: the encoding, events back, default actions in the host, layout-dependent calls forwarded, flow control, lifecycle (ER11–ER14, ER16, ER17, ER19) | A Razor app mirrored in process: every UiDemo tab works in a frame as in a window; `@bind` round-trips; stale events dropped; a flooding guest does not move the host's frame times; a guest in a collectible load context unloads after its view closes |
| N6 | The view seam and a sample shell: a stock Blazor app started as a view by its startup; title, icon, close both ways, visibility, size and ratio; resources through the resolver (ER15, ER18) | UiDemo and a template app as views of a sample shell in `4-apps`, titles shown, closed from either side |

**Order.** N1 and N4 are independent and start first; N2 follows N1; N3 follows N1 and HM3; N5 follows N4 (its applier targets a nested document from N1 for the full proof); N6 follows N5 and Hosting-Model-Plan HM2–HM3.

## 6. Risks

- **Composition is the largest new piece** (N1, N2): hit testing, focus and selection across documents touch `Interaction`'s core. Mitigation: Chromium's `iframe` as the oracle, reference pages first.
- **Two copies of every view's DOM** (private and nested): S61's cost per element doubles for views; measured (ER36).
- **Layout-dependent calls are a batch late** (ER14): code that reads a rect right after a change sees the previous layout. Documented and pinned by tests.
- **Large re-renders resend much:** a list re-rendered without `@key` turns into many edits; no larger than what `DomRenderer` does today, and measured.
- **Stale ids:** events for nodes the guest has removed are dropped by the mirror.

## 7. Open decisions

- The encoding in detail (records or a packed buffer), and whether layout results flow back with every frame or on request (N5).
- Whether the feed, mirror and applier form a slice of their own in `1-engine` (N4, N5).
- How the host resolves `src` below the framework: a resolver the page supplies, shared with HM3 (N1).
- Frames sized by their content (a Could).

## 8. Test intentions

On stock .NET, through lavapipe where frames are drawn:

- reference pages with `iframe`s against Chromium, at ratios;
- interaction across frames: edges, hover in and out, the innermost scroller, Tab order, the host's key filter;
- the feed replays to an equal document under random edits;
- a mirrored app equals its private document after every event; `@bind` values typed in the host reach the guest; stale events dropped;
- closing a view leaves the host's other elements, focus and Tab order untouched; a guest's code unloads;
- measured: feed cost off and on, batch size, apply time, frame costs with hidden views.

## 9. Results

Each stage's result is added here when it is done. None yet.
