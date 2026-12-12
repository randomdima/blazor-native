using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// One end of a mirror's transport within one process (Mirror-Plan.md N5, Embedding-Requirements.md ER19): messages
    /// cross as copies of their bytes through the BCL's queues, so the two ends may live in different load contexts and
    /// hold nothing of each other's types.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An empty message marks its sender's end closed (<see cref="Close"/>; a guest's runner closes for a guest that ended
    /// without closing its view, saying how it ended, <see cref="MirrorGuest.Close(MirrorChannel, string)"/>): the receiver
    /// sees <see cref="PeerClosed"/> once it has read what came before, and nothing sent after it. Each end is used
    /// from one thread; the two ends may be on two.
    /// </para>
    /// <para>
    /// An end carries lanes (Mirror-Plan.md N10): lane 0 is the end itself, each further lane a frame document's mirror,
    /// its messages wrapped in a <see cref="MirrorMessage.Lane"/> message of the end. The end's <see cref="TryReceive"/>
    /// returns lane 0's messages and puts each lane's into that lane's queue, so a lane receives what its end has read; the
    /// end's owner reads it to the end before its lanes read. Lanes are numbered by the guest; what comes for a lane this
    /// side closed is dropped.
    /// </para>
    /// </remarks>
    public sealed class MirrorChannel
    {
        private static readonly byte[] End = [];
        private readonly ConcurrentQueue<byte[]> _inbox, _outbox;
        private readonly ManualResetEventSlim _arrived, _peerArrived;

        // A lane's end, and its number; null and 0 for an end itself.
        private readonly MirrorChannel _root;
        private readonly int _lane;
        private readonly Queue<byte[]> _laneInbox;

        // An end's lanes: their queues, the lanes this side closed, and the writer wrapping lanes' messages.
        private Dictionary<int, Queue<byte[]>> _lanes;
        private HashSet<int> _closedLanes;
        private MirrorWriter _wrap;

        /// <summary>An end over the BCL objects another end's <see cref="Parts"/> gave: the way across a load context.</summary>
        public MirrorChannel(ConcurrentQueue<byte[]> inbox, ConcurrentQueue<byte[]> outbox, ManualResetEventSlim arrived, ManualResetEventSlim peerArrived)
            => (_inbox, _outbox, _arrived, _peerArrived) = (inbox, outbox, arrived, peerArrived);

        private MirrorChannel(MirrorChannel root, int lane, Queue<byte[]> inbox) => (_root, _lane, _laneInbox) = (root, lane, inbox);

        /// <summary>
        /// Lane <paramref name="lane"/> (1 or more) of this end, or of the end this lane is of: its messages cross wrapped in
        /// the end's. Made once per lane and side; a lane closed (<see cref="Close"/>) is not made again.
        /// </summary>
        internal MirrorChannel Lane(int lane)
        {
            if (_root != null)
                return _root.Lane(lane);
            if (lane <= 0)
                throw new ArgumentOutOfRangeException(nameof(lane), "lane 0 is the end itself");
            _lanes ??= new Dictionary<int, Queue<byte[]>>();
            if (!_lanes.TryGetValue(lane, out Queue<byte[]> inbox))
                _lanes.Add(lane, inbox = new Queue<byte[]>());
            return new MirrorChannel(this, lane, inbox);
        }

        /// <summary>The number of this lane; 0 for an end itself.</summary>
        internal int LaneNumber => _lane;

        /// <summary>A lane's message for the lane's queue, or false for a message of the end itself (or one too malformed to be a lane's, which the end's reader refuses).</summary>
        private bool Route(byte[] message)
        {
            if (message.Length < MirrorEncoding.HeaderLength || message[6] != (byte)MirrorMessage.Lane)
                return false;
            int lane;
            ReadOnlySpan<byte> inner;
            try
            {
                var reader = new MirrorReader(message, out MirrorMessage kind);
                if (kind != MirrorMessage.Lane || (lane = reader.Id()) == 0)
                    return false;
                inner = reader.Rest;
            }
            catch (MirrorFormatException)
            {
                return false;
            }
            if (_closedLanes?.Contains(lane) == true)
                return true;
            _lanes ??= new Dictionary<int, Queue<byte[]>>();
            if (!_lanes.TryGetValue(lane, out Queue<byte[]> queue))
                _lanes.Add(lane, queue = new Queue<byte[]>());
            queue.Enqueue(inner.IsEmpty ? End : inner.ToArray());
            return true;
        }

        /// <summary>Two connected ends.</summary>
        public static (MirrorChannel Host, MirrorChannel Guest) CreatePair()
        {
            ConcurrentQueue<byte[]> toHost = new ConcurrentQueue<byte[]>(), toGuest = new ConcurrentQueue<byte[]>();
            ManualResetEventSlim hostArrived = new ManualResetEventSlim(), guestArrived = new ManualResetEventSlim();
            return (new MirrorChannel(toHost, toGuest, hostArrived, guestArrived), new MirrorChannel(toGuest, toHost, guestArrived, hostArrived));
        }

        /// <summary>The other end's parts, for an end made in another load context (<see cref="MirrorChannel(ConcurrentQueue{byte[]}, ConcurrentQueue{byte[]}, ManualResetEventSlim, ManualResetEventSlim)"/>).</summary>
        public (ConcurrentQueue<byte[]> Inbox, ConcurrentQueue<byte[]> Outbox, ManualResetEventSlim Arrived, ManualResetEventSlim PeerArrived) PeerParts
            => _root == null ? (_outbox, _inbox, _peerArrived, _arrived) : throw new InvalidOperationException("a lane crosses within its end");

        /// <summary>Messages and bytes sent and received by this end.</summary>
        public int Sent { get; private set; }
        public int Received { get; private set; }
        public long SentBytes { get; private set; }
        public long ReceivedBytes { get; private set; }

        /// <summary>This end was closed: it sends nothing more. A lane is closed with its end too.</summary>
        public bool Closed
        {
            get => _closed || _root?.Closed == true;
            private set => _closed = value;
        }

        private bool _closed;

        /// <summary>The other end closed, and everything it sent before has been received; for a lane, the other side's lane or end.</summary>
        public bool PeerClosed { get; private set; }

        /// <summary>Sends a copy of <paramref name="message"/>; nothing once closed.</summary>
        public void Send(ReadOnlySpan<byte> message)
        {
            if (Closed)
                return;
            if (message.IsEmpty)
                throw new ArgumentException("a mirror message is never empty", nameof(message));
            if (_root != null)
                _root.SendLane(_lane, message);
            else
            {
                _outbox.Enqueue(message.ToArray());
                _peerArrived.Set();
            }
            Sent++;
            SentBytes += message.Length;
        }

        /// <summary><paramref name="message"/> of lane <paramref name="lane"/>, wrapped; empty closes the lane.</summary>
        private void SendLane(int lane, ReadOnlySpan<byte> message)
        {
            if (Closed)
                return;
            _wrap ??= new MirrorWriter();
            _wrap.Begin(MirrorMessage.Lane);
            _wrap.UInt(lane);
            _wrap.Raw(message);
            _outbox.Enqueue(_wrap.Message.ToArray());
            _peerArrived.Set();
        }

        /// <summary>The next message received, if any: for an end, its own, each lane's message read on the way put in the lane's queue.</summary>
        public bool TryReceive(out byte[] message)
        {
            if (_root != null)
                return TryReceiveLane(out message);
            while (!PeerClosed && _inbox.TryDequeue(out message))
            {
                if (message.Length == 0)
                {
                    PeerClosed = true;
                    break;
                }
                if (Route(message))
                    continue;
                Received++;
                ReceivedBytes += message.Length;
                return true;
            }
            message = null;
            return false;
        }

        private bool TryReceiveLane(out byte[] message)
        {
            if (!PeerClosed && _laneInbox.TryDequeue(out message))
            {
                if (message.Length > 0)
                {
                    Received++;
                    ReceivedBytes += message.Length;
                    return true;
                }
                PeerClosed = true;
            }
            else if (_root.PeerClosed)
                PeerClosed = true;
            message = null;
            return false;
        }

        /// <summary>
        /// Waits up to <paramref name="milliseconds"/> (<see cref="Timeout.Infinite"/>: until something comes) for a message,
        /// the peer's close or a <see cref="Wake"/>; whether one may have come.
        /// </summary>
        /// <remarks>
        /// A wake that lands as the wait ends may be reset with it, so whatever it announced must be queued before it is
        /// raised: the caller then handles its queues after the wait, and finds it there.
        /// </remarks>
        public bool Wait(int milliseconds)
        {
            if (_root != null)
                return _root.Wait(milliseconds);
            bool arrived = _arrived.Wait(milliseconds);
            _arrived.Reset();
            return arrived || !_inbox.IsEmpty;
        }

        /// <summary>Ends this end's <see cref="Wait"/> at once, or the next one; from any thread (work queued for its loop by another).</summary>
        public void Wake() => (_root ?? this)._arrived.Set();

        /// <summary>
        /// Calls <paramref name="arrived"/> on a pool thread each time a message or the peer's close arrives at this end, until
        /// the returned registration is disposed: how a host's loop, which waits on its platform and not on this end, is
        /// woken for a guest's batch (Mirror-Plan.md N6). The end's <see cref="Wait"/> is not to be used meanwhile.
        /// </summary>
        public IDisposable OnArrival(Action arrived)
        {
            ArgumentNullException.ThrowIfNull(arrived);
            return new Arrival(_root ?? this, arrived);
        }

        private sealed class Arrival : IDisposable
        {
            private readonly RegisteredWaitHandle _registered;

            public Arrival(MirrorChannel channel, Action arrived)
            {
                ManualResetEventSlim signal = channel._arrived;
                // Reset before the call: a message sent after it sets the event again and calls again, so none is missed.
                _registered = ThreadPool.RegisterWaitForSingleObject(signal.WaitHandle, (_, _) =>
                {
                    signal.Reset();
                    arrived();
                }, null, Timeout.Infinite, executeOnlyOnce: false);
            }

            public void Dispose() => _registered.Unregister(null);
        }

        /// <summary>Closes this end, or lane: the peer sees <see cref="PeerClosed"/> after what was sent before.</summary>
        public void Close()
        {
            if (Closed)
                return;
            if (_root != null)
            {
                _root.SendLane(_lane, []);
                Closed = true;
                _root._lanes?.Remove(_lane);
                (_root._closedLanes ??= new HashSet<int>()).Add(_lane);
                return;
            }
            Closed = true;
            _outbox.Enqueue(End);
            _peerArrived.Set();
        }
    }
}
