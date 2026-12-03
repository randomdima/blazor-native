# Third-party notices

Blazor Native builds on the components below. Each is used under its own license.

| Component | Version | License | How it is used |
|---|---|---|---|
| [Liberation fonts](https://github.com/liberationfonts/liberation-fonts) | 2.1.5 | SIL OFL 1.1 | `1-engine/text/fonts`: Liberation Sans Regular, Bold, Italic and Bold Italic and Liberation Mono Regular, unmodified, the UI engine's default fonts; its license is [1-engine/text/fonts/LICENSE](1-engine/text/fonts/LICENSE). |
| [Noto Sans Symbols 2](https://github.com/notofonts/symbols) | 2.008 | SIL OFL 1.1 | `1-engine/text/fonts/NotoSansSymbols2-Regular.ttf`, unmodified, the symbols face of font fallback; its license follows Liberation's in [1-engine/text/fonts/LICENSE](1-engine/text/fonts/LICENSE). Copyright 2022 The Noto Project Authors. |
| [Font Awesome Free](https://github.com/FortAwesome/Font-Awesome) | 6.7.2 | SIL OFL 1.1 (its fonts) | `1-engine/common/tests/reference/pages/fa-solid-900.ttf`, unmodified, the icon font of a reference page; test data, never shipped. Its license is [fa-solid-900.LICENSE.txt](1-engine/common/tests/reference/pages/fa-solid-900.LICENSE.txt). Copyright (c) 2024 Fonticons, Inc., Reserved Font Name "Font Awesome". |
| [HTML Living Standard](https://html.spec.whatwg.org/multipage/named-characters.html) named character references | entities.json (frozen) | CC BY 4.0 (WHATWG) | `1-engine/common/BlazorNative/markup/entities.txt`, the list vendored as plain text (2,231 references), from which `1-engine/common/tools/BlazorNative.Generators` generates `Entities`: the names and characters of the 2,125 references that end in ';'. Copyright © WHATWG (Apple, Google, Mozilla, Microsoft); licensed under a Creative Commons Attribution 4.0 International License. |
| [Unicode Character Database](https://www.unicode.org/ucd/) | 17.0.0, as ICU 78 carries it | Unicode License v3 | `1-engine/text/BlazorNative.Text/line-break.txt`, snapshotted from ICU by `1-engine/text/tools/snapshot-unicode.cs`, from which `1-engine/common/tools/BlazorNative.Generators` generates `LineBreakData`: each code point's Line_Break class, and the East_Asian_Width, General_Category and Extended_Pictographic values UAX #14's rules test. Copyright © 1991-2025 Unicode, Inc. |
| [font-rs](https://github.com/raphlinus/font-rs) | (read, not copied) | Apache-2.0 / MIT | The method of `1-engine/text/BlazorNative.Text/GlyphRasterizer.cs`: signed area and cover accumulated per pixel, then summed along rows. Written from its description and code, not vendored. |
| [Vortice.Vulkan](https://github.com/amerkoleci/Vortice.Vulkan) | 3.4.0 (NuGet) | MIT | The .NET Vulkan binding the renderer (`1-engine/vulkan/BlazorNative.Vulkan`) uses unmodified; it ships beside every app. |
| [Roslyn](https://github.com/dotnet/roslyn) (`Microsoft.CodeAnalysis.CSharp`) | 4.14.0 (NuGet) | MIT | The compiler API `1-engine/common/tools/BlazorNative.Generators` is built against; at build time only, nothing of it ships. |
| [ASP.NET Core](https://github.com/dotnet/aspnetcore) (`Microsoft.AspNetCore.Components`) | 11.0.0 | MIT | The Razor component model `BlazorNative.Components` renders, from the shared framework on desktops and as packages in an Android APK (`4-apps/android/AndroidHost`). |

## Vortice.Vulkan

```
MIT License

Copyright (c) Amer Koleci and Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
