#!/usr/bin/env -S dotnet run --file
// Lists the Wayland compositor's globals with their versions, and each output's geometry, modes (refresh in mHz),
// scale and name: what a window here can bind and the display rates it may be paced at. No wayland-info is installed
// on this machine; this reaches libwayland-client through function pointers.
//
//   2-platforms/wayland/tools/wayland-info.cs

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

unsafe
{
    nint wl = NativeLibrary.Load("libwayland-client.so.0");
    var connect = (delegate* unmanaged<byte*, nint>)NativeLibrary.GetExport(wl, "wl_display_connect");
    var addListener = (delegate* unmanaged<nint, nint*, nint, int>)NativeLibrary.GetExport(wl, "wl_proxy_add_listener");
    var roundtrip = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(wl, "wl_display_roundtrip");
    Wayland.MarshalArrayFlags = (delegate* unmanaged<nint, uint, nint, uint, uint, long*, nint>)NativeLibrary.GetExport(wl, "wl_proxy_marshal_array_flags");
    Wayland.GetVersion = (delegate* unmanaged<nint, uint>)NativeLibrary.GetExport(wl, "wl_proxy_get_version");

    nint display = connect(null);
    if (display == 0)
    {
        Console.Error.WriteLine("wayland-info: no Wayland display (WAYLAND_DISPLAY)");
        return 1;
    }
    nint registry = Wayland.Request(display, 1, NativeLibrary.GetExport(wl, "wl_registry_interface"), [0]);
    // Listener tables are read by the library for the proxy's lifetime: native memory, never freed.
    nint* registryListener = (nint*)NativeMemory.Alloc(2, (nuint)sizeof(nint));
    registryListener[0] = (nint)(delegate* unmanaged<nint, nint, uint, byte*, uint, void>)&Wayland.Global;
    registryListener[1] = (nint)(delegate* unmanaged<nint, nint, uint, void>)&Wayland.GlobalRemove;
    addListener(registry, registryListener, 0);
    roundtrip(display);
    nint outputInterface = NativeLibrary.GetExport(wl, "wl_output_interface");
    byte* outputName = (byte*)Marshal.StringToCoTaskMemUTF8("wl_output");
    foreach ((uint name, uint version) in Wayland.Outputs)
    {
        uint bound = Math.Min(version, 4);
        nint output = Wayland.Request(registry, 0, outputInterface, [name, (long)outputName, bound, 0], bound);
        nint* listener = (nint*)NativeMemory.Alloc(6, (nuint)sizeof(nint));
        listener[0] = (nint)(delegate* unmanaged<nint, nint, int, int, int, int, int, byte*, byte*, int, void>)&Wayland.Geometry;
        listener[1] = (nint)(delegate* unmanaged<nint, nint, uint, int, int, int, void>)&Wayland.Mode;
        listener[2] = (nint)(delegate* unmanaged<nint, nint, void>)&Wayland.Done;
        listener[3] = (nint)(delegate* unmanaged<nint, nint, int, void>)&Wayland.Scale;
        listener[4] = (nint)(delegate* unmanaged<nint, nint, byte*, void>)&Wayland.Name;
        listener[5] = (nint)(delegate* unmanaged<nint, nint, byte*, void>)&Wayland.Description;
        addListener(output, listener, 0);
        Console.WriteLine($"output {name}:");
        roundtrip(display);
    }
    return 0;
}

static unsafe class Wayland
{
    public static delegate* unmanaged<nint, uint, nint, uint, uint, long*, nint> MarshalArrayFlags;
    public static delegate* unmanaged<nint, uint> GetVersion;
    public static readonly List<(uint Name, uint Version)> Outputs = [];

    /// <remarks>A <c>union wl_argument</c> is eight bytes; the library writes a new object's proxy into its argument.</remarks>
    public static nint Request(nint proxy, uint opcode, nint created, long[] arguments, uint? version = null)
    {
        fixed (long* array = arguments)
            return MarshalArrayFlags(proxy, opcode, created, version ?? GetVersion(proxy), 0, array);
    }

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text);

    [UnmanagedCallersOnly]
    public static void Global(nint data, nint registry, uint name, byte* kind, uint version)
    {
        string interfaceName = Text(kind);
        Console.WriteLine($"global {name}: {interfaceName} v{version}");
        if (interfaceName == "wl_output")
            Outputs.Add((name, version));
    }

    [UnmanagedCallersOnly]
    public static void GlobalRemove(nint data, nint registry, uint name) { }

    [UnmanagedCallersOnly]
    public static void Geometry(nint data, nint output, int x, int y, int width, int height, int subpixel, byte* make, byte* model, int transform) =>
        Console.WriteLine($"  at {x},{y}, {width}x{height} mm, {Text(make)} {Text(model)}");

    [UnmanagedCallersOnly]
    public static void Mode(nint data, nint output, uint flags, int width, int height, int refresh) =>
        Console.WriteLine($"  mode {width}x{height} at {refresh} mHz{((flags & 1) != 0 ? " (current)" : "")}");

    [UnmanagedCallersOnly]
    public static void Done(nint data, nint output) { }

    [UnmanagedCallersOnly]
    public static void Scale(nint data, nint output, int factor) => Console.WriteLine($"  scale {factor}");

    [UnmanagedCallersOnly]
    public static void Name(nint data, nint output, byte* name) => Console.WriteLine($"  name {Text(name)}");

    [UnmanagedCallersOnly]
    public static void Description(nint data, nint output, byte* description) => Console.WriteLine($"  description {Text(description)}");
}
