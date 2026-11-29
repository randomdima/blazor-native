using System.Runtime.InteropServices;
using System.Text;

namespace BlazorNative.Platform.Wayland;

/// <summary>
/// The keyboard as xkbcommon reads it (Cross-Platform-Plan.md §4): a keymap, its state (modifiers, levels, layouts), and the
/// locale's compose table, so dead keys and compose sequences type the character they make. Keys are XKB keycodes (evdev's
/// plus 8). The Wayland platform feeds it the compositor's keymap and modifier masks; tests build it from layout names.
/// </summary>
internal sealed unsafe class XkbKeyboard : IDisposable
{
    private void* _context, _keymap, _state, _composeTable, _compose;

    private static readonly byte* s_shift = Utf8("Shift"), s_control = Utf8("Control"), s_alt = Utf8("Mod1"), s_meta = Utf8("Mod4");

    private XkbKeyboard(void* context, void* keymap, string locale = null)
    {
        _context = context;
        _keymap = keymap;
        _state = Xkb.StateNew(keymap);
        locale ??= Locale();
        _composeTable = Xkb.ComposeTableNewFromLocale(context, locale, 0);
        if (_composeTable != null)
            _compose = Xkb.ComposeStateNew(_composeTable, 0);
    }

    /// <summary>The keymap a compositor sent (xkb_v1 text); null when it does not compile.</summary>
    public static XkbKeyboard FromText(byte* text)
    {
        void* context = Xkb.ContextNew(0);
        void* keymap = Xkb.KeymapNewFromString(context, text, Xkb.KeymapFormatTextV1, 0);
        if (keymap != null)
            return new XkbKeyboard(context, keymap);
        Xkb.ContextUnref(context);
        return null;
    }

    /// <summary>
    /// A keymap compiled from a layout, variant and options (the default rules and model: evdev, pc105), composing by
    /// <paramref name="locale"/>'s table (the environment's when null); null when it does not compile.
    /// </summary>
    public static XkbKeyboard FromNames(string layout, string variant = null, string options = null, string locale = null)
    {
        void* context = Xkb.ContextNew(0);
        byte* l = Utf8(layout), v = variant != null ? Utf8(variant) : null, o = options != null ? Utf8(options) : null;
        var names = new Xkb.RuleNames { Layout = l, Variant = v, Options = o };
        void* keymap = Xkb.KeymapNewFromNames(context, &names, 0);
        NativeMemory.Free(l);
        NativeMemory.Free(v);
        NativeMemory.Free(o);
        if (keymap != null)
            return new XkbKeyboard(context, keymap, locale);
        Xkb.ContextUnref(context);
        return null;
    }

    /// <summary>Whether the locale's compose table loaded: without one, dead keys type nothing.</summary>
    public bool Composes => _compose != null;

    /// <summary>The modifier and layout masks a Wayland compositor sends.</summary>
    public void UpdateMask(uint depressed, uint latched, uint locked, uint group) => Xkb.StateUpdateMask(_state, depressed, latched, locked, 0, 0, group);

    /// <summary>A key's own effect on the state (a modifier held or released), for a keyboard whose state no compositor reports: tests.</summary>
    public void UpdateKey(uint keycode, bool down) => Xkb.StateUpdateKey(_state, keycode, down ? Xkb.KeyDown : Xkb.KeyUp);

    public bool Repeats(uint keycode) => Xkb.KeymapKeyRepeats(_keymap, keycode) != 0;

    public UiModifiers Modifiers
        => (Xkb.StateModNameIsActive(_state, s_shift, Xkb.StateModsEffective) > 0 ? UiModifiers.Shift : 0)
           | (Xkb.StateModNameIsActive(_state, s_control, Xkb.StateModsEffective) > 0 ? UiModifiers.Control : 0)
           | (Xkb.StateModNameIsActive(_state, s_alt, Xkb.StateModsEffective) > 0 ? UiModifiers.Alt : 0)
           | (Xkb.StateModNameIsActive(_state, s_meta, Xkb.StateModsEffective) > 0 ? UiModifiers.Meta : 0);

    /// <summary>
    /// A key going down or up: the engine's key, the modifiers, and the text it types (0 for none). Going down, its keysym
    /// is fed to the compose state first: a dead key or a step of a sequence types nothing, the key that completes one types
    /// what it composes, and one that breaks a sequence types nothing.
    /// </summary>
    public (UiKey Key, UiModifiers Modifiers, int Text) Translate(uint keycode, bool down)
    {
        uint keysym = Xkb.StateKeyGetOneSym(_state, keycode);
        UiKey key = Keysyms.KeyOf(keysym);
        int text = Keysyms.TextOf(Xkb.KeysymToUtf32(keysym));
        if (down && _compose != null && Xkb.ComposeStateFeed(_compose, keysym) != Xkb.ComposeFeedIgnored)
        {
            switch (Xkb.ComposeStateGetStatus(_compose))
            {
                case Xkb.ComposeComposing:
                    text = 0;
                    break;
                case Xkb.ComposeComposed:
                    text = Composed();
                    Xkb.ComposeStateReset(_compose);
                    break;
                case Xkb.ComposeCancelled:
                    text = 0;
                    Xkb.ComposeStateReset(_compose);
                    break;
            }
        }
        return (key, Modifiers, text);
    }

    /// <summary>The first character a completed sequence makes.</summary>
    private int Composed()
    {
        byte* buffer = stackalloc byte[64];
        int length = Xkb.ComposeStateGetUtf8(_compose, buffer, 64);
        if (length > 0)
        {
            string text = Encoding.UTF8.GetString(buffer, Math.Min(length, 63));
            return Keysyms.TextOf((uint)char.ConvertToUtf32(text, 0));
        }
        return Keysyms.TextOf(Xkb.KeysymToUtf32(Xkb.ComposeStateGetOneSym(_compose)));
    }

    /// <summary>The locale compose tables are looked up by: LC_ALL, else LC_CTYPE, else LANG, else C (as xkbcommon's own lookup does).</summary>
    private static string Locale()
    {
        foreach (string name in (ReadOnlySpan<string>)["LC_ALL", "LC_CTYPE", "LANG"])
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                return value;
        }
        return "C";
    }

    private static byte* Utf8(string text)
    {
        int length = Encoding.UTF8.GetByteCount(text);
        var buffer = (byte*)NativeMemory.Alloc((nuint)length + 1);
        Encoding.UTF8.GetBytes(text, new Span<byte>(buffer, length));
        buffer[length] = 0;
        return buffer;
    }

    public void Dispose()
    {
        if (_compose != null)
            Xkb.ComposeStateUnref(_compose);
        if (_composeTable != null)
            Xkb.ComposeTableUnref(_composeTable);
        if (_state != null)
            Xkb.StateUnref(_state);
        if (_keymap != null)
            Xkb.KeymapUnref(_keymap);
        if (_context != null)
            Xkb.ContextUnref(_context);
        _compose = _composeTable = _state = _keymap = _context = null;
    }
}
