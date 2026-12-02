using System.Diagnostics;
using System.Text;
using BlazorNative.Platform;

namespace BlazorNative.App;

/// <summary>
/// The process's way to its first frame by phase (Performance-Plan.md P9): each phase's milliseconds and the app thread's
/// JIT time inside them, printed once with the first frame. A phase is marked where it ends; the first runs from the
/// process's start to the first mark.
/// </summary>
/// <remarks>
/// The process's start time is the kernel's, in clock ticks (10 ms on Linux), so the first phase is that coarse; the
/// others are <see cref="Stopwatch"/>'s. On os.net the first phase runs from boot, as its suite reads it.
/// </remarks>
public static class UiStartup
{
    private static readonly List<(string Name, double Milliseconds, double JitMilliseconds)> s_phases = [];
    private static long s_last;
    private static TimeSpan s_lastJit;
    private static bool s_reported;

    /// <summary>Ends the phase <paramref name="name"/> now; nothing once the first frame was reported.</summary>
    public static void Mark(string name)
    {
        if (s_reported)
            return;
        long now = Stopwatch.GetTimestamp();
        TimeSpan jit = System.Runtime.JitInfo.GetCompilationTime(currentThread: true);
        double milliseconds = s_last == 0 ? SinceStartMilliseconds() : Stopwatch.GetElapsedTime(s_last, now).TotalMilliseconds;
        s_phases.Add((name, milliseconds, (jit - s_lastJit).TotalMilliseconds));
        (s_last, s_lastJit) = (now, jit);
    }

    /// <summary>
    /// Ends the last phase and prints, as <paramref name="app"/>, the time to the first frame with its phases and the JIT's
    /// methods and time on all threads; once a process.
    /// </summary>
    public static void FirstFrame(string app, string lastPhase)
    {
        if (s_reported)
            return;
        Mark(lastPhase);
        s_reported = true;
        double total = 0;
        var phases = new StringBuilder();
        foreach ((string name, double milliseconds, double jit) in s_phases)
        {
            total += milliseconds;
            phases.Append(phases.Length > 0 ? ", " : "").Append($"{name} {milliseconds:F0}");
            if (jit >= 0.5)
                phases.Append($" (JIT {jit:F0})");
        }
        Console.WriteLine($"{app}: startup: first frame {total:F0} ms after {StartName}: {phases} ms; " +
            $"JIT {System.Runtime.JitInfo.GetCompiledMethodCount()} methods in {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms on all threads");
    }

    /// <summary>What <see cref="SinceStartMilliseconds"/> counts from: boot on os.net, whose suite reads it so; else the process's start.</summary>
    internal static string StartName => UiPlatform.OnOsNet ? "boot" : "the process started";

    /// <summary>How long ago the process started: on os.net its uptime; elsewhere from the process's start time.</summary>
    internal static double SinceStartMilliseconds()
    {
        if (UiPlatform.OnOsNet)
            return Environment.TickCount64;
        using Process process = Process.GetCurrentProcess();
        return (DateTime.Now - process.StartTime).TotalMilliseconds;
    }

    /// <summary>"<i>N</i> ms after the process started" (after boot on os.net).</summary>
    internal static string SinceStart() => $"{SinceStartMilliseconds():F0} ms after {StartName}";
}
