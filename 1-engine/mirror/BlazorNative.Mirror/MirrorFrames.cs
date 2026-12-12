using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// A document a guest shows in one of its own frames (Mirror-Plan.md N10, Browser-Requirements.md WR44): mirrored to
    /// the host over a lane of the view's channel, as the view's own document is, and followed as the guest changes it.
    /// </summary>
    /// <param name="document">The document; one frame shows it at a time, as one mirror follows a document.</param>
    /// <param name="location">Its absolute URL: its links and resources resolve against it (RFC 3986) on both sides.</param>
    /// <param name="resources">What its sheets, fonts and images are read through, on the guest's thread, for the host.</param>
    public sealed class MirrorFrameDocument(Document document, string location, IResourcePort resources)
    {
        public Document Document { get; } = document ?? throw new ArgumentNullException(nameof(document));

        public string Location { get; } = location ?? throw new ArgumentNullException(nameof(location));

        public IResourcePort Resources { get; } = resources ?? throw new ArgumentNullException(nameof(resources));

        /// <summary>What this document's own frames show (nested frames); none by default.</summary>
        public MirrorFrameResolver FrameResolver { get; init; }
    }

    /// <summary>
    /// A guest's answer to what one of its frame elements shows for <paramref name="source"/> (its <c>src</c>, or the
    /// absolute URL of a link followed in it): the guest's side of <see cref="FrameResolver"/> (Mirror-Plan.md N10). Null
    /// shows nothing; the document the frame shows already keeps it, as a window's resolver returning the same view does.
    /// Called on the guest's thread when the host shows the frame with that source.
    /// </summary>
    public delegate MirrorFrameDocument MirrorFrameResolver(Element frame, string source);

    /// <summary>URLs of a frame document, resolved alike on both sides of its lane.</summary>
    internal static class MirrorUrls
    {
        /// <summary><paramref name="url"/> resolved against <paramref name="location"/> by RFC 3986; a <c>data:</c> URL as it is.</summary>
        public static string Locate(string url, string location)
        {
            if (DataUrl.Is(url))
                return url;
            // Only a URL that names its scheme is absolute: Uri takes "/style.css" for a file path on Unix.
            if (HasScheme(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri absolute))
                return absolute.AbsoluteUri;
            if (location != null && Uri.TryCreate(location, UriKind.Absolute, out Uri at) && Uri.TryCreate(at, url, out Uri resolved))
                return resolved.AbsoluteUri;
            return url;
        }

        private static bool HasScheme(string url)
        {
            int colon = url.IndexOf(':');
            if (colon < 2 || !char.IsAsciiLetter(url[0]))
                return false;
            for (int i = 1; i < colon; i++)
            {
                char c = url[i];
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// The guest's side of a frame document's resources: its port, each load also queued for the host
    /// (<see cref="MirrorGuest"/> writes them into its next batch, before the records that need them).
    /// </summary>
    internal sealed class MirrorPushedResources(IResourcePort inner, string location) : IResourcePort
    {
        private readonly HashSet<string> _sent = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>What is queued for the host: a URL with its bytes, or why it did not load.</summary>
        public readonly List<(string Url, byte[] Bytes, string Error)> Queued = new List<(string, byte[], string)>();

        public string Locate(string url, string documentLocation) => MirrorUrls.Locate(url, documentLocation ?? location);

        public byte[] Load(string url, string documentLocation)
        {
            string at = Locate(url, documentLocation);
            if (DataUrl.Is(at))
                return DataUrl.Decode(at, out _);
            try
            {
                byte[] bytes = inner.Load(at, documentLocation ?? location);
                if (_sent.Add(at))
                    Queued.Add((at, bytes, null));
                return bytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
            {
                if (_sent.Add(at))
                    Queued.Add((at, null, e.Message));
                throw;
            }
        }

        /// <summary>The host asked for <paramref name="url"/> (absolute): loaded and queued, sent before or not.</summary>
        public void Fetch(string url)
        {
            _sent.Remove(url);
            try
            {
                Load(url, location);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
            {
            }
        }

        /// <summary>
        /// The <c>@font-face</c> sources of <paramref name="sheets"/> the host's text port will read when it makes the view
        /// (TrueType and OpenType, relative to their sheet), loaded and queued unless sent before.
        /// </summary>
        public void LoadFonts(IReadOnlyList<CssStyleSheet> sheets)
        {
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssFontFace face in sheet.FontFaces)
                {
                    foreach (CssFontSource source in face.Sources)
                    {
                        if (source.IsLocal || source.Format is not (null or "truetype" or "opentype"))
                            continue;
                        string relativeTo = sheet.Location ?? location;
                        if (_sent.Contains(Locate(source.Url, relativeTo)))
                            continue;
                        try
                        {
                            Load(source.Url, relativeTo);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException)
                        {
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The host's side of a frame document's resources: what its guest sent (<c>Resource</c> records), by absolute URL.
    /// A resource not sent is asked for (<see cref="TakeRequests"/>, sent as <c>Fetch</c> by the applier); a load on the
    /// host's UI thread then fails at once rather than wait on a guest, and one elsewhere (an image decoded on the pool)
    /// waits for the answer up to <see cref="WaitMilliseconds"/>. Each arrival is a new <see cref="Version"/>.
    /// </summary>
    internal sealed class MirrorFrameResources : IResourcePort
    {
        private readonly object _lock = new object();
        private readonly Dictionary<string, (byte[] Bytes, string Error, int Version)> _arrived = new Dictionary<string, (byte[], string, int)>(StringComparer.Ordinal);
        private readonly HashSet<string> _asked = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _requests = new List<string>();
        private readonly int _uiThread = Environment.CurrentManagedThreadId;
        private int _version;
        private bool _closed;

        public int WaitMilliseconds { get; set; } = 30_000;

        public string Locate(string url, string documentLocation) => MirrorUrls.Locate(url, documentLocation);

        public int Version => Volatile.Read(ref _version);

        public int VersionOf(string location)
        {
            lock (_lock)
                return _arrived.TryGetValue(location, out var arrived) ? arrived.Version : 0;
        }

        /// <summary>Some resource waits to be asked for.</summary>
        public bool HasRequests
        {
            get
            {
                lock (_lock)
                    return _requests.Count > 0;
            }
        }

        public byte[] Load(string url, string documentLocation)
        {
            string at = Locate(url, documentLocation);
            if (DataUrl.Is(at))
                return DataUrl.Decode(at, out _);
            lock (_lock)
            {
                long deadline = Environment.TickCount64 + WaitMilliseconds;
                while (true)
                {
                    if (_arrived.TryGetValue(at, out var arrived))
                        return arrived.Bytes ?? throw new FileNotFoundException($"{at}: {arrived.Error}", at);
                    if (_closed)
                        throw new IOException($"{at}: the frame's document is gone");
                    if (_asked.Add(at))
                        _requests.Add(at);
                    if (Environment.CurrentManagedThreadId == _uiThread)
                        throw new FileNotFoundException($"{at}: not sent by the guest yet", at);
                    long left = deadline - Environment.TickCount64;
                    if (left <= 0)
                        throw new IOException($"{at}: the guest did not send it within {WaitMilliseconds} ms");
                    Monitor.Wait(_lock, (int)left);
                }
            }
        }

        public void Arrived(string url, byte[] bytes, string error)
        {
            lock (_lock)
            {
                _arrived[url] = (bytes, error ?? "it did not load", ++_version);
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>The URLs asked for since the last call, into <paramref name="into"/>.</summary>
        public void TakeRequests(List<string> into)
        {
            lock (_lock)
            {
                into.AddRange(_requests);
                _requests.Clear();
            }
        }

        /// <summary>The frame's document is gone: loads waiting end, and new ones fail.</summary>
        public void Close()
        {
            lock (_lock)
            {
                _closed = true;
                Monitor.PulseAll(_lock);
            }
        }
    }
}
