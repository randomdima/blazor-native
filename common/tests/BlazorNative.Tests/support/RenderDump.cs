using Xunit.Abstractions;
using Xunit.Sdk;

namespace BlazorNative.Tests;

/// <summary>Frames written as PNGs to look at, on request: BLAZOR_NATIVE_RENDER_DUMP=1 (Engineering-Notes.md, "Tests").</summary>
internal static class RenderDump
{
    public static readonly bool Requested = Environment.GetEnvironmentVariable("BLAZOR_NATIVE_RENDER_DUMP") == "1";

    /// <summary>Writes the pixels (0xRRGGBB) to .tmp/ui-render/<paramref name="file"/>.</summary>
    public static void Write(string file, int width, int height, uint[] pixels)
    {
        string directory = Repository.Path(".tmp/ui-render");
        Directory.CreateDirectory(directory);
        Png.Write(Path.Combine(directory, file), width, height, pixels);
    }
}

/// <summary>
/// A theory that only writes pictures, so it exists only when they are asked for (<see cref="RenderDump.Requested"/>):
/// otherwise it is not discovered, rather than passing having done nothing.
/// </summary>
[XunitTestCaseDiscoverer("BlazorNative.Tests.RenderDumpTheoryDiscoverer", "BlazorNative.Tests")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class RenderDumpTheoryAttribute : TheoryAttribute;

public sealed class RenderDumpTheoryDiscoverer(IMessageSink diagnosticMessageSink) : TheoryDiscoverer(diagnosticMessageSink)
{
    public override IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo theoryAttribute)
        => RenderDump.Requested ? base.Discover(discoveryOptions, testMethod, theoryAttribute) : [];
}
