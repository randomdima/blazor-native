#!/usr/bin/env -S dotnet run --file
#:package Microsoft.Diagnostics.NETCore.Client@0.2.661903
#:package Microsoft.Diagnostics.Runtime@4.1.745802
#:property PublishAot=false
// The engine's memory by subsystem (Memory-Plan.md ME1, §9's method): an app run headless, its resident set sampled,
// heap dumps written at set times (DiagnosticsClient, DumpType.WithHeap) and read with ClrMD (both MIT). An analysis walks
// what is reachable from the roots breadth first and gives each object the nearest engine, browser or Blazor type on its
// path as owner (an array or a string counts for the object holding it), so a subsystem's bytes are approximate to what
// the walk met first; an object shared with an app counts where the walk reached it.
//
//   common/tools/mem.cs run --out PREFIX --at T1[,T2…] [--env K=V]… -- COMMAND ARGS…
//       Runs COMMAND, samples /proc every 0.5 s (PREFIX.csv), writes PREFIX-Ti.dmp at each Ti seconds, then kills it.
//   common/tools/mem.cs analyse DUMP [--out FILE] [--from TYPE]…
//       The dump by subsystem, owner and type; large objects with their paths; duplicate strings; dead objects by type.
//       --from TYPE adds the bytes reachable from every instance of TYPE (full name, `[]` allowed), shared or not.
//   common/tools/mem.cs table --out DIR --at T --each A,B,… [--env K=V]… [--from TYPE]… [--keep] -- COMMAND ARGS…
//       One run per item, {} in COMMAND and --env replaced by the item, {n} by its index and {tmp} by a fresh folder deleted after; a dump at T,
//       analysed into DIR/N.txt and a row of DIR/table.md (MiB: RSS, GC committed, live, engine, the subsystems), the
//       dump deleted unless --keep. The reference pages: --each with their paths and htmlview headless, e.g.
//       BLAZOR_NATIVE_PLATFORM=Headless … -- dotnet build/bin/HtmlView/Release/net11.0/htmlview.dll {} 60
//   common/tools/mem.cs chromium URL SECONDS
//       PSS of headless Chromium's processes by type after SECONDS (/usr/bin/chromium-browser), for comparison.
//
// Engine = BlazorNative.* outside BlazorNative.Browser.*; the subsystem is the namespace's second part (Layout, Css,
// Style, Dom, Html, Text, Images, Paint, …; "(root)" is BlazorNative itself: the view, diagnostics, atoms).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;

if (args.Length == 0)
    return Usage();
var (options, command) = Split(args.Skip(1).ToArray());
switch (args[0])
{
    case "run" when options.ContainsKey("--out") && options.ContainsKey("--at") && command.Length > 0:
        await Run(command, Env(options), options["--out"][0], options["--at"][0].Split(',').Select(double.Parse).ToArray(), _ => { });
        return 0;
    case "analyse" when command.Length == 0 && options.ContainsKey(""):
    {
        var report = Analysis.Of(options[""][0], options.GetValueOrDefault("--from") ?? new List<string>());
        File.WriteAllText(options.GetValueOrDefault("--out")?[0] ?? "/dev/stdout", report.Text);
        return 0;
    }
    case "table" when options.ContainsKey("--out") && options.ContainsKey("--at") && options.ContainsKey("--each") && command.Length > 0:
        await Table(options, command);
        return 0;
    case "chromium" when options.ContainsKey("") && options[""].Count == 2:
        await Chromium(options[""][0], double.Parse(options[""][1]));
        return 0;
    default:
        return Usage();
}

static int Usage()
{
    Console.Error.WriteLine("usage: mem.cs run|analyse|table|chromium … (see the file's header)");
    return 2;
}

static (Dictionary<string, List<string>> Options, string[] Command) Split(string[] rest)
{
    var options = new Dictionary<string, List<string>>();
    int i = 0;
    for (; i < rest.Length && rest[i] != "--"; i++)
    {
        bool flag = rest[i] == "--keep";
        string key = rest[i].StartsWith("--") ? rest[i] : "";
        string value = flag ? "" : key == "" ? rest[i] : rest[++i];
        (options.TryGetValue(key, out var list) ? list : options[key] = new List<string>()).Add(value);
    }
    return (options, i < rest.Length ? rest[(i + 1)..] : Array.Empty<string>());
}

static Dictionary<string, string> Env(Dictionary<string, List<string>> options)
    => (options.GetValueOrDefault("--env") ?? new List<string>()).ToDictionary(p => p[..p.IndexOf('=')], p => p[(p.IndexOf('=') + 1)..]);

static (long Rss, long Pss, long Anon, long Hwm) Proc(int pid)
{
    long rss = 0, pss = 0, anon = 0, hwm = 0;
    try
    {
        foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 2) continue;
            if (p[0] == "Rss:") rss = long.Parse(p[1]);
            else if (p[0] == "Pss:") pss = long.Parse(p[1]);
            else if (p[0] == "Anonymous:") anon = long.Parse(p[1]);
        }
        foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            if (line.StartsWith("VmHWM:")) hwm = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
    }
    catch (IOException) { }
    return (rss, pss, anon, hwm);
}

// The dumps' paths with the resident set (KiB) when each was written.
static async Task<List<(string Dump, long RssKiB)>> Run(string[] command, Dictionary<string, string> env, string prefix, double[] times, Action<string> log)
{
    var start = new ProcessStartInfo(command[0]) { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string a in command.Skip(1)) start.ArgumentList.Add(a);
    foreach (var (k, v) in env) start.Environment[k] = v;
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(prefix))!);
    using var app = Process.Start(start)!;
    var output = new List<string>();
    var t0 = DateTime.UtcNow;
    double Now() => (DateTime.UtcNow - t0).TotalSeconds;
    void Line(string s) { if (s != null) lock (output) output.Add($"{Now(),7:F1} {s}"); }
    app.OutputDataReceived += (_, e) => Line(e.Data);
    app.ErrorDataReceived += (_, e) => Line(e.Data);
    app.BeginOutputReadLine();
    app.BeginErrorReadLine();
    var samples = new StringBuilder("t_s,rss_mib,pss_mib,anon_mib,hwm_mib\n");
    var dumps = new List<(string, long)>();
    try
    {
        foreach (double t in times)
        {
            while (Now() < t && !app.HasExited)
            {
                await Task.Delay(500);
                var m = Proc(app.Id);
                samples.Append($"{Now():F1},{m.Rss >> 10},{m.Pss >> 10},{m.Anon >> 10},{m.Hwm >> 10}\n");
            }
            if (app.HasExited)
                throw new InvalidOperationException($"{command[0]} exited with {app.ExitCode} before {t} s; its output is in {prefix}.log");
            var before = Proc(app.Id);
            string file = Path.GetFullPath($"{prefix}-{t}.dmp");
            new DiagnosticsClient(app.Id).WriteDump(DumpType.WithHeap, file);
            Line($"MEM dump {file}: RSS {before.Rss >> 10} MiB PSS {before.Pss >> 10} anon {before.Anon >> 10} peak {before.Hwm >> 10}");
            log($"dumped {file}: RSS {before.Rss >> 10} MiB, peak {before.Hwm >> 10}");
            dumps.Add((file, before.Rss));
        }
    }
    finally
    {
        if (!app.HasExited)
            app.Kill(true);
        await app.WaitForExitAsync();
        lock (output) File.WriteAllLines(prefix + ".log", output);
        File.WriteAllText(prefix + ".csv", samples.ToString());
    }
    return dumps;
}

static async Task Table(Dictionary<string, List<string>> options, string[] command)
{
    string dir = options["--out"][0];
    Directory.CreateDirectory(dir);
    double at = double.Parse(options["--at"][0]);
    var from = options.GetValueOrDefault("--from") ?? new List<string>();
    var items = options["--each"].SelectMany(e => e.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToArray();
    var rows = new List<(string Item, long Rss, Analysis A)>();
    for (int n = 0; n < items.Length; n++)
    {
        string tmp = Path.GetFullPath(Path.Combine(dir, $"tmp-{n}"));
        Directory.CreateDirectory(tmp);
        var filled = command.Select(a => a.Replace("{tmp}", tmp).Replace("{n}", n.ToString()).Replace("{}", items[n])).ToArray();
        var env = Env(options).ToDictionary(p => p.Key, p => p.Value.Replace("{tmp}", tmp).Replace("{n}", n.ToString()).Replace("{}", items[n]));
        string prefix = Path.Combine(dir, n.ToString());
        try
        {
            var dumps = await Run(filled, env, prefix, new[] { at }, Console.WriteLine);
            var a = Analysis.Of(dumps[0].Dump, from);
            File.WriteAllText(prefix + ".txt", $"{items[n]}\n\n{a.Text}");
            rows.Add((items[n], dumps[0].RssKiB, a));
            if (!options.ContainsKey("--keep"))
                File.Delete(dumps[0].Dump);
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"{items[n]}: {e.Message}");
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
    }
    var subsystems = rows.SelectMany(r => r.A.EngineBySubsystem.Keys).Distinct().OrderByDescending(s => rows.Sum(r => r.A.EngineBySubsystem.GetValueOrDefault(s))).ToList();
    var md = new StringBuilder();
    md.Append("| Item | RSS | GC committed | Live | Engine |");
    foreach (string s in subsystems) md.Append($" {s} |");
    foreach (string f in from) md.Append($" from {Names.Short(f)} |");
    md.Append("\n|---|---|---|---|---|").Append(string.Concat(Enumerable.Repeat("---|", subsystems.Count + from.Count))).Append('\n');
    foreach (var (item, rss, a) in rows)
    {
        md.Append($"| {(File.Exists(item) ? Path.GetFileName(item) : item)} | {Mib(rss << 10)} | {Mib(a.Committed)} | {Mib(a.Reachable)} | {Mib(a.EngineBySubsystem.Values.Sum())} |");
        foreach (string s in subsystems) md.Append($" {Mib(a.EngineBySubsystem.GetValueOrDefault(s))} |");
        foreach (string f in from) md.Append($" {Mib(a.From.GetValueOrDefault(f))} |");
        md.Append('\n');
    }
    File.WriteAllText(Path.Combine(dir, "table.md"), md.ToString());
    Console.Write(md);

    static string Mib(long bytes) => (bytes / 1048576.0).ToString("F1");
}

static async Task Chromium(string url, double seconds)
{
    string dir = Path.GetFullPath($"chromium-profile-{Environment.ProcessId}");
    var start = new ProcessStartInfo("/usr/bin/chromium-browser") { RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (var a in new[] { "--headless=new", "--user-data-dir=" + dir, "--window-size=1280,800", "--no-first-run", "--remote-debugging-port=0", url })
        start.ArgumentList.Add(a);
    using var p = Process.Start(start)!;
    p.BeginErrorReadLine();
    p.BeginOutputReadLine();
    long peakAll = 0;
    var last = new List<(int Id, string Type, long Rss, long Pss)>();
    var until = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < until)
    {
        await Task.Delay(500);
        last = Tree(p.Id).Select(id => { var m = Proc(id); return (id, Type(id), m.Rss, m.Pss); }).ToList();
        peakAll = Math.Max(peakAll, last.Sum(x => x.Pss));
    }
    foreach (var g in last.GroupBy(x => x.Type))
        Console.WriteLine($"{g.Key,-14} n={g.Count()} RSS {g.Sum(x => x.Rss) >> 10} MiB PSS {g.Sum(x => x.Pss) >> 10} MiB; per process PSS: {string.Join(", ", g.Select(x => x.Pss >> 10))}");
    Console.WriteLine($"all PSS {last.Sum(x => x.Pss) >> 10} MiB (peak {peakAll >> 10})");
    p.Kill(true);
    await p.WaitForExitAsync();
    Directory.Delete(dir, true);

    static IEnumerable<int> Tree(int root)
    {
        var parentOf = new Dictionary<int, int>();
        foreach (string d in Directory.GetDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(d), out int id)) continue;
            try { string s = File.ReadAllText($"/proc/{id}/stat"); parentOf[id] = int.Parse(s[(s.LastIndexOf(')') + 2)..].Split(' ')[1]); }
            catch (IOException) { }
        }
        var set = new HashSet<int> { root };
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var (child, parent) in parentOf)
                if (set.Contains(parent) && set.Add(child)) grew = true;
        }
        return set;
    }

    static string Type(int id)
    {
        try
        {
            var cmd = File.ReadAllText($"/proc/{id}/cmdline").Split('\0', ' ');
            string t = cmd.FirstOrDefault(c => c.StartsWith("--type="));
            string sub = cmd.FirstOrDefault(c => c.StartsWith("--utility-sub-type="));
            return t == null ? "browser" : t[7..] + (sub == null ? "" : ":" + sub.Split('.').Last());
        }
        catch (IOException) { return "?"; }
    }
}

sealed class Analysis
{
    public long Committed, Reachable;
    public Dictionary<string, long> EngineBySubsystem = new();
    public Dictionary<string, long> From = new();
    public string Text;

    static bool IsOwner(string n) =>
        (n.StartsWith("BlazorNative.") || n.StartsWith("Microsoft.AspNetCore.") || n.StartsWith("Acornima.") || n.StartsWith("Vortice."))
        && !n.Contains("<>c") && !n.Contains("+<") && !n.EndsWith("[]");

    static bool IsEngine(string n) => n.StartsWith("BlazorNative.") && !n.StartsWith("BlazorNative.Browser.");

    static string Subsystem(string type)
    {
        string n = type;
        int cut = n.IndexOfAny(new[] { '+', '`', '<' });
        if (cut > 0) n = n[..cut];
        var parts = n.Split('.');
        return parts.Length <= 2 ? "(root)" : parts[1];
    }

    public static Analysis Of(string dump, IReadOnlyList<string> fromTypes)
    {
        using var target = DataTarget.LoadDump(dump);
        using var runtime = target.ClrVersions[0].CreateRuntime();
        var heap = runtime.Heap;
        var a = new Analysis();
        var text = new StringWriter();
        void W(string s) => text.WriteLine(s);

        var typeIds = new Dictionary<string, int>();
        var typeNames = new List<string>();
        int TypeId(string n)
        {
            if (!typeIds.TryGetValue(n, out int i)) { i = typeNames.Count; typeNames.Add(n); typeIds[n] = i; }
            return i;
        }

        var owner = new Dictionary<ulong, int>();
        var parent = new Dictionary<ulong, ulong>();
        var queue = new Queue<ulong>();
        foreach (var root in heap.EnumerateRoots())
        {
            if (root.Object == 0 || owner.ContainsKey(root.Object)) continue;
            string t = heap.GetObjectType(root.Object)?.Name ?? "?";
            owner[root.Object] = IsOwner(t) ? TypeId(t) : TypeId("(root " + root.RootKind + ": " + Names.Short(t) + ")");
            queue.Enqueue(root.Object);
        }
        while (queue.Count > 0)
        {
            ulong o = queue.Dequeue();
            var obj = heap.GetObject(o);
            if (!obj.IsValid) continue;
            int own = owner[o];
            foreach (var r in obj.EnumerateReferences(carefully: false, considerDependantHandles: true))
            {
                if (r.Address == 0 || owner.ContainsKey(r.Address)) continue;
                string t = r.Type?.Name ?? "?";
                owner[r.Address] = IsOwner(t) ? TypeId(t) : own;
                parent[r.Address] = o;
                queue.Enqueue(r.Address);
            }
        }

        var byType = new Dictionary<string, (long S, long N)>();
        var dead = new Dictionary<string, (long S, long N)>();
        var byOwner = new Dictionary<int, (long S, long N)>();
        long total = 0, free = 0, lohReach = 0, lohDead = 0;
        var big = new List<(ulong A, long S, string T)>();
        var strings = new Dictionary<string, (long N, long S)>();
        var fromRoots = fromTypes.ToDictionary(t => t, _ => new List<ulong>());
        foreach (var seg in heap.Segments)
        {
            foreach (var obj in seg.EnumerateObjects())
            {
                if (!obj.IsValid) continue;
                long size = (long)obj.Size;
                if (obj.IsFree) { free += size; continue; }
                string t = obj.Type?.Name ?? "?";
                total += size;
                if (!owner.TryGetValue(obj.Address, out int own))
                {
                    var d = dead.GetValueOrDefault(t); dead[t] = (d.S + size, d.N + 1);
                    if (seg.Kind == GCSegmentKind.Large) lohDead += size;
                    continue;
                }
                a.Reachable += size;
                if (seg.Kind == GCSegmentKind.Large) lohReach += size;
                var b = byType.GetValueOrDefault(t); byType[t] = (b.S + size, b.N + 1);
                var c = byOwner.GetValueOrDefault(own); byOwner[own] = (c.S + size, c.N + 1);
                if (IsEngine(typeNames[own])) a.EngineBySubsystem[Subsystem(typeNames[own])] = a.EngineBySubsystem.GetValueOrDefault(Subsystem(typeNames[own])) + size;
                if (size >= 85000) big.Add((obj.Address, size, t));
                if (fromRoots.TryGetValue(t, out var list)) list.Add(obj.Address);
                if (obj.Type?.IsString == true && size < 20000 && IsEngine(typeNames[own]))
                {
                    string s = obj.AsString(10000) ?? "";
                    var e = strings.GetValueOrDefault(s); strings[s] = (e.N + 1, e.S + size);
                }
            }
        }
        a.Committed = heap.Segments.Sum(s => (long)s.CommittedMemory.Length);

        W($"GC heap: committed {a.Committed >> 20} MiB, objects {total >> 20} MiB, reachable {a.Reachable >> 20} MiB (large object heap {lohReach >> 20}, dead there {lohDead >> 20}), free space {free >> 20} MiB, {owner.Count:N0} objects reachable");
        W($"\nEngine-owned, by subsystem (KiB): {a.EngineBySubsystem.Values.Sum() >> 10} in all");
        foreach (var (s, v) in a.EngineBySubsystem.OrderByDescending(p => p.Value))
            W($"  {v >> 10,9}  {s}");

        foreach (var (type, roots) in fromRoots)
        {
            var seen = new HashSet<ulong>();
            var stack = new Stack<ulong>(roots);
            long bytes = 0;
            while (stack.Count > 0)
            {
                ulong o = stack.Pop();
                if (!seen.Add(o)) continue;
                var obj = heap.GetObject(o);
                if (!obj.IsValid) continue;
                bytes += (long)obj.Size;
                foreach (var r in obj.EnumerateReferences(carefully: false, considerDependantHandles: true))
                    if (r.Address != 0 && !seen.Contains(r.Address)) stack.Push(r.Address);
            }
            a.From[type] = bytes;
            W($"\nReachable from the {roots.Count:N0} {Names.Short(type)}: {bytes >> 10} KiB in {seen.Count:N0} objects");
        }

        W("\nEngine types, reachable (top 60; KiB, count):");
        foreach (var (t, v) in byType.Where(p => p.Key.Contains("BlazorNative.") && !p.Key.Contains("BlazorNative.Browser.")).OrderByDescending(p => p.Value.S).Take(60))
            W($"  {v.S >> 10,9} {v.N,10:N0}  {Names.Short(t)}");
        W("\nOwners (nearest engine, browser or Blazor type on the path; top 80; KiB, objects):");
        foreach (var (o, v) in byOwner.OrderByDescending(p => p.Value.S).Take(80))
            W($"  {v.S >> 10,9} {v.N,10:N0}  {Names.Short(typeNames[o])}");
        W("\nAll types, reachable (top 60; KiB, count):");
        foreach (var (t, v) in byType.OrderByDescending(p => p.Value.S).Take(60))
            W($"  {v.S >> 10,9} {v.N,10:N0}  {Names.Short(t)}");
        W("\nLarge objects (>= 85,000 B), reachable, top 40, with the walk's path:");
        foreach (var (address, size, t) in big.OrderByDescending(b => b.S).Take(40))
        {
            var chain = new List<string>();
            ulong o = address;
            for (int i = 0; i < 8 && parent.TryGetValue(o, out ulong p); i++) { o = p; chain.Add(Names.Short(heap.GetObjectType(o)?.Name ?? "?")); }
            W($"  {size >> 10,8} KiB {Names.Short(t)} < {string.Join(" < ", chain)}");
        }
        long strTotal = strings.Values.Sum(v => v.S), strUnique = strings.Sum(p => p.Value.S / p.Value.N);
        W($"\nEngine-owned strings under 20 KB: {strings.Values.Sum(v => v.N):N0}, {strTotal >> 10} KiB, of it duplicates {(strTotal - strUnique) >> 10} KiB. Top duplicates:");
        foreach (var (s, v) in strings.OrderByDescending(p => p.Value.S - p.Value.S / p.Value.N).Take(25))
            W($"  {(v.S - v.S / v.N) >> 10,8} KiB x{v.N,8:N0}  \"{(s.Length > 60 ? s[..60] + "…" : s).Replace("\n", "\\n")}\"");
        W("\nDead objects, not yet collected, by type (top 25; KiB, count):");
        foreach (var (t, v) in dead.OrderByDescending(p => p.Value.S).Take(25))
            W($"  {v.S >> 10,9} {v.N,10:N0}  {Names.Short(t)}");
        a.Text = text.ToString();
        return a;
    }
}

static class Names
{
    public static string Short(string n) => n.Replace("System.Collections.Generic.", "").Replace("BlazorNative.Browser.", "B.").Replace("BlazorNative.", "");
}
