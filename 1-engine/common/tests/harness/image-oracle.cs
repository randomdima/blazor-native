#!/usr/bin/env -S dotnet run --file
#:project ../../BlazorNative/BlazorNative.csproj
#:include ../../tools/programs/Repository.cs
#:include HeadlessChromium.cs
#:property PublishAot=false
// The image decoders against Chromium's (Tech-Debt E44, Web-Pages-Plan.md WE29): headless Chromium draws each image into a
// 2D canvas at its natural size and reads it back with getImageData, which is what a page sees of the decode; the engine
// decodes the same bytes with ImageStore.Decode. Without FILES a command takes every test image: the JPEG, WebP and GIF
// files of 1-engine/common/tests/reference/pages.
//
//   dotnet run --file 1-engine/common/tests/harness/image-oracle.cs -- expected [FILES]   Chromium's decodes into 1-engine/common/tests/decodes/NAME.png (review before committing)
//   dotnet run --file 1-engine/common/tests/harness/image-oracle.cs -- compare [FILES]    the engine's decodes against Chromium's: per image the largest and mean channel difference
//   dotnet run -c Release --file 1-engine/common/tests/harness/image-oracle.cs -- bench [--runs N] FILES   decode time (the median after a warm-up) and bytes allocated a decode
//
// Chromium's canvas holds premultiplied pixels, so where an image is not opaque getImageData has lost precision: compare
// reports opaque pixels and translucent ones apart, the latter premultiplied again. bench refuses an engine built without
// optimisation: only -c Release on the command line optimises a file-based program and the projects it references
// (Engineering-Notes.md, Oracles and generators).

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using BlazorNative.Images;

string cases = Path.Combine(Repository.Root, "1-engine/common/tests/reference/pages");
string expected = Path.Combine(Repository.Root, "1-engine/common/tests/decodes");
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("usage: image-oracle.cs {expected,compare,bench} [--runs N] [files ...]");
    return args.Length == 0 ? 2 : 0;
}
string command = args[0];
int runs = 200;
var files = new List<string>();
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--runs")
        runs = int.Parse(args[++i]);
    else
        files.Add(Path.GetFullPath(args[i]));
}
if (files.Count == 0)
    files.AddRange(Directory.GetFiles(cases).Where(IsCase).Order(StringComparer.Ordinal));

switch (command)
{
    case "expected":
    {
        Directory.CreateDirectory(expected);
        using var chromium = Chromium();
        foreach (string file in files)
        {
            (int width, int height, byte[] rgba) = ChromiumDecode(chromium, file);
            if (rgba == null)
            {
                Console.WriteLine($"{Path.GetFileName(file)}: Chromium fails; no expected image");
                continue;
            }
            File.WriteAllBytes(Path.Combine(expected, Path.GetFileName(file) + ".png"), EncodePng(width, height, rgba));
            Console.WriteLine($"{Path.GetFileName(file)}: {width}x{height}");
        }
        return 0;
    }
    case "compare":
    {
        using var chromium = Chromium();
        int failed = 0;
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            (int width, int height, byte[] oracle) = ChromiumDecode(chromium, file);
            DecodedImage image;
            try
            {
                image = ImageStore.Decode(File.ReadAllBytes(file));
            }
            catch (InvalidDataException e)
            {
                Console.WriteLine($"{name}: the engine fails ({e.Message}){(oracle == null ? ", as Chromium does" : "")}");
                failed += oracle == null ? 0 : 1;
                continue;
            }
            if (oracle == null)
            {
                Console.WriteLine($"{name}: Chromium fails, the engine decodes it");
                failed++;
                continue;
            }
            if (image.Width != width || image.Height != height)
            {
                Console.WriteLine($"{name}: the engine's {image.Width}x{image.Height}, Chromium's {width}x{height}");
                failed++;
                continue;
            }
            Console.WriteLine($"{name}: {width}x{height} {Difference(oracle, image.Rgba)}");
        }
        return failed == 0 ? 0 : 1;
    }
    case "bench":
    {
        if (typeof(ImageStore).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false) is [DebuggableAttribute { IsJITOptimizerDisabled: true }])
        {
            Console.Error.WriteLine("image-oracle: the engine is built without optimisation; run with dotnet run -c Release --file ...");
            return 2;
        }
        foreach (string file in files)
        {
            byte[] bytes = File.ReadAllBytes(file);
            DecodedImage first = ImageStore.Decode(bytes);
            for (int i = 0; i < 20; i++)
                ImageStore.Decode(bytes);
            var times = new double[runs];
            long allocated = 0;
            for (int i = 0; i < runs; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                ImageStore.Decode(bytes);
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Array.Sort(times);
            double median = times[runs / 2];
            double megapixels = first.Width * (double)first.Height / 1e6;
            Console.WriteLine($"{Path.GetFileName(file)}: {first.Width}x{first.Height}, {bytes.Length:N0} B: median {median:F3} ms (min {times[0]:F3}), "
                + $"{megapixels / median * 1000:F1} MP/s, {allocated / runs:N0} B allocated a decode");
        }
        return 0;
    }
    default:
        Console.Error.WriteLine($"image-oracle: unknown command {command}");
        return 2;
}

// The test images: the reference pages' JPEG, WebP and GIF files, which 80-jpeg-webp-images.html shows some of.
static bool IsCase(string file) => Path.GetExtension(file) is ".jpg" or ".webp" or ".gif";

static DevToolsPage Chromium()
{
    string browser = HeadlessChromium.Find() ?? throw new InvalidOperationException("image-oracle: no Chromium on the host (chromium-browser, chromium, google-chrome)");
    var page = DevToolsPage.Launch(browser, Path.Combine(Repository.Root, "build/image-oracle"), 800, 600, 1);
    page.Navigate("data:text/html,<!DOCTYPE html><title>image oracle</title>");
    return page;
}

// The image as a data: URL, so the canvas stays clean whatever the page's origin; willReadFrequently keeps the canvas in
// memory, not on a GPU. Null pixels when Chromium cannot decode it (a broken image).
static (int Width, int Height, byte[] Rgba) ChromiumDecode(DevToolsPage page, string file)
{
    string type = Path.GetExtension(file).ToLowerInvariant() switch { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png" };
    string source = $"data:{type};base64,{Convert.ToBase64String(File.ReadAllBytes(file))}";
    string script = $$"""
        (async () => {
          const image = new Image();
          image.src = "{{source}}";
          try { await image.decode(); } catch { return 'fails'; }
          const canvas = document.createElement('canvas');
          canvas.width = image.naturalWidth;
          canvas.height = image.naturalHeight;
          const context = canvas.getContext('2d', { willReadFrequently: true });
          context.drawImage(image, 0, 0);
          const data = context.getImageData(0, 0, canvas.width, canvas.height).data;
          let text = '';
          for (let i = 0; i < data.length; i += 32768)
            text += String.fromCharCode.apply(null, data.subarray(i, i + 32768));
          return canvas.width + ' ' + canvas.height + ' ' + btoa(text);
        })()
        """;
    string[] parts = page.Evaluate(script).GetValue<string>().Split(' ');
    if (parts.Length < 3)
        return (0, 0, null);
    return (int.Parse(parts[0]), int.Parse(parts[1]), Convert.FromBase64String(parts[2]));
}

// Opaque pixels (alpha 255 in both) and the others apart: the largest and mean channel difference, and how many channels differ.
static string Difference(byte[] oracle, byte[] engine)
{
    int opaqueMax = 0, otherMax = 0, alphaMax = 0, opaque = 0, other = 0, differing = 0;
    long opaqueSum = 0, otherSum = 0;
    for (int i = 0; i < oracle.Length; i += 4)
    {
        bool isOpaque = oracle[i + 3] == 255 && engine[i + 3] == 255;
        for (int c = 0; c < 4; c++)
        {
            int a = oracle[i + c], b = engine[i + c];
            if (!isOpaque && c < 3)
            {
                // Translucent: compared premultiplied, as Chromium's canvas held them.
                a = (a * oracle[i + 3] + 127) / 255;
                b = (b * engine[i + 3] + 127) / 255;
            }
            int d = Math.Abs(a - b);
            if (c == 3)
                alphaMax = Math.Max(alphaMax, d);
            if (d != 0)
                differing++;
            if (isOpaque)
                (opaqueMax, opaqueSum) = (Math.Max(opaqueMax, d), opaqueSum + d);
            else
                (otherMax, otherSum) = (Math.Max(otherMax, d), otherSum + d);
        }
        if (isOpaque)
            opaque++;
        else
            other++;
    }
    string text = $"opaque {opaque} px: max {opaqueMax}, mean {(opaque == 0 ? 0 : opaqueSum / (4.0 * opaque)):F3}";
    if (other > 0)
        text += $"; translucent {other} px (premultiplied): max {otherMax}, mean {otherSum / (4.0 * other):F3}, alpha max {alphaMax}";
    return text + $"; {differing} channels differ";
}

static byte[] EncodePng(int width, int height, byte[] rgba)
{
    var raw = new MemoryStream();
    using (var zlib = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
    {
        for (int row = 0; row < height; row++)
        {
            zlib.WriteByte(0);
            zlib.Write(rgba, row * width * 4, width * 4);
        }
    }
    var png = new MemoryStream();
    png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
    var header = new byte[13];
    BinaryPrimitives.WriteInt32BigEndian(header, width);
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
    (header[8], header[9]) = (8, 6);
    Chunk(png, "IHDR"u8, header);
    Chunk(png, "IDAT"u8, raw.ToArray());
    Chunk(png, "IEND"u8, []);
    return png.ToArray();

    static void Chunk(Stream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        png.Write(word);
        png.Write(type);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc(Crc(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF);
        png.Write(word);
    }

    static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return crc;
    }
}
