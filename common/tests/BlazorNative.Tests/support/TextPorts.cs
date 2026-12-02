using BlazorNative.Layout;

namespace BlazorNative.Tests;

internal static class TextPorts
{
    /// <summary>The tests that use <see cref="Vendored"/>: the port, like the engine, belongs to one thread at a time.</summary>
    public const string Collection = "vendored text port";

    /// <summary>The text library over the vendored fonts, shared: loading the fonts once is enough for every test.</summary>
    public static readonly ITextPort Vendored = BlazorNative.Text.TextPort.Load(Repository.Path("1-engine/text/fonts"));
}
