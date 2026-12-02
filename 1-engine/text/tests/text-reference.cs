#!/usr/bin/env -S dotnet run --file
// The UI engine's text references (UI-Engine-Plan.md §9, U1.4), made on the host with the libraries it has: HarfBuzz for
// font metrics, glyph outlines and shaping. Called through function pointers; nothing of them is linked into the engine.
//
//   1-engine/text/tests/text-reference.cs fonts     write 1-engine/text/tests/FONT.json for each vendored font: metrics, and for the
//                                     characters below their glyph, advance, extents and outline (font units)
//   1-engine/text/tests/text-reference.cs shaping   write 1-engine/text/tests/shaping.json: HarfBuzz's shaping (default features, Latin,
//                                     left to right) of every text of the reference pages and of kerning probes, in each font
//   1-engine/text/tests/text-reference.cs masks     write 1-engine/text/tests/masks.json: FreeType's unhinted grayscale masks (its
//                                     smooth rasteriser, as Skia uses it) of some glyphs at a few sizes, at whole-pixel origins
//   1-engine/text/tests/text-reference.cs breaks    write 1-engine/text/tests/breaks.json: ICU's line-break opportunities (UAX #14, as
//                                     Chromium breaks lines) in the reference pages' texts, every pair of classes, and probes

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

string[] commands = ["fonts", "shaping", "breaks", "masks"];
if (args.Length != 1 || !commands.Contains(args[0]))
{
    Console.WriteLine("usage: 1-engine/text/tests/text-reference.cs fonts|shaping|breaks|masks");
    return 2;
}
switch (args[0])
{
    case "fonts":
        TextReference.Fonts();
        break;
    case "shaping":
        TextReference.Shaping();
        break;
    case "breaks":
        TextReference.Breaks();
        break;
    case "masks":
        TextReference.Masks();
        break;
}
return 0;

static unsafe class TextReference
{
    private static readonly string Root = RepositoryRoot();
    private static readonly string FontsFolder = Path.Combine(Root, "1-engine/text/fonts");
    private static readonly string Out = Path.Combine(Root, "1-engine/text/tests");

    // ASCII, Latin-1 (accented letters are composite glyphs in these fonts), and the punctuation UI text uses.
    private static readonly int[] Characters =
    [
        .. Enumerable.Range(0x20, 0x7F - 0x20), .. Enumerable.Range(0xA0, 0x100 - 0xA0),
        0x2013, 0x2014, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2026, 0x20AC, 0x2122, 0x2190, 0x2192, 0x0152, 0x0153, 0x0131,
    ];

    private static readonly string[] Probes =
    [
        "AVA To Wa Ty Yo LT P. r, f) ff fi fl ffi", "Kerning pairs: AVA, To, Wa, Ty; Av Aw Ay F. L' T- V; W: Y,",
        "été naïve Ångström — “quoted” … €9.99", "0123456789 +-*/=<> ()[]{}",
    ];

    private static readonly string[] BreakProbes =
    [
        "e.g. well-formed, ready-made words", "$(12.50)% 1,000.00 -5 +3 10 km", "“quoted” «guillemets» (paren) [sq]",
        "a/b c:d e;f g!h i?j", "x—y x — y x–y", "http://example.com/a-b_c?d=e", "中文漢字 、。",
        "ภาษาไทย", "\U0001F600\U0001F44D\U0001F3FD \U0001F1EB\U0001F1F7\U0001F1EB\U0001F1F7",
        "a​b a⁠b a­b", "1.5em 3-4 #5 @6 ~7", "'single' \"double\" it's",
    ];

    private static readonly string[] MaskFonts = ["LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf", "LiberationMono-Regular.ttf"];
    private const string MaskText = "AaBgjQ@&%é—";
    private static readonly int[] MaskSizes = [12, 16, 24];

    private static nint harfBuzz;

    private static nint HarfBuzz => harfBuzz != 0 ? harfBuzz : harfBuzz = NativeLibrary.Load("libharfbuzz.so.0");

    private static nint Hb(string name) => NativeLibrary.GetExport(HarfBuzz, name);

    private static string HarfBuzzVersion() => Marshal.PtrToStringUTF8(((delegate* unmanaged<nint>)Hb("hb_version_string"))());

    private static nint CreateFont(string path)
    {
        var blobFromFile = (delegate* unmanaged<byte*, nint>)Hb("hb_blob_create_from_file");
        var createFace = (delegate* unmanaged<nint, uint, nint>)Hb("hb_face_create");
        var createFont = (delegate* unmanaged<nint, nint>)Hb("hb_font_create");
        fixed (byte* name = Encoding.UTF8.GetBytes(path + "\0"))
            return createFont(createFace(blobFromFile(name), 0));
    }

    private static IEnumerable<string> FontFiles() =>
        Directory.GetFiles(FontsFolder, "*.ttf").Order(StringComparer.Ordinal);

    public static void Fonts()
    {
        Directory.CreateDirectory(Out);
        foreach (string path in FontFiles())
        {
            JsonObject reference = FontReference(path);
            string output = Path.Combine(Out, Path.GetFileNameWithoutExtension(path) + ".json");
            ReferenceJson.Write(output, reference);
            Console.WriteLine($"text-reference: {Path.GetRelativePath(Root, output)}: {reference["glyphs"].AsArray().Count} characters, upem {reference["upem"]}");
        }
    }

    private static readonly List<JsonNode> outline = [];

    private static JsonObject FontReference(string path)
    {
        var faceOf = (delegate* unmanaged<nint, nint>)Hb("hb_font_get_face");
        var upem = (delegate* unmanaged<nint, uint>)Hb("hb_face_get_upem");
        var glyphCount = (delegate* unmanaged<nint, uint>)Hb("hb_face_get_glyph_count");
        var nominalGlyph = (delegate* unmanaged<nint, uint, uint*, int>)Hb("hb_font_get_nominal_glyph");
        var advance = (delegate* unmanaged<nint, uint, int>)Hb("hb_font_get_glyph_h_advance");
        var glyphExtents = (delegate* unmanaged<nint, uint, GlyphExtents*, int>)Hb("hb_font_get_glyph_extents");
        var hExtents = (delegate* unmanaged<nint, FontExtents*, int>)Hb("hb_font_get_h_extents");
        var drawGlyph = (delegate* unmanaged<nint, uint, nint, nint, void>)Hb("hb_font_draw_glyph");

        nint font = CreateFont(path);                  // scale defaults to the upem: values are font units
        nint face = faceOf(font);
        FontExtents extents;
        hExtents(font, &extents);
        nint funcs = OutlineDrawer();
        var glyphs = new JsonArray();
        foreach (int code in Characters)
        {
            uint glyph = 0;
            if (nominalGlyph(font, (uint)code, &glyph) == 0)
            {
                glyphs.Add((JsonNode)new JsonObject { ["char"] = code, ["glyph"] = 0 });
                continue;
            }
            GlyphExtents box;
            glyphExtents(font, glyph, &box);
            outline.Clear();
            drawGlyph(font, glyph, funcs, 0);
            glyphs.Add((JsonNode)new JsonObject
            {
                ["char"] = code, ["glyph"] = glyph, ["advance"] = advance(font, glyph),
                ["extents"] = new JsonArray(box.XBearing, box.YBearing, box.Width, box.Height), ["outline"] = new JsonArray([.. outline]),
            });
        }
        return new JsonObject
        {
            ["font"] = Path.GetFileName(path), ["harfbuzz"] = HarfBuzzVersion(), ["upem"] = upem(face), ["glyph_count"] = glyphCount(face),
            ["h_extents"] = new JsonArray(extents.Ascender, extents.Descender, extents.LineGap), ["glyphs"] = glyphs,
        };
    }

    /// <summary>Draw funcs that append HarfBuzz's drawing of a glyph to <see cref="outline"/>: ["M", x, y], ["L", x, y], ["Q", cx, cy, x, y], ["Z"].</summary>
    private static nint OutlineDrawer()
    {
        nint funcs = ((delegate* unmanaged<nint>)Hb("hb_draw_funcs_create"))();
        void Set(string name, nint callback) => ((delegate* unmanaged<nint, nint, nint, nint, void>)Hb($"hb_draw_funcs_set_{name}_func"))(funcs, callback, 0, 0);
        Set("move_to", (nint)(delegate* unmanaged<nint, nint, nint, float, float, nint, void>)&MoveTo);
        Set("line_to", (nint)(delegate* unmanaged<nint, nint, nint, float, float, nint, void>)&LineTo);
        Set("quadratic_to", (nint)(delegate* unmanaged<nint, nint, nint, float, float, float, float, nint, void>)&QuadraticTo);
        Set("cubic_to", (nint)(delegate* unmanaged<nint, nint, nint, float, float, float, float, float, float, nint, void>)&CubicTo);
        Set("close_path", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&ClosePath);
        return funcs;
    }

    /// <summary>Python's round(): to the nearest whole number, halves to even.</summary>
    private static long Round(float value) => (long)Math.Round((double)value, MidpointRounding.ToEven);

    [UnmanagedCallersOnly]
    private static void MoveTo(nint funcs, nint data, nint state, float x, float y, nint user) => outline.Add(new JsonArray("M", Round(x), Round(y)));

    [UnmanagedCallersOnly]
    private static void LineTo(nint funcs, nint data, nint state, float x, float y, nint user) => outline.Add(new JsonArray("L", Round(x), Round(y)));

    [UnmanagedCallersOnly]
    private static void QuadraticTo(nint funcs, nint data, nint state, float cx, float cy, float x, float y, nint user) =>
        outline.Add(new JsonArray("Q", Round(cx), Round(cy), Round(x), Round(y)));

    [UnmanagedCallersOnly]
    private static void CubicTo(nint funcs, nint data, nint state, float c1x, float c1y, float c2x, float c2y, float x, float y, nint user) =>
        outline.Add(new JsonArray("C", Round(c1x), Round(c1y), Round(c2x), Round(c2y), Round(x), Round(y)));

    [UnmanagedCallersOnly]
    private static void ClosePath(nint funcs, nint data, nint state, nint user) => outline.Add(new JsonArray("Z"));

    /// <summary>The texts of the Chromium references' text nodes, each once, in file and document order.</summary>
    private static List<string> PageTexts()
    {
        var texts = new List<string>();
        string reference = Path.Combine(Root, "1-engine/common/tests/reference/expected");
        foreach (string name in Directory.GetFiles(reference).Select(Path.GetFileName).Order(StringComparer.Ordinal))
        {
            if (!name.EndsWith(".json", StringComparison.Ordinal) || name.EndsWith(".style.json", StringComparison.Ordinal) || name == "references.json")
                continue;
            foreach (JsonNode node in JsonNode.Parse(File.ReadAllText(Path.Combine(reference, name)))["nodes"].AsArray())
                if (node["text"] is JsonNode text)
                    texts.Add(text.GetValue<string>());
        }
        return texts.Distinct().ToList();
    }

    public static void Shaping()
    {
        var createBuffer = (delegate* unmanaged<nint>)Hb("hb_buffer_create");
        var addUtf16 = (delegate* unmanaged<nint, char*, int, uint, int, void>)Hb("hb_buffer_add_utf16");
        var guessProperties = (delegate* unmanaged<nint, void>)Hb("hb_buffer_guess_segment_properties");
        var destroyBuffer = (delegate* unmanaged<nint, void>)Hb("hb_buffer_destroy");
        var shape = (delegate* unmanaged<nint, nint, nint, uint, void>)Hb("hb_shape");
        var glyphInfos = (delegate* unmanaged<nint, uint*, GlyphInfo*>)Hb("hb_buffer_get_glyph_infos");
        var glyphPositions = (delegate* unmanaged<nint, uint*, GlyphPosition*>)Hb("hb_buffer_get_glyph_positions");

        List<string> texts = [.. Probes, .. PageTexts()];
        var fonts = new JsonObject();
        foreach (string path in FontFiles())
        {
            nint font = CreateFont(path);
            var runs = new JsonArray();
            foreach (string text in texts)
            {
                nint buffer = createBuffer();
                fixed (char* units = text)
                    addUtf16(buffer, units, text.Length, 0, text.Length);
                guessProperties(buffer);
                shape(font, buffer, 0, 0);
                uint count;
                GlyphInfo* infos = glyphInfos(buffer, &count);
                GlyphPosition* positions = glyphPositions(buffer, &count);
                var run = new JsonArray();
                for (int i = 0; i < count; i++)
                    run.Add((JsonNode)new JsonArray(infos[i].Codepoint, infos[i].Cluster, positions[i].XAdvance, positions[i].XOffset, positions[i].YOffset));
                runs.Add((JsonNode)run);
                destroyBuffer(buffer);
            }
            fonts[Path.GetFileName(path)] = runs;
        }
        string output = Path.Combine(Out, "shaping.json");
        ReferenceJson.Write(output, new JsonObject
        {
            ["harfbuzz"] = HarfBuzzVersion(), ["texts"] = new JsonArray([.. texts.Select(t => (JsonNode)t)]), ["fonts"] = fonts,
        });
        Console.WriteLine($"text-reference: {Path.GetRelativePath(Root, output)}: {texts.Count} texts in {fonts.Count} fonts");
    }

    public static void Breaks()
    {
        // ICU's exports carry its major version as a suffix (ubrk_open_78).
        string library = Directory.GetFiles("/usr/lib64", "libicuuc.so.*")
            .Where(p => Regex.IsMatch(Path.GetFileName(p), @"^libicuuc\.so\.[0-9]")).Order(StringComparer.Ordinal).First();
        string version = Regex.Match(library, @"\.so\.(\d+)").Groups[1].Value;
        nint icu = NativeLibrary.Load(library);
        nint Icu(string name) => NativeLibrary.GetExport(icu, $"{name}_{version}");
        var open = (delegate* unmanaged<int, byte*, char*, int, int*, nint>)Icu("ubrk_open");
        var next = (delegate* unmanaged<nint, int>)Icu("ubrk_next");
        var close = (delegate* unmanaged<nint, void>)Icu("ubrk_close");
        var property = (delegate* unmanaged<int, int, int>)Icu("u_getIntPropertyValue");
        var category = (delegate* unmanaged<int, sbyte>)Icu("u_charType");
        const int UcharLineBreak = 0x1008, UbrkLine = 2, UbrkDone = -1;

        // One assigned representative of each class, preferring the BMP and letters over marks.
        var representatives = new SortedDictionary<int, int>();
        for (int code = 0x20; code < 0x30000; code++)
        {
            if (category(code) == 0 || code is >= 0xD800 and <= 0xDFFF)   // unassigned, or a surrogate (no character to put in a string)
                continue;
            representatives.TryAdd(property(code, UcharLineBreak), code);
        }
        List<string> texts = [.. BreakProbes, .. PageTexts()];
        string[] reps = representatives.Values.Select(char.ConvertFromUtf32).ToArray();
        foreach (string a in reps)
            foreach (string b in reps)
                foreach (string gap in new[] { "", " ", "  " })
                    texts.Add(a + gap + b);

        int status = 0;
        var result = new JsonArray();
        fixed (byte* locale = "en\0"u8)
            foreach (string text in texts)
            {
                var positions = new List<int>();
                fixed (char* units = text)
                {
                    nint iterator = open(UbrkLine, locale, units, text.Length, &status);
                    for (int position; (position = next(iterator)) != UbrkDone;)
                        positions.Add(position);
                    close(iterator);
                }
                if (positions.Count > 0 && positions[^1] == text.Length)
                    positions.RemoveAt(positions.Count - 1);
                result.Add((JsonNode)new JsonArray(text,new JsonArray([.. positions.Select(p => (JsonNode)p)])));
            }
        string output = Path.Combine(Out, "breaks.json");
        ReferenceJson.Write(output, new JsonObject { ["icu"] = version, ["breaks"] = result });
        Console.WriteLine($"text-reference: {Path.GetRelativePath(Root, output)}: {result.Count} texts, ICU {version}");
    }

    public static void Masks()
    {
        nint ft = NativeLibrary.Load("libfreetype.so.6");
        var init = (delegate* unmanaged<nint*, int>)NativeLibrary.GetExport(ft, "FT_Init_FreeType");
        var newFace = (delegate* unmanaged<nint, byte*, CLong, FtFace**, int>)NativeLibrary.GetExport(ft, "FT_New_Face");
        var setPixelSizes = (delegate* unmanaged<FtFace*, uint, uint, int>)NativeLibrary.GetExport(ft, "FT_Set_Pixel_Sizes");
        var charIndex = (delegate* unmanaged<FtFace*, CULong, uint>)NativeLibrary.GetExport(ft, "FT_Get_Char_Index");
        var loadGlyph = (delegate* unmanaged<FtFace*, uint, int, int>)NativeLibrary.GetExport(ft, "FT_Load_Glyph");
        var renderGlyph = (delegate* unmanaged<FtGlyphSlot*, int, int>)NativeLibrary.GetExport(ft, "FT_Render_Glyph");
        var libraryVersion = (delegate* unmanaged<nint, int*, int*, int*, void>)NativeLibrary.GetExport(ft, "FT_Library_Version");
        const int FtLoadNoHinting = 1 << 1, FtRenderModeNormal = 0;

        nint library;
        init(&library);
        var fonts = new JsonObject();
        int count = 0;
        foreach (string name in MaskFonts)
        {
            FtFace* face;
            fixed (byte* path = Encoding.UTF8.GetBytes(Path.Combine(FontsFolder, name) + "\0"))
                newFace(library, path, new CLong(0), &face);
            var entries = new JsonArray();
            foreach (int size in MaskSizes)
            {
                setPixelSizes(face, 0, (uint)size);
                foreach (Rune character in MaskText.EnumerateRunes())
                {
                    uint glyph = charIndex(face, new CULong((nuint)character.Value));
                    loadGlyph(face, glyph, FtLoadNoHinting);
                    FtGlyphSlot* slot = face->Glyph;
                    renderGlyph(slot, FtRenderModeNormal);
                    FtBitmap bitmap = slot->Bitmap;
                    var rows = new JsonArray();
                    for (int r = 0; r < bitmap.Rows; r++)
                        rows.Add((JsonNode)Convert.ToHexStringLower(new ReadOnlySpan<byte>(bitmap.Buffer + r * bitmap.Pitch, (int)bitmap.Width)));
                    entries.Add((JsonNode)new JsonObject
                    {
                        ["size"] = size, ["char"] = character.Value, ["glyph"] = glyph, ["left"] = slot->BitmapLeft, ["top"] = slot->BitmapTop,
                        ["width"] = bitmap.Width, ["rows"] = rows,
                    });
                }
            }
            fonts[name] = entries;
            count += entries.Count;
        }
        int major, minor, patch;
        libraryVersion(library, &major, &minor, &patch);
        string output = Path.Combine(Out, "masks.json");
        ReferenceJson.Write(output, new JsonObject { ["freetype"] = $"{major}.{minor}.{patch}", ["fonts"] = fonts });
        Console.WriteLine($"text-reference: {Path.GetRelativePath(Root, output)}: {count} masks, FreeType {major}.{minor}.{patch}");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo((string)AppContext.GetData("EntryPointFileDirectoryPath")); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "global.json")))
                return folder.FullName;
        throw new InvalidOperationException("not inside the repository");
    }
}

/// <summary>hb_glyph_extents_t.</summary>
[StructLayout(LayoutKind.Sequential)]
struct GlyphExtents
{
    public int XBearing, YBearing, Width, Height;
}

/// <summary>hb_font_extents_t: three metrics and nine reserved fields.</summary>
[StructLayout(LayoutKind.Sequential)]
struct FontExtents
{
    public int Ascender, Descender, LineGap;
    public Reserved9 Reserved;

    [InlineArray(9)]
    public struct Reserved9 { private int element; }
}

/// <summary>hb_glyph_info_t.</summary>
[StructLayout(LayoutKind.Sequential)]
struct GlyphInfo
{
    public uint Codepoint, Mask, Cluster, Var1, Var2;
}

/// <summary>hb_glyph_position_t.</summary>
[StructLayout(LayoutKind.Sequential)]
struct GlyphPosition
{
    public int XAdvance, YAdvance, XOffset, YOffset;
    public uint Var;
}

/// <summary>FT_Bitmap.</summary>
[StructLayout(LayoutKind.Sequential)]
unsafe struct FtBitmap
{
    public uint Rows, Width;
    public int Pitch;
    public byte* Buffer;
    public ushort NumGrays;
    public byte PixelMode, PaletteMode;
    public nint Palette;
}

/// <summary>FT_GlyphSlotRec up to bitmap_top.</summary>
/// <remarks>FreeType's FT_Long and FT_Pos are C <c>long</c>s: <see cref="CLong"/>, 64 bits on Linux x64.</remarks>
[StructLayout(LayoutKind.Sequential)]
struct FtGlyphSlot
{
    public nint Library, Face, Next;
    public uint GlyphIndex;
    public nint GenericData, GenericFinalizer;
    public Longs8 Metrics;
    public CLong LinearHoriAdvance, LinearVertAdvance;
    public CLong AdvanceX, AdvanceY;
    public uint Format;
    public FtBitmap Bitmap;
    public int BitmapLeft, BitmapTop;

    [InlineArray(8)]
    public struct Longs8 { private CLong element; }
}

/// <summary>FT_FaceRec up to glyph.</summary>
[StructLayout(LayoutKind.Sequential)]
unsafe struct FtFace
{
    public CLong NumFaces, FaceIndex, FaceFlags, StyleFlags, NumGlyphs;
    public nint FamilyName, StyleName;
    public int NumFixedSizes;
    public nint AvailableSizes;
    public int NumCharmaps;
    public nint Charmaps;
    public nint GenericData, GenericFinalizer;
    public CLong BboxXMin, BboxYMin, BboxXMax, BboxYMax;
    public ushort UnitsPerEM;
    public short Ascender, Descender, Height, MaxAdvanceWidth, MaxAdvanceHeight, UnderlinePosition, UnderlineThickness;
    public FtGlyphSlot* Glyph;
}

/// <summary>
/// A reference file's layout: an object's members one per line, indented; a list one item per line, each item compact; a
/// list of numbers on one line. A diff of a reference then names the items that changed.
/// </summary>
static class ReferenceJson
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Write(string path, JsonNode node) => File.WriteAllText(path, Format(node, "") + "\n");

    private static string Format(JsonNode node, string indent) => node switch
    {
        JsonObject { Count: > 0 } members => "{\n" + string.Join(",\n", members.Select(m =>
            $"{indent}  {JsonValue.Create(m.Key).ToJsonString(Compact)}: {Format(m.Value, indent + "  ")}")) + $"\n{indent}}}",
        JsonArray { Count: > 0 } items when !items.All(i => i?.GetValueKind() == JsonValueKind.Number) =>
            "[\n" + string.Join(",\n", items.Select(i => $"{indent}  {i?.ToJsonString(Compact) ?? "null"}")) + $"\n{indent}]",
        _ => node?.ToJsonString(Compact) ?? "null",
    };
}
