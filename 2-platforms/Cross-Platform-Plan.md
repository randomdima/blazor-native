# Blazor Native — UI apps across platforms (Cross-Platform Plan)

Run the UI engine's apps (Razor components or the direct DOM API, drawn by our Vulkan renderer) on os.net, Linux and Windows from one codebase. .NET talks to the UI directly, with no JavaScript, WebView or browser between them.

This plan applies os.net's OS-Plan.md principle 9 and §3.14 (D64) to the UI, where it was written: everything above the platform layer is portable .NET. X0 also closed os.net's Tech-Debt L1–L4 that concerned the UI.

**Status (2026-12-17):** X0–X3 built (§9). X4 in part: the window frame, HiDPI on Wayland and the display path, and the system clipboard on Wayland (since 2026-12-17, §9; Windows' written, never run); not X11's clipboard (Tech-Debt W5, W21) nor the other platforms' ratios (W4). X5 not started. Since 2026-11-29 the scope is this machine's Wayland session (§9): Wayland runs here, Win32 and X11 have never run (W1, W20), Android has run by hand on two phones (W22). Since 2026-12-04 a headless platform runs apps with no window, for tests and gates (§9).

## 1. Problem: what exists, and what is missing

### 1.1 The direct path already exists

In Blazor every render batch and every event crosses a boundary into JavaScript:

| Blazor model | Where the boundary is |
|---|---|
| Server | the network (SignalR) |
| WebAssembly | JS marshalling |
| Hybrid | IPC to a WebView |

Here a click is one synchronous chain of C# calls on the UI thread:

`Interaction` → the listener `DomRenderer` attached → `Renderer.DispatchEventAsync` → the handler → Razor's diff → `DomRenderer.Apply` → `BlazorNative.Dom` (`3-framework/components/BlazorNative.Components/DomRenderer.cs`).

There is no serialization and no second process or runtime. Measured in the guest (os.net's System-UI-Plan U5.6, uidemo): input to presented has a median of about 6 ms, and the first render takes 27 ms.

### 1.2 The engine is already portable

- `BlazorNative` (DOM, CSS, style, layout, paint), `BlazorNative.Text` (own fonts, shaping and line breaking) and `BlazorNative.Components` have no os.net dependency.
- The tests (`BlazorNative.Tests`) run them on stock .NET, rendering through `UiOffscreen` on host Vulkan (`common/tests/BlazorNative.Tests/engine/RenderTests.cs`).
- The renderer is Vortice.Vulkan over the system loader, and its shaders are SPIR-V. Both are the same on every OS.

### 1.3 The edges are os.net's

Three things tie a running app to the guest:

- **Presentation:** `UiScreen` → `ScreenPresenter.TryCreate` (`1-engine/vulkan/BlazorNative.Vulkan/glue/Presentation.cs`) makes a `VK_KHR_display` plane surface. On a desktop the compositor or window manager owns the display.
  - Only surface creation, and who chooses the swapchain's extent, are display-specific.
  - The swapchain, frames in flight and the present logic are generic.
- **Input:** `UiInput` (`3-framework/common/BlazorNative.App/Hosting.cs`) reads `OsNet.Devices.IInput`. Off os.net it opens nothing (the `FileNotFoundException` path), so a window would ignore input.
- **Stop:** `UiStop` reads `OsNet.Runtime.App.Current.Stopping`, and gets none off os.net.

### 1.4 What Blazor apps use JS interop for has no reachable replacement

The engine can already do most of it:

- `Interaction.Focus(element, visible)`;
- `Interaction.ScrollIntoView(element, start)`;
- `LayoutEngine.BoxOf(element)` (in layout units of 1/64 px, unscrolled; `ScrollState.Offset` gives the scrolls);
- `FormControl`'s value and selection.

None of it is reachable from a component. `Interaction` belongs to the host's `UiInput`, and a component only has `ElementReference`s. Only `DomRenderer.ElementOf` maps one to an element, and components cannot reach the renderer. The stock `ElementReference.FocusAsync()` goes through `IJSRuntime`, which does not exist here.

### 1.5 Smaller gaps

- **Fonts:** `UiHost.DefaultFonts` is `fonts/` beside the app (on os.net too, since the split: `/disk/apps/fonts`). The repo vendors Liberation in `1-engine/text/fonts`.
- **Clipboard:** `Interaction.Clipboard` was a process-wide string (Interaction-Plan §4.7); since X4 (2026-12-17, §9) it is a seam the platform fills.
- **HiDPI:** the engine had no device pixel ratio: one CSS px was one device pixel. Since 2026-12-01 it draws at one ([HiDPI-Plan.md](../common/HiDPI-Plan.md), Design.md §3.6), Wayland and the display path report theirs, and Windows, X11 and Android still report 1 (§9, Tech-Debt W4).

### 1.6 The machines

- **This Linux host:**
  - a Wayland session (`WAYLAND_DISPLAY` set, no `DISPLAY`);
  - RADV with `VK_KHR_wayland_surface`;
  - `libwayland-client` and `libxkbcommon` installed;
  - no SDL or GLFW, and no Wayland protocol XML;
  - the .NET 11 SDK with `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 11.0.0.
- **Windows:** there is no Windows machine in reach yet (§7).

## 2. Goal and success criteria

- **One app, three platforms.** `4-apps/uidemo/UiDemo`, unchanged, runs on:
  - os.net, full screen as today;
  - Linux, in a Wayland window;
  - Windows, in a Win32 window.

  Every tab behaves the same: pointer, wheel, keys with repeat, Tab focus, typing, scrolling, animations, dialogs and toasts.
- **No JS-shaped layer.** Components reach the engine through a typed C# API (focus, scroll, measure, selection, clipboard, frame callbacks, the window), called synchronously on the UI thread. A component that uses it runs unchanged on all three platforms.
- **Desktop behaviour on Linux and Windows:**
  - resize re-lays out;
  - close stops the app cleanly;
  - the cursor follows CSS `cursor`;
  - the window has a title and an app identity;
  - an idle window draws nothing and uses no CPU.

  Later stages add HiDPI, the system clipboard and decorations where the platform does not draw them.
- **os.net is unchanged.** It runs the same `UiHost` loop, and the Venus suite passes as before.
- **Performance:**
  - on Linux and Windows, input to presented and the frame cost stay within the guest's U3 budgets for the kind of change (paint-only ≤ 2 ms, layout ≤ 8 ms on the UI thread);
  - first frame and memory are measured on each platform, and reported against a WebView-based app where one can be measured (§7).
- **Any engine app benefits.** `htmlview`, `razortasks`, `razorsettings` and later the desktop run on each platform without platform code of their own.

## 3. Options considered

### 3.1 Platform layers

- **A. A thin platform layer of our own per OS (recommended).**
  - **os.net:** today's code, moved behind the seam.
  - **Linux:** a Wayland client over `libwayland-client` and `libxkbcommon` by P/Invoke (both MIT, both installed), with `VK_KHR_wayland_surface`.
  - **Windows:** user32 by P/Invoke, with `VK_KHR_win32_surface`. `vulkan-1.dll` ships with GPU drivers.
  - For:
    - no new dependency anywhere;
    - the loop, threading and input timing are ours on every OS;
    - the stack stays .NET down to the OS's own interfaces, which fits the project's own-stack rule (Design.md: Vulkan only, own text stack).
  - Against:
    - two new platform layers to write and keep up;
    - on Wayland, client-side key repeat and decorations where the compositor draws none (GNOME).
- **B. SDL3 for Linux and Windows.**
  - For:
    - one layer for both, including key repeat, HiDPI, clipboard, cursors, IME and decorations;
    - zlib-licensed.
  - Against:
    - a native library to ship and keep current;
    - not installed here, so it needs a third-party download, which needs the user's approval;
    - its event loop and threading to fit into `UiHost`;
    - os.net still needs its own layer, so the seam is needed anyway.
- **C. GLFW.** Smaller than SDL3, with weaker text input and IME and the same installation question. No advantage over B.
- **D. X11 on Linux.** Legacy here (no `DISPLAY`), with no modern HiDPI or input. Ruled out.

**Recommendation: A.** The renderer and engine are already ours, and the platform layers are the thin part: window, surface, input and loop. B stays available behind the same seam if a further OS (macOS) arrives before there is time to write a layer for it.

### 3.2 Replacing JS interop for components

**Superseded (2026-12-03) by [Hosting-Model-Plan.md](../common/Hosting-Model-Plan.md) §3.1:** components use Blazor's API and HTML and CSS only, so they also run in a browser; the typed API below stays, for startup and DI code and the C# DOM API.

- **A. A typed engine API for components (recommended).** An injectable service, per renderer and page, works on the element behind an `ElementReference`:
  - focus, scroll into view, measure;
  - a control's value and selection;
  - the clipboard;
  - a callback before the next frame (the `requestAnimationFrame` equivalent);
  - the window (title, size, close).

  It is synchronous, typed and allocation-aware, with no names or JSON. This is the "no JS-shaped layer" goal.
- **B. An `IJSRuntime` that maps Blazor's own interop calls to the engine.** Stock calls such as `ElementReference.FocusAsync()` would then work unchanged.
  - For: existing component code runs as it is.
  - Against:
    - it keeps the string-named, JSON-shaped interface the goal is to drop;
    - it is coupled to Blazor's internal identifiers, which change between releases.
- **Recommendation: A**, with B as a later, small compatibility shim limited to Blazor's built-in calls (focus first) if real component code needs it. Arbitrary JS interop calls are a non-goal: there is no script.

### 3.3 Where the platform layers live

- **Recommended:** the seam in `BlazorNative.App`, and each desktop platform in an assembly of its own, loaded only on its OS. That way os.net's disk image (Makefile `DISK_UI_DLLS`) carries neither, and each OS's P/Invokes stay out of the others' load.
- **Alternative:** all platforms in `BlazorNative.App`, guarded by runtime checks. Fewer projects, but every image carries every platform.

## 4. Key design decisions and constraints

- **One loop, three platforms.** `UiHost`'s loop (wait → input → `BeforeFrame` → `Render` → present) stays as it is. The platform supplies:
  - the Vulkan instance and device extensions, and the surface;
  - the swapchain extent (the display's mode, or the window's size);
  - a wait for input with a timeout, delivering input to `Interaction`;
  - the cursor image;
  - the stop token;
  - the clipboard;
  - the window's title and size.

  `RazorHost.Run` and `UiHost.Run` keep their signatures, and apps do not change.
- **The platform is chosen at startup:** os.net when its kernel sets the AppContext data `OsNet.System` (§9), else Windows, else Android, else Wayland when `WAYLAND_DISPLAY` is set, else X11 when `DISPLAY` is; `BLAZOR_NATIVE_PLATFORM` names one instead (`Headless`: no window, §9, 2026-12-04). Anything else gets a clear "no display" exit.
- **`ScreenPresenter` splits** into surface creation (per platform) and the swapchain logic (shared).
- **One UI thread.** Window creation, platform events, Razor's dispatcher, the engine and presentation all stay on it, as today. No platform callback runs app code on another thread.
- **Input goes straight to `Interaction`,** whose API is already platform-neutral (`PointerMove`/`Down`/`Up`/`Leave`, `Wheel`, `KeyDown(key, modifiers, text)`, `KeyUp`). Each platform translates its keys to `UiKey`, modifiers and UTF-32 text. Coalescing of moves stays as `UiInput` does it today.
  - **One key rule for every platform** (`IUiInputSink.Key`, decided in Review-Plan Q7, 2026-12-03): every key the system gives the app is delivered, down and up; one that has no name and types nothing (Shift, F1) as `UiKey.Other` with text 0. Keys the system keeps (Android's Back and volume) are not delivered. Before, Win32 delivered only the up of such a key and Android neither.
- **The engine API for components (§3.2):**
  - **Synchronous on the UI thread.** Measuring first brings layout up to date (`DocumentView.EnsureLayout` exists for this). Results are in CSS px and viewport-relative, as `getBoundingClientRect` is, so scroll offsets are applied once, in one place.
  - **Disconnected or removed elements** give a defined empty result, not an exception.
  - **It reaches `Interaction` through the page, not a static,** so several documents in a process (the desktop's panels later, Panels-Plan) stay separate.
- **Resize coalesces:** the newest size is laid out once, at the next frame. Every layout is whole today (S51).
- **Frame pacing:**
  - frames are still drawn only on change;
  - presenting must never block the UI thread while a window is hidden, minimised or zero-sized;
  - the mechanism per platform (FIFO, MAILBOX, frame callbacks) is chosen by measurement.
- **Fonts** come from beside the app first (copied from `1-engine/text/fonts` at build), so every platform renders the same. System fonts are the last fallback for characters the app's lack (§7, fonts).
- **Platform gotchas to handle:**
  - **Wayland:**
    - requests through `wl_proxy_marshal_array_flags` (the per-request helpers are `static inline`, not exported);
    - `wl_interface` tables for xdg-shell and other non-core protocols built in native memory;
    - listeners as `UnmanagedCallersOnly` tables;
    - answering `xdg_wm_base.ping`;
    - client-side key repeat from `repeat_info`;
    - keymaps through xkbcommon (dead keys through its compose tables).
  - **Windows:**
    - per-monitor DPI awareness declared, or Windows stretches the window;
    - `WM_CHAR` gives UTF-16, so surrogate pairs are joined;
    - AltGr arrives as Ctrl+Alt;
    - `WM_MOUSEWHEEL` positions are in screen coordinates;
    - pointer capture while a button is down;
    - `TrackMouseEvent` for leave;
    - the modal size-move loop stops the message loop while the window is dragged, so frames must still come during it;
    - a minimised window has a zero extent and takes no swapchain.
- **Licences:**
  - libwayland and xkbcommon are MIT;
  - user32 and the Vulkan loader are the OS's and drivers';
  - SDL3, if ever used, is zlib.

  All are unconditional (licence rule). Protocol definitions are written from the published protocols, or vendored only with approval.
- **Shipping:** apps are framework-dependent on `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`, as today. Self-contained or trimmed builds are a later decision (§7).

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| X0 | The platform seam in `BlazorNative.App`; os.net's platform as today's code behind it; surface creation split from the swapchain; platform choice at startup | Venus suite and the tests pass unchanged; on the Linux host uidemo exits with "no display" instead of failing inside Vulkan |
| X1 | Linux: the Wayland window and surface (registry, compositor, xdg-shell toplevel, title and app id, configure and resize, close and SIGINT/SIGTERM as the stop, pacing) and its input (pointer with high-resolution wheel, keyboard through xkbcommon with client repeat, cursor shapes) | uidemo runs in a window on this host, all tabs usable; its first frame read back equals the offscreen render at that size; unit tests for key translation from a fixed keymap; idle window presents nothing |
| X2 | Windows: the Win32 window and surface, its message loop as the timed wait, input (mouse, wheel, keys and text), cursor, DPI awareness, resizing including during a drag | uidemo runs in a window on Windows, all tabs usable, resize live; unit tests for the key and text translation (surrogates, AltGr); close stops it cleanly |
| X3 | The engine API for components (§3.2 A): focus, scroll into view, measure, control value and selection, clipboard, next-frame callback, window; uidemo uses it where it now has workarounds | Tests on stock .NET: each call against known layouts, including scrolled containers and removed elements; one component runs unchanged on all three platforms |
| X4 | Desktop integration: the system clipboard on Linux and Windows; HiDPI (a device pixel ratio in the engine: layout in CSS px, paint and glyphs at device px; Wayland fractional scale, Windows per-monitor DPI); Wayland decorations, server-side where offered, else drawn by the engine with move and resize | Copy and paste with other apps on both OSes; sharp text at 150 % and 200 %; on GNOME and on a compositor with server decorations, a window that moves, resizes and closes |
| X5 | Results: a one-command run per platform; the other engine apps on Linux and Windows; measurements | First frame, input to presented, frame cost, idle CPU and memory on each platform, against the guest's numbers and, where possible, a WebView app with the same components; this plan's results; follow-ups decided with the user |

- **X1 alone** makes uidemo run natively here. X1 and X2 can proceed in either order after X0.
- **X3** depends only on X0, and can run beside them.

**Performance follow-up, out of this plan but decided at X5:**
- S51 (incremental layout);
- partial repaint, splicing display-list partitions (DocumentView's remark);
- partial instance rebuilds.

The bridge is gone. On large pages, the engine's whole-page stages are what a browser still does better.

## 6. Risks and failure modes

- **The seam regresses os.net.** Mitigation: X0 is a pure move, proven by the unchanged Venus suite before any platform code lands.
- **A blocked present freezes the UI thread,** and with it Razor's dispatcher (hidden Wayland windows under FIFO, minimised Windows windows). Mitigation: pacing chosen and tested per platform in X1 and X2, by hiding, covering and minimising.
- **Windows' modal size-move loop.** Without handling, the page freezes while the window is dragged. Mitigation: frames driven from inside it, tested in X2.
- **No Windows machine.** X2 cannot be proven here. Mitigation:
  - the key and text translation is unit-tested on Linux;
  - the run itself needs a Windows machine or VM, or Wine, whose Vulkan forwards to the host's (§7).
- **HiDPI is engine work** (a device pixel ratio through layout, paint and glyph rasterization), the largest item here. Until X4, scaled displays show soft text. Planned on its own in [HiDPI-Plan.md](../common/HiDPI-Plan.md), and done there for Wayland and the display path (2026-12-01): the ratio is zoom at style, so layout runs in device px rather than CSS px as X4's row first had it.
- **GNOME has no server-side decorations,** so its window is bare until X4.
- **Interactive resize cost.** Whole layout per frame (S51) may stutter on large pages. Measured in X1 and X2.
- **Keyboard edge cases:**
  - dead keys and compose;
  - layouts with several groups;
  - IME (`text-input-v3` on Wayland, `WM_IME_*` on Windows), which is out of scope until asked.
- **Testing without a person.** Wayland has no standard input injection, and Windows' `SendInput` needs a desktop session. Automated input proof needs a headless compositor with virtual-input protocols, or a Windows runner, which is third-party software or infrastructure. Until approved, input proof is manual, plus unit tests of the translation.
- **Expectations of Blazor compatibility.** This runs Razor components on our engine. Component libraries built on JS interop, or on CSS the engine lacks (grid, tables, `<select>`, pseudo-elements; Tech-Debt E1–E8), do not run. That gap is engine and CSS work, tracked apart from this plan.
- **API drift between the engine API and Blazor's.** Mitigation: names and shapes follow the DOM's own (focus, `scrollIntoView`, `getBoundingClientRect`) where they fit, so web developers recognise them.

## 7. Open decisions

- **Assemblies:** decided in X0 (§9): one per platform (§3.3), `BlazorNative.Platform.<name>`.
- **Wayland protocol tables:** decided in X1 (§9): hand-written from the published protocols for the few interfaces needed, not generated from vendored XML.
- **Windows testing:** a Windows machine, a VM, or Wine on this host (needs installation, so approval), and whether a Windows CI runner is wanted.
- **The engine API's shape:** decided in X3 (§9): extension methods on `ElementReference` and an injected `UiWindow`, reading live.
- **The `IJSRuntime` shim** (§3.2 B): decided in X3 (§9): Blazor's `FocusAsync` only.
- **Frame pacing per platform,** by measurement. Wayland's decided in Performance-Plan.md P8 (§8 there): MAILBOX, paced by frame callbacks with a fallback.
- **Fonts:** vendored only, or system fonts as a fallback for missing glyphs (fontconfig on Linux, the system font directory on Windows). Decided in Hosting-Model-Plan HM7 (2026-12-03): system fonts are the last fallback, after a style's families and the vendored faces; on Linux the directories fontconfig's configuration names, read in managed code by the text slice (`SystemFonts`), which the UI host turns on (`UiHost.LoadText`). Windows' font directory is not read yet (Tech-Debt E6).
- **How a run is started:** decided in X1 (§9): `dotnet run` (`dotnet run --project 4-apps/uidemo/UiDemo -c Release`; the `make window` that wrapped it went in Tooling-Plan T4).
- **Shipping beyond the repo:** framework-dependent, self-contained, single-file, or trimmed/NativeAOT (Razor's reflection needs care). After X5. Since 2026-12-01 the SDK's standalone project publishes NativeAOT (§9).
- **The WebView comparison in X5:** which app and host (Blazor Hybrid or a browser), and whether it needs software the user approves.
- **macOS:** Vulkan only through a portability layer (MoltenVK or KosmicKrisp), which tests the "Vulkan only" rule; decided after X5.

## 8. Test intentions

- **Unchanged guest:** the Venus suite and the tests pass after every stage.
- **Rendering parity:** a page's first frame in a window equals its offscreen render at the same size, on each platform.
- **Lifecycle:**
  - closing the window, SIGINT/SIGTERM on Linux and `WM_CLOSE`/Ctrl+C on Windows stop the loop;
  - the report lines print, and the process exits 0;
  - no display gives a clear exit code and message.
- **Input translation (unit tests, stock .NET):**
  - from fixed keymaps and message sequences, keys give the expected `UiKey`, modifiers and text, including shifted, AltGr, dead-key and surrogate-pair cases;
  - Wayland repeat follows `repeat_info`;
  - wheel deltas give notches.
- **Engine API (tests on stock .NET):**
  - focus moves and fires focus and blur;
  - scroll into view works through nested scrollers;
  - measures are viewport-relative after scrolling and correct after a pending change;
  - removed elements give empty results;
  - selection reads and sets;
  - the next-frame callback runs once per frame.
- **Resize:** a burst of size changes gives one layout per frame at the newest size.
- **Idle:** an unchanged page presents no frames, and the process waits in the platform's wait.
- **Measured, per platform:**
  - first frame;
  - input to presented;
  - frame cost by kind of change;
  - allocation per frame;
  - idle CPU;
  - memory after a minute of use.

## 9. Progress

**2026-11-29: X0, X1 and X2 built.**

- **The seam:** `2-platforms/common/BlazorNative.Platform`, with the platforms in `BlazorNative.Platform.OsNet`, `.Wayland` and `.Win32`.
  - `UiHost.OpenPlatform` chooses among them. os.net is recognised by the AppContext data `OsNet.System`, which its kernel sets, because its framework is linux-x64's.
  - os.net's platform is constructed directly: os.net's reflection cannot construct a type it found by name (Tech-Debt L9). The desktop platforms are loaded by name, so os.net's disk carries neither.
  - Since the split into Blazor Native (2026-11-29), os.net fixed L9 and every platform is found by name; os.net's platform ships with os.net (`BlazorNative.Platform.OsNet`).
  - `UiSurface` in `BlazorNative.Vulkan` holds what differs between the platforms: the instance extensions and the surface creation. The swapchain is shared, and takes its extent from the window when the surface leaves it open.
- **The open decisions taken:**
  - one assembly per platform (§3.3);
  - the Wayland protocol tables hand-written from the published protocols (xdg-shell, cursor-shape-v1, xdg-decoration);
  - a run starts with `make window APP=… ARGS=…`, which is `dotnet run`.
- **Tech-Debt:** X0 closed L2 and L3, and narrowed L1 and L4. What the stages left open is in §9 (W1–W13).
- **Proven on this host (GNOME-like compositor, RADV):**
  - uidemo and htmlview run in a Wayland window;
  - htmlview's first frame read back from the swapchain equals its off-screen render, byte for byte;
  - an idle page presents nothing;
  - UiTests cover the input path through the seam, and the Wayland and Win32 key, text, button and cursor translations.
- **Not yet proven:**
  - input on Wayland by a person;
  - everything on Windows (W1).

  Every other check is pending: HiDPI and the clipboard are X4; measurements are X5.

**2026-11-29: X4's decorations built.**

- **Who draws the frame:** the platform says whether the system draws one (`UiPlatform.DrawsNoFrame`). Wayland asks for server-side decorations through xdg-decoration and draws none only where the compositor declines or does not offer them (GNOME). Win32's frame is the system's, and os.net has none, being full screen.
- **The frame the app draws:** `UiWindowFrame` in `BlazorNative.App`. It is portable: a document of its own, with Adwaita's colours, laid out by the engine, and drawn under the page.
  - **Rendering:** the renderer takes the frame as a second display list, and a push-constant origin places the page inside it. The shaders work in each list's coordinates.
  - **Input:** the frame is the input sink. It keeps the title bar, buttons and edges, and passes the rest to the page, moved to the page's coordinates. A press in the page keeps the pointer for the page until it is released.
  - **Shadow and resizing:** a floating window has a 14 px shadow outside its geometry, which is where its edges are grabbed. This needs a premultiplied-alpha swapchain; where there is none, the edges are grabbed inside the window instead.
  - **Window controls through the seam:** move, resize, minimise, maximise, the window menu, the geometry and the minimum size. On Wayland these are `xdg_toplevel` and `xdg_surface` requests, named by the press's serial.
- **Proven:**
  - htmlview and uidemo run in the frame on this host;
  - the frame read back from the swapchain shows the title, buttons and outline;
  - unit tests cover the layout (floating and maximised), page input in page coordinates, move, double-click maximise, the window menu, the edges and corners, and the three buttons.
- **Not yet proven:** the frame by hand on a compositor (W3).
- **Tech-Debt:** W3 now tracks that check. W14–W17 hold the frame's approximations and an engine flex bug the frame found.

**2026-11-29: shipping and the startup check.**

- **Shipping:** `make release APP=…` builds one framework-dependent zip for Linux and Windows. It has no debug symbols, includes the app's README and the fonts' licence, and is named by date and commit. This answers §7's shipping question for now; self-contained and NativeAOT builds stay open. Since Performance-Plan.md P9 (2026-11-30) a release is for one RID with ReadyToRun (`RID=linux-x64` by default, `<app>-<date>-<commit>-<rid>.zip`), which opens UiDemo's window in less than half the time; `RID=any` still makes the one IL zip for Linux and Windows, since a ReadyToRun image fails to load on another OS.
- **The startup check:** `UiSystemCheck` runs before a desktop app opens its window, and os.net skips it. It checks:
  - the platform's own needs (`UiPlatform.Check`): on Wayland, the session's socket, `libwayland-client` and `libxkbcommon`;
  - the fonts;
  - Vulkan (`VulkanSupport.Probe`): the loader and its version, the surface's instance extensions, and a GPU with Vulkan 1.1 (1.3 before Android 10 support, below), a graphics queue, and a swapchain. The surface's extensions come from the drivers, so with no GPU found only the driver is reported missing (Tech-Debt S78, closed 2026-12-01).

  What is missing is printed with how to get it: the install command for the Linux distribution, read from /etc/os-release (Fedora, Debian and Ubuntu, Arch, openSUSE), or the GPU maker's driver on Windows. A software-only GPU is a warning. `BLAZOR_NATIVE_CHECK=1` prints everything found as well.

  Since 2026-12-01 (Tech-Debt W19, closed):
  - **Three more systems:** Fedora Atomic (an ostree boot, `/run/ostree-booted`, outside a container) is told to install in a toolbox or layer with `rpm-ostree install`, then reboot or `--apply-live`; NixOS (`ID=nixos`) gets nixpkgs' attribute names, `programs.nix-ld.libraries` or `LD_LIBRARY_PATH` for libraries and `hardware.graphics.enable` for the driver; a Flatpak (`/.flatpak-info`) is told its manifest's permissions (`--socket=wayland`, `--device=dri`) and runtime (`org.freedesktop.Platform`, its GL extension), never a package manager. A toolbox or distrobox on an Atomic host keeps its own family (its `dnf`), and another ostree system is unknown. The detection reads marker files through a predicate (`LinuxPackages.FamilyOf(osRelease, exists)`), so the tests fake them.
  - **Failures after the check** are printed in its form, with a fix: a window the compositor refuses (the platform's `UiPlatform.OpenFix`; Wayland's names the session's socket, the Flatpak socket, or a compositor with xdg-shell), a device that fails to be made (`UiSystemCheck.DeviceFailure`: the driver's fix, or memory's), and a swapchain the queue cannot present to. os.net still gets no fixes. Only Wayland names a window's fix; X11 and Win32 are kept, not extended.
  - **Proven** on this machine: UiDemo and htmlview open their windows as before; with `WAYLAND_DISPLAY` naming an empty file, UiDemo prints `missing: a window: no display: cannot connect to the Wayland display …; to fix, run the app from a terminal of the desktop session, …` and exits with 3, and htmlview prints it as a warning and draws off screen. A device failing after the check, Fedora Atomic, NixOS and Flatpak are covered by unit tests only: none was run.
- **macOS, a future possibility.** It is not started; these findings are kept for when it is:
  - **The window:** a Cocoa platform through the Objective-C runtime (`objc_msgSend` by P/Invoke): an `NSWindow` whose content view is backed by a `CAMetalLayer`. The system draws the frame, so `UiWindowFrame` is not needed.
  - **Vulkan:** through MoltenVK (Apache-2.0), either installed system-wide (LunarG's Vulkan SDK, or Homebrew's `molten-vk` and `vulkan-loader`, which are in `/opt/homebrew/lib` on Apple Silicon and must be searched explicitly) or bundled with the app. The plan is to use the system's if found, else the bundled one.
  - **Vortice 3.4 already has what it needs:** `vkCreateMetalSurfaceEXT`, the `EnumeratePortabilityKHR` instance flag, and the macOS library names (`libvulkan.1.dylib`, `libMoltenVK.dylib`). The device must also enable `VK_KHR_portability_subset`.
  - **A gotcha:** `vkInitialize` succeeds for a library that is not there, so the loader must be probed first, as `VulkanSupport` does.
  - **Testing** needs a Mac, as Windows needs a Windows machine.

**2026-11-29: X11.**

- **The platform:** `BlazorNative.Platform.X11`, through libxcb alone. The window manager draws the frame, and Vulkan presents through `VK_KHR_xcb_surface`.
  - **Keys:** read through the core keyboard mapping, so no XKB extension or `libxkbcommon-x11` is needed. The mapping gives two levels per group; the second layout (state bits 13-14) and AltGr's level 3 are handled. `libxkbcommon` only turns keysyms into text.
  - **Auto-repeat:** the server's repeat (a release and a press at the same time) is folded into repeated presses.
  - **Cursors:** from the core cursor font.
  - **Close:** `WM_DELETE_WINDOW`.
- **The keysym table** (keys and text) moved into the seam assembly (`Keysyms`), where Wayland and X11 share it.
- **The platform choice on Linux:** Wayland when `WAYLAND_DISPLAY` is set, else X11 when `DISPLAY` is set. `BLAZOR_NATIVE_PLATFORM` names one instead, so X11 can be tried under a Wayland session's XWayland.
- **The startup check** adds libxcb and whether the X server can be reached.
- **Proven:**
  - libxcb loads, and the check runs;
  - an unreachable server is reported with its fix;
  - unit tests cover the key rules (groups, levels, Caps Lock, Num Lock), the buttons, the modifiers and the cursors.
- **Not proven:** a window. This sandbox has no X server (no Xwayland or Xvfb), so X11 is tested by hand (W20).

**2026-11-29: Android, minimal.**

- **One APK per app:** `make android APP=UiDemo` packs the app's project into `build/release/<app>-<date>-<commit>.apk` (`net.blazornative.<app>`), through `4-apps/android/AndroidHost`: an activity that shows the app full screen and runs its entry point on a thread of its own. The app's project is unchanged; on Android it is a library on the Razor packages, since Android has no Microsoft.AspNetCore.App.
  - **Size: 3.6 MB** (arm64), NativeAOT since 2026-11-29: one 6.7 MB library (2.9 MB compressed) of only the code the app uses, with no runtime, JIT or IL beside it, and nothing compiled while the app runs. The fonts are the other 0.6 MB.
    - **Fonts per app:** the app's project names the faces it uses in `BlazorNativeFonts` (uidemo: no italics, −0.43 MB); without it, all are packed. A missing italic falls back to the upright face.
    - **Release switches,** overridable per build: `InvariantGlobalization` (−0.09 MB; formats are the invariant culture's, whatever the phone's language) and `StackTraceSupport` off (−0.25 MB; a crash in the log shows addresses, not method names). `OptimizationPreference=Size` was measured at −0.03 MB for slower code, and is not used.
    - Before that, CoreCLR made it 11.2 MB: the runtime and JIT (3.5 MB), ReadyToRun code for every assembly (4.0 MB) and their IL (1.8 MB). Without ReadyToRun it was 7.2 MB, but then the app compiled as it ran, 0.6–0.8 s of JIT at first.
    - **Trimmed whole:** the host makes the Android platform itself (`UiHost.PlatformFactory`) and turns off the feature switch `BlazorNative.App.FindsPlatform`, so the search by name, os.net's platform and the desktop platforms are trimmed away. The app's assembly is rooted whole, as the host loads it by name.
    - **Trim warnings** fail the build one by one, except Microsoft.AspNetCore.Components', which reads component types back through `GetType()`. That is safe while every component is made through an annotated generic (`OpenComponent<T>`, `DomRenderer.AddComponentAsync<T>`), so its warnings are folded into one summary and silenced.
    - **Proven** on the desktop: uidemo published NativeAOT for linux-x64 the same way renders, presents (first frame 59 ms after the process started) and answers clicks, bindings, tabs and typing.
  - **A runner first:** one APK that ran any app's release zip, with nothing per app, was built and dropped the same day. It had to carry the whole class library untrimmed, 74 MB with arm64 and x86_64, and Google Play does not take an APK that runs downloaded code.
- **The platform:** `BlazorNative.Platform.Android`, a `SurfaceView` presented through `VK_KHR_android_surface` (`ANativeWindow` from libandroid). Its buffer is in CSS pixels, scaled up by the compositor until the engine has a device pixel ratio (W4). `TouchGestures`, in the seam, turns one finger into the mouse: a tap clicks, a drag scrolls.
- **Engine changes:**
  - the renderer draws in `R8G8B8A8` on Android, which its compatibility definition requires of swapchains (`B8G8R8A8` elsewhere);
  - the swapchain falls back to `INHERIT` composite alpha;
  - `UiHost.AppDirectory`: the fonts are assets, copied to the app's files directory, not beside the app.
- **Tools:** the `android` workload (user-local, in `~/.dotnet`) and the Android SDK, in dev-toolbox.

**2026-11-29: Android 10, and Vulkan 1.1 as the floor.**

- **Why:** the APK asked for Android 11 (API 30), so Android 10 refused to install it ("There was a problem parsing the package"). Below that sat the renderer's Vulkan 1.3, which Android 10 phones' drivers rarely have (1.1 is what they ship).
- **The rule:** Vulkan 1.1 is the floor the renderer must draw on; anything newer is used where the device has it and it is worth having. Older devices are a lower priority than os.net and current systems: a fallback goes in only when it costs little code and changes nothing for them.
- **What changed:** the renderer used only two 1.3 features, both for convenience rather than speed. `Gpu.Vulkan13` says whether the device has them, and the renderer chooses at startup:
  - **Dynamic rendering**, else one `VkRenderPass` (one colour attachment, cleared and stored) with a framebuffer per frame (per target image view since Performance-Plan.md P1). A tiling GPU gets the same load and store either way. os.net's front end has no render passes (S38), so its path had to stay.
  - **synchronization2**, else `vkCmdPipelineBarrier` with the stages and accesses widened to 1.1's (`Barriers`).
  - The UI's shaders are compiled for Vulkan 1.1 (SPIR-V 1.3; `ShadersTargetEnv`); the samples' stay at 1.2 and need 1.3.
  - The startup check asks for 1.1.
- **On 1.3 nothing changed** but the shaders' SPIR-V version. A test draws every reference page through both paths on lavapipe and requires the same pixels, and the validation layer reports nothing on either.
- **The APK** asks for Android 10 (API 29). Its three Android 11 calls are guarded: the display (the window manager's instead), the insets (the system window's and the cutout's), and the refresh-rate request (none: the system's rate stays).
- **Not proven:** a phone with Android 10 or Vulkan 1.1 (W22).
- **Proven:** the APK builds; unit tests cover the touch rules; the desktop runs as before.
- **Not proven:** a run. There is no emulator or phone here (W22).

**2026-11-29: scope narrowed to this machine.** The user put Windows, X11 and Android out of scope for now: they stay built and unit-tested, and runs happen on this machine's Wayland session only. What remains of X3–X5 is done for Wayland and the portable layers: the component API (X3), the device pixel ratio and Wayland's fractional scale and clipboard (X4), and Wayland's measurements (X5).

**2026-11-30: X3, the engine API for components.**

- **§7's shape, decided:** calls on the element are extension methods on `ElementReference` (`UiElementReferenceExtensions`: `Focus`, `Blur`, `ScrollIntoView`, `GetBoundingClientRect`, `GetSelection`, `SetSelectionRange`, `Select`); what belongs to the window is an injected service (`UiWindow`: `Clipboard`, `RequestAnimationFrame` and `CancelAnimationFrame`, `InnerWidth` and `InnerHeight`, `Title`, `Close`). Names follow the DOM's. Measures read live, after bringing style and layout up to date.
  - **How a reference finds its page:** `DomRenderer` sets Blazor's `Renderer.ElementReferenceContext` (settable, not virtual) to a `UiElementContext` naming itself, so every `@ref` carries its renderer, and the renderer its page's `Interaction`. Nothing is static, so several documents in a process stay apart.
  - **The page owns its `Interaction`** (`UiPage.Interaction`), which the host's input, the frame and the components share; before, the host's input made it, after the components were rendered.
- **§3.2 B, the `IJSRuntime` shim, decided small:** `UiJSRuntime` answers Blazor's own `FocusAsync` and fails any other call at once with `NotSupportedException` naming it. `AddUiComponents` registers it, so components that inject `IJSRuntime` still construct.
- **Semantics:**
  - `Focus` follows HTML's focusing steps: only a focusable, rendered element takes it; it is scrolled into view unless `preventScroll`; `:focus-visible` shows for text controls, and otherwise unless the pointer was the last input.
  - `GetBoundingClientRect` is viewport-relative: moved by the scrollers around the element as painting moves it, and not by the viewport's scroll for a fixed box. Transforms are applied as browsers apply them: the result is the bounds of the border box through its own transform and every ancestor's (since 2026-12-01, checked against Chromium). An inline element's (a span, a link) is the union of its pieces' border boxes on every line, through its ancestors' transforms (inline boxes take none of their own), and `ScrollIntoView` reaches it too (since 2026-12-01, checked against Chromium).
  - A removed element, or a reference never captured, gives an empty result and changes nothing.
  - A frame callback runs in `DomRenderer.Pump`, before the frame is brought up to date; while one waits, the host waits at most 16 ms (`UiPage.WantsFrame`) though nothing else changed (W23). Since Performance-Plan.md P8, on Wayland, it waits for the display instead while the previous frame's frame callback is outstanding. A frame callback asked for on a commit without a buffer does not pace one that changes nothing: Mutter answers most at once (W23).
  - `Title` reaches the platform at the next frame (`UiPlatform.SetTitle`; Wayland's `set_title`), and the frame the app draws shows it.
- **uidemo uses it:** the dialog takes the focus as it opens (Blazor's `FocusAsync`) and gives it back to its opener as it closes (`Focus`); the window's title names the tab shown.
- **Proven:** `ElementApiTests` covers each call of §8: focus and blur with their events, Blazor's `FocusAsync` and another interop call failing, scrolling into view through two nested scrollers and by the least scroll, measures after a viewport scroll, for a fixed box and after a pending change, removed elements, selection, frame callbacks once per frame and cancelled, and the window's size, title and clipboard. `UiDemoTests` checks the dialog's focus and the title; `PlatformTests` that a new title redraws the frame. uidemo runs in a Wayland window and stops at once on SIGTERM. The title in the window was not looked at: there is no screenshot tool here.

**2026-12-01: NativeAOT on the desktop, and the SDK publishes it.**

- **The platforms kept (Tech-Debt W12, closed):** `UiHost.PlatformType` names each platform by a constant string (`Type.GetType("BlazorNative.Platform.Wayland.WaylandPlatform, BlazorNative.Platform.Wayland")`, and X11, Win32, Android, OsNet), its result annotated for the public parameterless constructor, so trimming and NativeAOT keep every platform the app's build references and the choice stays at run time. Before, the name was interpolated: the trimmer could not see it (IL2057), dropped the platforms, and a NativeAOT uidemo stopped with "the Wayland platform (BlazorNative.Platform.Wayland) is not beside the app". A name outside the five is now refused as no platform (`BLAZOR_NATIVE_PLATFORM`), where before any `BlazorNative.Platform.{name}` assembly was tried.
  - **os.net under NativeAOT:** its platform is not in a desktop app's build, so `OsNet` gives null there. Under the JIT it is found by name as before; an os.net app built NativeAOT with its platform referenced would keep it by the same constant, untried.
- **The SDK:** the standalone project sets `PublishAot`; `dotnet run` and `dotnet build` stay JIT, and `dotnet publish -c Release -r linux-x64` gives one executable beside its fonts. `lib/BlazorNative.targets`, when `PublishAot` is on, takes the APK's approach to trim warnings (one by one, but Components' folded into IL2104 and silenced) and roots the app's assembly whole; for every build it copies only the fonts `BlazorNativeFonts` names (uidemo: no italics) and leaves the references' XML docs out of the publish. NativeAOT does not cross-compile between OSes: win-x64 is published on Windows (MSVC build tools), not built here.
  - `make sdk-aot` publishes the SDK's project from a copy of it, as an app developer would, and zips the executable, its fonts and uidemo's README as `uidemo-<date>-<commit>-<rid>-aot.zip`.
- **Measured** (uidemo, linux-x64, this machine's Wayland session, RADV): the executable 6.6 MB, fonts 1.2 MB; no trim or AOT warnings but the silenced Components summary. First frame 61–70 ms after the process started (three runs), against 266–275 ms for the same project under the JIT (3,247 methods compiled in about 195 ms). The binary holds no path of the build machine.
- **Proven in a window:** the NativeAOT uidemo opens on Wayland, renders and presents with `BLAZOR_NATIVE_METRICS`. A probe (uidemo's project with a `Program.cs` that clicks through the page's `Interaction`, NativeAOT) opened the Tests tab, every scenario, appended to and highlighted the large list, and switched tabs, with no diagnostics; the window was covered, so Mutter suspended it after about 3 s and the later steps were laid out without frames. Not tried: input by hand, X11 and Windows.

**2026-12-01: X4's HiDPI, for Wayland and the display path** ([HiDPI-Plan.md](../common/HiDPI-Plan.md), H1–H5).

- **Built:** a device pixel ratio as zoom at style (Design.md §3.6): layout, paint, glyphs and the renderer in device px, the page in CSS px. Wayland draws at its output's scale through `wp_fractional_scale_v1` and `wp_viewporter`, else an integer scale; a ratio change at run time restyles and lays out in one pass; the window opens at its CSS size in logical px, within `configure_bounds`. The display path (os.net's) takes the display's native mode and a ratio from its physical size. `BLAZOR_NATIVE_RATIO` forces a ratio.
- **Proven:** references rendered by Chromium at 2 and 1.5 match the engine's geometry exactly; what the page sees is the same in CSS px at 1, 1.5 and 2; on this machine's TV at scale 2 the read-back window equals the offscreen render at its ratio, floating and maximised, and at 1.5 and 1.25 forced; os.net's guest runs every UI app at the display's ratio (1 there). H5 measured the cost (HiDPI-Plan.md §9): the app thread's work is the same at 2, the GPU's grows with the pixels, the swapchain is four times larger.
- **Not proven:** the by-hand checks (HiDPI-Plan.md §9: sharpness and size beside GNOME's apps, input, 125 % and 150 % set in GNOME, a window between outputs), and the display path on a real display (Tech-Debt W4).
- **Left for X4:** Windows' per-monitor DPI, Android's density and X11's `Xft.dpi` (W4, W21, W22), with their first runs; the system clipboard (W5).

**2026-12-03: Android 10 on a phone, and no structs between shader stages.**

- **Found:** the user ran UiDemo's APK on an Android 10 phone and an Android 13+ phone. The current APK worked on the newer phone and crashed on the Android 10 one. APKs built along the history, tried on that phone, placed it: 456ea9d ran, P12 (5df0417, Performance-Plan.md) crashed, and so did every later one. P12 with its GPU timestamps switched off still crashed. Today's renderer with the shaders' instance passed member by member ran.
- **Cause:** P12 had the vertex shaders hand each instance to the fragments as one flat struct (`flat out Quad instance`, and the same for `Glyph` and `Picture`). That phone's driver fails on struct-typed inputs and outputs between stages; lavapipe and RADV accept them, so no test saw it. No log was taken, so how it fails (the shader compiler or the pipeline's creation) is not known.
- **Fixed:** each member goes as a flat `vec4`, `ivec4` or `uvec4` at the location the struct gave it, and the fragment shader puts the struct together again. The data passed is the same, so P12's gain stands. Every test passes, among them the exact comparison of every reference page through the 1.3 and 1.1 paths. `ShaderInterfaceTests` fails on any struct between stages.
- **Not proven:** that the Android 10 phone took the 1.1 path: its GPU and Vulkan version were not recorded (W22).

**2026-12-04: a headless platform.**

- **Why:** the user's rule of 2026-12-03: app tests are headless. Until now a gate's app run (CLAUDE.md's "run an app in a window", `Templates -p:TemplatesRun=true`) opened Wayland windows on the user's desktop. A headless run still goes through the real host loop, the device, the renderer, frames and the exit.
- **The platform:** `BlazorNative.Platform.Headless`, found by name like the others (`BLAZOR_NATIVE_PLATFORM=Headless`; a constant in `UiHost.PlatformType`'s table, so NativeAOT keeps it). It has no window and takes no input (`Wait` returns false, so the host waits on the stop token). It stops as a window's close does, on SIGINT, SIGTERM or the run's seconds, with the same exit codes. Its size is the page's (bn-viewport, else 1280×800 CSS px) unless `BLAZOR_NATIVE_HEADLESS_SIZE=WxH` sets one, at the ratio `BLAZOR_NATIVE_RATIO` forces, else 1; it prints what it took (`APP: headless: …`). Frames are paced through the display path (`PacesFrames`) by a 60 Hz timer. `BLAZOR_NATIVE_HEADLESS_PNG=FILE` writes the last frame there as a PNG, read back once as the screen closes, so a run can be looked at without costing a frame anything.
- **In the engine:** a surface kind `UiSurfaceKind.Offscreen`. Its device is made without surface or swapchain extensions, so any device draws it, lavapipe included, and `UiScreen` presents through `OffscreenPresenter`: one image at the requested extent, one frame in flight, made anew when the size changes, never shown. `ScreenPresenter` and it share `IPresenter`, so `UiHost.Run`, `Show` and the pacing are unchanged. The host's frame line says `off screen (Headless), paced by the platform's timer`.
- **Where it lives:** a slice of its own, `2-platforms/headless/`, the layer's sixth subfolder and so at Structure-Plan's limit. It is a platform like the others: an assembly of its own found by name, which `BlazorNative.App` references, so it is copied beside every app and packed (the package `BlazorNative.Platform.Headless`, a dependency of the App package), while the seam assembly stays a contract with no platform in it, and a host packed for one platform (the APK) trims it away with the search by name. Putting it in `2-platforms/common` would have kept a folder free but made the seam carry an implementation into os.net and Android. A next platform (macOS, W18) needs the desktop slices grouped first.
- **The templates** (`hosting-templates.cs`) run each native app headless and fail a run that did not print the headless line; the outputs must hold `BlazorNative.Platform.Headless.dll`. They still prove what HM3's runs proved: a first frame, 2 s more, a stop by SIGTERM and exit 0, with Bootstrap, `app.css` and the scoped bundles loaded and reporting only what the engine lacks, and nothing failing to load. First frames came 307–351 ms after the process started (RADV); the Server app drew 116 frames in its 2 s at the timer's 60 Hz, where a window drew 21–61 (E15's animated dialog), the others one.
- **Proven:** UiDemo ran headless on RADV for 3 s and to a SIGTERM on lavapipe (`VK_DRIVER_FILES`) at 800×600 and ratio 1.5, exiting 0 both times, its PNG the Dashboard tab as a window shows it. `HeadlessTests`: the platform found by name, the size variable's syntax, an animated page drawing 5 to 62 frames in its one second at 200×100 with its last frame's pixels checked, a run without a time limit ending at a stop request, and UiDemo in a process of its own, chosen by the variable, exiting 0 on its time limit and on SIGTERM.
- **Not for:** input (a test drives a page's `Interaction` itself), the frame the app draws, and Wayland's own behaviour (frame callbacks, scale, suspension): a window run stays the check when the Wayland platform changes (CLAUDE.md).

**2026-12-17: X4's system clipboard, for Wayland (Tech-Debt W5).**

- **The seam:** `UiClipboard` (`1-engine/common/BlazorNative/view/UiClipboard.cs`), in the engine since `Interaction` is its user and sits below the platforms: `WriteText` puts text on the clipboard; `ReadTextAsync` returns a `ValueTask<string>` that a system clipboard reading through a pipe completes later, on the UI thread, inside a following wait of the platform. Text only (`text/plain;charset=utf-8`); HTML and images would be further pairs of a write and a read by MIME type. `ProcessClipboard`, one string, is the fallback where no platform has a clipboard (headless, tests, X11, Android, os.net). `UiPlatform.Clipboard` gives the platform's once it is open, and `UiHost.OpenPlatform` makes it `Interaction.Clipboard` (`UiPlatform.UseClipboard`) until the platform is disposed, which leaves a clipboard set after it alone.
- **Ctrl+C, X and V** go through it. A paste whose read is still pending is inserted when it completes if its control still has the focus, connected and enabled, with its `input` event; a read that fails pastes nothing. Line ends of another app's text become the engine's (`\n`; a field drops them as before). Ctrl+V's default action no longer happens within the key's dispatch on Wayland, so a listener of the key sees the value before the paste.
- **The component API (X3) changed:** `UiWindow.Clipboard` is the `UiClipboard` itself (`WriteText`, `ReadTextAsync`, as `navigator.clipboard`'s `writeText` and `readText`), no longer a string property. `Interaction.Clipboard` is a `UiClipboard` too; null sets a new `ProcessClipboard`.
- **Wayland** (`WaylandClipboard`): the core `wl_data_device_manager` (v3), bound as the other globals are, its tables libwayland's own. A copy creates a `wl_data_source` offering `text/plain;charset=utf-8`, `UTF8_STRING` and `text/plain` and sets it as the selection with the serial of the input that triggered it (the last key, button or keyboard enter, recorded before the key is delivered); each `send` writes the UTF-8 text into its fd on a pool thread and closes it, so a slow reader never blocks the UI thread; `cancelled` drops the source. Paste asks the current selection's offer for the first of those types it has, through a pipe whose read end `Wait` polls with the display's fd and eventfd; each wake reads once, so the blocking read end never blocks, and the end of the pipe (or 5 s) completes the read there. Offers of drags are let go at once (no drop target). Primary selection (middle-click paste) is offered by Mutter but left out: it needs a selection set on every text selection and a middle-click paste in the engine, not only the protocol (W5).
- **Windows:** `Win32Clipboard` (`OpenClipboard`, `CF_UNICODETEXT`, CRLF written), synchronous; written and compiled here, never run (W1). X11 keeps the process's: its `CLIPBOARD` selection needs ownership, `SelectionRequest` replies and `INCR` transfers that its minimal xcb code has none of (W21).
- **Views and viewers:** a guest view's Ctrl+C and V are default actions of the host's interaction on the host's copy of the guest's document (Mirror-Plan N2, N5), so they reach the system clipboard with no message on the `MirrorChannel`. A guest in a load context of its own has its own `Interaction.Clipboard`, the process's, for its components' `UiWindow.Clipboard` calls (Tech-Debt S103). A web mirror's viewer edits in its browser's own fields, so its copy and paste use the viewer's clipboard natively; an app's `WriteText` does not reach the viewers (W5).
- **Proven:** `ClipboardTests` (the platform's clipboard used and given back, one set after it kept, Wayland's choice among offered types for six offers), `EditingTests.APasteThatArrivesLaterIsInsertedIfTheFieldStillHasTheFocus` (a pending read inserted when it completes, CRLF and CR turned to LF, nothing pasted once the focus moved or the read failed), the existing copy, cut, paste and masked-field tests over `ProcessClipboard`, and `ElementApiTests` over `UiWindow.Clipboard`. On this machine's Mutter, between two processes (a throwaway probe in `.tmp/` opening a Blazor Native window that copies, then a second that pastes): the second read the first's text through the pipe 2 s after its start, completed on the UI thread. With the copying process gone, a third read the same text again: Mutter's clipboard manager had taken it from the first through its `send`, so text went out to another client and came in from one that is not Blazor Native. No `wl-copy` or `wl-paste` is installed and none was, and nothing here can send keys to a window, so Ctrl+C and V by hand in uidemo beside a GNOME app is not yet done.
