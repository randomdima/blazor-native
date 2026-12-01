using RowsBench;

// rowsbench N [FONTDIR] | --page ROWS PATH: one row of a 1,000-row list changed N times, through Razor and the direct
// API, then the list edits at 1,000 and 10,000 rows (Bench; Components-Plan.md U4.5, Performance-Plan.md P7); it turns
// the engine's diagnostics on unless they are set either way. --page writes the bench's list of ROWS rows as a page, for
// pagebench's changes (Performance-Plan.md P13).
const string App = "rowsbench";
if (args.Length is 1 or 2 && int.TryParse(args[0], out int changes) && changes > 0)
{
    BlazorNative.PerformanceDiagnostics.EnableUnlessConfigured();  // the bench reports bytes and counters; BLAZOR_NATIVE_DIAGNOSTICS=0 measures without
    return Bench.Run(App, changes, args.Length > 1 ? args[1] : null);
}
if (args.Length == 3 && args[0] == "--page" && int.TryParse(args[1], out int rows) && rows > 0)
    return Bench.WritePage(App, rows, args[2]);
Console.WriteLine($"{App}: usage: {App} N [FONTDIR] | --page ROWS PATH");
return 2;
