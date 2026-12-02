namespace BlazorNative.Platform.Win32;

/// <summary>
/// Keys from Windows' key and character messages, as the seam delivers them (<see cref="IUiInputSink.Key"/>): a key that
/// types a character is delivered with its <c>WM_CHAR</c> (<c>WM_SYSCHAR</c> with Alt), so it arrives with its text; a
/// named key, a Control shortcut and a key no character follows (Shift, F1, a dead key) at its <c>WM_KEYDOWN</c>.
/// </summary>
internal sealed class Win32KeyInput
{
    private UiKey _pendingKey;
    private bool _pending, _skipCharacter;
    private char _highSurrogate;

    /// <summary>
    /// <c>WM_KEYDOWN</c> or <c>WM_SYSKEYDOWN</c> of the virtual key <paramref name="vk"/>; <paramref name="characterFollows"/>:
    /// its <c>WM_CHAR</c> or <c>WM_SYSCHAR</c> is queued after it (<c>TranslateMessage</c> posted one).
    /// </summary>
    public void KeyDown(uint vk, UiModifiers modifiers, bool characterFollows, IUiInputSink sink, long now)
    {
        UiKey key = Win32Keys.KeyOf(vk);
        (_pending, _skipCharacter) = (false, false);
        if (Win32Keys.IsNamed(key))
            Deliver(sink, now, key, modifiers, 0);
        else if ((modifiers & UiModifiers.Control) != 0 && (modifiers & UiModifiers.Alt) == 0 && Win32Keys.ControlText(vk, (modifiers & UiModifiers.Shift) != 0) is var text && text != 0)
        {
            _skipCharacter = true;                          // its WM_CHAR is a control character
            Deliver(sink, now, UiKey.Other, modifiers, text);
        }
        else if (characterFollows)
            (_pendingKey, _pending) = (key, true);
        else
            Deliver(sink, now, key, modifiers, 0);
    }

    /// <summary><c>WM_CHAR</c> or <c>WM_SYSCHAR</c>: a UTF-16 unit, a surrogate pair's half kept until the other comes.</summary>
    public void Character(char unit, UiModifiers modifiers, IUiInputSink sink, long now)
    {
        int character = Win32Keys.Character(unit, ref _highSurrogate);
        if (character == 0 || _skipCharacter)
            return;
        bool control = character < 0x20 || character == 0x7F;
        if (control && !_pending)
            return;                                         // a named key's (Enter, Tab), delivered at its WM_KEYDOWN
        UiKey key = character == ' ' ? UiKey.Space : _pending ? _pendingKey : UiKey.Other;
        _pending = false;
        if (control)
            Deliver(sink, now, key, modifiers, 0);          // Ctrl+[ and the like: a key that types nothing
        else
            Deliver(sink, now, key, Win32Keys.TextModifiers(modifiers), character);
    }

    /// <summary><c>WM_KEYUP</c> or <c>WM_SYSKEYUP</c>.</summary>
    public static void KeyUp(uint vk, UiModifiers modifiers, IUiInputSink sink, long now) => Deliver(sink, now, Win32Keys.KeyOf(vk), modifiers, 0, down: false);

    private static void Deliver(IUiInputSink sink, long now, UiKey key, UiModifiers modifiers, int text, bool down = true)
    {
        if (sink == null)
            return;
        sink.Taken(now);
        sink.Key(key, modifiers, text, down);
    }
}
