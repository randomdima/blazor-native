#!/usr/bin/env -S dotnet run --file
// The repository's own rules, over the files git tracks or would track:
//   links:  every relative link in a Markdown file names a file or folder that exists;
//   host:   code that runs on the development machine is apart from the code that ships (Tooling-Plan.md §4.4): no
//           Python or shell script anywhere; a file-based C# program only under tools/ or tests/; and no runtime project
//           (engine/, framework/, platforms/, apps/) referencing a host project (tools/, tests/) but as an analyzer, its
//           assembly not referenced. Host code is what Directory.Build.props marks BlazorNativeHost, by the same paths.
//
//   tools/tree-check.cs            fail on a violation (the Test target)
//   tools/tree-check.cs --report   list them, exit 0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

bool report = args.Contains("--report");
string root = Git(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel").Trim();
string[] files = Git(root, "ls-files", "--cached", "--others", "--exclude-standard", "-z")
    .Split('\0', StringSplitOptions.RemoveEmptyEntries)
    .Where(f => File.Exists(Path.Combine(root, f)))
    .ToArray();

var dangling = Links.Dangling(root, files);
foreach (string line in dangling)
    Console.WriteLine(line);
Console.WriteLine($"check-links: {dangling.Count} dangling link(s)");

var misplaced = Host.Violations(root, files);
foreach (string line in misplaced)
    Console.WriteLine(line);
Console.WriteLine($"check-host: {misplaced.Count} violation(s)");

return report || (dangling.Count == 0 && misplaced.Count == 0) ? 0 : 1;

static string Git(string directory, params string[] arguments)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true };
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    using Process git = Process.Start(start);
    string output = git.StandardOutput.ReadToEnd();
    git.WaitForExit();
    if (git.ExitCode != 0)
        throw new InvalidOperationException($"git {string.Join(' ', arguments)} exited with {git.ExitCode}");
    return output;
}

static class Links
{
    static readonly Regex Link = new(@"\]\(([^)\s]+)\)");
    static readonly Regex Fence = new(@"^\s*```");
    static readonly Regex Scheme = new(@"^[a-z][a-z0-9+.-]*:");
    // The line boundaries of Python's str.splitlines, which the line numbers were counted by.
    static readonly Regex LineBreak = new(@"\r\n|[\n\r\v\f\x1c\x1d\x1e\x85  ]");

    public static List<string> Dangling(string root, IEnumerable<string> files)
    {
        var found = new List<string>();
        foreach (string name in files.Where(f => f.EndsWith(".md", StringComparison.Ordinal)))
        {
            string doc = Path.Combine(root, name);
            string[] lines = LineBreak.Split(File.ReadAllText(doc));
            int count = lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
            bool inFence = false;
            for (int i = 0; i < count; i++)
            {
                if (Fence.IsMatch(lines[i]))
                    inFence = !inFence;
                if (inFence)
                    continue;
                foreach (Match match in Link.Matches(lines[i]))
                {
                    string target = match.Groups[1].Value;
                    if (Scheme.IsMatch(target) || target.StartsWith('#'))
                        continue;
                    string path = target.Split('#')[0];
                    string resolved = Path.Combine(Path.GetDirectoryName(doc), path);
                    if (path.Length > 0 && !File.Exists(resolved) && !Directory.Exists(resolved))
                        found.Add($"{name}:{i + 1}: {target}");
                }
            }
        }
        return found;
    }
}

static class Host
{
    static readonly string[] HostFolders = ["tools/", "tests/"];
    static readonly string[] RuntimeFolders = ["engine/", "framework/", "platforms/", "apps/"];

    static bool IsHost(string path) => HostFolders.Any(f => path.StartsWith(f, StringComparison.Ordinal));

    static bool IsRuntime(string path) => RuntimeFolders.Any(f => path.StartsWith(f, StringComparison.Ordinal));

    public static List<string> Violations(string root, IEnumerable<string> files)
    {
        var found = new List<string>();
        foreach (string file in files)
        {
            if (Path.GetExtension(file) is ".py" or ".sh")
                found.Add($"{file}: a Python or shell script (tools/ holds the project's programs, in C#)");
            else if (!IsHost(file) && IsFileProgram(Path.Combine(root, file)))
                found.Add($"{file}: a file-based program outside tools/ and tests/");
        }
        foreach (string build in files.Where(f => IsRuntime(f) && Path.GetExtension(f) is ".csproj" or ".props" or ".targets"))
        {
            string full = Path.Combine(root, build);
            foreach (XElement item in XDocument.Load(full).Descendants().Where(e => e.Attribute("Include") is not null))
            {
                if (IsAnalyzerOnly(item))
                    continue;
                foreach (string include in item.Attribute("Include").Value.Split(';'))
                {
                    string reference = include.Trim().Replace('\\', '/');
                    if (reference.Contains("$(", StringComparison.Ordinal) || !reference.EndsWith(".csproj", StringComparison.Ordinal))
                        continue;
                    string target = Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(full), reference))).Replace('\\', '/');
                    if (IsHost(target))
                        found.Add($"{build}: runtime project references host project {target} ({item.Name.LocalName})");
                }
            }
        }
        return found;
    }

    /// <summary>A generator's reference: run by the compiler, its assembly neither referenced nor packed.</summary>
    static bool IsAnalyzerOnly(XElement item) =>
        item.Name.LocalName == "ProjectReference"
        && string.Equals((string)item.Attribute("OutputItemType"), "Analyzer", StringComparison.OrdinalIgnoreCase)
        && string.Equals((string)item.Attribute("ReferenceOutputAssembly"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>A .cs file `dotnet run` takes as a program of its own: a #! line, or a #: directive (#:package and the
    /// like), which come before any code.</summary>
    static bool IsFileProgram(string path)
    {
        if (Path.GetExtension(path) != ".cs")
            return false;
        foreach (string line in File.ReadLines(path))
        {
            string text = line.TrimStart('﻿').Trim();
            if (text.StartsWith("#!", StringComparison.Ordinal) || text.StartsWith("#:", StringComparison.Ordinal))
                return true;
            if (text.Length > 0 && !text.StartsWith("//", StringComparison.Ordinal))
                return false;
        }
        return false;
    }
}
