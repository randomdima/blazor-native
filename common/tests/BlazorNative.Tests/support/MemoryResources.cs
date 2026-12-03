using System.Text;
using BlazorNative.Images;

namespace BlazorNative.Tests;

/// <summary>Documents by URL, in memory: what frames' resolvers load in tests.</summary>
internal sealed class MemoryResources(Dictionary<string, string> files) : IResourcePort
{
    public int Loads { get; private set; }

    public byte[] Load(string url, string documentLocation)
    {
        Loads++;
        return files.TryGetValue(url, out string text) ? Encoding.UTF8.GetBytes(text) : throw new FileNotFoundException(url);
    }
}
