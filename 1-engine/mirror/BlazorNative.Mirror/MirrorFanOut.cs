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
        private readonly List<(MirrorOp Op, Element Element, bool Flag)> _calls = new List<(MirrorOp, Element, bool)>();
        private readonly EventDispatcher _dispatcher = new EventDispatcher();
        private MutationFeed _feed;
        private string _url, _base, _sentUrl, _sentBase;
        private int _flushes;                                       // flushes that sent or could have: a batch's epoch
        private int[] _releasedAt = new int[64];                    // by id: the epoch whose batch released it last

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
        /// The app asked to focus <paramref name="element"/> (Blazor's <c>FocusAsync</c>, <c>FocusOnNavigate</c>): every viewer
        /// is asked too, with the next batch, after its records (Web-Mirror-Plan.md §4, WM2). Nothing with no viewer, or for an
        /// element out of the document by then.
        /// </summary>
        public void Focus(Element element, bool preventScroll) => Call(MirrorOp.Focus, element, preventScroll);

        public void Blur(Element element) => Call(MirrorOp.Blur, element, false);

        /// <summary>The app scrolled <paramref name="element"/> into view: its top at the top (<paramref name="alignToTop"/>), else by the least scroll.</summary>
        public void ScrollIntoView(Element element, bool alignToTop) => Call(MirrorOp.ScrollIntoView, element, alignToTop);

        private void Call(MirrorOp op, Element element, bool flag)
        {
            if (element != null && Viewers > 0)
                _calls.Add((op, element, flag));
        }

        /// <summary>
        /// At a settled point (after a render, on the document's thread): what changed since the last flush, as one batch to
        /// every viewer in step, and to each viewer that joined since, the document as it stands. Nothing is sent to a
        /// viewer when nothing changed for it.
        /// </summary>
        public void Flush()
        {
            if (_viewers.Count == 0 && _joining.Count == 0)
                return;
            _flushes++;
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
            _calls.Clear();
            (_sentUrl, _sentBase) = (_url, _base);
        }

        /// <summary>
        /// A viewer's Navigate message, its URL (Web-Mirror-Plan.md WM3: its Back or Forward): raised in
        /// <see cref="Receive"/>, for the app to go there. That viewer's next batch says where the app is, though it did not move.
        /// </summary>
        public event Action<string> NavigationRequested;

        /// <summary>
        /// A viewer's message (Web-Mirror-Plan.md WM3). Events: each dispatched on its target in the document as a native
        /// one's listeners see it, the target's control state taken first; what came before each is flushed to every viewer
        /// first, so the viewer learns where the answer to its event starts. An event whose target was released after the
        /// last batch the viewer had applied is dropped; one of a type the engine does not raise (a details' <c>toggle</c>)
        /// only sets its target's state (WM2). The browser has done the
        /// event's default actions (typing, checking, choosing, a label's click on its control) and they arrive as control
        /// state; what is the app's, a link's following, its listeners do. Navigate: <see cref="NavigationRequested"/>. The
        /// events and navigations handled.
        /// </summary>
        /// <exception cref="MirrorFormatException">Neither events nor a navigation, or malformed.</exception>
        public int Receive(MirrorViewer viewer, ReadOnlySpan<byte> message)
        {
            var reader = new MirrorReader(message, out MirrorMessage kind);
            if (kind == MirrorMessage.Navigate)
                return Navigate(viewer, reader.String());
            if (kind != MirrorMessage.Events)
                throw new MirrorFormatException($"a viewer sends only events and navigations, not {kind}");
            int seen = reader.Id(), handled = 0;
            while (!reader.End)
            {
                MirrorEvent e = MirrorEvent.Read(ref reader);
                if (_feed == null || !_viewers.Contains(viewer))
                    return handled;
                Flush();                                            // a settled point: what came before answers no event
                viewer.Answered = e.Sequence;
                if (Stale(viewer, e.Target, seen) || _feed.NodeOf(e.Target) is not Element element)
                    continue;
                e.TakeState(element, Stale(viewer, e.Option, seen) ? null : _feed.NodeOf(e.Option) as Element);
                if (!e.Known)
                    continue;                                       // a type the engine does not raise (a details' toggle) brings its state alone
                e.Dispatch(_dispatcher, element);
                handled++;
            }
            return handled;
        }

        private int Navigate(MirrorViewer viewer, string url)
        {
            if (_feed == null || !_viewers.Contains(viewer) || url == null)
                return 0;
            viewer.LocationOwed = true;
            NavigationRequested?.Invoke(url);
            return 1;
        }

        private bool Stale(MirrorViewer viewer, int id, int seen)
            => id <= 0 || seen <= 0 || seen > viewer.Epochs.Count || id < _releasedAt.Length && _releasedAt[id] > viewer.Epochs[seen - 1];

        private void Send(List<MirrorViewer> viewers, ReadOnlySpan<Mutation> records, bool location)
        {
            if (EncodesPerViewer)
            {
                foreach (MirrorViewer viewer in viewers)
                {
                    int known = viewer.Names.Count;
                    Encode(records, location, viewer.Names);
                    if (_records.Length > 0 || viewer.Answered > 0 || viewer.LocationOwed)
                        Send(viewer, viewer.Names, known);
                }
                return;
            }
            int defined = _names.Count;
            Encode(records, location, _names);
            foreach (MirrorViewer viewer in viewers)
            {
                if (_records.Length > 0 || viewer.Answered > 0 || viewer.LocationOwed)
                    Send(viewer, _names, defined);
            }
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
            {
                MirrorRecords.Write(_records, record, names);
                if (record.Kind == MutationKind.Release)
                {
                    if (record.Node >= _releasedAt.Length)
                        Array.Resize(ref _releasedAt, Math.Max(_releasedAt.Length * 2, record.Node + 1));
                    _releasedAt[record.Node] = _flushes;
                }
            }
            foreach ((MirrorOp op, Element element, bool flag) in _calls)
            {
                int id = _feed.IdOf(element);
                if (id == 0)
                    continue;                                       // not in the document: the DOM's call does nothing either
                _records.Op(op);
                _records.UInt(id);
                if (op != MirrorOp.Blur)
                    _records.Byte(flag ? (byte)1 : (byte)0);
            }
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
            if (viewer.Answered > 0)
            {
                // The records after it answer the viewer's events up to that one (ER12's newer-wins rule, in the viewer).
                _header.Op(MirrorOp.Acknowledge);
                _header.UInt(viewer.Answered);
                viewer.Answered = 0;
            }
            if (viewer.LocationOwed && _url != null)
            {
                _header.Op(MirrorOp.Location);
                _header.String(_url);
                _header.String(_base);
            }
            viewer.LocationOwed = false;
            viewer.Epochs.Add(_flushes);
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
            _calls.Clear();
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

        /// <summary>Its last event handled and not yet acknowledged; 0 for none.</summary>
        internal int Answered { get; set; }

        /// <summary>It asked to navigate: its next batch says where the app is, whether it moved or not.</summary>
        internal bool LocationOwed { get; set; }

        /// <summary>By its batch's sequence - 1: the fan-out's flush that sent it, against which a release is newer or not.</summary>
        internal List<int> Epochs { get; } = new List<int>();

        /// <summary>The batches sent to it: the last one's sequence.</summary>
        public int Batches { get; internal set; }

        /// <summary>The bytes sent to it.</summary>
        public long Bytes { get; internal set; }
    }
}
