# shell — apps as views

`Shell` (`shell`) shows other apps' pages in a strip of tabs, each tab an `iframe` whose `src` is `/apps/{name}/`. Each app is a stock Blazor app started by its own startup as a view of the shell's page instead of a window (Mirror-Plan N6, `UiViewConnection`), in a load context of its own in the shell's process. Its title and icon are the app's (`PageTitle`, `link rel="icon"`); a tab closes from the shell (its ×, Ctrl+W) or from the app; Ctrl+Tab and Ctrl+Shift+Tab switch tabs wherever the focus is.

The page (`ShellPage.razor`) is HTML, CSS and `iframe`s; what it needs beyond them is its own interface, `IAppViews`, implemented at native startup (`NativeAppViews`).

`Counter` (`counter`) is a small app shaped as `dotnet new blazor`'s, with its sheet and icon in `wwwroot`: `dotnet build/bin/Counter/Release/net11.0/counter.dll` opens it in a window.

## Running

```sh
dotnet build BlazorNative.proj                      # builds UiDemo, Counter and the shell
dotnet build/bin/Shell/Release/net11.0/shell.dll    # uidemo and counter, found beside the shell's build
dotnet build/bin/Shell/Release/net11.0/shell.dll --Apps:uidemo=PATH/uidemo.dll --Apps:counter=PATH/counter.dll
```

`--Seconds=N` ends it after N seconds. Its startup offers the web mirror off (`AddWebMirror(options => options.Enabled = false)`): `BLAZOR_NATIVE_WEB_MIRROR=on` (or `address:port`; or `--BlazorNative:WebMirror:Enabled=true`) serves it to browsers, each view a frame there (Web-Mirror-Plan WM5). Off screen: `BLAZOR_NATIVE_PLATFORM=Headless BLAZOR_NATIVE_HEADLESS_PNG=shell.png` (no input reaches it there).
