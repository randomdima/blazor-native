using System;
using System.Collections.Generic;
using System.Diagnostics;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative.Mirror
{
    /// <summary>Where a view's applier is in its life (Embedding-Requirements.md ER17).</summary>
    public enum MirrorState : byte
    {
        Open,

        /// <summary>The host closed it (<see cref="MirrorApplier.Close"/>), or cut it off.</summary>
        Closed,

        /// <summary>The guest closed it, or its end of the channel closed without a word.</summary>
        Ended,
    }

    /// <summary>What an applier reports to its host (<see cref="MirrorApplier.Trouble"/>).</summary>
    public enum MirrorTrouble : byte
    {
        /// <summary>The guest's batches stay over <see cref="MirrorApplier.FloodBytes"/> for <see cref="MirrorApplier.FloodFrames"/> frames: the host may cut it off.</summary>
        Flooding,

        /// <summary>An event has waited longer than <see cref="MirrorApplier.HangMilliseconds"/> for the guest's answer.</summary>
        Hung,

        /// <summary>The guest closed the view or ended (<see cref="MirrorApplier.EndReason"/>).</summary>
        Ended,

        /// <summary>
        /// The guest sent what the host does not take: a malformed batch, or one past the applier's limits
        /// (<see cref="MirrorApplier.MaxNodes"/>, <see cref="MirrorApplier.MaxQueuedBytes"/>). The applier closed the view
        /// (<see cref="MirrorState.Closed"/>) and told the guest why (<see cref="MirrorApplier.EndReason"/>).
        /// </summary>
        Refused,
    }

    /// <summary>
    /// The host's side of a mirror (Mirror-Plan.md §4, N5; Embedding-Requirements.md ER12, ER13, ER16, ER17): a guest's
    /// batches applied to a nested document the host owns, at the host's frame, whole and in order; the nested document's
    /// events sent back as data where a guest element listens. The applier never calls guest code: it holds the guest's
    /// node ids, mapped to its own nodes, and drops them with the view.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default actions happen here at once (typing, the caret, checking, focus, scrolling); the guest's answer comes a batch
    /// later. Razor's declarative <c>:preventDefault</c> and <c>:stopPropagation</c> arrive as attributes
    /// (<see cref="MirrorNames.Attribute"/>) and act here as Blazor's event delegation does in a browser: from the target
    /// out, an element's flag prevents the event's default, and its stop ends the walk. A guest value for a control the
    /// person changed in an event the guest has not answered yet is dropped (the newer wins), and one that is applied keeps
    /// the caret where it was in the text around the change.
    /// </para>
    /// <para>
    /// Flow control (ER16): each <see cref="Apply"/> applies whole batches up to <see cref="MaxBytesPerFrame"/> (at least
    /// one), so batches that come faster than frames are coalesced into one update and the rest wait; a guest whose
    /// queue stays over <see cref="FloodBytes"/> is reported, and the host may <see cref="Close"/> it. The view is made
    /// with the first batch and follows its head's sheets as the guest changes them (<see cref="DocumentSheets"/>).
    /// </para>
    /// <para>On the host's UI thread only.</para>
    /// </remarks>
    public sealed class MirrorApplier : IDisposable
    {
        private readonly MirrorChannel _channel;
        private readonly ITextPort _text;
        private readonly Diagnostics _diagnostics;
        private readonly Queue<byte[]> _queue = new Queue<byte[]>();
        private readonly MirrorWriter _out = new MirrorWriter();

        private Node[] _nodes = new Node[64];                                   // by guest id
        private readonly Dictionary<Element, int> _ids = new Dictionary<Element, int>();
        private Masks[] _masks = new Masks[64];                                 // by id: what the guest's element listens to
        private int[] _changed = new int[64];                                   // by id: the last event that carried the person's change of its control
        private readonly List<int> _atoms = new List<int>();                    // by name index: the host's atom
        private readonly List<(EventAttribute Kind, UiEventType Type)> _eventNames = new List<(EventAttribute, UiEventType)>();

        private int _applied, _acknowledged, _eventSequence;
        // The event the hang test waits on and when it was taken as unanswered (-1: none waits). Moved to the latest event
        // whenever the guest answers this one, so input answered a little behind never adds up to a hang.
        private int _waitingFor;
        private long _waitingSince = -1;
        private bool _frameWanted, _batchApplied, _floodReported, _hangReported;
        private int _floodFrames, _painted = -1;
        private float _sentWidth = -1, _sentHeight = -1;
        private readonly List<(MirrorOp Op, int Id, bool Flag)> _calls = new List<(MirrorOp, int, bool)>();
        private readonly Dictionary<int, (float X, float Y, float Width, float Height)> _measured = new Dictionary<int, (float, float, float, float)>();
        private readonly List<int> _measuredIds = new List<int>();
        private bool _measureNew;
        private Element _root;
        private readonly Action<UiEventArgs> _onEvent;
        private DocumentView _host;

        private struct Masks
        {
            public uint Listen, Prevent, Stop;
        }

        private readonly IResourcePort _resources;
        private string _location, _requested;
        private bool _locationChanged;
        private readonly ImageStore _images = new ImageStore();
        private bool _visible = true, _visibleSent = true;
        private float _sentScale = 1;
        private string _titleText;

        // Frames (Mirror-Plan.md N10): the newest encoding the guest wrote, what each of its frame elements was asked and
        // answered by id, the frame documents' appliers by lane; for a frame document's own applier, its view's applier and
        // the resources its guest sent.
        private int _guestVersion;
        private Dictionary<int, GuestFrame> _guestFrames;
        private Dictionary<int, MirrorApplier> _lanes;
        private readonly MirrorApplier _parent;
        private readonly MirrorFrameResources _frameResources;
        private readonly List<string> _fetches = new List<string>();

        private sealed class GuestFrame
        {
            public string Asked, Answered;
            public int Lane;
        }

        /// <summary>A port that reaches nothing: a view without its guest's or the host's resources.</summary>
        private sealed class NoResources : IResourcePort
        {
            public static readonly NoResources Instance = new NoResources();

            public byte[] Load(string url, string documentLocation) => throw new System.IO.FileNotFoundException($"{url}: no resources reach this view");
        }

        /// <param name="channel">The host's end of the view's channel.</param>
        /// <param name="text">The host's text port: the nested document lays out with the host's fonts (Mirror-Plan.md N1), and its own <c>@font-face</c> faces.</param>
        /// <param name="resources">
        /// What the view's linked sheets, images and fonts are read through: its guest's static web assets and the host's own
        /// (a theme sheet, Mirror-Plan.md N3; Embedding-Requirements.md ER18); none: only its style elements apply.
        /// </param>
        /// <param name="location">The view's URL, which its links resolve against (<c>/apps/{name}/</c>) until its guest says its base.</param>
        /// <param name="url">Where the guest starts, if the host started it at a URL; else <paramref name="location"/>.</param>
        public MirrorApplier(MirrorChannel channel, ITextPort text, Diagnostics diagnostics = null, IResourcePort resources = null, string location = null, string url = null)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            _text = text ?? throw new ArgumentNullException(nameof(text));
            _diagnostics = diagnostics ?? new Diagnostics();
            (_resources, _location, _requested) = (resources ?? NoResources.Instance, location, url ?? location);
            _onEvent = OnEvent;
            Document = new Document(new AtomTable());
            _nodes[MutationFeed.DocumentId] = Document;
        }

        /// <summary>A frame document's applier over <paramref name="lane"/>: its resources are what its guest sends.</summary>
        private MirrorApplier(MirrorChannel lane, MirrorApplier parent, MirrorFrameResources resources)
            : this(lane, parent._text, parent._diagnostics, resources)
            => (_parent, _frameResources) = (parent, resources);

        /// <summary>The frame documents the view's frames show, by lane, nested ones under theirs: the appliers (Mirror-Plan.md N10).</summary>
        public IReadOnlyCollection<MirrorApplier> FrameDocuments => _lanes?.Values ?? (IReadOnlyCollection<MirrorApplier>)[];

        /// <summary>The base the view's relative URLs resolve against: its guest's (<c>Location</c> records), else the one it was made with.</summary>
        public string Location => _location;

        /// <summary>
        /// Raised on the host's thread when the guest's base becomes <see cref="Location"/>, in its first batch, before the
        /// view reads its sheets, images and faces: what serves the view's resources can follow the base there.
        /// </summary>
        public event Action<MirrorApplier> LocationChanged;

        /// <summary>
        /// Where the guest's navigation is, as it last said (a browser's frame's <c>contentWindow.location</c>); null before
        /// it said. A guest navigating changes it; <see cref="Follow"/> asks it to.
        /// </summary>
        public string Url { get; private set; }

        /// <summary>The entry of the guest's history <see cref="Url"/> is at, as its last <c>History</c> record said (a web mirror's, version 4); -1 before.</summary>
        public int HistoryIndex { get; private set; } = -1;

        /// <summary>Raised on the host's thread after an <see cref="Apply"/> that changed <see cref="Url"/>.</summary>
        public event Action<MirrorApplier> UrlChanged;

        /// <summary>The view's title: the text of its head's last <c>title</c> (Blazor's <c>PageTitle</c>), stripped and collapsed as HTML's <c>document.title</c>; null for none.</summary>
        public string Title { get; private set; }

        /// <summary>The URL of the view's icon: its head's last <c>link</c> whose <c>rel</c> has <c>icon</c>, resolved against <see cref="Location"/>; null for none.</summary>
        public string Icon { get; private set; }

        /// <summary>Raised on the host's thread after an <see cref="Apply"/> that changed <see cref="Title"/> or <see cref="Icon"/>.</summary>
        public event Action<MirrorApplier> HeadChanged;

        /// <summary>
        /// Whether the host showed the view in its last update (a frame element it painted; not <c>display: none</c>, detached
        /// or culled): the guest is told (Embedding-Requirements.md ER8), and its frame callbacks wait while it is not.
        /// </summary>
        public bool Visible => _visible;

        /// <summary>The nested document, built from the guest's batches; null once the view is closed or ended.</summary>
        public Document Document { get; private set; }

        /// <summary>The nested document's view, made with the first batch; null before, and once closed.</summary>
        public DocumentView View { get; private set; }

        /// <summary>The frame element showing the view in the host, once a host frame has resolved to it.</summary>
        public Element Frame { get; private set; }

        /// <summary>The interaction driving the nested document: its frame's (<see cref="DocumentFrames.InteractionOf"/>), once shown.</summary>
        public Interaction Interaction => Frame != null ? _host?.Frames.InteractionOf(Frame) : null;

        public MirrorState State { get; private set; }

        /// <summary>Why the guest ended the view, or why the applier refused what it sent; null while open, or when the host closed it.</summary>
        public string EndReason { get; private set; }

        /// <summary>Raised on the host's thread when the guest floods, hangs, ends or is refused; each once until it clears.</summary>
        public event Action<MirrorApplier, MirrorTrouble> Trouble;

        /// <summary>The batch bytes one <see cref="Apply"/> applies at most (whole batches; at least one).</summary>
        public int MaxBytesPerFrame { get; set; } = 1 << 20;

        /// <summary>Batch bytes waiting that, for <see cref="FloodFrames"/> applies in a row, report <see cref="MirrorTrouble.Flooding"/>.</summary>
        public long FloodBytes { get; set; } = 8 << 20;
        public int FloodFrames { get; set; } = 30;

        /// <summary>
        /// The highest node id a guest may make: one past it is refused (<see cref="MirrorTrouble.Refused"/>) before anything
        /// is allocated for it. A guest's ids are its feed's, which reuses released ids, so they stay under the most nodes
        /// its document held at once.
        /// </summary>
        public int MaxNodes { get; set; } = 1 << 20;

        /// <summary>
        /// The most batch bytes taken and not yet applied: past it the view is refused (<see cref="MirrorTrouble.Refused"/>),
        /// whether the host draws or not (<see cref="Take"/>). Over <see cref="FloodBytes"/>, the soft report, by design.
        /// </summary>
        public long MaxQueuedBytes { get; set; } = 64 << 20;

        /// <summary>How long an event may wait for the guest's answer before <see cref="MirrorTrouble.Hung"/> is reported.</summary>
        public int HangMilliseconds { get; set; } = 5000;

        /// <summary>The time in milliseconds the hang test follows; tests drive their own.</summary>
        public Func<long> Clock { get; set; } = () => Environment.TickCount64;

        /// <summary>Batches waiting, and their bytes.</summary>
        public int QueuedBatches => _queue.Count;
        public long QueuedBytes { get; private set; }

        /// <summary>The last batch applied (its sequence), and how many were.</summary>
        public int LastBatch => _applied;
        public int BatchesApplied { get; private set; }

        /// <summary>Guest control values and states dropped because the person's change was newer.</summary>
        public int DroppedStates { get; private set; }

        /// <summary>Events sent, and the last the guest answered.</summary>
        public int EventsSent => _eventSequence;
        public int EventsAnswered => _acknowledged;

        /// <summary>What the last <see cref="Apply"/> that applied something took.</summary>
        public double LastApplyMilliseconds { get; private set; }

        /// <summary>
        /// Something waits to be applied, a frame message to be sent or an image to be placed: the host should draw a frame.
        /// A hidden view's guest waits for a frame without asking the host for one.
        /// </summary>
        public bool WantsFrame => State == MirrorState.Open
            && (_queue.Count > 0 || _frameWanted && _visible || _calls.Count > 0 || _images.Pending > 0 || _frameResources?.HasRequests == true || FramesWantFrame());

        private bool FramesWantFrame()
        {
            foreach (MirrorApplier frame in _lanes?.Values ?? (IEnumerable<MirrorApplier>)[])
            {
                if (frame.WantsFrame)
                    return true;
            }
            return false;
        }

        /// <summary>The ids the applier maps, the document's own among them.</summary>
        public int KnownNodes => _ids.Count + (Document != null ? 1 : 0) + _texts;
        private int _texts;

        /// <summary>The node the guest's <paramref name="id"/> names here; null for none.</summary>
        public Node NodeOf(int id) => (uint)id < (uint)_nodes.Length ? _nodes[id] : null;

        /// <summary>The guest's id of <paramref name="element"/>; 0 for one the guest did not make.</summary>
        public int IdOf(Element element) => element != null && _ids.TryGetValue(element, out int id) ? id : 0;

        /// <summary>Shows the view in <paramref name="frame"/>, an element of the document <paramref name="host"/> drives (what <see cref="MirrorViews"/> does when a frame resolves to it).</summary>
        internal DocumentView Show(Interaction host, Element frame)
        {
            (_hostInteraction, _host, Frame) = (host, host.View, frame);
            return View;
        }

        private Interaction _hostInteraction;

        // ---- batches ----

        /// <summary>
        /// At the host's frame, before its update: takes what the guest sent and applies whole batches, in order, up to
        /// <see cref="MaxBytesPerFrame"/>; reports a flooding, hung or ended guest. Whether the nested document changed.
        /// </summary>
        /// <remarks>
        /// Never throws for what the guest sent: a batch of another encoding version, a malformed one, or one past the limits
        /// closes the view and reports <see cref="MirrorTrouble.Refused"/>.
        /// </remarks>
        public bool Apply()
        {
            if (State != MirrorState.Open)
                return false;
            if (!Take())
                return true;                                        // refused: the view is gone
            long start = Stopwatch.GetTimestamp();
            bool applied, headChanged;
            try
            {
                (applied, headChanged) = ApplyQueued();
            }
            catch (Exception e) when (State == MirrorState.Open)
            {
                // Whatever a batch makes the engine throw (a reference node that is not a child, a cast, an index) is the
                // guest's: its view is in an unknown state, and closing it is all the host can do. A host's handler that
                // throws after the view stopped is not caught here.
                Refuse(e as MirrorFormatException ?? new MirrorFormatException($"{e.GetType().Name}: {e.Message}"));
                return true;
            }
            if (State != MirrorState.Open)
                return true;
            if (applied)
            {
                LastApplyMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (headChanged)
                    HeadChanged?.Invoke(this);
                if (_locationChanged)
                {
                    _locationChanged = false;
                    UrlChanged?.Invoke(this);
                }
            }
            applied |= _images.TakeArrived();
            foreach (MirrorApplier frame in _lanes?.Values ?? (IEnumerable<MirrorApplier>)[])
                applied |= frame.Apply();
            SendFetches();
            if (_queue.Count == 0 && _channel.PeerClosed)
            {
                End("the guest's end closed");
                return true;
            }
            Watch();
            return applied;
        }

        /// <summary>
        /// Takes what the guest sent into the queue, without applying it: past <see cref="MaxQueuedBytes"/> the view is
        /// refused. <see cref="Apply"/> takes first; a host's pass that does not draw (minimised, suspended) calls this
        /// (<see cref="MirrorViews.Take"/>), so what a guest sends is bounded whether the host draws or not. Whether the view
        /// is still open.
        /// </summary>
        public bool Take()
        {
            if (State != MirrorState.Open)
                return false;
            while (_channel.TryReceive(out byte[] message))
            {
                _queue.Enqueue(message);
                QueuedBytes += message.Length;
                if (QueuedBytes > MaxQueuedBytes)
                {
                    Refuse(new MirrorFormatException($"the guest sent more than {MaxQueuedBytes} B the host has not applied"));
                    return false;
                }
            }
            foreach (MirrorApplier frame in _lanes?.Values ?? (IEnumerable<MirrorApplier>)[])
                frame.Take();
            return true;
        }

        /// <summary>A frame document's resources its host's port asked for, each a <c>Fetch</c> on its lane.</summary>
        private void SendFetches()
        {
            if (_frameResources == null || !_frameResources.HasRequests)
                return;
            _fetches.Clear();
            _frameResources.TakeRequests(_fetches);
            foreach (string url in _fetches)
            {
                _out.Begin(MirrorMessage.Fetch);
                _out.String(url);
                _channel.Send(_out.Message);
            }
        }

        /// <summary>Whole batches applied in order up to <see cref="MaxBytesPerFrame"/>, the view made and listened to: whether any was, and whether the head's title or icon changed.</summary>
        private (bool Applied, bool HeadChanged) ApplyQueued()
        {
            int spent = 0;
            bool applied = false;
            while (_queue.Count > 0 && State == MirrorState.Open)
            {
                byte[] next = _queue.Peek();
                if (applied && spent + next.Length > MaxBytesPerFrame)
                    break;
                _queue.Dequeue();
                QueuedBytes -= next.Length;
                spent += next.Length;
                ApplyMessage(next);
                applied = true;
            }
            if (!applied || State != MirrorState.Open)
                return (applied, false);
            _batchApplied = true;
            if (View == null)
                MakeView();
            Listen();
            return (true, ReadHead());
        }

        /// <summary><see cref="Title"/> and <see cref="Icon"/> from the head as it is now; whether either changed.</summary>
        private bool ReadHead()
        {
            Element title = null, icon = null;
            for (Element head = Document.DocumentElement?.FirstElementChild; head != null; head = head.NextElementSibling)
            {
                if (head.Tag != KnownAtoms.Head)
                    continue;
                // The last of each: HeadOutlet's title follows the host page's, which its script would have removed.
                for (Element e = head.FirstElementChild; e != null; e = e.NextElementSibling)
                {
                    if (e.Tag == KnownAtoms.Title)
                        title = e;
                    else if (e.Tag == KnownAtoms.Link && IsIcon(e.GetAttribute(KnownAtoms.Rel)) && !string.IsNullOrEmpty(e.GetAttribute(KnownAtoms.Href)))
                        icon = e;
                }
                break;
            }
            bool changed = false;
            string text = title == null ? null : title.FirstChild is TextNode { NextSibling: null } only ? only.Data : title.TextContent;
            if (text != _titleText)
            {
                _titleText = text;
                Title = text == null ? null : string.Join(' ', text.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries));
                changed = true;
            }
            string href = icon?.GetAttribute(KnownAtoms.Href);
            string resolved = href == null ? null : Locate(href);
            if (resolved != Icon)
            {
                Icon = resolved;
                changed = true;
            }
            return changed;

            static bool IsIcon(string rel)
            {
                foreach (string token in (rel ?? "").Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.Equals("icon", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }

        private string _iconHref, _iconLocated;

        private string Locate(string href)
        {
            if (href != _iconHref)
                (_iconHref, _iconLocated) = (href, _resources.Locate(href, _location));
            return _iconLocated;
        }

        private void Watch()
        {
            if (QueuedBytes > FloodBytes)
            {
                if (++_floodFrames >= FloodFrames && !_floodReported)
                {
                    _floodReported = true;
                    Trouble?.Invoke(this, MirrorTrouble.Flooding);
                }
            }
            else
                (_floodFrames, _floodReported) = (0, false);
            if (_waitingSince >= 0 && Clock() - _waitingSince > HangMilliseconds)
            {
                if (!_hangReported)
                {
                    _hangReported = true;
                    Trouble?.Invoke(this, MirrorTrouble.Hung);
                }
            }
            else
                _hangReported = false;
        }

        private void ApplyMessage(byte[] message)
        {
            var reader = new MirrorReader(message, out MirrorMessage kind);
            if (kind == MirrorMessage.Close)
            {
                End(reader.String());
                return;
            }
            if (kind != MirrorMessage.Batch)
                throw new MirrorFormatException($"a host does not take {kind} messages");
            _guestVersion = Math.Max(_guestVersion, reader.Version);
            _applied = (int)reader.UInt();
            if ((reader.Byte() & 1) != 0)
                _frameWanted = true;
            BatchesApplied++;
            while (!reader.End)
                ApplyRecord(ref reader);
        }

        private void ApplyRecord(ref MirrorReader reader)
        {
            MirrorOp op = reader.Op();
            switch (op)
            {
                case MirrorOp.DefineName:
                {
                    string name = reader.String();
                    _atoms.Add(Document.Atoms.Intern(name));
                    EventAttribute kind = MirrorNames.Attribute(name, out UiEventType type);
                    _eventNames.Add((kind, type));
                    break;
                }
                case MirrorOp.CreateElement:
                {
                    int id = reader.Id(), name = reader.Id();
                    Element element = Document.CreateElement(Atom(name));
                    Add(id, element);
                    _ids.Add(element, id);
                    break;
                }
                case MirrorOp.CreateText:
                    Add(reader.Id(), Document.CreateText(reader.String()));
                    _texts++;
                    break;
                case MirrorOp.CreateComment:
                    Add(reader.Id(), Document.CreateComment(reader.String()));
                    _texts++;
                    break;
                case MirrorOp.Insert:
                {
                    Node node = Known(reader.Id());
                    var parent = (ParentNode)Known(reader.Id());
                    int before = reader.Id();
                    Node reference = before == 0 ? null : Known(before);
                    if (reference != null && reference.Parent != parent)
                        throw new MirrorFormatException($"a batch inserts before node {before}, which is not a child of the parent");
                    parent.InsertBefore(node, reference);
                    break;
                }
                case MirrorOp.Remove:
                {
                    Node node = Known(reader.Id());
                    node.Parent?.RemoveChild(node);
                    break;
                }
                case MirrorOp.SetAttribute:
                {
                    int id = reader.Id(), name = reader.Id();
                    string value = reader.String();
                    (EventAttribute kind, UiEventType type) = EventName(name);
                    if (kind != EventAttribute.None)
                        SetMask(id, kind, type, true);
                    else
                        ((Element)Known(id)).SetAttribute(Atom(name), value);
                    break;
                }
                case MirrorOp.RemoveAttribute:
                {
                    int id = reader.Id(), name = reader.Id();
                    (EventAttribute kind, UiEventType type) = EventName(name);
                    if (kind != EventAttribute.None)
                        SetMask(id, kind, type, false);
                    else
                        ((Element)Known(id)).RemoveAttribute(Atom(name));
                    break;
                }
                case MirrorOp.SetText:
                    ((TextNode)Known(reader.Id())).Data = reader.String();
                    break;
                case MirrorOp.SetValue:
                {
                    int id = reader.Id();
                    string value = reader.String();
                    if (Newer(id) || ControlOf(id) is not { } control)
                        break;
                    if (control.IsText && _hostInteraction?.InnermostFocused == control.Element)
                        SetKeepingCaret(control, value ?? "");          // the person is at its caret; else the caret goes to the end, as the guest's did
                    else
                        control.Value = value;
                    break;
                }
                case MirrorOp.Check or MirrorOp.Uncheck:
                {
                    int id = reader.Id();
                    if (!Newer(id) && ControlOf(id) is { } control)
                        control.Checked = op == MirrorOp.Check;
                    break;
                }
                case MirrorOp.Select:
                {
                    int id = reader.Id(), anchor = reader.Id(), focus = reader.Id();
                    if (!Newer(id) && ControlOf(id) is { IsText: true } control && (control.Anchor != anchor || control.Focus != focus))
                        control.SelectRange(anchor, focus);
                    break;
                }
                case MirrorOp.ChooseOption:
                {
                    int id = reader.Id(), option = reader.Id();
                    if (!Newer(id) && ControlOf(id) is { Kind: ControlKind.Select } control)
                        control.Choose(option == 0 ? null : (Element)Known(option));
                    break;
                }
                case MirrorOp.Release:
                    Release(reader.Id());
                    break;
                case MirrorOp.Acknowledge:
                    _acknowledged = reader.Id();
                    if (_waitingSince >= 0 && _acknowledged >= _waitingFor)
                        (_waitingFor, _waitingSince) = _acknowledged >= _eventSequence ? (0, -1L) : (_eventSequence, Clock());
                    break;
                case MirrorOp.Focus or MirrorOp.ScrollIntoView:
                    _calls.Add((op, reader.Id(), reader.Byte() != 0));
                    break;
                case MirrorOp.Blur:
                    _calls.Add((op, reader.Id(), false));
                    break;
                case MirrorOp.Measure:
                {
                    int id = reader.Id();
                    if (Known(id) is not Element)
                        throw new MirrorFormatException($"a batch measures node {id}, which is not an element");
                    if (_measured.TryAdd(id, (float.NaN, 0, 0, 0)))
                        _measuredIds.Add(id);
                    _measureNew = true;
                    break;
                }
                case MirrorOp.Location:
                {
                    string url = reader.String(), at = reader.String();
                    if (View == null && at != null && at != _location)
                    {
                        _location = at;                             // resources resolve against it from the view's making on
                        LocationChanged?.Invoke(this);
                    }
                    if (url != Url)
                        (Url, _locationChanged) = (url, true);
                    break;
                }
                case MirrorOp.History:
                    HistoryIndex = reader.Id();
                    break;
                case MirrorOp.Viewport:
                    (_, _) = (reader.Float(), reader.Float());      // a view's viewport is its frame's, laid out here
                    break;
                case MirrorOp.FrameDocument:
                {
                    int id = reader.Id(), lane = reader.Id();
                    string source = reader.String();
                    if (Known(id) is not Element frame)
                        throw new MirrorFormatException($"a batch shows a document in node {id}, which is not an element");
                    FrameAnswered(id, frame, lane, source ?? "");
                    break;
                }
                case MirrorOp.Resource:
                {
                    string url = reader.String();
                    bool loaded = reader.Byte() != 0;
                    byte[] bytes = loaded ? reader.Utf8().ToArray() : null;
                    string error = loaded ? null : reader.String();
                    if (_frameResources == null || url == null)
                        throw new MirrorFormatException("a batch carries a resource outside a frame document's lane");
                    _frameResources.Arrived(url, bytes, error);
                    break;
                }
                default:
                    throw new MirrorFormatException($"a batch holds an unknown record ({(byte)op})");
            }
        }

        private void Add(int id, Node node)
        {
            if (id <= MutationFeed.DocumentId || id > MaxNodes)
                throw new MirrorFormatException(id > MaxNodes ? $"a batch makes node {id}, past the most a view holds ({MaxNodes})" : $"a batch makes node {id}, which no guest makes");
            if (id >= _nodes.Length)
            {
                int size = Math.Max(_nodes.Length * 2, id + 1);
                Array.Resize(ref _nodes, size);
                Array.Resize(ref _masks, size);
                Array.Resize(ref _changed, size);
            }
            if (_nodes[id] != null)
                throw new MirrorFormatException($"a batch makes node {id}, which is in use");
            _nodes[id] = node;
        }

        private Node Known(int id) => NodeOf(id) ?? throw new MirrorFormatException($"a batch names node {id}, which it has not made");

        private int Atom(int name) => (uint)name < (uint)_atoms.Count ? _atoms[name] : throw UndefinedName(name);

        private (EventAttribute Kind, UiEventType Type) EventName(int name) => (uint)name < (uint)_eventNames.Count ? _eventNames[name] : throw UndefinedName(name);

        private static MirrorFormatException UndefinedName(int name) => new MirrorFormatException($"a batch uses name {name}, which it has not defined");

        private void Release(int id)
        {
            Node node = Known(id);
            if (node is Element element)
                _ids.Remove(element);
            else
                _texts--;
            _nodes[id] = null;
            _masks[id] = default;
            _changed[id] = 0;
            if (_measured.Remove(id))
                _measuredIds.Remove(id);
            if (_guestFrames != null && _guestFrames.Remove(id, out GuestFrame gone))
                CloseLane(gone.Lane);
        }

        // ---- frames (Mirror-Plan.md N10) ----

        /// <summary>
        /// The nested view's resolver: what the guest's frame element shows for <paramref name="source"/>, which the guest
        /// says. Until it answers the frame keeps what it shows (nothing at first); the answer navigates the frame to it.
        /// </summary>
        private DocumentView ResolveFrame(Element frame, string source)
        {
            if (State != MirrorState.Open || _guestVersion < 6 || IdOf(frame) is not (var id and > 0))
                return null;
            _guestFrames ??= new Dictionary<int, GuestFrame>();
            if (!_guestFrames.TryGetValue(id, out GuestFrame state))
                _guestFrames.Add(id, state = new GuestFrame());
            if (state.Answered != source && state.Asked != source)
            {
                _out.Begin(MirrorMessage.ResolveFrame);
                _out.UInt(id);
                _out.String(source);
                _channel.Send(_out.Message);
            }
            state.Asked = source;
            return LaneView(state.Lane, frame);
        }

        /// <summary>Lane <paramref name="lane"/>'s view, shown in <paramref name="frame"/>; null for none, one not made yet, or one stopped.</summary>
        private DocumentView LaneView(int lane, Element frame)
        {
            if (lane == 0 || _lanes == null || !_lanes.TryGetValue(lane, out MirrorApplier applier) || applier.State != MirrorState.Open || Interaction is not { } interaction)
                return null;
            return applier.Show(interaction, frame);
        }

        /// <summary>The guest answered: frame <paramref name="id"/> shows lane <paramref name="lane"/> for <paramref name="source"/>.</summary>
        private void FrameAnswered(int id, Element frame, int lane, string source)
        {
            _guestFrames ??= new Dictionary<int, GuestFrame>();
            if (!_guestFrames.TryGetValue(id, out GuestFrame state))
                _guestFrames.Add(id, state = new GuestFrame());
            int old = state.Lane;
            if (lane != old)
            {
                if (lane != 0 && _lanes?.ContainsKey(lane) == true)
                    throw new MirrorFormatException($"a batch shows lane {lane} in node {id}, which another frame shows");
                if (lane != 0)
                    (_lanes ??= new Dictionary<int, MirrorApplier>()).Add(lane, new MirrorApplier(_channel.Lane(lane), this, new MirrorFrameResources()));
                CloseLane(old);
            }
            (state.Lane, state.Answered) = (lane, source);
            if (lane != old && state.Asked == source)
                View?.Frames.Navigate(frame, source);
        }

        /// <summary>Lane <paramref name="lane"/>'s view closed quietly, its frame left to whoever shows next.</summary>
        private void CloseLane(int lane)
        {
            if (lane == 0 || _lanes == null || !_lanes.Remove(lane, out MirrorApplier applier))
                return;
            applier.Frame = null;
            applier.Close("the guest's frame shows another document");
        }

        private FormControl ControlOf(int id) => FormControl.Of((Element)Known(id));

        /// <summary>The person changed the control in an event the guest has not answered yet: its value here is newer than the guest's.</summary>
        private bool Newer(int id)
        {
            if ((uint)id >= (uint)_changed.Length || _changed[id] <= _acknowledged)
                return false;
            DroppedStates++;
            return true;
        }

        private void SetMask(int id, EventAttribute kind, UiEventType type, bool on)
        {
            Node node = Known(id);
            uint bit = 1u << (int)type;
            ref Masks masks = ref _masks[id];
            ref uint mask = ref kind == EventAttribute.Listen ? ref masks.Listen : ref kind == EventAttribute.PreventDefault ? ref masks.Prevent : ref masks.Stop;
            mask = on ? mask | bit : mask & ~bit;
            if (_markAtoms != null && node is Element element)
            {
                if (on)
                    element.SetAttribute(MarkAtom(kind, type), "");
                else
                    element.RemoveAttribute(MarkAtom(kind, type));
            }
        }

        private int[] _markAtoms;                                               // by kind and type, once marking: the attribute's atom

        /// <summary>
        /// From now on the nested document carries what its elements listen to as attributes too, one per mark (<c>on…</c>,
        /// <c>__internal_preventDefault_on…</c>, <c>__internal_stopPropagation_on…</c>, the pointer's names for the mouse's),
        /// the marks held so far written at once: for a web mirror of the view, whose viewers send only what the document
        /// listens to (Web-Mirror-Plan.md WM5). Before, the marks are the applier's alone.
        /// </summary>
        public void MarkEvents()
        {
            if (_markAtoms != null || Document == null)
                return;
            _markAtoms = new int[3 * ((int)UiEventType.LostPointerCapture + 1)];
            Array.Fill(_markAtoms, AtomTable.None);
            for (int id = 0; id < _nodes.Length; id++)
            {
                if (_nodes[id] is not Element element)
                    continue;
                Masks masks = _masks[id];
                for (int type = 0; type <= (int)UiEventType.LostPointerCapture; type++)
                {
                    uint bit = 1u << type;
                    if ((masks.Listen & bit) != 0)
                        element.SetAttribute(MarkAtom(EventAttribute.Listen, (UiEventType)type), "");
                    if ((masks.Prevent & bit) != 0)
                        element.SetAttribute(MarkAtom(EventAttribute.PreventDefault, (UiEventType)type), "");
                    if ((masks.Stop & bit) != 0)
                        element.SetAttribute(MarkAtom(EventAttribute.StopPropagation, (UiEventType)type), "");
                }
            }
        }

        private int MarkAtom(EventAttribute kind, UiEventType type)
        {
            ref int atom = ref _markAtoms[((int)kind - 1) * ((int)UiEventType.LostPointerCapture + 1) + (int)type];
            if (atom == AtomTable.None)
            {
                string name = "on" + System.Text.Encoding.UTF8.GetString(MirrorNames.Event(type));
                atom = Document.Atoms.Intern(kind switch
                {
                    EventAttribute.PreventDefault => "__internal_preventDefault_" + name,
                    EventAttribute.StopPropagation => "__internal_stopPropagation_" + name,
                    _ => name,
                });
            }
            return atom;
        }

        /// <summary>
        /// A text control's value from the guest with the caret and selection kept in the text around the change: positions
        /// before the change stay, those after it move with the text after it, those inside go to its end.
        /// </summary>
        internal static void SetKeepingCaret(FormControl control, string value)
        {
            string old = control.Value;
            if (old == value)
                return;
            int anchor = control.Anchor, focus = control.Focus;
            int prefix = 0, limit = Math.Min(old.Length, value.Length);
            while (prefix < limit && old[prefix] == value[prefix])
                prefix++;
            int suffix = 0;
            while (suffix < limit - prefix && old[old.Length - 1 - suffix] == value[value.Length - 1 - suffix])
                suffix++;
            control.Value = value;
            control.SelectRange(Map(anchor), Map(focus));

            int Map(int position) => position <= prefix ? position
                : position >= old.Length - suffix ? value.Length - (old.Length - position)
                : value.Length - suffix;
        }

        /// <summary>
        /// The nested document's view, made once the first batch has given it its head: its sheets followed as the guest
        /// changes them (<see cref="DocumentSheets"/>), linked ones read through the host's port relative to the view's location.
        /// </summary>
        private void MakeView()
        {
            // Over no element: every image is met by layout, decoded off the host's thread and placed at an Apply (TakeArrived).
            _images.LoadAsync(new Document(Document.Atoms), _location, _resources, _diagnostics, follow: true).GetAwaiter().GetResult();
            var sheets = new DocumentSheets(Document, _location, "(view)", _resources, _diagnostics);
            // Its own @font-face faces, read as a framed document's are (Hosting-Model-Plan.md HM7); a face in a sheet the guest adds later is not (Tech-Debt S99).
            ITextPort text = _text.ForDocument(sheets.List, _location, _resources, _diagnostics);
            View = new DocumentView(Document, new StyleEngine(Document.Atoms, sheets.List, 300, 150, _diagnostics), new LayoutEngine(text, _diagnostics) { Images = _images }) { Sheets = sheets };
            View.Frames.Resolver = ResolveFrame;
            if (Frame != null)
                _host?.Frames.Close(Frame);                          // shown before it had a view: resolved again at the next update
        }

        // ---- events back ----

        /// <summary>Listens, capturing at the nested document's root, to every event the engine raises.</summary>
        private void Listen()
        {
            Element root = Document.DocumentElement;
            if (root == _root)
                return;
            for (int type = 0; type <= (int)UiEventType.LostPointerCapture; type++)
            {
                _root?.RemoveEventListener((UiEventType)type, _onEvent, capture: true);
                root?.AddEventListener((UiEventType)type, _onEvent, capture: true);
            }
            _root = root;
        }

        /// <summary>
        /// Blazor's event delegation, the host's half: from the target out (the target alone for an event that does not
        /// bubble), each guest element's flags prevent the default or end the walk; if any element on the walk listens, the
        /// event goes to the guest, with its target's control state. A control's input and change always go, so the guest's
        /// control holds what the person typed or chose even where nothing listens (a <c>@bind</c> on change, between changes).
        /// </summary>
        private void OnEvent(UiEventArgs e)
        {
            if (State != MirrorState.Open || e.Phase == EventPhase.Bubbling)
                return;
            uint bit = 1u << (int)e.Type;
            bool listened = false;
            // A view's links are its router's, not the frame's (Tech-Debt S97); a frame document's are its frame's, followed
            // through the guest's resolver (Mirror-Plan.md N10).
            if (_frameResources == null && e.Type == UiEventType.Click && LinkOf(e.Target) is { } link && !link.GetAttribute(KnownAtoms.Href).StartsWith('#'))
                e.PreventDefault();
            for (Element element = e.Target; element != null; element = e.Bubbles ? element.Parent as Element : null)
            {
                if (!_ids.TryGetValue(element, out int id))
                    continue;
                Masks masks = _masks[id];
                listened |= (masks.Listen & bit) != 0;
                if ((masks.Prevent & bit) != 0)
                    e.PreventDefault();
                if ((masks.Stop & bit) != 0)
                    break;
            }
            // A control's change goes back though nothing listens, so the guest's control holds what the person did.
            listened |= e.Type is UiEventType.Input or UiEventType.Change;
            if (listened && _ids.TryGetValue(e.Target, out int target))
                Send(e, target);
        }

        private static Element LinkOf(Element element)
        {
            while (element != null && !element.IsLink)
                element = element.Parent as Element;
            return element;
        }

        private void Send(UiEventArgs e, int target)
        {
            int sequence = ++_eventSequence;
            _out.Begin(MirrorMessage.Events);
            _out.UInt(_applied);
            _out.Op(MirrorOp.Event);
            _out.UInt(sequence);
            _out.UInt(target);
            _out.Utf8(MirrorNames.Event(e.Type));
            _out.Float((float)e.X);
            _out.Float((float)e.Y);
            for (int i = 0; i < 4; i++)
                _out.Float(0);                                      // the guest's layout is this nested document's: no box to map by
            _out.Int(e.Button);
            _out.Utf8(MirrorNames.Key(e.Key));
            _out.UInt(e.Text);
            _out.UInt(MirrorNames.Modifiers(e.Modifiers));
            _out.Int(e.DeltaX);
            _out.Int(e.DeltaY);
            _out.Byte(e.Touch ? (byte)1 : (byte)0);
            FormControl control = e.Target.Control;
            bool change = e.Type is UiEventType.Input or UiEventType.Change;
            if (control == null)
                _out.Byte(0);
            else if (control.IsText)
            {
                _out.Byte(1);
                _out.String(control.Value);
                _out.UInt(control.Anchor);
                _out.UInt(control.Focus);
            }
            else if (control.Kind is ControlKind.Checkbox or ControlKind.Radio)
            {
                _out.Byte(2);
                _out.Byte(control.Checked ? (byte)1 : (byte)0);
                change |= e.Type == UiEventType.Click;
            }
            else if (control.Kind == ControlKind.Select)
            {
                _out.Byte(3);
                _out.UInt(IdOf(control.SelectedOption));
            }
            else
                _out.Byte(0);
            if (change && control != null)
                _changed[target] = sequence;
            _channel.Send(_out.Message);
            if (_waitingSince < 0)
                (_waitingFor, _waitingSince) = (sequence, Clock());
        }

        /// <summary>
        /// The host's frame now names <paramref name="source"/> (its <c>src</c>, under the view), resolved against
        /// <see cref="Location"/>: unless the guest is there (or, before it said where it is, starts there), it is asked to
        /// navigate (<see cref="MirrorMessage.Navigate"/>), as a frame's document follows its source.
        /// </summary>
        public void Follow(string source)
        {
            if (State != MirrorState.Open || string.IsNullOrEmpty(source) || _location == null
                || !System.Uri.TryCreate(new System.Uri(_location), source, out System.Uri resolved))
                return;
            string url = resolved.AbsoluteUri;
            if (url == (Url ?? _requested))
                return;
            _requested = url;
            _out.Begin(MirrorMessage.Navigate);
            _out.String(url);
            _channel.Send(_out.Message);
        }

        // ---- frames ----

        /// <summary>
        /// After the host's update: the guest's calls that need the nested document laid out (focus, blur, scrolling into
        /// view) are made, and the guest is told a frame was shown (its frame callbacks wait for it) with the viewport and
        /// the rects it asked for (ER14), when a batch was applied, it asked for a frame, or what it measures moved. Nothing
        /// when nothing changed. A view the host did not paint is hidden (ER8): the guest is told once, and hears of frames
        /// again when it is shown.
        /// </summary>
        public void Shown()
        {
            if (State != MirrorState.Open || View == null)
                return;
            _visible = IsPainted();
            SendFetches();
            foreach (MirrorApplier frame in _lanes?.Values ?? (IEnumerable<MirrorApplier>)[])
                frame.Shown();
            if (!_visible)
            {
                // Hidden (ER8): its edits are applied, but no frame is shown; the guest hears only that it is hidden, once.
                if (_visibleSent)
                {
                    _out.Begin(MirrorMessage.Frame);
                    _out.UInt(_applied);
                    _out.Float(_sentWidth < 0 ? 0 : _sentWidth);
                    _out.Float(_sentHeight < 0 ? 0 : _sentHeight);
                    _out.Float(_sentScale);
                    _out.Byte(0);
                    _channel.Send(_out.Message);
                    _visibleSent = false;
                }
                return;
            }
            if (_calls.Count > 0 && Interaction is { } interaction)
            {
                foreach ((MirrorOp op, int id, bool flag) in _calls)
                {
                    if (NodeOf(id) is not Element element)
                        continue;
                    if (op == MirrorOp.Focus)
                        interaction.RequestFocus(element, preventScroll: flag);
                    else if (op == MirrorOp.Blur)
                        interaction.Blur(element);
                    else
                        interaction.ScrollIntoView(element, flag);
                }
                _calls.Clear();
            }
            float scale = View.DeviceScale, width = View.Layout.ViewportWidth / (float)LayoutUnits.PerPixel / scale, height = View.Layout.ViewportHeight / (float)LayoutUnits.PerPixel / scale;
            bool moved = View.List.Painted != _painted || _measureNew;
            if (!_frameWanted && !_batchApplied && !moved && width == _sentWidth && height == _sentHeight && scale == _sentScale && _visibleSent)
                return;
            _out.Begin(MirrorMessage.Frame);
            _out.UInt(_applied);
            _out.Float(width);
            _out.Float(height);
            _out.Float(scale);
            _out.Byte(1);
            if (moved)
            {
                foreach (int id in _measuredIds)
                {
                    if (NodeOf(id) is not Element element)
                        continue;
                    View.TryGetBoundingClientRect(element, out (float X, float Y, float Width, float Height) rect);
                    if (_measured[id] == rect)
                        continue;
                    _measured[id] = rect;
                    _out.Op(MirrorOp.Rect);
                    _out.UInt(id);
                    _out.Float(rect.X);
                    _out.Float(rect.Y);
                    _out.Float(rect.Width);
                    _out.Float(rect.Height);
                }
            }
            _channel.Send(_out.Message);
            (_painted, _measureNew, _frameWanted, _batchApplied, _sentWidth, _sentHeight, _sentScale, _visibleSent) = (View.List.Painted, false, false, false, width, height, scale, true);
        }

        /// <summary>Whether the host's last update painted the frame element showing the view.</summary>
        private bool IsPainted()
        {
            if (Frame == null || _host == null || _parent is { _visible: false })
                return false;
            foreach (DisplayFrame frame in _host.List.Frames)
            {
                if (frame.Element == Frame)
                    return true;
            }
            return false;
        }

        // ---- lifecycle ----

        /// <summary>
        /// Closes the view from the host's side: the guest is told, the channel closes, and the nested document, its view and
        /// the ids are dropped; the frame shows nothing from its next update. The host's other elements and focus are kept,
        /// but a focus inside the view, which leaves with it.
        /// </summary>
        public void Close(string reason = "the host closed the view")
        {
            if (State != MirrorState.Open)
                return;
            _out.Begin(MirrorMessage.Close);
            _out.String(reason);
            _channel.Send(_out.Message);
            Drop(MirrorState.Closed);
        }

        /// <summary>What the guest sent is not taken: the view closed with the reason, which the guest is told, and reported.</summary>
        private void Refuse(MirrorFormatException why)
        {
            Close("a batch was refused: " + why.Message);
            EndReason = "a batch was refused: " + why.Message;
            Trouble?.Invoke(this, MirrorTrouble.Refused);
        }

        private void End(string reason)
        {
            EndReason = reason;
            Drop(MirrorState.Ended);
            Trouble?.Invoke(this, MirrorTrouble.Ended);
        }

        private void Drop(MirrorState state)
        {
            State = state;
            foreach (MirrorApplier frame in _lanes?.Values ?? (IEnumerable<MirrorApplier>)[])
                frame.Close("the view closed");
            _lanes?.Clear();
            _guestFrames?.Clear();
            _frameResources?.Close();
            _channel.Close();
            if (Frame != null && _hostInteraction is { } host && host.Focused == Frame)
                host.Blur(Frame);
            if (Frame != null)
                _host?.Frames.Close(Frame);
            for (int type = 0; _root != null && type <= (int)UiEventType.LostPointerCapture; type++)
                _root.RemoveEventListener((UiEventType)type, _onEvent, capture: true);
            _queue.Clear();
            QueuedBytes = 0;
            _ids.Clear();
            _measured.Clear();
            _measuredIds.Clear();
            _calls.Clear();
            Array.Clear(_nodes);
            Array.Clear(_masks);
            (_root, View, Document, _texts) = (null, null, null, 0);
        }

        public void Dispose() => Close();
    }
}
