using System.Diagnostics;
using System.Runtime.InteropServices;
using BlazorNative.App;
using BlazorNative.Dom;
using BlazorNative.Platform.Headless;
using BlazorNative.Text;
using BlazorNative.Vulkan;

namespace BlazorNative.Tests;

/// <summary>
/// The headless platform (Cross-Platform-Plan.md §9, 2026-12-04): found by name, it runs the host's loop with no window,
/// drawing frames off screen through Vulkan, and stops as a window's close does, on its time limit or on SIGTERM.
/// </summary>
[Collection(TextPorts.Collection)]
public class HeadlessTests
{
    [Fact]
    public void TheHeadlessPlatformIsFoundByItsName()
    {
        Assert.Equal(typeof(HeadlessPlatform), UiHost.PlatformType("Headless", out bool known));
        Assert.True(known);
    }

    [Theory]
    [InlineData("1280x800", 1280, 800)]
    [InlineData(" 640x480 ", 640, 480)]
    [InlineData("1280", 0, 0)]
    [InlineData("1280x", 0, 0)]
    [InlineData("0x800", 0, 0)]
    [InlineData("-5x800", 0, 0)]
    [InlineData("1280X800", 0, 0)]
    public void ASizeIsWidthByHeightInCssPx(string text, int width, int height)
    {
        bool valid = HeadlessPlatform.TryParseSize(text, out int parsedWidth, out int parsedHeight);
        Assert.Equal(width != 0, valid);
        if (valid)
            Assert.Equal((width, height), (parsedWidth, parsedHeight));
    }

    private static UiPage AnimatedPage()
    {
        var text = (TextPort)TextPorts.Vendored;
        return new UiPage("headless.html", """
            <!DOCTYPE html><html><head><style>
            body { margin: 0; }
            #box { width: 10px; height: 10px; background-color: #ff0000; }
            #bar { height: 10px; background-color: #0000ff; animation: grow 400ms linear infinite alternate; }
            @keyframes grow { from { width: 10px; } to { width: 150px; } }
            </style></head><body><div id="box"></div><div id="bar"></div></body></html>
            """, text, new GlyphCache(text));
    }

    /// <summary>Shows <paramref name="page"/> on <paramref name="platform"/> as <see cref="UiHost.Run"/> does, on lavapipe; the frames presented.</summary>
    private static int Show(HeadlessPlatform platform, UiPage page, int seconds)
    {
        int frames = 1;
        page.Presented += _ => frames++;
        int code = UiHost.WithDevice("headless-test", platform, page, "llvmpipe", (device, renderer) =>
        {
            using UiScreen screen = UiHost.OpenScreen(platform, device, renderer, mailbox: false, out string reason);
            Assert.Null(reason);
            UiHost.Show("headless-test", platform, device, renderer, screen, page, seconds, platform.Stopping);
            return 0;
        });
        Assert.Equal(0, code);
        return frames;
    }

    /// <summary>
    /// An animated page runs its second, paced by the platform's timer: many frames, never more than its rate allows, and
    /// the last frame, written as a PNG, is the page at the window's size.
    /// </summary>
    [Fact]
    public void AHeadlessRunDrawsFramesOffScreenUntilItsTimeIsUp()
    {
        if (RenderDevice.Get() is null)
            return;
        string png = Repository.Path("build", "test-results", "headless", "last-frame.png");
        Directory.CreateDirectory(Path.GetDirectoryName(png));
        File.Delete(png);
        using var platform = new HeadlessPlatform { FramePath = png };
        Assert.Null(platform.Open("headless-test", 200, 100));
        Assert.Equal((200, 100), platform.Size);
        var clock = Stopwatch.StartNew();
        int frames = Show(platform, AnimatedPage(), seconds: 1);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1, 30);
        Assert.InRange(frames, 5, HeadlessPlatform.FramesPerSecond + 2);
        (int width, int height, uint[] pixels) = Png.Read(png);
        Assert.Equal((200, 100), (width, height));
        Assert.Equal(0xFF0000u, pixels[5 * width + 5]);                // the box
        Assert.Equal(0x0000FFu, pixels[15 * width + 5]);               // the bar's start, at any width
        Assert.Equal(0xFFFFFFu, pixels[50 * width + 190]);             // the canvas
    }

    [Theory]
    [InlineData("click 10,20", true)]
    [InlineData(" wait 0 ; click 10.5,20.25; wait 500 ;", true)]
    [InlineData("click 10 20", false)]
    [InlineData("click -1,2", false)]
    [InlineData("wait -5", false)]
    [InlineData("wait 600001", false)]
    [InlineData("tap 1,2", false)]
    [InlineData("click 10,20 3; key Alt+ArrowLeft", true)]
    [InlineData("click 10,20 5", false)]
    [InlineData("key Alt+Other", false)]
    [InlineData("key Hyper+ArrowLeft", false)]
    [InlineData("key 7", true)]
    [InlineData("key Control+ab", false)]
    [InlineData("wheel 640,400 -3", true)]
    [InlineData("wheel 640,400 0", false)]
    [InlineData("wheel 640,400", false)]
    [InlineData("wheel 640,400 1.5", false)]
    public void AnInputScriptIsWaitsClicksKeysAndWheels(string script, bool valid)
    {
        Assert.Equal(valid, HeadlessStep.TryParse(script, out HeadlessStep[] steps));
        if (script.StartsWith("wheel", StringComparison.Ordinal))
        {
            if (valid)
                Assert.Equal([new HeadlessStep(HeadlessStepKind.Wheel, 0, 640, 400, Notches: -3)], steps);
        }
        else if (script == "click 10,20")
            Assert.Equal([new HeadlessStep(HeadlessStepKind.Click, 0, 10, 20)], steps);
        else if (script.StartsWith("click 10,20 3", StringComparison.Ordinal))
            Assert.Equal([new HeadlessStep(HeadlessStepKind.Click, 0, 10, 20, Button: 3), new HeadlessStep(HeadlessStepKind.Key, 0, 0, 0, Key: UiKey.ArrowLeft, Modifiers: UiModifiers.Alt)], steps);
        else if (script == "key 7")
            Assert.Equal([new HeadlessStep(HeadlessStepKind.Key, 0, 0, 0, Character: '7')], steps);
        else if (valid)
            Assert.Equal([new HeadlessStep(HeadlessStepKind.Wait, 0, 0, 0), new HeadlessStep(HeadlessStepKind.Click, 0, 10.5f, 20.25f), new HeadlessStep(HeadlessStepKind.Wait, 500, 0, 0)], steps);
    }

    /// <summary>A key names a character it types, upper case with Shift, beside its modifiers; a drag is a press, moves and a release apart.</summary>
    [Fact]
    public void AnInputScriptTypesCharactersWithModifiersAndDrags()
    {
        Assert.True(HeadlessStep.TryParse("key Control+a; key Shift+a; key Control++; down 10,20; move 30,20; up 30,20 2", out HeadlessStep[] steps));
        Assert.Equal([
            new HeadlessStep(HeadlessStepKind.Key, 0, 0, 0, Modifiers: UiModifiers.Control, Character: 'a'),
            new HeadlessStep(HeadlessStepKind.Key, 0, 0, 0, Modifiers: UiModifiers.Shift, Character: 'A'),
            new HeadlessStep(HeadlessStepKind.Key, 0, 0, 0, Modifiers: UiModifiers.Control, Character: '+'),
            new HeadlessStep(HeadlessStepKind.Down, 0, 10, 20),
            new HeadlessStep(HeadlessStepKind.Move, 0, 30, 20),
            new HeadlessStep(HeadlessStepKind.Up, 0, 30, 20, Button: 2)], steps);
        Assert.False(HeadlessStep.TryParse("move 1,2 0", out _));
    }

    /// <summary>
    /// The input script (Hosting-Model-Plan.md HM9) clicks after the first frame and its wait, at its point in CSS px scaled
    /// to the ratio: a checkbox there is checked by the time the run ends.
    /// </summary>
    [Fact]
    public void AScriptedClickReachesThePageAfterTheFirstFrame()
    {
        if (RenderDevice.Get() is null)
            return;
        using var platform = new HeadlessPlatform { Input = "wait 100; click 30,15" };
        Assert.Null(platform.Open("headless-test", 120, 80));
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("headless.html", """
            <!DOCTYPE html><html><head><style>
            body { margin: 0; }
            input { margin: 0; width: 40px; height: 20px; }
            </style></head><body><input id="box" type="checkbox"></body></html>
            """, text, new GlyphCache(text));
        Element box = page.Document.GetElementById("box");
        Assert.False(box.Control.Checked);
        page.Presented += _ =>
        {
            if (box.Control.Checked)
                platform.Close();
        };
        var clock = Stopwatch.StartNew();
        Show(platform, page, seconds: 10);
        Assert.True(box.Control.Checked);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.1, 9);                 // closed by the check, not the time limit
    }

    /// <summary>A stop request (a window's close, which SIGTERM makes) ends a run without a time limit.</summary>
    [Fact]
    public void AHeadlessRunWithoutATimeLimitEndsWhenAskedToStop()
    {
        if (RenderDevice.Get() is null)
            return;
        using var platform = new HeadlessPlatform();
        Assert.Null(platform.Open("headless-test", 120, 80));
        UiPage page = AnimatedPage();
        page.Presented += _ => platform.Close();
        var clock = Stopwatch.StartNew();
        Assert.True(Show(platform, page, seconds: 0) >= 2);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 30);
    }

    /// <summary>
    /// UiDemo in a process of its own, its platform chosen by its configuration from the environment (the alias
    /// BLAZOR_NATIVE_PLATFORM, then .NET's form): it runs headless, and exits 0 when its seconds are up and when SIGTERM stops
    /// it after its first frame, on whatever Vulkan device the machine has. The web mirror its startup offers is moved by
    /// BLAZOR_NATIVE_WEB_MIRROR, then turned off by .NET's form.
    /// </summary>
    [Fact]
    public void UiDemoRunsHeadlessAndExitsZeroOnItsTimeLimitAndOnSigterm()
    {
        if (OperatingSystem.IsWindows() || RenderDevice.Get() is null)
            return;
        (int code, string output) = RunUiDemo("1", terminate: false, new() { ["BLAZOR_NATIVE_PLATFORM"] = "Headless", ["BLAZOR_NATIVE_WEB_MIRROR"] = "127.0.0.1:0" });
        Assert.True(code == 0, output);
        Assert.Contains("uidemo: headless: 1280x800 CSS px at ratio 1", output);
        Assert.Contains("first frame presented", output);
        Assert.Contains("uidemo: web mirror at http://127.0.0.1:", output);

        (code, output) = RunUiDemo("", terminate: true, new() { ["BlazorNative__Platform"] = "Headless", ["BlazorNative__WebMirror__Enabled"] = "false" });
        Assert.True(code == 0, output);
        Assert.Contains("first frame presented", output);
        Assert.Contains("uidemo: web mirror off (BlazorNative:WebMirror:Enabled=false)", output);
    }

    private static (int Code, string Output) RunUiDemo(string arguments, bool terminate, Dictionary<string, string> environment)
    {
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new ProcessStartInfo(dotnet, $"\"{Path.Combine(AppContext.BaseDirectory, "uidemo.dll")}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string variable in (string[])[HeadlessPlatform.SizeVariable, HeadlessPlatform.FrameVariable, "BLAZOR_NATIVE_RATIO", "BLAZOR_NATIVE_PLATFORM", "BLAZOR_NATIVE_WEB_MIRROR"])
            start.Environment.Remove(variable);
        foreach ((string variable, string value) in environment)
            start.Environment[variable] = value;
        var output = new System.Text.StringBuilder();
        using var firstFrame = new ManualResetEventSlim();
        using var process = Process.Start(start);
        DataReceivedEventHandler line = (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (output)
                output.AppendLine(e.Data);
            if (e.Data.Contains("first frame presented", StringComparison.Ordinal))
                firstFrame.Set();
        };
        process.OutputDataReceived += line;
        process.ErrorDataReceived += line;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (terminate && firstFrame.Wait(TimeSpan.FromSeconds(60)))
            _ = kill(process.Id, 15);
        if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            process.Kill(true);
        process.WaitForExit();
        lock (output)
            return (process.ExitCode, output.ToString());
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
