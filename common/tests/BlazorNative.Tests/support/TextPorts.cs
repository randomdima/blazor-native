using BlazorNative.Layout;

namespace BlazorNative.Tests;

internal static class TextPorts
{
    /// <summary>The tests that use <see cref="Vendored"/>: the port, like the engine, belongs to one thread at a time.</summary>
    public const string Collection = "vendored text port";

    /// <summary>The text library over the vendored fonts, shared: loading the fonts once is enough for every test.</summary>
    public static readonly ITextPort Vendored = BlazorNative.Text.TextPort.Load(Repository.Fonts());

    /// <summary>Every vendored face by file name, as `1-engine/text/tests/text-reference.cs` takes them, so a face added without its references fails.</summary>
    public static TheoryData<string> Fonts => new(Directory.GetFiles(Repository.Fonts(), "*.ttf").Select(Path.GetFileName).Order(StringComparer.Ordinal));
}
