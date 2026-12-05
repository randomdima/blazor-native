using System.Runtime.CompilerServices;
using BlazorNative.Platform;

namespace BlazorNative.Tests;

internal static class TestEnvironment
{
    /// <summary>
    /// Apps the tests run, in this process and in processes of their own, keep their pipeline caches under build/test-results,
    /// not in the user's cache folder (Performance-Plan.md P27).
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PipelineCacheFolder.Variable)))
            Environment.SetEnvironmentVariable(PipelineCacheFolder.Variable, Repository.Path("build", "test-results", "pipeline-cache"));
    }
}
