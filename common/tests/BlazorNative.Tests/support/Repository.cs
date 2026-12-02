namespace BlazorNative.Tests;

/// <summary>Paths in the repository, found from the test assembly's location (build/host/...).</summary>
/// <remarks>The root is the folder holding global.json, as the file-based programs find it (1-engine/common/tools/programs/Repository.cs).</remarks>
internal static class Repository
{
    public static readonly string Root = FindRoot();

    public static string Path(params string[] parts) => System.IO.Path.Combine([Root, .. parts]);

    /// <summary>The reference pages, or a file among them (1-engine/common/tests/reference/pages).</summary>
    public static string ReferencePages(params string[] file) => Path(["1-engine/common/tests/reference/pages", .. file]);

    /// <summary>Chromium's references of those pages, or one of them: screenshots, geometry, computed styles (1-engine/common/tests/reference/expected).</summary>
    public static string ReferenceExpected(params string[] file) => Path(["1-engine/common/tests/reference/expected", .. file]);

    /// <summary>The vendored fonts, or one of them.</summary>
    public static string Fonts(params string[] file) => Path(["1-engine/text/fonts", .. file]);

    /// <summary>The text slice's references from HarfBuzz, FreeType and ICU, or one of them (1-engine/text/tests, written by its text-reference.cs).</summary>
    public static string TextReferences(params string[] file) => Path(["1-engine/text/tests", .. file]);

    /// <summary>The tests' own snapshots: display-list dumps and line layouts, reviewed when rewritten.</summary>
    public static string Snapshots(params string[] file) => Path(["common/tests/BlazorNative.Tests/snapshots", .. file]);

    private static string FindRoot()
    {
        for (string directory = AppContext.BaseDirectory; directory != null; directory = System.IO.Path.GetDirectoryName(directory))
        {
            if (File.Exists(System.IO.Path.Combine(directory, "global.json")))
                return directory;
        }
        throw new InvalidOperationException("the repository root is not above " + AppContext.BaseDirectory);
    }
}
