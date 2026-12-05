# uidemo

uidemo is a tour of desktop UI built with Razor components. It has tabs of dashboards, forms, data, widgets, events, scrolling, tests, and the ways it runs (Modes).

It does not use a browser, WebView or JavaScript. Its own HTML and CSS engine draws everything through Vulkan. While it runs, browsers can show and use its page too (the web mirror), and the same components also build as a Blazor WebAssembly app that runs in any browser (below, "Ways to run").

The same files run on Linux and on Windows.

The layout adapts to the window: below about 960 px wide, side panes move under the main one. Below about 640 px (a phone), the paddings shrink, form rows and plans stack, the grid hides its Kind and Memory columns, which the details pane still shows, and the Tests tab's list of scenarios goes above the scenario. On a short window, such as a phone held sideways, the header and tabs scroll away with the page.

## The Tests tab

The Tests tab holds the scenarios the engine's performance work was tested and measured with. Pick one from the list on the left; it is built only while it is shown.

- **Large list:** 10,000 rows to edit, highlight, append to, prepend to, shuffle and empty.
- **Restyle reach:** over 2,000 elements, and changes that restyle all of them, a few, or one.
- **Structural selectors:** a striped list with items inserted, removed, marked and emptied.
- **Animations:** a delayed transition, steps, a transform, a gradient, and children following an animated parent.
- **Paint features:** gradients, a sticky header, transforms, border styles and shadows.
- **Nested flex:** rows and columns four deep, whose content grows.
- **Rich text:** 1,200 inline elements broken into lines at three widths.
- **Positioned boxes:** boxes placed by percentages and insets in a container of three widths.
- **Input matrix:** a grid of fields that take numbers, with the totals of each row, each column and the whole kept as you type. Type the number of rows (1 to 1,000,000) and columns (1 to 100) and press Enter or leave the field: the grid is built at that size; a size that is not a whole number in range is outlined in red and builds nothing. The engine has no number input yet, so the cells are text fields: a value is read with a dot for decimals and no group separators, and a cell that is not a number is outlined in red and left out of the totals. Buttons fill the grid with random numbers and clear it.
- **Pointer-driven styles:** an area whose dot and field of small arrows point at the pointer. Type how many arrows (1 to 1,000,000) and press Enter or leave the field: the arrows are laid out in rows and columns of square cells, each arrow as long as its cell, and the whole field is scaled as one so that all of them fit the area, smaller the more there are and evenly spaced at any size. Two ways, by the buttons above the area. **Pure CSS** runs no C# on a move: 128 × 48 invisible zones lie over the area (8–10 px each), the hovered zone's column and row rules give the field its centre as the cursor (`.pzcC:hover ~ .ptrfield`, `.pzrR:hover ~ .ptrfield`), and each arrow turns toward it by `atan2()` in the stylesheet, from its own position set once when the field is built; so the arrows point at the middle of the zone under the pointer. The arrow keys do nothing there, as CSS cannot see a cursor only C# knows. **Inline styles** compute each arrow's turn in C#, toward the pointer itself; with the keyboard, focus the area and use the arrow keys (Shift moves further); Escape puts it back.

Every cell and arrow is a real element, styled and laid out, with nothing left out of view to save work, so large sizes show what they cost in the figures box. On a 2026 desktop, 100,000 rows of 10 fields take about 7 s and 4 GB to build and over a second a keystroke, and a million rows need more memory than the machine has; a million arrows take about 8 s and 3.4 GB to build and about 8 s a move in pure CSS (6 s by inline styles), measured before Performance-Plan.md P18–P21, which took a move at 100,000 arrows from 1.0 to 0.49 s in pure CSS and from 0.78 to 0.27 s by inline styles.

Each control's change is measured as it is drawn. The box above the scenario shows what it cost: Razor's handling of the event (the components it rendered again and the edits it made to the page), then the engine's time for style, layout and paint, the elements restyled, the boxes laid out and painted, and the memory allocated. While the pointer moves, the box shows the last move once the pointer rests.

The figures come from the engine's diagnostics, which are off in every app unless turned on. uidemo turns them on in the first line of its native startup (`PerformanceDiagnostics.Enable()` in `Program.Native.cs`). Without that line, the box says what is missing instead of showing figures. Diagnostics can also be turned on from outside the app: set the `BlazorNative.Diagnostics` switch in the project's runtime config (`<RuntimeHostConfigurationOption Include="BlazorNative.Diagnostics" Value="true" />` in the project file), or set the environment variable `BLAZOR_NATIVE_DIAGNOSTICS=1`. Measuring costs a little time on every change, so an app you ship should leave them off.

## Requirements

- **The .NET 11 runtimes,** except for a build whose name ends in `-aot`: that one is compiled ahead of time into one program and needs no .NET installed. Otherwise install both:
  - the .NET Runtime 11;
  - the ASP.NET Core Runtime 11.

  Both are on Microsoft's .NET download page. Run `dotnet --list-runtimes` to check: it should list both `Microsoft.NETCore.App 11.0.x` and `Microsoft.AspNetCore.App 11.0.x`.
- **A GPU driver with Vulkan.** Current AMD, NVIDIA and Intel drivers include it.
- **Windows:** Windows 10 or 11, x64.
- **Linux:** a desktop session, either Wayland (GNOME, KDE) or X11 (Xfce, MATE, Cinnamon).

## Running

Unpack the archive. Then, in a terminal in the unpacked folder, run:

```
dotnet uidemo.dll
```

A build whose name ends in `-aot` is started as a program instead: `./uidemo` on Linux, `uidemo.exe` on Windows. Keep `appsettings.json` and the `fonts` and `wwwroot` folders next to it.

To stop the app, close the window or press Ctrl+C in the terminal.

If something the app needs is missing, the app says what is missing and how to install it, then stops. This covers Vulkan, the GPU driver, the desktop session, and the Wayland or X11 libraries.

To list everything the app found, set `BLAZOR_NATIVE_CHECK=1` before starting it:
- on Linux: `BLAZOR_NATIVE_CHECK=1 dotnet uidemo.dll` (`BLAZOR_NATIVE_CHECK=1 ./uidemo` for an `-aot` build);
- on Windows: `set BLAZOR_NATIVE_CHECK=1` first, then start the app.

## Ways to run

The Modes tab shows how the running app was started, the web mirror's address and how many browsers are viewing it, and these commands. The header shows the short form on every tab. Commands are for Linux; on Windows, `set NAME=value` first, then start the app.

| Way | Command | What you get | Off |
|---|---|---|---|
| Native window | `dotnet uidemo.dll` (`./uidemo` for an `-aot` build) | The app in its window, drawn through Vulkan. | Close the window or press Ctrl+C. |
| Web mirror | On with every native run | The app prints `uidemo: web mirror at http://127.0.0.1:PORT/`. Open that URL in a browser on the same machine: it shows the app's page live, and a click, a typed value or a key there acts on the app. Every browser and the window share one session. | `BLAZOR_NATIVE_WEB_MIRROR=off dotnet uidemo.dll`, or `BlazorNative__WebMirror__Enabled=false` |
| Web mirror at a fixed port | `BLAZOR_NATIVE_WEB_MIRROR=127.0.0.1:8123 dotnet uidemo.dll`, or `dotnet uidemo.dll --BlazorNative:WebMirror:Port=8123` | As above, at `http://127.0.0.1:8123/`. | As above. |
| Web mirror for other machines | `BLAZOR_NATIVE_WEB_MIRROR=0.0.0.0:8123 dotnet uidemo.dll` | Every network interface; the app prints this machine's addresses. | As above. |
| Headless, a server for browsers | `BLAZOR_NATIVE_PLATFORM=Headless dotnet uidemo.dll`, or `BlazorNative__Platform=Headless` | No window: the app draws off screen and browsers use it through the mirror. Needs Vulkan, not a desktop session. | Ctrl+C. |
| WebAssembly | Built from the source (below) | The same components running in the browser itself, each browser tab a session of its own; nothing native runs. | |
| All at once | A WebAssembly build's `wwwroot` folder in `web/wwwroot` beside the app, then `dotnet uidemo.dll` | The window, the mirror, and the WebAssembly app at `http://127.0.0.1:PORT/web/` on the mirror's address. | Each as above. |

The mirror has no login: anyone who can reach its address and port can see and use the app, and traffic is plain HTTP. That is why uidemo listens on this machine only (127.0.0.1) unless told otherwise.

How it runs is its configuration, each later source winning: `appsettings.json` next to the app (uidemo's says `"BlazorNative": { "WebMirror": { "Address": "127.0.0.1" } }`; without the file the mirror would listen on every interface), environment variables (`BlazorNative__WebMirror__Port=8123`, `__` for `:`), then the command line (`--BlazorNative:WebMirror:Enabled=false`). The settings are `BlazorNative:Platform` (`Headless`, or a desktop's), `BlazorNative:StartPath` (a route to start at), and the mirror's `Enabled`, `Address`, `Port`, `WebAppFolder` and limits under `BlazorNative:WebMirror`. The older variables still work as aliases: `BLAZOR_NATIVE_PLATFORM`, `BLAZOR_NATIVE_START`, and `BLAZOR_NATIVE_WEB_MIRROR`, which takes `off`, `on`, a port (`8123`), or an address and port (`127.0.0.1:8123`, `[::1]:8123`, `0.0.0.0:8123`). They win over what the app's startup sets, but only turn off or move a mirror the app offers: an app whose startup does not call `AddWebMirror` has none, whatever is set.

From the source (the Blazor Native SDK's uidemo project, or the repository's `4-apps/uidemo/UiDemo`), in the project's folder:

- **Native, with the mirror:** `dotnet run -c Release`; add `BLAZOR_NATIVE_PLATFORM=Headless` before it for no window.
- **WebAssembly:** `dotnet publish -c Release -p:BlazorNative=false -o out-web`, then serve `out-web/wwwroot` with any static file server.
- **All at once:** `dotnet run -c Release -p:UiDemoWeb=true`. The native build also publishes the WebAssembly build into `web/` beside it, and the mirror serves it at `/web/`.
- **Without the mirror:** at run time `BLAZOR_NATIVE_WEB_MIRROR=off` or `BlazorNative__WebMirror__Enabled=false`; for every run, `"Enabled": false` in `appsettings.json`; in code, remove the `AddWebMirror` call from `Program.Native.cs`.
- **The startup:** `Program.cs` holds what both builds start with; `Program.Native.cs` compiles only in the native build, `Program.Web.cs` only in the WebAssembly one (as do `EngineServices.Native.cs` and `BrowserServices.Web.cs`).
- **The files:** `app/` holds the startup, the services, the tab panel, `_Imports.razor` and `appsettings.json` (copied beside the app); `tabs/` the tabs; `scenarios/` the Tests tab and its scenarios, but for `pointer/` and `matrix/`, the two with components of their own; `wwwroot/` the host page and stylesheets. The project compiles every component as if it sat at its root (its `Content` items' `Link`), so all are in the namespace `UiDemo` and the one `_Imports.razor` applies to them all.

## Android (preview)

uidemo also comes as an APK (`uidemo-….apk`) for Android 10 or later on a 64-bit phone with Vulkan 1.1. Install it, allowing installs from unknown sources when asked.

Tap to click, drag or fling to scroll, swipe sideways over a tab's content to switch tabs. The keyboard opens in a text field, without suggestions or autocorrect. Leaving the app restarts it. Tap with three fingers to share the app's log, with its performance figures, for a report.

## Known limitations

- **Windows:** the window's content does not update while you drag or resize it.
- **High-DPI screens (scaling above 100 %):** on Linux under Wayland the app draws at the screen's scale, and text is sharp. On Windows, on X11 and on Android it draws at 100 %, so it looks small or is enlarged by the system and soft.
- **Copy and paste** works only inside the app.
- **Typing:** input methods (for Chinese, Japanese or Korean) are not supported. Dead keys and compose sequences are supported under Wayland, not on X11.

## Licences

The fonts in `fonts/` are the Liberation fonts, under the SIL Open Font License (`fonts/LICENSE`).
