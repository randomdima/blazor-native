namespace BlazorNative.Css
{
    /// <summary>
    /// The user-agent stylesheet (UI-Engine-Plan.md §4.4): the WHATWG HTML rendering section's rules (§15.3) for the
    /// elements the engine knows, in its subset: list items with their markers, form controls (U3's), frames (Mirror-Plan.md N1),
    /// and tables (Hosting-Model-Plan.md HM6) as Chromium's sheet gives them, a cell's 1 px padding being what Chromium's
    /// <c>table</c> element adds to its cells without a <c>cellpadding</c>; a <c>dialog</c> shown only while open
    /// (Hosting-Model-Plan.md HM9; the open one's own box is Tech-Debt E15).
    /// </summary>
    public static class UserAgentStyleSheet
    {
        public const string Source = "(user agent)";

        public const string Text = """
            html, body, div, p, pre, blockquote, figure, figcaption, header, footer, nav, main, article, aside, section,
            h1, h2, h3, h4, h5, h6, ul, ol, hr, dialog { display: block; }
            dialog:not([open]) { display: none; }
            li { display: list-item; }
            ol { list-style-type: decimal; }
            ul ul, ol ul { list-style-type: circle; }
            ul ul ul, ul ol ul, ol ul ul, ol ol ul { list-style-type: square; }
            head, title, meta, link, style, script, base { display: none; }
            slot { display: contents; }
            svg:not(:root) { overflow: hidden; }
            [hidden] { display: none; }

            body { margin: 8px; }
            p, blockquote, figure, ul, ol, pre { margin-top: 1em; margin-bottom: 1em; }
            blockquote, figure { margin-left: 40px; margin-right: 40px; }
            ul, ol { padding-left: 40px; }

            h1 { font-size: 2em; margin-top: 0.67em; margin-bottom: 0.67em; }
            h2 { font-size: 1.5em; margin-top: 0.83em; margin-bottom: 0.83em; }
            h3 { font-size: 1.17em; margin-top: 1em; margin-bottom: 1em; }
            h4 { margin-top: 1.33em; margin-bottom: 1.33em; }
            h5 { font-size: 0.83em; margin-top: 1.67em; margin-bottom: 1.67em; }
            h6 { font-size: 0.67em; margin-top: 2.33em; margin-bottom: 2.33em; }
            h1, h2, h3, h4, h5, h6, b, strong { font-weight: bold; }
            b, strong { font-weight: bolder; }
            i, em { font-style: italic; }
            code, pre { font-family: monospace; }
            pre { white-space: pre; }
            small { font-size: smaller; }
            sub { vertical-align: sub; font-size: smaller; }
            sup { vertical-align: super; font-size: smaller; }
            u { text-decoration: underline; }
            s { text-decoration: line-through; }
            mark { background-color: yellow; color: black; }
            a[href] { color: #0000ee; text-decoration: underline; cursor: pointer; }
            :focus-visible { outline: 2px solid #101010; }
            label { cursor: default; }
            input, textarea, button { margin: 0; font-family: Arial; font-size: 13.3333px; appearance: auto; }
            input, textarea { display: inline-block; color: black; background-color: white; border: 2px inset #767676; padding: 1px 2px; cursor: text; }
            input { overflow: clip; }
            textarea { white-space: pre-wrap; overflow-wrap: break-word; overflow: auto; font-family: monospace; padding: 2px; border-width: 1px; border-style: solid; }
            input[type=checkbox], input[type=radio] { box-sizing: border-box; margin: 3px 3px 3px 4px; padding: 0;
                border: none; background-color: transparent; overflow: visible; cursor: default; }
            input[type=radio] { margin: 3px 3px 0 5px; }
            button, input[type=button], input[type=submit], input[type=reset] { display: inline-block; padding: 1px 6px; border: 2px outset #767676;
                background-color: #efefef; color: black; text-align: center; overflow: visible; cursor: default; box-sizing: border-box; }
            input[type=hidden] { display: none; }
            select { display: inline-block; box-sizing: border-box; margin: 0; font-family: Arial; font-size: 13.3333px; appearance: auto;
                color: black; background-color: white; border: 1px solid #767676; padding: 1px 24px 1px 4px; white-space: pre; overflow: clip; cursor: default; align-items: center; }
            select:disabled { opacity: 0.7; }
            option { display: block; min-width: 24px; min-height: 24px; padding: 0 2px 1px; white-space: nowrap; align-items: center; gap: 7px; }
            hr { color: gray; border-style: inset; border-width: 1px; margin: 0.5em auto; }
            img, canvas { overflow: clip; }
            iframe { border: 2px inset; overflow: clip; }
            table { display: table; border-collapse: separate; border-spacing: 2px; box-sizing: border-box; text-indent: initial; }
            caption { display: table-caption; text-align: -webkit-center; }
            colgroup { display: table-column-group; }
            col { display: table-column; }
            thead { display: table-header-group; vertical-align: middle; border-color: inherit; }
            tbody { display: table-row-group; vertical-align: middle; border-color: inherit; }
            tfoot { display: table-footer-group; vertical-align: middle; border-color: inherit; }
            table > tr { vertical-align: middle; }
            tr { display: table-row; vertical-align: inherit; border-color: inherit; }
            td, th { display: table-cell; vertical-align: inherit; padding: 1px; }
            th { font-weight: bold; text-align: -internal-center; }
            """;

        public static CssStyleSheet Parse(AtomTable atoms, Diagnostics diagnostics) => CssStyleSheet.Parse(Text, Source, CssOrigin.UserAgent, atoms, diagnostics);

        /// <summary>The rule §15.3.1 adds for a document with scripting enabled: its <c>noscript</c> content is not rendered.</summary>
        public const string ScriptingText = "\nnoscript { display: none !important; }";

        /// <summary>The sheet for a document with scripting <paramref name="scripting"/>: <see cref="Text"/>, and <see cref="ScriptingText"/> when on.</summary>
        public static CssStyleSheet Parse(AtomTable atoms, Diagnostics diagnostics, bool scripting)
            => scripting ? CssStyleSheet.Parse(Text + ScriptingText, Source, CssOrigin.UserAgent, atoms, diagnostics) : Parse(atoms, diagnostics);
    }
}
