#!/usr/bin/env -S dotnet run --file
// The Performance plan's measurements (Performance-Plan.md P0), off screen on lavapipe at 1280x800, by the benches in
// common/tests/perf, built in Release beforehand (`dotnet build BlazorNative.proj -t:Perf` builds them and runs this): the U1
// spike's page (2,852 elements) with pagebench's steady frames and its changes on body and on a leaf (section#p4), then
// rowsbench's 1,000-row bench, one row's text changed in its list at 10,000 rows with the frame (P13), and UiDemo's
// pointer scenario at 10,000 and 100,000 arrows by pure CSS and by inline styles, each move split by stage (P17); each
// stage's time, bytes and counters; last, htmlview's cold first frame again as a release has it, ReadyToRun (P9).
// Printed and kept as .tmp/perf/<time>-<commit>.txt, without RADV's warnings; it stops at the first run that fails.
//
// Times move ±15% between runs (Engineering-Notes.md); bytes are exact. BLAZOR_NATIVE_DIAGNOSTICS is set for every run
// (PerformanceDiagnostics): 1 by default, --diagnostics 0 for the same runs without them.
//
//   common/tools/perf.cs --htmlview DLL --rid RID [--diagnostics 0|1]   DLL: htmlview published ReadyToRun for RID

using System;
using System.Diagnostics;
using System.IO;

string htmlView = null, rid = null, diagnostics = "1";
for (int i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--htmlview": htmlView = args[i + 1]; break;
        case "--rid": rid = args[i + 1]; break;
        case "--diagnostics": diagnostics = args[i + 1]; break;
        default: return Usage();
    }
}
if (htmlView is null || rid is null || args.Length % 2 != 0)
    return Usage();

for (var folder = new DirectoryInfo((string)AppContext.GetData("EntryPointFileDirectoryPath")); ; folder = folder.Parent)
{
    if (folder is null)
    {
        Console.Error.WriteLine("perf: no BlazorNative.slnx above the tool");
        return 1;
    }
    if (File.Exists(Path.Combine(folder.FullName, "BlazorNative.slnx")))
    {
        htmlView = Path.GetFullPath(htmlView);
        Directory.SetCurrentDirectory(folder.FullName);
        break;
    }
}
Environment.SetEnvironmentVariable("BLAZOR_NATIVE_DIAGNOSTICS", diagnostics);
string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

const string Dir = ".tmp/perf";
const string Page = Dir + "/spike-page.html";
const string Rows = Dir + "/rows-10000.html";
string[] offscreen = ["--offscreen", "--size", "1280x800", "--device", "llvmpipe"];
Directory.CreateDirectory(Dir);
if (Run(null, Bench("common/tests/perf/u1-html/HtmlSpike", "4", "1", "page", Page)) != 0
    || Run(null, Bench("common/tests/perf/RowsBench", "--page", "10000", Rows)) != 0)
    return 1;

string report = $"{Dir}/{DateTime.Now:yyyyMMdd-HHmmss}-{Git("describe", "--always", "--dirty")}.txt";
using (var output = new StreamWriter(report))
{
    string[][] runs =
    [
        Bench("common/tests/perf/PageBench", [Page, .. offscreen, "--frames", "200", "--changes", "50"]),
        Bench("common/tests/perf/PageBench", [Page, .. offscreen, "--changes", "50", "--target", "p4"]),
        Bench("common/tests/perf/RowsBench", "200"),
        Bench("common/tests/perf/PageBench", [Rows, .. offscreen, "--changes", "50", "--target", "row"]),
        Bench("common/tests/perf/PointerBench", "10"),
        null,
        [htmlView, Page, .. offscreen],
    ];
    foreach (string[] run in runs)
    {
        if (run is null)
        {
            Emit(output, $"htmlview, ReadyToRun ({rid}):");
            continue;
        }
        int exit = Run(output, run);
        if (exit != 0)
            return exit;
    }
}
Console.WriteLine($"perf: {report}");
return 0;

static int Usage()
{
    Console.Error.WriteLine("usage: perf.cs --htmlview DLL --rid RID [--diagnostics 0|1]");
    return 2;
}

static string[] Bench(string project, params string[] arguments) =>
    ["run", "--project", project, "-c", "Release", "--no-build", "--", .. arguments];

// Runs dotnet with the arguments. With an output, its stdout and stderr go there and to the console line by line,
// without RADV's warnings; else to the console as they are.
int Run(StreamWriter output, string[] arguments)
{
    var start = new ProcessStartInfo(dotnet, arguments) { RedirectStandardOutput = output is not null, RedirectStandardError = output is not null };
    using var process = Process.Start(start);
    if (output is not null)
    {
        DataReceivedEventHandler line = (_, e) =>
        {
            if (e.Data is not null && !e.Data.StartsWith("WARNING: radv", StringComparison.Ordinal))
                Emit(output, e.Data);
        };
        process.OutputDataReceived += line;
        process.ErrorDataReceived += line;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }
    process.WaitForExit();
    return process.ExitCode;
}

static void Emit(StreamWriter output, string line)
{
    lock (output)
    {
        Console.WriteLine(line);
        output.WriteLine(line);
        output.Flush();
    }
}

static string Git(params string[] arguments)
{
    var start = new ProcessStartInfo("git", arguments) { RedirectStandardOutput = true };
    using var process = Process.Start(start);
    string text = process.StandardOutput.ReadToEnd().Trim();
    process.WaitForExit();
    return text;
}
