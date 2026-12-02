#!/usr/bin/env -S dotnet run --file
// Writes the UI engine's test images (1-engine/common/tests/reference/pages): small PNGs in the colour types, bit depths and interlacing
// the decoder handles, made here so their bytes are known. Run once; the files are committed. Their compressed bytes are
// zlib's at its highest level, so another zlib may write the same pixels in other bytes.
//
//   1-engine/common/tests/harness/ui-test-images.cs

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

string output = Path.Combine(RepositoryRoot(), "1-engine/common/tests/reference/pages");
Directory.CreateDirectory(output);

// A 64x32 RGB gradient.
Png("gradient.png", 64, 32, 2, 8, Enumerable.Range(0, 32)
    .Select(y => Enumerable.Range(0, 64).SelectMany(x => new[] { (byte)(x * 4), (byte)(y * 8), (byte)(255 - x * 4) }).ToArray()).ToList());

// A 32x32 RGBA disc with a soft edge.
var rows = new List<byte[]>();
for (int y = 0; y < 32; y++)
{
    var row = new List<byte>();
    for (int x = 0; x < 32; x++)
    {
        double d = Math.Pow((x - 15.5) * (x - 15.5) + (y - 15.5) * (y - 15.5), 0.5);
        int alpha = Math.Max(0, Math.Min(255, (int)((14 - d) * 128 + 128)));
        row.AddRange([0x2E, 0x6D, 0xA4, (byte)alpha]);
    }
    rows.Add(row.ToArray());
}
Png("disc.png", 32, 32, 6, 8, rows);

// A 16x16 four-bit palette checker; index 3 transparent through tRNS.
byte[] palette = [0xE0, 0x3C, 0x31, 0xF2, 0xA9, 0x00, 0x2E, 0x8B, 0x57, 0, 0, 0];
rows = [];
for (int y = 0; y < 16; y++)
{
    int[] indices = Enumerable.Range(0, 16).Select(x => (x + y) % 7 != 0 ? (x / 4 + y / 4) % 3 : 3).ToArray();
    rows.Add(Enumerable.Range(0, 8).Select(i => (byte)(indices[2 * i] << 4 | indices[2 * i + 1])).ToArray());
}
Png("palette.png", 16, 16, 3, 4, rows, palette, trns: [255, 255, 255, 0]);

// A 24x24 Adam7-interlaced RGB pattern.
static byte[] Pixel(int x, int y) => [(byte)(x * 10 & 255), (byte)(y * 10 & 255), (byte)((x ^ y) * 16 & 255)];
rows = [];
foreach ((int px, int py, int dx, int dy) in new[] { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) })
    for (int y = py; y < 24; y += dy)
        if (px < 24)
            rows.Add(Enumerable.Range(0, (24 - px + dx - 1) / dx).SelectMany(i => Pixel(px + i * dx, y)).ToArray());
Png("interlaced.png", 24, 24, 2, 8, rows, interlace: 1);
return 0;

/// <summary>Writes a PNG of the scanlines in <paramref name="rows"/> (for Adam7, the passes' scanlines in order).</summary>
void Png(string name, int width, int height, byte colour, byte depth, List<byte[]> rows, byte[] palette = null, byte[] trns = null, byte interlace = 0)
{
    int step = Math.Max(1, new Dictionary<int, int> { [0] = 1, [2] = 3, [3] = 1, [4] = 2, [6] = 4 }[colour] * depth / 8);
    var raw = new List<byte>();
    for (int i = 0; i < rows.Count; i++)
    {
        byte[] row = rows[i];
        // Sub on odd rows: the decoder's filters are exercised too.
        if (i % 2 == 1 && depth >= 8)
        {
            raw.Add(1);
            raw.AddRange(row.Select((v, j) => (byte)(v - (j >= step ? row[j - step] : 0))));
        }
        else
        {
            raw.Add(0);
            raw.AddRange(row);
        }
    }
    var header = new byte[13];
    BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
    BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
    header[8] = depth;
    header[9] = colour;
    header[12] = interlace;
    var data = new MemoryStream();
    data.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 0x1A, 10]);
    Chunk(data, "IHDR", header);
    if (palette is not null)
        Chunk(data, "PLTE", palette);
    if (trns is not null)
        Chunk(data, "tRNS", trns);
    var compressed = new MemoryStream();
    using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        zlib.Write(raw.ToArray());
    Chunk(data, "IDAT", compressed.ToArray());
    Chunk(data, "IEND", []);
    File.WriteAllBytes(Path.Combine(output, name), data.ToArray());
}

static void Chunk(Stream stream, string kind, byte[] body)
{
    byte[] typed = [.. kind.Select(c => (byte)c), .. body];
    Span<byte> number = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(number, (uint)body.Length);
    stream.Write(number);
    stream.Write(typed);
    BinaryPrimitives.WriteUInt32BigEndian(number, Crc32(typed));
    stream.Write(number);
}

/// <summary>zlib's CRC-32 (ISO 3309), as PNG's chunks carry it.</summary>
static uint Crc32(byte[] data)
{
    uint crc = 0xFFFFFFFF;
    foreach (byte b in data)
    {
        crc ^= b;
        for (int k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? 0xEDB88320 ^ crc >> 1 : crc >> 1;
    }
    return ~crc;
}

static string RepositoryRoot()
{
    for (var folder = new DirectoryInfo((string)AppContext.GetData("EntryPointFileDirectoryPath")); folder is not null; folder = folder.Parent)
        if (File.Exists(Path.Combine(folder.FullName, "global.json")))
            return folder.FullName;
    throw new InvalidOperationException("not inside the repository");
}
