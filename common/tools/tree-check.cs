#!/usr/bin/env -S dotnet run --file
#:include ../../1-engine/common/tools/programs/Repository.cs
// The repository's own rules (common/Structure-Plan.md §1–§3), over the files git tracks or would track:
//   links:    every relative link in a Markdown file names a file or folder that exists;
//   host:     code that runs on the development machine is apart from the code that ships (Tooling-Plan.md §4.4): no
//             Python or shell script anywhere; a file-based C# program only under a tools/ or tests/ folder; and no shipped
//             project referencing a host project (one under tools/ or tests/) but as an analyzer, its assembly not
//             referenced. Host code is what Directory.Build.props marks BlazorNativeHost, by the same paths;
//   folders:  at most 6 subfolders per folder, and a folder with subfolders holds only index files and its own docs
//             (a project's wwwroot/ does not make its folder one);
//   layers:   a project in layer N (N-name/) references layers up to N only, never the root common/, and within its
//             layer only its own slice or the layer's common/; the layer's root projects compose its slices;
//   projects: each project sits in a folder named for it, but a layer's root projects; no two share a name, as their
//             output folders (build/bin/<name>, build/host/<name>) would;
//   components: a sample's Razor components (.razor files, component classes) name nothing of Blazor Native.
//
//   common/tools/tree-check.cs            fail on a violation (the Test target)
//   common/tools/tree-check.cs --report   list them, exit 0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

bool report = args.Contains("--report");
string root = Repository.Root;
string[] files = Git(root, "ls-files", "--cached", "--others", "--exclude-standard", "-z")
    .Split('\0', StringSplitOptions.RemoveEmptyEntries)
    .Where(f => File.Exists(Path.Combine(root, f)))
    .ToArray();

int failures = 0;
Check("check-links", "dangling link(s)", Links.Dangling(root, files));
Check("check-host", "violation(s)", Host.Violations(root, files));
Check("check-folders", "violation(s)", Folders.Violations(files));
Check("check-layers", "violation(s)", Layers.Violations(root, files));
Check("check-projects", "violation(s)", Projects.Violations(files));
Check("check-components", "violation(s)", Components.Violations(root, files));
return report || failures == 0 ? 0 : 1;

void Check(string name, string noun, List<string> found)
{
    foreach (string line in found)
        Console.WriteLine(line);
    Console.WriteLine($"{name}: {found.Count} {noun}");
    failures += found.Count;
}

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
    /// <summary>Host code: anything under a tools/ or tests/ folder, at any depth.</summary>
    public static bool IsHost(string path) => ("/" + path).Contains("/tools/", StringComparison.Ordinal) || ("/" + path).Contains("/tests/", StringComparison.Ordinal);

    public static List<string> Violations(string root, IEnumerable<string> files)
    {
        var found = new List<string>();
        foreach (string file in files)
        {
            if (Path.GetExtension(file) is ".py" or ".sh")
                found.Add($"{file}: a Python or shell script (the project's programs are C#, under tools/)");
            else if (!IsHost(file) && IsFileProgram(Path.Combine(root, file)))
                found.Add($"{file}: a file-based program outside tools/ and tests/");
        }
        foreach (var (build, target, item) in References.All(root, files))
            if (Layers.Of(build) > 0 && !IsHost(build) && IsHost(target) && !IsAnalyzerOnly(item))
                found.Add($"{build}: shipped project references host project {target} ({item.Name.LocalName})");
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

/// <summary>Every project a build file names by an Include (ProjectReference, and items such as the samples' SampleApp),
/// resolved from the repository's root; an Include built from a property is left out.</summary>
static class References
{
    public static IEnumerable<(string Build, string Target, XElement Item)> All(string root, IEnumerable<string> files)
    {
        foreach (string build in files.Where(f => Path.GetExtension(f) is ".csproj" or ".proj" or ".props" or ".targets"))
        {
            string full = Path.Combine(root, build);
            foreach (XElement item in XDocument.Load(full).Descendants().Where(e => e.Attribute("Include") is not null))
                foreach (string include in item.Attribute("Include").Value.Split(';'))
                {
                    string reference = include.Trim().Replace('\\', '/');
                    if (reference.Contains("$(", StringComparison.Ordinal) || !reference.EndsWith(".csproj", StringComparison.Ordinal))
                        continue;
                    string target = Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(full), reference))).Replace('\\', '/');
                    yield return (build, target, item);
                }
        }
    }
}

static class Folders
{
    const int MaxSubfolders = 6;
    static readonly string[] RootOnly = ["LICENSE", "global.json"];

    /// <summary>A file a folder with subfolders may hold: its README and docs, the build manifests that compose its
    /// subfolders, and dot-files.</summary>
    static bool IsIndex(string name) =>
        name.StartsWith('.') || Path.GetExtension(name) is ".md" or ".csproj" or ".proj" or ".props" or ".targets" or ".slnx";

    /// <summary>A project's static web assets (wwwroot/, by the web SDKs' convention, beside the project's code) do not make
    /// its folder one with subfolders; they still count among its subfolders.</summary>
    static bool IsWebRoot(string folder, string subfolder, ISet<string> projectFolders) => subfolder == "wwwroot" && projectFolders.Contains(folder);

    public static List<string> Violations(IEnumerable<string> files)
    {
        var projectFolders = files.Where(f => f.EndsWith(".csproj", StringComparison.Ordinal)).Select(f => Path.GetDirectoryName(f).Replace('\\', '/')).ToHashSet();
        var subfolders = new Dictionary<string, SortedSet<string>>();
        var own = new Dictionary<string, List<string>>();
        foreach (string file in files)
        {
            string[] parts = file.Split('/');
            if (parts.Take(parts.Length - 1).Any(p => p.StartsWith('.')))
                continue;
            for (int i = 0; i < parts.Length; i++)
            {
                string folder = string.Join('/', parts.Take(i));
                if (i == parts.Length - 1)
                    (own.TryGetValue(folder, out var list) ? list : own[folder] = []).Add(parts[i]);
                else
                    (subfolders.TryGetValue(folder, out var set) ? set : subfolders[folder] = new(StringComparer.Ordinal)).Add(parts[i]);
            }
        }
        var found = new List<string>();
        foreach (var (folder, set) in subfolders.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string name = folder.Length == 0 ? "the root" : folder + "/";
            if (set.Count > MaxSubfolders)
                found.Add($"{name}: {set.Count} subfolders, more than {MaxSubfolders} ({string.Join(", ", set)})");
            if (set.All(s => IsWebRoot(folder, s, projectFolders)))
                continue;
            foreach (string file in own.GetValueOrDefault(folder, []))
                if (!IsIndex(file) && !(folder.Length == 0 && RootOnly.Contains(file)))
                    found.Add($"{name}: {file} beside subfolders (code and data go into a subfolder)");
        }
        return found;
    }
}

static class Layers
{
    static readonly Regex Layer = new(@"^(\d+)-[^/]+/");

    /// <summary>The layer a path is in, by its first folder's number; 0 outside the layers (the root, common/).</summary>
    public static int Of(string path) => Layer.Match(path) is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;

    static string Slice(string path) => path.Split('/') is { Length: > 2 } parts ? parts[1] : null;

    public static List<string> Violations(string root, IEnumerable<string> files)
    {
        var found = new List<string>();
        foreach (var (build, target, item) in References.All(root, files))
        {
            int from = Of(build), to = Of(target);
            if (from == 0)
                continue;
            if (to == 0)
                found.Add($"{build}: layer {from} references {target}, outside the layers ({item.Name.LocalName})");
            else if (to > from)
                found.Add($"{build}: layer {from} references layer {to}, above it: {target} ({item.Name.LocalName})");
            else if (to == from && Slice(build) is string slice && Slice(target) is string other && other != slice && other != "common")
                found.Add($"{build}: slice {slice}/ references its sibling {other}/: {target} ({item.Name.LocalName})");
        }
        return found;
    }

    /// <summary>A project directly in a layer's folder, which composes its slices.</summary>
    public static bool IsRootProject(string path) => Of(path) > 0 && path.Count(c => c == '/') == 1;
}

/// <summary>
/// A sample's components reference nothing of Blazor Native (Hosting-Model-Plan.md §2, HM8), so they run in a browser too:
/// in a 4-apps project with Razor components, no .razor file and no component class (a .cs file declaring a class that
/// derives from ComponentBase, LayoutComponentBase or OwningComponentBase or implements IComponent, or the partial class
/// of a .razor file) names the BlazorNative namespace, and the project adds no global using of it. Startup and DI code
/// (Program.cs, the implementations of an app's own interfaces) may. Comments are left out.
/// </summary>
static class Components
{
    static readonly Regex Engine = new(@"\bBlazorNative\b");
    static readonly Regex BlockComment = new(@"@\*[\s\S]*?\*@|/\*[\s\S]*?\*/");
    static readonly Regex LineComment = new(@"(?<!:)//.*$", RegexOptions.Multiline);
    static readonly Regex ComponentClass = new(@"\bclass\s+\w+[^{;]*:[^{;]*\b(ComponentBase|LayoutComponentBase|OwningComponentBase|IComponent)\b");
    static readonly Regex PartialClass = new(@"\bpartial\s+class\s+(\w+)");

    public static List<string> Violations(string root, IEnumerable<string> files)
    {
        var all = files.Where(f => f.StartsWith("4-apps/", StringComparison.Ordinal) && !Host.IsHost(f)).ToList();
        var projects = all.Where(f => f.EndsWith(".csproj", StringComparison.Ordinal)).ToList();
        string ProjectOf(string file) => projects.Where(p => file.StartsWith(Path.GetDirectoryName(p) + "/", StringComparison.Ordinal))
            .OrderByDescending(p => p.Length).FirstOrDefault();
        var razor = all.Where(f => f.EndsWith(".razor", StringComparison.Ordinal)).ToList();
        var razorProjects = razor.Select(ProjectOf).Where(p => p != null).ToHashSet();
        var razorNames = razor.Select(f => (ProjectOf(f), Path.GetFileNameWithoutExtension(f))).ToHashSet();
        var found = new List<string>();
        foreach (string project in razorProjects)
            foreach (XElement item in XDocument.Load(Path.Combine(root, project)).Descendants("Using"))
                if (Engine.IsMatch((string)item.Attribute("Include") ?? ""))
                    found.Add($"{project}: a global using of {(string)item.Attribute("Include")}, which every component would see");
        foreach (string file in all.Where(f => Path.GetExtension(f) is ".razor" or ".cs" && razorProjects.Contains(ProjectOf(f))))
        {
            string code = LineComment.Replace(BlockComment.Replace(File.ReadAllText(Path.Combine(root, file)), m => new string('\n', m.Value.Count(c => c == '\n'))), "");
            if (Path.GetExtension(file) == ".cs" && !ComponentClass.IsMatch(code)
                && !PartialClass.Matches(code).Any(m => razorNames.Contains((ProjectOf(file), m.Groups[1].Value))))
                continue;
            string[] lines = code.Split('\n');
            for (int i = 0; i < lines.Length; i++)
                if (Engine.IsMatch(lines[i]))
                    found.Add($"{file}:{i + 1}: a component names Blazor Native ({lines[i].Trim()}): only startup and DI code may (Program.cs, an app's own interface implemented natively)");
        }
        return found;
    }
}

static class Projects
{
    public static List<string> Violations(IEnumerable<string> files)
    {
        var found = new List<string>();
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string project in files.Where(f => Path.GetExtension(f) == ".csproj"))
        {
            string name = Path.GetFileNameWithoutExtension(project);
            string folder = Path.GetFileName(Path.GetDirectoryName(project));
            if (folder != name && !Layers.IsRootProject(project))
                found.Add($"{project}: not in a folder named for it ({name}/)");
            if (byName.TryGetValue(name, out string first))
                found.Add($"{project}: named as {first}: both would build into one output folder ({name}/)");
            else
                byName[name] = project;
        }
        return found;
    }
}
