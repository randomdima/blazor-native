# Mirror plan: a document mirrored as data, and scoped style sheets

An app renders part of its UI into a private document, and a mirror streams that document's changes as plain data to another document, owned by someone else, which applies them and sends events back. That is how an app shows a panel inside another app's page without either holding the other's objects.

os.net needs it first: its desktop shows panels from other apps (os.net's Panels-Plan.md, System-UI-Plan U5.7–U5.12). There, this plan's work is stages **U5.8** (the engine) and **U5.9** (the mirror and the applier). os.net keeps the contracts that carry the data between its apps, the desktop's panel area and the panel apps. Everything here is portable and tested on stock .NET.

Moved from os.net's Panels-Plan.md on 2026-11-29, when the engine moved here. It sits in the root `common/` since 2026-12-03 (Review-Plan Q8), as its stages span layers 1 and 3 (Structure-Plan §6).

**Status (2026-12-03): not started.** U5.8 and U5.9 wait for os.net's panels (its Panels-Plan U5.8–U5.12), the first user.

## 1. Starting point

- **The DOM cannot simply be shared** between two apps. On os.net each app loads the engine into its own load context, so one app's `Element` is a different type from another's. Even within one context, a host holding a guest's elements, or the guest holding the host's delegates, keeps the guest alive and calls into it on the wrong thread.
- **A `RenderBatch` cannot cross as it is:** it refers to component instances and delegates.
- **What there is to build on:**
  - `DomRenderer` renders Razor into any `Document`;
  - `Interaction` dispatches events to elements;
  - form controls keep their state on the element (`FormControl`);
  - `Document` already reports state changes to an observer (`StateObserver`), but not tree or attribute changes.

## 2. Goal and success criteria

- **A document mirrors into another.** A component rendered headless into a private document appears, edit by edit, in a subtree of another document, styled by its own sheet, and updates as it changes.
- **Interaction works as on any element of the receiving document:** pointer, keys and focus, and typing into fields with caret and selection drawn by the receiver. The sender's Razor handlers run on the sender's thread and see the values typed; `@bind` works unchanged.
- **Only data crosses:** edits and events are plain values (ids, names, strings, numbers). Neither side holds the other's objects, so a host's contracts can carry them, between apps or through a copying proxy, without referencing the engine's types.
- **Costs:** the feed costs nothing measurable when no mirror subscribes; a typical change (tens of edits) is turned into a batch and applied in well under 1 ms.

## 3. Options considered

### 3.1 What crosses

- **A. Shared DOM.** Put the engine in a shared context and hand the guest a proxy to a subtree of the host's document.
  - For: no new format.
  - Against: every DOM call becomes a cross-app call on the wrong thread; object identity crosses; a guest could hold the host's elements past its end; isolated guests could not take part at all.
- **B. Razor render batches as data.** Serialize Blazor's `RenderBatch`, as Blazor Server does over SignalR, and apply the batch with a data-driven twin of `DomRenderer`. Events go back by handler id.
  - For: a proven model; the batch is already a minimal diff.
  - Against: it ties the format to Razor's frame model, which can change between releases (the RenderTree types carry an analyser warning, BL0006); Blazor Server's writer is internal, so it would be rewritten; content not written in Razor would have to fake frames.
- **C. DOM edits as data (recommended).** The guest renders into a private, detached document (its `DomRenderer`, unchanged). A mirror turns that document's changes into an edit stream: insert element or text, remove, set or remove an attribute, set text. The receiver applies the stream to a subtree it owns. Events go back as data (target node id, event kind, arguments, the control's value), and the mirror dispatches them on the private document's element, so Razor's handlers, `@bind` and default actions run as they do today.
  - For: the format is the DOM's, which the engine owns, so it outlives Razor changes; any authoring model works; it is data only; `DomRenderer` and `Interaction` are reused as they are.
  - Against: a mutation feed is new engine work; the guest keeps a second, unpainted copy of its DOM, which costs memory, not frames.

**Recommendation: C.** B is the fallback if the feed proves expensive.

### 3.2 Scoped style sheets

A mirrored subtree brings a style sheet. It must not restyle the receiving document, and the receiver's rules should reach into it only through what the receiver sets on the subtree's container: inherited properties such as colour and font, and custom properties.

- **Recommended:** the engine parses a sheet scoped to a container. Every selector matches only inside it, and `:root`/`html`/`body` selectors map to the container. This is the engine's own rule, not a text rewrite, so diagnostics keep the sheet's source positions.
- **Alternative:** prefix the selectors in text before parsing: cheaper, but fragile with lists, `:root` and complex selectors.

## 4. Key design decisions and constraints

- **The receiver owns the elements; the sender owns the logic.** The applier never calls sender code; events go back as data.
- **Edits are batched per sender frame.** The sender's renderer settles, and the mirror emits one batch. The applier applies a batch at its document's next frame, all at once, so bursts coalesce.
- **Node identity is the sender's.** Each mirrored node has an id the mirror assigns, stable for the node's life. The applier maps ids to its elements in a table it drops with the subtree.
- **Control state flows both ways:** typing happens in the receiver's control, and input and change events carry the value back; the sender setting a value sends an edit; when both change at once, the newer change wins, as in a browser with Blazor.
- **Focus and keys stay with the receiver's `Interaction`.** Mirrored elements take part in its Tab order as its own elements would.
- **The feed is off unless a mirror subscribes,** with one branch on the hot path when off.
- **Resources:** text and boxes first. Images and fonts are an open decision (§7). Links inside a mirrored subtree do not navigate the receiver.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| U5.8 | Engine: a DOM mutation feed (tree, attributes, text, control state) and style sheets scoped to an element | Tests on stock .NET: a document replayed from its feed equals the original after random edit sequences; a scoped sheet matches only inside its container, with `:root` mapped; costs per edit measured |
| U5.9 | Framework: a mirror that runs a component headless and emits batches, and an applier that keeps a subtree, in `BlazorNative.Components` | Tests over in-process fakes: a Razor component mirrored into a second document, events back, `@bind` values round-trip, the subtree removed on request |

os.net's Panels-Plan.md U5.9 adds its contracts over these, and U5.10–U5.12 the desktop's side.

## 6. Risks and failure modes

- **The mutation feed costs every app,** mirrored or not. Mitigation: off unless subscribed (§4); measured in U5.8 against U1's and U3's numbers.
- **Large subtrees resend much.** A list re-rendered by `@key`-less Razor turns into many edits. Mitigation: the stream is Razor's diff applied to the DOM, so it is no larger than what `DomRenderer` does today; batches are measured.
- **Event round trips feel slow.** A handler's result comes back one batch later. Mitigation: default actions (checking a box, typing, focus) happen in the receiver at once; only the handler's own changes wait.
- **Stale ids.** Events for nodes the sender has since removed are dropped by the mirror, not dispatched.
- **Style leaks.** Inherited properties and `!important` cross the scope as CSS says they do. Tests pin what leaks.
- **Layout from scratch (Tech-Debt S51).** A mirrored change lays out the whole receiving page. Receivers that show many mirrored subtrees make S51 more pressing.

## 7. Open decisions

- **The batch encoding:** records or a packed buffer; whatever a host's contracts and copying proxies carry cheaply, without referencing engine types.
- **Images and fonts in mirrored subtrees:** none at first; later bytes in the batch, or paths the receiver reads.

## 8. Test intentions

On stock .NET:

- the feed replays to an equal document under random edits;
- scoped sheets match only within their container;
- a mirrored Razor component equals its private document after every event;
- `@bind` values typed in the receiver reach the sender;
- events for removed nodes are dropped;
- removing the subtree leaves the receiver's other elements, focus and Tab order untouched;
- measured: feed cost off and on, batch size, apply time.

## 9. Results

Each stage's result is added here when it is done. None yet.
