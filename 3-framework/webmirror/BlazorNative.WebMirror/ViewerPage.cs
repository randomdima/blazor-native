using System.Net;
using System.Text.RegularExpressions;

namespace BlazorNative.WebMirror;

/// <summary>
/// The page a viewer loads (Web-Mirror-Plan.md §4): the app's host page with every script left out and the applier added,
/// so its styles load before the first batch; for an app that renders the whole document, a page with only its base and
/// the applier. The first batch replaces the page's tree with the app's, head and body.
/// </summary>
/// <remarks>
/// Every script goes, not only Blazor's boot script: natively none runs, and the viewer shows what the native document is.
/// The scripts of the mirrored tree are made inert by the applier.
/// </remarks>
internal static partial class ViewerPage
{
    [GeneratedRegex(@"<script\b[^>]*?(/>|>[\s\S]*?</script\s*>)", RegexOptions.IgnoreCase)]
    private static partial Regex Script();

    [GeneratedRegex(@"</head\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadEnd();

    /// <param name="hostPage">The host page's markup; null for an app that renders the whole document.</param>
    /// <param name="basePath">The app's base path, ending in '/'.</param>
    public static string Of(string hostPage, string basePath)
    {
        string applier = $"<script src=\"{WebUtility.HtmlEncode(basePath + MirrorHttpServer.ApplierPath)}\" defer></script>";
        if (hostPage == null)
            return $"<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\" /><base href=\"{WebUtility.HtmlEncode(basePath)}\" />{applier}</head><body></body></html>\n";
        string page = Script().Replace(hostPage.TrimStart('﻿'), "");
        Match head = HeadEnd().Match(page);
        return head.Success ? page.Insert(head.Index, applier) : applier + page;
    }
}
