# Hosting model plan: Blazor Native as a Blazor hosting model

Blazor Native becomes one more way to host a Blazor app, beside Blazor Server, WebAssembly and Hybrid: a stock Blazor app gains a native desktop build by changing its startup only, and everything that runs natively also runs in a browser. This plan moves the framework from its own conventions (a page held in a string, engine calls made from components, files copied beside the app) to Blazor's, and fills the engine gaps that stock apps meet first.

Decided with the user on 2026-12-03, with the nested apps that build on it ([Mirror-Plan.md](Mirror-Plan.md), stages N1–N6; requirements in [Embedding-Requirements.md](Embedding-Requirements.md)). It spans layers 1 to 4, so it sits in the root `common/` (Structure-Plan §6).

**Status (2026-12-03): HM0, HM1, HM2 and HM7 done** (§9: the native build by property, `BlazorNative.Sdk`; Blazor's hosting services; `@font-face` and font fallback); HM3–HM6, HM8 and HM9 not started.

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
- Blazor's components that need JS do nothing natively: `Virtualize`, `InputFile`, and `NavigationLock`'s prompt on leaving the app (`ConfirmExternalNavigation`); its hold on navigation within the app works.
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

- **A. A build property with a compile-time constant (chosen).** The package's build targets switch the output to a native executable when the property is set. HM1 built it as an MSBuild project SDK beside the app's own (§9).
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

- ~~The native entry point's API, and the origin's scheme and name (HM2).~~ Decided at HM2 (§9): `BlazorNativeHostBuilder`, shaped as WebAssembly's, with `RootComponents.AddDocument<App>()` for a whole document; the origin `https://blazor-native.invalid/`.
- ~~Whether the package's targets live in `BlazorNative.Components`' package or a package of their own~~: an MSBuild project SDK of their own, `BlazorNative.Sdk` (HM1, §9).
- Where the URL resolver sits: the UI host (`BlazorNative.App`) or the engine, since `iframe` (N1) needs it below the framework (HM3, with N1). N1 left two seams in the engine for it (Mirror-Plan §9): the `IResourcePort` that `DocumentLoader` reads documents, sheets and images through (with `Locate` for a document's own location), and the `FrameResolver` a view holds, from an `iframe`'s `src` to the nested document's view.
- Whether external links open through the platform (a seam addition) or do nothing at first. At first they do nothing, reported once (HM2, Tech-Debt W30); the seam addition stays open.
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

### HM1 (2026-12-03)

**How an app builds natively.** The app's project gains one line beside its own SDK, and the native build is a property:

```xml
<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly">   <!-- or Microsoft.NET.Sdk.Web -->
  <Sdk Name="BlazorNative.Sdk" Version="0.1.0-dev" />
```

`dotnet build -p:BlazorNative=true` (also `run`, `publish`) builds `bin/<configuration>/net11.0/<rid>/{App}`, an apphost for the host's portable RID, framework-dependent on CoreCLR, with `BLAZOR_NATIVE` defined, `BlazorNative.Components` referenced (and through it the engine, the desktop platforms and the fonts, as `BlazorNative.App`'s package already brought them), server GC off, and `dotnet run` starting the app itself. Without the property the SDK sets nothing. A package source is added beside nuget.org for `build/packages`, as for the other packages; the version can sit in `global.json`'s `msbuild-sdks` instead of each `Sdk` element.

**Where the targets live: a package of their own, an MSBuild project SDK** (`3-framework/components/BlazorNative.Sdk`, no assembly: `Sdk/Sdk.props`, `Sdk/Sdk.targets` and the version written at pack). Not `build/` files in `BlazorNative.Components`' package, for three reasons found here:

- A package reference to `BlazorNative.Components` breaks a `blazorwasm` app's web build: its framework reference, `Microsoft.AspNetCore.App`, has no browser-wasm runtime pack (NETSDK1082, seen on the template). So the reference must exist only in the native build, and a conditional reference in the app's project is more than "add the package".
- A package's `build/` props are imported through `obj/*.nuget.g.props`, which restore writes: they cannot set what restore must already see (the runtime, the reference above) on a clean checkout. An SDK is resolved and imported while the project is evaluated, before restore.
- The WebAssembly SDK's runtime can only be changed from a file imported after it (below), which an SDK's `Sdk.props` is: after the app's SDK's props, before its project file, so the project still overrides it.

**The WebAssembly SDK's case: a property switches it; no host project is needed.** `-r linux-x64` alone does nothing (the build stays browser-wasm: Engineering-Notes.md, Blazor's SDKs). The SDK's `Sdk.props` declares `TreatAsLocalProperty` for the runtime as the Blazor SDK does, sets the host's portable RID (`NETCoreSdkPortableRuntimeIdentifier`; the plain one names the distribution on a source-built SDK), `UseMonoRuntime`, `SelfContained` and `PublishTrimmed` false, `UsingMicrosoftNETSdkWebAssembly` false (which keeps the WebAssembly pack, its browser targets and its runtimeconfig out of restore and the build), `StaticWebAssetBasePath` `/` (the pack's, else assets publish under `_content/{App}/`), compression off, and the runtime's own defaults where the Blazor targets would default them for a download (`UseSystemResourceKeys`, `UseSizeOptimizedLinq`, `DebuggerSupport`, `EventSourceSupport`, HTTP/3, activity propagation). `Sdk.targets` repeats `SelfContained` (the Blazor targets set it again), defines the constant, adds the package reference and resets `RunCommand` from the gateway package's dev server to the app. The native `blazorwasm` output is 20 files plus the fonts (an earlier try, before `SelfContained` was repeated, copied the whole runtime: 350 files).

**Proof** (`dotnet build BlazorNative.proj -t:Templates`, packing first; `3-framework/components/tests/hosting-templates.cs`): `dotnet new blazorwasm`, `blazor --interactivity WebAssembly` and `blazor` (Server) are generated by SDK 11.0.100 into `build/templates/` and each:

- builds as a web app, then again with the SDK line added, and the two outputs are the same bytes (222, 30 and 10 files) but for the static web asset manifests, which differ between any two builds of one project (Engineering-Notes.md). An unconditional property planted in the SDK fails all three;
- with a stand-in `#if BLAZOR_NATIVE` block in `Program.cs` builds and publishes natively, and the outputs hold the executable, the engine, the platform seam, the fonts and the manifests, framework-dependent; with `-p:TemplatesRun=true` each ran 2 s in a Wayland window and exited 0 (`dotnet run -p:BlazorNative=true` too, by hand). The stand-in is not the hosting model: it calls today's `RazorHost.Run<T>` with one of the template's pages (`Counter` in `blazorwasm`, which has no render mode; `Home` in the others) in a bare page. HM2 replaces it.
- In the Web App on WebAssembly, the SDK goes on the server project only: the property reaches the client, which builds for the browser as before; with the SDK on the client too, both projects referenced the shared framework and its generator made both `Program` classes public (CS0436). The client's WebAssembly build still runs in a native build (Tech-Debt W28).

**Static web assets for a native run** (what HM3's resolver reads; seen on the three templates and a Razor class library `RazorLib` referenced by the Server app). Nothing is copied by the SDK: the build already lays out both forms, and the resolver chooses by which is present.

- *Development* (`build`, `run`): `{App}.staticwebassets.runtime.json` beside the executable (the Web SDK copies it; natively the WebAssembly SDK does too). Its `ContentRoots` is an array of absolute folders: the project's `wwwroot/`, `obj/…/<rid>/scopedcss/bundle/` (the `{App}.styles.css` bundle), `obj/…/staticwebassets/htmlassetplaceholders/build/` (the WebAssembly host page with its placeholders filled, named by a hash), the framework's assets in the NuGet cache (`microsoft.aspnetcore.app.internal.assets/11.0.0/staticwebassets/` for `_framework/blazor.web.js`), each library project's `wwwroot/` and `scopedcss/projectbundle/`, and the project folder itself. `Root` is a tree by URL segment: `{"Children": {"css": {"Children": {"app.css": {"Children": null, "Asset": {"ContentRootIndex": 0, "SubPath": "css/app.css"}, "Patterns": null}}}}}`; a library's folder (`_content/RazorLib`) also has `"Patterns": [{"ContentRootIndex": 6, "Pattern": "**", "Depth": 2}]`, its files found under the root by glob. A `SubPath` may differ from the URL (`index.html` is `to0ytz72y2.html`; a library bundle's fingerprinted URL maps to `RazorLib.bundle.scp.css`).
- *Published*: `wwwroot/` beside the executable, files under their plain names (`css/app.css`, `_content/RazorLib/background.png`), but scoped CSS bundles of libraries, whose file names carry the fingerprint (`_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css`); no runtime manifest. The app's assets have no `.gz` or `.br` beside them natively (compression off); a library's still do (it builds without the SDK).
- *Both*: `{App}.staticwebassets.endpoints.json` beside the executable, `{"Version": 1, "ManifestType": "Build" | "Publish", "Endpoints": [...]}`. Each endpoint has `Route` (the URL path, no leading `/`), `AssetFile` (the path in the web root: resolved through the runtime manifest in development, under `wwwroot/` when published), `Selectors` (a `Content-Encoding` selector marks a compressed variant: skip those), `ResponseHeaders` and `EndpointProperties`. A fingerprinted route (`app.k0efxlh1wi.css` → `AssetFile` `app.css`) has the properties `fingerprint` and `label`, the label being the plain path (`app.css`): label → route is the map behind `@Assets["app.css"]`, and route → file what the resolver serves. In the publish manifest a library bundle's plain route points at its fingerprinted file. The development and publish fingerprints of one file agree; the routes also exist unfingerprinted.
- Scoped CSS: `{App}.styles.css` begins `@import '_content/RazorLib/RazorLib.8ymdjkwkqb.bundle.scp.css';`, by the fingerprinted name, in both forms.
- The WebAssembly host page: the source `wwwroot/index.html` has placeholders (`_framework/blazor.webassembly#[.{fingerprint}].js`, an empty `<script type="importmap">`); the build's copy has them filled, so the resolver reads `index.html` through the manifests, never from the project. `appsettings.json` is in `wwwroot/` for WebAssembly apps, beside the executable for Web SDK apps.
- `_framework/blazor.*.js`, the components' `.razor.js` modules and, in the Web App on WebAssembly, the client's whole browser runtime are listed too; natively they are never loaded.
- `Renderer.Assets` is a protected virtual `ResourceAssetCollection`; Blazor's default, `ResourceAssetCollection.Empty`, maps `["app.css"]` to `app.css` (probed), so `@Assets[...]` already yields a plain URL that resolves, before the renderer is given the collection from the endpoints manifest.

**What HM2's entry point must fit.**

- `Program.cs` is top-level statements; the native start sits in `#if BLAZOR_NATIVE … #else` after the usings, and `return`s an exit code or `await`s. The SDK adds only `BlazorNative.Components`, so the entry point is in that package; a global using for its namespace in the native build is the SDK's to add if HM2 wants one.
- Natively a WebAssembly app still references `Microsoft.AspNetCore.Components.WebAssembly` (`WebAssemblyHostBuilder`, `IWebAssemblyHostEnvironment` compile) and gains the whole shared framework; a Web SDK app keeps `WebApplication`. A builder that mirrors `WebAssemblyHostBuilder` (`RootComponents.Add<App>("#app")`, `Add<HeadOutlet>("head::after")`, `Services`, `Configuration`, `HostEnvironment.BaseAddress`) lets the template's `HttpClient` line be shared by both branches.
- The Server template's `App.razor` renders `ResourcePreloader`, which injects `ResourcePreloadService` (Microsoft.AspNetCore.Components.Endpoints), and `ImportMap`, which takes a cascading `HttpContext` or an `ImportMapDefinition`: the native start must register or supply them.
- `args` reach it (`dotnet run -p:BlazorNative=true -- ARGS`); launch profiles still set `ASPNETCORE_ENVIRONMENT`.

**Open:** never run on Windows (W26); `-r` cannot choose the runtime for a WebAssembly project (W27); NativeAOT by property untried and its trim settings only in the zip SDK (W29). The consumer build in os.net after `Pack` is owed (CLAUDE.md): this stage added a package and changed no existing one.

### HM2 (2026-12-03)

Blazor's hosting services, in `3-framework/components/BlazorNative.Components`, tested on stock .NET against the ASP.NET Core 11.0.0 shared framework (`HostingModelTests`, 12 tests, with test pages written as the two templates write theirs).

- **The entry point** is `BlazorNativeHostBuilder.CreateDefault(args)`, shaped as `WebAssemblyHostBuilder`: `Services`, `Configuration` (a `ConfigurationManager` with `appsettings.json` and `appsettings.{Environment}.json` beside the app and in its `wwwroot`, then the command line), `Logging` (one line per message to the console), `HostEnvironment` (`Environment`, `BaseAddress`, `IsDevelopment()`), `RootComponents.Add<T>(selector)`, then `Build()` and `RunAsync()` (or `Run(seconds)`, which returns the exit code). A WebAssembly app's `Program.cs` changes only its builder line and its `using` under `#if BLAZOR_NATIVE`; a Blazor Web App replaces its web host's startup by three lines, with `RootComponents.AddDocument<App>()` for an `App.razor` that renders the whole document. `RazorHost.Run` is unchanged for the samples (UiDemo moves at HM8). The built `BlazorNativeHost` also starts off screen (`Start(text, glyphs)`, then `Pump()` before each frame), which the tests use.
- **Both template shapes.** A host page (`wwwroot/index.html` by default, or `HostPageMarkup`) is parsed, and each root component is mounted at the first element its selector matches (a selector over the engine's matching, `UiQuery`): its content replaced, or appended to with `::after` (`head::after`). A whole document is rendered first into an empty document, whose `UiPage` is then built from it (a new `UiPage` constructor over a built `Document`, the one change in `BlazorNative.App`), so the stylesheets its first render puts in the head apply; the doctype and the line breaks around `<html>` are dropped. Root components given by selector are then mounted into the rendered document.
- **Render modes:** Blazor's component factory sends every component with a render mode, on its type or where it is used, to `Renderer.ResolveComponentForRenderMode`, whose base throws; `DomRenderer` creates the component itself, so `@rendermode InteractiveServer` (and WebAssembly or Auto) renders interactively in process. `[StreamRendering]` is an attribute no interactive renderer reads; its page's `await` continues through the dispatcher's queue. `RendererInfo` is `Native`, interactive.
- **Navigation:** `UiNavigationManager`, also Blazor's `INavigationInterception` (always on) and `IScrollToLocationHash` (the fragment's element becomes `:target`, scrolled into view). The origin is `https://blazor-native.invalid/`, an app's base its root: https because `HttpClient` refuses any other scheme for a base address (HM3's handler), and `.invalid` (RFC 6761) so a request that escapes that handler fails at name resolution instead of reaching a real host; Hybrid's `https://0.0.0.1/` was the guide. A click that reaches the document's root on a link within the base navigates in place (location-changing handlers first, so `NavigationLock` holds internal navigation), and is never left to the engine's own following, which loads files (htmlview's viewer); a link elsewhere, for another window or a download does nothing and is reported once per URL; a fragment link stays the engine's. `Router`, `RouteView`, `NavLink` (its `active` class), `FocusOnNavigate` and `NotFoundPage` work unchanged.
- **The head:** `HeadOutlet`, `PageTitle` and `HeadContent` are Blazor's sections and work as they are. The page's title reaches the window's before each frame: the head's last `title`, since `HeadOutlet`'s call to remove the host page's own title completes with null natively.
- **`IJSRuntime`** (§3.3 C) is `UiJSRuntime`, one per container: every call, `InvokeConstructorAsync`, `GetValueAsync` and `SetValueAsync` included, completes at once with its type's default and is reported once by name (`Unanswered` lists them); a call that returns an `IJSObjectReference` (a module's `import`) gets one whose calls do the same. Blazor's `domWrapper.focus` and `focusBySelector` are answered by the engine, in one table: `focusBySelector` gives the first match `tabindex="-1"` when it has none and focuses it without scrolling, as Blazor's script does. A focus by selector asked for before the page's first layout (`FocusOnNavigate` on the app's first render) waits for the first frame.
- **The error UI:** an exception no error boundary takes (a lifecycle method, a handler, queued work) sets `#blazor-error-ui`'s inline `display` to `block`, its other declarations kept, as blazor.web.js does; its `.dismiss` hides it again. The app goes on, as WebAssembly's does.
- **Authentication:** nothing is native: `AddAuthorizationCore()`, `AddCascadingAuthenticationState()` and an `AuthenticationStateProvider` registered at native startup are what `AuthorizeView` sees, signed in or not.
- **Left for HM3, harmless meanwhile:** `@Assets["x"]` is `x`; `ImportMap` renders nothing (no `HttpContext`); `ResourcePreloader`'s service, internal to ASP.NET Core and registered by its server, is registered by name, and nothing asks it to preload; `BasePath` renders `<base href="/">`; stylesheets and images still load beside the page's path.
- **Found:** the WebAssembly template's `index.html` does not parse in the strict parser (`<circle … />` in its loading indicator, Tech-Debt E14); a `dialog` without `open` shows (E15, the web template's `ReconnectModal`); stylesheets and images are read once, when the page is built (E16); `UiDispatcher.InvokeAsync` ran work at once without its synchronization context, so an `await` in it continued off the UI thread (fixed); `NavigationManager.SetNavigationLockState` throws in the base class, which broke `NavigationLock` until overridden; a whole document's doctype comes in a run of insertions built under a detached node. Navigation history, reload and opening links elsewhere are Tech-Debt W30; the base and `IWebAssemblyHostEnvironment`, W31.
- Gate: `Test` (the five tree checks clean; `BlazorNative.Tests` 1,738 passed, none skipped). UiDemo (`RazorHost.Run`, unchanged) ran 12 s in a Wayland window at ratio 2, first frame 266 ms after the process started, nothing tried by hand (nothing can send it input here). The WebAssembly template's `Layout`, `Pages` and `App.razor`, unchanged, with the `Program.cs` of the SDK's README and its `index.html` without the loading circle (E14), built against the project in a scratch folder and ran 8 s in a window: the host page parsed, `App` mounted at `#app` and `HeadOutlet` at `head::after`, the first frame 271 ms after the start; Bootstrap and the CSS isolation bundle were not found (static web assets, HM3), and `app.css` reported what the engine lacks (`::placeholder`, SVG properties, an SVG `data:` background).

### HM7 (2026-12-03)

Fonts: `@font-face` from local URLs, and font fallback (Tech-Debt E6 narrowed to what is left, E17 new).

- **`@font-face`** is in the subset (Design.md §3.4): `font-family`, `src` (`url()` with `format()`, `local()`), `font-weight` (one or a range) and `font-style`; `font-display` is accepted and means nothing natively, other descriptors are reported (`CssFontFace`, in the CSS parser beside `@keyframes`; a rule inside `@media` is reported, as before). A sheet knows its `Location` (its file, a style element its document's), which its URLs resolve against.
- **Loading** is the text slice's `FontScope.Load(port, sheets, documentLocation, resources, diagnostics)`: each rule's sources in order, a `format()` other than `truetype` or `opentype` passed over unread, a source that fails to load or that the reader refuses reported and the next tried, `local()` looked up in the port's faces by full or PostScript name; a rule with none loaded is reported and defines nothing. The faces serve their document alone: `FontScope` is the document's `ITextPort`, holding them in a `FontSet` of its own and asking the process's `TextPort` for everything else, so font ids stay the port's and one glyph cache draws every document. A file is read once per port (by location and URL). `UiPage` loads them before the first layout, as it loads images, and so does `DocumentLoader` for a framed document (Mirror-Plan N1), through `ITextPort.ForDocument`: a framed document has its own faces and does not see its parent's.
- **The seam HM3 plugs into** is the engine's resource port, `IResourcePort.Load(url, location)` (`1-engine/common/BlazorNative/paint/ImageStore.cs`), which images already load through: `UiPage` hands the same `FileResources` to both. HM3's resolver implements it (static web assets, `_content/`, fingerprinted names, `data:`), and `UiPage` passes it instead; `FontScope` and `ImageStore` do not change. The location a font URL is relative to is the sheet's, so a library's sheet under `_content/` resolves its fonts beside it.
- **Fallback.** A font id is now a chain of faces: the faces of a style's family list in order, its first the primary whose metrics the text takes. Shaping a run in the primary leaves .notdef where it lacks a character; each such range is shaped again in the face found for it, as Chromium reshapes the ranges its first font leaves: the next face of the chain with the character, else the vendored face with it that best fits the slant and weight, else the system's (`TextPort.SystemFallback`). Controls and default-ignorable characters do not fall back. A glyph from another face carries the face in its id (`(face + 1) << 16 | glyph`), so layout, paint and the renderer pass it through untouched and the glyph cache draws it from its face (`TextPort.Face`); dumps name such a glyph `id/PostScriptName`, as ids depend on the order faces were met.
- **Costs.** Fallback works when a run is shaped, which the port and layout cache, never per frame: a run whose characters the primary has costs one more loop over its glyphs, once. The face per character is cached per chain, and the vendored or system face per character and style per port, so warm it is a dictionary lookup per missing character on a run's first shaping; a cached run's shaping allocates nothing (`FontFaceTests`). The system's fonts are probed on the first character no app face has: each TrueType file's character map, weight and slant read once (on this machine 32 files in 7.6 ms), a file loaded whole only when chosen.
- **System fonts** (`SystemFonts`, in the text slice): the `<dir>` elements of fontconfig's configuration (`FONTCONFIG_FILE`, else `/etc/fonts/fonts.conf`) and of the files its `<include>`s name, `~` and `prefix="xdg"` expanded, read in managed code with no fontconfig call: the directories are all the engine needs, and a native call would tie the portable text slice to libfontconfig, which os.net's guest lacks. Where there is no configuration (Windows, os.net) there are none. `UiHost.LoadText` turns them on; the tests' port leaves them off.
- **Fonts vendored.** Noto Sans Symbols 2 2.008 (OFL-1.1, no reserved name, unmodified, 1.2 MB) in `1-engine/text/fonts`, the symbols face: every app that names no `BlazorNativeFonts` packs it (UiDemo names its three faces and does not), and Chromium's references see it through their fontconfig file, so both fall back to it. Its notice follows Liberation's in `LICENSE`. Font Awesome Free 6.7.2's solid face (`fa-solid-900.ttf`, OFL-1.1 with the Reserved Font Name "Font Awesome", unmodified) is the icon font, beside its one consumer in `1-engine/common/tests/reference/pages` with its licence (`fa-solid-900.LICENSE.txt`, `fa-solid-900.md`); test data, not shipped. Bootstrap Icons (MIT) would have suited stock apps better but ships only WOFF and WOFF2 (E17).
- **Determinism.** References depend on no machine: Chromium sees only the vendored faces, the engine's tests use the vendored port without system fallback, and every symbol a page uses is in Noto Sans Symbols 2 (Engineering-Notes, Chromium references).
- **Reference pages:** `40-font-face` (the icon font after a WOFF2 source and a missing file, its spaces from the next family, an icon from `::before`, a `local()` face) at ratios 1, 1.5 and 2, and `41-fallback` (symbols outside Liberation in Liberation Sans and Mono text, one outside the BMP). Their frames on lavapipe: 40 at 1.035% of pixels over 8 and 0.048% over 32, at 1.5 0.731% and 0.032%, at 2 0.579% and 0.048%; 41 at 1.150% and 0.093% (budgets 2% and 0.2%), the differences on glyph edges only, as on other text; geometry exact at every ratio.
- **Gate:** `Test` (the tree checks clean; `BlazorNative.Tests` 1,842 passed, after HM1, HM2 and N1); `UiReferenceCheck` 67 of 67 match, the 63 earlier references (`39-frames` among them) unchanged with the symbols face in Chromium's fonts; the text references run by hand: `fonts` gains Noto Sans Symbols 2, `shaping` and `breaks` gain the new pages' texts and those of `35`–`39`, which they had missed (Engineering-Notes), every older entry unchanged; the font, shaper and rasteriser tests pass on the new face. htmlview showed `40-font-face` in a Wayland window at ratio 2 (RADV), the icons drawn; system fallback on this machine drew ✓ ★ ➤ ⌘ from Adwaita Mono with the vendored faces cut to Liberation. UiDemo ran 5 s in a window, unchanged (nothing typed or clicked: the sandbox sends no input). `Pack` puts the symbols face and its notice in `BlazorNative.App`'s `fonts/`; os.net's tiers were not run from this worktree (its feed is the main checkout's packages).
- **Shared files touched beyond the text slice and the CSS parser:** `1-engine/common/BlazorNative/layout/ITextPort.cs` (`GlyphName`, `ForDocument`, a remark on glyph ids), `paint/DisplayListDump.cs` (glyphs by `GlyphName`), `view/DocumentLoader.cs` (sheets' locations, a framed document's faces), `3-framework/common/BlazorNative.App/Hosting.cs` (sheets' locations, `FontScope`) and `UiHost.cs` (system fallback); the reference harness's ratio list.
