# Vendored fonts

The UI engine's default fonts (UI-Engine-Plan.md §4.6): Liberation Sans Regular, Bold, Italic and Bold Italic, and Liberation Mono Regular, version 2.1.5. They are the TrueType files Fedora ships in `liberation-sans-fonts-2.1.5` and `liberation-mono-fonts-2.1.5`, built from the [upstream sources](https://github.com/liberationfonts/liberation-fonts), and they are unmodified.

They are metric-compatible with Arial and Courier New, so pages written for those lay out the same. They have TrueType outlines (`glyf`) and `kern`, `GPOS`, `GSUB` and `GDEF` tables (Liberation Mono has no `kern`).

Noto Sans Symbols 2 Regular, version 2.008, is the symbols face of font fallback (Hosting-Model-Plan HM7, Tech-Debt E6): arrows, dingbats, geometric shapes, miscellaneous symbols, chess and cards, Braille, which Liberation lacks. It is the file of [Google Fonts](https://github.com/google/fonts/tree/main/ofl/notosanssymbols2) (`ofl/notosanssymbols2`, built from [notofonts/symbols](https://github.com/notofonts/symbols) at `25b00f0d`), unmodified, with TrueType outlines. Its emoji-like characters draw in outline, not colour.

| File | SHA-256 |
|---|---|
| `LiberationSans-Regular.ttf` | `76d04c18ea243f426b7de1f3ad208e927008f961dc5945e5aad352d0dfde8ee8` |
| `LiberationSans-Bold.ttf` | `788abee4c806d660e8aee46689dd8540cd4bb98da03dcc9d171ce3efd99a9173` |
| `LiberationSans-Italic.ttf` | `e5bae5c4cde31f22142753855f4f8fb86da6ff39955ed3c0a11248b0d16948b0` |
| `LiberationSans-BoldItalic.ttf` | `698da70fc191cc5f33ad4d6d3fe830fe4624b898ea2e3169955928b7c491f1ee` |
| `LiberationMono-Regular.ttf` | `f2b83c763e8afd21709333370bed4774337fae82267937e2b5aea7e2fbd922c1` |
| `NotoSansSymbols2-Regular.ttf` | `7d5fb73b7ca67a6798101741f5d280a3d016a56a197afcd4199dbb57b4b82a21` |

All are licensed under the SIL Open Font License 1.1 (`LICENSE`: the Liberation packages' license file, then Noto Sans Symbols 2's `OFL.txt`). The Reserved Font Names are "Liberation", "Arimo", "Tinos" and "Cousine"; Noto Sans Symbols 2 reserves none. Further families and scripts are added later as files beside these; every face here is in every app that names none (`BlazorNativeFonts`), and in Chromium's references through their fontconfig file, so fallback picks the same face in both.
