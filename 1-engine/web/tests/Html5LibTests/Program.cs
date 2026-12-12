using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BlazorNative.Html.Tests
{
    /// <summary>
    /// Runs html5lib-tests against the HTML parser: <c>--suite DIR</c> (the checkout), <c>--baseline FILE</c> (each file's
    /// pass count; the run fails when one drops), <c>--accept</c> (write the run as the baseline), <c>--report FILE</c>
    /// (every failure, input, expected and got, in Markdown), <c>--filter TEXT</c> (files whose name contains it; not compared).
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string suite = Option(args, "--suite") ?? throw new ArgumentException("--suite DIR");
            string baseline = Option(args, "--baseline");
            string report = Option(args, "--report");
            string filter = Option(args, "--filter");
            bool accept = args.Contains("--accept");

            var results = new List<FileResult>();
            var failures = new StringBuilder();
            foreach (string file in Files(suite, "tokenizer", "*.test", filter))
                results.Add(TokenizerSuite.Run(file, failures));
            foreach (string file in Files(suite, "tree-construction", "*.dat", filter))
                results.Add(TreeSuite.Run(file, failures));
            foreach (string file in Files(suite, "tree-construction", "*.dat", filter))
                results.Add(TreeSuite.Run(file, failures, chunked: true));
            foreach (string file in Files(suite, "encoding", "*.dat", filter))
                results.Add(EncodingSuite.Run(file, failures));

            results.RemoveAll(result => result.Total == 0);
            foreach (FileResult result in results)
                Console.WriteLine($"{result.Name,-48} {result.Passed,5} / {result.Total,-5} {Percent(result.Passed, result.Total)}");
            foreach (IGrouping<string, FileResult> kind in results.GroupBy(r => r.Name.Split('/')[0]))
                Console.WriteLine($"{kind.Key + " (all)",-48} {kind.Sum(r => r.Passed),5} / {kind.Sum(r => r.Total),-5} {Percent(kind.Sum(r => r.Passed), kind.Sum(r => r.Total))}");
            if (report != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
                File.WriteAllText(report, "# html5lib-tests failures\n\n" + failures);
                Console.WriteLine($"failures: {report}");
            }
            if (baseline == null || filter != null)
                return 0;
            if (accept)
            {
                Baseline.Write(baseline, results);
                Console.WriteLine($"baseline written: {baseline}");
                return 0;
            }
            return Baseline.Compare(baseline, results) ? 0 : 1;
        }

        private static string Option(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private static IEnumerable<string> Files(string suite, string folder, string pattern, string filter)
        {
            string directory = Path.Combine(suite, folder);
            return Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly)
                .Where(file => filter == null || Path.GetFileName(file).Contains(filter, StringComparison.Ordinal))
                .OrderBy(file => file, StringComparer.Ordinal);
        }

        private static string Percent(int passed, int total) => total == 0 ? "" : $"{100.0 * passed / total:0.0}%";
    }

    /// <summary>A suite file's result: <see cref="Name"/> is its folder and name (<c>tokenizer/test1.test</c>).</summary>
    internal sealed record FileResult(string Name, int Passed, int Total);

    /// <summary>The stored pass counts: a tab-separated line per file, name, passed and total.</summary>
    internal static class Baseline
    {
        public static void Write(string path, List<FileResult> results)
        {
            var text = new StringBuilder("# html5lib-tests baseline: the last accepted run (1-engine/web/tests/Html5LibTests). Pass counts may not drop.\n");
            foreach (FileResult result in results)
                text.Append($"{result.Name}\t{result.Passed}\t{result.Total}\n");
            File.WriteAllText(path, text.ToString());
        }

        /// <summary>Whether every file passes at least as many as before (a file whose total changed: at least the same rate).</summary>
        public static bool Compare(string path, List<FileResult> results)
        {
            if (!File.Exists(path))
            {
                Console.WriteLine($"no baseline at {path}: run with -p:Html5LibAccept=true to record one");
                return false;
            }
            var stored = File.ReadAllLines(path).Where(line => line.Length > 0 && line[0] != '#')
                .Select(line => line.Split('\t')).ToDictionary(fields => fields[0], fields => (Passed: int.Parse(fields[1]), Total: int.Parse(fields[2])));
            bool ok = true;
            int improved = 0;
            foreach (FileResult result in results)
            {
                if (!stored.TryGetValue(result.Name, out var before))
                    continue;
                bool dropped = before.Total == result.Total ? result.Passed < before.Passed : (double)result.Passed / result.Total < (double)before.Passed / before.Total;
                if (dropped)
                {
                    Console.WriteLine($"DROP {result.Name}: {result.Passed}/{result.Total}, baseline {before.Passed}/{before.Total}");
                    ok = false;
                }
                else if (result.Passed > before.Passed)
                    improved++;
            }
            Console.WriteLine(ok ? $"baseline held ({improved} files improved{(improved > 0 ? ": accept with -p:Html5LibAccept=true" : "")})" : "baseline dropped");
            return ok;
        }
    }
}
