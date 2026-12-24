using System.Runtime.InteropServices;

namespace BlazorNative.Platform;

/// <summary>The libc calls the Linux platforms (Wayland, X11) make: their waits, a keymap's memory, a wake-up eventfd, the clipboard's pipes; and the environment the Vulkan loader reads.</summary>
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

    public const short PollErr = 8, PollHup = 16;
    public const int OCloexec = 0x80000, ONonblock = 0x800;
    public const int EAgain = 11, EIntr = 4;

    [LibraryImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    public static partial int Pipe2(int* fds, int flags);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    public static partial nint Read(int fd, void* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    public static partial nint Write(int fd, void* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "close")]
    public static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetEnv(string name, string value, int overwrite);

    [LibraryImport("libc", EntryPoint = "unsetenv", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int UnsetEnv(string name);

    [LibraryImport("libc", EntryPoint = "free")]
    public static partial void Free(void* pointer);
}

/// <summary>libxkbcommon, which both Linux platforms load: Wayland for its keymaps and compose tables, X11 for keysyms' text.</summary>
internal static partial class XkbCommon
{
    public const string Library = "libxkbcommon.so.0";

    [LibraryImport(Library, EntryPoint = "xkb_keysym_to_utf32")]
    public static partial uint KeysymToUtf32(uint keysym);

    /// <summary>The startup check's line for the library: it is needed for what <paramref name="purpose"/> says.</summary>
    public static UiRequirement Requirement(string purpose, LinuxPackages.Family family)
        => LinuxPackages.Library("libxkbcommon", Library, "xkbcommon", purpose, family);
}
