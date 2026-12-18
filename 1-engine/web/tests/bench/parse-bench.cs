#!/usr/bin/env -S dotnet run --file
#:project ../../BlazorNative.Html/BlazorNative.Html.csproj
#:property PublishAot=false
// The HTML parser's speed against the strict parser (Web-Pages-Plan.md WE2): a generated well-formed page both accept,
// parsed whole by each, and by the HTML parser from bytes in 16 KB pieces as a network gives them; then any pages named,
// by the HTML parser alone. The median of the runs after a warm-up, with the bytes each parse allocates.
//
//   dotnet run -c Release --file 1-engine/web/tests/bench/parse-bench.cs -- [--sections N] [--runs N] [PAGE.html ...]
//
// -c Release on the command line: a #:property Configuration=Release line left this program and the parser unoptimised
// (Engineering-Notes.md, Oracles and generators).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using BlazorNative;
using BlazorNative.Html;
using BlazorNative.Parsing;

int sections = 120, runs = 40;
var pages = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--sections")
        sections = int.Parse(args[++i]);
    else if (args[i] == "--runs")
        runs = int.Parse(args[++i]);
    else
        pages.Add(args[i]);
}

string page = Page(sections);
byte[] bytes = Encoding.UTF8.GetBytes(page);
int elements = HtmlParser.Parse(page).DocumentElement is { } root ? Count(root) : 0;
Console.WriteLine($"generated page: {sections} sections, {bytes.Length / 1024} KB, {elements} elements");
if (MarkupParser.Parse(page, "bench", new AtomTable(), new Diagnostics()) == null)
    throw new InvalidOperationException("the strict parser refused the generated page");
Report("strict parser (MarkupParser.Parse)", bytes.Length, () => MarkupParser.Parse(page, "bench", new AtomTable(), new Diagnostics()));
Report("HTML parser, text (HtmlParser.Parse)", bytes.Length, () => HtmlParser.Parse(page));
Report("HTML parser, bytes in 16 KB pieces", bytes.Length, () => Pieces(bytes));
foreach (string path in pages)
{
    byte[] data = File.ReadAllBytes(path);
    int count = HtmlParser.Parse(data).DocumentElement is { } element ? Count(element) : 0;
    Report($"{Path.GetFileName(path)} ({data.Length / 1024} KB, {count} elements)", data.Length, () => HtmlParser.Parse(data));
}

void Report(string name, int length, Func<object> parse)
{
    for (int i = 0; i < 10; i++)
        parse();
    var times = new List<double>();
    long allocated = 0;
    for (int i = 0; i < runs; i++)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        parse();
        times.Add(watch.Elapsed.TotalMilliseconds);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    }
    times.Sort();
    double median = times[times.Count / 2];
    Console.WriteLine($"{name,-56} {median,8:0.00} ms  {length / 1048576.0 / (median / 1000),7:0.0} MB/s  {allocated / 1048576.0,6:0.0} MB allocated");
}

static object Pieces(byte[] bytes)
{
    var parser = new HtmlDocumentParser();
    for (int at = 0; at < bytes.Length; at += 16384)
    {
        parser.Append(bytes.AsSpan(at, Math.Min(16384, bytes.Length - at)));
        parser.Run();
    }
    parser.Close();
    parser.Run();
    return parser.Document;
}

static int Count(BlazorNative.Dom.Element element)
{
    int count = 1;
    for (var child = element.FirstElementChild; child != null; child = child.NextElementSibling)
        count += Count(child);
    return count;
}

// A page as an article site's: a header and navigation, then sections of headings, paragraphs with inline markup and
// links, lists, a table and a form; quoted attributes and closed elements throughout, so both parsers take it.
static string Page(int sections)
{
    var html = new StringBuilder("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\" />\n<title>Bench</title>\n<link rel=\"stylesheet\" href=\"site.css\" />\n</head>\n<body>\n");
    html.Append("<header class=\"site\"><nav><ul>");
    for (int i = 0; i < 8; i++)
        html.Append($"<li><a href=\"/section/{i}\" class=\"nav-link\">Section {i}</a></li>");
    html.Append("</ul></nav></header>\n<main>\n");
    for (int s = 0; s < sections; s++)
    {
        html.Append($"<section id=\"s{s}\" class=\"card\">\n<h2>Heading {s} &amp; more</h2>\n");
        for (int p = 0; p < 3; p++)
            html.Append($"<p class=\"text\">Lorem ipsum dolor sit amet, <em>consectetur</em> adipiscing elit, sed do <strong>eiusmod</strong> tempor incididunt ut labore et dolore magna aliqua. See <a href=\"/article/{s}/{p}\">the article</a> and <code>sample()</code>.</p>\n");
        html.Append("<ul class=\"list\">");
        for (int i = 0; i < 4; i++)
            html.Append($"<li data-index=\"{i}\"><span class=\"label\">Item {i}</span> <span class=\"value\">{i * s}</span></li>");
        html.Append("</ul>\n<table><thead><tr><th>Name</th><th>Value</th></tr></thead><tbody>");
        for (int r = 0; r < 3; r++)
            html.Append($"<tr><td>Row {r}</td><td>{r * 7 + s}</td></tr>");
        html.Append("</tbody></table>\n<form action=\"/go\"><input type=\"text\" name=\"q\" value=\"\" /><button type=\"submit\">Go</button></form>\n</section>\n");
    }
    html.Append("</main>\n<footer><p>Footer &copy; 2026</p></footer>\n</body>\n</html>\n");
    return html.ToString();
}
