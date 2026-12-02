using BlazorNative.Platform.Wayland;

namespace BlazorNative.Tests;

/// <summary>
/// The Wayland keyboard through xkbcommon's own state (Cross-Platform-Plan.md §8, Tech-Debt W11, W6): layouts built from
/// their names, Shift and AltGr levels, Caps Lock, and dead keys composing by the locale's table. Skipped where
/// libxkbcommon is not installed.
/// </summary>
public class XkbKeyboardTests
{
    // evdev key codes; XKB's are 8 more.
    private const uint Two = 3, Equal = 13, Q = 16, E = 18, Y = 21, A = 30, LeftShift = 42, Z = 44, Space = 57, CapsLock = 58, RightAlt = 100, Backspace = 14;

    private static XkbKeyboard Keyboard(string layout)
    {
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad("libxkbcommon.so.0", out _))
            return null;
        return XkbKeyboard.FromNames(layout, locale: "en_US.UTF-8");
    }

    /// <summary>The text a key types, with the modifier keys held (pressed into the state, as a compositor would report them).</summary>
    private static int Type(XkbKeyboard keyboard, uint key, params uint[] held)
    {
        foreach (uint modifier in held)
            keyboard.UpdateKey(modifier + 8, down: true);
        (_, _, int text) = keyboard.Translate(key + 8, down: true);
        foreach (uint modifier in held)
            keyboard.UpdateKey(modifier + 8, down: false);
        return text;
    }

    [Fact]
    public void AGermanLayoutTypesItsOwnCharactersOnEveryLevel()
    {
        using XkbKeyboard de = Keyboard("de");
        if (de == null)
            return;
        Assert.Equal('z', Type(de, Y));                             // QWERTZ
        Assert.Equal('y', Type(de, Z));
        Assert.Equal('"', Type(de, Two, LeftShift));
        Assert.Equal('@', Type(de, Q, RightAlt));                   // AltGr: the third level
        Assert.Equal('€', Type(de, E, RightAlt));
    }

    [Fact]
    public void ShiftIsAModifierAndAltGrIsNot()
    {
        using XkbKeyboard us = Keyboard("us");
        if (us == null)
            return;
        us.UpdateKey(LeftShift + 8, down: true);
        (UiKey key, UiModifiers modifiers, int text) = us.Translate(Two + 8, down: true);
        Assert.Equal(('@', UiModifiers.Shift), (text, modifiers));
        us.UpdateKey(LeftShift + 8, down: false);
        Assert.Equal(UiKey.Backspace, us.Translate(Backspace + 8, down: true).Key);
        Assert.Equal(0, us.Translate(Backspace + 8, down: true).Text);
        using XkbKeyboard de = Keyboard("de")!;
        de.UpdateKey(RightAlt + 8, down: true);
        Assert.Equal(UiModifiers.None, de.Translate(Q + 8, down: true).Modifiers);   // AltGr types, it is not Control+Alt
    }

    [Fact]
    public void CapsLockLocksTheShiftLevelOfLetters()
    {
        using XkbKeyboard us = Keyboard("us");
        if (us == null)
            return;
        us.UpdateKey(CapsLock + 8, down: true);
        us.UpdateKey(CapsLock + 8, down: false);
        Assert.Equal('A', Type(us, A));
        Assert.Equal('2', Type(us, Two));                           // not a letter: Caps Lock leaves it
    }

    [Fact]
    public void ADeadKeyTypesNothingAndTheNextKeyTypesTheComposedCharacter()
    {
        using XkbKeyboard de = Keyboard("de");
        if (de == null || !de.Composes)
            return;
        Assert.Equal(0, Type(de, Equal));                           // dead_acute
        Assert.Equal('é', Type(de, E));
        Assert.Equal(0, Type(de, Equal));
        Assert.Equal('\'', Type(de, Space));                        // a dead key then Space: en_US's table gives the apostrophe
        Assert.Equal(0, Type(de, Equal, LeftShift));                // dead_grave
        Assert.Equal('À', Type(de, A, LeftShift));
        Assert.Equal(0, Type(de, Equal));
        Assert.Equal(0, Type(de, Q));                               // no such sequence: cancelled, nothing typed
        Assert.Equal('q', Type(de, Q));                             // and the next key types again
    }
}
