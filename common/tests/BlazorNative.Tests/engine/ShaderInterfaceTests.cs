using System.Text.RegularExpressions;

namespace BlazorNative.Tests;

/// <summary>
/// The UI shaders pass nothing between stages as a struct: an Android 10 phone's driver crashed on the flat struct
/// inputs of Performance-Plan.md P12, which lavapipe and RADV accept (Engineering-Notes.md, Platforms).
/// </summary>
public partial class ShaderInterfaceTests
{
    private static readonly string Shaders = Repository.Path("1-engine/vulkan/BlazorNative.Vulkan/shaders");

    [GeneratedRegex(@"\bstruct\s+(\w+)")]
    private static partial Regex StructDeclaration();

    [GeneratedRegex(@"^\s*(?:layout\s*\([^)]*\)\s*)?(?:(?:flat|smooth|noperspective|centroid|sample)\s+)*(?:in|out)\s+(\w+)\s+\w+", RegexOptions.Multiline)]
    private static partial Regex StageVariable();

    [Fact]
    public void NoStructCrossesBetweenStages()
    {
        string[] files = Directory.GetFiles(Shaders);
        HashSet<string> structs = files.SelectMany(f => StructDeclaration().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).ToHashSet();
        Assert.Contains("Quad", structs);
        string[] stages = files.Where(f => f.EndsWith(".vert") || f.EndsWith(".frag")).ToArray();
        Assert.NotEmpty(stages);
        string[] structVariables = stages
            .SelectMany(f => StageVariable().Matches(File.ReadAllText(f)).Where(m => structs.Contains(m.Groups[1].Value)).Select(m => $"{Path.GetFileName(f)}: {m.Value.Trim()}"))
            .ToArray();
        Assert.Empty(structVariables);
    }

    [GeneratedRegex(@"layout\s*\(\s*location\s*=\s*(\d+)\s*\)\s*(?:flat\s+)?out\b")]
    private static partial Regex VertexOutput();

    /// <summary>
    /// The vertex shaders' outputs fit the 16 locations every Vulkan device has (maxVertexOutputComponents is at least 64),
    /// each a vec4 at most (Performance-Plan.md P26).
    /// </summary>
    [Fact]
    public void VertexOutputsFitSixteenLocations()
    {
        foreach (string file in Directory.GetFiles(Shaders, "*.vert"))
        {
            int[] locations = VertexOutput().Matches(File.ReadAllText(file)).Select(m => int.Parse(m.Groups[1].Value)).ToArray();
            Assert.NotEmpty(locations);
            Assert.True(locations.Max() < 16, $"{Path.GetFileName(file)}: location {locations.Max()}");
            Assert.Equal(locations.Length, locations.Distinct().Count());
        }
    }

    [Theory]
    [InlineData("layout(location = 0) flat in Quad quad;", true)]
    [InlineData("layout(location = 0) flat out Glyph instance;", true)]
    [InlineData("layout(location = 0) flat in vec4 qRect;", false)]
    [InlineData("layout(location = 0) out vec4 colour;", false)]
    public void StageVariablesAreFound(string line, bool isStruct)
        => Assert.Equal(isStruct, StageVariable().Match(line) is { Success: true } m && m.Groups[1].Value is "Quad" or "Glyph");
}
