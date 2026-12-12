using System;
using System.Buffers.Binary;
using System.Text;

namespace BlazorNative.Mirror
{
    /// <summary>What a mirror message carries: its header's kind (<see cref="MirrorEncoding"/>).</summary>
    public enum MirrorMessage : byte
    {
        /// <summary>Guest to host: the guest document's changes since the last batch, one settled state, and its calls for the host.</summary>
        Batch = 1,

        /// <summary>Host to guest: events the nested document dispatched where the guest listens, with their targets' control state.</summary>
        Events = 2,

        /// <summary>Host to guest: a frame was shown with the batches applied so far; the viewport and the rects the guest asked for.</summary>
        Frame = 3,

        /// <summary>Either way: the view is closed, with a reason.</summary>
        Close = 4,

        /// <summary>
        /// Host to guest, since version 3: the frame's source changed to a URL under the view; the guest navigates there.
        /// A browser viewer of a window's document sends it for its Back and Forward (Web-Mirror-Plan.md WM3).
        /// </summary>
        Navigate = 5,

        /// <summary>
        /// Either way, since version 6: a message of a lane (Mirror-Plan.md N10), wrapped: the lane's number, then the lane's
        /// message whole, header included; nothing after the number closes the lane.
        /// </summary>
        Lane = 6,

        /// <summary>Host to guest, since version 6: which document a frame of the guest's shows for a source (its id, the source); answered by a <c>FrameDocument</c> record.</summary>
        ResolveFrame = 7,

        /// <summary>Host to guest, since version 6, on a frame document's lane: a resource's bytes asked for by URL; answered by a <c>Resource</c> record.</summary>
        Fetch = 8,
    }

    /// <summary>A record's operation within a message; its fields follow in the order the encoding's summary gives.</summary>
    internal enum MirrorOp : byte
    {
        // Batch: the feed's records (Mutation's kinds) and the names they use.
        DefineName = 1,
        CreateElement,
        CreateText,
        CreateComment,
        Insert,
        Remove,
        SetAttribute,
        RemoveAttribute,
        SetText,
        SetValue,
        Check,
        Uncheck,
        Select,
        ChooseOption,
        Release,

        // Batch: what the guest did besides its document.
        Acknowledge = 32,
        Focus,
        Blur,
        ScrollIntoView,
        Measure,
        Location,
        History,
        Viewport,
        FrameDocument,
        Resource,

        // Events and Frame.
        Event = 64,
        Rect,
    }

    /// <summary>
    /// The mirror's encoding (Mirror-Plan.md §4, N5; Embedding-Requirements.md ER11): plain bytes that name no engine type,
    /// so a runtime's contracts carry them between apps or through a copying proxy. Versioned with a range: a reader takes
    /// the versions from <see cref="OldestRead"/> to <see cref="NewestRead"/> and refuses others with
    /// <see cref="MirrorFormatException"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A message is a header, then its kind's fields, then records. The header is 8 bytes: <c>BNMR</c> in ASCII, the
    /// version as a little-endian 16-bit number, the kind (<see cref="MirrorMessage"/>), and a byte kept 0. Numbers are
    /// unsigned LEB128 (signed ones zigzagged first); a string is its UTF-8 length plus one, then its bytes (0: null); a
    /// float is IEEE single, little-endian. Each record starts with its operation's byte.
    /// </para>
    /// <para>
    /// Batch: its sequence (1 for the first a guest sends), a flags byte (1: the guest wants a frame), then records. Nodes
    /// are the guest's feed ids; names are defined in the batch that first uses them (<c>DefineName</c>: the string, the
    /// next index from 0) and named by index after, for the life of the connection, so atoms cross as names. The feed's
    /// records: <c>CreateElement</c> id name, <c>CreateText</c> and <c>CreateComment</c> id text, <c>Insert</c> id parent
    /// before (0: at the end), <c>Remove</c> id, <c>SetAttribute</c> id name value, <c>RemoveAttribute</c> id name,
    /// <c>SetText</c> id text, <c>SetValue</c> id value, <c>Check</c> and <c>Uncheck</c> id, <c>Select</c> id anchor
    /// focus, <c>ChooseOption</c> id option, <c>Release</c> id. Then the guest's own: <c>Acknowledge</c> event (the
    /// records after it answer that event), <c>Focus</c> id preventScroll, <c>Blur</c> id, <c>ScrollIntoView</c> id
    /// alignToTop, <c>Measure</c> id, since version 3 <c>Location</c> url base (where the guest's navigation is, and the
    /// base its relative URLs resolve against: its host page's <c>base</c>, within the view), and since version 4
    /// <c>History</c> index (the entry of the guest's history that <c>Location</c> is at, from 0; after a <c>Location</c>,
    /// written by the web mirror for a browser viewer's history to follow, Web-Mirror-Plan.md WM4), and since version 5
    /// <c>Viewport</c> width height (the document's viewport in CSS px, floats; written by the web mirror for a browser viewer to
    /// lay the page out at, Web-Mirror-Plan.md §9, viewer viewport; an applier ignores it), and since version 6
    /// <c>FrameDocument</c> frame lane source (the lane showing the frame's document for that source, 0 for none: the answer
    /// to a ResolveFrame, Mirror-Plan.md N10) and <c>Resource</c> url ok (a byte) then the bytes as a string's or the reason
    /// a load failed (a frame document's resource, pushed or fetched).
    /// </para>
    /// <para>
    /// Events: the last batch sequence the host applied, then <c>Event</c> records: its sequence, the target's id, the DOM
    /// event type (<c>click</c>), x and y (CSS px, floats), since version 5 the target's border box in the sender's layout
    /// (x, y, width, height: CSS px, floats; all 0 where the receiver lays the document out as the sender did), the button (signed), the DOM key name (<c>Enter</c>; empty for
    /// another), the character typed, modifiers (1 Shift, 2 Control, 4 Alt, 8 Meta), the wheel's notches x and y (signed),
    /// touch (a byte), and the target's control state: a byte, 0 none, 1 text (value, anchor, focus), 2 checkable (a byte;
    /// on a <c>details</c> or <c>dialog</c>, whether it is open: a browser's own toggle, Web-Mirror-Plan.md WM2), 3 select
    /// (the chosen option's id, 0 for none). Frame: the last batch sequence applied, the viewport's width and
    /// height (CSS px, floats); since version 2 the device pixel ratio (a float) and a flags byte (1: the view is shown,
    /// Embedding-Requirements.md ER8); then <c>Rect</c> records: id, x, y, width, height. Close: the reason. Navigate: the
    /// absolute URL. Lane: the lane, then its message. ResolveFrame: the frame's id and the source. Fetch: the absolute URL.
    /// </para>
    /// <para>
    /// Version 1 (Mirror-Plan.md N5) had no ratio and flags: read, its view is shown at ratio 1. Version 2 (N6) had no
    /// <c>Location</c> record and no Navigate message. Version 3 (Web-Mirror-Plan.md WM1) had no <c>History</c> record.
    /// Version 4 had no target's box in an <c>Event</c>: read, its point is taken as it is. Version 5 had no lanes, frame
    /// documents or resources: a host does not ask a guest of version 5 for its frames' documents.
    /// </para>
    /// </remarks>
    public static class MirrorEncoding
    {
        /// <summary>The version this side writes.</summary>
        public const int Version = 6;

        /// <summary>The versions this side reads.</summary>
        public const int OldestRead = 1, NewestRead = 6;

        public const int HeaderLength = 8;

        internal static ReadOnlySpan<byte> Magic => "BNMR"u8;

        /// <summary>A close message with <paramref name="reason"/>: the view, or a viewer's connection, is over.</summary>
        public static byte[] Close(string reason)
        {
            var writer = new MirrorWriter();
            writer.Begin(MirrorMessage.Close);
            writer.String(reason);
            return writer.Message.ToArray();
        }

        /// <summary>
        /// Whether an attribute of that name says what its element listens to (<c>onclick</c>,
        /// <c>__internal_preventDefault_onclick</c>): data for the applier, never an attribute on its side.
        /// </summary>
        public static bool IsEventAttribute(string name) => MirrorNames.Attribute(name, out _) != EventAttribute.None;

        /// <summary>The kind of <paramref name="message"/>, its header checked.</summary>
        /// <exception cref="MirrorFormatException">Not a mirror message, or of a version outside the range read here.</exception>
        public static MirrorMessage KindOf(ReadOnlySpan<byte> message) => KindOf(message, out _);

        internal static MirrorMessage KindOf(ReadOnlySpan<byte> message, out int version)
        {
            if (message.Length < HeaderLength || !message[..4].SequenceEqual(Magic))
                throw new MirrorFormatException("not a mirror message: it does not start with the mirror's header (BNMR)");
            version = BinaryPrimitives.ReadUInt16LittleEndian(message[4..]);
            if (version < OldestRead || version > NewestRead)
                throw new MirrorFormatException($"a mirror message of encoding version {version}; this side reads versions {OldestRead} to {NewestRead}");
            var kind = (MirrorMessage)message[6];
            if (kind is < MirrorMessage.Batch or > MirrorMessage.Fetch || kind > MirrorMessage.Navigate && version < 6)
                throw new MirrorFormatException($"a mirror message of unknown kind {message[6]}");
            return kind;
        }
    }

    /// <summary>A mirror message that cannot be read: another encoding's version, or bytes that do not follow the encoding.</summary>
    public sealed class MirrorFormatException(string message) : Exception(message);

    /// <summary>Writes one message at a time into a buffer kept between messages, so writing allocates only as it grows.</summary>
    internal sealed class MirrorWriter
    {
        private byte[] _buffer = new byte[1024];

        public int Length { get; private set; }

        /// <summary>The message written so far.</summary>
        public ReadOnlySpan<byte> Message => new ReadOnlySpan<byte>(_buffer, 0, Length);

        public void Begin(MirrorMessage kind)
        {
            Length = 0;
            Ensure(MirrorEncoding.HeaderLength);
            MirrorEncoding.Magic.CopyTo(_buffer);
            BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(4), MirrorEncoding.Version);
            _buffer[6] = (byte)kind;
            _buffer[7] = 0;
            Length = MirrorEncoding.HeaderLength;
        }

        /// <summary>Starts again with nothing written, no header: a message's records written once and sent after several headers.</summary>
        public void Clear() => Length = 0;

        public void Op(MirrorOp op) => Byte((byte)op);

        public void Byte(byte value)
        {
            Ensure(1);
            _buffer[Length++] = value;
        }

        /// <summary>Overwrites a byte written before (a header's flags, known only at the end).</summary>
        public void Patch(int at, byte value) => _buffer[at] = value;

        public void UInt(uint value)
        {
            Ensure(5);
            while (value >= 0x80)
            {
                _buffer[Length++] = (byte)(value | 0x80);
                value >>= 7;
            }
            _buffer[Length++] = (byte)value;
        }

        public void UInt(int value) => UInt((uint)value);

        public void Int(int value) => UInt((uint)((value << 1) ^ (value >> 31)));

        public void Float(float value)
        {
            Ensure(4);
            BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(Length), value);
            Length += 4;
        }

        public void String(string value)
        {
            if (value == null)
            {
                UInt(0u);
                return;
            }
            int bytes = Encoding.UTF8.GetByteCount(value);
            UInt((uint)bytes + 1);
            Ensure(bytes);
            Encoding.UTF8.GetBytes(value, _buffer.AsSpan(Length));
            Length += bytes;
        }

        /// <summary><paramref name="value"/> as it is, with no length: what runs to the message's end (a lane's message).</summary>
        public void Raw(ReadOnlySpan<byte> value)
        {
            Ensure(value.Length);
            value.CopyTo(_buffer.AsSpan(Length));
            Length += value.Length;
        }

        public void Utf8(ReadOnlySpan<byte> value)
        {
            UInt((uint)value.Length + 1);
            Ensure(value.Length);
            value.CopyTo(_buffer.AsSpan(Length));
            Length += value.Length;
        }

        private void Ensure(int more)
        {
            if (Length + more > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + more));
        }
    }

    /// <summary>Reads one message's fields and records in order; past its end, or on a malformed number, throws <see cref="MirrorFormatException"/>.</summary>
    internal ref struct MirrorReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _at;

        /// <summary>A reader after <paramref name="message"/>'s header, which is checked.</summary>
        public MirrorReader(ReadOnlySpan<byte> message, out MirrorMessage kind)
        {
            kind = MirrorEncoding.KindOf(message, out int version);
            Version = version;
            _data = message;
            _at = MirrorEncoding.HeaderLength;
        }

        /// <summary>The message's encoding version, within the range read.</summary>
        public int Version { get; }

        public readonly bool End => _at >= _data.Length;

        /// <summary>What is left of the message, unread.</summary>
        public readonly ReadOnlySpan<byte> Rest => _data[_at..];

        public MirrorOp Op() => (MirrorOp)Byte();

        public byte Byte()
        {
            if (_at >= _data.Length)
                throw Truncated();
            return _data[_at++];
        }

        public uint UInt()
        {
            uint value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                byte b = Byte();
                value |= (uint)(b & 0x7F) << shift;
                if (b < 0x80)
                    return value;
            }
            throw new MirrorFormatException("a mirror message's number runs past 32 bits");
        }

        /// <summary>An id or a sequence: never past <c>int.MaxValue</c>, so never negative.</summary>
        public int Id()
        {
            uint value = UInt();
            if (value > int.MaxValue)
                throw new MirrorFormatException($"a mirror message's id {value} is past {int.MaxValue}");
            return (int)value;
        }

        public int Int()
        {
            uint z = UInt();
            return (int)(z >> 1) ^ -(int)(z & 1);
        }

        public float Float()
        {
            if (_data.Length - _at < 4)
                throw Truncated();
            float value = BinaryPrimitives.ReadSingleLittleEndian(_data[_at..]);
            _at += 4;
            return value;
        }

        /// <summary>A string's UTF-8 bytes, without decoding; empty for null.</summary>
        public ReadOnlySpan<byte> Utf8()
        {
            int bytes = StringBytes();
            if (bytes < 0)
                return default;
            ReadOnlySpan<byte> value = _data.Slice(_at, bytes);
            _at += bytes;
            return value;
        }

        public string String()
        {
            int bytes = StringBytes();
            if (bytes < 0)
                return null;
            string value = bytes == 0 ? "" : Encoding.UTF8.GetString(_data.Slice(_at, bytes));
            _at += bytes;
            return value;
        }

        /// <summary>A string's length in bytes, within what is left of the message; -1 for null.</summary>
        private int StringBytes()
        {
            uint length = UInt();
            if (length == 0)
                return -1;
            // Compared unsigned and against what is left: _at + bytes overflows for a length near int.MaxValue.
            if (length - 1 > (uint)(_data.Length - _at))
                throw Truncated();
            return (int)(length - 1);
        }

        private static MirrorFormatException Truncated() => new MirrorFormatException("a mirror message ends inside a record");
    }
}
