# Web mirror plan: a native app's page, live in a browser too

A native app keeps running and drawing its own window through Vulkan, and at the same time serves its live page to browsers. Each browser shows the same controls in the same state, and its input acts on the one app. The goal is logical sameness, not pixels: each side lays out and draws the page its own way, at its own size. Later, served beyond localhost, it is a remote UI for one app, or for a shell and every view inside it.

It builds on [Mirror-Plan.md](Mirror-Plan.md), whose mutation feed, encoding and event path already carry a live document between two sides, and on [Hosting-Model-Plan.md](Hosting-Model-Plan.md), whose contract it keeps: the mirror is switched on in startup, and pages and components know nothing of it. Its stages are WM1–WM6.

**Status (2026-12-04): planned.**

## 1. Starting point

- **The mirror exists for views in one process** (Mirror-Plan N4–N6, `1-engine/mirror/BlazorNative.Mirror`):
  - `MutationFeed` records a document's changes: tree, attributes, text and control state.
  - `MirrorGuest` turns them into batches in `MirrorEncoding` (version 3: plain bytes, names defined per connection, a version range). It dispatches events coming back on its own elements, so Razor's handlers and `@bind` run as in a window.
  - `MirrorApplier` applies batches to a nested document, performs the default actions (typing, checking, choosing) on its side, and sends events back with the target's control state where the guest listens. Listening, `:preventDefault` and `:stopPropagation` cross as data per element.
  - `MirrorChannel` carries the bytes within a process.
- **What crosses is not tied to the engine's types.** It is the DOM, so a second applier in another language reads the same bytes.
- **The guest side assumes a private, headless document.** For the web mirror, the document to mirror is the one the window shows, with its own layout, focus and input. Its focus, blur and measuring are answered natively, not by the viewer.
- **One feed per document.** `MutationFeed` refuses a second subscriber ("The document has a feed already"), and `MirrorGuest` is one connection. Viewers come and go, and there may be several.
- **The app already serves its own files to itself** (`StaticWebAssets`, HM3): the host page, the CSS, the fingerprinted assets, everything a browser needs to style the same markup.
- **Proof tooling exists:** the headless platform runs an app with no window, and `HeadlessChromium` drives a browser page from C# (HM9's proof).

## 2. Goal and success criteria

- **Same controls, same state.** After each step of a scripted session:
  - the browser's DOM equals the native document's: elements, attributes, text, in order;
  - control state matches: `value`, caret and selection where focused, `checked`, the chosen option, `open`;
  - the URL matches.
  
  Layout, fonts and pixels may differ.
- **Input from either side acts on the one app.** A click, a keystroke or a typed value in a browser runs the app's handlers as a native one does, and the result reaches the window and every viewer.
- **Unchanged app.** The mirror is turned on by startup or configuration alone. Nothing in a page, component or service changes, and the web build of the same app is unaffected.
- **No cost without a viewer:** the feed is off, and nothing is allocated or encoded per frame.
- **With a viewer:**
  - the native frame time does not grow with the viewers' pace;
  - a batch is encoded within the N5 budget (under 1 ms for a typical one);
  - a slow or gone viewer never blocks the app.
- **Late join and reconnect:** a browser that connects at any moment sees the current state at once.

## 3. Options considered

### 3.1 What is mirrored

- **A. Razor render batches to stock `blazor.web.js` (Blazor Server's protocol).** The browser client exists already, but:
  - the batch writer is internal to ASP.NET;
  - batches are diffs with no snapshot for a late joiner;
  - event handler and element reference ids would be shared by two clients;
  - apps on the C# DOM API are left out.
  
  Rejected.
- **B. The engine's document through the existing mirror encoding to a browser-side applier (chosen).** It works for any app on the engine, shells included. Snapshot on join is how a guest starts already. Control state, events and listener flags are already in the encoding, and the browser does its own layout. Against: a second applier, in the browser.
- **C. Frames as video.** It needs codecs and their licences, costs bandwidth, and gives the browser no real controls. Rejected for the goal.

### 3.2 The browser side

- **A. A plain script served with the page (chosen):** a decoder of `MirrorEncoding` and an applier to the browser's DOM, a few hundred lines, no framework, no build step beyond copying it.
- **B. A Blazor WebAssembly app as the client.** It would reuse C# decoding, but downloads a runtime, and still reaches the DOM through JS interop. Rejected for size and indirection.

The script runs in the viewer's browser only, as `blazor.web.js` does for Blazor Server. The engine and native code run no script and know nothing of it: they speak bytes over a socket. Design.md §1's not-goal (JavaScript in any form) is about the engine; the plan records this distinction there in WM1 (§4).

### 3.3 The server

- **A. `HttpListener`.** It is in the BCL and has WebSockets, but HTTPS on Linux is unreliable.
- **B. A small listener on sockets**, with `WebSocket.CreateFromStream` after a minimal HTTP/1.1 upgrade. No dependency and works under NativeAOT, but HTTP parsing is ours to get right.
- **C. Kestrel.** TLS, HTTP/2 and ASP.NET's authentication, but it brings the ASP.NET Core shared framework into a native app.

Recommendation: A or B for local use (WM1–WM5), chosen in WM1. Kestrel comes in WM6 as an optional companion package for remote use, or as a mapping an app that is already an ASP.NET host adds to its own pipeline.

## 4. Key design decisions and constraints

- **The native document is the source of truth.** Viewers hold copies. Every change, native or from a viewer's event, happens in the native document first and reaches every viewer through the feed. A viewer's own default actions (typing, checking) show at once on its side and are confirmed or overridden by the next batch, under N5's newer-wins rule.
- **One feed, many viewers.**
  - The document's single feed fans out to per-viewer connections.
  - Each connection has its own batch sequence, names table and acknowledgements, as the encoding defines them per connection.
  - A joining viewer gets a snapshot of the document as it is now.
  - Whether one encoding is shared by viewers in step, or each viewer encodes its own, is WM1's measurement to decide.
- **Viewer UI state stays with the viewer:** hover, scroll, viewport, `@media`, selection outside controls, and which element has focus.
- **The app's calls go everywhere.** A focus or scroll into view the app asks for (Blazor's two focus calls) acts natively and is sent to each viewer.
- **Layout-dependent calls are answered natively:** measuring, bounding rects. Viewers are never asked, so their layouts never feed back into the app.
- **Events by meaning:**
  - A viewer sends DOM events on node ids where the document listens, with the target's control state, as `MirrorApplier` does.
  - Coordinates cross as the viewer's, for Blazor's `MouseEventArgs`, but nothing in the engine acts on them; the target is the id.
  - Stale ids are dropped, as for views.
- **Keys:** a viewer's keys go to the node focused in that viewer. Keys the host filters (`Interaction.AddKeyFilter`) are native only.
- **Navigation is shared state.** A viewer following a link or going back navigates the app, and every side follows. The app's URL crosses (the `Location` record), and each viewer shows it in its address bar without loading a page.
- **The page a viewer loads:**
  - the app's own host page from its static web assets, with Blazor's boot scripts left out and the applier added;
  - styles, images and fonts load by their URLs from the same server;
  - `<base href>` as the app's;
  - the body, and what `HeadOutlet` writes in the head, come from the snapshot.
- **Opt-in by startup only:**
  - a registration or a builder option, plus an environment variable for an app whose startup cannot change;
  - absent from the web build, under `BLAZOR_NATIVE`, as the rest of the native startup is.
  
  The exact API is WM1's to decide.
- **Where it lives:**
  - feed fan-out and the joining snapshot work on documents alone, so layer 1, beside the mirror;
  - the server, the page and the wiring into the host need static web assets and the host builder, so layer 3, a slice of its own;
  - the script is a static web asset of that slice's package.
  
  Structure-Plan's rules apply, and the tree check stays clean.
- **Safe by default.**
  - Bound to loopback.
  - An unguessable token per run in the URL. The app shows or logs it as it chooses.
  - The WebSocket checks `Origin` against the page's, so another site cannot drive the app.
  - Off unless configured.
  
  Anything wider is WM6, with TLS and authentication; plain HTTP never serves beyond loopback.
- **Versioning.** The script and the native side ship in one package, so they agree. The encoding's version check still refuses a mismatch with a clear message in the viewer.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| WM1 | A transport and a snapshot: the server (loopback, token, `Origin` check), WebSocket framing of mirror messages, the viewer page, feed fan-out to per-viewer connections, snapshot on join, a read-only applier script (tree, attributes, text, head) | A template app native and headless with one viewer in headless Chromium: the DOMs equal after load and after native clicks; a second viewer joins late and is equal; no cost with no viewer (UiDemo's figures unchanged) |
| WM2 | Control state both ways: `value` with caret, `checked`, the chosen option, `open` on `details` and `dialog`; newer wins while a viewer types; the app's focus and scroll calls sent to viewers | `@bind` typed in a viewer reaches the app and the window; typed natively reaches the viewer; a slow round trip while typing loses no character and does not move the caret |
| WM3 | Input from viewers: events where the document listens, declarative `:preventDefault`/`:stopPropagation` honoured in the browser, keys to the viewer's focus, stale ids dropped, navigation and history from a viewer | Every UiDemo tab and the three templates driven from Chromium, DOM and state equal after each step; Counter counts once per click from either side; a link and Back from a viewer move the window |
| WM4 | Robustness and cost: back-pressure (a slow viewer gets coalesced batches or a fresh snapshot, never blocks the UI thread), reconnect, viewer limits, the encoder's cost with 1, 2 and 8 viewers | A flooding app and a stalled viewer do not move native frame times; reconnect gives an equal DOM; costs recorded in §9 |
| WM5 | Nested documents: a shell's views mirrored as same-origin `iframe`s, each view's document carried by its own connection or a tee of its guest's stream | The sample shell (`4-apps/shell`) with two views mirrored: each frame's DOM equal to its native view; input in a viewer's frame reaches the right guest |
| WM6 | Remote use: an optional Kestrel-based package or endpoint mapping with TLS and the app's own authentication; a controller and viewer roles (read-only viewers send nothing); a policy for which side's viewport the app follows, if any | A viewer over TLS on another interface with authentication; a read-only viewer's input refused; the security checklist in §6 walked |

**Order.** WM1 first. WM2 and WM3 follow it and may run in parallel, since they touch different parts of the script. WM4 after WM3. WM5 after WM3. WM6 last, and only when remote use is wanted.

## 6. Risks and edge cases

- **Control state is the core risk.** What is not an attribute (typed value, caret, `checked` after a click, a selected option, an open `dialog`) drifts silently if one path misses it, while the DOMs still look equal. The proof therefore compares control state, not only markup.
- **Two writers in one field.** Two viewers, or a viewer and the window, typing in one input at once: the last writer wins, and the others see it. Consistent, not merged. Recorded as a limit.
- **Behaviour that differs by layout.** Code that branches on a measured size follows the native layout. A viewer at another width may see the result of the window's layout, not its own. Recorded, and normal for the goal.
- **Markup a browser treats differently.** The browser parses nothing: the applier builds nodes by API. But a browser may apply defaults the engine does not, such as form validation popups, autofill or spellcheck. Where those change control state, the applier must report the change, or turn it off on mirrored controls.
- **Large re-renders:** a list re-rendered without `@key` sends many records to each viewer. No worse than for views. Measured in WM4.
- **A viewer is an untrusted client.**
  - Every message is bounds-checked, and malformed input closes that connection only.
  - Ids not known are dropped.
  - Event types are limited to those the engine raises.
  - Rate limits per connection.
  - Nothing a viewer sends reaches code other than the app's own event handlers.
- **Security beyond loopback:**
  - Plain HTTP is never exposed.
  - Tokens are not logged at a level that ships.
  - Cross-site WebSocket hijacking is refused by `Origin`.
  - Static web assets are served read-only, under the app's base, with no path traversal.
- **Threading.** The feed and the encoder run on the UI thread between renders. Sockets run off it, and hand over through queues, as `MirrorChannel` does. A socket's failure never throws on the UI thread.

## 7. Open decisions

- The server: `HttpListener` or a small socket listener (WM1).
- One shared encoding for viewers in step, or one per viewer (WM1, by measurement).
- The startup API's shape and the environment variable's name (WM1).
- Where the feed fan-out lives: `MutationFeed` with several subscribers, or a fan-out above one subscriber (WM1).
- Whether the applier turns off browser behaviours that would change control state on their own (autofill, spellcheck, native validation), or reports them (WM2).
- Nested documents: a connection per view, or the shell forwarding each guest's stream (WM5).
- Remote: a companion package with Kestrel, a mapping for apps that host ASP.NET already, or both; the roles' and viewport policy's shape (WM6).

## 8. Test intentions

On stock .NET, native side headless, viewers in headless Chromium:

- the DOM serialized on both sides (elements, attributes, text) and control state compared after every scripted step, for the three templates and every UiDemo tab;
- round trips in both directions: native input seen by viewers, viewer input seen natively and by other viewers;
- late join, reconnect, two viewers at once, a viewer gone mid-batch;
- typing under delay: no lost characters, no caret jumps;
- stale and malformed messages dropped without effect on the app;
- the no-viewer path: UiDemo's figures and frame counts unchanged;
- measured: encode time per batch, bytes per batch, native frame times with 0, 1, 2 and 8 viewers.

## 9. Results

Each stage's result is added here when it is done.
