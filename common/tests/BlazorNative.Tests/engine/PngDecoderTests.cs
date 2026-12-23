using System.Buffers.Binary;
using System.IO.Compression;
using BlazorNative.Images;

namespace BlazorNative.Tests;

/// <summary>Malformed PNGs fail as <see cref="InvalidDataException"/>, the one exception an image load reports and survives (<see cref="ImageStore"/>).</summary>
public class PngDecoderTests
{
    [Fact]
    public void AShortHeaderIsInvalidData()
    {
        byte[] png = Png(Chunk("IHDR", [0, 0, 0, 1, 0]), Chunk("IEND", []));
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(png));
    }

    /// <summary>A 16-bit RGBA row of 40,000,000 pixels is 320,000,000 bytes, past an int's range: its data is short, not an overflow.</summary>
    [Fact]
    public void AWideSixteenBitImageIsInvalidData()
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, 40_000_000);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), 1);
        (header[8], header[9]) = (16, 6);
        var data = new MemoryStream();
        using (var deflate = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(new byte[64]);
        byte[] png = Png(Chunk("IHDR", header), Chunk("IDAT", data.ToArray()), Chunk("IEND", []));
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(png));
    }

    /// <summary>
    /// Scanlines are unfiltered as they are inflated (Memory-Plan.md ME9): decoding allocates the pixels and little else, where
    /// inflating the whole image first held its filtered bytes and the stream's doubling copies, four times the pixels more.
    /// Data short of the image is still invalid.
    /// </summary>
    [Fact]
    public void AnImageIsDecodedAsItIsInflated()
    {
        const int Width = 1200, Height = 800;
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        (header[8], header[9]) = (8, 2);
        var rows = new byte[Height * (1 + Width * 3)];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
                (rows[y * (1 + Width * 3) + 1 + x * 3], rows[y * (1 + Width * 3) + 2 + x * 3]) = ((byte)x, (byte)y);
        }
        byte[] png = Png(Chunk("IHDR", header), Chunk("IDAT", Deflate(rows)), Chunk("IEND", []));
        PngDecoder.Decode(png);
        long before = GC.GetAllocatedBytesForCurrentThread();
        DecodedImage image = PngDecoder.Decode(png);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < Width * Height * 4 + png.Length + 256 * 1024, $"{allocated} B allocated for {Width * Height * 4} B of pixels");
        Assert.Equal([(byte)(517 % 256), (byte)(301 % 256), 0, 255], image.Rgba.AsSpan((301 * Width + 517) * 4, 4).ToArray());

        byte[] shorter = Png(Chunk("IHDR", header), Chunk("IDAT", Deflate(rows.AsSpan(0, rows.Length / 2).ToArray())), Chunk("IEND", []));
        Assert.Equal("a PNG's image data is short", Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(shorter)).Message);
    }

    private static byte[] Deflate(byte[] bytes)
    {
        var data = new MemoryStream();
        using (var deflate = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(bytes);
        return data.ToArray();
    }

    private static byte[] Png(params byte[][] chunks) => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, .. chunks.SelectMany(c => c)];

    /// <summary>A chunk with a CRC of 0: the decoder does not check it.</summary>
    private static byte[] Chunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        System.Text.Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        return chunk;
    }
}
