# Web pages plan: the engine's side of real web pages

How the engine meets [Browser-Requirements.md](Browser-Requirements.md), the list of what a web browser built on it (`blazor-native-browser`, beside this project) needs to show real pages. That file says what is needed and why; this plan stages the work, a row or a group of rows at a time, as the browser's stages need them. Rows not yet staged here stay in the requirements list until a stage takes them.

**Status (2026-12-12): WE1 done** (§6): the asynchronous resource port (WR11) and progressive documents (WR12), for the browser's network layer (its Browser-Plan NET1).

## 1. Problem

The engine's resource port (`IResourcePort`, `1-engine/common/BlazorNative/paint/ImageStore.cs`) was synchronous: `Load(url, documentLocation)` returned a whole `byte[]`. `DocumentLoader.Load` waited for every image and every `@font-face` face before it returned, a background image was loaded on the painting thread the first time paint met it, and a sheet a later change linked was loaded on the UI thread at the next update. Over files and an app's assets that costs nothing; over a network each is a round trip on the thread that asked, the UI thread at worst. The browser worked around it by fetching a page's sheets and images before showing it, and blocking where it had not (its Tech-Debt B1).

## 2. Goal

- A port can say it loads over time and be asked asynchronously, the response's metadata with the bytes (WR11).
- A document over such a port shows once what blocks rendering in a browser has arrived (the head's sheets, their imports, their fonts), and its images, backgrounds and later sheets arrive without blocking the document's thread, each laid out or repainted at the next update, the host woken (WR12).
- Apps pay nothing: a port that does not say so loads as before, whole and synchronously (Browser-Requirements §3, "Apps pay nothing for the web").

## 3. Options considered

| Option | Verdict |
|---|---|
| A second interface for asynchronous ports beside `IResourcePort` | Rejected: every reader (sheets, fonts, images, the mirror's ports) would take two kinds of port |
| **`IResourcePort` grows a flag and an asynchronous fetch, both with defaults; one class adapts the engine's synchronous readers** | **Chosen.** Existing ports are untouched. The synchronous readers (`DocumentSheets`, `FontScope`, `DocumentLoader`'s sheets) read through an adapter that keeps what arrived and never waits; images and backgrounds use the asynchronous fetch directly |
| Making every reader asynchronous (sheets, fonts, frames awaited inside style and layout) | Rejected for now: style and layout run synchronously on the UI thread by design; what is not there yet is left out and read again when it arrives, as a browser restyles when a late sheet comes |

## 4. Key design decisions

- **Asynchronous by the port's say-so.** `IResourcePort.Asynchronous` (false by default) and `FetchAsync(url, documentLocation, destination, cancellation)`, which by default runs `Load` on the pool; the response carries the location after redirects, the status, the media type and the charset. The destination (document, style, font, image, frame) lets a port order its requests (WR14).
- **One document's fetches in one place** (`FetchedResources`): each location fetched once and kept; a synchronous `Load` of what has not arrived begins its fetch and throws `ResourcePendingException` (an `IOException`, so readers that tolerate a failed load tolerate it), and its arrival bumps the port's `Version`, which the document's sheets already follow (Mirror-Plan N3). A sheet records the locations it found pending and reads them again once they ended. `Cancel` ends what is still on its way when the document goes.
- **What blocks rendering is awaited, nothing else** (`DocumentLoader.LoadAsync`): the head's sheets and their imports, then their TrueType and OpenType `@font-face` sources, then the view is made, its images begun at once and placed as they arrive (`ImageStore.Follow`). Fonts of a sheet linked later are still not loaded (as before, DocumentSheets' remarks).
- **Arrivals are taken on the document's thread** at its next update (`DocumentView.Update` takes the store's arrived images; a background's arrival repaints the document, as a background sizes nothing), and **the host is woken** (`ImageStore.Arrived`, `FetchedResources.Arrived`; a page's store wakes its host, and a frame's document inherits its host's).

## 5. Risks

- **A frame inside a page** resolved through the asynchronous port finds its document not yet there and shows nothing; frames are resolved synchronously (WR36, WR39 are later stages).
- **The mirror's guest side reads synchronously** (`MirrorPushedResources`, Mirror-Plan N10): a guest that serves its frame documents from a network port blocks its thread for each resource the host asks for, unless it fetched them before.
- **Late sheets restyle the whole document** when they arrive, as any sheet change does (`DocumentSheets`).

## 6. Stages and results

| Stage | What | Gate |
|---|---|---|
| WE1 | The asynchronous resource port (WR11) and progressive documents (WR12) | A document over an asynchronous port waits for its sheets and their imports, not its images; an image, a background and a sheet linked later arrive without blocking and show at the next update; a failed image is broken and reported; a synchronous port loads as before. **Done 2026-12-12** |

**WE1 (2026-12-12).** Asked for by the browser's NET1 (its network layer over `HttpClient`), to close its Tech-Debt B1.

- **API** (new, nothing removed): `IResourcePort.Asynchronous` and `IResourcePort.FetchAsync`, `ResourceResponse`, `ResourceDestination`, `ResourcePendingException` (`BlazorNative.Images`); `FetchedResources`, `DocumentLoader.LoadAsync`, `DocumentView.Loading`, `DocumentFrames.Loading` (`BlazorNative`); `ImageStore.Follow`, `ImageStore.Arrived`, `ImageStore.Following`. `UiPage` sets its store's `Arrived` to its `Wake`, and its `Loading` counts its frames' documents.
- **Found:** a fetch's end must be counted after its task completed, not in the fetching method's `finally`: a reader woken by the count (`WhenSettled`) found the task still running, took the resource for pending once more, and the loop waiting for the head's sheets ended before the import it had just found was asked for (one run in about twenty).
- **Proof:** `AsyncResourceTests` (6): over a port that answers when the test says, a document's load waits for its head sheet and that sheet's import but not its image, which was asked for at once and lays out at 40 × 20 at the update after it arrived; a background asked for by paint and drawn after it arrived; a sheet a later change links asked for without waiting and applied once it arrived; a failed image broken with a warning naming its 404; a synchronous port's images decoded before `LoadAsync` returns; `FetchedResources` fetching once and cancelling. Forty runs of the six in a row passed.
- **Gate:** `Test`: tree checks clean, `BlazorNative.Tests` 2,592 passing (one earlier run of the target failed only the known flake S129, its trap recorded). `Templates -p:TemplatesRun=true`: green, the three templates and the web mirror's steps equal to Chromium; two runs before it timed out on DevTools while headless Chromiums an earlier crashed run had left held the same profiles (Engineering-Notes). UiDemo headless: 7 frames in 5 s. The machine sat near its limit of 2,048 threads from other agents' processes, and three builds failed with `OutOfMemoryException` at `Thread.StartCore` before they ran.
- **Found later in WE1:** a background over an asynchronous port is fetched asynchronously only while the store follows its document; a document loaded whole (`Load`) through such a port, as the browser loads a page's iframes, reads it synchronously as before, since nothing would place it.
- **For a consumer:** new API only; no assembly, encoding or shader changed.
