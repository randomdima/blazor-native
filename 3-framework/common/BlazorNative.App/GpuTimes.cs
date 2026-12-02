using BlazorNative.Vulkan;

namespace BlazorNative.App;

/// <summary>
/// The GPU's time for a run of frames (Performance-Plan.md P12), from the renderer's timestamps: each frame's is read some
/// frames later, so <see cref="Take"/> after every frame gathers all but the last few. Allocates nothing per frame.
/// </summary>
public sealed class GpuTimes
{
    private readonly UiRenderer _renderer;
    private readonly double[] _totals, _clears;
    private int _count, _read;

    /// <summary>Starts timing <paramref name="renderer"/>'s frames, for up to <paramref name="frames"/> of them.</summary>
    public GpuTimes(UiRenderer renderer, int frames)
    {
        _renderer = renderer;
        Supported = renderer.MeasureGpu();
        (_totals, _clears) = (new double[frames], new double[frames]);
        _read = renderer.GpuTimesRead;
    }

    /// <summary>False where the device's queue has no timestamps: nothing is gathered.</summary>
    public bool Supported { get; }

    public int Count => _count;

    /// <summary>Gathers the frame whose time was read since the last call, if any.</summary>
    public void Take()
    {
        if (_renderer.GpuTimesRead == _read || _count == _totals.Length)
            return;
        _read = _renderer.GpuTimesRead;
        GpuFrameTime time = _renderer.LastGpuTime;
        (_totals[_count], _clears[_count]) = (time.Total, time.Clear);
        _count++;
    }

    /// <summary>The frames' median, as the time a frame takes: what <see cref="Summary"/> leads with.</summary>
    public double Median => _count == 0 ? double.NaN : Sorted(_totals)[_count / 2];

    /// <summary>"median M ms (p90 P, clear C)", the clear's median apart; why there is none, if none.</summary>
    public string Summary()
    {
        if (!Supported)
            return "not measured (the queue has no timestamps)";
        if (_count == 0)
            return "none read";
        double[] totals = Sorted(_totals), clears = Sorted(_clears);
        return $"median {totals[_count / 2]:F3} ms (p90 {totals[Math.Min(_count - 1, (int)(_count * 0.9))]:F3}, of which clear {clears[_count / 2]:F3}) over {_count} frames";
    }

    private double[] Sorted(double[] values)
    {
        double[] sorted = values[.._count];
        Array.Sort(sorted);
        return sorted;
    }
}
