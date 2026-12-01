#!/usr/bin/env -S dotnet run --file
// Checks that every relative link in the repository's Markdown files names a file or folder that exists.
//
//   tools/check-links.cs            fail on a dangling link (the Test target)
//   tools/check-links.cs --report   list them, exit 0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

var link = new Regex(@"\]\(([^)\s]+)\)");
var fence = new Regex(@"^\s*```");
var scheme = new Regex(@"^[a-z][a-z0-9+.-]*:");
// The line boundaries of Python's str.splitlines, which the line numbers were counted by.
var lineBreak = new Regex(@"\r\n|[\n\r\v\f\x1c\x1d\x1e\x85  ]");

bool report = args.Contains("--report");
string root = Git(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel").Trim();
var found = new List<string>();
foreach (string name in Git(root, "ls-files", "--cached", "--others", "--exclude-standard", "*.md").Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
{
    string doc = Path.Combine(root, name);
    if (!File.Exists(doc) && !Directory.Exists(doc))
        continue;
    string text = File.ReadAllText(doc);
    string[] lines = lineBreak.Split(text);
    int count = lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
    bool inFence = false;
    for (int i = 0; i < count; i++)
    {
        if (fence.IsMatch(lines[i]))
            inFence = !inFence;
        if (inFence)
            continue;
        foreach (Match match in link.Matches(lines[i]))
        {
            string target = match.Groups[1].Value;
            if (scheme.IsMatch(target) || target.StartsWith('#'))
                continue;
            string path = target.Split('#')[0];
            string resolved = Path.Combine(Path.GetDirectoryName(doc), path);
            if (path.Length > 0 && !File.Exists(resolved) && !Directory.Exists(resolved))
                found.Add($"{name}:{i + 1}: {target}");
        }
    }
}
foreach (string line in found)
    Console.WriteLine(line);
Console.WriteLine($"check-links: {found.Count} dangling link(s)");
return report || found.Count == 0 ? 0 : 1;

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
