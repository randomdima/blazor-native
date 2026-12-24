using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BlazorNative.Css;
using BlazorNative.Images;

namespace BlazorNative.Text
{
    /// <summary>
    /// A document's <c>@font-face</c> rules and what became of each: shared by the <see cref="FontScope"/>s made one after
    /// another as its sheets change and its faces arrive (Memory-Plan.md ME13).
    /// </summary>
    internal sealed class DocumentFaces(TextPort port, string location, IResourcePort resources, Diagnostics diagnostics)
    {
        /// <summary>Faces arriving within this long of each other are swapped in together, in one layout.</summary>
        private const int TogetherMilliseconds = 100;

        private readonly List<DocumentFace> _loading = new List<DocumentFace>();
        private readonly List<DocumentFace> _missing = new List<DocumentFace>();
        private long _arrivedAt = -1;

        public TextPort Port => port;
        public string Location => location;
        public IResourcePort Resources => resources;
        public Diagnostics Diagnostics => diagnostics;

        /// <summary>Grows when a face asked for changed what the text using it shows: it arrived, failed, or its block period ended.</summary>
        public int Revision { get; private set; }

        public static long Now => Environment.TickCount64;

        public void Loading(DocumentFace face) => _loading.Add(face);

        public void Missing(DocumentFace face) => _missing.Add(face);

        /// <summary>Milliseconds until <see cref="Advance"/> has something to do; 0 when it has now.</summary>
        public int DueMilliseconds
        {
            get
            {
                long due = long.MaxValue, now = Now;
                bool arrived = false, waiting = false;
                foreach (DocumentFace face in _loading)
                {
                    if (face.Ended)
                        arrived = true;
                    else
                        waiting = true;
                    if (face.Hidden)
                        due = Math.Min(due, face.HiddenUntil);
                }
                if (arrived)
                {
                    if (_arrivedAt < 0)
                        _arrivedAt = now;
                    due = Math.Min(due, waiting ? _arrivedAt + TogetherMilliseconds : now);
                }
                foreach (DocumentFace face in _missing)
                {
                    if (face.MayLoadNow)
                        due = now;
                }
                return due == long.MaxValue ? int.MaxValue : (int)Math.Clamp(due - now, 0, int.MaxValue);
            }
        }

        /// <summary>Takes what arrived and ends the block periods that are over.</summary>
        public void Advance()
        {
            _arrivedAt = -1;
            long now = Now;
            DocumentFace[] loading = _loading.ToArray(), missing = _missing.ToArray();
            _loading.Clear();
            _missing.Clear();
            foreach (DocumentFace face in loading)
            {
                if (face.Advance(now))
                    Revision++;
            }
            foreach (DocumentFace face in missing)
            {
                if (face.Retry())
                    Revision++;
            }
        }
    }

    /// <summary>
    /// One <c>@font-face</c> rule of a document: not fetched until text needs it (<see cref="Get"/>), as CSS Fonts 4 §4.2
    /// asks, then its first source that loads.
    /// </summary>
    internal sealed class DocumentFace(DocumentFaces faces, CssFontFace rule, string location)
    {
        private enum State : byte
        {
            Unused,
            Loading,
            Loaded,
            Failed,
        }

        private State _state;
        private int _source;                                // the source being loaded, or tried next
        private int _failedAt;                              // the port's version when no source loaded
        private Task<ResourceResponse> _fetch;
        private Font _font;

        public CssFontFace Rule => rule;

        /// <summary>The face's font where text has needed it and it is in; else null.</summary>
        public Font Font => _font;

        /// <summary>The face as a <see cref="FontSet"/> names one; null while <see cref="Font"/> is.</summary>
        public FontFace Face => _font == null ? null : new FontFace(_font, rule.Family, rule.MinWeight, rule.Italic, rule.MaxWeight);

        /// <summary>
        /// Text drawn in another face meanwhile is not shown (its block period, CSS Fonts 4 §4.9); until <see cref="HiddenUntil"/>.
        /// </summary>
        public bool Hidden { get; private set; }
        public long HiddenUntil { get; private set; }

        /// <summary>None of its sources loaded.</summary>
        public bool Failed => _state == State.Failed;

        /// <summary>Its fetch ended, to be taken by <see cref="Advance"/>.</summary>
        public bool Ended => _fetch.IsCompleted;

        /// <summary>No source loaded, and the port serves something else since (a host's content, a guest's file); an asynchronous port's answer is final.</summary>
        public bool MayLoadNow => !faces.Resources.Asynchronous && faces.Resources.Version != _failedAt;

        /// <summary>Whether <paramref name="other"/> at <paramref name="otherLocation"/> defines the same face: a sheet read again keeps its faces.</summary>
        public bool IsFor(CssFontFace other, string otherLocation)
            => rule == other || (rule.Family == other.Family && rule.MinWeight == other.MinWeight && rule.MaxWeight == other.MaxWeight && rule.Italic == other.Italic
                && rule.Display == other.Display && location == otherLocation && rule.Sources.AsSpan().SequenceEqual(other.Sources) && rule.UnicodeRange.AsSpan().SequenceEqual(other.UnicodeRange));

        /// <summary>The font, for text that needs it: its load begins at the first call. Null while it is on its way, and when no source loads.</summary>
        public Font Get()
        {
            if (_state != State.Unused)
                return _font;
            Load();
            if (_state == State.Loading)
            {
                HiddenUntil = DocumentFaces.Now + rule.Display switch
                {
                    FontDisplay.Swap => 0,
                    FontDisplay.Fallback or FontDisplay.Optional => ShortBlockMilliseconds,
                    _ => BlockMilliseconds,
                };
                Hidden = rule.Display != FontDisplay.Swap;
            }
            return _font;
        }

        // CSS Fonts 4 §4.9 recommends 3 s for a block period and 100 ms or less for a short one, as Chromium has them.
        private const int BlockMilliseconds = 3000, ShortBlockMilliseconds = 100;

        /// <summary>Takes a fetch that ended, and ends a block period over at <paramref name="now"/>; whether the text using the face may show something else.</summary>
        public bool Advance(long now)
        {
            if (_fetch.IsCompleted)
                Load();
            else
                faces.Loading(this);
            if (_state == State.Loading && (!Hidden || now < HiddenUntil))
                return false;
            Hidden = false;
            return true;
        }

        /// <summary>Tries the sources again after the port changed; whether one loaded.</summary>
        public bool Retry()
        {
            if (!MayLoadNow)
            {
                faces.Missing(this);
                return false;
            }
            _source = 0;
            Load(report: false);
            return _state == State.Loaded;
        }

        private void Load(bool report = true)
        {
            for (; _source < rule.Sources.Length; _source++)
            {
                CssFontSource source = rule.Sources[_source];
                if (source.IsLocal)
                {
                    if (faces.Port.Fonts.Local(source.Local) is { } local)
                    {
                        (_state, _font) = (State.Loaded, local.Font);
                        return;
                    }
                    continue;
                }
                if (source.Format is not (null or "truetype" or "opentype"))
                    continue;
                string key = location + "\n" + source.Url;
                string error;
                if ((_font = faces.Port.Loaded(key)) == null)
                {
                    try
                    {
                        if (!TryRead(source.Url, out byte[] bytes))
                        {
                            _state = State.Loading;
                            faces.Loading(this);
                            return;
                        }
                        _font = faces.Port.Loaded(key, Font.Load(bytes, out error));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException or OperationCanceledException)
                    {
                        error = e.Message;
                    }
                    if (_font == null)
                    {
                        if (report)
                            faces.Diagnostics.Warn(rule.Location, $"@font-face '{rule.Family}': {source.Url}: {error.TrimEnd('.')}; the next source is tried");
                        continue;
                    }
                }
                _state = State.Loaded;
                return;
            }
            (_state, _failedAt) = (State.Failed, faces.Resources.Version);
            faces.Missing(this);
            if (report)
                faces.Diagnostics.Warn(rule.Location, $"@font-face '{rule.Family}': no source loaded; the family is not defined");
        }

        /// <summary>The source's bytes; false while an asynchronous port's fetch of them is on its way.</summary>
        private bool TryRead(string url, out byte[] bytes)
        {
            bytes = null;
            if (!faces.Resources.Asynchronous || DataUrl.Is(url))
            {
                bytes = faces.Resources.Load(url, location);
                return true;
            }
            _fetch ??= faces.Resources.FetchAsync(url, location, ResourceDestination.Font, CancellationToken.None);
            if (!_fetch.IsCompleted)
                return false;
            Task<ResourceResponse> ended = _fetch;
            _fetch = null;                                  // the next source's is another
            bytes = ended.GetAwaiter().GetResult().Body;
            return true;
        }
    }
}
