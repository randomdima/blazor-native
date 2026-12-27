using System;
using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// The guest's side of a mirror (Mirror-Plan.md §3.2 C, N5; Embedding-Requirements.md ER11–ER14): its private
    /// document's changes sent as one batch per settled state (<see cref="Flush"/>), and the host's events dispatched on
    /// the guest's own elements (<see cref="Receive"/>), so its handlers run as they would in a window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nodes cross by the document's <see cref="MutationFeed"/> ids. An event names its target by the id the host knew,
    /// tagged with the last batch the host had applied: one whose id was released in a later batch is stale and dropped
    /// (<see cref="StaleEvents"/>), as the guest removed that node before the host saw it go.
    /// </para>
    /// <para>
    /// An event carries its target's control state as the host's default actions left it (typed text and caret, a box
    /// checked, an option chosen), which the guest's control takes before its listeners run. The records that sets off are
    /// the host's own change coming back and are not sent; the batch marks where the guest's answer to each event starts
    /// (<c>Acknowledge</c>), so the host keeps a value the person changed after the event the guest answered (ER12's
    /// newer-wins rule).
    /// </para>
    /// <para>
    /// What needs layout goes to the host as calls in the batch, after the records that make their elements: focus, blur,
    /// scrolling into view, and measuring (ER14). Measurements come back with the host's frames and are a frame late: the
    /// first ask for an element's rect answers nothing and asks the host to send it from then on.
    /// </para>
    /// <para>
    /// The guest's frames show what <see cref="FrameResolver"/> gives when the host asks (Mirror-Plan.md N10): each
    /// document is mirrored by a mirror of its own over a lane of the channel, which this one receives for and flushes
    /// before its own batch; a frame document's mirror also sends the resources the host reads it with.
    /// </para>
    /// <para>On the guest's thread only, between renders.</para>
    /// </remarks>
    public sealed class MirrorGuest : IDisposable
    {
        private readonly MirrorChannel _channel;
        private readonly MutationFeed _feed;
        private readonly MirrorNameTable _names;
        private readonly MirrorWriter _batch = new MirrorWriter();
        private readonly EventDispatcher _dispatcher = new EventDispatcher();
        private bool _open;
        private int _flags;                                         // the open batch's flags byte, by its offset
        private int _sent;                                          // the last batch's sequence

        private int[] _releasedAt = new int[64];                    // by id: the batch whose release last freed it

        private readonly List<(MirrorOp Op, Element Element, bool Flag)> _calls = new List<(MirrorOp, Element, bool)>();
        private readonly Dictionary<Element, Rect> _rects = new Dictionary<Element, Rect>();
        private readonly List<Element> _measure = new List<Element>();
        private bool _frameAsked;
        private string _url, _base, _sentUrl, _sentBase;

        private struct Rect
        {
            public float X, Y, Width, Height;
            public bool Known;
        }

        // Frames (Mirror-Plan.md N10): the root mirror of the connection (this one for a view's own), the lanes its frames
        // show by the frame's id, and for a frame document's mirror, its resources and the sheets the host will read.
        private readonly MirrorGuest _root;
        private int _lastLane;
        private Dictionary<int, MirrorGuest> _frames;
        private readonly MirrorPushedResources _pushed;
        private readonly DocumentSheets _sheets;

        /// <summary>Starts mirroring <paramref name="document"/> over <paramref name="channel"/>: the first batch describes it as it is.</summary>
        /// <exception cref="InvalidOperationException">The document has a feed already.</exception>
        public MirrorGuest(Document document, MirrorChannel channel)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            _feed = MutationFeed.Subscribe(document);
            _names = new MirrorNameTable(document.Atoms);
            _root = this;
        }

        /// <summary>A frame document's mirror over its lane, its sheets and their fonts queued for the host before its first records.</summary>
        private MirrorGuest(MirrorFrameDocument frame, MirrorChannel lane, MirrorGuest root) : this(frame.Document, lane)
        {
            (_root, FrameResolver) = (root, frame.FrameResolver);
            SetLocation(frame.Location, frame.Location);
            _pushed = new MirrorPushedResources(frame.Resources, frame.Location);
            _sheets = new DocumentSheets(frame.Document, frame.Location, "(frame)", _pushed, new Diagnostics());
            _pushed.LoadFonts(_sheets.List);
        }

        public Document Document => _feed.Document;

        /// <summary>
        /// What the guest's frame elements show (Mirror-Plan.md N10): when the host shows one of them, or a link is followed
        /// in it, the host asks, and the document this gives is mirrored over a lane of the view's channel and shown in the
        /// frame. None by default: the guest's frames show nothing.
        /// </summary>
        public MirrorFrameResolver FrameResolver { get; set; }

        /// <summary>The frame documents this mirror's frames show, by their frame's mirror; nested ones are theirs.</summary>
        public int FrameDocuments => _frames?.Count ?? 0;

        /// <summary>
        /// Marks <paramref name="element"/> as listening to every event the engine raises, by the <c>on…</c> attributes the
        /// host reads (Blazor's event attributes), so the host sends each one back: for a document whose listeners are added
        /// in code, which no attribute names (an app on the DOM API). Every pointer move then crosses.
        /// </summary>
        public static void ListenToEverything(Element element)
        {
            ArgumentNullException.ThrowIfNull(element);
            for (int type = 0; type <= (int)UiEventType.LostPointerCapture; type++)
                element.SetAttribute("on" + System.Text.Encoding.UTF8.GetString(MirrorNames.Event((UiEventType)type)), "");
        }

        /// <summary>The batches sent.</summary>
        public int Batches => _sent;

        /// <summary>Events received, and those dropped for naming a node the guest had removed before the host saw it go.</summary>
        public int Events { get; private set; }
        public int StaleEvents { get; private set; }

        /// <summary>The host showed a frame since the last <see cref="TakeFrameShown"/> (what a guest's frame callbacks wait for).</summary>
        public bool FrameShown { get; private set; }

        /// <summary>The host's viewport for the view, in CSS px, as of its last frame; 0 before the first.</summary>
        public float ViewportWidth { get; private set; }
        public float ViewportHeight { get; private set; }

        /// <summary>The host closed the view (or its end of the channel); the guest should end.</summary>
        public bool Closed { get; private set; }

        /// <summary>Why the host closed it, if it said.</summary>
        public string CloseReason { get; private set; }

        /// <summary>Whether a frame was shown since the last call, and forgets it.</summary>
        public bool TakeFrameShown()
        {
            bool shown = FrameShown;
            FrameShown = false;
            return shown;
        }

        // ---- calls for the host (ER14) ----

        /// <summary>Asks the host to focus <paramref name="element"/>, as the DOM's <c>focus()</c>, once the batch that brings it is applied.</summary>
        public void Focus(Element element, bool preventScroll = false) => _calls.Add((MirrorOp.Focus, element, preventScroll));

        public void Blur(Element element) => _calls.Add((MirrorOp.Blur, element, false));

        public void ScrollIntoView(Element element, bool alignToTop = true) => _calls.Add((MirrorOp.ScrollIntoView, element, alignToTop));

        /// <summary>
        /// The element's bounding client rect in CSS px as of the host's last frame (ER14: a frame late); false, and asked
        /// for from then on, before the host has measured it.
        /// </summary>
        public bool TryGetBoundingClientRect(Element element, out float x, out float y, out float width, out float height)
        {
            if (_rects.TryGetValue(element, out Rect rect))
            {
                (x, y, width, height) = (rect.X, rect.Y, rect.Width, rect.Height);
                return rect.Known;
            }
            _rects[element] = default;
            _measure.Add(element);
            (x, y, width, height) = (0, 0, 0, 0);
            return false;
        }

        /// <summary>
        /// Where the guest's navigation is, and the base its relative URLs resolve against: sent with the next batch when
        /// either changed, so the host sees where the view is (<c>MirrorApplier.Url</c>) and resolves the view's resources
        /// as the guest does.
        /// </summary>
        public void SetLocation(string url, string baseUri) => (_url, _base) = (url, baseUri);

        /// <summary>
        /// Raised in <see cref="Receive"/> when the host's frame now names another URL under the view (its <c>src</c>
        /// changed): the guest is to navigate there, as a frame's document follows its source.
        /// </summary>
        public event Action<string> NavigationRequested;

        // ---- batches ----

        /// <summary>
        /// Sends what changed since the last batch, as one batch, with the calls made since; with <paramref name="wantsFrame"/>,
        /// asks the host for a frame (a guest's frame callbacks wait) even when nothing changed. Call at a settled point,
        /// after a render. Whether a batch was sent.
        /// </summary>
        public bool Flush(bool wantsFrame = false)
        {
            if (Closed)
                return false;
            if (!ReferenceEquals(_url, _sentUrl) || !ReferenceEquals(_base, _sentBase))
            {
                if (_url != _sentUrl || _base != _sentBase)
                {
                    Begin();
                    _batch.Op(MirrorOp.Location);
                    _batch.String(_url);
                    _batch.String(_base);
                }
                (_sentUrl, _sentBase) = (_url, _base);
            }
            if (_sheets != null && _sheets.Refresh())
                _pushed.LoadFonts(_sheets.List);
            WriteResources();
            Encode(_feed.Take());
            foreach ((MirrorOp op, Element element, bool flag) in _calls)
            {
                int id = _feed.IdOf(element);
                if (id == 0)
                    continue;                                       // not in the document: the DOM's call does nothing either
                Begin();
                _batch.Op(op);
                _batch.UInt(id);
                if (op != MirrorOp.Blur)
                    _batch.Byte(flag ? (byte)1 : (byte)0);
            }
            _calls.Clear();
            foreach (Element element in _measure)
            {
                if (_feed.IdOf(element) is var id and not 0)
                {
                    Begin();
                    _batch.Op(MirrorOp.Measure);
                    _batch.UInt(id);
                }
            }
            _measure.Clear();
            bool framesSent = false;
            foreach (MirrorGuest frame in _frames?.Values ?? (IEnumerable<MirrorGuest>)[])
                framesSent |= frame.Flush();                        // before the batch that names their lanes
            bool askFrame = wantsFrame && !_frameAsked;
            if (!_open && !askFrame)
                return framesSent;
            Begin();
            if (askFrame)
            {
                _batch.Patch(_flags, 1);
                _frameAsked = true;
            }
            _channel.Send(_batch.Message);
            _open = false;
            return true;
        }

        /// <summary>A frame document's resources queued since the last batch (pushed or fetched), each a <c>Resource</c> record.</summary>
        private void WriteResources()
        {
            if (_pushed == null || _pushed.Queued.Count == 0)
                return;
            foreach ((string url, byte[] bytes, string error) in _pushed.Queued)
            {
                Begin();
                _batch.Op(MirrorOp.Resource);
                _batch.String(url);
                _batch.Byte(bytes != null ? (byte)1 : (byte)0);
                if (bytes != null)
                    _batch.Utf8(bytes);
                else
                    _batch.String(error);
            }
            _pushed.Queued.Clear();
        }

        private void Begin()
        {
            if (_open)
                return;
            _open = true;
            _batch.Begin(MirrorMessage.Batch);
            _batch.UInt(_sent + 1);
            _flags = _batch.Length;
            _batch.Byte(0);
            _sent++;
        }

        private void Encode(ReadOnlySpan<Mutation> records, bool skipControlState = false)
        {
            foreach (ref readonly Mutation record in records)
            {
                if (skipControlState && MirrorRecords.IsControlState(record.Kind))
                    continue;
                Begin();
                MirrorRecords.Write(_batch, record, _names);
                if (record.Kind == MutationKind.Release)
                {
                    if (record.Node >= _releasedAt.Length)
                        Array.Resize(ref _releasedAt, Math.Max(_releasedAt.Length * 2, record.Node + 1));
                    _releasedAt[record.Node] = _sent;               // the open batch's sequence
                    if (_frames != null && _frames.Remove(record.Node, out MirrorGuest frame))
                        frame.Dispose();                            // its frame is gone: so is its lane
                }
            }
        }

        // ---- the host's messages ----

        /// <summary>
        /// Handles every message the host sent: events dispatched on the guest's elements (their handlers render, and the
        /// renders' changes go into the next batch), frames' measurements, a close. The number of messages handled.
        /// </summary>
        /// <exception cref="MirrorFormatException">A message of another encoding version, or malformed.</exception>
        public int Receive()
        {
            int handled = 0;
            while (!Closed && _channel.TryReceive(out byte[] message))
            {
                handled++;
                var reader = new MirrorReader(message, out MirrorMessage kind);
                switch (kind)
                {
                    case MirrorMessage.Events:
                        ReceiveEvents(ref reader);
                        break;
                    case MirrorMessage.Frame:
                        ReceiveFrame(ref reader);
                        break;
                    case MirrorMessage.Close:
                        (Closed, CloseReason) = (true, reader.String());
                        break;
                    case MirrorMessage.Navigate:
                        NavigationRequested?.Invoke(reader.String());
                        break;
                    case MirrorMessage.ResolveFrame:
                        ResolveFrame(reader.Id(), reader.String());
                        break;
                    case MirrorMessage.Fetch when _pushed != null:
                        _pushed.Fetch(reader.String());
                        break;
                    default:
                        throw new MirrorFormatException($"a guest does not take {kind} messages");
                }
            }
            if (_channel.PeerClosed && !Closed)
                (Closed, CloseReason) = (true, "the host's end closed");
            if (_frames != null)
                handled += ReceiveFrames();
            return handled;
        }

        /// <summary>Each frame document's mirror handles what came on its lane, which this end's reading has queued; one the host closed is dropped.</summary>
        private int ReceiveFrames()
        {
            int handled = 0;
            List<int> closed = null;
            foreach ((int frame, MirrorGuest mirror) in _frames)
            {
                handled += mirror.Receive();
                if (mirror.Closed)
                    (closed ??= new List<int>()).Add(frame);
            }
            if (closed == null)
                return handled;
            foreach (int frame in closed)
            {
                if (_frames.Remove(frame, out MirrorGuest mirror))
                    mirror.Dispose();
            }
            return handled;
        }

        /// <summary>
        /// The host asks what frame <paramref name="id"/> shows for <paramref name="source"/>: <see cref="FrameResolver"/>
        /// says, and the answer names the lane showing it (0: none). A new document gets a new lane, its mirror's first batch
        /// sent before the answer, and the lane it replaces is closed; the document the frame shows already keeps its lane.
        /// </summary>
        private void ResolveFrame(int id, string source)
        {
            MirrorFrameDocument answer = Closed || _feed.NodeOf(id) is not Element frame ? null : FrameResolver?.Invoke(frame, source);
            MirrorGuest current = null;
            _frames?.TryGetValue(id, out current);
            int lane = 0;
            if (answer != null && current != null && answer.Document == current.Document)
                lane = current._channel.LaneNumber;
            else
            {
                if (current != null)
                {
                    _frames.Remove(id);
                    current.Dispose();
                }
                // A document has one mirror: one another frame shows is not shown here too.
                if (answer != null && !_root.Mirrors(answer.Document))
                {
                    lane = ++_root._lastLane;
                    var mirror = new MirrorGuest(answer, _channel.Lane(lane), _root);
                    (_frames ??= new Dictionary<int, MirrorGuest>()).Add(id, mirror);
                }
            }
            Begin();
            _batch.Op(MirrorOp.FrameDocument);
            _batch.UInt(id);
            _batch.UInt(lane);
            _batch.String(source);
        }

        /// <summary>Whether this mirror or a frame document's under it follows <paramref name="document"/>.</summary>
        private bool Mirrors(Document document)
        {
            if (Document == document)
                return true;
            foreach (MirrorGuest frame in _frames?.Values ?? (IEnumerable<MirrorGuest>)[])
            {
                if (frame.Mirrors(document))
                    return true;
            }
            return false;
        }

        private void ReceiveEvents(ref MirrorReader reader)
        {
            int seen = reader.Id();
            while (!reader.End && !Closed)                          // a handler may close the view (UiWindow.Close)
            {
                MirrorEvent e = MirrorEvent.Read(ref reader);
                Events++;
                Encode(_feed.Take());                               // a settled point: what came before answers no event
                Element element = Stale(e.Target, seen) ? null : _feed.NodeOf(e.Target) as Element;
                if (element == null || !e.Known)
                {
                    StaleEvents++;
                    Acknowledge(e.Sequence);
                    continue;
                }
                if (e.TakeState(element, Stale(e.Option, seen) ? null : _feed.NodeOf(e.Option) as Element))
                    Encode(_feed.Take(), skipControlState: true);  // the host's own state coming back is not sent
                Acknowledge(e.Sequence);
                e.Dispatch(_dispatcher, element);
            }
        }

        private bool Stale(int id, int seen) => id <= 0 || id < _releasedAt.Length && _releasedAt[id] > seen;

        private void Acknowledge(int sequence)
        {
            Begin();
            _batch.Op(MirrorOp.Acknowledge);
            _batch.UInt(sequence);
        }

        private void ReceiveFrame(ref MirrorReader reader)
        {
            reader.Id();
            (ViewportWidth, ViewportHeight) = (reader.Float(), reader.Float());
            bool shown = true;
            if (reader.Version >= 2)
            {
                DeviceScale = reader.Float();
                shown = (reader.Byte() & 1) != 0;
            }
            Visible = shown;
            while (!reader.End)
            {
                if (reader.Op() != MirrorOp.Rect)
                    throw new MirrorFormatException("a frame message holds only rects");
                int id = reader.Id();
                var rect = new Rect { X = reader.Float(), Y = reader.Float(), Width = reader.Float(), Height = reader.Float(), Known = true };
                if (_feed.NodeOf(id) is Element element && _rects.ContainsKey(element))
                    _rects[element] = rect;
            }
            // A hidden view's frames are not shown: its frame callbacks wait until it is (ER8), as a hidden page's do in a browser.
            FrameShown |= shown;
            _frameAsked &= !shown;
        }

        /// <summary>The host shows the view, as of its last frame message (Embedding-Requirements.md ER8); true before the first.</summary>
        public bool Visible { get; private set; } = true;

        /// <summary>The device pixel ratio the host draws the view at, as of its last frame message; 1 before the first.</summary>
        public float DeviceScale { get; private set; } = 1;

        /// <summary>
        /// Ends the view from the guest's side, as a window's close (<paramref name="reason"/> for the host): what changed
        /// since the last batch is sent first, then the close, and the mirror stops (<see cref="Dispose"/>).
        /// </summary>
        public void Close(string reason = "the guest closed")
        {
            if (Closed)
                return;
            Flush();
            CloseFrames();
            Close(_channel, reason);
            _feed.Dispose();
            (Closed, CloseReason) = (true, reason);
        }

        private void CloseFrames()
        {
            foreach (MirrorGuest frame in _frames?.Values ?? (IEnumerable<MirrorGuest>)[])
                frame.Dispose();
            _frames?.Clear();
        }

        /// <summary>
        /// Ends the view from the guest's end <paramref name="channel"/>, with no mirror on it: the host is told
        /// <paramref name="reason"/>, then the end closes; nothing once it is closed. What a runner says for an app that failed
        /// before its mirror existed.
        /// </summary>
        public static void Close(MirrorChannel channel, string reason)
        {
            ArgumentNullException.ThrowIfNull(channel);
            if (channel.Closed)
                return;
            var close = new MirrorWriter();
            close.Begin(MirrorMessage.Close);
            close.String(reason ?? "the guest closed");
            channel.Send(close.Message);
            channel.Close();
        }

        /// <summary>The reason a guest whose app threw <paramref name="failure"/> gives its host: the type and the message's first line, not the stack.</summary>
        public static string FailedReason(Exception failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            string message = failure.Message;
            int end = message.IndexOfAny(['\r', '\n']);
            return $"the app failed: {failure.GetType().Name}: {(end < 0 ? message : message[..end])}";
        }

        /// <summary>The reason a guest whose app returned <paramref name="code"/> without closing its view gives its host.</summary>
        public static string EndedReason(int code) => $"the app ended with code {code}";

        /// <summary>Stops mirroring: the feed ends, the host is told the guest closed the view unless it closed it, and the channel closes.</summary>
        public void Dispose()
        {
            if (!Closed)
            {
                Close();
                return;
            }
            CloseFrames();
            _channel.Close();
            _feed.Dispose();
        }
    }
}
