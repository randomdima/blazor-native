using BlazorNative.App;
using BlazorNative.Platform;
using BlazorNative.Vulkan;
using Vortice.Vulkan;

namespace BlazorNative.Tests;

/// <summary>The startup check (Cross-Platform-Plan.md §9): what it makes of a machine's Vulkan, and the fixes it names.</summary>
public class SystemCheckTests
{
    private static readonly VulkanGpu Radeon = new("Radeon", new VkVersion(1, 4, 0), Software: false, Graphics: true, Swapchain: true);
    private static readonly VulkanGpu Llvmpipe = Radeon with { Name = "llvmpipe", Software = true };

    private static VulkanSupport Support(params VulkanGpu[] gpus) => new("libvulkan.so.1", new VkVersion(1, 4, 0), [], gpus, null);

    [Fact]
    public void AGpuWithVulkan11OrLaterIsUsed()
    {
        List<UiRequirement> needs = UiSystemCheck.Evaluate(Support(Llvmpipe, Radeon), present: true, windows: false, LinuxPackages.Family.Fedora);
        Assert.All(needs, n => Assert.Equal(UiRequirementState.Met, n.State));
        Assert.Contains(needs, n => n.Found == "Radeon (Vulkan 1.4.0)");
        Assert.Equal(UiRequirementState.Met, UiSystemCheck.Evaluate(Support(Radeon with { Api = new VkVersion(1, 1, 128) }), true, false, LinuxPackages.Family.Fedora)[^1].State);
    }

    [Fact]
    public void NoLoaderNamesThePackagesForTheDistribution()
    {
        var none = new VulkanSupport(null, default, [], [], null);
        UiRequirement fedora = Assert.Single(UiSystemCheck.Evaluate(none, true, false, LinuxPackages.Family.Fedora));
        Assert.Equal(UiRequirementState.Missing, fedora.State);
        Assert.Contains("sudo dnf install vulkan-loader", fedora.Fix);
        Assert.Contains("sudo apt install libvulkan1", UiSystemCheck.Evaluate(none, true, false, LinuxPackages.Family.Debian)[0].Fix);
        Assert.Contains("graphics driver", UiSystemCheck.Evaluate(none, true, true, LinuxPackages.Family.Unknown)[0].Fix);
    }

    [Fact]
    public void NoGpuOrAnOldOneIsMissingAndSoftwareOnlyAWarning()
    {
        UiRequirement noGpu = UiSystemCheck.Evaluate(Support(), true, false, LinuxPackages.Family.Arch)[^1];
        Assert.Equal(UiRequirementState.Missing, noGpu.State);
        Assert.Contains("sudo pacman -S vulkan-radeon vulkan-intel", noGpu.Fix);
        UiRequirement old = UiSystemCheck.Evaluate(Support(Radeon with { Api = new VkVersion(1, 0, 61) }), true, false, LinuxPackages.Family.Fedora)[^1];
        Assert.Equal(UiRequirementState.Missing, old.State);
        Assert.Contains("Vulkan 1.0.61, 1.1 is needed", old.Found);
        Assert.Equal(UiRequirementState.Warning, UiSystemCheck.Evaluate(Support(Llvmpipe), true, false, LinuxPackages.Family.Fedora)[^1].State);
    }

    [Fact]
    public void SurfaceExtensionsMissingWithoutADriverReportOnlyTheDriver()
    {
        string[] surface = ["VK_KHR_surface", "VK_KHR_wayland_surface"];
        List<UiRequirement> noDriver = UiSystemCheck.Evaluate(Support() with { MissingExtensions = surface }, true, false, LinuxPackages.Family.Fedora);
        UiRequirement missing = Assert.Single(noDriver, n => n.State != UiRequirementState.Met);
        Assert.Equal("a GPU", missing.What);
        Assert.Contains("mesa-vulkan-drivers", missing.Fix);
        List<UiRequirement> oldLoader = UiSystemCheck.Evaluate(Support(Radeon) with { MissingExtensions = surface }, true, false, LinuxPackages.Family.Fedora);
        Assert.Contains(oldLoader, n => n.What == "Vulkan for windows" && n.State == UiRequirementState.Missing);
    }

    [Fact]
    public void AGpuWithoutASwapchainDrawsOnlyOffTheScreen()
    {
        VulkanSupport support = Support(Radeon with { Swapchain = false });
        Assert.Equal(UiRequirementState.Missing, UiSystemCheck.Evaluate(support, present: true, false, LinuxPackages.Family.Fedora)[^1].State);
        Assert.Equal(UiRequirementState.Met, UiSystemCheck.Evaluate(support, present: false, false, LinuxPackages.Family.Fedora)[^1].State);
    }

    [Theory]
    [InlineData("NAME=\"Fedora Linux\"\nID=fedora\n", LinuxPackages.Family.Fedora)]
    [InlineData("ID=ubuntu\nID_LIKE=debian\n", LinuxPackages.Family.Debian)]
    [InlineData("ID=linuxmint\nID_LIKE=\"ubuntu debian\"\n", LinuxPackages.Family.Debian)]
    [InlineData("ID=endeavouros\nID_LIKE=arch\n", LinuxPackages.Family.Arch)]
    [InlineData("ID=\"opensuse-tumbleweed\"\nID_LIKE=\"opensuse suse\"\n", LinuxPackages.Family.Suse)]
    [InlineData("ID=nixos\n", LinuxPackages.Family.NixOS)]
    [InlineData("ID=gentoo\n", LinuxPackages.Family.Unknown)]
    public void DistributionsAreKnownByTheirOsRelease(string osRelease, LinuxPackages.Family family) => Assert.Equal(family, LinuxPackages.FamilyOf(osRelease));

    private const string Silverblue = "NAME=\"Fedora Linux\"\nID=fedora\nVARIANT_ID=silverblue\n";
    private const string Toolbox = "NAME=\"Fedora Linux\"\nID=fedora\nVARIANT_ID=toolbx\n";
    private const string FreedesktopRuntime = "NAME=\"Freedesktop SDK\"\nID=org.freedesktop.platform\n";

    [Theory]
    [InlineData(Silverblue, new[] { LinuxPackages.OstreeBooted }, LinuxPackages.Family.FedoraAtomic)]
    [InlineData(Silverblue, new string[0], LinuxPackages.Family.Fedora)]
    [InlineData(Toolbox, new[] { LinuxPackages.OstreeBooted, "/run/.containerenv" }, LinuxPackages.Family.Fedora)]
    [InlineData("ID=endless\nID_LIKE=debian\n", new[] { LinuxPackages.OstreeBooted }, LinuxPackages.Family.Unknown)]
    [InlineData(FreedesktopRuntime, new[] { LinuxPackages.FlatpakInfo }, LinuxPackages.Family.Flatpak)]
    [InlineData(Silverblue, new[] { LinuxPackages.FlatpakInfo, LinuxPackages.OstreeBooted }, LinuxPackages.Family.Flatpak)]
    public void OstreeHostsContainersAndFlatpaksAreKnownByTheirMarkerFiles(string osRelease, string[] files, LinuxPackages.Family family)
        => Assert.Equal(family, LinuxPackages.FamilyOf(osRelease, files.Contains));

    [Fact]
    public void AnUnknownDistributionGetsEveryFamilysPackageName()
        => Assert.Equal("install your distribution's package for it (Fedora: libxkbcommon; Debian, Ubuntu: libxkbcommon0; Arch: libxkbcommon; nixpkgs: libxkbcommon)",
            LinuxPackages.Install("xkbcommon", LinuxPackages.Family.Unknown));

    [Fact]
    public void FedoraAtomicLayersWithRpmOstreeOrInstallsInAToolbox()
    {
        var none = new VulkanSupport(null, default, [], [], null);
        string fix = UiSystemCheck.Evaluate(none, true, false, LinuxPackages.Family.FedoraAtomic)[0].Fix;
        Assert.Contains("rpm-ostree install vulkan-loader, then reboot (or add --apply-live)", fix);
        Assert.Contains("toolbox", fix);
        Assert.DoesNotContain("install it: sudo dnf", fix);
        Assert.Contains("rpm-ostree upgrade", UiSystemCheck.Evaluate(Support(Radeon) with { LoaderVersion = new VkVersion(1, 0, 0) }, true, false, LinuxPackages.Family.FedoraAtomic)[0].Fix);
    }

    [Fact]
    public void NixOSNamesNixpkgsAttributesAndTheGraphicsOption()
    {
        Assert.Contains("nixpkgs' vulkan-loader", UiSystemCheck.Evaluate(new VulkanSupport(null, default, [], [], null), true, false, LinuxPackages.Family.NixOS)[0].Fix);
        Assert.Contains("programs.nix-ld.libraries", LinuxPackages.Install("wayland-client", LinuxPackages.Family.NixOS));
        Assert.Contains("nixpkgs' wayland", LinuxPackages.Install("wayland-client", LinuxPackages.Family.NixOS));
        string driver = UiSystemCheck.Evaluate(Support(), true, false, LinuxPackages.Family.NixOS)[^1].Fix;
        Assert.Contains("hardware.graphics.enable = true;", driver);
        Assert.DoesNotContain("NVIDIA", driver);
    }

    [Fact]
    public void AFlatpakIsToldItsManifestsPermissionsNotAPackageManager()
    {
        string driver = UiSystemCheck.Evaluate(Support(Llvmpipe), true, false, LinuxPackages.Family.Flatpak)[^1].Fix;
        Assert.Contains("--device=dri", driver);
        Assert.Contains("org.freedesktop.Platform.GL.default", driver);
        Assert.Contains("org.freedesktop.Platform", LinuxPackages.Install("xkbcommon", LinuxPackages.Family.Flatpak));
        Assert.Contains("--socket=wayland", LinuxPackages.FlatpakSocket("wayland"));
        Assert.All(new[] { driver, LinuxPackages.Install("vulkan-loader", LinuxPackages.Family.Flatpak) },
            fix => Assert.DoesNotMatch("dnf|apt|pacman|zypper", fix));
    }

    [Fact]
    public void ADeviceThatFailsAfterTheCheckIsReportedWithTheDriversFix()
    {
        UiRequirement failed = UiSystemCheck.DeviceFailure(new VulkanException("vkCreateDevice failed: ErrorInitializationFailed", VkResult.ErrorInitializationFailed),
            windows: false, LinuxPackages.Family.FedoraAtomic);
        Assert.Equal("test: missing: a Vulkan device: vkCreateDevice failed: ErrorInitializationFailed; to fix, install it in a toolbox and run the app there (sudo dnf install mesa-vulkan-drivers), " +
            "or layer it on the system: rpm-ostree install mesa-vulkan-drivers, then reboot (or add --apply-live) (for NVIDIA, install NVIDIA's driver)", UiSystemCheck.Format("test", failed));
        Assert.Contains("close other apps", UiSystemCheck.DeviceFailure(new VulkanException("vkCreateDevice failed", VkResult.ErrorOutOfDeviceMemory), false, LinuxPackages.Family.Fedora).Fix);
        Assert.Contains("update to the current graphics driver", UiSystemCheck.DeviceFailure(new VulkanException("vkCreateInstance failed", VkResult.ErrorIncompatibleDriver), true, LinuxPackages.Family.Unknown).Fix);
        Assert.Null(UiSystemCheck.DeviceFailure(new VulkanException("vkCreateInstance failed", VkResult.ErrorIncompatibleDriver), false, null).Fix);
    }

    [Fact]
    public void AWindowTheCompositorRefusesIsReportedWithThePlatformsFix()
        => Assert.Equal("test: missing: a window: no display: the Wayland compositor did not configure the window; to fix, use another compositor",
            UiSystemCheck.Format("test", UiSystemCheck.WindowFailure("no display: the Wayland compositor did not configure the window", "use another compositor")));

    [Fact]
    public void MissingFontsAreMissing()
        => Assert.Equal(UiRequirementState.Missing, UiSystemCheck.Fonts(Path.Combine(Path.GetTempPath(), "no-fonts-here")).State);
}

/// <summary>The check begun on another thread (Performance-Plan.md P9); with the tests that make devices, as it probes Vulkan.</summary>
[Collection(TextPorts.Collection)]
public class BegunSystemCheckTests
{
    [Fact]
    public void ACheckBegunEarlierGivesWhatRunWouldAndOneOfAnotherKindIsMadeAgain()
    {
        UiSystemCheck.Result made = UiSystemCheck.Run("test", display: false);
        Assert.True(made.Vulkan);
        UiSystemCheck.Begin(display: false);
        Assert.Equal(made, UiSystemCheck.Run("test", display: false));
        UiSystemCheck.Begin(display: true);
        Assert.Equal(made, UiSystemCheck.Run("test", display: false));
    }
}
