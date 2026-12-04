using System;
using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// One document's changes mirrored to many viewers (Web-Mirror-Plan.md WM1): the document's one
    /// <see cref="MutationFeed"/>, taken once per settled state and encoded once, its batch sent to every viewer; a viewer
    /// that joins gets the document as it stands as its first batch. The document is the source of truth; viewers hold
    /// copies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each viewer is a connection of <see cref="MirrorEncoding"/>'s own: batches numbered from 1, and the names it uses
    /// defined in its stream before they are used. The names table is shared, so a batch's records are the same bytes for
    /// every viewer in step; a viewer's message is its header, the names it has not been sent yet, then those records.
    /// </para>
    /// <para>
    /// Off with no viewer: the feed is subscribed when the first viewer joins and disposed when the last leaves, so the
    /// document's mutation points then cost what they cost without a mirror, and <see cref="Flush"/> returns at once.
    /// </para>
    /// <para>On the document's thread only. A viewer's sink is called on it, and must not block.</para>
    /// </remarks>
    public sealed class MirrorFanOut : IDisposable
    {
        private readonly MirrorNameTable _names;
        private readonly MirrorWriter _records = new MirrorWriter(), _header = new MirrorWriter();
        private readonly List<MirrorViewer> _viewers = new List<MirrorViewer>(), _joining = new List<MirrorViewer>();
        private MutationFeed _feed;
        private string _url, _base, _sentUrl, _sentBase;

        public MirrorFanOut(Document document)
        {
            Document = document ?? throw new ArgumentNullException(nameof(document));
            _names = new MirrorNameTable(document.Atoms);
        }

        public Document Document { get; }

        /// <summary>The viewers, those waiting for their first batch included.</summary>
        public int Viewers => _viewers.Count + _joining.Count;

        /// <summary>Whether the document's feed is on: from the first viewer's join to the last one's leaving.</summary>
        public bool Subscribed => _feed != null;

        /// <summary>
        /// Each viewer encodes its own batches with its own names, in place of one encoding for all: kept to measure the
        /// choice (Web-Mirror-Plan.md §9, WM1). Set before the first viewer joins.
        /// </summary>
        internal bool EncodesPerViewer { get; set; }

        /// <summary>
        /// A viewer, whose messages go to <paramref name="send"/>, each a whole mirror message of its own (the sink may keep
        /// it); its first, at the next <see cref="Flush"/>, describes the document as it stands then.
        /// </summary>
        public MirrorViewer Add(Action<byte[]> send)
        {
            ArgumentNullException.ThrowIfNull(send);
            var viewer = new MirrorViewer(send, EncodesPerViewer ? new MirrorNameTable(Document.Atoms) : null);
            _joining.Add(viewer);
            return viewer;
        }

        /// <summary>The viewer gets nothing more; with the last one gone the feed is off.</summary>
        public void Remove(MirrorViewer viewer)
        {
            if (!_viewers.Remove(viewer))
                _joining.Remove(viewer);
            if (Viewers == 0)
                Unsubscribe();
        }

        /// <summary>Where the document's app is, and the base its relative URLs resolve against: sent with the next batch when either changed, and in every first batch.</summary>
        public void SetLocation(string url, string baseUri) => (_url, _base) = (url, baseUri);

        /// <summary>
        /// At a settled point (after a render, on the document's thread): what changed since the last flush, as one batch to
        /// every viewer in step, and to each viewer that joined since, the document as it stands. Nothing is sent to a
        /// viewer when nothing changed for it.
        /// </summary>
        public void Flush()
        {
            if (_viewers.Count == 0 && _joining.Count == 0)
                return;
            bool subscribed = _feed == null;
            if (subscribed)
            {
                _feed = MutationFeed.Subscribe(Document);
                _names.Clear();
                (_sentUrl, _sentBase) = (null, null);
            }
            ReadOnlySpan<Mutation> changes = _feed.Take();
            bool moved = !string.Equals(_url, _sentUrl, StringComparison.Ordinal) || !string.Equals(_base, _sentBase, StringComparison.Ordinal);
            if (_viewers.Count > 0)
                Send(_viewers, changes, moved);
            if (_joining.Count > 0)
            {
                // A new feed's first take is the document as it stands; one already on describes it after its take.
                Send(_joining, subscribed ? changes : _feed.Describe(), location: true);
                _viewers.AddRange(_joining);
                _joining.Clear();
            }
            (_sentUrl, _sentBase) = (_url, _base);
        }

        private void Send(List<MirrorViewer> viewers, ReadOnlySpan<Mutation> records, bool location)
        {
            if (EncodesPerViewer)
            {
                foreach (MirrorViewer viewer in viewers)
                {
                    int known = viewer.Names.Count;
                    Encode(records, location, viewer.Names);
                    if (_records.Length > 0)
                        Send(viewer, viewer.Names, known);
                }
                return;
            }
            int defined = _names.Count;
            Encode(records, location, _names);
            if (_records.Length == 0)
                return;
            foreach (MirrorViewer viewer in viewers)
                Send(viewer, _names, defined);
        }

        private void Encode(ReadOnlySpan<Mutation> records, bool location, MirrorNameTable names)
        {
            _records.Clear();
            if (location && _url != null)
            {
                _records.Op(MirrorOp.Location);
                _records.String(_url);
                _records.String(_base);
            }
            foreach (ref readonly Mutation record in records)
                MirrorRecords.Write(_records, record, names);
        }

        /// <summary>
        /// The viewer's message: its batch header, the names of <paramref name="names"/> it lacks below <paramref name="defined"/>
        /// (those the records define themselves come after), then the records.
        /// </summary>
        private void Send(MirrorViewer viewer, MirrorNameTable names, int defined)
        {
            _header.Begin(MirrorMessage.Batch);
            _header.UInt(++viewer.Batches);
            _header.Byte(0);
            for (int i = viewer.NamesKnown; i < defined; i++)
            {
                _header.Op(MirrorOp.DefineName);
                _header.String(names[i]);
            }
            viewer.NamesKnown = names.Count;
            var message = new byte[_header.Length + _records.Length];
            _header.Message.CopyTo(message);
            _records.Message.CopyTo(message.AsSpan(_header.Length));
            viewer.Bytes += message.Length;
            viewer.Sink(message);
        }

        private void Unsubscribe()
        {
            _feed?.Dispose();
            _feed = null;
        }

        /// <summary>Every viewer dropped, the feed off.</summary>
        public void Dispose()
        {
            _viewers.Clear();
            _joining.Clear();
            Unsubscribe();
        }
    }

    /// <summary>One viewer of a <see cref="MirrorFanOut"/>: a connection with its own batch numbers and names.</summary>
    public sealed class MirrorViewer
    {
        internal MirrorViewer(Action<byte[]> sink, MirrorNameTable names) => (Sink, Names) = (sink, names);

        internal Action<byte[]> Sink { get; }

        /// <summary>Its own names, when the fan-out encodes per viewer; null when it shares the fan-out's.</summary>
        internal MirrorNameTable Names { get; }

        /// <summary>How many of the names it uses it has been sent.</summary>
        internal int NamesKnown { get; set; }

        /// <summary>The batches sent to it: the last one's sequence.</summary>
        public int Batches { get; internal set; }

        /// <summary>The bytes sent to it.</summary>
        public long Bytes { get; internal set; }
    }
}
