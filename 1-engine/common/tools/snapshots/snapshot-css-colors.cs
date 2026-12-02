#!/usr/bin/env -S dotnet run --file
// Snapshots the CSS named colours (CSS Color 4 §6.1) for the UI engine: the names are the spec's list, their values what
// headless Chromium computes for them, so the table and the references agree by construction. Writes
// 1-engine/common/BlazorNative/css/named-colors.txt, from which 1-engine/common/tools/BlazorNative.Generators makes NamedColors.
//
//   1-engine/common/tools/snapshots/snapshot-css-colors.cs   (needs Chromium; the data file is checked in)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

string[] names = """
    aliceblue antiquewhite aqua aquamarine azure beige bisque black blanchedalmond blue blueviolet brown burlywood
    cadetblue chartreuse chocolate coral cornflowerblue cornsilk crimson cyan darkblue darkcyan darkgoldenrod darkgray darkgreen
    darkgrey darkkhaki darkmagenta darkolivegreen darkorange darkorchid darkred darksalmon darkseagreen darkslateblue
    darkslategray darkslategrey darkturquoise darkviolet deeppink deepskyblue dimgray dimgrey dodgerblue firebrick floralwhite
    forestgreen fuchsia gainsboro ghostwhite gold goldenrod gray green greenyellow grey honeydew hotpink indianred indigo ivory
    khaki lavender lavenderblush lawngreen lemonchiffon lightblue lightcoral lightcyan lightgoldenrodyellow lightgray lightgreen
    lightgrey lightpink lightsalmon lightseagreen lightskyblue lightslategray lightslategrey lightsteelblue lightyellow lime
    limegreen linen magenta maroon mediumaquamarine mediumblue mediumorchid mediumpurple mediumseagreen mediumslateblue
    mediumspringgreen mediumturquoise mediumvioletred midnightblue mintcream mistyrose moccasin navajowhite navy oldlace olive
    olivedrab orange orangered orchid palegoldenrod palegreen paleturquoise palevioletred papayawhip peachpuff peru pink plum
    powderblue purple rebeccapurple red rosybrown royalblue saddlebrown salmon sandybrown seagreen seashell sienna silver skyblue
    slateblue slategray slategrey snow springgreen steelblue tan teal thistle tomato turquoise violet wheat white whitesmoke
    yellow yellowgreen
    """.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

string browser = new[] { "chromium-browser", "chromium", "google-chrome" }.Select(OnPath).FirstOrDefault(path => path != null);
if (browser == null)
{
    Console.WriteLine("snapshot-css-colors: needs Chromium");
    return 1;
}
string work = Directory.CreateTempSubdirectory("snapshot-css-colors").FullName;
string dump, version;
try
{
    string page = Path.Combine(work, "colors.html");
    File.WriteAllText(page, "<!DOCTYPE html><html><body><div id=\"probe\"></div><script>"
        + "const out = {}; const probe = document.getElementById(\"probe\");"
        + $"for (const name of [{string.Join(", ", names.Select(name => $"\"{name}\""))}]) {{ probe.style.color = name; out[name] = getComputedStyle(probe).color; }}"
        + "const pre = document.createElement(\"pre\"); pre.id = \"out\"; pre.textContent = JSON.stringify(out); document.body.appendChild(pre);"
        + "</script></body></html>");
    dump = Run(browser, "--headless=new", "--no-sandbox", "--disable-gpu", $"--user-data-dir={work}/profile", "--dump-dom", new Uri(page).AbsoluteUri);
    version = Regex.Match(Run(browser, "--version"), @"(\d+)\.").Groups[1].Value;
}
finally
{
    Directory.Delete(work, recursive: true);
}
using JsonDocument colors = JsonDocument.Parse(Regex.Match(dump, "<pre id=\"out\">(.*?)</pre>", RegexOptions.Singleline).Groups[1].Value);

var lines = new List<string>
{
    $"# CSS Color 4 §6.1's named colours as Chromium {version} computes them, written by 1-engine/common/tools/snapshots/snapshot-css-colors.cs: do not edit.",
    "# One colour a line: its name, then its value as RRGGBB (all are opaque).",
    "",
};
foreach (string name in names)
{
    Match rgb = Regex.Match(colors.RootElement.GetProperty(name).GetString(), @"^rgb\((\d+), (\d+), (\d+)\)$");
    lines.Add($"{name} {int.Parse(rgb.Groups[1].Value):X2}{int.Parse(rgb.Groups[2].Value):X2}{int.Parse(rgb.Groups[3].Value):X2}");
}
File.WriteAllText(Path.Combine(RepositoryRoot(), "1-engine/common/BlazorNative/css/named-colors.txt"), string.Join("\n", lines) + "\n");
Console.WriteLine($"snapshot-css-colors: {names.Length} colours");
return 0;

static string OnPath(string name) =>
    (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);

static string Run(string program, params string[] arguments)
{
    var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
    using Process process = Process.Start(start);
    process.ErrorDataReceived += (_, _) => { };
    process.BeginErrorReadLine();
    string output = process.StandardOutput.ReadToEnd();
    if (!process.WaitForExit(TimeSpan.FromSeconds(120)))
        throw new TimeoutException($"{program} did not finish");
    return output;
}

static string RepositoryRoot()
{
    string start = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Directory.GetCurrentDirectory();
    for (var folder = new DirectoryInfo(start); folder != null; folder = folder.Parent)
        if (File.Exists(Path.Combine(folder.FullName, "global.json")))
            return folder.FullName;
    throw new InvalidOperationException("not inside the repository");
}
