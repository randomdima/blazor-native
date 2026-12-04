using System;
using System.Collections.Generic;
using BlazorNative.Dom;
using BlazorNative.Layout;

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
        private int _index = -1, _sentIndex = -1;
        private float _sentWidth = -1, _sentHeight = -1;          // the viewport last sent, CSS px
        private bool _settled = true;
        private int _flushes;                                       // flushes that sent or could have: a batch's epoch
        private int[] _releasedAt = new int[64];                    // by id: the epoch whose batch released it last

        public MirrorFanOut(Document document)
        {
            Document = document ?? throw new ArgumentNullException(nameof(document));
            _names = new MirrorNameTable(document.Atoms);
        }

        public Document Document { get; }

        /// <summary>
        /// The view that lays <see cref="Document"/> out: its viewport, in CSS px, is sent with the first batch and whenever it
        /// changes, for a browser viewer to lay the page out at (Web-Mirror-Plan.md §9, viewer viewport); a viewer's point is mapped into its client rect of the event's
        /// target (<see cref="MirrorEvent.MapInto"/>), as a viewer lays the page out at its own size and listeners measure
        /// here. Null leaves points as the viewer's.
        /// </summary>
        public DocumentView View { get; set; }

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

        /// <summary>
        /// Where the document's app is, and the base its relative URLs resolve against: sent with the next batch when either
        /// changed, and in every first batch. <paramref name="historyIndex"/>: the entry of the app's history it is at (-1
        /// for an app that does not say), sent with it as a <c>History</c> record, so a viewer's history replaces where the
        /// app's replaced and steps where it stepped (Web-Mirror-Plan.md WM4). <paramref name="settled"/>: false while a
        /// navigation is under way (a handler awaiting), which holds back the answer owed to a viewer's Navigate, so the
        /// viewer is not told the old URL first.
        /// </summary>
        public void SetLocation(string url, string baseUri, int historyIndex = -1, bool settled = true)
            => (_url, _base, _index, _settled) = (url, baseUri, historyIndex, settled);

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
                (_sentUrl, _sentBase, _sentIndex) = (null, null, -1);
            }
            ReadOnlySpan<Mutation> changes = _feed.Take();
            bool moved = !string.Equals(_url, _sentUrl, StringComparison.Ordinal) || !string.Equals(_base, _sentBase, StringComparison.Ordinal) || _index != _sentIndex;
            (float width, float height) = ViewportNow();
            bool resized = width != _sentWidth || height != _sentHeight;
            if (_viewers.Count > 0)
                Send(_viewers, changes, moved, resized);
            if (_joining.Count > 0)
            {
                // A new feed's first take is the document as it stands; one already on describes it after its take.
                Send(_joining, subscribed ? changes : _feed.Describe(), location: true, viewport: true);
                _viewers.AddRange(_joining);
                _joining.Clear();
            }
            _calls.Clear();
            (_sentUrl, _sentBase, _sentIndex) = (_url, _base, _index);
            (_sentWidth, _sentHeight) = (width, height);
        }

        /// <summary>The view's viewport in CSS px; (0, 0) with no view or before its first layout, which is not sent.</summary>
        private (float Width, float Height) ViewportNow()
        {
            if (View == null || View.Layout.ViewportWidth <= 0)
                return (0, 0);
            float perCss = LayoutUnits.PerPixel * View.DeviceScale;
            return (MathF.Round(View.Layout.ViewportWidth / perCss), MathF.Round(View.Layout.ViewportHeight / perCss));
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
        /// <exception cref="MirrorFormatException">
        /// Neither events nor a navigation, or malformed (a navigation to a URL that is not absolute, a typed character that
        /// is not a Unicode scalar): the one exception a viewer's message raises, so its connection alone is closed.
        /// </exception>
        public int Receive(MirrorViewer viewer, ReadOnlySpan<byte> message)
        {
            var reader = new MirrorReader(message, out MirrorMessage kind);
            if (kind == MirrorMessage.Navigate)
            {
                string url = reader.String();
                if (url != null && !Uri.TryCreate(url, UriKind.Absolute, out _))
                    throw new MirrorFormatException("a viewer's navigation is not to an absolute URL");
                return Navigate(viewer, url);
            }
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
                if (View != null && View.TryGetBoundingClientRect(element, out (float X, float Y, float Width, float Height) box))
                    e.MapInto(box);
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
            => id <= 0 || !viewer.TryEpochOf(seen, out int epoch) || id < _releasedAt.Length && _releasedAt[id] > epoch;

        private void Send(List<MirrorViewer> viewers, ReadOnlySpan<Mutation> records, bool location, bool viewport)
        {
            location &= _url != null;
            viewport &= View != null && View.Layout.ViewportWidth > 0;
            if (EncodesPerViewer)
            {
                foreach (MirrorViewer viewer in viewers)
                {
                    int known = viewer.Names.Count;
                    Encode(records, location, viewport, viewer.Names);
                    if (_records.Length > 0 || viewer.Answered > 0 || viewer.LocationOwed && _settled)
                        Send(viewer, viewer.Names, known, location);
                }
                return;
            }
            int defined = _names.Count;
            Encode(records, location, viewport, _names);
            foreach (MirrorViewer viewer in viewers)
            {
                if (_records.Length > 0 || viewer.Answered > 0 || viewer.LocationOwed && _settled)
                    Send(viewer, _names, defined, location);
            }
        }

        private void WriteLocation(MirrorWriter writer)
        {
            writer.Op(MirrorOp.Location);
            writer.String(_url);
            writer.String(_base);
            if (_index >= 0)
            {
                writer.Op(MirrorOp.History);
                writer.UInt(_index);
            }
        }

        private void Encode(ReadOnlySpan<Mutation> records, bool location, bool viewport, MirrorNameTable names)
        {
            _records.Clear();
            if (location)
                WriteLocation(_records);
            if (viewport)
            {
                (float width, float height) = ViewportNow();
                _records.Op(MirrorOp.Viewport);
                _records.Float(width);
                _records.Float(height);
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
        /// (those the records define themselves come after), then the records; where the app is, when owed and the records
        /// do not say it (<paramref name="location"/>).
        /// </summary>
        private void Send(MirrorViewer viewer, MirrorNameTable names, int defined, bool location)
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
            if (viewer.LocationOwed && _settled)
            {
                if (!location && _url != null)
                    WriteLocation(_header);
                viewer.LocationOwed = false;
            }
            viewer.AddEpoch(_flushes);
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

        /// <summary>
        /// Its last batches' epochs, the fan-out's flush that sent each, against which a release is newer or not; the oldest
        /// dropped past twice <see cref="EpochsKept"/>, so a long connection holds a bounded list.
        /// </summary>
        private readonly List<int> _epochs = new List<int>();
        private int _epochsFrom;                                    // the sequence of the batch before _epochs[0]

        /// <summary>How many batches back a viewer's event may say it had applied and still be dispatched; older is stale.</summary>
        internal const int EpochsKept = 2048;

        internal void AddEpoch(int flush)
        {
            if (_epochs.Count == 2 * EpochsKept)
            {
                _epochs.RemoveRange(0, EpochsKept);
                _epochsFrom += EpochsKept;
            }
            _epochs.Add(flush);
        }

        /// <summary>The flush that sent its batch <paramref name="sequence"/>; false for one not sent, or no longer kept.</summary>
        internal bool TryEpochOf(int sequence, out int epoch)
        {
            int at = sequence - 1 - _epochsFrom;
            bool kept = at >= 0 && at < _epochs.Count;
            epoch = kept ? _epochs[at] : 0;
            return kept;
        }

        /// <summary>The batch epochs it holds now (for tests).</summary>
        internal int EpochsHeld => _epochs.Count;

        /// <summary>The batches sent to it: the last one's sequence.</summary>
        public int Batches { get; internal set; }

        /// <summary>The bytes sent to it.</summary>
        public long Bytes { get; internal set; }
    }
}
