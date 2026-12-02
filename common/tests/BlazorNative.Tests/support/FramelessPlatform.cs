using BlazorNative.Platform;
using BlazorNative.Vulkan;
using PixelRect = BlazorNative.Paint.PixelRect;

namespace BlazorNative.Tests;

/// <summary>A window the system draws no frame for, 400×300, recording what the frame asks of it.</summary>
internal sealed class FramelessPlatform : UiPlatform
{
    public Action<IUiInputSink> Script = _ => { };
    public UiWindowState WindowState = UiWindowState.Active;
    public (int X, int Y, int Width, int Height) Geometry;
    public int Grab;
    public int Moves, Minimised;
    public UiEdges Resized;
    public bool? Maximised;
    public (int X, int Y)? Menu;
    public UiCursor Cursor;
    public PixelRect? Opaque;
    public (int Width, int Height) Minimum;
    public (int Width, int Height) WindowSize = (400, 300);
    public float Ratio = 1;

    public FramelessPlatform() => Title = "Jane's notes";

    public override string Name => "frameless";
    public override UiSurface Surface => UiSurface.Wayland(1, 1);
    public override (int Width, int Height) Size => WindowSize;
    public override float DeviceScale => Ratio;
    public override bool DrawsNoFrame => true;
    public override UiWindowState State => WindowState;

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        Script(input);
        return true;
    }

    public override string Open(string app, int width, int height) => null;
    public override void SetWindowGeometry(int x, int y, int width, int height, int grab) => (Geometry, Grab) = ((x, y, width, height), grab);
    public override void SetOpaqueRegion(PixelRect? rect) => Opaque = rect;
    public override void BeginMove() => Moves++;
    public override void BeginResize(UiEdges edges) => Resized = edges;
    public override void Minimize() => Minimised++;
    public override void SetMaximized(bool maximized) => Maximised = maximized;
    public override void ShowWindowMenu(int x, int y) => Menu = (x, y);
    public override void SetCursor(UiCursor cursor) => Cursor = cursor;
    public override void SetMinimumSize(int width, int height) => Minimum = (width, height);
}
