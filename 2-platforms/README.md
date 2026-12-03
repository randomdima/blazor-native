# 2-platforms — the platform seam and the platforms

What an app needs of its OS: a window or surface for Vulkan, input, the display's scale and rate. Depends on 1-engine (layers: [Structure-Plan.md](../common/Structure-Plan.md)).

| Slice | Holds | State |
| --- | --- | --- |
| [common/](common/) | `BlazorNative.Platform`: the seam (`UiPlatform`, `UiRequirement`), frame pacing, keysyms, touch gestures | |
| [wayland/](wayland/) | `BlazorNative.Platform.Wayland`; `tools/wayland-info.cs` (the compositor's globals and outputs) | runs; tested here |
| [win32/](win32/) | `BlazorNative.Platform.Win32` | never run (Tech-Debt W1) |
| [x11/](x11/) | `BlazorNative.Platform.X11` | never run (W20) |
| [headless/](headless/) | `BlazorNative.Platform.Headless`: no window, frames drawn off screen through Vulkan, no input (`BLAZOR_NATIVE_PLATFORM=Headless`); app runs in tests and gates | runs; tested here |
| [android/](android/) | `BlazorNative.Platform.Android`; its APK host is in [4-apps/android](../4-apps/android/) | run by hand on an Android 10 and an Android 13+ phone (W22) |

os.net's platform, `BlazorNative.Platform.OsNet`, ships with os.net. Plan: [Cross-Platform-Plan.md](Cross-Platform-Plan.md).
