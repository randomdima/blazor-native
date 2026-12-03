# Mirror plan: apps shown inside another app's page

One app (the host) shows pages of other apps (views) inside its own page, as nested documents in `iframe`s, drawn as one frame. Each guest app renders into a private document; a mirror streams that document's changes as plain data to the host, which applies them to the nested document and sends events back. Neither side holds the other's objects.

os.net needs it first: its desktop shows apps' views as tabs beside a sidebar of widgets (os.net's `4-apps/ui/Desktop-Plan.md`), and later web pages in tabs (its U6). The requirements this plan meets are in [Embedding-Requirements.md](Embedding-Requirements.md) (ER IDs). It builds on [Hosting-Model-Plan.md](Hosting-Model-Plan.md): a guest is a stock Blazor app, a view is a URL, and the host is itself an app under that plan's contract. Everything here is portable and tested on stock .NET.

Moved from os.net's Panels-Plan.md on 2026-11-29 (then stages U5.8–U5.9: a mutation feed and scoped style sheets, mirroring into a subtree of the host's document). Rewritten on 2026-12-03 for nested documents (§3.1); its stages are N1–N6 since, and os.net's plans cite those.

**Status (2026-12-03): N4 done (§9): the mutation feed.**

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
- Whether the mirror and the applier form a slice of their own in `1-engine` (N5). The feed is in `1-engine/common` (§9, N4).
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

Each stage's result is added here when it is done.

### N4: the mutation feed (2026-12-03)

**What it is.** `MutationFeed` (`1-engine/common/BlazorNative/markup/MutationFeed.cs`): `MutationFeed.Subscribe(document)` starts it, `Take()` hands out the records since the last take, `Dispose()` stops it. A record (`Mutation`) is a struct of plain values: a kind, node ids, an attribute's or tag's atom, a string, and a selection's two positions; no engine object. The kinds: elements, text nodes and comments created; a node inserted before a sibling (or at the end) and removed; an attribute set and removed; a text set; a control's value set, a checkbox or radio checked or unchecked, a text control's selection, a select's option chosen; a node released. Only the tree, attributes, text and control state are reported; what interaction keeps (hover, focus, `:target`, an open select's list, the caret's blink, a field's scroll), listeners and the doctype are not, as the host owns them (ER13) or Razor's events cross as N5's data.

**How nodes are named.** The feed gives ids, the document 1, and keeps them on the node (`Node.FeedId`, an int that fits beside `Flags` in the padding: an element is still 216 B and a text node 64 B) and in a table for `NodeOf(id)`, which N5's events coming back need. A node is known from the subscription (its first records describe the document's tree as created and inserted nodes, so a subscriber starts from an empty document and the records alone) or from being inserted into a known node, its subtree reported with it. Every change to a known node is reported, also while it is out of the tree, so a moved node, which the DOM removes and inserts again, keeps its id and its content is not sent again. At a take, removed nodes still out of the tree are released, with their subtrees, one record a node; their ids are reused from the next take on. A subscriber that tags the events it sends back with the take they saw can drop those that name an id released since (§6, stale ids).

**Batches.** The feed does not batch: the subscriber takes at settled points, which is where N5 makes a batch. `DomRenderer` moves keyed rows by removing all of them and inserting them again, so a take in the middle of a render batch would release and resend them; N5 takes after a batch (`DomRenderer.ProcessPendingRender` returning to depth 0, or the host's frame). The span `Take` returns is the feed's own array, read before the document changes again; N5 encodes from it. Names are atoms of the guest's table, which N5's encoding turns into strings (the tests' replica, a document with an atom table of its own, does the same).

**Off.** Each mutation point (`ParentNode.InsertBefore`, `RemoveChild`, `TextNode.Data`, `Element.SetAttribute`, `RemoveAttribute`, and `FormControl`'s value, checkedness, selection, choice and creation) tests `FeedId` of the node it changes, and calls the feed only when it is not 0: one field read and one branch, with no feed in sight. The parser's appends do not report and only ever build nodes no feed knows.

**Where it lives.** In `1-engine/common`, beside the DOM: its hooks are at the DOM's mutation points and read an internal field, and a feed outside the assembly would need a public hook on every mutation point, a call through an interface or delegate when on and a public way to set ids. Its public surface (records, `IdOf`, `NodeOf`, `Take`) is all N5's mirror and applier need besides the DOM's own API, so they can form a slice of their own (`1-engine/mirror/`) that references `1-engine/common`, if N5 finds they want one.

**Control state.** A control's state is the element's from when the control is made (`FormControl.Of`, on first ask; with a view the style engine asks at its first visit), so it is reported then: a text control's value and selection, a checkable's value and checkedness, a select's value asked for or option chosen (after its options, which it names). A known element's control made later reports itself the same way; until then its attributes are its state. Found while writing it: Razor sets a new select's value before its options exist, and the feed first reported nothing for a select made before it was known, so the replica chose the first option; the Razor test caught it. A select's value asked for is resolved to an option when first read, at each side's own time, which can differ between the two documents with duplicate option values (Tech-Debt S94, before N5's proof).

**Tests** (stock .NET): `MutationFeedTests` replays 200 seeds of 400 random edits each through the DOM's API (nodes made, inserted, moved, removed and kept, changed while out of the tree, put back inside a new subtree; attributes including `type`, `value`, `checked` and `name`; text; controls typed into, selected in, checked, chosen, given values before they are in the tree), a third subscribed from the start and the rest after up to 60 edits, taking at random points: the replica, a document rebuilt from the records alone with its own atom table, equals the original after each take, tags, attributes in order, text, comments and every control's value, checkedness, selection and option, and the feed knows exactly the document's nodes. Unsubscribing clears every id, records nothing more, and a new subscription replays again; ids stay with moved nodes and go with removed ones; the feed allocates nothing per edit once its arrays have grown (attribute, text, move, selection, take). `MutationFeedRazorTests` renders a page of keyed components with bound fields, checkboxes and selects, markup and an unkeyed list through `DomRenderer`, changed at random over 300 renders for 8 seeds (half subscribed after the first render), with controls typed into and checked between renders: equal after every render. Breaking one hook (checkedness) fails both.

**Cost off** (the `Perf` target, three runs at the base commit and two with the feed, alternating in one session): within the runs' spread. The rows bench's edits per row: Razor at 10,000 rows, keyed prepend 1.19–1.32 µs without and 1.21–1.23 with; a component a row 2.84–3.34 and 2.81–3.06 µs; direct API append 0.04–0.08 and 0.04–0.06 µs; one row of 1,000 changed through Razor 0.053–0.058 and 0.056 ms; pointerbench's 100,000 inline-style edits applied 8.1–10.0 and 8.2 ms a move. Bytes are equal but for the ones that vary between runs of one build (Engineering-Notes, Measuring).

**Cost on** (a probe in `.tmp/n4`: the rows bench's list as Razor rows `<li class title>text <span>` and their direct-API equals, 1,000 and 10,000 rows, a new feed each round so its arrays grow from empty, off and on alternating in one process, medians of 7, two runs): a text set +0.003–0.025 µs, an attribute set +0.00–0.02 µs, a keyed move (2 records) +0.00–0.05 µs, a removal +0.00–0.03 µs and its release at the take 0.02–0.21 µs (5–6 records), a new row (11 records direct, 13 through Razor) +0.04–0.35 µs and 0.07–1.4 KB, nearly all of it the fresh feed's arrays growing (40 B a record, 8 B an id), up to +0.73 µs in one run of the direct appends. Through Razor a text, attribute or move costs 0–13% more than without, a removal 11–17%, a new row 10–100% on a fresh feed. Subscribing to a list of 20,000 rows (80,000–100,000 nodes) took 3.8–4.6 ms.

**For N5.** Take after a settled render; encode atoms as names; keep a map from ids to the host's elements, and drop an id at its release; tag events with the take they saw; when an event from the host sets a guest control's value, the feed reports it back as a record, which the mirror must recognise as the host's own (ER12's newer-wins rule); S94 first.
