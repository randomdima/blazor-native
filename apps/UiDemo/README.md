# uidemo

uidemo is a tour of desktop UI built with Razor components. It has tabs of dashboards, forms, data, widgets, events, scrolling and tests.

It does not use a browser, WebView or JavaScript. Its own HTML and CSS engine draws everything through Vulkan.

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
- **Input matrix:** a grid of up to 100 × 100 fields that take numbers, with the totals of each row, each column and the whole kept as you type. The engine has no number input yet, so these are text fields: a value is read with a dot for decimals and no group separators, and a cell that is not a number is outlined in red and left out of the totals. Buttons fill the grid with random numbers, clear it, and build it at another size.
- **Pointer-driven styles:** an area whose colour, needle, dot and field of small arrows follow the pointer. With the keyboard, focus the area and use the arrow keys (Shift moves further); Escape puts it back. The small arrows either all turn with the needle, from one custom property, or each point at the cursor, from a style computed for each.

Each control's change is measured as it is drawn. The box above the scenario shows what it cost: Razor's handling of the event (the components it rendered again and the edits it made to the page), then the engine's time for style, layout and paint, the elements restyled, the boxes laid out and painted, and the memory allocated. While the pointer moves, the box shows the last move once the pointer rests.

The figures come from the engine's diagnostics, which are off in every app unless turned on. uidemo turns them on in the first line of `Program.cs` (`PerformanceDiagnostics.Enable()`). Without that line, the box says what is missing instead of showing figures. Diagnostics can also be turned on from outside the app: set the `BlazorNative.Diagnostics` switch in the project's runtime config (`<RuntimeHostConfigurationOption Include="BlazorNative.Diagnostics" Value="true" />` in the project file), or set the environment variable `BLAZOR_NATIVE_DIAGNOSTICS=1`. Measuring costs a little time on every change, so an app you ship should leave them off.

## Requirements

- **The .NET 11 runtimes.** Install both:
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

To stop the app, close the window or press Ctrl+C in the terminal.

If something the app needs is missing, the app says what is missing and how to install it, then stops. This covers Vulkan, the GPU driver, the desktop session, and the Wayland or X11 libraries.

To list everything the app found, set `BLAZOR_NATIVE_CHECK=1` before starting it:
- on Linux: `BLAZOR_NATIVE_CHECK=1 dotnet uidemo.dll`;
- on Windows: `set BLAZOR_NATIVE_CHECK=1` first, then start the app.

## Android (preview)

uidemo also comes as an APK (`uidemo-….apk`) for Android 10 or later on a 64-bit phone with Vulkan 1.1. Install it, allowing installs from unknown sources when asked.

Tap to click, drag or fling to scroll, swipe sideways over a tab's content to switch tabs. The keyboard opens in a text field, without suggestions or autocorrect. Leaving the app restarts it. Tap with three fingers to share the app's log, with its performance figures, for a report.

## Known limitations

- **Windows:** the window's content does not update while you drag or resize it.
- **High-DPI screens (scaling above 100 %):** text is not sharp.
- **Copy and paste** works only inside the app.
- **Typing:** dead keys, compose sequences and input methods are not supported.

## Licences

The fonts in `fonts/` are the Liberation fonts, under the SIL Open Font License (`fonts/LICENSE`).
