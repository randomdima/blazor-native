namespace BlazorNative.Platform;

/// <summary>
/// Leaves Mesa's software driver (lavapipe) out of a Vulkan instance on Linux (Memory-Plan.md ME17): the loader opens every
/// installed driver to list devices and keeps it for the process's life, though the app draws on the GPU.
/// </summary>
internal static class SoftwareVulkan
{
    private const string Disable = "VK_LOADER_DRIVERS_DISABLE", Lavapipe = "*lvp*";

    /// <summary>The variables a user or a test chooses drivers with: one set, the choice is theirs.</summary>
    private static readonly string[] Choices = ["VK_DRIVER_FILES", "VK_ADD_DRIVER_FILES", "VK_ICD_FILENAMES", "VK_LOADER_DRIVERS_SELECT", Disable];

    /// <summary>
    /// <paramref name="create"/>'s device from the installed drivers but lavapipe, else, when they give none
    /// (<paramref name="failed"/>), from every driver. With a <paramref name="preferred"/> device named, from every driver.
    /// </summary>
    /// <remarks>
    /// The loader reads the process's environment, which <see cref="Environment.SetEnvironmentVariable(string, string)"/>
    /// does not change on Unix. The variable is set only while the instance is made, so no child process inherits it.
    /// </remarks>
    public static T Avoid<T>(string preferred, Func<T> create, Func<Exception, bool> failed)
    {
        if (!OperatingSystem.IsLinux() || UiPlatform.OnOsNet || preferred != null || Array.Exists(Choices, name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
            || Libc.SetEnv(Disable, Lavapipe, 1) != 0)
            return create();
        try
        {
            return create();
        }
        catch (Exception e) when (failed(e))
        {
        }
        finally
        {
            Libc.UnsetEnv(Disable);
        }
        return create();
    }
}
