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
    /// <para>On the guest's thread only, between renders.</para>
    /// </remarks>
    public sealed class MirrorGuest : IDisposable
    {
        private readonly MirrorChannel _channel;
        private readonly MutationFeed _feed;
        private readonly AtomTable _atoms;
        private readonly MirrorWriter _batch = new MirrorWriter();
        private readonly EventDispatcher _dispatcher = new EventDispatcher();
        private bool _open;
        private int _flags;                                         // the open batch's flags byte, by its offset
        private int _sent;                                          // the last batch's sequence

        private int[] _names = new int[64];                         // by guest atom: its name's index + 1, once defined
        private int _nameCount;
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

        /// <summary>Starts mirroring <paramref name="document"/> over <paramref name="channel"/>: the first batch describes it as it is.</summary>
        /// <exception cref="InvalidOperationException">The document has a feed already.</exception>
        public MirrorGuest(Document document, MirrorChannel channel)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            _feed = MutationFeed.Subscribe(document);
            _atoms = document.Atoms;
        }

        public Document Document => _feed.Document;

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
            bool askFrame = wantsFrame && !_frameAsked;
            if (!_open && !askFrame)
                return false;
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
                if (skipControlState && record.Kind is MutationKind.SetValue or MutationKind.Check or MutationKind.Uncheck or MutationKind.Select or MutationKind.ChooseOption)
                    continue;
                Begin();
                switch (record.Kind)
                {
                    case MutationKind.CreateElement:
                    {
                        int name = Name(record.Name);
                        _batch.Op(MirrorOp.CreateElement);
                        _batch.UInt(record.Node);
                        _batch.UInt(name);
                        break;
                    }
                    case MutationKind.CreateText or MutationKind.CreateComment:
                        _batch.Op(record.Kind == MutationKind.CreateText ? MirrorOp.CreateText : MirrorOp.CreateComment);
                        _batch.UInt(record.Node);
                        _batch.String(record.Value);
                        break;
                    case MutationKind.Insert:
                        _batch.Op(MirrorOp.Insert);
                        _batch.UInt(record.Node);
                        _batch.UInt(record.Parent);
                        _batch.UInt(record.Other);
                        break;
                    case MutationKind.Remove:
                        _batch.Op(MirrorOp.Remove);
                        _batch.UInt(record.Node);
                        break;
                    case MutationKind.SetAttribute:
                    {
                        int name = Name(record.Name);
                        _batch.Op(MirrorOp.SetAttribute);
                        _batch.UInt(record.Node);
                        _batch.UInt(name);
                        _batch.String(record.Value);
                        break;
                    }
                    case MutationKind.RemoveAttribute:
                    {
                        int name = Name(record.Name);
                        _batch.Op(MirrorOp.RemoveAttribute);
                        _batch.UInt(record.Node);
                        _batch.UInt(name);
                        break;
                    }
                    case MutationKind.SetText or MutationKind.SetValue:
                        _batch.Op(record.Kind == MutationKind.SetText ? MirrorOp.SetText : MirrorOp.SetValue);
                        _batch.UInt(record.Node);
                        _batch.String(record.Value);
                        break;
                    case MutationKind.Check or MutationKind.Uncheck:
                        _batch.Op(record.Kind == MutationKind.Check ? MirrorOp.Check : MirrorOp.Uncheck);
                        _batch.UInt(record.Node);
                        break;
                    case MutationKind.Select:
                        _batch.Op(MirrorOp.Select);
                        _batch.UInt(record.Node);
                        _batch.UInt(record.Anchor);
                        _batch.UInt(record.Focus);
                        break;
                    case MutationKind.ChooseOption:
                        _batch.Op(MirrorOp.ChooseOption);
                        _batch.UInt(record.Node);
                        _batch.UInt(record.Other);
                        break;
                    case MutationKind.Release:
                        _batch.Op(MirrorOp.Release);
                        _batch.UInt(record.Node);
                        if (record.Node >= _releasedAt.Length)
                            Array.Resize(ref _releasedAt, Math.Max(_releasedAt.Length * 2, record.Node + 1));
                        _releasedAt[record.Node] = _sent;           // the open batch's sequence
                        break;
                }
            }
        }

        /// <summary>The name's index on the wire, defined in the open batch the first time it is used.</summary>
        private int Name(int atom)
        {
            if (atom >= _names.Length)
                Array.Resize(ref _names, Math.Max(_names.Length * 2, atom + 1));
            if (_names[atom] == 0)
            {
                _batch.Op(MirrorOp.DefineName);
                _batch.String(_atoms.Name(atom));
                _names[atom] = ++_nameCount;
            }
            return _names[atom] - 1;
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
                    default:
                        throw new MirrorFormatException($"a guest does not take {kind} messages");
                }
            }
            if (_channel.PeerClosed && !Closed)
                (Closed, CloseReason) = (true, "the host's end closed");
            return handled;
        }

        private void ReceiveEvents(ref MirrorReader reader)
        {
            int seen = reader.Id();
            while (!reader.End && !Closed)                          // a handler may close the view (UiWindow.Close)
            {
                if (reader.Op() != MirrorOp.Event)
                    throw new MirrorFormatException("an events message holds only events");
                int sequence = reader.Id(), target = reader.Id();
                bool known = MirrorNames.Event(reader.Utf8(), out UiEventType type);
                float x = reader.Float(), y = reader.Float();
                int button = reader.Int();
                UiKey key = MirrorNames.Key(reader.Utf8());
                int text = (int)reader.UInt();
                UiModifiers modifiers = MirrorNames.Modifiers(reader.UInt());
                int deltaX = reader.Int(), deltaY = reader.Int();
                bool touch = reader.Byte() != 0;
                byte state = reader.Byte();
                string value = null;
                int anchor = 0, focus = 0, option = 0;
                bool on = false;
                switch (state)
                {
                    case 1:
                        (value, anchor, focus) = (reader.String(), reader.Id(), reader.Id());
                        break;
                    case 2:
                        on = reader.Byte() != 0;
                        break;
                    case 3:
                        option = reader.Id();
                        break;
                }
                Events++;
                Encode(_feed.Take());                               // a settled point: what came before answers no event
                Element element = Stale(target, seen) ? null : _feed.NodeOf(target) as Element;
                if (element == null || !known)
                {
                    StaleEvents++;
                    Acknowledge(sequence);
                    continue;
                }
                if (state != 0 && FormControl.Of(element) is { } control)
                {
                    if (state == 1 && control.IsText)
                    {
                        if (control.Value != value)
                            control.Value = value;
                        if (control.Anchor != anchor || control.Focus != focus)
                            control.SelectRange(anchor, focus);
                    }
                    else if (state == 2)
                        control.Checked = on;
                    else if (state == 3 && !Stale(option, seen) && _feed.NodeOf(option) is Element chosen && control.HasOption(chosen) && control.SelectedOption != chosen)
                        control.Choose(chosen);
                    Encode(_feed.Take(), skipControlState: true);  // the host's own state coming back is not sent
                }
                Acknowledge(sequence);
                _dispatcher.Dispatch(type, element, x, y, button, key, modifiers, text, deltaX, deltaY, touch);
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
            if (!_channel.Closed)
            {
                var close = new MirrorWriter();
                close.Begin(MirrorMessage.Close);
                close.String(reason);
                _channel.Send(close.Message);
                _channel.Close();
            }
            _feed.Dispose();
            (Closed, CloseReason) = (true, reason);
        }

        /// <summary>Stops mirroring: the feed ends, the host is told the guest closed the view unless it closed it, and the channel closes.</summary>
        public void Dispose()
        {
            if (!Closed)
            {
                Close();
                return;
            }
            _channel.Close();
            _feed.Dispose();
        }
    }
}
