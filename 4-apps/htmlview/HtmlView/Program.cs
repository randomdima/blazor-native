// htmlview PATH [SECONDS] [--size WxH] [--offscreen] [--ratio R] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N] [--mailbox]:
// shows a markup file full screen (UI-Engine-Plan.md §4.11), drawing a frame only when something changed: the page, or
// the screen's size. SECONDS (before or after PATH) 0, the default, runs until the app is stopped; --hold ignores the
// stop request. Off screen (--offscreen, or no screen) it renders one frame at --size, or at the page's bn-viewport.
// --ratio R draws off screen at device pixel ratio R (HiDPI-Plan.md H1): the size stays in CSS px, the frame is R times
// as many device px (rounded half up, as Chromium's), and the page's lengths are zoomed by R.
// --dump writes the first frame as a binary PPM. --check fails when the page has errors. --fonts defaults to the app's
// fonts directory. --device prefers a Vulkan device by name (llvmpipe: lavapipe). --frames N measures steady frames: the
// page painted and presented N more times, with what each costs the app thread and allocates, and the GPU's time per
// frame, whole and by kind of command; it turns the engine's diagnostics on (PerformanceDiagnostics) unless they are set
// either way. os.net's image and GPU harness runs --offscreen with --dump and --frames. The Performance plan's change
// measurements are common/tests/perf/PageBench's, over this viewer.
// On the screen it reports each click with the element under it (Input-Plan.md I5).
return HtmlView.Viewer.Run("htmlview", args);
