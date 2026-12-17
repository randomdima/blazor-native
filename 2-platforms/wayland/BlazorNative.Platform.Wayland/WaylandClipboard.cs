using System.Runtime.InteropServices;
using System.Text;

namespace BlazorNative.Platform.Wayland;

/// <summary>
/// The seat's selection, the clipboard other apps share (Cross-Platform-Plan.md X4, Tech-Debt W5), through the core
/// <c>wl_data_device_manager</c>: a copy offers a <c>wl_data_source</c> for the triggering input's serial and writes its
/// text into each fd a <c>send</c> brings; a paste asks the current selection's <c>wl_data_offer</c> to write into a pipe,
/// which <see cref="WaylandPlatform.Wait"/> polls, and the read completes there once the writer closes it.
/// </summary>
/// <remarks>
/// Events are dispatched on the UI thread inside the platform's wait, and reach the one clipboard of the process through
/// a static, as the platform's own listeners do. A paste always reads through the pipe, our own selection too: a
/// <c>send</c> is served on a pool thread, so the UI thread never blocks on either end.
/// </remarks>
internal sealed unsafe class WaylandClipboard : UiClipboard, IDisposable
{
    /// <summary>The text formats offered, and asked for in this order: the MIME type, then what X11 apps under Xwayland name.</summary>
    internal static readonly string[] TextMimes = [TextMime, "UTF8_STRING", "text/plain"];

    /// <summary>The longest wait for another app to write its selection; then what came is pasted.</summary>
    public const int ReadTimeoutMilliseconds = 5_000;

    /// <summary>The most bytes read from a selection; the rest is dropped.</summary>
    public const int MaxBytes = 64 << 20;

    private static WaylandClipboard s_current;

    private readonly void* _display, _manager;
    private readonly Func<uint> _serial;
    private void* _device, _source, _selection;
    private string _served = "";
    private readonly Dictionary<nint, List<string>> _offers = new Dictionary<nint, List<string>>();
    private PendingRead _pending;

    private sealed class PendingRead(int fd, long deadline)
    {
        public readonly int Fd = fd;
        public readonly long Deadline = deadline;
        public readonly MemoryStream Bytes = new MemoryStream();
        public readonly TaskCompletionSource<string> Completion = new TaskCompletionSource<string>();
    }

    /// <param name="serial">The serial of the input event a copy follows (a key's or a button's): the compositor takes a selection only with one.</param>
    public WaylandClipboard(void* display, void* manager, void* seat, Func<uint> serial)
    {
        _display = display;
        _manager = manager;
        _serial = serial;
        s_current = this;
        _device = Wl.Request(manager, 1, Wl.Core("wl_data_device"), [0, (long)seat]);     // get_data_device
        Wl.ProxyAddListener(_device, s_deviceListener, null);
    }

    public override void WriteText(string text)
    {
        DestroySource();
        _served = text ?? "";
        _source = Wl.Request(_manager, 0, Wl.Core("wl_data_source"), [0]);                // create_data_source
        Wl.ProxyAddListener(_source, s_sourceListener, null);
        foreach (string mime in TextMimes)
            RequestString(_source, 0, mime, -1);                                           // offer
        Wl.Request(_device, 1, null, [(long)_source, _serial()]);                         // set_selection
        Wl.DisplayFlush(_display);
    }

    public override ValueTask<string> ReadTextAsync()
    {
        if (_pending != null)
            return new ValueTask<string>(_pending.Completion.Task);
        string mime = _selection != null ? PreferredMime(_offers.GetValueOrDefault((nint)_selection)) : null;
        if (mime == null)
            return ValueTask.FromResult("");
        int* fds = stackalloc int[2];
        if (Libc.Pipe2(fds, Libc.OCloexec) != 0)
            return ValueTask.FromResult("");
        RequestString(_selection, 1, mime, fds[1]);                                        // receive: libwayland sends a duplicate
        Wl.DisplayFlush(_display);
        Libc.Close(fds[1]);
        _pending = new PendingRead(fds[0], Environment.TickCount64 + ReadTimeoutMilliseconds);
        return new ValueTask<string>(_pending.Completion.Task);
    }

    /// <summary>The first of <see cref="TextMimes"/> an offer has; null when it has none (no text on the clipboard).</summary>
    internal static string PreferredMime(IReadOnlyList<string> offered)
    {
        if (offered == null)
            return null;
        foreach (string mime in TextMimes)
        {
            foreach (string type in offered)
            {
                if (string.Equals(type, mime, StringComparison.OrdinalIgnoreCase))
                    return type;
            }
        }
        return null;
    }

    /// <summary>The pipe a paste reads, for the platform's poll; -1 when none is pending.</summary>
    public int PendingFd => _pending?.Fd ?? -1;

    /// <summary>Milliseconds the platform's wait may last with a read pending: until its deadline; <paramref name="timeout"/> without one.</summary>
    public int Wait(int timeout, long now)
        => _pending == null ? timeout : (int)Math.Clamp(_pending.Deadline - now, 0, timeout < 0 ? int.MaxValue : timeout);

    /// <summary>After the platform's poll: reads what the pipe holds (<paramref name="revents"/> its events), completing the paste at its end or deadline.</summary>
    public void Poll(short revents, long now)
    {
        if (_pending is not { } read)
            return;
        if ((revents & (Libc.PollIn | Libc.PollHup | Libc.PollErr)) != 0)
        {
            byte* buffer = stackalloc byte[16384];
            nint count = Libc.Read(read.Fd, buffer, 16384);                               // one read per wake: it does not block
            if (count < 0 && Marshal.GetLastPInvokeError() == Libc.EIntr)
                return;
            if (count > 0)
                read.Bytes.Write(new ReadOnlySpan<byte>(buffer, (int)count));
            if (count > 0 && read.Bytes.Length < MaxBytes)
                return;
        }
        else if (now < read.Deadline)
            return;
        Complete(read);
    }

    private void Complete(PendingRead read)
    {
        _pending = null;                                    // first: a continuation may paste again
        Libc.Close(read.Fd);
        read.Completion.SetResult(Encoding.UTF8.GetString(read.Bytes.GetBuffer(), 0, (int)read.Bytes.Length));
    }

    private void DestroySource()
    {
        Wl.Destroy(_source, 1);
        _source = null;
    }

    private void DestroyOffer(void* offer)
    {
        if (offer == null)
            return;
        _offers.Remove((nint)offer);
        Wl.Destroy(offer, 2);
    }

    public void Dispose()
    {
        if (_pending is { } read)
        {
            _pending = null;
            Libc.Close(read.Fd);
            read.Completion.SetResult("");
        }
        DestroySource();
        foreach (nint offer in _offers.Keys.ToArray())
            DestroyOffer((void*)offer);
        _selection = null;
        if (_device != null)
        {
            if (Wl.ProxyGetVersion(_device) >= 2)
                Wl.Destroy(_device, 2);                     // release
            else
                Wl.ProxyDestroy(_device);
            _device = null;
        }
        if (s_current == this)
            s_current = null;
    }

    /// <summary>A request whose arguments are a string and, unless <paramref name="fd"/> is -1, a file descriptor.</summary>
    private static void RequestString(void* proxy, uint opcode, string text, int fd)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* chars = bytes)
        {
            if (fd < 0)
                Wl.Request(proxy, opcode, null, [(long)chars]);
            else
                Wl.Request(proxy, opcode, null, [(long)chars, fd]);
        }
    }

    /// <summary>Writes the selection's text into another app's pipe, off the UI thread: a slow reader blocks only this write.</summary>
    private static void Serve(int fd, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Task.Run(() =>
        {
            fixed (byte* start = bytes)
            {
                for (int written = 0; written < bytes.Length;)
                {
                    nint count = Libc.Write(fd, start + written, (nuint)(bytes.Length - written));
                    if (count < 0 && Marshal.GetLastPInvokeError() == Libc.EIntr)
                        continue;
                    if (count <= 0)
                        break;                              // the reader went (EPIPE: the runtime ignores SIGPIPE)
                    written += (int)count;
                }
            }
            Libc.Close(fd);
        });
    }

    private static void** Listener(params void*[] functions)
    {
        var table = (void**)NativeMemory.Alloc((nuint)(sizeof(void*) * functions.Length));
        for (int i = 0; i < functions.Length; i++)
            table[i] = functions[i];
        return table;
    }

    private static readonly void** s_deviceListener = Listener(
        (delegate* unmanaged<void*, void*, void*, void>)&OnDataOffer,
        (delegate* unmanaged<void*, void*, uint, void*, int, int, void*, void>)&OnEnter,
        (delegate* unmanaged<void*, void*, void>)&OnLeave,
        (delegate* unmanaged<void*, void*, uint, int, int, void>)&OnMotion,
        (delegate* unmanaged<void*, void*, void>)&OnDrop,
        (delegate* unmanaged<void*, void*, void*, void>)&OnSelection);

    private static readonly void** s_offerListener = Listener(
        (delegate* unmanaged<void*, void*, byte*, void>)&OnOffer,
        (delegate* unmanaged<void*, void*, uint, void>)&OnSourceActions,
        (delegate* unmanaged<void*, void*, uint, void>)&OnAction);

    private static readonly void** s_sourceListener = Listener(
        (delegate* unmanaged<void*, void*, byte*, void>)&OnTarget,
        (delegate* unmanaged<void*, void*, byte*, int, void>)&OnSend,
        (delegate* unmanaged<void*, void*, void>)&OnCancelled,
        (delegate* unmanaged<void*, void*, void>)&OnDropPerformed,
        (delegate* unmanaged<void*, void*, void>)&OnFinished,
        (delegate* unmanaged<void*, void*, uint, void>)&OnAction);

    [UnmanagedCallersOnly]
    private static void OnDataOffer(void* data, void* device, void* offer)
    {
        if (s_current is not { } clipboard)
        {
            Wl.Destroy(offer, 2);
            return;
        }
        clipboard._offers[(nint)offer] = new List<string>();
        Wl.ProxyAddListener(offer, s_offerListener, null);
    }

    [UnmanagedCallersOnly]
    private static void OnOffer(void* data, void* offer, byte* mime)
    {
        if (s_current?._offers.GetValueOrDefault((nint)offer) is { } types)
            types.Add(Marshal.PtrToStringUTF8((nint)mime));
    }

    /// <summary>A drag entered the window: it takes no drops (Tech-Debt W5), so the drag's offer is let go at once.</summary>
    [UnmanagedCallersOnly]
    private static void OnEnter(void* data, void* device, uint serial, void* surface, int x, int y, void* offer)
    {
        if (s_current is { } clipboard && offer != null && offer != clipboard._selection)
            clipboard.DestroyOffer(offer);
    }

    [UnmanagedCallersOnly]
    private static void OnSelection(void* data, void* device, void* offer)
    {
        if (s_current is not { } clipboard)
            return;
        if (clipboard._selection != offer)
            clipboard.DestroyOffer(clipboard._selection);   // a pending read keeps its pipe: the writer still has its end
        clipboard._selection = offer;
    }

    [UnmanagedCallersOnly]
    private static void OnSend(void* data, void* source, byte* mime, int fd)
    {
        if (s_current is { } clipboard && source == clipboard._source)
            Serve(fd, clipboard._served);
        else
            Libc.Close(fd);
    }

    [UnmanagedCallersOnly]
    private static void OnCancelled(void* data, void* source)
    {
        if (s_current is { } clipboard && source == clipboard._source)
            clipboard.DestroySource();                      // another client took the selection
        else
            Wl.Destroy(source, 1);
    }

    [UnmanagedCallersOnly]
    private static void OnLeave(void* data, void* device)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnMotion(void* data, void* device, uint time, int x, int y)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnDrop(void* data, void* device)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnSourceActions(void* data, void* offer, uint actions)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnAction(void* data, void* proxy, uint action)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnTarget(void* data, void* source, byte* mime)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnDropPerformed(void* data, void* source)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnFinished(void* data, void* source)
    {
    }
}
