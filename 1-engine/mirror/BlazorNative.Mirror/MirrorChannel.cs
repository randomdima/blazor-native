using System;
using System.Collections.Concurrent;
using System.Threading;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// One end of a mirror's transport within one process (Mirror-Plan.md N5, Embedding-Requirements.md ER19): messages
    /// cross as copies of their bytes through the BCL's queues, so the two ends may live in different load contexts and
    /// hold nothing of each other's types.
    /// </summary>
    /// <remarks>
    /// An empty message marks its sender's end closed (<see cref="Close"/>; a guest's runner closes for a guest that ended
    /// without closing its view, saying how it ended, <see cref="MirrorGuest.Close(MirrorChannel, string)"/>): the receiver
    /// sees <see cref="PeerClosed"/> once it has read what came before, and nothing sent after it. Each end is used
    /// from one thread; the two ends may be on two.
    /// </remarks>
    public sealed class MirrorChannel
    {
        private static readonly byte[] End = [];
        private readonly ConcurrentQueue<byte[]> _inbox, _outbox;
        private readonly ManualResetEventSlim _arrived, _peerArrived;

        /// <summary>An end over the BCL objects another end's <see cref="Parts"/> gave: the way across a load context.</summary>
        public MirrorChannel(ConcurrentQueue<byte[]> inbox, ConcurrentQueue<byte[]> outbox, ManualResetEventSlim arrived, ManualResetEventSlim peerArrived)
            => (_inbox, _outbox, _arrived, _peerArrived) = (inbox, outbox, arrived, peerArrived);

        /// <summary>Two connected ends.</summary>
        public static (MirrorChannel Host, MirrorChannel Guest) CreatePair()
        {
            ConcurrentQueue<byte[]> toHost = new ConcurrentQueue<byte[]>(), toGuest = new ConcurrentQueue<byte[]>();
            ManualResetEventSlim hostArrived = new ManualResetEventSlim(), guestArrived = new ManualResetEventSlim();
            return (new MirrorChannel(toHost, toGuest, hostArrived, guestArrived), new MirrorChannel(toGuest, toHost, guestArrived, hostArrived));
        }

        /// <summary>The other end's parts, for an end made in another load context (<see cref="MirrorChannel(ConcurrentQueue{byte[]}, ConcurrentQueue{byte[]}, ManualResetEventSlim, ManualResetEventSlim)"/>).</summary>
        public (ConcurrentQueue<byte[]> Inbox, ConcurrentQueue<byte[]> Outbox, ManualResetEventSlim Arrived, ManualResetEventSlim PeerArrived) PeerParts
            => (_outbox, _inbox, _peerArrived, _arrived);

        /// <summary>Messages and bytes sent and received by this end.</summary>
        public int Sent { get; private set; }
        public int Received { get; private set; }
        public long SentBytes { get; private set; }
        public long ReceivedBytes { get; private set; }

        /// <summary>This end was closed: it sends nothing more.</summary>
        public bool Closed { get; private set; }

        /// <summary>The other end closed, and everything it sent before has been received.</summary>
        public bool PeerClosed { get; private set; }

        /// <summary>Sends a copy of <paramref name="message"/>; nothing once closed.</summary>
        public void Send(ReadOnlySpan<byte> message)
        {
            if (Closed)
                return;
            if (message.IsEmpty)
                throw new ArgumentException("a mirror message is never empty", nameof(message));
            _outbox.Enqueue(message.ToArray());
            Sent++;
            SentBytes += message.Length;
            _peerArrived.Set();
        }

        /// <summary>The next message received, if any.</summary>
        public bool TryReceive(out byte[] message)
        {
            if (!PeerClosed && _inbox.TryDequeue(out message))
            {
                if (message.Length > 0)
                {
                    Received++;
                    ReceivedBytes += message.Length;
                    return true;
                }
                PeerClosed = true;
            }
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
            bool arrived = _arrived.Wait(milliseconds);
            _arrived.Reset();
            return arrived || !_inbox.IsEmpty;
        }

        /// <summary>Ends this end's <see cref="Wait"/> at once, or the next one; from any thread (work queued for its loop by another).</summary>
        public void Wake() => _arrived.Set();

        /// <summary>
        /// Calls <paramref name="arrived"/> on a pool thread each time a message or the peer's close arrives at this end, until
        /// the returned registration is disposed: how a host's loop, which waits on its platform and not on this end, is
        /// woken for a guest's batch (Mirror-Plan.md N6). The end's <see cref="Wait"/> is not to be used meanwhile.
        /// </summary>
        public IDisposable OnArrival(Action arrived)
        {
            ArgumentNullException.ThrowIfNull(arrived);
            return new Arrival(this, arrived);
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

        /// <summary>Closes this end: the peer sees <see cref="PeerClosed"/> after what was sent before.</summary>
        public void Close()
        {
            if (Closed)
                return;
            Closed = true;
            _outbox.Enqueue(End);
            _peerArrived.Set();
        }
    }
}
