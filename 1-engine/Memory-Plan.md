# Memory-Plan — what the engine keeps, and how to keep less

Stages ME1–ME19. Results go in §9. **Status (2026-12-27):** review done, its measurements in §9; the image store's adoption chains no longer keep frames' documents; ME1, ME3, ME4 and ME6–ME19 done (§9), ME15 in ME5's place; ME2 is the browser's and os.net's, not this plan's (§8).

## 1. Problem

Nothing measures the engine's memory today. Tech-Debt S61 records UiDemo's largest sizes running out of memory, and S62 scratch kept after a document shrinks; neither split the bytes by subsystem. The browser (`../blazor-native-browser`) now loads real sites, and on os.net's device it shares a small RAM with everything else.

The review of 2026-12-23 measured the browser on four sites, alone and in one session (§9 has the method and every number). What it found:

- **The engine's own live memory is modest.** 17 MB on jsfiddle, 70 MB on YouTube, 76 MB on GitHub, 76 MB on a long Wikipedia article. That is 4–18% of the live managed heap on script-heavy pages (the browser's JavaScript holds 59–672 MB) and half of it on Wikipedia. Chromium's renderer for the same pages is 125–168 MB PSS in all, V8 included.
- **The process is two to three times larger than what is live.** RSS is 421–1,413 MB at 40 s. A session of five navigations ends at 2,672 MB RSS, with 2,081 MB of GC heap committed, 133 MB of it live and 920 MB free space. Chromium's whole set of processes holds 514–570 MB PSS on the same pages.
- **Within the engine, a few things dominate,** and each depends on the kind of page:
  - **Decoded images kept after upload.** GitHub: 25 MB of RGBA for 123 images, on top of the GPU's copies (`DecodedImage.Rgba`, `paint/codecs/PngDecoder.cs`; read only by `UiRenderer.UploadImages`, the canvas and SVG pictures). The encoded bytes stay too, in `FetchedResources`, beside the browser's HTTP cache copy of the same response.
  - **Layout boxes.** Wikipedia: 33 MB for 33,627 boxes, about 1 KB a box.
    - A `LayoutBox` is 416 bytes: some 70 fields, most of them rare (table, sticky, replaced, ellipsis, memo, hints).
    - A text box keeps its fragments in a `List<TextFragment>` (64-byte records). It keeps their rectangles again in `_pieces`, and `LayoutEngine._placed` holds a third copy in page coordinates.
    - Every box has its own children list, leaves included.
  - **Style sheets and the rule index.** GitHub and YouTube: about 30 MB each for 27,500–31,500 rules:
    - `CssDeclaration[]` 5.5–5.8 MB, a 56-byte record per declaration;
    - each `Selector` with its own `SimpleSelector[]`, `Combinator[]` and `Selector[]`, 8–9 MB;
    - `RuleEntry` and the buckets, 4–5 MB;
    - `UnresolvedValue` text copied per declaration (`var(--base-size-16)` 939 times on GitHub).
  - **Diagnostics without a bound.** YouTube: 7.7 MB in 31,818 objects. Every unsupported declaration gets a newly formatted message (`CssStyleSheet.cs` lines 450 and 477, `CssValueParser.cs` line 1197), and `Diagnostics` (`view/Diagnostics.cs`) appends every one for the document's life. "'-webkit-box-orient' is not a property the engine supports" alone is held 2,793 times.
  - **The HTML parser's input kept whole.** `HtmlTokenizer._chars` grows to hold the entire document and never drops what it has consumed (`EnsureSpace`, `Append`). The tokenizer, `HtmlDocumentParser._decoded` and the tree builder's `StringBuilder`s stay reachable for the document's life through the browser's `PageScripting`. That is 2 MB (GitHub), 4.3 MB (Wikipedia) and 6.6 MB (YouTube).
  - **Text shaped and broken into lines twice, the text copied as keys.**
    - `TextPort` keeps `ShapedGlyph[]` per font by text and break opportunities by text (16,384 runs, then cleared).
    - `InlineLayout` keeps `TextGlyph[]` per font and size, and break opportunities again, in `TextCache`.
    - Each cache's key is a fresh copy of the run's string. Wikipedia: 4.75 MB under `TextPort`, 1.3 MB under the layout caches, 3.5 MB of `ShapedGlyph[]` against 2.2 MB of `TextGlyph[]`.
- **Transient allocation inflates the heap the GC keeps.** Parsing YouTube's 3.86 M-character sheet allocates 132 MB (Web-Pages-Plan §6, WE32). Its two `CssToken[]` arrays (10 MB) land on the large object heap and were still there, dead, at 40 s. GitHub's heap had 102 MB of free space between live objects.
- **On this desktop the lavapipe driver is loaded beside RADV.** `libLLVM` and `libvulkan_lvp` hold 26 MB of RSS in a process that draws on the RX 9070 XT. The Vulkan loader opens every installed driver to enumerate devices, and the engine never uses lavapipe outside the test suite.

What the engine does not hold, and the review checked: no document survives a navigation. The last dump of the session (about:blank after five sites) holds no `Document`, `LayoutBox` or `CssStyleRule` of a page left; Tech-Debt J38's fixes in the browser hold. What stays engine-side across pages is the text port's fonts and caches (15.5 MB) and the glyph atlas (1 MB). GPU mirrors cost little in RSS on a discrete GPU: the host-visible buffers are not among the large mappings, and `Paint` and `Vulkan` objects are under 0.5 MB. On os.net's APU, though, texture memory is system memory, so every image held decoded is held twice in the same RAM.

## 2. Goal

- The engine holds what a shown document needs, once, and gives back what it no longer reads.
- A document's memory follows what the page shows, not what its parsers met on the way.
- What a document held is let go when it goes. Giving the freed heap back to the system is the app's (§8, ME2).

Success criteria (measured as in §9, same pages, same build of the browser apart from the engine):
- The engine-owned live heap falls by at least a third on each of GitHub (76 MB), Wikipedia (76 MB) and YouTube (70 MB).
- RSS at the end of §9's five-site session falls from 2,672 MB to under 1,200 MB. Since the GC policy became the browser's (§8, ME2) this is its criterion, not this plan's.
- Nothing is lost:
  - UiReferenceCheck, Templates and `BlazorNative.Tests` pass;
  - frame time and the cost of a restyle or relayout do not regress beyond noise (pagebench, pointerbench, the Perf target);
  - Design.md §3.2 still holds: no allocation per frame.

## 3. Options

| Option | For | Against |
|---|---|---|
| A. Host-level only: GC settings (`ConserveMemory`, a heap limit) and a compacting collection when a document closes | Small, no engine change; ConserveMemory 7 alone took the session from 2,672 to 1,784 MB | Does not touch what is live; a limit risks out-of-memory on a heavy page; forced collections cost pauses. Measured: compacting collections at each navigation ended the session at 1,857 MB, as much was still live then or not returned |
| B. Targeted reductions, measured one by one: release what has been consumed (decoded pixels, parser input, diagnostics), store layout and style data once and compactly, keep transients off the large object heap | Each step is small and measurable; together they reach §2 on every page kind; no change to the engine's model | Several stages, each touching a hot path (layout, cascade) that must not slow down |
| C. Redesign for density: a struct-of-arrays box tree and DOM, styles and selectors as flat tables, an arena per document | Largest possible saving; very cache-friendly | A rewrite of layout and style, against the measured share: the engine is a minority of the heap on script-heavy pages; months of risk for what B gets most of |
| D. Lazy work: decode only images near the viewport, build boxes only for what is shown, compile only rules whose key is in the document | Saves on long pages and big sheets | Each changes behaviour and timing (layout of the unseen, script-observable geometry); worth it only after B, page by page |

**Recommendation: B, with A's host part as its first stage** (A went to the browser and os.net, §8)**.** The review shows the waste is in specific places: kept-after-use buffers, triple-stored fragments, per-declaration copies, transients. A pays off at once for the RSS that users see, and it is independent of the rest. C is not justified by the measured share. D's image half is folded into ME5, where it is cheap (decode on first paint, which the engine already nearly does); the rest of D stays an open decision (§8) until B's results are in.

## 4. Design constraints

- **Design.md §3.2 holds.** Sealed classes, structs, arrays and spans; nothing allocated per frame. A saving that moves an allocation into the frame loop is rejected.
- **Measured before and after.** Each stage records the same pages' engine-owned bytes (§9's method), and the time measurements of the paths it touches.
- **Releasing must be safe to undo.**
  - What is dropped after use (pixels, encoded bytes, parser input) must be recoverable when it is needed again: a canvas `drawImage`, a device loss, `document.write` after the load.
  - Recovery may be slow, but it must be correct, and it must not happen per frame.
- **No runtime is special.**
  - GC policy belongs to the app (the browser) and the system it runs on (os.net), never to an engine type, `UiHost` or `BlazorNative.Sdk` (user, 2026-12-24; §8).
- **The browser drives what lives.** What the browser keeps alive (`PageScripting`'s parser, realms awaiting collection, its HTTP cache) is its to fix. The engine offers what it needs to let go: a parser that releases its buffers, resources whose bytes can be dropped. A need found there goes to the browser's Browser-Plan §4.2 and Tech-Debt, not into a workaround here.
- **Bounded caches.** Every cache the engine keeps across documents has a bound and a stated policy (as `TextCache` and the glyph atlas do). Diagnostics are a cache too.
- **Portable IL only;** it runs on os.net.

## 5. Stages

| Stage | What | Layer | Size | Depends |
|---|---|---|---|---|
| ME1 | Measurement as a tool: a host-side heap walk that reports engine-owned bytes by subsystem and type for a page (headless), and a memory column for the reference pages and UiDemo's scenarios, so each stage has a before and after. Closes S61's "split not measured" | tools | S | — |
| ME2 | **Not here** (user, 2026-12-24; §8): the browser's app owns the GC policy. Was: a policy for UI apps in `BlazorNative.Sdk` and a compacting collection once a document is closed | — | — | — |
| ME3 | Diagnostics bounded: one entry per distinct message and source, with a count; a cap per document; messages formatted when read, not when found (S139). Expected: −7 to −8 MB on YouTube | engine | S | ME1 |
| ME4 | The HTML parser lets go: consumed input dropped while parsing where no insertion point needs it, and every buffer released at end of input. The browser then drops its parser reference (its item) (S138). Expected: −2 to −6.6 MB a document | engine | S | ME1 |
| ME5 | Images held once: RGBA dropped once on the GPU and decoded again from the encoded bytes on demand (canvas, SVG picture, device loss); encoded bytes held by the image store, not as a second copy beside the port's; decode on first paint, not on arrival (S137). Expected: −25 MB on GitHub, −10 MB on Wikipedia | engine | M | ME1 |
| ME6 | Layout boxes slimmed: rare fields of `LayoutBox` moved to side objects created on use (table, sticky, replaced, ellipsis, memo, hints); a text box's fragments stored once, page coordinates derived; no list for a box without children; exact-size arrays after a pass where it does not cost the next pass (S61, S62). Expected: Wikipedia's 33 MB to under 18 MB | engine | M | ME1 |
| ME7 | Text cached once: one shaping cache and one break cache for port and layout together, keyed so a hit and an insert copy no text where the run is a whole text node; bounded as `TextCache` is. Expected: −3 to −5 MB on Wikipedia | engine | S | ME1 |
| ME8 | Style data compact: a smaller declaration record; one selector representation in a flat array per rule rather than nested arrays; identical declaration blocks and unresolved texts shared within a sheet; `RuleEntry` slimmed. Expected: −8 to −12 MB on GitHub and YouTube | engine | M | ME1 |
| ME9 | Transients off the large object heap: the CSS tokenizer's and parser's buffers pooled or chunked, the 132 MB parse of YouTube's sheet halved at least; the same check for the HTML parser and image decoders. Measured as allocated bytes and as the committed heap after load | engine | M | ME1 |
| ME10 | The rule index lets go of what it was built from: the maps and lists `RuleBuckets` and `StyleInvalidation` fill are dropped once their arrays by atom are made. Expected (counted in dumps): −2.3 MiB on YouTube, −1.5 on GitHub | engine | XS | ME1 |
| ME11 | A recycled box that becomes text or an inline drops the side objects its new kind does not use (ME6's leftover). Expected: −1.2 MiB on Wikipedia | engine | XS | ME6 |
| ME12 | Images nothing shows any more are released: pixels, the renderer's textures and the port's encoded bytes, after a grace period. Expected: nothing on a page at rest; about 3.8 MiB an 800×600 image (CPU and GPU) on a page that changes its images, which kept every one | engine | S | ME1 |
| ME13 | `@font-face` files loaded when text first needs them, `unicode-range` and `font-display` kept as CSS Fonts 4 has them, and let go with the document. Expected: −3 to −3.5 MiB on YouTube; −5.4 MiB after a session of five sites | text, engine | M | ME1 |
| ME14 | Inline SVG: one painter's scratch for a store's scenes, the drawing kept once on the CPU, and one staging buffer a frame slot for every live image. Expected: −2 MiB on GitHub, staging included | engine | S | ME1 |
| ME15 | ME5 as decided (§8): an image has pixels, on the CPU and the GPU, only near the viewport; far from it, its size and its encoded bytes. Expected (counted in dumps): −20.8 MiB on GitHub, −8.6 on Wikipedia | engine | M | ME12 |
| ME16 | A style sheet's response bytes go once it is parsed; a later reader takes the parsed sheet. Expected (counted in dumps): −4.3 MiB on YouTube, −2.6 on GitHub | engine | S | ME8 |
| ME17 | The software Vulkan driver is not loaded where a GPU's is there; it stays the fallback, and what a test or a user asks for. Expected (the review's figure): −26 MB of RSS on this desktop | platforms, framework | S | — |
| ME18 | The textures of inline svgs, canvases and unregistered live images go with them, and the frames' images with the last frame. From the browser's second profile (`blazor-native-browser`'s `docs/Memory-Plan.md`, its ME19 and §10, at `4eb3580`). Expected: −141 MiB managed and about −185 of video memory at Speedometer 3.1's end | engine | XS | ME12 |
| ME19 | An update of a page nobody touches allocates nothing of the engine's: grid layout works on scratch kept across passes, and what else an idle page's allocation ticks name goes. The engine's half of the browser's ME21 (`blazor-native-browser`'s `docs/Memory-Plan.md`, §10). Expected: a slower regrowth on pages that keep laying out | engine | S | — |

ME2 to ME9 are independent of one another once ME1 is in. Order by measured return: ME5, ME3, ME4, then ME6, ME8, ME7, ME9. Not staged (§8): atoms for repeated attribute values; lazy boxes and rules.

## 6. Risks

- **Hot paths.** ME6 and ME8 touch layout and the cascade. Side objects add a pointer hop, and a flattened selector changes the matcher's loops. Each is measured with pagebench, pointerbench and the Perf target, and reverted where it costs time.
- **Recovery paths are rarely run.**
  - Re-decoding after a device loss, or for a canvas, is cold code.
  - Test it deliberately (a forced device loss, a `drawImage` of a dropped image), or it rots.
- **Script-visible behaviour.** Decoding on first paint changes when `img.decode()` and `load` can complete. The browser's bindings must keep their meaning: decode when asked, and drop the pixels after upload.
- **GC policy trades time for memory.**
  - ConserveMemory compacts more often.
  - A forced collection pauses the UI thread, on os.net several times longer than here.
  - Measure pauses (`BLAZOR_NATIVE_METRICS`), and collect only when idle.
- **Attribution limits.** §9's owner attribution follows the shortest path from a root. An object shared by the engine and the browser counts where the walk met it first, so the engine's share is approximate to a few MB.
- **The browser's share dominates the totals.** Even with every stage done, a script-heavy page stays 2–4 times Chromium's memory. That gap is the JavaScript engine's: its compiler state, AST and JIT code, which another review covers.

## 7. Test intentions

- **Engine-owned bytes per page** before and after each stage, with ME1's tool:
  - the four sites of §9;
  - the reference pages;
  - UiDemo's input matrix and pointer scenario at 10,000.
- **Release paths:**
  - a canvas draws an image whose pixels were dropped;
  - a device loss re-uploads every shown image;
  - `document.write` after the parser released its buffers still works (html5lib-tests and the browser's WPT subsets);
  - the HTML parser's speed is unchanged (`parse-bench.cs`).
- **Caches are bounded:** a page with 100,000 distinct unsupported declarations holds at most the cap; a long text-heavy page shapes each run once.
- **No regression:** UiReferenceCheck, Templates with `TemplatesRun`, `Html5Lib`, `BlazorNative.Tests`; frame and change costs within noise.
- **On target:** os.net's device runs the browser on the same sites before and after ME15, which depends most on an APU's shared memory.

## 8. Open decisions (to implementation)

- ME2, **decided** (user, 2026-12-24): GC policy is the app's. The browser owns its own, not the Blazor Native host or its Sdk, and os.net gets a GC configuration of its own; nothing here sets one or forces a collection. The browser already collects after a page is left (its `LeftPageCollector`, its Memory-Plan ME1). The one GC setting here stays: `Sdk.props` sets `ServerGarbageCollection` to false, because the web SDKs an app is built with default to a server's collector; it is read before the app's project file, whose own value wins.
- ME5, **decided** (user, 2026-12-24): the compressed bytes are kept and decoded lazily. An image far below the viewport is not decoded until it nears it; the pixels and textures of one long off screen are dropped and decoded again from the kept bytes, never fetched again. Built as ME15. What ME5 also planned, dropping the pixels of a shown image once they are on the GPU, was not part of the decision and is left (Tech-Debt S137).
- ME6: which fields are rare enough to move, decided from a count over the reference pages; side object per box or a table keyed by box index.
- ME7: whether the shared cache lives in the text port (process-wide) or the document (bounded with it).
- ME8: whether declaration blocks are shared across sheets; whether rules whose rightmost compound cannot match the document's atoms are compiled lazily (option D). **Decided** (user, 2026-12-24): not now. It would compile rules from the sheets' bytes, and ME16 drops those after the parse instead: 4.3 MiB on YouTube and 2.6 on GitHub for little work, against an estimated 9–12 and 5–7 for a large and risky one (the second review's count: 92% of both sites' rules match nothing at 40 s). Taking it up later means keeping the text again.
- The lavapipe driver beside a hardware device, **decided** (user, 2026-12-24): not loaded when a real GPU is present, kept as the fallback and for the tests. Built as ME17, which found that it costs 2.6 MiB here, not 26.
- Interning repeated attribute values (Wikipedia's `mw:WikiLink` 3,428 times): small, 1–2 MB, taken only if ME1 shows it larger elsewhere.

## 9. Results

### Review (2026-12-23): the baseline

**Method.** The browser's Release build (`blazor-native-browser` at `e33d9bf`, Blazor Native at `93c75bf` as packed), copied to `.tmp/`, ran headless (`BLAZOR_NATIVE_PLATFORM=Headless`, 1280×800 at ratio 1, RADV on the RX 9070 XT) with a fresh profile per run. A throwaway file-based program sampled `/proc/PID/smaps_rollup` every 0.5 s. It wrote heap dumps at 10 s and 40 s (`DiagnosticsClient.WriteDump`, `DumpType.WithHeap`), and read them with ClrMD (`Microsoft.Diagnostics.Runtime`, MIT), as the browser's Engineering-Notes, "What keeps a page left", describes:
- reachability from the roots, breadth first;
- each object owned by the nearest engine, browser or Blazor type on its path (an array or string by the object holding it);
- strings grouped by content to find duplicates.

`dotnet-gcdump` and `dotnet-counters` are not installed here, and the dump covers what they would. Chromium 159 ran `--headless=new` with a fresh profile, the PSS of its processes summed by type after 40 s. Its renderers' V8 and Blink parts were not split.

**Per page at 40 s** (MiB; live = reachable from roots; engine = owned by `BlazorNative.*` types outside the browser's namespaces; JS = the browser's JavaScript engine and Acornima):

| Page | RSS | PSS | GC committed | Live | Engine | JS | Chromium all PSS | Chromium page renderer PSS |
|---|---|---|---|---|---|---|---|---|
| about:blank | 132 | — | 10 | 8 | 5 | 3 | 430 | 34 |
| jsfiddle.net | 864 | 754 | 540 | 449 | 17 | 408 | 537 | 138 |
| youtube.com | 1,413 | 1,303 | 1,021 | 769 | 70 | 672 | 570 | 168 |
| github.com | 1,028 | 918 | 721 | 399 | 76 | 292 | 551 | 166 |
| Wikipedia, World War II | 421 | 313 | 197 | 146 | 76 | 59 | 514 | 125 |

Outside the GC heap the RSS is file mappings (managed assemblies 48 MB, `libLLVM` 24 MB for lavapipe, the RADV and runtime libraries), the JIT's code (36 MB on Wikipedia, 76 MB on jsfiddle, `memfd:doublemapper`), and native allocations of 20–40 MB.

**The session.** jsfiddle, GitHub, Wikipedia, YouTube, jsfiddle, then about:blank, 30 s each, in one process. RSS at each step: 861, 1,735, 1,929, 2,563, 2,673, and 2,673 MB on about:blank (peak 2,704). The last dump has 2,081 MB of GC heap committed: 133 MB live, 920 MB free space and about 1,000 MB dead objects not yet collected. Of the 133 MB live, the engine's is 17 MB: the text port's fonts (8.7 MB) and caches (5.4 MB), the glyph atlas (1.2 MB) and live images (0.5 MB). No page's document, boxes or rules are left.

Two variants of the same session:
- **`DOTNET_GCConserveMemory=7`:** ended at 1,784 MB, peak 1,908.
- **The browser's `--Browser:MeasureTabs=true`** (three compacting full collections at each navigation): ended at 1,857 MB, peak 1,985. Its log shows 399–957 MB still live at those collections, 7–14 realms alive, so part of what is not given back is the browser's pages not yet let go when the collection runs.

**Engine-owned bytes by subsystem** (KiB live at 40 s; owner attribution as above):

| Subsystem | jsfiddle | YouTube | GitHub | Wikipedia |
|---|---|---|---|---|
| Layout (boxes, fragments, layout caches) | 1,100 | 813 | 2,324 | 34,327 |
| Images (decoded, image store, fetched bytes) | 1,589 | 5,029 | 30,201 | 11,206 |
| Css (sheets, rules, selectors, values) | 3,198 | 21,369 | 22,928 | 1,970 |
| Style (rule index, styles, invalidation) | 2,778 | 9,054 | 10,726 | 4,101 |
| Text (fonts, shaping, atlas) | 6,333 | 8,345 | 4,460 | 9,169 |
| Dom | 823 | 4,250 | 2,226 | 10,992 |
| Html (the parser) | 444 | 11,572 | 2,177 | 4,423 |
| Root namespace (view, diagnostics, atoms) | 1,327 | 11,254 | 2,611 | 1,519 |
| Paint, Vulkan, App | 388 | 424 | 597 | 522 |

**Top single consumers found** (all live at 40 s):
- Wikipedia (16,964 elements, 18,101 text nodes, 33,627 boxes):
  - `LayoutBox` 13.7 MB, 416 B each;
  - `TextFragment[]` 7.7 MB;
  - children `LayoutBox[]` and lists 3.8 MB;
  - `_pieces` `LayoutRect[]` and lists 3.3 MB;
  - `LayoutEngine`'s maps and `_placed` 1.9 MB;
  - decoded images 10 MB (161 images);
  - `Element` 4.0 MB, 234 B each before attributes;
  - `TextPort` caches 4.75 MB, fonts 3.1 MB;
  - the HTML tokenizer's input 4 MB.
- GitHub:
  - decoded images 25.2 MB (123 images, the largest 7.3 MB);
  - `CssStyleRule` and owned 9.5 MB, `Selector` and owned 8.8 MB, `UnresolvedValue` 3.3 MB, `RuleBuckets` 3.5 MB, `RuleEntry` 2.7 MB;
  - encoded responses held by `FetchedResources` 2.9 MB, beside the browser's HTTP cache copies;
  - 4.1 MB of engine-owned strings duplicated.
- YouTube (4,125 elements):
  - `Diagnostics` 7.7 MB (31,818 objects; the messages make 7.1 of the 8.2 MB of engine-owned strings duplicates);
  - `CssDeclaration[]` 5.8 MB;
  - selectors 8.8 MB;
  - the HTML parser 11.6 MB, two tokenizers' inputs of 3.7 and 2.8 MB among it;
  - web fonts 7.1 MB.
- jsfiddle (1,549 elements): fonts and text 6.3 MB, the rest under 3.2 MB per subsystem.

### The image store's adoption chains (2026-12-23)

**Found by** the browser's Speedometer work (its Speedometer-Plan, "W46, second step"; Browser-Plan §4.2): a heap dump 80 s into a default run had 41 of 80 realms reachable through the browser chrome's `ImageStore`.

**The path.** The chrome's store adopts the page's images, and the page's store its frames' (`DocumentFrames.Append`, `ImageStore.Adopt`). When Speedometer's frame left a suite's document, the page's store released what it had adopted from it (`ForgetAdoptedExcept`). The chrome's store kept its own adoption of those ids under the page's store, which stays, and with it the `DecodedImage` of every inline `svg` the frame drew: its `Scene` → the `svg` element → the document → its realm.

**The fix.** A store counts the ids it stops holding: a release, and a scene forgotten when its `svg` left the document. At a compose, a host whose source stores counted one since its last sweep forgets every adoption whose source id no longer holds the image it adopted, transitively, as its own release is counted in turn (`ImageStore.SourcesReleased`, `ForgetAdoptedExcept`). An idle compose reads one counter per source store and allocates nothing. `FrameTests.ADocumentAFrameInAFrameLeftIsNotHeldThroughTheHostsImages` (a frame in a frame showing an inline svg, then another document) failed before the change: the host's store still held the scene.

**Measured** on the browser at `e5ec079` (Release, headless, a fresh profile each run, `https://browserbench.org/Speedometer3.1/?startAutomatically` with the browser's probe), its packaged engine (`93c75bf`) against the same build with only `BlazorNative.dll` swapped for this change:

| | Before | After |
|---|---|---|
| Realms reachable at 80 s (heap dump, the browser's `dump.cs`) | 96, 94 of them through the chrome's store | 5 (the page's, its frame's and the event loop's) |
| Heap dump at 80 s | 6.2 GB | 1.6 GB |
| Peak RSS over a default run (VmHWM), two runs each, alternated | 5,680 and 5,731 MB | 2,415 and 2,469 MB |
| Score | 9.79 ± 1.8 and 10.5 ± 1.7 | 10.3 ± 1.6 and 10.3 ± 1.7 |

The score is within noise at a load average of 3–6. The browser's own share of the old leak (its inline caches) was fixed on its side at `e33d9bf`.

### ME3: diagnostics bounded (2026-12-23)

**What changed** (`view/Diagnostics.cs`):
- One entry per severity, message and source (its file or URL): a message reported again for that source is counted in its first entry's `Diagnostic.Repeats`, and shown as "(and N more times in this source)".
- At most `Diagnostics.MaxEntries` (1,000) distinct entries per document; past them a new message is only counted (`Dropped`).
- The three reports a sheet makes per declaration (a property the engine does not support, twice, and an invalid value) pass a format and its arguments, formatted when read (`Warn(location, format, argument0, argument1)`), so a repeat allocates its property name at most.
- `Count` is the distinct entries kept; `Reported` counts every report, which is what the style attribute cache now reads to tell a text that reported something (it read `Count`, which a repeat no longer moves). `Errors` still counts every error.
- `GetEnumerator` returns the class's own enumerator, which formats each entry as it is read: source-compatible, but a consumer compiled against the old packages must be built again.

**Tests.** `BoundedDiagnosticsTests`: repeats in one source make one entry with its count, another source or severity another entry; a sheet of 100,000 distinct unsupported declarations keeps 1,000 entries, the rest counted as dropped, and one repeated declaration's 100,000 reports one entry. Three tests that counted repeats as entries now count them as repeats.

**Measured** on YouTube's home page, headless, a heap dump at 40 s, the bytes reachable from the document's `Diagnostics` objects (the browser at `e5ec079`, the engine with the adoption fix before, and with ME3 after, the browser built against packages packed from the change):

| | Before | After |
|---|---|---|
| Bytes reachable from `Diagnostics` | 7,685 KiB in 31,833 objects | 208 KiB in 703 objects |

Expected −7 to −8 MB; measured −7.3 MB.

### ME4: the HTML parser lets go (2026-12-23)

**What changed** (`1-engine/web/BlazorNative.Html`):
- **Consumed input dropped while parsing.** After each `Run` that does not finish the document, once the encoding is certain, the tokenizer forgets the input read so far (`HtmlTokenizer.DropConsumed`). It does so between tokens, once the consumed part is at least 16,384 characters and at least as long as what is still unread, so each character is copied a bounded number of times. The buffer is made smaller where it is mostly empty. Positions the tokenizer gives and takes (`Position`, `Limit`, `Insert`'s) still count from the input's start, so insertion points and `document.write` are unaffected. While the encoding is tentative nothing is dropped: a `meta` changing it compares everything read so far.
- **Every buffer released at the end.** Once the document is parsed (`IsDone`), the parser lets go of the tokenizer's input, its token's text and attribute values, its gathering builders, the tree builder's pending and table text and its own decoded characters and kept bytes (`HtmlDocumentParser.Release`). Nothing reads on after the end-of-file token, and `Write` then returns false, as before.
- **The browser needs no change.** What a parser kept after the parse is now 2–3 KiB, so `PageScripting` keeping its parser for `document.write` costs nothing worth a change there.

**Tests** (both failed without the change, at 4.6 M characters held after a parse and 131,663 at most while parsing 88,229 in pieces):
- `HtmlParserTests.AParsedDocumentsBuffersAreLetGo`: a 1 MB document with a 300,000-character script holds under 1,024 characters after the parse.
- `ConsumedInputIsDroppedAndWritesStillInsertAtTheirPoint`: a document in 4,096-character pieces, with scripts that write at their insertion point, both run at once and paused (`BeginScript`, `Write`, `EndScript`), gives the tree a whole parse gives, and holds under 64 K characters at any point.

html5lib-tests are at their baseline (tokenizer 7,032 of 7,032, tree construction 1,788 of 1,792, chunked 1,596 of 1,600). `parse-bench.cs`, alternated twice at a load average of 5–10: allocations the same (3.2 MB text, 3.6 MB bytes in pieces), times within noise (text 5.25 and 7.15 ms against 7.22 and 7.10; pieces 4.94 and 5.23 against 6.48 and 3.25).

**Measured** in the browser at `e5ec079`, headless, a heap dump at 40 s: the bytes reachable from the pages' `HtmlDocumentParser` objects (with ME3 before, and with ME4 after; packages packed from the change in a private worktree):

| Page | Before | After |
|---|---|---|
| YouTube (8 parsers) | 11,347 KiB | 18 KiB |
| GitHub | 1,676 KiB | 3 KiB |
| Wikipedia, World War II | 4,420 KiB | 3 KiB |

Expected −2 to −6.6 MB a document; measured −1.6 to −4.4 MB a document, −11 MB on YouTube's eight.

### ME1: the measurement as a tool (2026-12-23)

**The tool** is `common/tools/mem.cs`, a file-based program (ClrMD and `Microsoft.Diagnostics.NETCore.Client`, both MIT), the review's throwaway made permanent:
- `run` starts an app, samples its `/proc` memory every 0.5 s and writes heap dumps at set times;
- `analyse` reads a dump as the review did: what is reachable from the roots, each object owned by the nearest engine, browser or Blazor type on its path, the engine's bytes by subsystem (the namespace's second part: `Layout`, `Css`, `Style`, …; `(root)` for `BlazorNative` itself), types, owners, large objects with their paths, the engine's duplicated strings, and the dead objects a collection has not taken yet (by type, with the large object heap's share). `--from TYPE` adds the bytes reachable from every instance of a type, as ME3 and ME4 measured `Diagnostics` and the parser;
- `table` runs an app once per item (a URL, a page's path), dumps each at a set time and writes one row per item: resident set, GC heap committed, live, the engine's bytes and its subsystems, in MiB. The dumps are deleted unless `--keep`;
- `chromium` sums the PSS of headless Chromium's processes by type, for comparison.

Engineering-Notes, "Measuring", has the command lines. Three ways in:
- **The browser on the live sites.** The browser must be built against the engine measured: a browser built against older packages runs a newer engine's assemblies without an error and shows no page (ME3 changed `Diagnostics`' enumerator). The packages are packed in a private worktree under another version and the browser built against it (Engineering-Notes).
- **Static copies of the same pages** through htmlview, headless: Chromium's DOM after load, scripts taken out, the sheets saved beside it (Engineering-Notes, "A page's layout without its script"). No network, no script: the same bytes run after run, so a stage's change to layout or style reads exactly. The same files give pagebench a relayout time for each page.
- **The reference pages** through htmlview.

**Baseline** (MiB at 40 s, the browser at `7a5e865` built against this engine at `1401883`, packed as `0.1.0-me0`; headless at 1280×800, a fresh profile per run):

| Page | RSS | GC committed | Live | Engine | Layout | Css | Style | Images | Text | Dom |
|---|---|---|---|---|---|---|---|---|---|---|
| Wikipedia, World War II | 373 | 178 | 139 | 71.4 | 32.8 | 1.9 | 4.0 | 10.9 | 9.0 | 10.7 |
| github.com | 1,057 | 749 | 438 | 73.1 | 2.2 | 22.4 | 9.8 | 29.5 | 4.3 | 2.2 |
| youtube.com | 1,311 | 951 | 705 | 51.8 | 0.8 | 20.9 | 8.8 | 4.9 | 8.1 | 4.1 |

The review's figures hold, less ME3's and ME4's savings on YouTube: Wikipedia's layout 32.8 MiB (34.3 then), GitHub's images 29.5 and its sheets 22.4, YouTube's sheets 20.9.

The static copies (htmlview at 8 s, the same engine): Wikipedia 52.9 MiB of engine (layout 26.0, Dom 10.7, Text 8.8, Style 3.8), GitHub 43.7 (Css 24.5, Style 7.8), YouTube 31.8 (Css 16.7, Style 6.9). They hold less than the live pages (no images over the network, no script's own DOM), with the same split.

The 96 reference pages hold 3.4–8.4 MiB of engine each, median 4.5, nearly all of it the text port's fonts and caches; the largest are the SVG pages (`90-svg-mask-pattern` 8.4).

**UiDemo's two scenarios of S61**, as static pages of the same markup and CSS (htmlview; Razor's and Blazor's state not included): 10,000 arrows (a div and its `::after` each, in flex rows) hold 49.9 MiB of engine: layout 11.3, style 13.7 (each arrow's `--x` its own custom properties and groups), paint 9.8 and Vulkan 5.8 (the display list's and the renderer's arrays at their size), Dom 4.7. A matrix of 1,000 rows of 10 inputs holds 28.7 MiB: layout 17.6 (1.7 KB an input: its box, its text's box and their lists), Dom 5.8.

### ME6: layout boxes slimmed (2026-12-23)

**What changed** (`1-engine/common/BlazorNative/layout/LayoutBox.cs`):
- **A box is 208 bytes, from 416.** Fields few boxes write moved to two side objects, made on the first write of a value other than the field's default and kept by a recycled box:
  - `BoxRare` (96 B): a relative or sticky offset, a replaced box's image id, intrinsic sizes and size hints, a control's white-space, a table part's index and grid, a split inline, the ellipses and the painter's transform entry;
  - `BoxWork` (184 B): the memo (140 B of it), the margins collapsing through the box's edges, its content's block size and an out-of-flow box's static position. Only boxes laid out or measured as blocks make one: on Wikipedia's copy 1,983 of 33,603 boxes, and 892 a `BoxRare`.
- **Lists are arrays grown from one item,** no `List<T>` objects: a box's children, a text box's fragments, an inline box's pieces. A leaf has no children array, a text box no pieces. A recycled box drops a list its new kind does not keep (a text box's children, a block's fragments): in the browser, where boxes change roles between layouts, the review counted 26,384 fragment arrays for 18,101 text nodes.
- **Fragments are stored once.** `LayoutEngine` kept every text fragment again in page coordinates (`_placed`) and a dictionary from text node to its range; the page coordinates are now derived where asked (`FragmentsOf`, which only tests and tools call, walks the tree). Sticky boxes move nothing for text.
- **Scratch gives back after a document shrinks** (S62): at a box's reset, an array more than four times larger than its last use (and over 4 items) falls to twice that use; the display list's side arrays and the renderer's instance lists fall to twice their use once they have held more than four times what 8 paints in a row used. Blazor's `RenderBatchBuilder`, which S62 also counted, is Blazor's own and keeps its size. The renderer's GPU buffers per frame slot keep theirs too (S141).
- `LayoutBox.Children` is a `ReadOnlySpan<LayoutBox>` (it was a `List<LayoutBox>`), and `LayoutEngine.FragmentsOf` returns a new array. Neither the browser nor os.net calls either.

**Tests.** `BoxRecyclingTests.ABoxIsSmallAndATextBoxMakesNoSideObjects`: a new box allocates at most 216 B (416 before), and a laid-out text box has no side object or children array. `ListsKeptAtTheirLargestShrinkAfterTheDocumentDoes`: 2,000 children removed, the list's children array falls to 2 or fewer after the next layout, and the display list's commands to under a quarter after 10 paints (`List<T>.Clear` kept both at their largest before). The box tree dump and the recycling test read the side objects' fields as the box's own (`BoxField`), so a field added to either is compared and reset-checked as before.

**Measured.** The browser (as ME1, built against the change packed as `0.1.0-me6`, at 40 s):

| Page | Engine before | after | Layout before | after |
|---|---|---|---|---|
| Wikipedia, World War II | 71.4 | 54.2 | 32.8 | 15.6 |
| github.com | 73.1 | 73.4 | 2.2 | 1.7 |
| youtube.com | 51.8 | 51.6 | 0.8 | 0.5 |

Expected Wikipedia's 33 MB under 18; measured 15.6 MiB. The static copies through htmlview (exact run to run): Wikipedia's layout 26.0 → 14.0 MiB (`LayoutBox` 13.3 → 6.7 MiB, `TextFragment[]` 3.7 → 1.0 with the page-coordinate copy among them, children 2.5 → 1.2, the dictionary of text nodes' ranges 0.4 → 0), GitHub's 1.7 → 1.3, YouTube's 0.4 → 0.3. UiDemo's markup as static pages: 10,000 inputs' layout 17.6 → 12.3 MiB (1.7 → 1.2 KB an input); 10,000 arrows 11.3 → 10.9 MiB, every arrow and its `::after` being laid out as blocks, so each keeps a `BoxWork`.

**Time.** Layout got faster, not slower: smaller boxes and no dictionary inserts while placing. pagebench, the stage before (a worktree at `1401883`) and this one alternated, three runs each: a relayout of Wikipedia's copy 56.3–56.4 ms → 42.9–43.9 ms (load average 17); the spike page's layout change on `section#p4` 2.17–3.00 → 2.05–2.25 ms; one row's text in 10,000 rows 6.8–9.6 → 5.8–6.4 ms (load average 6–7). The Perf target's set, run once each, moved within its noise. No allocation per change was added (`LayoutTests`' bounds pass; pagebench's changes allocate as before).

**Rendering unchanged:** UiReferenceCheck (134 of 134 pages match), Templates with `TemplatesRun`, `BlazorNative.Tests` (3,466); and the 96 reference pages, the three static copies and the two UiDemo pages drawn by htmlview before and after are identical byte for byte (`--offscreen --dump`).

**S61 closed:** the engine's bytes an input and an arrow hold are measured by type (above and ME1), the box shrunk as planned. UiDemo's largest sizes (100,000 rows of 10 inputs, 1,000,000 arrows) stay beyond what an app needs; they are not supported sizes and the limits are kept. Blazor's own state per component (about 3 KB a row, Engineering-Notes) is Blazor's.

### ME7: text cached once (2026-12-23)

**Decision (§8):** the one cache is layout's, per document, bounded by its passes as `TextCache` is; the text port keeps nothing. Layout already kept every run it shapes, scaled to its size, and its fragments slice those arrays, so they live as long as the document's fragments whatever a cache holds; the port's caches only served a layout's misses, holding the same runs again in font units (`ShapedGlyph[]`, up to 16,384 a font, then emptied) and the same break opportunities (16,384, then emptied), for the process's life. A process-wide cache would have kept a page's runs after it was left (the review's session ended with 5.4 MB of them on about:blank).

**What changed:**
- `TextPort.Shape` and `FindBreaks` shape and break the text they are given; neither caches (`1-engine/text/BlazorNative.Text/TextPort.cs`).
- Layout's caches key a run that is a whole text node's text, as white-space processing left it, by the node's own string instead of a copy (`InlineLayout.WholeText`, `TextCache.Add`); a run of several nodes, or of collapsed or transformed text, is still copied. A hit copies nothing, as before.
- The other callers of the port (a canvas's `fillText`, SVG text, a select's open list, `ch` units) shape each time they draw: warm, shaping all 11,476 runs of Wikipedia's article (185,146 characters) takes 6 ms and breaking them 5 ms (a probe through the port), so a canvas's labels cost microseconds. What a document loses is the port's runs from an earlier document of the same process: a page opened again shapes its text again, about 11 ms for that article, against a first layout of about 250 ms.

**Test.** `LayoutTests.ARunIsShapedOnceADocumentAndKeyedByItsNodesString`: a paragraph laid out four times at different widths through a counting port is shaped and broken once, and layout's cache holds the text node's own string as its key (a copy before).

**Measured.** The static copies (htmlview, exact): Wikipedia's engine 41.0 → 36.4 MiB, its text subsystem 8.8 → 4.4 (`TextPort` and its caches 4.6 MiB → 44 KiB), layout's own caches unchanged (its runs' glyphs 2.0 MiB) but for the break arrays the port held a second time; GitHub's and YouTube's text 4.3 → 4.1 and 4.2 → 4.1 (their text is mostly web fonts). The browser at 40 s (built against `0.1.0-me7`): Wikipedia's engine 54.2 → 49.5 MiB, text 9.0 → 4.4; GitHub's text 4.3 → 4.1; YouTube's 8.1 unchanged (7.1 MiB of it web fonts). Expected −3 to −5 MB on Wikipedia; measured −4.6 MiB.

**Time.** A relayout of Wikipedia's copy, ME6's build and this one alternated, three runs each: 44.7–48.2 ms against 45.7–47.1 (load average 12); the spike page's layout change 4.1–4.2 against 3.3–3.8 ms. Hits are what they were; only a miss shapes in the port uncached, which it did anyway on a first sight. Rendering unchanged: the 101 pages drawn by htmlview identical byte for byte to ME6's.

### ME8: style data compact (2026-12-23)

**Decisions (§8):** declaration blocks are shared within a sheet, not across sheets (another sheet resolves its URLs against its own location); a sheet a page names twice is shared whole instead. Rules are still compiled when the sheet is read (option D not taken).

**What changed** (`1-engine/common/BlazorNative/css`, `style/RuleSet.cs`, `view/DocumentSheets.cs`):
- **A sheet named twice is parsed once.** GitHub's home page links one 838 KB sheet four times and four theme sheets twice each. Elements of the same kind naming the same URL or text with the same `media` now share their sheets (`DocumentSheets.Read`), and the rule index indexes a repeated sheet at its last place only: its rules there beat a sheet between as they did at both places, the same origin, layer and specificity with a later order, and layers keep the order of their first appearance (`RuleSet.LastPlaces`).
- **Blocks written the same share one array.** About half the declaration blocks of GitHub's and YouTube's sheets repeat one written before in the same sheet (YouTube's 3.86 M-character sheet: 10,078 of 20,444). A sheet's blocks are keyed by their declarations' text, each part after its length, and parsed once (`CssStyleSheet.DeclarationBlocks`); a block that reported something is parsed wherever it is met, so its reports and their counts stay.
- **Values with var() written the same are one object** within a sheet (`CssValueParser.Unresolved`), compiled once for typed substitution.
- **Smaller records:** a `CssDeclaration` is 24 bytes, from 40 (the value's fields with the property and flags in its padding; a custom property's name and text in the keyword and data); a `SimpleSelector` 16, from 32 (an attribute value, arguments or `An+B` share one reference); a `RuleEntry` 56, from 72 (origin, flags and the important passes' layer rank packed, `ImportantPriority` derived). A selector of one compound shares its compound starts, and has no combinators array.
- Not done: one flat selector representation per rule. Selectors stay the largest share on YouTube (6.9 MiB live in the browser), with the rule index (4.7 MiB); Tech-Debt S142.

**Tests** (`StyleSheetImportTests`): a sheet linked twice around another is one object in the document's list and its last place wins, layers and `!important` included; blocks and var() values written the same are shared, a block with an unsupported property is reported each time it is met; the two records' sizes.

**Measured.** The browser at 40 s (built against `0.1.0-me8`):

| Page | Engine before | after | Css before | after | Style before | after |
|---|---|---|---|---|---|---|
| github.com | 73.2 | 56.9 | 22.4 | 8.5 | 10.5 | 8.3 |
| youtube.com | 51.5 | 45.0 | 20.9 | 14.7 | 8.8 | 8.4 |
| Wikipedia, World War II | 49.5 | 49.0 | 1.9 | 1.4 | 4.0 | 4.0 |

Expected −8 to −12 MB on GitHub and YouTube: GitHub −16.3 MiB, YouTube −6.5 MiB, under the range (its sheets have no repeats across elements; its selectors and rule index are left, S142). The static copies, exact: GitHub's with its repeated links kept as one file each (as the live page names them) 43.1 → 26.2 MiB of engine, its sheets 24.5 → 9.1; YouTube's 31.7 → 26.1, its sheets 16.7 → 11.5.

**Time.** A full restyle (every element dirty, the cache empty) of GitHub's copy, ME7's build and this one alternated: 155–158 ms → 81–86 ms, the rule index half as large; its load 472–479 → 333–342 ms and first update 310–321 → 227–230 ms. YouTube's copy within noise: a full restyle 10.9–11.1 against 10.9–11.6 ms. Parsing YouTube's large sheet alone, 20 runs: 210–213 ms → 202–210 ms, allocating 115.3 MiB, from 125.9. Rendering unchanged: UiReferenceCheck (134 of 134), Templates with `TemplatesRun`, `BlazorNative.Tests` (3,469), and the 101 pages htmlview draws identical byte for byte to ME7's.

### ME9: transients off the large object heap (2026-12-23)

**Measured first** (a probe parsing one input after two warm-ups, allocations by type from `GCAllocationTick`): parsing YouTube's 3.86 M-character sheet allocated 125.9 MiB before ME8 (115.3 after it), 60 MiB of it two token arrays on the large object heap: a list presized to a quarter of the text (36 MiB) and its exact copy (24 MiB). The browser's heap dumps held them dead at 40 s: 19.0 MiB of `CssToken[]` on GitHub, 10.1 on YouTube.

**What changed:**
- **Tokens in chunks** (`css/CssToken.cs`, `CssTokens`): 2,048 tokens (80 KB) a chunk, allocated once each as the tokenizer goes, never copied; indexed as the array was, so the parsers did not change.
- **Lists reused, arrays sized before they are filled:** a block's declarations in the syntax layer (one list per nesting depth), the declarations a block parses to and the longhands a shorthand expands to (the value parser's lists), a selector's simples and ancestor atoms (counted first, the atoms on the stack); each result is copied out exactly once.
- **No 64-character buffer per selector list:** selector names are lower-cased on the stack.
- **The HTML tokenizer's input buffer doubles as it fills,** where it grew to twice what was appended: a page given whole (`HtmlParser.Parse(string)`) took an array of twice its text (9.7 MiB for Wikipedia's 2.5 M characters, now 4.8). A page from the network comes in pieces and its buffer stays small (ME4).
- **PNG scanlines are unfiltered as they are inflated:** the whole image was inflated into a growing stream, copied out, and only then unfiltered; for a 3000×2000 RGB image that was 81 MiB besides its 23 MiB of pixels. JPEG decoding allocates its pixels and little else (1280×873: 4.3 MiB, its 4.5 MB of RGBA); WebP and GIF were not measured (no large sample here).

**Tests:** `CssSyntaxTests.ALargeSheetsTokensAreAllocatedOnceInSmallChunks` (a 20,000-rule sheet's tokens allocate within 10% of their size, in chunks under 85,000 bytes); `PngDecoderTests.AnImageIsDecodedAsItIsInflated` (a 1200×800 image allocates its pixels plus at most 256 KB; data short of the image is still invalid).

**A test race ME7 exposed:** `CascadeTests` failed once in `Kerning.Apply` (an index out of range) while another class shaped through the shared vendored port. Since ME7 every shaping call writes the port's scratch lists, where most calls used to hit its cache; the port belongs to one thread at a time, and six test classes that lay out text through `MarkupPage` or `ReferencePages` were outside `TextPorts.Collection`. They are in it now. Nothing outside the tests shapes from two threads.

**Measured:**

| | Before | After |
|---|---|---|
| Parsing YouTube's large sheet | 125.9 MiB (115.3 after ME8), 60 MiB on the large object heap | 61.3 MiB, none there |
| Parsing GitHub's 838 KB sheet | 23.0 MiB | 11.8 MiB |
| `HtmlParser.Parse` of Wikipedia's article (2.5 M characters) | 24.3 MiB, 9.7 MiB on the large object heap | 19.5 MiB, 4.8 there (the input) |
| parse-bench: the article / its generated page as text / in 16 KB pieces | 31.6 / 3.2 / 3.6 MB | 26.7 / 2.9 / 3.1 MB |
| Decoding a 3000×2000 RGB PNG | 104.1 MiB | 23.0 MiB (its pixels) |
| Dead `CssToken[]` in the browser's dumps at 40 s (GitHub, YouTube) | 19.0, 10.1 MiB | none |

Expected: the 132 MB parse halved at least; measured 61.3 MiB, 49% of the 125.9 measured before ME8. The committed heap at 40 s moved within run-to-run noise (GitHub 701 → 682 MiB, YouTube 893 → 886): what these pages leave committed is the browser's JavaScript heap.

**Time,** ME8's build and this one alternated at a load average of 17–22, so wide: parsing YouTube's sheet 276–357 ms against 295–393; GitHub's large sheet 58.9 against 55.6 ms; parse-bench's article 22.4–25.4 ms against 25.0–26.7, its text 9.6–10.9 against 8.5 ms. html5lib-tests at their baseline (tokenizer 7,032 of 7,032, tree construction 1,788 of 1,792, chunked 1,596 of 1,600). Rendering unchanged: UiReferenceCheck, Templates with `TemplatesRun`, and the 101 pages htmlview draws identical byte for byte to ME8's. `BlazorNative.Tests` passed (3,471); a second run failed S126's producer-thread test, recorded there, and Tech-Debt S129's stalled-viewer test failed under load at ME8's commit as often as with this change.

### The second review (2026-12-24)

The browser at `653e4d2` on ME9's engine, dumps at 40 s, one run a page: leads counted object by object, which became ME10 and the stages after it. What it corrects above:
- "Images" on YouTube is not images: 4.3 MiB of it is style sheets' response bytes, which `FetchedResources` keeps and the tool files under `ResourceResponse`'s namespace. Of S137's 2.9 MB of encoded responses on GitHub, 2.6 are style sheets too. ME5 as written covers only the images.
- ME6's 1,983 boxes with a `BoxWork` were the static copy's; in the browser, where boxes change role between layouts, 7,536 have one.

Left to the user, who decided on 2026-12-24 (§8): ME5 (25 MiB of pixels on GitHub, 10 on Wikipedia), and whether rules no element can match are compiled lazily (option D: 92% of YouTube's and GitHub's rules, 13.0 and 7.2 MiB) or the sheets' bytes dropped after the parse (4.3 and 2.6 MiB): the first needs the bytes the second drops.

### ME10: the rule index keeps no build scratch (2026-12-24)

**What changed** (`style/RuleSet.cs`, `style/StyleInvalidation.cs`): the dictionaries and lists the buckets and the invalidation index are filled through are dropped by `Complete()`, which makes the arrays by atom read afterwards. Nothing adds after it (`RuleSet`'s constructor and `StyleEngine.MarkFlipped` are the only builders).

**Test.** `InvalidationTests.ARuleSetKeepsNoneOfItsBuildScratch`.

**Measured.** The browser at 40 s, ME9's engine and this one, packed as their own versions, one run each at a load average of 19–24 (bytes do not depend on it; what arrived by 40 s does):

| Page | Style before | after | Engine before | after |
|---|---|---|---|---|
| Wikipedia, World War II | 4.0 | 3.8 | 48.9 | 48.8 |
| github.com | 8.9 | 5.9 | 57.6 | 54.7 |
| youtube.com | 8.4 | 6.1 | 44.8 | 42.5 |
| jsfiddle.net | 2.7 | 2.3 | 16.7 | 15.4 |

Expected 2.3 MiB on YouTube and 1.5 on GitHub; measured 2.3 and 3.0 (GitHub's 26 shadow roots have a rule set each, their scratch not in the estimate). jsfiddle's other 0.9 MiB is its images, not this change. A rule set is built as before and only forgets sooner, so no time was measured.

**Gates:** `Test` (3,472), UiReferenceCheck (134 of 134), Html5Lib, Templates with `TemplatesRun`.

### ME11: recycled boxes drop unused side objects (2026-12-24)

**What changed** (`layout/LayoutBox.cs`, `Reset`): a box made as a text or inline box that was another kind before drops its `BoxWork`, and as a text box its `BoxRare` too. A box made as the same kind again keeps what it has: an inline that turns atomic (an image) has a `BoxWork`, a control's text a `BoxRare` (its white-space), and dropping those at every layout allocated them again at every layout. The first version did, and `SelectTests.AnOpenListIsLaidOutPaintedAndHoveredWithoutAllocating` found 96 B a layout.

**Tests.** `BoxRecyclingTests.ARecycledBoxDropsTheSideObjectsItsNewKindNeverUses`; `ResetLeavesEveryFieldAsANewBoxHasIt` runs for a block too, whose side objects are reset rather than dropped.

**Measured.** The browser at 40 s, as for ME10:

| Page | Layout before | after | Engine before | after |
|---|---|---|---|---|
| Wikipedia, World War II | 15.5 | 14.4 | 48.8 | 47.7 |
| github.com | 1.7 | 1.6 | 54.7 | 55.3 |
| youtube.com | 0.5 | 0.4 | 42.5 | 42.4 |
| jsfiddle.net | 0.8 | 0.8 | 15.4 | 15.4 |

On Wikipedia `BoxWork`s fall from 7,536 to 2,090 (1,354 → 375 KiB) and `BoxRare`s from 3,671 to 2,114 (344 → 198 KiB). GitHub's engine total moved by what its page had loaded (its rule sets), not by boxes. Layout allocates nothing more where a tree keeps its shape (the allocation tests); boxes that change kind allocate a side object when they become blocks again. Layout time was not measured.

**Gates:** UiReferenceCheck (134 of 134), Html5Lib, Templates with `TemplatesRun`; `Test` passed all but Tech-Debt S129's stalled-viewer test, at a load average of 25; alone it passed two of three runs at 19.

### ME12: images nothing shows are released (2026-12-24)

**The leak.** `ImageStore` kept every image it decoded for the document's life: an `img` given another `src`, an element removed or a background no longer used left its pixels in the store and its texture on the GPU ("images stay until the renderer goes", `UiRenderer.UploadImages`). Unbounded on a carousel, a feed or a long-lived app.

**The rule** (`paint/images/ImageStore.Release.cs`):
- An image is **used** while an `img` in the document names it, laid out or not, or a box has it as a background or mask, in view or not. Skipping or dropping what is merely off screen is ME5's question and is not touched.
- An unused image is kept **30 s**, so a carousel's next round finds it decoded; past **32 MiB** of unused pixels the longest unused go after 2 s. Up to **4 MiB** of unused backgrounds stay, the smallest: a hovered button's icon would be missing for a frame at each hover.
- Releasing drops the pixels, the vector image's rasters, the texture and the encoded response (`IResourcePort.Forget`, new, a no-op by default; `FetchedResources` forgets images only). Shown again, the image is loaded again under a new id; ids are never reused.
- The store looks after an update, once a second at most and only when something changed or an unused image is due. Backgrounds are looked for in the box tree only when more than 4 MiB of them are held. Only a store that follows its document releases; one loaded once could not load again.
- A frame's store releases into its host's (`DocumentFrames.Update`) though the host composes nothing anew. `UiHost` calls `UiRenderer.FreeReleased` each pass, so a page that draws no further frame gives its textures back too.

**Tests** (`ImageReleaseTests`, on lavapipe): the review's page, one `img` shown 60 images of 800×600, ends with one image and one texture, each image drawn right on the way, and the first loads again when shown again; an image swapped back within the grace is not loaded twice; a hidden `img` keeps its image and a removed one does not; a background off screen stays, one no box has goes past the budget and an icon stays; a frame's unused image leaves its host's store.

**Measured.** The review's page in the browser (`.tmp/ram-review/swap`, 60 PNGs, four a second, headless on RADV), ME11's engine and this one:

| | Before | After |
|---|---|---|
| Images subsystem at 30 s | 110.1 MiB | 33.0 MiB |
| Images subsystem at 60 s | 110.1 MiB | 1.9 MiB (the image shown) |
| VRAM (sampled each 5 s), most and at 60 s | 151.0, 151.0 MiB | 65.6, 21.8 MiB |

The four pages at 40 s are unchanged (Images 10.9 MiB on Wikipedia, 29.5 on GitHub, 4.9 on YouTube; jsfiddle 1.6 or 2.4 by run, before and after), as expected: they show what they load. A session's left documents were already released whole.

**Not covered:** S141's instance buffers do not shrink by this; a canvas's and a live image's buffers live as long as their producers.

**Gates:** `Test` (3,479), UiReferenceCheck (134 of 134), Html5Lib, Templates with `TemplatesRun`.

### ME13: web fonts loaded on use, unloaded with their document (2026-12-24)

**Before.** Every `@font-face` of every sheet was fetched, some as soon as the sheet was parsed, and the first view waited for the `auto` and `block` ones; `unicode-range` was ignored. The text port kept each loaded face for the process's life. YouTube fetched 57 files, 3.8 MiB.

**What changed** (`1-engine/text/BlazorNative.Text`: `DocumentFace.cs`, new, `FontScope.cs`, `TextPort.cs`):
- **On use (CSS Fonts 4 §4.2).** A face is asked for when text meets a character of its `unicode-range`, in a style its rule is its family's best for, that no face before it in the font list has; also when it is the first available font, whose metrics the line takes (the first whose range has the space). Sources are tried one after another, the next only once one failed. Nothing is fetched ahead (`FetchedResources.PrepareSheet` did).
- **`font-display` (§4.9).** Text whose face is on its way is laid out in the next face of the list and drawn without ink during the block period: 3 s for `auto` and `block`, 100 ms for `fallback` and `optional`, none for `swap`. Before, the first view as a whole waited for `auto` and `block` faces, without limit, whether text used them or not; it now comes at once, as in browsers. Faces arriving within 100 ms of each other are swapped in by one layout. As before, a face that arrives late is swapped in whatever its `font-display` (E53).
- **`unicode-range`** is parsed into `CssFontFace.UnicodeRange` and tested before a face's glyphs.
- **Unloading.** The port holds a document's faces, and the font ids made of them, weakly; the document's `FontScope` holds them. They go with the document at the next collection, and two documents using one URL share the face while either lives. A display list keeps the ports its runs name (`DisplayList.Fonts`), so one drawn after its view matched its text anew, or went, still has its glyphs. A font id is never given again; a face's id (15 bits of a glyph id) is, once the face is gone. The glyph atlas keys masks by a number of the font's, not by the font.
- Not changed: a mirror's guest still sends its host every face of a frame document's sheets, and the browser's mirrored tabs prefetch them (Tech-Debt E17).

**Tests.** `AsyncResourceTests`: only the faces text needs are fetched, one more once its text comes; text waits for its face as each `font-display` says; a face goes with the last document that uses it. The reference page `91-unicode-range` (ranges cutting a face, overlapping, without the space, and a face no text needs), drawn as Chromium draws it. `FontFaceTests` load a face by matching it.

**Measured.** The browser at 40 s, as for ME10 (load average 17–39):

| Page | Text before | after | Engine before | after |
|---|---|---|---|---|
| youtube.com | 8.1 | 5.0 | 42.5 | 39.4 |
| Wikipedia, World War II | 4.4 | 4.3 | 47.7 | 47.7 |
| github.com | 4.3 | 4.3 | 55.3 | 55.3 |
| jsfiddle.net | 5.8 | 5.7 | 16.3 | 15.1 |

YouTube −3.1 MiB, as expected; its home page after 25 s is drawn byte for byte as before. GitHub's faces are WOFF2 only, which the engine does not read. jsfiddle's other 1.1 MiB is what its advertisement had loaded. What a session keeps of the pages it left was not measured again: the test shows a face collected with its document.

**Gates:** UiReferenceCheck (135 of 135, `91-unicode-range` new), Html5Lib, Templates with `TemplatesRun`; `Test` passed 3,500 of 3,501, failing Tech-Debt S129's stalled-viewer test. Alone, at a load average of 25–28, it failed 6 of 16 runs here and 5 of 16 at ME9's commit, alternated, so this did not bring it.

### ME14: inline SVG's scratch, pixels and staging (2026-12-24)

**What changed:**
- **One painter** (`SvgScenePainter`) for all the scenes an `ImageStore` draws, where each had its own edge, layer and mask buffers; a scene's own path rasteriser, for hit tests, is made when it is first pointed at. It lets go of the scene after each drawing: the store that draws is the topmost, a browser's chrome, and would keep the last page's document through it.
- **Pixels once.** A scene draws into its `LiveImage`'s buffer (`LiveImage.Draw`, `Drawn`) instead of one of its own copied there. Scenes are drawn and uploaded on the same thread, so nothing reads a half-drawn frame.
- **Staging shared** (`UiRenderer.LiveStaging`): a frame slot's uploads of live images go one after another into the slot's buffers, where each image had a buffer of at least 64 KiB for each slot it uploaded in. The buffers go once they are more than four times what the slot's last 8 to 16 frames took.
- **Not done:** a canvas still keeps its bitmap and the frame presented from it. The two are not the same picture: a script draws on while the renderer reads the last frame, and other producers set frames from their own threads, so one buffer needs a swap in `LiveImage`'s contract. No canvas page was measured.

**Tests.** `SvgSceneTests.AStoresPainterKeepsNoSceneItDrew` (a scene with a gradient, a pattern and a group's layer, drawn through a host's store, is collected once left); `LiveImageTests.ManySvgsShareTheirStaging` (41 svgs draw right through at most 1.05 MiB of staging, which held 2.6 MiB of 64 KiB buffers for the 40 icons before, and fall to 192 KiB or less once only small ones change).

**Measured.** The browser at 40 s, as for ME10:

| Page | Images before | after | Engine before | after |
|---|---|---|---|---|
| github.com | 29.5 | 28.1 | 55.3 | 53.9 |
| youtube.com | 4.9 | 4.5 | 39.4 | 39.2 |
| jsfiddle.net | 1.4 | 0.8 | 15.1 | 14.5 |
| Wikipedia, World War II | 10.9 | 10.9 | 47.7 | 47.7 |

GitHub's GPU memory in system RAM (GTT, amdgpu's counters at 35 s, two runs each, alternated) falls from 5.0 and 5.2 MiB to 3.9 and 3.7. Together 2.5–2.9 MiB there, for its 77 inline svgs.

**Time, ME9's build against ME14's** (pagebench, alternated, load average about 28): a relayout of Wikipedia's copy 57.5–70.6 ms against 58.1–64.3, a layout change on the spike page 6.8–7.5 against 6.4–7.4 ms, on 10,000 rows 12.2–13.4 against 12.3–13.3 ms; within noise. No allocation per frame was added (the allocation tests).

**ME10–ME14 together,** at 40 s, engine MiB:

| Page | ME9 | ME14 |
|---|---|---|
| Wikipedia, World War II | 48.9 | 47.7 |
| github.com | 57.6 | 53.9 |
| youtube.com | 44.8 | 39.2 |
| jsfiddle.net | 16.7 | 14.5 |

**Gates:** UiReferenceCheck (135 of 135), Html5Lib, Templates with `TemplatesRun`; `Test` passed 3,501 of 3,503, failing S126's and S129's known tests. Alone, alternated with ME9's commit under the same load, S126's class failed 2 of 12 runs against 1 of 12, and S129's 7 of 17 against 5 of 18.

### ME15: images decoded near the viewport only (2026-12-24)

**The rule** (`paint/images/ImageStore.Pixels.cs`, `paint/display/Painter.Near.cs`):
- **Near** is within 1,600 CSS px of what the viewport shows, or two viewport heights where that is more, on every side; inside a scroller, that far from what the scroller shows. At 800 px high, images are decoded down to y = 2,400. Scrolling at 2,400 px/s leaves 0.6 s to decode, off the UI thread as before.
- An image **arriving** while its element is far has its size read from its headers (`ImageHeader`) and is laid out at it, not decoded. One that arrives before the first layout is decoded, as nothing knows yet where it goes.
- An image far away for **10 s** loses its pixels and its texture. Its encoded bytes stay, the array `FetchedResources` holds, and it is decoded again as it nears. Nothing is fetched or loaded again.
- **Always decoded:** images of at most 32 KiB of pixels (90 × 90), so icons never flicker; everything inside a transform, which may move it into view without a layout; whatever the last paint drew. Backgrounds go only while the document holds more than 4 MiB of them, ME12's budget.
- **A jump past the margin** (a fragment link, the End key) draws the page at once and the image when it is decoded, a frame or more later. A `display: none` image shown after 10 s does the same.
- **An app's first frame is whole,** as it was: the images near it are waited for once, the others are not decoded.
- An image whose headers are sound and whose data is not is found broken as it nears, and becomes a broken image then.

The boxes near the viewport are walked after a paint, ten times a second at most, using the ink the painter culls with: 0.04 ms (median; 95th percentile 0.10) on Wikipedia's 33,000 boxes, where a paint is 0.13. A store that does not follow its document (`DocumentLoader.Load`: htmlview, the reference pages) decodes everything, as before.

**Tests.** `ImagePixelsTests` (on lavapipe): an image far below is laid out and not decoded, is decoded before it is in view and drawn in the frame that shows it; one long off screen loses its pixels and texture and is there again on the way back, loaded once in all; a jump, an arrival far away, late broken data, a scroller, a transform and icons, a large background, and a frame's image drawn by its host's renderer. `ImageDecoderTests.HeadersGiveTheDecodedSize` compares the headers' size with the decoder's for every test image.

**Measured.** The browser at 40 s (at `653e4d2`, built against ME14's engine and this one, packed as their own versions; one run each, load average 25–37):

| Page | Images before | after | Engine before | after |
|---|---|---|---|---|
| Wikipedia, World War II | 10.9 | 2.4 | 47.7 | 39.2 |
| github.com | 28.1 | 5.7 | 53.9 | 31.5 |
| youtube.com | 4.5 | 4.5 | 38.9 | 38.9 |
| jsfiddle.net | 0.8 | 0.8 | 14.5 | 14.5 |

**Scrolled through** (60,000 px down from 20 s, at 2,400 px/s; dumps at 48 and 65 s, amdgpu's counters every 3 s; MiB):

| Page | Images before | after | VRAM most, before | after | VRAM at the end, before | after |
|---|---|---|---|---|---|---|
| Wikipedia, World War II | 11.0 | 1.6 | 30.6 | 26.6 | 30.6 | 19.7 |
| github.com | 29.0 | 4.4 | 44.6 | 44.6 | 44.6 | 21.0 |

GitHub's images are all met within the 10 s one stays, so its most is unchanged. Frame times while scrolling are within the runs' noise (GitHub's median 21.1 and 28.4 ms in the first 5 s, 4.3 and 3.3 after; Wikipedia's 10.1 and 9.0, 7.5 and 10.4), measured under other builds. Wikipedia scrolled 24,000 px down, left there 12 s and scrolled 15,000 px back up ends in the same frame, byte for byte, its map decoded again on the way. RSS moves by less than the pages' own variation, as before: the freed heap is the GC's to return.

**Left** (Tech-Debt S137): a shown image's pixels are held on the CPU and the GPU both; a frame or a tab not shown keeps what it had decoded; an SVG image's rasters stay.

**For consumers.** A store's `DecodedImage.Rgba` may be empty while its size is known; `ImageStore.Decode` still gives pixels. No public member was removed or changed its signature.

**Gates:** UiReferenceCheck (135 of 135), Html5Lib, Templates with `TemplatesRun`; `Test` passed 3,512 of 3,513, failing Tech-Debt S129's stalled-viewer test (load average 33).

### ME16: style sheets' bytes dropped after the parse (2026-12-24)

**What changed** (`view/FetchedResources.cs`, `DocumentSheets.cs`, `DocumentLoader.cs`, `css/CssStyleSheet.cs`): a document's port kept every sheet's response for the document's life. Now, once every sheet the document names is read, the bytes of the linked and the imported ones go. Not before: a sheet still on its way may import one already read.

**Who could still need them,** and what each gets:
- **A link's `media` changed** (`media="print" onload="this.media='all'"`, a common way to load a sheet late), **a second link** with another `media`, **an import two sheets share:** the parsed sheet, while the document or another reader holds it (`TryGetParsed`). Under another `media` it is copied with its rules' conditions moved (`CssStyleSheet.Under`), selectors and declarations shared. These parsed the text again before.
- **A sheet linked again after it left the document,** once collected: fetched again, through the browser's HTTP cache. It arrives as a new sheet does, and sheets still linked are not read again (`VersionOf` stays what it was). An uncacheable response may differ, as in a browser.
- **A frame's document** naming a sheet of its host's port: its own names, so it is fetched again.
- **A viewport or preference change, ME8's sharing, diagnostics:** nothing; they read the parsed sheet. The browser's constructed sheets keep text of their own, it gives scripts no `cssRules`, and neither it nor os.net reads this port's sheets back. There is no view-source or developer tool on it.

**Tests** (`AsyncResourceTests`): the bytes of a sheet, its import and a print sheet are gone after the first view; the print sheet's `media` changed twice, a nested `@media` of its own, and a second link take the parsed sheet, each location asked for once. A sheet unlinked, collected and linked again is fetched again with its import, both arrive, and the sheet that stayed is the same object.

**Measured.** The browser at 40 s, as for ME15:

| Page | Engine before | after |
|---|---|---|
| youtube.com | 38.9 | 34.8 |
| github.com | 31.5 | 28.3 |
| jsfiddle.net | 14.5 | 14.3 |
| Wikipedia, World War II | 39.2 | 38.9 |

The "Images" subsystem, where the tool files a response, falls by 4.3 MiB on YouTube, 2.6 on GitHub and 0.2 on the other two; the rest of GitHub's change is its rule sets, which vary by run. `CssStyleSheet` grew by two references. No time was measured: nothing was added to a load, and a changed `media` parses less.

**For consumers:** no public member was removed or changed its signature.

**Gates:** UiReferenceCheck (135 of 135), Html5Lib, Templates with `TemplatesRun`; `Test` passed 3,514 of 3,515, failing Tech-Debt S129's stalled-viewer test (load average 33).

### ME17: lavapipe left out where there is a GPU (2026-12-24)

**Where it was loaded:** by the Vulkan loader, in `vkCreateInstance`: it opens every driver whose manifest is installed to list its devices, and keeps those that have one. `Gpu` then picks RADV's, and lavapipe stays mapped for the process's life.

**What changed** (`2-platforms/common/BlazorNative.Platform/SoftwareVulkan.cs`, called by `UiHost.WithDevice`): on Linux the device is made with `VK_LOADER_DRIVERS_DISABLE=*lvp*` in the process's environment, which is taken out again at once, so no child process has it. When that gives no device that draws, it is made again with every driver. Everything else is as it was: a device asked for by name (the tests' and benches' `llvmpipe`), and an environment that chooses drivers itself (`VK_DRIVER_FILES`, `VK_ICD_FILENAMES`, `VK_LOADER_DRIVERS_SELECT` and the like). os.net, Windows and Android are not touched. The loader's variable is the only switch it offers short of loading drivers ourselves; .NET's own `SetEnvironmentVariable` does not reach it on Unix, hence `setenv`.

**Tests.** `SoftwareVulkanTests`: the variable is there while the device is made and gone after, a failure tries every driver, a name goes past it.

**Measured** (headless on the RX 9070 XT, the browser on about:blank at 9 s, ME16's build and this one alternated three times; MiB):

| | Before | After |
|---|---|---|
| RSS | 131.4–131.9 | 128.7–129.3 |
| Private dirty | 42.1–42.2 | 41.5–41.8 |
| `libvulkan_lvp` mapped | yes | no |
| `libLLVM` mapped | yes | yes |

**The 26 MB expected was mostly not lavapipe's.** `libLLVM` (24 MB of RSS, shared file pages) is a library Fedora's RADV itself links, so it is loaded for the GPU's own driver and stays. The review saw both libraries and put them down to lavapipe. Where a GPU's driver does not link LLVM the whole amount should go; none is here to measure. Nothing in this process can unload it.

**The fallback was run:** with `/dev/dri` hidden from htmlview (`bwrap --tmpfs /dev/dri`) it draws on llvmpipe and the startup check says so, as before. The device's time at startup does not move beyond noise (43–47 ms before, 47–65 after, some 5 of them the JIT's for the new code).

**Gates:** `Test` (3,518, all passed), UiReferenceCheck (135 of 135), Html5Lib, Templates with `TemplatesRun`.

**ME15–ME17 together,** at 40 s, engine MiB:

| Page | ME14 | ME17 |
|---|---|---|
| Wikipedia, World War II | 47.7 | 38.9 |
| github.com | 53.9 | 29.0 |
| youtube.com | 38.9 | 34.7 |
| jsfiddle.net | 14.5 | 14.2 |

### ME18: gone drawings' textures (2026-12-26)

The browser's second profile (its `docs/Memory-Plan.md` §10) counted, at the end of a Speedometer 3.1 run, 5,633 live images the renderer still held though their store had released their ids: 5,587 inline svgs and 46 canvases.

**Why.** The renderer retired a live image's texture only once its source said it was not `Registered`, and only the `bn-live:` registry ever says so. An svg's scene and a canvas have none, so their textures, and through them the scene's or canvas's pixels, stayed until the document was replaced. A gone svg's id was not even reported released: `ForgetScenes` emptied it without telling the renderer.

**What changed:**
- **Released is released** (`ImageStore`, `UiRenderer.RetireReleased`): an svg no longer in the document and a `bn-live:` image unregistered release their ids as a canvas and an unused image do, and the renderer retires what it has under a released id, live or not. Its texture and descriptor set go once no frame in flight reads them, a GPU frame once its last read finished. The separate rule for live images (`RetireLive`) is gone, and with it a walk of every live texture at each build.
- **Between the build and the frame** a live image may be released, as a static one may (P29): the frame then leaves it out, and the host's looks for changed or waiting live images pass it by.
- **A page that draws no further frame** frees what its last build retired: `FreeReleased` returned early when nothing new was released.
- **The last frame's images** (`DocumentFrames`): the host's store forgot what it had adopted only while composing, so when a page's last `iframe` went, that document's images stayed until another frame came. It forgets them now whether it composes or not.

**With the stages before it.** ME12's grace period is not for drawings: a scene laid out again is drawn again from its elements, a canvas presents its bitmap, each under a new id. ME15 leaves live images alone. A tab or window not shown is not updated, so its drawings stay as its images do (Tech-Debt S137), and those that come and go before a frame is drawn get no texture. After a lost device the new renderer uploads what is shown.

**Tests.** `LiveImageReleaseTests`, on lavapipe: 24 svgs and 24 canvases shown one after another hold at most four textures and none at the end; the same with frames in flight through a swapchain; a gone svg's pixels are collected; a frame's drawings leave its host's renderer, and all of them with the frame; drawings never drawn, one released between the build and the frame, a renderer made anew, and an unregistered live image. Nine of its ten cases fail without the change. Clean under the Khronos validation layer with synchronization validation.

**Measured.** Speedometer 3.1's default run in the browser (`4eb3580`), headless on the RX 9070 XT, the two engines alternated twice; MiB at the end of the run:

| | ME17's engine and P29 | ME18 |
|---|---|---|
| RSS | 1,024 and 1,004 | 751 and 787 |
| RSS, mean of the run | 629 and 627 | 566 and 576 |
| Video memory (`drm-memory-vram`) | 201 and 201 | 21 |
| Live managed (one dump each) | 211 | 68 |
| GC committed (the same dumps) | 464 | 228 |
| Live textures the renderer holds | 5,640 | the page's own |
| Score | 10.2 and 9.66 (±2.0, ±1.8) | 10.2 and 10.4 (±2.0) |

The score does not move beyond its spread. Never run on os.net's device (Tech-Debt S194).

**For consumers:** no public member was removed or changed its signature.

**Gates:** `Test` (3,537, all passed; a first run at a load average of 9 failed Tech-Debt S129's stalled-viewer test alone), UiReferenceCheck (135 of 135), Templates with `TemplatesRun`; the browser's `Test` (512) and `Sites` against these packages.

### ME19: an update that finds nothing to do allocates nothing (2026-12-27)

The browser's second profile (its `docs/Memory-Plan.md` §10) saw YouTube and jsfiddle allocate 5 to 10 MiB/s with nobody touching them, which regrows what a collection gave back. Most of that is the pages' script and the browser's bindings, its own ME21; this stage takes the engine's part.

**Found** with allocation ticks (`GCAllocationTick`, one for each 100 KiB a heap allocates) over 20 s of a settled page, by the engine's method nearest the allocation:
- **`GridLayout`** made its lists of tracks, items, sizes and placement anew for each grid and each time one was measured. It is what the profile saw on jsfiddle while an advertisement kept laying it out; none of this stage's runs of jsfiddle met that state, so it is measured on a page of its own below.
- **`DocumentSheets.ElementsChanged`,** at every update, joined the texts of each `style` element that has none or several, to compare them with what was read: 0.16 to 0.21 MiB/s on YouTube.
- **`ImageStore.ForgetScenes`,** at every update, made an empty list: `foreach (… in gone ?? [])` makes a `List` where `gone` is one. The mirror's guest did the same at each pass.
- **`CssTokens`** went from 64 tokens to a chunk of 2,048 (80 KB) at the 65th, so a style attribute of that many, set by a script, left 82 KB each time: jsfiddle's editor blinks its cursor that way, 0.27 of its 0.41 MiB/s.

**What changed:**
- **`GridLayout`** works on a `Scratch`, one for each depth of grids in grids, kept across passes: tracks and items are structs in its lists, and the closures and sets of track sizing are gone. A pass that used less than a quarter of what a list holds gives the rest back at the next pass's start (ME6's rule), and nothing in it holds a box, an element or a style between containers. The columns of a grid measured for its min-content and max-content widths are placed once, not twice.
- **A `style` element's texts** are compared with the text read piece by piece, without being joined; one without text is the empty string.
- **The two loops** test for null.
- **The first chunk of tokens** starts at 16 and doubles.
- **The box tree builder's lists** are emptied after a build: a list for a depth the next tree does not reach held the boxes of the last, and a removed part of the document through them. A test here found it; inline layout's workers hold some the same way (Tech-Debt S195).

**Geometry.** 3,000 generated pages of grids in grids (every sizing function, spans, areas, negative lines, dense and column flow, alignments, out-of-flow items) give the same boxes as before, all but 12: in those, a grid has more than 16 items that span tracks, and equal spans were taken in the order an unstable sort left them. They are taken in document order now, and with the old code's sort made stable all 3,000 are equal.

**Tests.** `GridLayoutTests`: ten passes over a page of grids in grids allocate 0 bytes, the scratch holds nothing between passes, and after a grid of 800 items is removed it has room for 64 at most. `FrameTests.AnUpdateThatFindsNothingChangedAllocatesNothing`: 100 updates of a page with an svg, an empty `style` and one of two texts allocate 0 bytes, and a text changed, added or removed there is still seen.

**Measured.** The browser (`4eb3580`), headless, ME18's engine and this one; MiB/s over 20 s:

| Page | Engine before | after | All before | after |
|---|---|---|---|---|
| youtube.com (45 s) | 0.28, 0.29 | 0.00, 0.00 | 5.63, 5.66 | 5.34, 5.39 |
| jsfiddle.net (40 s; before is ME17's engine and P29) | 0.28, 0.29, 0.29 | 0.10, 0.07 | 0.41, 0.39, 0.42 | 0.19, 0.21 |
| 60 grids in a grid, a bar beside them resized by script each frame | 37.07 | 0.35 | 37.14 | 0.41 |

The last page's 96 collections in 20 s became 3. What the engine still allocates on the last two is the parse of the `style` a script sets, a parser and its tokens each time.

**What is left** on YouTube is script's and the bindings'. RSS was not compared: a slower climb is lost in what two loads of these pages differ by, and the browser's own half is the larger one.

**For consumers:** no public member was removed or changed its signature. The path is managed code only, so os.net's device has nothing of its own to check.

**Gates:** `Test` (3,540, all passed; a run before it, at a load average of 10, failed Tech-Debt S129's stalled-viewer test alone), UiReferenceCheck (135 of 135), Templates with `TemplatesRun`; the browser's `Sites` against these packages. The browser's `Test` failed one of its 512 in each of three whole runs, tests its register knows as intermittent: B6's twice (`Closed` expected, `Ended` found), W20's timer order once; both passed five runs alone. B6's is not this change's: with both engines run at once on the same two cores it failed 9 of 40 runs with the engine before ME18 and 6 of 40 with this one.
