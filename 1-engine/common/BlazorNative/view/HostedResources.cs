using System;
using System.Collections.Generic;
using System.Text;
using BlazorNative.Images;

namespace BlazorNative
{
    /// <summary>
    /// Resources a host serves itself, over another port's (Mirror-Plan.md N3): content it sets at URLs of the origin and
    /// changes live, such as the theme sheet its views link (<c>&lt;link rel="stylesheet" href="/theme.css"&gt;</c>). Each
    /// change is a new <see cref="Version"/>, which every document reading through the port compares once a frame: a
    /// document whose sheets came from a changed URL reloads them and restyles at its next update
    /// (<see cref="DocumentSheets"/>). Everything else is the inner port's.
    /// </summary>
    /// <remarks>
    /// Content is keyed by where the inner port locates its URL against <see cref="BaseLocation"/>, so <c>/theme.css</c> is
    /// one resource for every document on the origin, whatever its own location. Set on the UI thread; read from any (images
    /// decode on the thread pool).
    /// </remarks>
    public sealed class HostedResources : IResourcePort
    {
        private readonly IResourcePort _inner;
        private readonly Dictionary<string, (byte[] Content, int Version)> _hosted = new Dictionary<string, (byte[], int)>(StringComparer.Ordinal);
        private readonly object _lock = new object();
        private int _version;

        public HostedResources(IResourcePort inner, string baseLocation)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            BaseLocation = baseLocation;
        }

        /// <summary>What the URLs given to <see cref="Set(string, string)"/> are relative to: the host's page.</summary>
        public string BaseLocation { get; }

        /// <summary>The port the content not hosted here is read through.</summary>
        public IResourcePort Inner => _inner;

        /// <summary><paramref name="text"/>, as UTF-8, served at <paramref name="url"/> from now on in place of what was there.</summary>
        public void Set(string url, string text) => Set(url, Encoding.UTF8.GetBytes(text ?? throw new ArgumentNullException(nameof(text))));

        /// <summary><paramref name="content"/> served at <paramref name="url"/> from now on in place of what was there; the array is the port's from here.</summary>
        public void Set(string url, byte[] content)
        {
            ArgumentNullException.ThrowIfNull(content);
            string location = Locate(url, BaseLocation);
            lock (_lock)
                _hosted[location] = (content, ++_version);
        }

        /// <summary>Stops serving <paramref name="url"/>: the inner port's content, if any, is served there again. False when it was not served here.</summary>
        public bool Remove(string url)
        {
            string location = Locate(url, BaseLocation);
            lock (_lock)
            {
                if (!_hosted.Remove(location))
                    return false;
                _version++;
                return true;
            }
        }

        public int Version => _version + _inner.Version;

        public int VersionOf(string location)
        {
            lock (_lock)
                return _hosted.TryGetValue(location, out var hosted) ? hosted.Version : _inner.VersionOf(location);
        }

        public byte[] Load(string url, string documentLocation)
        {
            lock (_lock)
            {
                if (_hosted.Count > 0 && Hosted(url, documentLocation) is { } location && _hosted.TryGetValue(location, out var hosted))
                    return hosted.Content;
            }
            return _inner.Load(url, documentLocation);
        }

        /// <summary>Where <paramref name="url"/> is, or null for a URL the inner port cannot place, whose own error its load reports.</summary>
        private string Hosted(string url, string documentLocation)
        {
            try
            {
                return Locate(url, documentLocation);
            }
            catch (Exception e) when (e is UriFormatException or ArgumentException or System.IO.IOException)
            {
                return null;
            }
        }

        public string Locate(string url, string documentLocation) => _inner.Locate(url, documentLocation);

        public void Forget(string url, string documentLocation) => _inner.Forget(url, documentLocation);
    }
}
