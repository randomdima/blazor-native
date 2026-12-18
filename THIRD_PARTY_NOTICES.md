# Third-party notices

Blazor Native builds on the components below. Each is used under its own license.

| Component | Version | License | How it is used |
|---|---|---|---|
| [Liberation fonts](https://github.com/liberationfonts/liberation-fonts) | 2.1.5 | SIL OFL 1.1 | `1-engine/text/fonts`: Liberation Sans Regular, Bold, Italic and Bold Italic and Liberation Mono Regular, unmodified, the UI engine's default fonts; its license is [1-engine/text/fonts/LICENSE](1-engine/text/fonts/LICENSE). |
| [Noto Sans Symbols 2](https://github.com/notofonts/symbols) | 2.008 | SIL OFL 1.1 | `1-engine/text/fonts/NotoSansSymbols2-Regular.ttf`, unmodified, the symbols face of font fallback; its license follows Liberation's in [1-engine/text/fonts/LICENSE](1-engine/text/fonts/LICENSE). Copyright 2022 The Noto Project Authors. |
| [Font Awesome Free](https://github.com/FortAwesome/Font-Awesome) | 6.7.2 | SIL OFL 1.1 (its fonts) | `1-engine/common/tests/reference/pages/fa-solid-900.ttf`, unmodified, the icon font of a reference page; test data, never shipped. Its license is [fa-solid-900.LICENSE.txt](1-engine/common/tests/reference/pages/fa-solid-900.LICENSE.txt). Copyright (c) 2024 Fonticons, Inc., Reserved Font Name "Font Awesome". |
| [HTML Living Standard](https://html.spec.whatwg.org/multipage/named-characters.html) named character references | entities.json (frozen) | CC BY 4.0 (WHATWG) | `1-engine/common/BlazorNative/markup/entities.txt`, the list vendored as plain text (2,231 references), from which `1-engine/common/tools/BlazorNative.Generators` generates `Entities`: the names and characters of the 2,125 references that end in ';', and of the 106 that HTML also takes without it (the HTML parser's legacy references). Copyright © WHATWG (Apple, Google, Mozilla, Microsoft); licensed under a Creative Commons Attribution 4.0 International License. |
| [Unicode Character Database](https://www.unicode.org/ucd/) | 17.0.0, as ICU 78 carries it | Unicode License v3 | `1-engine/text/BlazorNative.Text/line-break.txt`, snapshotted from ICU by `1-engine/text/tools/snapshot-unicode.cs`, from which `1-engine/common/tools/BlazorNative.Generators` generates `LineBreakData`: each code point's Line_Break class, and the East_Asian_Width, General_Category and Extended_Pictographic values UAX #14's rules test. Copyright © 1991-2025 Unicode, Inc. |
| [font-rs](https://github.com/raphlinus/font-rs) | (read, not copied) | Apache-2.0 / MIT | The method of `1-engine/text/BlazorNative.Text/GlyphRasterizer.cs`: signed area and cover accumulated per pixel, then summed along rows. Written from its description and code, not vendored. |
| [RFC 6386](https://www.rfc-editor.org/rfc/rfc6386) (VP8) and [RFC 9649](https://www.rfc-editor.org/rfc/rfc9649) (WebP) | 2011, 2024 | BSD-3-Clause (IETF Trust Legal Provisions §4.e, for their code components) | Tables transcribed, not code ported: `1-engine/common/BlazorNative/paint/codecs/Vp8Tables.cs` holds RFC 6386's subblock mode probabilities (§11.5), coefficient update probabilities (§13.4), default coefficient probabilities (§13.5) and quantiser steps (§14.1), and `Vp8LDecoder.cs` RFC 9649's distance map (§3.6.2.2.1), each a code block of its RFC. The decoders are written from the RFCs' text; RFC 6386's reference decoder source (its §20) was not read. Copyright (c) 2011 and 2024 IETF Trust and the persons identified as the document authors; the licence is below. |
| [Chromium](https://chromium.googlesource.com/chromium/src) (Blink's TableNG: `third_party/blink/renderer/core/layout/table`, `core/paint/table_painters.cc`) | main, read 2026-12-03 | BSD-3-Clause | Ported, not vendored: `1-engine/common/BlazorNative/layout/TableLayout.cs` and `TableGrid.cs` follow its column constraints, width distribution, row and section height distribution and collapsed-border resolution, and `1-engine/common/BlazorNative/paint/display/Painter.Tables.cs` its collapsed-border joints, so tables lay out as the oracle does. Copyright 2020 The Chromium Authors; its licence is below. |
| [Bootstrap](https://getbootstrap.com/) | 5.3.8 | MIT | The subset of `bootstrap.min.css` that `1-engine/common/tests/reference/pages/48-bootstrap-tables.html` vendors, with its notice, as the stock Blazor template ships it; test data, never shipped. Copyright 2011-2025 The Bootstrap Authors. |
| [AngleSharp](https://github.com/AngleSharp/AngleSharp) (`src/AngleSharp/Html/Parser/HtmlDomBuilder.cs`, `HtmlTokenizer.cs`, `HtmlForeignExtensions.cs`) | main at 13d0c57, read 2026-12-12 | MIT | Ported, not vendored: `1-engine/web/BlazorNative.Html/tree` follows its tree builder (the insertion modes, the adoption agency, foster parenting, the stack and the list of active formatting elements, the foreign-content tables) onto the engine's DOM, and `tokenizer/` its tokenizer's structure (Web-Pages-Plan WE2). Copyright (c) 2013 - 2026 AngleSharp; its licence is below. |
| [html5lib-tests](https://github.com/html5lib/html5lib-tests) | 9329e64 | MIT | Test data, never shipped: its tokenizer, tree-construction and encoding suites, fetched at build time by the `Html5Lib` target into `build/deps/html5lib-tests` and run by `1-engine/web/tests/Html5LibTests`. Copyright (c) 2006-2013 James Graham, Geoffrey Sneddon, and other contributors. |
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

## Chromium

```
Copyright 2015 The Chromium Authors

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * Neither the name of Google LLC nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## RFC 6386 and RFC 9649 (IETF Trust)

```
Copyright (c) 2011, 2024 IETF Trust and the persons identified as the
document authors. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

- Redistributions of source code must retain the above copyright notice,
  this list of conditions and the following disclaimer.

- Redistributions in binary form must reproduce the above copyright notice,
  this list of conditions and the following disclaimer in the documentation
  and/or other materials provided with the distribution.

- Neither the name of Internet Society, IETF or IETF Trust, nor the names of
  specific contributors, may be used to endorse or promote products derived
  from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE
LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
POSSIBILITY OF SUCH DAMAGE.
```

## AngleSharp

```
The MIT License (MIT)

Copyright (c) 2013 - 2026 AngleSharp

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
