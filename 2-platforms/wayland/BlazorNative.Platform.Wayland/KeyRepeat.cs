namespace BlazorNative.Platform.Wayland;

/// <summary>
/// A held key's repeat, which a Wayland client does itself from <c>wl_keyboard.repeat_info</c>: the key repeats after the
/// delay, then at the rate; a rate of 0 or less turns repeating off. Times are <see cref="Environment.TickCount64"/>'s.
/// </summary>
internal sealed class KeyRepeat
{
    private int _rate, _delay;
    private long _next;

    /// <summary>The key repeating (an XKB keycode); 0 for none.</summary>
    public uint Key { get; private set; }

    /// <summary>The compositor's <c>repeat_info</c>: keys a second, milliseconds before the first repeat.</summary>
    public void Configure(int rate, int delay)
    {
        (_rate, _delay) = (rate, delay);
        if (rate <= 0)
            Key = 0;
    }

    /// <summary>Milliseconds between repeats at <paramref name="rate"/>: at least 1, so a rate above 1000 cannot spin; -1 for no repeat.</summary>
    public static int IntervalMilliseconds(int rate) => rate <= 0 ? -1 : Math.Max(1, 1000 / rate);

    /// <summary>A key went down: it repeats from <paramref name="now"/> plus the delay if it <paramref name="repeats"/> and repeating is on.</summary>
    public void Pressed(uint keycode, bool repeats, long now)
    {
        if (repeats && _rate > 0)
            (Key, _next) = (keycode, now + Math.Max(0, _delay));
    }

    /// <summary>A key went up: it stops repeating if it was the one.</summary>
    public void Released(uint keycode)
    {
        if (keycode == Key)
            Key = 0;
    }

    public void Stop() => Key = 0;

    /// <summary>How long a wait of <paramref name="timeout"/> milliseconds may last before the next repeat is due.</summary>
    public int Wait(int timeout, long now) => Key == 0 ? timeout : (int)Math.Clamp(_next - now, 0, timeout);

    /// <summary>Whether the key repeats at <paramref name="now"/>; the next repeat is then an interval later.</summary>
    public bool Due(long now)
    {
        if (Key == 0 || now < _next)
            return false;
        _next = now + IntervalMilliseconds(_rate);
        return true;
    }
}
