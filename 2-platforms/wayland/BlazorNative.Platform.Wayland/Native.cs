using System.Runtime.InteropServices;
using System.Text;

namespace BlazorNative.Platform.Wayland;

/// <summary>libwayland-client's <c>struct wl_message</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlMessage
{
    public byte* Name;
    public byte* Signature;
    public WlInterface** Types;
}

/// <summary>libwayland-client's <c>struct wl_interface</c>: what the library checks requests and decodes events by.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlInterface
{
    public byte* Name;
    public int Version;
    public int MethodCount;
    public WlMessage* Methods;
    public int EventCount;
    public WlMessage* Events;
}

/// <summary>libwayland-client's <c>struct wl_array</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlArray
{
    public nuint Size;
    public nuint Alloc;
    public void* Data;
}

/// <summary>
/// libwayland-client by P/Invoke. Requests go through <c>wl_proxy_marshal_array_flags</c>: the per-request helpers in the
/// protocol headers are <c>static inline</c>, not exported. Arguments are <c>union wl_argument</c>s, eight bytes each.
/// </summary>
internal static unsafe partial class Wl
{
    private const string Library = "libwayland-client.so.0";

    public const uint MarshalDestroy = 1;

    [LibraryImport(Library, EntryPoint = "wl_display_connect")]
    public static partial void* DisplayConnect(byte* name);

    [LibraryImport(Library, EntryPoint = "wl_display_disconnect")]
    public static partial void DisplayDisconnect(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_get_fd")]
    public static partial int DisplayGetFd(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_roundtrip")]
    public static partial int DisplayRoundtrip(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_prepare_read")]
    public static partial int DisplayPrepareRead(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_read_events")]
    public static partial int DisplayReadEvents(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_cancel_read")]
    public static partial void DisplayCancelRead(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_dispatch_pending")]
    public static partial int DisplayDispatchPending(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_flush")]
    public static partial int DisplayFlush(void* display);

    [LibraryImport(Library, EntryPoint = "wl_display_get_error")]
    public static partial int DisplayGetError(void* display);

    [LibraryImport(Library, EntryPoint = "wl_proxy_marshal_array_flags")]
    public static partial void* ProxyMarshalArrayFlags(void* proxy, uint opcode, WlInterface* created, uint version, uint flags, long* arguments);

    [LibraryImport(Library, EntryPoint = "wl_proxy_add_listener")]
    public static partial int ProxyAddListener(void* proxy, void** listener, void* data);

    [LibraryImport(Library, EntryPoint = "wl_proxy_get_version")]
    public static partial uint ProxyGetVersion(void* proxy);

    [LibraryImport(Library, EntryPoint = "wl_proxy_destroy")]
    public static partial void ProxyDestroy(void* proxy);

    /// <summary>A request on <paramref name="proxy"/>; with <paramref name="created"/>, the new object it makes, at the proxy's version.</summary>
    /// <remarks>The library writes the new object into its argument, so the arguments are copied: constant spans are read-only data.</remarks>
    public static void* Request(void* proxy, uint opcode, WlInterface* created, ReadOnlySpan<long> arguments, uint version = 0, uint flags = 0)
    {
        long* args = stackalloc long[Math.Max(1, arguments.Length)];
        arguments.CopyTo(new Span<long>(args, arguments.Length));
        return ProxyMarshalArrayFlags(proxy, opcode, created, version != 0 ? version : ProxyGetVersion(proxy), flags, args);
    }

    /// <summary>A destructor request: the proxy is destroyed with it.</summary>
    public static void Destroy(void* proxy, uint opcode)
    {
        if (proxy != null)
            Request(proxy, opcode, null, [], flags: MarshalDestroy);
    }

    private static nint s_library;

    /// <summary>One of libwayland-client's own interfaces (<c>wl_compositor_interface</c>…), which it exports as data.</summary>
    public static WlInterface* Core(string name)
    {
        if (s_library == 0)
            s_library = NativeLibrary.Load(Library);
        return (WlInterface*)NativeLibrary.GetExport(s_library, name + "_interface");
    }

    /// <summary>A NUL-terminated UTF-8 copy that lives as long as the process (interface tables, request strings once).</summary>
    public static byte* Utf8(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var native = (byte*)NativeMemory.AllocZeroed((nuint)bytes.Length + 1);
        bytes.CopyTo(new Span<byte>(native, bytes.Length));
        return native;
    }
}

/// <summary>
/// The interfaces of the non-core protocols used, as libwayland's tables in native memory, written from the published
/// protocols (xdg-shell, cursor-shape-v1, xdg-decoration-unstable-v1, viewporter, fractional-scale-v1) at the versions bound. A message's types have one
/// entry per argument: for object and new_id arguments the interface named in order (core ones are libwayland's), else null.
/// </summary>
internal static unsafe class Protocols
{
    private static readonly Dictionary<string, nint> s_interfaces = new Dictionary<string, nint>();

    public static readonly WlInterface* XdgWmBase = Allocate("xdg_wm_base"), XdgPositioner = Allocate("xdg_positioner"), XdgSurface = Allocate("xdg_surface"),
        XdgToplevel = Allocate("xdg_toplevel"), XdgPopup = Allocate("xdg_popup"), CursorShapeManager = Allocate("wp_cursor_shape_manager_v1"),
        CursorShapeDevice = Allocate("wp_cursor_shape_device_v1"), DecorationManager = Allocate("zxdg_decoration_manager_v1"),
        ToplevelDecoration = Allocate("zxdg_toplevel_decoration_v1"), Viewporter = Allocate("wp_viewporter"), Viewport = Allocate("wp_viewport"),
        FractionalScaleManager = Allocate("wp_fractional_scale_manager_v1"), FractionalScale = Allocate("wp_fractional_scale_v1");

    private const int XdgShell = (int)WaylandKeys.XdgShellVersion;

    static Protocols()
    {
        Fill(XdgWmBase, XdgShell,
            [("destroy", "", ""), ("create_positioner", "n", "xdg_positioner"), ("get_xdg_surface", "no", "xdg_surface wl_surface"), ("pong", "u", "")],
            [("ping", "u", "")]);
        Fill(XdgPositioner, XdgShell, [("destroy", "", "")], []);
        Fill(XdgPopup, XdgShell, [("destroy", "", "")], []);
        Fill(XdgSurface, XdgShell,
            [("destroy", "", ""), ("get_toplevel", "n", "xdg_toplevel"), ("get_popup", "n?oo", "xdg_popup xdg_surface xdg_positioner"),
             ("set_window_geometry", "iiii", ""), ("ack_configure", "u", "")],
            [("configure", "u", "")]);
        Fill(XdgToplevel, XdgShell,
            [("destroy", "", ""), ("set_parent", "?o", "xdg_toplevel"), ("set_title", "s", ""), ("set_app_id", "s", ""),
             ("show_window_menu", "ouii", "wl_seat"), ("move", "ou", "wl_seat"), ("resize", "ouu", "wl_seat"),
             ("set_max_size", "ii", ""), ("set_min_size", "ii", ""), ("set_maximized", "", ""), ("unset_maximized", "", ""),
             ("set_fullscreen", "?o", "wl_output"), ("unset_fullscreen", "", ""), ("set_minimized", "", "")],
            [("configure", "iia", ""), ("close", "", ""), ("configure_bounds", "4ii", ""), ("wm_capabilities", "5a", "")]);
        Fill(CursorShapeManager, 1,
            [("destroy", "", ""), ("get_pointer", "no", "wp_cursor_shape_device_v1 wl_pointer"), ("get_tablet_tool_v2", "no", "wp_cursor_shape_device_v1 zwp_tablet_tool_v2")], []);
        Fill(CursorShapeDevice, 1, [("destroy", "", ""), ("set_shape", "uu", "")], []);
        Fill(DecorationManager, 1, [("destroy", "", ""), ("get_toplevel_decoration", "no", "zxdg_toplevel_decoration_v1 xdg_toplevel")], []);
        Fill(ToplevelDecoration, 1, [("destroy", "", ""), ("set_mode", "u", ""), ("unset_mode", "", "")], [("configure", "u", "")]);
        Fill(Viewporter, 1, [("destroy", "", ""), ("get_viewport", "no", "wp_viewport wl_surface")], []);
        Fill(Viewport, 1, [("destroy", "", ""), ("set_source", "ffff", ""), ("set_destination", "ii", "")], []);
        Fill(FractionalScaleManager, 1, [("destroy", "", ""), ("get_fractional_scale", "no", "wp_fractional_scale_v1 wl_surface")], []);
        Fill(FractionalScale, 1, [("destroy", "", "")], [("preferred_scale", "u", "")]);
    }

    private static WlInterface* Allocate(string name)
    {
        var table = (WlInterface*)NativeMemory.AllocZeroed((nuint)sizeof(WlInterface));
        table->Name = Wl.Utf8(name);
        s_interfaces[name] = (nint)table;
        return table;
    }

    /// <summary>An interface by name: ours, libwayland's core ones, or null for one not used (a tablet's).</summary>
    private static WlInterface* Named(string name)
        => s_interfaces.TryGetValue(name, out nint ours) ? (WlInterface*)ours : name.StartsWith("wl_", StringComparison.Ordinal) ? Wl.Core(name) : null;

    private static void Fill(WlInterface* target, int version, (string Name, string Signature, string Objects)[] methods, (string Name, string Signature, string Objects)[] events)
    {
        target->Version = version;
        target->MethodCount = methods.Length;
        target->Methods = Messages(methods);
        target->EventCount = events.Length;
        target->Events = Messages(events);
    }

    private static WlMessage* Messages((string Name, string Signature, string Objects)[] messages)
    {
        var table = (WlMessage*)NativeMemory.AllocZeroed((nuint)(sizeof(WlMessage) * Math.Max(1, messages.Length)));
        for (int i = 0; i < messages.Length; i++)
        {
            (string name, string signature, string objects) = messages[i];
            string[] named = objects.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var types = (WlInterface**)NativeMemory.AllocZeroed((nuint)(sizeof(nint) * Math.Max(1, signature.Length)));
            int argument = 0, next = 0;
            foreach (char c in signature)
            {
                if (c == '?' || char.IsDigit(c))
                    continue;
                if (c is 'n' or 'o')
                    types[argument] = Named(named[next++]);
                argument++;
            }
            table[i] = new WlMessage { Name = Wl.Utf8(name), Signature = Wl.Utf8(signature), Types = types };
        }
        return table;
    }
}

/// <summary>libxkbcommon by P/Invoke: keymaps from the compositor's text, and the keyboard's state.</summary>
internal static unsafe partial class Xkb
{
    private const string Library = "libxkbcommon.so.0";

    public const int KeymapFormatTextV1 = 1;
    public const int StateModsEffective = 1 << 3;

    [LibraryImport(Library, EntryPoint = "xkb_context_new")]
    public static partial void* ContextNew(int flags);

    [LibraryImport(Library, EntryPoint = "xkb_context_unref")]
    public static partial void ContextUnref(void* context);

    [LibraryImport(Library, EntryPoint = "xkb_keymap_new_from_string")]
    public static partial void* KeymapNewFromString(void* context, byte* text, int format, int flags);

    [LibraryImport(Library, EntryPoint = "xkb_keymap_unref")]
    public static partial void KeymapUnref(void* keymap);

    [LibraryImport(Library, EntryPoint = "xkb_keymap_key_repeats")]
    public static partial int KeymapKeyRepeats(void* keymap, uint key);

    [LibraryImport(Library, EntryPoint = "xkb_state_new")]
    public static partial void* StateNew(void* keymap);

    [LibraryImport(Library, EntryPoint = "xkb_state_unref")]
    public static partial void StateUnref(void* state);

    [LibraryImport(Library, EntryPoint = "xkb_state_update_mask")]
    public static partial int StateUpdateMask(void* state, uint depressed, uint latched, uint locked, uint depressedLayout, uint latchedLayout, uint lockedLayout);

    [LibraryImport(Library, EntryPoint = "xkb_state_key_get_one_sym")]
    public static partial uint StateKeyGetOneSym(void* state, uint key);

    [LibraryImport(Library, EntryPoint = "xkb_state_mod_name_is_active")]
    public static partial int StateModNameIsActive(void* state, byte* name, int type);

    [LibraryImport(Library, EntryPoint = "xkb_keysym_to_utf32")]
    public static partial uint KeysymToUtf32(uint keysym);

    /// <summary>xkb_rule_names: the RMLVO a keymap is compiled from; null fields take the defaults.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RuleNames
    {
        public byte* Rules, Model, Layout, Variant, Options;
    }

    [LibraryImport(Library, EntryPoint = "xkb_keymap_new_from_names")]
    public static partial void* KeymapNewFromNames(void* context, RuleNames* names, int flags);

    public const int KeyUp = 0, KeyDown = 1;

    [LibraryImport(Library, EntryPoint = "xkb_state_update_key")]
    public static partial int StateUpdateKey(void* state, uint key, int direction);

    // Compose (xkbcommon-compose.h): dead keys and Multi_key sequences, from the locale's Compose table.
    public const int ComposeNothing = 0, ComposeComposing = 1, ComposeComposed = 2, ComposeCancelled = 3;
    public const int ComposeFeedIgnored = 0;

    [LibraryImport(Library, EntryPoint = "xkb_compose_table_new_from_locale", StringMarshalling = StringMarshalling.Utf8)]
    public static partial void* ComposeTableNewFromLocale(void* context, string locale, int flags);

    [LibraryImport(Library, EntryPoint = "xkb_compose_table_unref")]
    public static partial void ComposeTableUnref(void* table);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_new")]
    public static partial void* ComposeStateNew(void* table, int flags);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_unref")]
    public static partial void ComposeStateUnref(void* state);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_feed")]
    public static partial int ComposeStateFeed(void* state, uint keysym);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_reset")]
    public static partial void ComposeStateReset(void* state);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_get_status")]
    public static partial int ComposeStateGetStatus(void* state);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_get_one_sym")]
    public static partial uint ComposeStateGetOneSym(void* state);

    [LibraryImport(Library, EntryPoint = "xkb_compose_state_get_utf8")]
    public static partial int ComposeStateGetUtf8(void* state, byte* buffer, nuint size);
}

/// <summary>The few libc calls the wait and the keymap need.</summary>
internal static unsafe partial class Libc
{
    public const short PollIn = 1;
    public const int ProtRead = 1, MapPrivate = 2;
    public const int EfdCloexec = 0x80000, EfdNonblock = 0x800;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(PollFd* fds, nuint count, int timeoutMilliseconds);

    [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
    public static partial void* Mmap(void* address, nuint length, int protection, int flags, int fd, nint offset);

    [LibraryImport("libc", EntryPoint = "munmap")]
    public static partial int Munmap(void* address, nuint length);

    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    public static partial int EventFd(uint initial, int flags);

    [LibraryImport("libc", EntryPoint = "read")]
    public static partial nint Read(int fd, void* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "write")]
    public static partial nint Write(int fd, void* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "close")]
    public static partial int Close(int fd);
}
