# Hosting model plan: Blazor Native as a Blazor hosting model

Blazor Native becomes one more way to host a Blazor app, beside Blazor Server, WebAssembly and Hybrid: a stock Blazor app gains a native desktop build by changing its startup only, and everything that runs natively also runs in a browser. This plan moves the framework from its own conventions (a page held in a string, engine calls made from components, files copied beside the app) to Blazor's, and fills the engine gaps that stock apps meet first.

Decided with the user on 2026-12-03, with the nested apps that build on it ([Mirror-Plan.md](Mirror-Plan.md), stages N1–N6; requirements in [Embedding-Requirements.md](Embedding-Requirements.md)). It spans layers 1 to 4, so it sits in the root `common/` (Structure-Plan §6).

**Status (2026-12-03): HM0 done** (this plan, Design.md §1, the reversed decisions marked); HM1–HM9 not started.

## 1. Starting point

Verified against the code and the templates of SDK 11.0.100 on 2026-12-03.

- **A Razor app is started by `RazorHost.Run<T>(app, shell, seconds, containerId)`** (`3-framework/components/BlazorNative.Components/RazorHost.cs`): the page is markup in a string (UiDemo's `DemoShell.Html`), the root component is rendered into one of its elements, and services are added through a callback. A stock app's `Program.cs` and `App.razor` have no counterpart.
- **Components call the engine directly:** `UiElementReferenceExtensions` (`Focus`, `Blur`, `ScrollIntoView`, `GetBoundingClientRect`, `SetSelectionRange`, `Select`) and `UiWindow` (`Title`, `RequestAnimationFrame`, `InnerWidth`, `Close`, an imperative `PreventDefault`, cost diagnostics), as Cross-Platform-Plan §3.2 A chose. UiDemo's components use most of them. A component that does so runs nowhere else.
- **`UiJSRuntime` answers Blazor's `FocusAsync` and throws for every other call.** Blazor's own components call JS internally: the ASP.NET Core 11 shared framework names `Blazor._internal.PageTitle.getAndRemoveExistingTitle` (`HeadOutlet`), `domWrapper.focus` and `focusBySelector` (`FocusAsync`, `FocusOnNavigate`), `Virtualize.*`, `NavigationLock.*` and `InputFile.*`. Throwing breaks `HeadOutlet`, so the default template cannot start.
- **No navigation or head:** no `NavigationManager`, so no `Router` or `NavLink`; no `HeadOutlet` or `PageTitle` (the SDK's README lists them as unavailable, Components-Plan §4.4 left them out).
- **Files load from beside the app** (`CopyToOutputDirectory`), resolved against the page's file. Static web assets (`wwwroot`, `_content/{Library}/`, the fingerprinted names behind `@Assets[...]` and `ImportMap`) are not read.
- **What the two templates use** (`dotnet new blazor`, `dotnet new blazorwasm`): an `App.razor` that renders `html`, `head` and `body` with `BasePath`, `ResourcePreloader`, `ImportMap`, `HeadOutlet` and `@Assets[...]` links, or an `index.html` with the root mounted at `#app`; `Router`, `RouteView`, `NavLink`, `FocusOnNavigate`, a not-found page; `@rendermode InteractiveServer` and `[StreamRendering]`; CSS isolation's bundle (`{app}.styles.css`); Bootstrap 5, with `display: table` (seven rules) and `grid` (seven); navigation icons as `data:image/svg+xml` backgrounds; a table on the Weather page; `#blazor-error-ui`, shown by `blazor.web.js`; a `nav-menu` custom element with a JS module; an `HttpClient` reading `sample-data/weather.json` (WebAssembly).

## 2. Goal and success criteria

**The contract:**

1. **App code is unchanged.** Components, pages, layouts, controllers and services reference nothing of Blazor Native. Only startup and DI registrations differ, behind a compile-time constant.
2. **Native is chosen at build time:** the app references the package and builds with a property. Two builds are enough; one binary that runs either way is a Could, cheap only for apps on the web SDK.
3. **Components get what a browser gives them, minus JS, plus nothing:** Blazor's .NET API and HTML and CSS, rendered as Chromium renders them. A difference from Chromium is a bug. Hints a browser ignores (the `bn-viewport` meta) are allowed.
4. **Hosting behaves as Blazor Server with one user, or WebAssembly:** components and services in the app's process, everything interactive (`@rendermode` and `[StreamRendering]` accepted and ignored), no `HttpContext`, no prerendering, scoped services living as long as the app (or the view, Mirror-Plan).
5. **URLs on the app's own origin map to local things:** static web assets, routes (`NavigationManager`), and other apps under `/apps/{name}/` (views, Mirror-Plan). The engine fetches nothing remote; the app's own `HttpClient` is plain .NET and reaches any backend.

**Limits it puts on our code:**

- No JS: no script engine and no interpretation of JS call names, but for Blazor's two focus names (§4).
- Nothing native-only reaches components. The engine's own API (`UiWindow`, `UiElementReferenceExtensions`) serves startup and DI code and apps written against the C# DOM API.
- We implement Blazor's hosting services (§4), and the engine's priorities follow what stock apps use.
- UiDemo, the showcase, follows the contract.

**Limits it puts on apps that build natively** (stated in the SDK's README when HM2 lands):

- JS does not run: an app's own interop (unless behind its own DI interface with a native implementation), `<script>` behaviour, and component libraries built on JS.
- Blazor's components that need JS do nothing natively: `Virtualize`, `InputFile`, `NavigationLock`.
- No `HttpContext` in components: cookie authentication, static server forms and prerendering need DI alternatives at native startup.
- Scoped services live as long as the app, so a `DbContext` is made by a factory, as Blazor Server's guidance says.
- Resources are local: a stylesheet, font or image from another origin does not load.
- Only the engine's CSS subset renders; what it lacks is dropped with a diagnostic. This limit shrinks; the others stay.

**Proof (HM9):** `dotnet new blazorwasm` and `dotnet new blazor` (WebAssembly and Server interactivity) run natively with only `Program.cs`, the package and the property changed, within the limits above; the same projects still build and run as web apps; whole apps are compared with Chromium, not only pages.

## 3. Options considered

### 3.1 What the engine offers components

- **A. The engine's own typed API** (Cross-Platform-Plan §3.2 A, today). Fast and typed, but a component that uses it runs only natively.
- **B. Interop names the engine answers** (a JS-shaped surface). Components stay portable for the names covered, but native code takes on JS's names and their versioning.
- **C. Blazor's API and the web platform only (chosen).** Components are unchanged and portable; what Blazor lacks is the app's own interface, implemented per mode at startup. The cost: features without a Blazor API (scroll into view, measuring) are a limitation for apps that do not add such an interface.

### 3.2 How native is chosen

- **A. A build property with a compile-time constant (chosen).** The package's build targets switch the output to a native executable when the property is set.
- **B. A custom runtime identifier or target framework.** Closer to how .NET names platforms, but needs SDK-level work for little gain.
- The WebAssembly SDK targets the browser throughout; if it cannot be switched by a property, a small native host project referencing the app is the fallback (HM1).

### 3.3 Blazor's own JS calls

- **A. No `IJSRuntime`:** Blazor's components that inject one fail to construct; the templates do not start.
- **B. An `IJSRuntime` that knows no names:** every call completes with a default value and is reported once per name.
- **C. B, with Blazor's two focus names answered by the engine (chosen; the user, 2026-12-03).** `FocusAsync` and `FocusOnNavigate` are Blazor's own .NET API; their names sit in one table in one class.

## 4. Key design decisions and constraints

- **Startup mirrors WebAssembly's.** The native entry point has the shape of a Blazor host builder (services, configuration, root components by selector, then run), so an app's `Program.cs` needs a short conditional block, not a rewrite. Its exact API is HM2's.
- **Both template shapes are hosted:** a root component that renders the whole document (`App.razor` with `html`, `head` and `body`), and a host page with root components mounted by selector (`index.html` and `#app`), as Hybrid does.
- **Render modes:** a custom renderer must resolve components that carry a render mode; natively every mode resolves to interactive, in process.
- **Navigation:** a native `NavigationManager`, as Hybrid's own; links on the app's origin navigate in place, other links go to the platform's opener where it has one, else nowhere.
- **The origin:** one fixed origin for every app on a machine, so views share it (Mirror-Plan). Its scheme and name are HM2's to choose, with Blazor's base URI rules and Hybrid's choice as guides.
- **One resolver for URLs** (HM3), used by everything that loads: `link`, `img`, `url()` in CSS, `@font-face`, the asset map behind `@Assets[...]`, `iframe` (Mirror-Plan N1), and an `HttpClient` handler for the app's own base address. It reads static web assets as the build lays them out: the development manifest pointing into the project, and the published `wwwroot`.
- **`IJSRuntime`** (§3.3 C): completes unknown calls with a default value, reports each name once, answers Blazor's focus names.
- **The error UI:** an unhandled error shows `#blazor-error-ui`, as `blazor.web.js` does.
- **Authentication:** native startup registers an `AuthenticationStateProvider`; nothing reads cookies.
- **The engine's API stays,** for startup and DI code and the C# DOM API. Components in this repository's samples do not use it; the tree check enforces that (HM8).

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| HM0 | This plan; Design.md §1's goal and limits; the reversed decisions marked (Cross-Platform-Plan §3.2, Components-Plan §4.4) | `Test` (links) |
| HM1 | Build spike: the package's targets build both templates natively with a property and a constant; the WebAssembly SDK's case decided (property, or a native host project); static web assets placed for the native run | Both templates build natively and still build as web apps; findings in §9; `Pack` |
| HM2 | Hosting services: the native entry point, whole-document and host-page roots, render modes resolved, `NavigationManager` with `Router`, `NavLink`, `FocusOnNavigate` and link handling, `HeadOutlet`, `PageTitle`, `HeadContent`, `IJSRuntime` per §3.3 C, the error UI, the authentication hook | Tests on stock .NET: routing and links, the title from `PageTitle`, a component with a render mode, an unknown JS call completing, focus by selector after navigation, an error showing the error UI |
| HM3 | Local URLs: the resolver, static web assets (development manifest, published `wwwroot`, `_content/`), `@Assets[...]`, `ImportMap` and `BasePath`, the `HttpClient` handler | Tests: an app's own and a library's assets load in development and published layouts; fingerprinted names resolve; `HttpClient` reads a `wwwroot` file |
| HM4 | Backgrounds: `background-size`, `-position`, `-repeat`, images as backgrounds, `data:` URLs (Tech-Debt E10's part) | Reference pages against Chromium |
| HM5 | SVG as an image (`img` and backgrounds): a subset for icons, `path`, basic shapes, fill, stroke, `viewBox` (Tech-Debt E13) | Reference pages against Chromium, Bootstrap's icons among them |
| HM6 | Tables: `display: table` and its parts (Tech-Debt E1's part) | Reference pages against Chromium, Bootstrap's `.table` among them |
| HM7 | Fonts: `@font-face` from local URLs and font fallback (Tech-Debt E6) | Reference pages against Chromium; an icon font; a symbol outside Liberation |
| HM8 | UiDemo to the contract: its components free of the engine's API (`PageTitle`, CSS, declarative `:preventDefault`, its diagnostics behind its own interface), a native and a web host; the tree check rejects the engine's names in samples' components | UiDemo runs natively and in Chromium; the Tests tab's figures unchanged natively |
| HM9 | Proof: the templates natively and on the web, compared with Chromium | §2's proof; the limits list checked against what failed |

**Order.** HM1, HM2 and the engine stages HM4–HM7 are independent and run in parallel. HM3 follows HM2 for its Razor parts (both touch the entry point). HM8 needs HM1–HM3; HM9 needs all.

## 6. Risks

- **The WebAssembly SDK may not build natively by a property.** Then the fallback is a native host project per app: still no change to components, one more project. HM1 decides.
- **Blazor's internals shift between releases:** the focus names, render-mode resolution, `HeadOutlet`'s title call. Tests pin each against the framework version the packages build with; a release that changes one fails a test, not an app.
- **Stock CSS is wide.** Bootstrap alone uses much the engine drops. The proof states what still looks different; reference pages grow from it.
- **UiDemo's benchmark must not lose its figures** when its diagnostics move behind an interface (CLAUDE.md: the Tests tab is a benchmark).
- **Scope creep toward a browser.** Only what stock apps and the contract need comes in; everything else waits for a stage that names it.

## 7. Open decisions

- The native entry point's API, and the origin's scheme and name (HM2).
- Whether the package's targets live in `BlazorNative.Components`' package or a package of their own (HM1).
- Where the URL resolver sits: the UI host (`BlazorNative.App`) or the engine, since `iframe` (N1) needs it below the framework (HM3, with N1).
- Whether external links open through the platform (a seam addition) or do nothing at first.
- One binary for both modes, for web-SDK apps: after HM9, if cheap.

## 8. Test intentions

- Each hosting service against Blazor's documented behaviour, on stock .NET, with the framework version pinned.
- The templates as fixtures: generated by the SDK in the test run (not checked in), built both ways, run natively off screen, their frames compared with Chromium's.
- Reference pages for HM4–HM7, as the engine's other pages.
- The tree check's new rule shown to fail on a planted use.

## 9. Results

Each stage's result is added here when it is done.

### HM0 (2026-12-03)

This plan; Design.md §1 states the hosting model and its limits; Cross-Platform-Plan §3.2 and Components-Plan §4.4 are marked as superseded here; Mirror-Plan is rewritten for nested apps and [Embedding-Requirements.md](Embedding-Requirements.md) revised to match; the Tech-Debt rows the stages close name them.
