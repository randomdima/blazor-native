using System.Text.RegularExpressions;
using BlazorNative.Components;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorNative.Tests;

/// <summary>
/// 4-apps/uidemo/UiDemo's host page as the tests load it: its <c>wwwroot/index.html</c> with each linked stylesheet inlined as
/// a <c>style</c> element and its scripts left out, so a test page has the app's markup and rules without reading its static
/// web assets (the head's <c>base</c> would send a file path's URLs to the root); and its
/// services as its native startup registers them.
/// </summary>
internal static partial class UiDemoPage
{
    /// <summary>The app's static web assets in the source tree.</summary>
    public static string WebRoot(params string[] file) => Repository.Path(["4-apps/uidemo/UiDemo/wwwroot", .. file]);

    public static readonly string Markup = Inline(File.ReadAllText(WebRoot("index.html")));

    /// <summary>The stylesheets the host page links, in order.</summary>
    public static IEnumerable<string> Sheets => Link().Matches(File.ReadAllText(WebRoot("index.html"))).Select(m => m.Groups[1].Value);

    /// <summary>What the app's components inject, as its native startup adds them.</summary>
    public static ServiceProvider Services() => UiDemo.DemoServices.AddDemoServices(new ServiceCollection().AddUiComponents()).BuildServiceProvider();

    /// <summary>The sheets inlined; the scripts left out, which never run and which the parser would report.</summary>
    private static string Inline(string html) => Script().Replace(Link().Replace(html, m => "<style>\n" + File.ReadAllText(WebRoot(m.Groups[1].Value)) + "</style>"), "");

    [GeneratedRegex("""<link rel="stylesheet" href="([^"]+)" />""")]
    private static partial Regex Link();

    [GeneratedRegex("""<script[^>]*></script>\s*""")]
    private static partial Regex Script();
}
