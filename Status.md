# Status: Browser M1

**Browser M1** is the first milestone shared by three projects that sit side by side: Blazor Native, the HTML and CSS engine; [blazor-native-browser](../blazor-native-browser/Status.md), a web browser built on it; and [os.net](../os.net/common/Status.md), a .NET operating system that runs the browser as an app. It was gated on 2026-12-17 and tagged `browser-m1`.

## What M1 delivers here

Blazor Native supplies everything the browser draws a page with: the spec HTML parser, web-compatible CSS (cascade layers, grid, floats, `:has()`), layout, paint through Vulkan, the asynchronous resource port, and the DOM surface the browser's script bindings use. It ships as the `0.1.0-dev` packages that the browser and os.net consume.

- **Gated commit:** `845fe7c`. The `0.1.0-dev` packages in `build/packages` were built from that tree.
- **Proof on real pages:** the browser shows the ten target sites with this engine on os.net's device and on the development machine (Hacker News, Wikipedia, MDN, GitHub and the others; the table is in the browser's status page).

## How to run it

```sh
dotnet build BlazorNative.proj -t:Test                                   # tree check and BlazorNative.Tests
dotnet build BlazorNative.proj -t:Pack                                   # the packages the browser and os.net take
BLAZOR_NATIVE_PLATFORM=Headless dotnet run --project 4-apps/uidemo/UiDemo -c Release -- 5   # an app, no window
```

See [README.md](README.md), Building, for the full list of targets.

## Gate results (at `845fe7c`, 2026-12-17)

| Gate | Result |
|---|---|
| `-t:Test` (tree check, `BlazorNative.Tests`) | 2,918 of 2,918 passed |
| `-t:UiReferenceCheck` | 103 of 103 pages match Chromium 159 |
| `-t:Templates -p:TemplatesRun=true` | 3 of 3 templates pass, every page within tolerance of Chromium, the web mirror equal |

No flaky test failed in these runs.

## Known gaps

These are in [common/Tech-Debt.md](common/Tech-Debt.md):

- **Layout:**
  - layout is redone from scratch on every change (S51);
  - floats, grid and `:has()` stop where their stages took them (E33, E34, E35);
  - table attributes such as `cellpadding` are not read (E21).
- **Painting:**
  - every frame is redrawn whole (S50);
  - `opacity` is applied per primitive, not to the layer as a group (S96);
  - masks are partial (E32).
- **Text:**
  - no `text-shadow` (E5);
  - no input method composition, so no CJK typing (E7);
  - page text selection is minimal (E38).
- **Accessibility:** no accessibility tree (E8).
- **Platforms:** Windows and X11 are built but have never run (W1, W20).
- **Known flaky tests:** S86, S126, S128, S129, S134 and S135; each is rerun when it fails.
