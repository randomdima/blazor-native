using System;

namespace BlazorNative.Vulkan
{
    /// <summary>
    /// Where a device's pipeline cache is kept between runs (Performance-Plan.md P27): bytes by key, placed by the platform
    /// (a per-user cache folder, the app's cache directory). The engine knows no paths; a platform with nowhere to keep them
    /// gives none, and the device then compiles its pipelines at every launch.
    /// </summary>
    /// <remarks>Called at startup and shutdown only, on the UI thread. Neither call throws: a store that fails loads nothing and saves nothing.</remarks>
    public interface IUiPipelineStore
    {
        /// <summary>The bytes last saved under <paramref name="key"/> (a file name's worth of letters, digits and dashes); null when there are none or they cannot be read.</summary>
        byte[] Load(string key);

        /// <summary>
        /// Replaces <paramref name="key"/>'s bytes with <paramref name="bytes"/> atomically: a later <see cref="Load"/>, in this
        /// process or another, sees the old bytes or the new, never part of them. False when they could not be written.
        /// </summary>
        bool Save(string key, ReadOnlySpan<byte> bytes);

        /// <summary>Where <paramref name="key"/>'s bytes are kept, for reports.</summary>
        string Describe(string key);
    }
}
