using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlazorNative.Platform.Headless;

/// <summary>A frame as an 8-bit RGB PNG (alpha dropped: a page's canvas is opaque), unfiltered rows, fast deflate.</summary>
internal static class PngFile
{
    private static readonly uint[] s_crcTable = CrcTable();

    /// <summary>Writes <paramref name="pixels"/>, words of B8G8R8A8's bytes (0xAARRGGBB), <paramref name="width"/> per row.</summary>
    public static void Write(string path, ReadOnlySpan<uint> pixels, int width, int height)
    {
        var compressed = new MemoryStream();
        using (var deflate = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];                          // filter byte 0: none
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<uint> line = pixels.Slice(y * width, width);
                for (int x = 0; x < width; x++)
                    (row[1 + x * 3], row[2 + x * 3], row[3 + x * 3]) = ((byte)(line[x] >> 16), (byte)(line[x] >> 8), (byte)line[x]);
                deflate.Write(row);
            }
        }
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);                                // 8 bits, truecolour
        using FileStream file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream file, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        file.Write(word);
        byte[] name = Encoding.ASCII.GetBytes(type);
        file.Write(name);
        file.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~Crc(Crc(0xFFFFFFFF, name), data));
        file.Write(word);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
            crc = s_crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] CrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
