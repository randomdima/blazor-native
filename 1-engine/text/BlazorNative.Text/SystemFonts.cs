using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Xml;

namespace BlazorNative.Text
{
    /// <summary>
    /// The system's fonts as the last fallback for characters no other face has (Tech-Debt E6): the TrueType files in the
    /// directories fontconfig's configuration names, read in managed code (no fontconfig calls). Nothing is read until a
    /// character is first missed; then each file's character map, weight and slant are read once, and a file is loaded
    /// whole only when it is chosen.
    /// </summary>
    /// <remarks>
    /// The choice is the engine's, not fontconfig's: the files with the character, by slant, then weight, then path. Font
    /// collections (.ttc) and CFF outlines are passed over, as the reader takes neither.
    /// </remarks>
    public sealed class SystemFonts
    {
        private readonly string[] _directories;
        private Probe[] _probes;
        private readonly Dictionary<string, Font> _loaded = new Dictionary<string, Font>();

        public SystemFonts(IEnumerable<string> directories) => _directories = [.. directories];

        /// <summary>The directories searched, in the configuration's order.</summary>
        public IReadOnlyList<string> Directories => _directories;

        /// <summary>
        /// The directories of fontconfig's configuration: <c>FONTCONFIG_FILE</c>, else <paramref name="configuration"/>
        /// (<c>/etc/fonts/fonts.conf</c>), with the files it includes. None where there is no configuration (not Linux, os.net).
        /// </summary>
        public static SystemFonts FromFontConfig(string configuration = "/etc/fonts/fonts.conf")
        {
            string file = Environment.GetEnvironmentVariable("FONTCONFIG_FILE") is { Length: > 0 } named ? named : configuration;
            var directories = new List<string>();
            if (File.Exists(file))
                ReadConfiguration(Path.GetFullPath(file), directories, depth: 0);
            return new SystemFonts(directories);
        }

        /// <summary>
        /// A configuration file's <c>&lt;dir&gt;</c> elements, and those of the files its <c>&lt;include&gt;</c>s name (a
        /// directory's <c>NN*.conf</c> files in order), as fontconfig reads them; the rest of the configuration is not used.
        /// </summary>
        internal static void ReadConfiguration(string file, List<string> directories, int depth)
        {
            if (depth > 8)
                return;
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true };
            try
            {
                using XmlReader reader = XmlReader.Create(file, settings);
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.Name is not ("dir" or "include"))
                        continue;
                    bool include = reader.Name == "include";
                    string prefix = reader.GetAttribute("prefix");
                    string text = reader.ReadElementContentAsString().Trim();
                    if (text.Length == 0)
                        continue;
                    string path = Expand(text, prefix, Path.GetDirectoryName(file), include);
                    if (path == null)
                        continue;
                    if (!include)
                    {
                        if (!directories.Contains(path))
                            directories.Add(path);
                    }
                    else if (Directory.Exists(path))
                    {
                        string[] files = Directory.GetFiles(path, "*.conf");
                        Array.Sort(files, StringComparer.Ordinal);
                        foreach (string conf in files)
                        {
                            if (char.IsAsciiDigit(Path.GetFileName(conf)[0]))
                                ReadConfiguration(conf, directories, depth + 1);
                        }
                    }
                    else if (File.Exists(path))
                        ReadConfiguration(path, directories, depth + 1);
                }
            }
            catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
            {
                // A configuration fontconfig itself would reject or cannot read adds nothing.
            }
        }

        /// <summary>A path as fontconfig expands it: <c>~</c> to the home directory, <c>prefix="xdg"</c> under the XDG data (dir) or config (include) home, relative to the file.</summary>
        private static string Expand(string text, string prefix, string relativeTo, bool include)
        {
            string home = Environment.GetEnvironmentVariable("HOME");
            if (prefix == "xdg")
            {
                string xdg = Environment.GetEnvironmentVariable(include ? "XDG_CONFIG_HOME" : "XDG_DATA_HOME");
                if (string.IsNullOrEmpty(xdg))
                    xdg = home == null ? null : Path.Combine(home, include ? ".config" : ".local/share");
                return xdg == null ? null : Path.Combine(xdg, text);
            }
            if (text.StartsWith('~'))
                return home == null ? null : home + text[1..];
            return Path.GetFullPath(text, relativeTo ?? "/");
        }

        /// <summary>
        /// The best font for the style among the system's with a glyph for <paramref name="codePoint"/>; null when none has one.
        /// The first call reads every file's character map.
        /// </summary>
        public Font Find(int codePoint, int weight, bool italic)
        {
            _probes ??= ProbeAll();
            while (true)
            {
                Probe best = null;
                foreach (Probe probe in _probes)
                {
                    if (!probe.Broken && probe.Has(codePoint)
                        && (best == null || FontSet.Better(probe.Italic, probe.Weight, probe.Weight, best.Italic, best.Weight, best.Weight, weight, italic)))
                        best = probe;
                }
                if (best == null)
                    return null;
                if (_loaded.TryGetValue(best.Path, out Font font))
                    return font;
                font = Load(best.Path);
                if (font != null)
                    return _loaded[best.Path] = font;
                best.Broken = true;
            }
        }

        private static Font Load(string path)
        {
            try
            {
                return Font.Load(File.ReadAllBytes(path), out _);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The number of files read so far: 0 until a character is first missed.</summary>
        public int Probed => _probes?.Length ?? 0;

        private Probe[] ProbeAll()
        {
            var paths = new List<string>();
            foreach (string directory in _directories)
            {
                if (!Directory.Exists(directory))
                    continue;
                try
                {
                    foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    {
                        if (path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                            paths.Add(path);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            paths.Sort(StringComparer.Ordinal);
            var probes = new List<Probe>();
            string last = null;
            foreach (string path in paths)
            {
                if (path != last && Probe.Read(path) is { } probe)
                    probes.Add(probe);
                last = path;
            }
            return probes.ToArray();
        }

        /// <summary>What choosing a file needs: its character map, weight and slant, read from its tables alone.</summary>
        private sealed class Probe
        {
            public string Path;
            public int Weight;
            public bool Italic;
            public bool Broken;
            private byte[] _cmap;
            private ushort _format;

            public bool Has(int codePoint) => Font.Lookup(_cmap, _format, codePoint) != 0;

            public static Probe Read(string path)
            {
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
                    Span<byte> header = stackalloc byte[12];
                    if (file.Read(header) != 12 || BinaryPrimitives.ReadUInt32BigEndian(header) is not (0x00010000 or 0x74727565))
                        return null;
                    int count = BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
                    var records = new byte[count * 16];
                    if (file.Read(records) != records.Length)
                        return null;
                    byte[] cmap = null, os2 = null, head = null;
                    for (int i = 0; i < count; i++)
                    {
                        ReadOnlySpan<byte> record = records.AsSpan(i * 16, 16);
                        uint tag = BinaryPrimitives.ReadUInt32BigEndian(record);
                        long offset = BinaryPrimitives.ReadUInt32BigEndian(record[8..]), length = BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
                        if (offset + length > file.Length || length > 16 << 20)
                            return null;
                        if (tag == FontTable.TagOf("cmap"))
                            cmap = ReadTable(file, offset, length);
                        else if (tag == FontTable.TagOf("OS/2"))
                            os2 = ReadTable(file, offset, length);
                        else if (tag == FontTable.TagOf("head"))
                            head = ReadTable(file, offset, length);
                    }
                    if (cmap == null || head == null || head.Length < 54)
                        return null;
                    (int at, ushort format) = Font.ChooseCmap(cmap);
                    if (at < 0)
                        return null;
                    return new Probe
                    {
                        Path = path, _cmap = cmap[at..], _format = format,
                        Weight = os2 is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(4)) : 400,
                        Italic = os2 is { Length: >= 64 } ? (BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(62)) & 1) != 0 : (BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(44)) & 2) != 0,
                    };
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
                {
                    return null;
                }
            }

            private static byte[] ReadTable(FileStream file, long offset, long length)
            {
                var table = new byte[length];
                file.Position = offset;
                file.ReadExactly(table);
                return table;
            }
        }
    }
}
