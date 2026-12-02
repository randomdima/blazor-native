#!/usr/bin/env -S dotnet run --file
// Snapshots the UI engine's Unicode data for line breaking (UI-Engine-Plan.md §4.6, UAX #14) from the Unicode Character
// Database as the host's ICU carries it (loaded at run time; ICU is not linked into os.net): every code point's Line_Break
// class, and the other properties UAX #14's rules test: East_Asian_Width F/W/H, General_Category Pi, Pf, Mn and Mc, and
// Extended_Pictographic among unassigned code points. Writes 1-engine/text/BlazorNative.Text/line-break.txt, from which
// 1-engine/common/tools/BlazorNative.Generators makes LineBreakData.
//
//   1-engine/text/tools/snapshot-unicode.cs   (needs ICU, libicuuc; the data file is checked in)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

string library = new[] { "/usr/lib64" }.Concat(Directory.Exists("/usr/lib") ? Directory.GetDirectories("/usr/lib") : [])
    .Where(Directory.Exists)
    .SelectMany(folder => Directory.GetFiles(folder, "libicuuc.so.*"))
    .Where(path => Regex.IsMatch(Path.GetFileName(path), @"^libicuuc\.so\.\d"))
    .Order(StringComparer.Ordinal)
    .FirstOrDefault();
if (library == null)
{
    Console.WriteLine("snapshot-unicode: needs ICU (libicuuc)");
    return 1;
}
// ICU's exports carry its major version as a suffix (u_getIntPropertyValue_78).
string icuVersion = Regex.Match(library, @"\.so\.(\d+)").Groups[1].Value;
(string unicodeVersion, List<string> classes, List<(int Start, int Class, int Flags)> runs) = Read(NativeLibrary.Load(library), icuVersion);
if (classes.Count >= 64)
{
    Console.WriteLine("snapshot-unicode: more line-break classes than six bits hold");
    return 1;
}

var lines = new List<string>
{
    "# UAX #14's line-break data: the Unicode Character Database as ICU carries it, written by 1-engine/text/tools/snapshot-unicode.cs: do not edit.",
    "# \"classes\" are the Line_Break classes, numbered as ICU numbers them. Then the runs of code points with the same data, one a",
    "# line: where it starts, its class, and its flags: east-asian (East_Asian_Width F, W or H), initial-quote and final-quote",
    "# (General_Category Pi and Pf), pictographic-unassigned (Extended_Pictographic and unassigned), mark (Mn or Mc).",
    "",
    $"unicode {unicodeVersion}",
    $"icu {icuVersion}",
    "classes " + string.Join(" ", classes),
};
foreach ((int start, int lineBreak, int flags) in runs)
    lines.Add(string.Join(" ", new[] { $"U+{start:X4}", classes[lineBreak] }.Concat(Flags.Names.Where((_, i) => (flags & 1 << i) != 0))));
File.WriteAllText(Path.Combine(RepositoryRoot(), "1-engine/text/BlazorNative.Text/line-break.txt"), string.Join("\n", lines) + "\n");
Console.WriteLine($"snapshot-unicode: {runs.Count} runs, {classes.Count} classes, Unicode {unicodeVersion}");
return 0;

static unsafe (string UnicodeVersion, List<string> Classes, List<(int, int, int)> Runs) Read(nint icu, string version)
{
    const int LineBreak = 0x1008, EastAsianWidth = 0x1004, GeneralCategory = 0x1005, ExtendedPictographic = 0x40;
    const int EawHalfwidth = 2, EawFullwidth = 3, EawWide = 5;
    const int GcUnassigned = 0, GcNonspacingMark = 6, GcSpacingMark = 8, GcInitialPunctuation = 28, GcFinalPunctuation = 29;

    var property = (delegate* unmanaged<int, int, int>)NativeLibrary.GetExport(icu, "u_getIntPropertyValue_" + version);
    var binary = (delegate* unmanaged<int, int, sbyte>)NativeLibrary.GetExport(icu, "u_hasBinaryProperty_" + version);
    var valueName = (delegate* unmanaged<int, int, int, byte*>)NativeLibrary.GetExport(icu, "u_getPropertyValueName_" + version);
    var unicodeVersion = (delegate* unmanaged<byte*, void>)NativeLibrary.GetExport(icu, "u_getUnicodeVersion_" + version);

    byte* parts = stackalloc byte[4];
    unicodeVersion(parts);
    var classes = new List<string>();
    for (byte* name; (name = valueName(LineBreak, classes.Count, 0)) != null;)
        classes.Add(Marshal.PtrToStringUTF8((nint)name));

    var runs = new List<(int, int, int)>();
    int previous = -1;
    for (int code = 0; code < 0x110000; code++)
    {
        int lineBreak = property(code, LineBreak), width = property(code, EastAsianWidth), category = property(code, GeneralCategory);
        int flags = 0;
        if (width is EawHalfwidth or EawFullwidth or EawWide)
            flags |= Flags.EastAsian;
        if (category == GcInitialPunctuation)
            flags |= Flags.InitialQuote;
        if (category == GcFinalPunctuation)
            flags |= Flags.FinalQuote;
        if (category == GcUnassigned && binary(code, ExtendedPictographic) != 0)
            flags |= Flags.PictographicUnassigned;
        if (category is GcNonspacingMark or GcSpacingMark)
            flags |= Flags.Mark;
        int value = lineBreak | flags << 6;
        if (value != previous)
        {
            runs.Add((code, lineBreak, flags));
            previous = value;
        }
    }
    return ($"{parts[0]}.{parts[1]}.{parts[2]}", classes, runs);
}

static string RepositoryRoot()
{
    string start = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Directory.GetCurrentDirectory();
    for (var folder = new DirectoryInfo(start); folder != null; folder = folder.Parent)
        if (File.Exists(Path.Combine(folder.FullName, "global.json")))
            return folder.FullName;
    throw new InvalidOperationException("not inside the repository");
}

/// <summary>The data file's flags, a bit each in the order of <see cref="Names"/>.</summary>
static class Flags
{
    public const int EastAsian = 1, InitialQuote = 2, FinalQuote = 4, PictographicUnassigned = 8, Mark = 16;

    public static readonly string[] Names = ["east-asian", "initial-quote", "final-quote", "pictographic-unassigned", "mark"];
}
