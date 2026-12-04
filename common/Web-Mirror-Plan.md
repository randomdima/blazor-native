# Web mirror plan: a native app's page, live in a browser too

A native app keeps running and drawing its own window through Vulkan, and at the same time serves its live page to browsers. Each browser shows the same controls in the same state, and its input acts on the one app. The goal is logical sameness, not pixels: each side lays out and draws the page its own way, at its own size. Later, served beyond localhost, it is a remote UI for one app, or for a shell and every view inside it.

It builds on [Mirror-Plan.md](Mirror-Plan.md), whose mutation feed, encoding and event path already carry a live document between two sides, and on [Hosting-Model-Plan.md](Hosting-Model-Plan.md), whose contract it keeps: the mirror is switched on in startup, and pages and components know nothing of it. Its stages are WM1–WM6.

**Status (2026-12-04): WM1–WM5 done (§9): control state crosses both ways, the app's focus and scroll calls reach every viewer, and a browser's input acts on the app where its document listens, and its links, Back and Forward navigate it; a shell's views are frames in the viewer, each its view's document over a connection of its own. A viewer's queue is bounded (one too far behind is dropped and reconnects to a fresh snapshot), a viewer reconnects after its socket drops, and viewers, their messages and their sizes are limited; its history follows the app's. After WM1, no token and any address: the mirror serves on every interface unless configured otherwise, with no authentication of its own (user, 2026-12-04). After WM5, UiDemo shows the three ways an app runs, with its mirror on by default on the loopback, and the variable wins over a startup's options (§9).** Next: WM6, when remote use is wanted.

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
- **Viewer UI state stays with the viewer:** hover, scroll, selection outside controls, and which element has focus. The viewport is the app's: a viewer lays the page out at the app's viewport in CSS px and scales it to its window (§9, viewer viewport), so `@media`, viewport units and every length the app computes from its layout are the same on both sides.
- **The app's calls go everywhere.** A focus or scroll into view the app asks for (Blazor's two focus calls) acts natively and is sent to each viewer.
- **Layout-dependent calls are answered natively:** measuring, bounding rects. Viewers are never asked, so their layouts never feed back into the app.
- **Events by meaning:**
  - A viewer sends DOM events on node ids where the document listens, with the target's control state, as `MirrorApplier` does.
  - Coordinates cross as the viewer's with the target's box there (encoding version 5), and the app maps them into its own box of the target before its listeners run, as they measure the native layout (§9, pointer mapping); nothing in the engine acts on them otherwise; the target is the id.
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
- **Off unless enabled; whoever enables it chooses its exposure** (user, 2026-12-04: "Token is not needed, and localhost only as well. If you enable it, you know how it works. Real use cases will do some login flow."):
  - It serves only when the app's startup registers it or `BLAZOR_NATIVE_WEB_MIRROR` asks for it; for an app that registers it, the variable wins (`off`, or the address and port it names; §9, "After WM5").
  - It binds every interface by default; the address and port are options, and the variable takes `address:port`.
  - It has no token and no authentication: anyone who can reach the port sees and drives the app, and its printed line says so. An app that needs authentication brings its own login flow.
  - The WebSocket checks `Origin` against the page's (`http://` and the request's `Host`), so another site open in a viewer's browser cannot drive the app.
- **Versioning.** The script and the native side ship in one package, so they agree. The encoding's version check still refuses a mismatch with a clear message in the viewer.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| WM1 | A transport and a snapshot: the server (loopback, token, `Origin` check), WebSocket framing of mirror messages, the viewer page, feed fan-out to per-viewer connections, snapshot on join, a read-only applier script (tree, attributes, text, head) | A template app native and headless with one viewer in headless Chromium: the DOMs equal after load and after native clicks; a second viewer joins late and is equal; no cost with no viewer (UiDemo's figures unchanged) |
| WM2 | Control state both ways: `value` with caret, `checked`, the chosen option, `open` on `details` and `dialog`; newer wins while a viewer types; the app's focus and scroll calls sent to viewers | `@bind` typed in a viewer reaches the app and the window; typed natively reaches the viewer; a slow round trip while typing loses no character and does not move the caret |
| WM3 | Input from viewers: events where the document listens, declarative `:preventDefault`/`:stopPropagation` honoured in the browser, keys to the viewer's focus, stale ids dropped, navigation and history from a viewer | Every UiDemo tab and the three templates driven from Chromium, DOM and state equal after each step; Counter counts once per click from either side; a link and Back from a viewer move the window |
| WM4 | Robustness and cost: back-pressure (a slow viewer gets coalesced batches or a fresh snapshot, never blocks the UI thread), reconnect, viewer limits, the encoder's cost with 1, 2 and 8 viewers | A flooding app and a stalled viewer do not move native frame times; reconnect gives an equal DOM; costs recorded in §9 |
| WM5 | Nested documents: a shell's views mirrored as same-origin `iframe`s, each view's document carried by its own connection or a tee of its guest's stream | The sample shell (`4-apps/shell`) with two views mirrored: each frame's DOM equal to its native view; input in a viewer's frame reaches the right guest |
| WM6 | Remote use: an optional Kestrel-based package or endpoint mapping with TLS; a controller and viewer roles (read-only viewers send nothing); a policy for which side's viewport the app follows, if any. Authentication is the app's own login flow, not the mirror's | A viewer over TLS on another interface; a read-only viewer's input refused; the security checklist in §6 walked |

**Order.** WM1 first. WM2 and WM3 follow it and may run in parallel, since they touch different parts of the script. WM4 after WM3. WM5 after WM3. WM6 last, and only when remote use is wanted.

## 6. Risks and edge cases

- **Control state is the core risk.** What is not an attribute (typed value, caret, `checked` after a click, a selected option, an open `dialog`) drifts silently if one path misses it, while the DOMs still look equal. The proof therefore compares control state, not only markup.
- **Two writers in one field.** Two viewers, or a viewer and the window, typing in one input at once: the last writer wins, and the others see it. Consistent, not merged. Recorded as a limit.
- **Behaviour that differs by layout.** Code that branches on a measured size, or writes styles in px from it, follows the native layout; a viewer lays the page out at the app's viewport (§9, viewer viewport), so it shows the same. What still differs is the browser's own: fonts it lacks, and its classic scrollbars inside scroll containers (Tech-Debt W66).
- **Markup a browser treats differently.** The browser parses nothing: the applier builds nodes by API. But a browser may apply defaults the engine does not, such as form validation popups, autofill or spellcheck. Where those change control state, the applier must report the change, or turn it off on mirrored controls.
- **Large re-renders:** a list re-rendered without `@key` sends many records to each viewer. No worse than for views. Measured in WM4.
- **A viewer is an untrusted client.**
  - Every message is bounds-checked, and malformed input closes that connection only.
  - Ids not known are dropped.
  - Event types are limited to those the engine raises.
  - Rate limits per connection.
  - Nothing a viewer sends reaches code other than the app's own event handlers.
- **Security:**
  - The mirror authenticates no one: whoever can reach its port sees and drives the app. Exposure is the choice of whoever enables it (§4), and the printed line says so; authentication is the app's own login flow.
  - Plain HTTP carries the page and the input in the clear; TLS is WM6's.
  - Cross-site WebSocket hijacking is refused by `Origin`.
  - Static web assets are served read-only, under the app's base, with no path traversal.
- **Threading.** The feed and the encoder run on the UI thread between renders. Sockets run off it, and hand over through queues, as `MirrorChannel` does. A socket's failure never throws on the UI thread.

## 7. Open decisions

- ~~The server: `HttpListener` or a small socket listener (WM1).~~ Decided at WM1 (§9): a small socket listener.
- ~~One shared encoding for viewers in step, or one per viewer (WM1, by measurement).~~ Decided at WM1 (§9): one shared encoding.
- ~~The startup API's shape and the environment variable's name (WM1).~~ Decided at WM1 (§9): `builder.Services.AddWebMirror()`, and `BLAZOR_NATIVE_WEB_MIRROR`.
- ~~Where the feed fan-out lives: `MutationFeed` with several subscribers, or a fan-out above one subscriber (WM1).~~ Decided at WM1 (§9): above it, `MirrorFanOut` in the mirror slice.
- ~~Whether the applier turns off browser behaviours that would change control state on their own (autofill, spellcheck, native validation), or reports them (WM2).~~ Decided at WM2 (§9): reported. What changes a control's state fires `input` or `change`, which carry it to the app; a `details`' or `dialog`'s own toggle crosses as its state. Turning them off would take attributes the app did not write (`autocomplete`, `spellcheck`, `novalidate`), so the DOMs would differ, and browsers may ignore `autocomplete="off"`. Prevented instead: what would change state with no event the app sees (a form's `reset`) or show what the window lacks (validation's bubbles, by `invalid`).
- ~~A slow viewer: coalesced batches, or dropped and sent a fresh snapshot (WM4).~~ Decided at WM4 (§9): dropped, and its script reconnects to a fresh snapshot. Batches concatenated per viewer would still grow under a flood (each frame's records are new bytes, not a newer value of the same), so coalescing alone bounds nothing, and merging records is the feed's work twice.
- ~~The viewer's history beside the app's: one entry per URL, or the app's own (WM4, from WM3's leftovers).~~ Decided at WM4 (§9): the app's history index crosses with its URL (encoding version 4's `History` record), and the viewer replaces, steps or pushes as the app did.
- ~~Nested documents: a connection per view, or the shell forwarding each guest's stream (WM5).~~ Decided at WM5 (§9): a connection per view, over the host's nested document. Each frame of a viewer's page opens its own WebSocket naming its path, and the host serves it from a fan-out of its own over the view's nested document, as the window's document has one. A tee of the guest's stream would cost less per batch (no second take and encoding), but its ids, names table, sequence and acknowledgements are the guest's connection with the host, shared by every viewer and the host at once: a late frame needs a snapshot in the guest's ids, which only the guest can describe (its feed has one subscriber, and the guest may be in another load context); the newer-wins rule would see the host's events and a viewer's in one sequence; a stale id would be judged against the host's batches, not the viewer's. Over the nested document the frame's ids, names, batches, acknowledgements and stale events are its own, the guest's connection is untouched, a frame joins at any time by `Describe`, and a view closing ends its fan-out and closes its frames; one more take and encoding per view per flush, only while a frame shows it (§9, WM5 result).
- ~~Which side's viewport the app follows (WM6).~~ Decided (2026-12-04, the user, §9, viewer viewport): a viewer lays the page out at the app's viewport and scales it to its window; the app never follows a viewer's.
- Remote: a companion package with Kestrel, a mapping for apps that host ASP.NET already, or both; the roles' shape (WM6).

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

### WM1 result: a transport and a snapshot (2026-12-04)

With WM3's first part pulled forward, at the user's request for a demo: a browser's clicks, a control's input and change, and keys act on the app.

- **Turning it on (§7).** In the native startup, `builder.Services.AddWebMirror()` (`BlazorNative.WebMirror.WebMirrorServices`, options: the port, and a callback for the URL in place of printing it). For an app whose startup must stay as it is, `BLAZOR_NATIVE_WEB_MIRROR=on`, or a port (`=8123`). BlazorNative.Sdk references the package in every native build (`BlazorNativeWebMirror=false` leaves it out), and `BlazorNativeHost` loads it by name when the variable asks and no registration did. The app prints `NAME: web mirror at http://127.0.0.1:PORT/?bn-token=…`. Pages, components and services are untouched; the template proof adds nothing to the apps' startup, and the tree check's rule on 4-apps components holds. How a host reaches it: `IUiPageCompanion` and `UiAppPage` in `BlazorNative.App`, a service `BlazorNativeHost.Start` attaches to its page (the page, its static web assets, the app's address, the host page's markup). Views (`RunAsView`) are not mirrored.
- **Where it lives.** Layer 1, beside the mirror: `MutationFeed.Describe` (the records that build the document as it stands, with the feed's ids, right after a take) and `MirrorFanOut` (`1-engine/mirror`). The record encoding moved out of `MirrorGuest` into `MirrorRecords` and `MirrorNameTable`, an event's decoding and control state into `MirrorEvent`; both are shared. Layer 3, a slice of its own: `3-framework/webmirror/BlazorNative.WebMirror` (package `BlazorNative.WebMirror`, in Pack), with the server, the viewer page, the wiring (`WebMirrorService`) and the applier `wwwroot/mirror.js`: a static web asset at `_content/BlazorNative.WebMirror/mirror.js`, also embedded for an app whose build has no static web assets.
- **Fan-out above the feed (§7).** The feed keeps one subscriber. `MirrorFanOut` subscribes when the first viewer joins and disposes the feed when the last leaves. With no viewer, the mutation points cost what they cost without a mirror, and its flush returns at once, allocating nothing (`MirrorFanOutTests`, `WebMirrorTests`: 1,000 flushes, 0 B). At each flush it takes the feed once. A viewer that joined since gets the document: the subscription's first take when the feed is new, else `Describe`. Each viewer is a connection of the encoding's own: batches from 1, every name defined in its own stream before use, its own acknowledgements. Several subscribers in the feed would each have needed their own pending records and releases held until all had read them; above it, one take serves all.
- **One encoding for all (§7, measured below).** The names table is shared, so a batch's records are the same bytes for every viewer in step. A viewer's message is its own header (sequence, the names it has not been sent yet, an `Acknowledge`) and those records, copied into one array per viewer, as the threads it crosses to need anyway. Encoding per viewer is kept as an internal switch (`EncodesPerViewer`), for the measurement only.
- **The server (§7): a small socket listener, not `HttpListener`.** It binds a free loopback port with no race (`HttpListener` takes prefixes, so a free port must be guessed first), needs no URL reservation on Windows, runs under NativeAOT, and its refusals are all in one file to read and test. HTTP/1.1, GET and HEAD, one request a connection; after the upgrade `WebSocket.CreateFromStream`, each mirror message one binary WebSocket message. Refused: a request without the run's token, or with a `Host` other than the loopback at its port (403, against DNS rebinding). The token is 32 random bytes in the URL's query, then a cookie `bn-mirror-PORT` (`HttpOnly`, `SameSite=Strict`), compared in fixed time. Also refused: a WebSocket whose `Origin` is not `http://` and the `Host` (403); a path with a `.` or `..` segment, a backslash or NUL once decoded (400); anything but GET and HEAD (405). Assets are read only through `StaticWebAssets`, which keeps every file under its roots. The viewer page carries `Content-Security-Policy: script-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'`. Only the applier runs (no inline script or handler attribute), and nothing frames the page.
- **The viewer page.** For an app with a host page, the host page with every script left out (natively none runs) and the applier added before `</head>`; for an app that renders the whole document, a page with only its `<base href>` and the applier. Served for the base, the host page's URL and any route of the app (a path without an extension). The first batch replaces the page's tree with the app's, head and body, and keeps the doctype.
- **The applier** (`mirror.js`, about 400 lines, no build step). It decodes `MirrorEncoding` (versions 1 to 3; a version outside them replaces the page with a message naming it). It applies the tree, attributes, text, comments, a control's value, checkedness and chosen option, and `Location` by `history.replaceState`: the app's URL under the app's base becomes the same path under the viewer's, and the token leaves the address bar. Its `script` elements are made by parsing, so they never run; an element under `svg` is made again in SVG's namespace. Back to the app, as the encoding's events: a click on any element (a link's own following and a form's submission prevented: the app navigates); `input` and `change` with the control's value and selection, checkedness or chosen option; `keydown` and `keyup` on the focused element. Newer wins, as N5's applier does: the app's value for a control is dropped while the app has not acknowledged the event that carried this viewer's change to it.
- **Events in the app.** `WebMirrorService` queues a viewer's messages (64 KB at most) and hands them to the UI thread, which dispatches them before the page's update (`UiPage.BeforeUpdate`) through `MirrorFanOut.Receive`:
  1. what came before each event is flushed to every viewer;
  2. an event whose target was released after the last batch that viewer had applied is dropped (each viewer's batches are mapped to the fan-out's flushes);
  3. the control takes the event's state;
  4. the event runs the listeners (`EventDispatcher`).

  The viewer's next batch starts with its acknowledgement. A malformed message closes that viewer's connection only. After the update (`UiPage.AfterUpdate`), joins and leaves are taken in and the fan-out flushes.
- **Threading.** The fan-out and the document are the UI thread's. Viewers join, leave and send on the server's threads, through queues that wake the page (`UiPage.Wake`). Each viewer's messages go to its own queue and sending task, so the UI thread never waits on a socket. A socket's failure ends that viewer.
- **Found** (Engineering-Notes, "Viewers in a browser"):
  - a browser's `value` on a checkbox or radio writes the attribute, so the applier sets it only on controls in the value mode;
  - a script made by `innerHTML` stays inert when moved into the document;
  - cookies are shared across a host's ports.
- **Measurements** (`WebMirrorCostTests`, Release, this machine, two runs; UiDemo's dashboard in a window's document, 681 atoms; N5's batch of 56 edits: 4 meter texts and titles, 48 bars' inline heights; medians of 60):

  | Viewers | One encoding | One per viewer | Bytes a viewer a batch |
  |---|---|---|---|
  | 1 | 4.7–5.3 µs | 4.5–5.1 µs | 804 |
  | 2 | 4.9–5.5 µs | 8.8–9.9 µs | 804 |

  A flush is the take, the encoding and a message per viewer. With one encoding a second viewer costs 0.2 µs, its header and copy; encoding per viewer doubles the time. The bytes are the same either way, and N5's guest encodes the same batch in about the same time (ER34: 4.7–5.2 µs). A viewer's first batch, the dashboard whole, is 45,109 B, made in 0.09–0.11 ms. All far within N5's 1 ms.
- **Proof.**
  - `MirrorFanOutTests` (5):
    - `Describe` after random edits rebuilds an equal document with the feed's ids, and throws with records pending.
    - 40 seeds of 300 random edits, with up to three viewers joining and leaving at random flushes, with one encoding and one per viewer: each viewer's document (the engine's applier over the bytes) equals the original after every flush, and so does its URL.
    - Each viewer has its own sequence and names, and viewers in step get the same record bytes.
    - The feed is off with no viewer, and on again from nothing.
  - `WebMirrorTests` (12, real WebSockets on the loopback):
    - an app registered by `AddWebMirror` gives a viewer the document, then each change, one mirror message per WebSocket message;
    - a late viewer joins equal, and both follow;
    - a viewer's click runs Counter's handler, every viewer sees the count, the clicker's batch acknowledges its event, and a click on a released id is dropped;
    - the app closing sends a close message, then the WebSocket's close; the last viewer leaving turns the feed off;
    - no allocation per frame with no viewer;
    - the refusals above, each by a raw request; the viewer page; the document's text against `JSON.stringify`.
  - The templates proof (`hosting-templates.cs`, `Templates -p:TemplatesRun=true`, `MirrorProof`): each of Blazor's three templates, published natively and changed only in its startup as HM9 changes it, runs headless at Counter with `BLAZOR_NATIVE_WEB_MIRROR=on`. Its input script clicks the button twice, 9 s after the first frame and 5 s later, where Chromium measured it. A viewer opens the printed URL in headless Chromium before the first click, a second between the clicks. The app writes its document as text after each batch (`BLAZOR_NATIVE_WEB_MIRROR_DOM`, `DomText`), and each viewer's DOM is serialized the same way by a script (elements, attributes in order, text, comments). After load, after the first click, when the second viewer joins and after the second click, the texts were equal for all three templates, with Counter's count at 0, 1, 1 and 2, and Blazor's script ran in no viewer: 12 of 12 steps. The pages' pixel comparisons still all match.
  - UiDemo headless with the mirror on (`BLAZOR_NATIVE_WEB_MIRROR=on`), a viewer in headless Chromium driven over DevTools: the DOMs were equal after load, after a native click on the Form tab, after the viewer's own click on it, after "Jane Doe" typed key by key into the name field (the native preview showed it; the browser's field kept every character), after the terms checkbox and after the Dashboard tab.
  - With no viewer, UiDemo's figures are unchanged: `UiDemoFiguresTests` alone on master and on this branch writes the same 48 lines but for Razor's bytes in two of them (84 KB against 82, 38 against 42), which vary between runs of one build (Engineering-Notes, Measuring); every count (renders, DOM edits, elements restyled, boxes, commands) is equal.
- **Gates:**
  - `Test`: the tree checks clean, 2,383 passed.
  - `Templates -p:TemplatesRun=true`, after `Pack` (which now makes `BlazorNative.WebMirror`): 3 passed, every page within the budgets, the mirror's 12 steps equal.
  - UiDemo headless for 5 s with the mirror off: 8 frames, nothing about the mirror. With it on: the same, and the URL printed.

### After WM1: no token, any address (user, 2026-12-04)

- **The token is gone**, with its query parameter, cookie and 403, and so is the check that `Host` names the loopback. The `Origin` check on the WebSocket stays, with the path refusals, GET and HEAD only, the request size limit and the content security policy (§4, §6).
- **The address is an option** (`WebMirrorOptions.Address`, beside `Port`). Null, the default, listens on every interface: dual-mode IPv6 any, or IPv4 any where IPv6 is unavailable. `BLAZOR_NATIVE_WEB_MIRROR` takes `on`, a port, or `address:port` (`[address]:port` for IPv6); anything else prints a note and serves with the defaults.
- **The printed line** gives the URLs a person can open: the loopback's, and when bound to every interface the machine's other IPv4 addresses; it ends "no authentication: anyone who can reach port PORT can see and drive the app". The `Started` callback gets the first.
- **Tests bind the loopback:** `WebMirrorTests` sets `Address`, and the templates proof runs with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`. The token's and `Host`'s refusals were replaced by an `Origin` test (another site, another scheme, `localhost` for `127.0.0.1`, none, an empty host; a page's own `Origin` accepted under any `Host`) and the variable's parsing.
- **Gates:** `Test` only; the templates proof was not run (Tech-Debt S120).
  - UiDemo's web build: published, with no trace of the mirror.
- **Left:**
  - For WM2: control state both ways beyond the event's (the caret and selection when the app sets a value; focus; `open`); the app's focus and scroll calls sent to viewers; browser behaviours that change control state.
  - For WM3: events only where the document listens (a window's document carries no listener marks today); declared `:preventDefault` and `:stopPropagation` in the browser; the engine's default actions for a viewer's events (focus, checking by a click alone); wheel and pointer moves; Back and Forward from a viewer's history.
  - For WM4: back-pressure, reconnect, limits.
  - Tech-Debt W42–W44.
- **For a consumer:** a new package, `BlazorNative.WebMirror`; changes in `BlazorNative`, `BlazorNative.Mirror`, `BlazorNative.App`, `BlazorNative.Components` and `BlazorNative.Sdk`, which now references `BlazorNative.WebMirror`. The encoding stays version 3.

### WM2 result: control state both ways, and the app's calls (2026-12-04)

- **Control state from the app to viewers.** A viewer applies a control's value, its selection (`Select` records, ignored at WM1), checkedness, chosen option, and the `open` of a `details` or `dialog` (an attribute, the engine's only state for them, Tech-Debt W45). The app's value for the field a viewer is at keeps that viewer's caret and selection in the text around the change, by `MirrorApplier.SetKeepingCaret`'s rule; a field elsewhere takes the value and the selection as the app has them, so a person typing in the window is seen with their caret. A selection crosses as the engine's anchor and focus, a backward one as the DOM's direction.
- **Newer wins, in the viewer (N5's rule, kept from WM1).** Each event a viewer sends carries its target's state and marks the control with the event's sequence; the app's state for that control is dropped while the app has not acknowledged that event, and the batch that answers it brings the app's value. With a Blazor `@bind` the answer is the value the viewer has, so nothing moves. The same holds for `open`.
- **Control state from a viewer to the app.** As at WM1, `input`, `change`, clicks and keys carry the target's state: a text control's value with its anchor and focus (since WM2 the direction kept), checkedness, the chosen option. A `details`' or `dialog`'s own toggle in a viewer's browser (a summary clicked) crosses as a `toggle` event whose state 2 is its `open`: the encoding's checkable state on those two elements, so no reader of version 3 reads other bytes and the version stays 3. The fan-out sets or removes the attribute; an event of a type the engine does not raise brings its state alone (`MirrorFanOut.Receive`), so `@ontoggle` does not run (W45). A toggle that the app's own `open` sets off in the viewer is told apart by what the app last said.
- **The app's calls go to every viewer (§4).** `Interaction` raises `Called` for code's `RequestFocus`, `Blur` and `ScrollIntoView` on an element in the document, whatever they moved; the engine's own focusing and scrolling (input, Tab, a fragment link, the scroll that comes with a focus) go through a private `Reveal` and raise nothing. `WebMirrorService` hands them to `MirrorFanOut.Focus`, `Blur` and `ScrollIntoView`, which write the encoding's `Focus`, `Blur` and `ScrollIntoView` records after the next batch's records, to every viewer, joiners included; none is kept with no viewer, and one on an element out of the document by then is left out. So Blazor's `FocusAsync`, `FocusOnNavigate` (its `focusBySelector`), the engine's `ElementReference.Focus`, `Blur` and `ScrollIntoView`, and a fragment's scroll on navigation reach the viewers; focus otherwise stays each viewer's own. The engine's `ScrollIntoView(start: false)` is the least scroll, so the applier asks for `block: "nearest"`, and `"start"` for true. A navigation's reset to the top and Back's restored position do not cross (W46).
- **Browser behaviours (§7): reported, not turned off.** Autofill, a spelling correction, a picker or a password manager change a control and fire `input` or `change`, which carry its state to the app. Turning them off would take attributes the app did not write, and the DOMs would differ. Prevented in the viewer: a form's `reset` (natively there is none; the click crosses) and validation's bubbles (`invalid`), as the window shows neither. Autofill and spelling were not exercised: headless Chromium offers neither.
- **Found** (Engineering-Notes, "Viewers in a browser"): a `details`' `toggle` is a task that a script's change of `open` sets off too; a text field's caret goes to the end when its value is set to another, focused or not; the engine's anchor and focus against the DOM's start, end and direction; `scrollIntoView(false)` against the engine's least scroll; `Page.addScriptToEvaluateOnNewDocument` does nothing without `Page.enable`, and with it runs under the viewer's CSP.
- **Proof.**
  - `FocusTests.CodesFocusBlurAndScrollCallsAreReportedAndInputIsNot`: Tab, a keyboard focus and a fragment link raise nothing; `RequestFocus` (focusable or not), `Blur` and `ScrollIntoView` raise their call; a blur of a removed element does not.
  - `MirrorFanOutTests.TheAppsCallsFollowTheRecordsToEveryViewer`: a call with no viewer is not kept; focus, scroll and blur follow the records for a viewer in step and a joiner alike, an element removed by then left out, and each is sent once.
  - `WebMirrorTests` (2 more, real WebSockets): the app's `FocusAsync` and `ScrollIntoView` reach two viewers as calls, and a viewer's click on a link makes `FocusOnNavigate` focus the new page's heading in the viewer without scrolling; a viewer's input with a backward selection sets the native field's value and selection and reaches the other viewer with both, its toggle opens a `details` natively and for the other, and the app's own closing reaches it.
  - The templates proof's control state steps (`MirrorStateProof`): a page the proof adds beside each template's Counter (`MirrorState.razor`, its controls at fixed points) runs natively with the mirror on, with two viewers in headless Chromium, one of them slow, its WebSocket messages each held 300 ms both ways by a script DevTools adds (the proof checks it took: in the first runs it had not, Engineering-Notes). The DOMs are compared as text with each control's state on its line (`DomText`: value and selection, checkedness, the chosen option; the viewer's twin the same). Steps: after load; "Jane Doe" typed into a `@bind` field in a viewer reaches the window; the slow viewer types "Jo Smith", moves its caret back six and types "hn", its field checked after every key (every character there, the caret where its keys left it) and "John Smith" with the caret at 4 everywhere after; a `details` opened in a viewer is open natively; "John Doe" typed natively by the input script (its new `type TEXT` step) reaches both viewers with its caret; a `details` the app opens on a native click is open in both; the viewer follows the Counter link and `FocusOnNavigate`'s heading is focused in both. 7 steps for each of the three templates, 21 of 21 equal; the pages' pixel comparisons still match.
  - UiDemo headless for 5 s with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`: 8 frames, the URL printed, exit 0.
- **Merged with WM3**, which landed first: the toggle crosses whether or not the document listens (state, as `input` and `change` do), and the focus events the app's focus and blur calls raise in a viewer are not sent back, as their handlers ran natively already. Attribute records go through WM3's marks first, then the `open` rule.
- **Gates** (on master after WM3): `Test`: the tree checks clean, 2,404 passed. `Templates -p:TemplatesRun=true`: 3 passed, every page within the budgets, the mirror's 62 steps equal (WM1's, WM3's and these).
- **Left:** W45 (`details` natively), W46 (a navigation's scroll in viewers), and in W43 two writers in one field, now with the caret: a viewer at its caret in a field another writer types in sees its caret move to theirs. The rest of WM3.
- **For a consumer:** `Interaction.Called` and `UiCall` are new in `BlazorNative`; `Interaction.RequestFocus` and `Blur` now raise it. `MirrorFanOut` gains `Focus`, `Blur` and `ScrollIntoView`; `MirrorEvent`'s state 2 on a `details` or `dialog` is its `open`. The encoding stays version 3. The headless platform's input script takes `type TEXT`.

### WM3 result: input from viewers (2026-12-04)

- **Events only where the document listens.** The window's document now carries its elements' event attributes as a view's does: a handler's `on…`, `__internal_preventDefault_on…` and `__internal_stopPropagation_on…`, written by `DomRenderer` while `MarksEvents` is on. The web mirror turns it on when it attaches (`UiAppPage.MarkEvents`, which the host gives), after the first render, so turning it on writes the attributes of every element rendered so far; a load of the app again keeps it on. The root says it listens to clicks (the host's link following, as blazor.web.js listens on the document), not to the history's keys and buttons, which a browser takes itself. The attributes cross in the batches as any attribute; the applier keeps them as marks per element and never sets them (no inline handler under the page's CSP), and `DomText` leaves them out, so the DOMs compared stay equal. A mirrored app with no viewer writes one attribute per handler and flag as it renders, nothing per frame.
- **Blazor's delegation in the browser.** The applier listens, capturing at the document, to every event type the engine raises (wheel not passive). From the target out (the target alone for one that does not bubble; for keys, the focused element), a mark prevents the event's default in the browser or ends the walk, and the event crosses if an element on the walk listens; a control's `input` and `change` always cross, as from a view. A link's own following and a form's submission are still prevented: the app navigates.
- **Default actions, not twice.** What a browser does with a person's input it reports: typing, checking and choosing arrive as the event's control state, a label's click as its control's own click, Enter and Space on a button as its click. Hover, focus, the caret and scrolling are the viewer's own (§4). What is the app's is done natively by the listeners the event reaches, the host's link following among them; the fan-out adds no default action of its own. One gap a browser opens: it toggles a checkbox before dispatching its click and reverts it after a `preventDefault` (Engineering-Notes, "Viewers in a browser"), so a prevented click on a checkbox or radio crosses without state.
- **Wheel and pointer.** Pointer moves, presses, enters and leaves, captures and the wheel cross where listened, with the pointer's type (touch) and the wheel in the engine's notches (Chromium's 100 px or 3 lines a notch). Hover stays the viewer's: nothing crosses for it unless the page listens.
- **Navigation.** A link clicked in a viewer is a click the host follows. Each URL the app shows is an entry of the viewer page's history (`pushState`; the first, and the app's answer to Back or Forward, replace), the address bar the app's path under the viewer's base. The browser's Back and Forward (`popstate`) send that entry's URL as the encoding's Navigate message (version 3 has it; a viewer is the host side of it), which `MirrorFanOut.Receive` raises (`NavigationRequested`); the host's `NavigateFromViewer` steps the app's own history when the entry that way has that URL, else navigates there, and drops a URL outside the app's base. It runs the navigation at once, and that viewer's next batch says where the app is whether it moved or not (an owed `Location` in its header), so a refused step puts the viewer's address back. Every side follows by the batches. An event naming a node released before the viewer saw it go, a navigation's old page's included, is dropped as before.
- **Kept to their parts (WM2 runs beside):** in `mirror.js` the event sending, the marks in the attribute records, and the history; its control-state code is untouched but for a prevented checkable click's state. Engine-side: `DomRenderer.MarksEvents`, `MirrorEncoding.IsEventAttribute`, the fan-out's Navigate, the host's two callbacks in `UiAppPage`.
- **Proof.**
  - `WebMirrorTests` (4 more, real WebSockets): the window's document marks its listeners (the root its click, not its keys) and its text leaves them out; a viewer (the engine's applier) sends a click on a listening button and neither a pointer move nor a wheel there; a held link (`@onclick:preventDefault`, `HostedHeld`) runs its handler and navigates nowhere, and its held box is prevented in the viewer and unchecked on both sides; a viewer's link moves the app, its Navigate messages step the app's history back and forward (index and length checked), a stale click after the navigation and a URL outside the app change nothing, and a URL elsewhere in the app navigates there; an event of a type the engine does not raise is dropped, and a malformed message closes its viewer alone while another's click still counts.
  - `MirrorFanOutTests` (1 more): a viewer's Navigate is raised once, answered with where the app is in that viewer's next batch only, dropped before the viewer's first batch or without a URL; another kind of message is refused.
  - The templates proof (`hosting-templates.cs`): after WM1's steps, each viewer clicks Counter (3, then 4, the window and the other viewer equal), the first clicks the Home NavLink (both viewers and the window at Home, their paths `/`), then takes Back in Chromium (all at Counter, count 0, paths `/counter`). A page added to each template (`HeldPage`, `/mirror-held`) runs natively with one viewer: its held link and box clicked in the viewer count natively, the app stays on the page and the box stays unchecked in the viewer. UiDemo, built in Release, runs with one viewer: each of its tabs clicked in the viewer, then ArrowRight on the viewer's focused tab strip, the window on the same tab. 41 of 41 steps equal; the pages' pixel comparisons all still match.
- **Gates:**
  - `Test`: the tree checks clean, 2,400 passed (on master after "no token, any address").
  - `Templates -p:TemplatesRun=true`: 3 passed, every page within the budgets, the mirror's 41 steps equal.
  - UiDemo headless for 5 s with the mirror on: the URL printed, 8 frames.
- **Left:** Tech-Debt W47 (the viewer's history beside the app's, a fragment that does not scroll the viewer, pointer moves not coalesced, the attributes written with no viewer); W42–W44 as before, W43 for WM2 and WM5.
- **For a consumer:** `UiAppPage` has `MarkEvents` and `Navigate`, a host other than `BlazorNativeHost` gives them for its viewers to send only what its document listens to and to go back; `DomRenderer.MarksEvents`, `MirrorFanOut.NavigationRequested`, `MirrorEncoding.IsEventAttribute` are new. The encoding stays version 3.

### WM4 result: robustness and cost (2026-12-04)

- **Back-pressure (§7): a viewer too far behind is dropped, and reconnects to a fresh snapshot.** Each viewer's queue (`ViewerConnection`) counts the bytes queued and not yet taken by its socket. A message that would take it past `WebMirrorOptions.MaxQueuedBytes` (4 MiB by default) drops the viewer instead: its socket is aborted on the thread pool (`CancellationTokenSource.CancelAsync`), its sending task frees what was queued, and the UI thread's part stays a counter and a channel write, so it never waits. A message alone in the queue is always taken, so a snapshot larger than the limit still goes. The viewer's script sees the socket close and connects again; its first batch is the document as it stands. Coalescing was not chosen: concatenated batches still grow under a flood, since each frame's records are new bytes.
- **Reconnect.** `mirror.js` connects again after any close but its own refusal of a message it cannot read (a version outside its range): after 250 ms, doubling to 8 s, back to the start once a batch arrives. That covers an app restarted, a network blip and a viewer dropped for falling behind. A connection's first batch (sequence 1) starts the viewer again: the tree, the names, the event sequence and the controls' pending state. The cost: a reconnect rebuilds the page, so the viewer's scroll and focus go and its styles are fetched again (Tech-Debt W48).
- **The history follows the app's (§7; W47).** The encoding is now version 4: a `History` record (the app's history index) follows `Location`, written by the fan-out from `UiAppPage.HistoryIndex`. The script keeps its own entries since the connection's first `Location`, each with the app's index and URL, and follows each `Location`:
  - same index: the entry replaced (the app replaced it, or did not take this viewer's step);
  - an index and URL it holds: `history.go` there (the app's own Back or Forward, or its refusal of the viewer's step), and the `popstate` that follows is its own, not sent;
  - a higher index: a new entry;
  - else: the entry replaced.

  The first `Location` of a connection replaces the entry the page is at, so a reconnect leaves the history's length as it was. Entries from before (another connection's, the page before a reload) are never stepped to. `UiAppPage.Location` is now the address bar's URL (`UiNavigationManager.Address`), a fragment link's included, as the history's entries hold it.
- **A Back answered later (W47).** `UiNavigationManager.Navigating` counts navigations posted and not yet done (`Go`, `NavigateTo`, a followed link), their handlers perhaps awaiting a `NavigationLock`. While one is under way, the fan-out holds the answer owed to a viewer's Navigate (`MirrorFanOut.SetLocation`'s `settled`), so the viewer is not told the old URL first. Once it settles, the viewer gets where the app is, moved or not.
- **A fragment link scrolls the viewer (W47).** A same-page fragment link clicked in a viewer: the app adds an entry and targets the element, the viewer's address shows the fragment at the app's index, and the scroll the host's `RefreshScrollPositionForHash` asks of `Interaction.ScrollIntoView` reaches the viewer as WM2's call. A link `href="#end"` under `<base href="/">` resolves to the base's root, as in a browser, so from another page it navigates there.
- **Every click still crosses (W47, recorded):** the root listens for links as blazor.web.js does. Following a link in the script as a Navigate would be wrong: Navigate is a history step (a link to the previous entry's URL would go back), the host's following runs after the page's own handlers, and those can prevent it in code (an app on the C# DOM API, `UiEventArgs.PreventDefault`), which only the app can see. The error UI's dismiss is no link either. A click is a few dozen bytes at a person's pace.
- **Limits** (`WebMirrorOptions`, each closing that connection only, never the app):
  - viewers' WebSockets: `MaxViewers` (32), each frame of a viewer's page (WM5) one of its own; another is refused with 503, and its script tries again with the backoff;
  - requests served at once, viewers apart: 64 (`MirrorHttpServer.MaxRequests`); another connection is closed unanswered;
  - a viewer's messages: `MaxMessagesPerSecond` (400) and 16 times `MaxMessageBytes` a second; over either, a close message with the reason, then the close;
  - a message's size: `MaxMessageBytes` (1 MiB, from WM1's 64 KB, since a field's value crosses whole with each event on it); the receive buffer starts at 16 KB and grows to it;
  - a listened pointer move waits for the next animation frame in the script, where a later one replaces it, and any other event sends it first, so the order holds;
  - a viewer's batch epochs: at most 2 × 2,048, the oldest dropped; an event saying it had applied a batch older than that is stale (W42).
- **Measurements** (`WebMirrorCostTests`, Release, this machine, two runs; UiDemo's dashboard, N5's batch of 56 edits, medians of 60; frames after 3,000 to warm up):

  | Viewers | One encoding | One per viewer | Bytes a viewer a batch |
  |---|---|---|---|
  | 1 | 4.1–4.3 µs | 4.1 µs | 804 |
  | 2 | 4.3 µs | 8.8–9.0 µs | 804 |
  | 8 | 5.1–5.2 µs | 34.0–34.9 µs | 804 |

  - The shared encoding costs 0.1 µs a viewer more, per-viewer encoding 4.3 µs; a first batch is 45,109 B in 0.09–0.10 ms.
  - The dashboard flooding, a batch a frame (its edits, the view brought up to date, the flush), 1,200 frames each: no viewer 85–86 µs median, 89–104 µs at the 99th percentile; a viewer keeping up 90 µs, 123–162 µs; a viewer whose socket is never read (`StalledStream`) 90–94 µs, 108–143 µs. The stalled one costs the frame what one keeping up does.
  - The stalled viewer's memory over time: its queue grew 820 B a frame (1.2 MiB at 1,500 frames, 2.4 at 3,000, 3.6 at 4,500; the heap with it, about 1:1 past the flood's own), and it was dropped at 4,999 frames (83 s at 60 fps) with 4,095 KB queued. After the drop the heap was back to the flood's own.
  - Over real sockets (`WebMirrorTests`): with a 256 KB limit and 32 KB a frame, a stalled loopback viewer was dropped after 62 frames, its queue at most 231 KB; about 1.8 MB went into the kernel's socket buffers first, which the limit does not count. Slowest frame 0.2 ms.
- **Proof.**
  - `MirrorFanOutTests` (2 more): the history index crosses with each push, replace and step, a joiner's included, and the answer to a Navigate waits for the navigation to settle; a viewer's epochs stay bounded over 6,144 batches, an event on a batch long gone is stale and one on the last is dispatched.
  - `WebMirrorTests` (5 more, real WebSockets):
    - a stalled viewer under a flood: no frame waits, its queue never past the limit, then it is dropped while a reading viewer stays equal;
    - a viewer whose socket was aborted, the app changing meanwhile: connecting again it is equal, with the app's URL and index;
    - the limits: a third viewer refused (503); one sending 30 messages at once closed with "more than 20 messages a second" while the other's click counts; one sending 5,000 B closed with "a message over 4096 B";
    - a Back the page's `NavigationLock` answers later: nothing reaches the viewer while it is pending, then the old URL and index once refused, and the move once allowed;
    - a fragment link: the viewer's URL with the fragment at index 1, and its scroll call.
  - `WebMirrorCostTests` (3 more): the figures above.
  - The templates proof (`MirrorProof`): after Back, the first viewer's WebSocket is closed in Chromium (`KeptSockets`) while the second clicks Counter; the first connects again and its DOM, its path and its history's length are as they were: 3 of 3 templates.
- **Gates** (on master after WM5): `Test`: the tree checks clean, 2,420 passed. `Templates -p:TemplatesRun=true`: 3 passed, every page within the budgets, the mirror's 77 steps equal (74 before and the 3 reconnects). UiDemo headless for 5 s with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`: the URL printed, 8 frames, exit 0.
- **Merged with WM5**, which landed first: a frame's connection is a viewer connection with the same queue bound and limits, counted in `MaxViewers` (raised to 32 for it), and its script reconnects as the page's does. A view's fan-out says no history index, so a frame's entries follow by URL as before. The view's base path is taken from `Location` as the record is read, since the batch's `base` element comes after it.
- **The event attributes from the first viewer on (W47).** The mirror turns `UiAppPage.MarkEvents` on when the first viewer joins, before the fan-out's first take, not when it attaches: an app with the mirror on and no viewer ever writes none. Once written they stay (W47).
- **Left:** W47 trimmed to a Back sent by URL and the attributes staying after the last viewer; W48 (a reconnect rebuilds the page); W42 to the server's one request a connection and TLS (WM6).
- **For a consumer:** the encoding is version 4 (`History` record; readers take 1 to 4), so os.net's apps and its desktop take the same packages together. `MirrorFanOut.SetLocation` takes the history index and whether the navigation settled; `MirrorApplier.HistoryIndex`, `UiAppPage.HistoryIndex` and `Navigating`, `UiNavigationManager.Navigating` and `WebMirrorOptions`' limits are new; `UiAppPage.Location` is the address bar's URL.

### WM5 result: nested documents (2026-12-04)

- **A connection per view (§7).** The viewer page's own frames are what the app's frames show: a shell's `<iframe src="/apps/{name}/">` crosses as an element, the browser loads that path from the mirror's server, which answers with the viewer page (an app route), and the applier in it, seeing itself framed (`window.top !== window`), opens its WebSocket with `?frame=` and its path. The server reads the path (`MirrorHttpServer.FrameOf`: decoded, absolute, no dot segment), and the UI thread finds the view that holds it through the page's views (`UiAppPage.Views`, the `MirrorViews` `BlazorNativeHost` gives). A frame whose view is not open waits for it, at each flush; a viewer cannot open one.
- **The view's mirror** (`FrameMirror`, in the slice): a `MirrorFanOut` over the nested document the host's `MirrorApplier` keeps, made when a frame first asks for the view and dropped with its last frame or the view. Each flush after the page's update, after the views were told the frame, it sends what changed in the view, with the guest's address and base as its `Location`. A frame viewer's event is dispatched on the nested element (`MirrorFanOut.Receive`); the applier's capture listener at the nested root sends it on to the guest with the control state the event set, as for the host's own input, so Razor's handlers and `@bind` run in the guest. Its Navigate has the guest follow (`MirrorApplier.Follow`). The guest's focus and scroll calls, which the applier makes through the frame's interaction, reach the frames by that interaction's `Called`. The guest's connection with the host is unchanged.
- **Where a view listens.** The nested document kept a guest element's event marks as the applier's alone (N5); a frame sends only where the document listens (WM3), so `MirrorApplier.MarkEvents` writes them into the nested document as attributes, one per mark under the engine's event names (`onpointerdown` for Razor's `onmousedown`), those held so far at once and each later one as it changes. A view's mirror turns it on when its first frame joins, so a view no frame shows writes none.
- **The policy (W43).** The viewer page's `frame-ancestors` is `'self'`: only a page of the same origin frames it, the viewer page itself. A file of the app's served as HTML carries `script-src 'none'; object-src 'none'; frame-ancestors 'self'`, so a plain frame of the app's file shows that document with none of its scripts running, as natively.
- **A view's files.** A path the app's own static web assets do not hold, and with an extension, is read through the page's resource port, which serves each view's static web assets under `/apps/{name}/` (N6) and what the host serves itself (N3's theme sheet), with its media type by extension (`StaticWebAssets.ContentTypeOf`, now public). So a view's sheets, images and fonts load in its frame from under its root.
- **A view's base.** A guest's `<base href="/">` is its view's root (N6, W31), and the nested document keeps it as written; in a frame the applier writes a `base`'s `href` as the view's base path from its `Location`, so UiDemo's `uidemo.css` loads from `/apps/uidemo/` (Engineering-Notes, "Viewers in a browser"). It is the one attribute where a frame's DOM differs from its view's.
- **Live.** A view opening adds an `iframe` to the shell's document, which the viewer's browser loads; a view closing removes it, its frame's socket closes, and a view closed from its guest's side tells its frames ("the view closed") before the shell's next batch removes them. A frame's `src` changing natively has the guest follow (N6) and crosses as the attribute, which reloads the viewer's frame at the new path; a route the guest takes itself moves the frame's address by its `Location`, as the top page's does. A frame hidden by `display: none` is loaded and mirrored all the same, as its native document is kept up to date.
- **Plain frames** with a static `src` on the app's files: served as files under the policy above, at no extra cost; equal on load, each side's own after (W50); not exercised in a browser.
- **Shared code touched (WM4 runs beside):** in `mirror.js`, the framed check (where WM1 returned), the socket's query, the `base` rule and the base kept from `Location`; in `MirrorHttpServer`, the viewer page's policy, an HTML asset's, the frame's query on the upgrade, and the port as the last resort for a file; `ViewerConnection` gained `Frame` and `FanOut`; `WebMirrorService` routes each connection's messages through its own fan-out. Queueing, reconnect and limits are untouched.
- **Proof.**
  - `WebMirrorTests.AViewIsMirroredToAViewersFrameOverItsOwnConnection` (real WebSockets): a host page with `<iframe src="/apps/routes/counter">` and the tests' router app as its view, the mirror on the loopback. A frame viewer (`?frame=/apps/routes/counter`, the engine's applier) gets the view's nested document, equal, at the guest's URL; the nested counter button carries `onclick` once a frame asked (marks written for what was rendered before); the frame's click counts in the guest and comes back acknowledged; the host's `src` set to the view's root takes the guest and the frame home, and back to the counter, whose new button is marked as it arrives and counts from the frame; a frame of `/apps/elsewhere/` gets nothing; the view closed by the host sends its frame a close message. `AFramesPathIsReadFromItsSocketsQuery` (5 cases); `TheServerRefusesWhatItMust` checks the viewer page's `frame-ancestors 'self'`.
  - The templates proof's sibling run (`hosting-templates.cs`, `ShellProof`, in `Templates -p:TemplatesRun=true` after UiDemo's): the sample shell built in Release with UiDemo and Counter as views, native and headless with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`, one viewer in headless Chromium. The app writes each view's document as text beside its own (`native-dom.apps-uidemo.txt`), and the proof serializes each frame's document as the top's. Run A, the viewer's input: after load (and each view's sheet loaded in its frame from under its root); UiDemo's Form tab clicked in its frame; the shell's Counter tab; Counter's button in its frame (count 1); Counter closed by its tab's × (its frame gone from both, "+ counter" in both); opened again by "+ counter" (a new guest, count 0). Run B, the input script clicking natively at the points run A measured: UiDemo's Data tab in its frame, the Counter tab, Counter's button, its ×, "+ counter". After each step the shell's document equals the viewer's page and each open view's document its frame's: 12 of 12 steps equal.
  - The shell headless with the mirror on: see the gates.
- **Gates:**
  - `Test`: the tree checks clean, 2,410 passed.
  - `Templates -p:TemplatesRun=true`: 3 passed, every page within the budgets, the mirror's 74 steps equal (62 before, and the shell's 12).
  - The shell headless for 8 s in Release with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`: the URL printed, both views started, 12 frames, exit 0.
- **Found** (Engineering-Notes, "Viewers in a browser"): `frame-ancestors` is the framed page's header; a view's `base`; a hidden frame still loads; a frame's `pushState` joins the top page's history; the repository's apps have no apphost.
- **Left:** W50 (a frame's history steps as navigations, every key in a frame crossing, a frame no view holds, a view at the top of a tab, plain frames after load), W51 (the shell's tab icons in a viewer). W43 keeps two writers in one field.
- **For a consumer:** `UiAppPage.Views`, `MirrorApplier.MarkEvents` and `StaticWebAssets.ContentTypeOf` are new; the viewer page may be framed by its own origin. The encoding stays version 3.

### After WM5: the ways UiDemo runs (2026-12-04)

- **UiDemo mirrors by default.** Its native startup registers the mirror on 127.0.0.1 at a free port (not on Android). The user dropped the loopback rule for the mirror (§4), but a demo is run by people who did not ask for a server: an unauthenticated control surface on their network by default would reach more than they meant. Wider is one variable away (`BLAZOR_NATIVE_WEB_MIRROR=0.0.0.0:8123`).
- **The variable wins over the startup's options** (`WebMirrorService.EndpointOf`): `off`, `0`, `false` or `no` serves nothing, a port or an address replaces the one the startup set, `on` keeps them. So whoever runs an app that turns the mirror on in code can still turn it off or move it, and the test runs' `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0` holds for UiDemo too. A mirror that cannot listen (its port taken, a runtime without sockets) prints why and leaves the app running without it, where it threw out of the host's start: on by default, it must not stop an app that would run without it, os.net's samples among them.
- **A public read-only state** for an app that shows it: `Urls`, `WebAppUrl`, `Viewers`, and `Changed`, raised on the UI thread once the mirror serves and after each update in which the viewers changed. UiDemo's Modes tab and header read them through its own `IDemoHost` (`EngineServices.cs`; `BrowserServices.cs` in a browser), so its components still name nothing of Blazor Native; a viewer sees the native document's panel, so it says it is mirrored and to how many viewers.
- **A WebAssembly build beside the mirror** (`WebMirrorOptions.WebAppFolder`, at `WebAppPath`, `/web/` by default): its files read-only, kept under the folder (a full path outside it is 404, a dot segment 400 as elsewhere), a route without an extension its `index.html`, `/web` redirected to `/web/`, no content security policy of the mirror's (Blazor's runtime runs there), `.wasm` as `application/wasm`. Blazor builds a standalone app for `/`, so an HTML page served from it gets `/web/` as its `<base href="/">`; the fingerprinted names and the import map are relative to the base and needed nothing else. UiDemo's `-p:UiDemoWeb=true` publishes its own WebAssembly build into `web/` beside the native build, and `Program.cs` serves it when it is there, so `dotnet run -c Release -p:UiDemoWeb=true` shows the window, the mirror and the WebAssembly app from one address.
- **The zip SDK's project builds both ways** (`3-framework/sdk/template`): the Razor SDK and `lib/` natively as before, the Blazor WebAssembly SDK and Microsoft's packages with `-p:BlazorNative=false` (its `obj` and `bin` under `obj/web` and `bin/web`), chosen by conditional SDK imports, so the native and NativeAOT path is unchanged. The mirror's assembly is in its `lib/`; its script reaches viewers from the assembly's embedded copy (WM1's fallback), as a `lib/` reference brings no static web assets. `lib/BlazorNative.targets` leaves the assembly out with `BlazorNativeWebMirror=false`, as `BlazorNative.Sdk` does for its package, and UiDemo then compiles without the registration (`WEB_MIRROR`).
- **Proof.** `WebMirrorTests`: `TheVariableWinsOverTheStartupsOptions` (11 values), `APortTakenLeavesTheMirrorOffAndTheAppRunning`, `TheMirrorSaysWhereItServesAndWhenItsViewersChange` (the URLs; `Changed` once as a viewer joins and once as it leaves, not on frames between), `AWebAppIsServedBesideTheMirror` (the redirect, the base rewritten on the page and its routes, no policy, the wasm's type, 404 for a missing file and a path outside, 400 for a dot segment, the viewer page still at `/`). UiDemo built with `-p:UiDemoWeb=true`, headless with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:PORT`, and two headless Chromium pages: the viewer's header said "Native, headless · mirrored to 1 viewer" and its Modes tab the URL, 1 viewer and the `/web/` URL; the page at `/web/` ran the WebAssembly app, its header "WebAssembly in this browser", and the viewer's count stayed 1. The same from `-t:Sdk`'s project, built and run with `dotnet run -c Release -p:UiDemoWeb=true` outside the repository's build, the mirror's script served from the embedded copy.
- **UiDemo's figures.** The header's mode line and the Modes tab's button are page content, so `UiDemoFiguresTests` counts 4 boxes and 2 block layouts more in each of its 33 laid-out changes and 3 paint commands more in 46 of its 48 (`.tmp/uidemo-figures.txt` against master's); every count of the scenarios' own work (components rendered, DOM edits, elements restyled) is as before. With no viewer the mirror adds nothing: the tests register none, and their counts are the page's.
- **Gates:**
  - `Test`: the tree checks clean, 2,434 passed.
  - UiDemo's web build: published, with no trace of the mirror.
  - `Templates -p:TemplatesRun=true`: 3 passed, the mirror's 78 steps equal (77 before and UiDemo's Modes tab clicked in the viewer).
  - UiDemo headless for 5 s with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`: the URL printed, exit 0; with `-p:UiDemoWeb=true`, the Chromium check above.
  - `Sdk`: the project built natively, as WebAssembly and with `-p:BlazorNativeWebMirror=false`, published with `-p:UiDemoWeb=true` (`web/` beside it), and run headless with the Chromium check above.
- **Left:** Tech-Debt W52 (a mirror only the variable started is not in the app's services, so UiDemo's panel does not see it), W53 (the WebAssembly build's `dotnet run` answers 404 at its root).
- **For a consumer:** `WebMirrorService` gains `Urls`, `WebAppUrl` and `Changed`, `WebMirrorOptions` gains `WebAppFolder` and `WebAppPath`; the variable now wins over a registration's options; `UiHost.PlatformName` is public.

### After WM5: a viewer's garbage and backlog close it alone (2026-12-04)

Part of Tech-Debt W54 and W56 (os.net's Desktop-Plan DN1, DN3; Mirror-Plan §9, "garbage in is a closed view", for the readers).

- **Malformed messages are `MirrorFormatException`s,** the one exception `WebMirrorService.Receive` closes a viewer for: a Navigate of 13 bytes whose URL length was `0x80000000` threw `ArgumentOutOfRangeException` through `Receive` and ended the app; a character that is not a Unicode scalar and a navigation to a URL that is not absolute are refused too.
- **A viewer's messages waiting for the app are bounded:** the app takes them before it draws, so one that does not draw (minimised, suspended) queued them without bound. `ViewerConnection` counts the bytes it handed on and the app has not taken (`Unread`); past `WebMirrorOptions.MaxQueuedBytes` (one message alone always passes, as on the way out) it closes with the reason.
- **Found: the viewer count stayed stale** when the last viewer was dropped by `Receive` (a viewer leaving with events pending): `Flush` returned early on an empty fan-out before updating `Viewers` or raising `Changed`. It now returns early only once the count says none.
- **Proof.** `WebMirrorTests.AnUnknownEventIsDroppedAndAMalformedMessageClosesOnlyItsViewer` sends the 13-byte Navigate from a second viewer; `AViewersMessagesTheAppDoesNotTakeAreBoundedByItsLimit` posts 2 KB input events to an app that does not take them under a 16 KB limit: the connection closes with the reason, at most the limit unread, and the count drops to 0.
- **For a consumer:** `WebMirrorOptions.MaxQueuedBytes` bounds both ways now.

### After WM5: a server that keeps serving (2026-12-04)

Tech-Debt W57 and W59 (os.net's Desktop-Plan DN4, DN7), each read in the code and shown by a test that failed before the fix.

- **A failed accept is retried** (W57). The accept loop returned for good on any `SocketException`, so one connection reset before it was taken, or a passing lack of descriptors, ended the server while the app ran on. `MirrorHttpServer.AcceptLoop` now reports it (once in a run of failures, on the console) and tries again after a pause growing from 10 ms to a second while they last; only the server's stop ends it.
- **A response is written within the request's timeout** (W57). Responses, the WebSocket's 101 among them, were written with no timeout, so clients that sent a request and never read held all `MaxRequests` slots. `MirrorHttpServer.Write` bounds each response to the 10 s a request is read within.
- **A runtime's networking does not stop the start** (W59). `AddressesToOpen` caught only `NetworkInformationException` and `PlatformNotSupportedException` from listing the interfaces, so any other exception failed `WebMirrorService.Attach` and the app's start; a listing that fails however it fails now leaves the loopback's URL alone. A dual-mode socket that cannot be made (`PlatformNotSupportedException`, `NotSupportedException`) falls back to IPv4's any address, where it turned the mirror off.
- **Proof.** `WebMirrorTests`: `AListingOrDualModeThatFailsStillServes` (listings throwing `InvalidOperationException` and `NullReferenceException`; a dual mode throwing `PlatformNotSupportedException`: a listener on `0.0.0.0`), `AFailedAcceptLeavesTheServerAccepting` (a reset and a lack of sockets, then a connection served, the loop still running until stopped), `AResponseNobodyReadsTimesOut` (a stream that never takes a write: the write cancelled at 200 ms).
- **Gates:** `Test`, the tree checks clean, 2,444 passed; UiDemo headless for 3 s with `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:0`: the URL printed, 8 frames, exit 0.
- **For a consumer:** nothing to follow; os.net's listing, unverified on its runtime, no longer matters to the start.

### After WM5: a view's icon in a viewer (2026-12-04)

Tech-Debt W51, raised again by os.net's Desktop-Plan (DN6): a view's icon was an absolute URL on the views' internal origin (`https://blazor-native.invalid/apps/counter/icon.svg`), which the shell writes into its tab's `img`, so in a viewer of the shell the tabs' icons were broken images though the DOMs were equal. `UiView.Icon` now gives a path on that origin (`/apps/counter/icon.svg`), which the host's page resolves natively against its own location and a viewer against the mirror's, whose server reads `/apps/{name}/` through the views' resources as it does a view's sheets; an icon elsewhere (a `data:` URL) is given as the guest's head resolves it. `MirrorApplier.Icon` stays absolute, as the engine resolves it.

- **Proof.** `ViewSeamTests`: the template's and the assets app's icons are `/apps/counter/icon.svg` and `/apps/assets/mark.svg` (both failed before), and the shell's tab still shows Counter's icon natively. The templates proof's shell run (`hosting-templates.cs`) now waits for Counter's tab icon to load in the viewer's Chromium (`naturalWidth` above 0).
- **Gates:** `Test`, 2,445 passed; `Templates -p:TemplatesRun=true`, 3 passed and the mirror's 78 steps equal, the new icon check among them, on a tree that also held the next commit's focus fix (two earlier runs failed in Chromium's loading under the machine's load from os.net's QEMU tiers and another worktree's run, at steps this change does not touch).
- **For a consumer:** `UiView.Icon` is a root-relative path where it used to be an absolute URL on `BlazorNativeHost.Origin`; a host page that writes it into an `img` needs no change, one that compared or parsed it as absolute does.

### After WM5: the URLs follow the machine's addresses (2026-12-04)

Tech-Debt W64, found by os.net's desktop: the mirror listed the machine's addresses once, at its start, so a mirror on every interface started before the network had an address (os.net's device starts its desktop before DHCP answers) printed and kept the loopback's URL alone.

- **The fix.** Bound to every interface, the server follows the addresses: `NetworkChange.NetworkAddressChanged` where the runtime raises it, else, when subscribing fails however it fails (a runtime without the listener), a listing every 3 s (`MirrorHttpServer.FollowAddresses`). A listing that differs replaces `Urls`; the service takes it after the page's next update, which it wakes, prints its startup line again (where the start printed it, so not with `Started` set) and raises `Changed` on the UI thread. Bound to one address, nothing is followed.
- **Proof.** `WebMirrorTests.TheUrlsFollowAnAddressThatComesAfterTheStart`: a mirror on every interface over a stand-in network with no address lists the loopback alone; an address arriving is listed after the next update with `Changed` raised once, a listing that did not change raises nothing, and the address going takes it out. `AddressesArePolledWhereNoChangeEventIsRaised`: a subscription that throws `EntryPointNotFoundException` leaves the listing polled; one that succeeds is not polled, its event reaches the mirror, and it is unsubscribed on dispose.
- **For a consumer:** `WebMirrorService.Urls` can change after the start, with `Changed` raised; `MirrorHttpServer.UrlsChanged` is internal. os.net's desktop can drop the URL it builds from its network widget (`NativeDesktopRemote.ViewerUrl`'s fallback to the network's address and the widgets' tick in `OnTick`) and show the mirror's first non-loopback URL, following `Changed`. Its runtime has no `SystemNative_CreateNetworkChangeListenerSocket`, so the subscription must fail with a managed exception (an `EntryPointNotFoundException`, as an unresolved export gives) for the poll to take over; a runtime that accepted the subscription but never raised the event would leave the list as it was at the start.

### Pointer mapping (2026-12-04)

The user found UiDemo's pointer scenario (Tests tab, inline styles) pointing its arrows away from the cursor in a browser whose window was another size than the app's. A viewer's `clientX` and `clientY` crossed as its own, while the scenario subtracts the area's native `GetBoundingClientRect`: two layouts at two sizes.

- **Encoding version 5.** An `Event` record carries, after x and y, the target's border box in the sender's layout (x, y, width, height; all 0 for none). `mirror.js` writes it for every event with a point; `MirrorApplier` writes zeros, as a guest's layout is the host's nested document.
- **The mapping.** `MirrorFanOut.View`, the view laying the document out (the window's page; a frame's nested view), set by `WebMirrorService` and `FrameMirror`. Before dispatch the point is moved to the same place within the target's native box, scaled with it (`MirrorEvent.MapInto`).
- **What it does not fix.** Styles the app computes in px from its own layout (the scenario's dot from the area's centre, its grid from the corner, fitted to the native size) land elsewhere in a viewer laid out at another size: the dot and the arrows' meeting point part by half the difference. The user chose that a viewer lays the page out at the app's viewport and scales it to its window (the next stage, closing §7's viewport policy).
- **Proof.** `MirrorFanOutTests.AViewersPointIsMappedIntoTheAppsLayoutOfItsTarget`: a point a quarter across and half down a 40 × 20 box in the viewer lands at the same place in the app's 200 × 100 box; without a box, or without a view, it stays as sent. The templates' proof in Chromium (the viewers' clicks among its steps) unchanged.

### Viewer viewport (2026-12-04)

After the pointer mapping, UiDemo's pointer scenario still showed its dot and the arrows' meeting point apart in a browser of another size: the app writes px it computed from its layout into styles (the dot from the area's centre, the grid from its corner, fitted to the native size), which mean what they should only in a layout of the app's size. The user chose that a viewer follows the app's viewport, scaled (§7).

- **The record.** `Viewport` width height (CSS px, floats), encoding version 5, written by `MirrorFanOut` from its `View` (the layout's viewport over the device ratio, rounded) with a viewer's first batch and whenever it changes. `MirrorApplier` reads and ignores it: a view's viewport is its frame's.
- **The viewer.** At the top, `mirror.js` keeps a shell: its document holds one frame, `#bn-page`, `srcdoc="<!DOCTYPE html>"` (standards mode; its base URL is the page's), as large as the app's viewport and scaled to fit the window, centred; until the first record, the window's size. The page is mirrored into the frame's document, whose listeners are the applier's; the top document keeps the address bar, the history and the title (the page's, copied after each batch). A frame of a view mirrors into its own document, laid out by its frame element, as before. The root's scrollbar is hidden in the frame (an adopted sheet, `scrollbar-width: none`), as the engine's overlay takes no width.
- **Points.** An event's point inside the frame is in the app's layout already; the pointer mapping still applies and absorbs what differs (fonts).
- **Proof.** `MirrorFanOutTests.TheAppsViewportGoesWithTheFirstBatchAndEachChange` (400 × 300, then 500 × 250 at a ratio of 2 from 1000 × 500 device px; an applier ignores it). The templates' proof drives its viewers inside `#bn-page` (`InPage`; clicks through the frame's scale, `TopPoint`), its 78 steps equal. By hand, UiDemo headless at 1280 × 800 with viewers of 900 × 560 and 1600 × 1000 (scaled 0.7 and 1.25): the pointer moved a quarter across and a third down the pointer area, inline styles; the dot's centre at the pointer to 0.1 px in both, the arrows meeting there.
- **Left** (Tech-Debt W66): the browser's classic scrollbars inside scroll containers take width the engine's overlay does not; the page's favicon is not followed; a page smaller than its window is scaled up, its text blurred by the scale.
