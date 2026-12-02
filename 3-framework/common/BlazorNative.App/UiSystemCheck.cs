using BlazorNative.Platform;
using BlazorNative.Vulkan;
using Vortice.Vulkan;

namespace BlazorNative.App;

/// <summary>
/// The startup check of what an app's UI needs from the machine (Cross-Platform-Plan.md §9): a display (the platform's own
/// requirements), the fonts, and Vulkan with a GPU the renderer can use. What is missing is printed with how to get it,
/// for the OS and Linux distribution this runs on; with BLAZOR_NATIVE_CHECK=1, everything found is printed too. What fails
/// later, where the check cannot look (the window, the device, the swapchain), is reported the same way. os.net
/// (<see cref="UiPlatform.OsNetSystemData"/>) provides its display and Vulkan itself, and is not checked.
/// </summary>
public static class UiSystemCheck
{
    /// <summary>What the check allows: a window (or the screen), and Vulkan to draw with.</summary>
    public readonly record struct Result(bool Display, bool Vulkan);

    private static (bool Display, Task<(List<UiRequirement> Display, List<UiRequirement> Draw)> Needs)? s_begun;

    /// <summary>
    /// Starts the check on another thread, for <see cref="Run"/> to take: its Vulkan probe loads and starts the GPU drivers
    /// (20–30 ms), which can overlap the app loading its fonts and page (Performance-Plan.md P9). Nothing on os.net.
    /// </summary>
    public static void Begin(bool display = true)
    {
        if (s_begun == null && AppContext.GetData(UiPlatform.OsNetSystemData) == null)
            s_begun = (display, Task.Run(() => Find(display)));
    }

    /// <summary>The check, begun here unless <see cref="Begin"/> began it; prints what is missing, as <paramref name="app"/>.</summary>
    public static Result Run(string app, bool display = true)
    {
        if (AppContext.GetData(UiPlatform.OsNetSystemData) != null)
            return new Result(true, true);
        // A begun probe is waited for whatever it checked: two probes at once would initialise Vortice's loader together.
        var begun = s_begun;
        s_begun = null;
        var begunNeeds = begun?.Needs.GetAwaiter().GetResult();
        (List<UiRequirement> displayNeeds, List<UiRequirement> drawNeeds) = begun?.Display == display ? begunNeeds.Value : Find(display);
        bool verbose = Environment.GetEnvironmentVariable("BLAZOR_NATIVE_CHECK") == "1";
        foreach (UiRequirement need in displayNeeds.Concat(drawNeeds))
        {
            if (need.State != UiRequirementState.Met || verbose)
                Report(app, need);
        }
        return new Result(displayNeeds.All(n => n.State != UiRequirementState.Missing), drawNeeds.All(n => n.State != UiRequirementState.Missing));
    }

    /// <summary>Prints <paramref name="need"/> as <paramref name="app"/>: what is missing with its fix, or what was found.</summary>
    public static void Report(string app, UiRequirement need) => Console.WriteLine(Format(app, need));

    /// <summary>The line <see cref="Report"/> prints.</summary>
    public static string Format(string app, UiRequirement need) => need.State == UiRequirementState.Met
        ? $"{app}: found {need.What}: {need.Found}"
        : $"{app}: {(need.State == UiRequirementState.Missing ? "missing" : "warning")}: {need.What}: {need.Found}{(need.Fix != null ? "; to fix, " + need.Fix : "")}";

    /// <summary>The window the check could not foresee failing to open (a compositor that refuses it), with the platform's <paramref name="fix"/>.</summary>
    public static UiRequirement WindowFailure(string reason, string fix) => new("a window", UiRequirementState.Missing, reason, fix);

    /// <summary>A Vulkan device that failed to be made after the check passed (vkCreateInstance, vkCreateDevice), with the fix for this machine.</summary>
    public static UiRequirement DeviceFailure(VulkanException failure) => DeviceFailure(failure, OperatingSystem.IsWindows(), FamilyHere);

    /// <summary>What <paramref name="failure"/> means, with the fix for Windows or the Linux <paramref name="family"/>; none on os.net.</summary>
    public static UiRequirement DeviceFailure(VulkanException failure, bool windows, LinuxPackages.Family? family)
        => new("a Vulkan device", UiRequirementState.Missing, failure.Message, family == null ? null
            : failure.Result is VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory ? "free memory: close other apps that use the GPU"
            : Driver(windows, family.Value).Replace("install the current", "update to the current"));

    /// <summary>A swapchain that could not be made on the window (the queue cannot present to it), with the driver's fix for this machine.</summary>
    public static UiRequirement ScreenFailure(string reason)
        => new("a screen", UiRequirementState.Missing, reason, FamilyHere is { } family ? Driver(OperatingSystem.IsWindows(), family) : null);

    /// <summary>This machine's Linux family for a fix; null on os.net, which brings its own Vulkan and names no fixes.</summary>
    private static LinuxPackages.Family? FamilyHere => AppContext.GetData(UiPlatform.OsNetSystemData) != null ? null : LinuxPackages.Current;

    private static string Driver(bool windows, LinuxPackages.Family family) => windows
        ? "install the current graphics driver from your GPU's maker (AMD, NVIDIA or Intel); it brings Vulkan"
        : LinuxPackages.Install("vulkan-driver", family) + (family is LinuxPackages.Family.Flatpak or LinuxPackages.Family.NixOS ? "" : " (for NVIDIA, install NVIDIA's driver)");

    private static (List<UiRequirement> Display, List<UiRequirement> Draw) Find(bool display)
    {
        List<UiRequirement> displayNeeds = display ? DisplayRequirements() : [];
        UiSurface surface = display ? SurfaceOf(UiHost.DesktopPlatform) : null;
        return (displayNeeds, [Fonts(UiHost.DefaultFonts), .. Evaluate(VulkanSupport.Probe(surface), surface != null, OperatingSystem.IsWindows(), LinuxPackages.Current)]);
    }

    private static List<UiRequirement> DisplayRequirements()
    {
        if (UiHost.DesktopPlatform == null)
        {
            return
            [
                new UiRequirement("a desktop session", UiRequirementState.Missing, "neither WAYLAND_DISPLAY nor DISPLAY is set",
                    LinuxPackages.Current == LinuxPackages.Family.Flatpak ? LinuxPackages.FlatpakSocket("wayland") : "run the app from a terminal of a desktop session"),
            ];
        }
        using UiPlatform platform = UiHost.CreatePlatform(out string reason);
        return platform == null
            ? [new UiRequirement("the display platform", UiRequirementState.Missing, reason, "unpack the whole archive: every file must stay beside the app")]
            : [.. platform.Check()];
    }

    private static UiSurface SurfaceOf(string platform) => platform switch
    {
        "Wayland" => UiSurface.Wayland(0, 0),
        "Win32" => UiSurface.Win32(0, 0),
        "X11" => UiSurface.Xcb(0, 0),
        "Android" => UiSurface.Android(0),
        _ => null,
    };

    public static UiRequirement Fonts(string directory)
        => Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.ttf").Any()
            ? UiRequirement.Met("fonts", directory)
            : new UiRequirement("fonts", UiRequirementState.Missing, $"no fonts in {directory}", "unpack the whole archive: the fonts folder must stay beside the app");

    /// <summary>What <paramref name="support"/> means for the renderer, with fixes for Windows or the Linux <paramref name="family"/>.</summary>
    public static List<UiRequirement> Evaluate(VulkanSupport support, bool present, bool windows, LinuxPackages.Family family)
    {
        string driver = Driver(windows, family);
        if (!support.LoaderFound)
        {
            return [new UiRequirement("Vulkan", UiRequirementState.Missing, $"{VulkanSupport.LoaderName} is not installed",
                windows ? driver : LinuxPackages.Install("vulkan-loader", family) + ", and your GPU's Vulkan driver")];
        }
        if (support.Problem != null)
            return [new UiRequirement("Vulkan", UiRequirementState.Missing, support.Problem, driver)];
        var needs = new List<UiRequirement>();
        string update = windows ? driver : LinuxPackages.Update("vulkan-loader", family);
        if (!support.LoaderVulkan11)
            needs.Add(new UiRequirement("Vulkan 1.1", UiRequirementState.Missing, $"the Vulkan loader is {support.LoaderVersionText}", update));
        else
            needs.Add(UiRequirement.Met("Vulkan", support.LoaderVersionText));
        // The loader lists the surface extensions only from its drivers (Engineering-Notes.md): with none, the GPU line says why.
        if (support.MissingExtensions.Count > 0 && support.Gpus.Count > 0)
            needs.Add(new UiRequirement("Vulkan for windows", UiRequirementState.Missing, $"the loader lacks {string.Join(", ", support.MissingExtensions)}", update));
        VulkanGpu gpu = support.Gpus.Where(g => g.Usable(present)).OrderBy(g => g.Software).FirstOrDefault();
        if (support.Gpus.Count == 0)
            needs.Add(new UiRequirement("a GPU", UiRequirementState.Missing, "Vulkan finds no GPU: no Vulkan driver is installed", driver));
        else if (gpu == null)
        {
            string reasons = string.Join("; ", support.Gpus.Select(g => $"{g.Name}: {Lacks(g, present)}"));
            needs.Add(new UiRequirement("a GPU", UiRequirementState.Missing, "no GPU can draw the UI (" + reasons + ")", driver.Replace("install the current", "update to the current")));
        }
        else if (gpu.Software)
            needs.Add(new UiRequirement("a GPU", UiRequirementState.Warning, $"only {gpu.Name}, which draws on the CPU: slow", driver));
        else
            needs.Add(UiRequirement.Met("a GPU", $"{gpu.Name} (Vulkan {gpu.Version})"));
        return needs;
    }

    private static string Lacks(VulkanGpu gpu, bool present)
    {
        var lacks = new List<string>();
        if (!gpu.Vulkan11)
            lacks.Add($"Vulkan {gpu.Version}, 1.1 is needed");
        if (!gpu.Graphics)
            lacks.Add("no graphics queue");
        if (present && !gpu.Swapchain)
            lacks.Add("no swapchain");
        return string.Join(", ", lacks);
    }
}
