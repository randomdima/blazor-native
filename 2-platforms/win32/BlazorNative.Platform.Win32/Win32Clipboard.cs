using System.Runtime.InteropServices;

namespace BlazorNative.Platform.Win32;

/// <summary>
/// The Windows clipboard as <c>CF_UNICODETEXT</c> (Cross-Platform-Plan.md X4), owned by the app's window. Synchronous: the
/// system copies the text when it is set and hands it over when asked. Never run (Tech-Debt W1).
/// </summary>
internal sealed unsafe partial class Win32Clipboard(nint window) : UiClipboard
{
    private const uint UnicodeText = 13, Moveable = 0x0002;

    public override void WriteText(string text)
    {
        text = (text ?? "").ReplaceLineEndings("\r\n");
        if (OpenClipboard(window) == 0)
            return;                                         // another window holds it open: the copy is lost
        try
        {
            EmptyClipboard();
            nint memory = GlobalAlloc(Moveable, (nuint)((text.Length + 1) * sizeof(char)));
            if (memory == 0)
                return;
            char* target = (char*)GlobalLock(memory);
            text.AsSpan().CopyTo(new Span<char>(target, text.Length));
            target[text.Length] = '\0';
            GlobalUnlock(memory);
            if (SetClipboardData(UnicodeText, memory) == 0)
                GlobalFree(memory);                         // else the system owns it
        }
        finally
        {
            CloseClipboard();
        }
    }

    public override ValueTask<string> ReadTextAsync()
    {
        if (IsClipboardFormatAvailable(UnicodeText) == 0 || OpenClipboard(window) == 0)
            return ValueTask.FromResult("");
        try
        {
            nint memory = GetClipboardData(UnicodeText);
            char* text = memory != 0 ? (char*)GlobalLock(memory) : null;
            if (text == null)
                return ValueTask.FromResult("");
            string result = new string(text);
            GlobalUnlock(memory);
            return ValueTask.FromResult(result);
        }
        finally
        {
            CloseClipboard();
        }
    }

    [LibraryImport("user32.dll")]
    private static partial int OpenClipboard(nint window);

    [LibraryImport("user32.dll")]
    private static partial int CloseClipboard();

    [LibraryImport("user32.dll")]
    private static partial int EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial int IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial int GlobalUnlock(nint memory);
}
