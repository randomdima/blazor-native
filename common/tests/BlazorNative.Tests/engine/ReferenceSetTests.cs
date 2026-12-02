using System.Security.Cryptography;
using System.Text.Json;

namespace BlazorNative.Tests;

/// <summary>
/// The Chromium references (1-engine/common/tests/harness/ui-reference.cs) are complete and as the manifest says: every page has its screenshot
/// and geometry, every value is on Chromium's 1/64 px grid, and they were made with the vendored fonts as they are now.
/// </summary>
public class ReferenceSetTests
{
    private static readonly string References = Repository.Path("1-engine/common/tests/reference/expected");

    private static JsonElement Manifest() => JsonDocument.Parse(File.ReadAllText(Path.Combine(References, "references.json"))).RootElement;

    [Fact]
    public void EveryPageHasItsReferences()
    {
        JsonElement pages = Manifest().GetProperty("pages");
        string[] names = Directory.GetFiles(Repository.Path("1-engine/common/tests/reference/pages"), "*.html").Select(Path.GetFileNameWithoutExtension).Order().ToArray();
        Assert.NotEmpty(names);
        Assert.Equal(names, pages.EnumerateObject().Select(p => p.Name).Where(n => !n.Contains('@')).Order().ToArray());
        string[] atRatios = pages.EnumerateObject().Select(p => p.Name).Where(n => n.Contains('@')).ToArray();
        Assert.All(atRatios, n => Assert.Contains(n[..n.IndexOf('@')], names));
        foreach (string name in names.Concat(atRatios))
        {
            string png = Path.Combine(References, name + ".png");
            Assert.True(File.Exists(png), name);
            Assert.Equal(pages.GetProperty(name).GetProperty("png_sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(png))));
        }
    }

    [Fact]
    public void GeometryIsOnTheSixtyFourthPixelGrid()
    {
        foreach (string file in Directory.GetFiles(References, "*.json").Where(f => !f.EndsWith("references.json", StringComparison.Ordinal) && !f.EndsWith(".style.json", StringComparison.Ordinal)))
        {
            JsonElement nodes = JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("nodes");
            Assert.True(nodes.GetArrayLength() > 0, file);
            foreach (JsonElement node in nodes.EnumerateArray())
            {
                IEnumerable<JsonElement> values = node.TryGetProperty("box", out JsonElement box)
                    ? box.EnumerateArray()
                    : node.GetProperty("lines").EnumerateArray().SelectMany(line => line.EnumerateArray());
                foreach (JsonElement value in values)
                {
                    double units = value.GetDouble() * 64;
                    Assert.True(units == Math.Floor(units), $"{Path.GetFileName(file)}: {node.GetProperty("path")} has {value} px");
                }
            }
        }
    }

    [Fact]
    public void ReferencesWereMadeWithTheVendoredFonts()
    {
        foreach (JsonProperty font in Manifest().GetProperty("fonts").EnumerateObject())
        {
            byte[] data = File.ReadAllBytes(Repository.Path("1-engine/text/fonts", font.Name));
            Assert.Equal(font.Value.GetString(), Convert.ToHexStringLower(SHA256.HashData(data)));
        }
    }
}
