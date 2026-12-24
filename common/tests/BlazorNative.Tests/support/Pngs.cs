using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BlazorNative.Images;

namespace BlazorNative.Tests;

/// <summary>PNGs of one colour, <c>N.png</c> at the size its folder names (<c>800x600/N.png</c>), and what was loaded and forgotten.</summary>
internal sealed class Pngs : IResourcePort
{
    public readonly List<string> Loaded = [], Forgotten = [];
    public readonly Dictionary<string, string> Pages = [];

    /// <summary>Loads wait for it.</summary>
    public readonly ManualResetEventSlim Gate = new(true);

    /// <summary>An image whose header is sound and whose data is cut short.</summary>
    public string Broken;

    public string Locate(string url, string documentLocation) => url;

    public byte[] Load(string url, string documentLocation)
    {
        if (Pages.TryGetValue(url, out string page))
            return Encoding.UTF8.GetBytes(page);
        lock (Loaded)
            Loaded.Add(url);
        Gate.Wait();
        string[] parts = url[..^".png".Length].Split('/', 'x');
        byte[] png = Png(int.Parse(parts[0]), int.Parse(parts[1]), Red(int.Parse(parts[2])));
        return url == Broken ? png[..(png.Length / 2)] : png;
    }

    public void Forget(string url, string documentLocation) => Forgotten.Add(url);

    public static byte Red(int n) => (byte)(4 * n + 3);

    private static byte[] Png(int width, int height, byte red)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);
        var rows = new byte[height * (1 + width * 3)];
        for (int i = 0; i < rows.Length; i++)
            rows[i] = i % (1 + width * 3) % 3 == 1 ? red : (byte)0;
        var data = new MemoryStream();
        using (var deflate = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(rows);
        return [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, .. Chunk("IHDR", header), .. Chunk("IDAT", data.ToArray()), .. Chunk("IEND", [])];
    }

    /// <summary>A chunk with a CRC of 0: the decoder does not check it.</summary>
    private static byte[] Chunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        return chunk;
    }
}
