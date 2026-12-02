using System.Runtime.InteropServices;

namespace BlazorNative.Platform;

/// <summary>
/// Something an app's UI needs from the machine, as a startup check found it: met, or missing (the app cannot show its UI),
/// or a warning (it can, worse); with what to do about it.
/// </summary>
public sealed record UiRequirement(string What, UiRequirementState State, string Found, string Fix = null)
{
    public static UiRequirement Met(string what, string found) => new UiRequirement(what, UiRequirementState.Met, found);
}

public enum UiRequirementState
{
    Met,
    Warning,
    Missing,
}

/// <summary>
/// The commands that install a Linux library or driver, for the distribution this runs on (by its os-release, an ostree
/// boot, a Flatpak sandbox); the common distributions' package names where it is not one of them.
/// </summary>
public static class LinuxPackages
{
    public enum Family
    {
        Unknown,
        Fedora,
        Debian,
        Arch,
        Suse,
        /// <summary>Fedora's image-based editions booted from ostree (Silverblue, Kinoite, CoreOS): packages are layered with rpm-ostree.</summary>
        FedoraAtomic,
        NixOS,
        /// <summary>Inside a Flatpak sandbox: its runtime and its manifest's permissions decide, not a package manager.</summary>
        Flatpak,
    }

    /// <summary>What the startup checks ask for, by the package each family calls it, and by nixpkgs' attribute.</summary>
    private static readonly Dictionary<string, (string Fedora, string Debian, string Arch, string Suse, string Nix)> s_packages = new()
    {
        ["vulkan-loader"] = ("vulkan-loader", "libvulkan1", "vulkan-icd-loader", "libvulkan1", "vulkan-loader"),
        ["vulkan-driver"] = ("mesa-vulkan-drivers", "mesa-vulkan-drivers", "vulkan-radeon vulkan-intel", "libvulkan_radeon libvulkan_intel", "mesa"),
        ["wayland-client"] = ("libwayland-client", "libwayland-client0", "wayland", "libwayland-client0", "wayland"),
        ["xkbcommon"] = ("libxkbcommon", "libxkbcommon0", "libxkbcommon", "libxkbcommon0", "libxkbcommon"),
        ["xcb"] = ("libxcb", "libxcb1", "libxcb", "libxcb1", "libxcb"),
    };

    /// <summary>Written by flatpak into every sandbox it starts.</summary>
    public const string FlatpakInfo = "/.flatpak-info";

    /// <summary>Present on a system booted from an ostree deployment.</summary>
    public const string OstreeBooted = "/run/ostree-booted";

    /// <summary>A podman container's (toolbox, distrobox) and a Docker container's marker: there the container's package manager installs.</summary>
    public static readonly string[] ContainerMarkers = ["/run/.containerenv", "/.dockerenv"];

    /// <summary>The family of the distribution an os-release file describes, by its ID and ID_LIKE.</summary>
    public static Family FamilyOf(string osRelease)
    {
        string ids = "";
        foreach (string line in (osRelease ?? "").Split('\n'))
        {
            if (line.StartsWith("ID=", StringComparison.Ordinal) || line.StartsWith("ID_LIKE=", StringComparison.Ordinal))
                ids += " " + line[(line.IndexOf('=') + 1)..].Trim('"', ' ', '\r');
        }
        string[] words = ids.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w is "fedora" or "rhel" or "centos"))
            return Family.Fedora;
        if (words.Any(w => w is "debian" or "ubuntu"))
            return Family.Debian;
        if (words.Any(w => w is "arch"))
            return Family.Arch;
        if (words.Any(w => w.StartsWith("opensuse", StringComparison.Ordinal) || w == "suse"))
            return Family.Suse;
        if (words.Any(w => w is "nixos"))
            return Family.NixOS;
        return Family.Unknown;
    }

    /// <summary>
    /// The family of a machine with <paramref name="osRelease"/>, on which <paramref name="exists"/> tells which of the
    /// marker files (<see cref="FlatpakInfo"/>, <see cref="OstreeBooted"/>, <see cref="ContainerMarkers"/>) are there.
    /// </summary>
    /// <remarks>
    /// A Flatpak's os-release is its runtime's, so the sandbox is looked for first. A container on an ostree host (a
    /// toolbox) installs with its own package manager, so only the host is rpm-ostree's; another ostree system's package
    /// manager does not install either, so it is unknown.
    /// </remarks>
    public static Family FamilyOf(string osRelease, Func<string, bool> exists)
    {
        if (exists(FlatpakInfo))
            return Family.Flatpak;
        Family family = FamilyOf(osRelease);
        if (!exists(OstreeBooted) || ContainerMarkers.Any(exists))
            return family;
        return family == Family.Fedora ? Family.FedoraAtomic : Family.Unknown;
    }

    /// <summary>This machine's family; unknown off Linux.</summary>
    public static Family Current
    {
        get
        {
            if (!OperatingSystem.IsLinux())
                return Family.Unknown;
            try
            {
                string osRelease = File.Exists("/etc/os-release") ? "/etc/os-release" : "/usr/lib/os-release";
                return FamilyOf(File.Exists(osRelease) ? File.ReadAllText(osRelease) : "", File.Exists);
            }
            catch (IOException)
            {
                return Family.Unknown;
            }
        }
    }

    /// <summary>How to install <paramref name="what"/> (a key of the table) on <paramref name="family"/>.</summary>
    public static string Install(string what, Family family)
    {
        (string fedora, string debian, string arch, string suse, string nix) = s_packages[what];
        return family switch
        {
            Family.Fedora => $"install it: sudo dnf install {fedora}",
            Family.Debian => $"install it: sudo apt install {debian}",
            Family.Arch => $"install it: sudo pacman -S {arch}",
            Family.Suse => $"install it: sudo zypper install {suse}",
            Family.FedoraAtomic => $"install it in a toolbox and run the app there (sudo dnf install {fedora}), or layer it on the system: rpm-ostree install {fedora}, then reboot (or add --apply-live)",
            Family.NixOS when what == "vulkan-driver" => "enable the graphics drivers: hardware.graphics.enable = true; in configuration.nix (hardware.opengl.enable before NixOS 24.11), then nixos-rebuild switch",
            Family.NixOS => $"put nixpkgs' {nix} on the app's library path: add it to programs.nix-ld.libraries (with programs.nix-ld.enable = true), or its lib directory to LD_LIBRARY_PATH; environment.systemPackages alone does not",
            Family.Flatpak when what == "vulkan-driver" => "let the Flatpak use the GPU (--device=dri in its manifest's finish-args) and install its runtime's GL extension (flatpak update brings org.freedesktop.Platform.GL.default)",
            Family.Flatpak => "the Flatpak's runtime lacks it: build the app on org.freedesktop.Platform, or a runtime based on it (GNOME's, KDE's), which has it",
            _ => $"install your distribution's package for it (Fedora: {fedora}; Debian, Ubuntu: {debian}; Arch: {arch}; nixpkgs: {nix})",
        };
    }

    /// <summary>How to update <paramref name="what"/> (a key of the table) on <paramref name="family"/>, when the one there is too old.</summary>
    public static string Update(string what, Family family) => family switch
    {
        Family.FedoraAtomic => "update the system: rpm-ostree upgrade, then reboot (in a toolbox: sudo dnf upgrade)",
        Family.NixOS => "update nixpkgs and rebuild: sudo nixos-rebuild switch --upgrade",
        Family.Flatpak => "update the Flatpak's runtime: flatpak update",
        _ => Install(what, family).Replace("install it", "update it"),
    };

    /// <summary>How a Flatpak is given a display server's socket: <paramref name="socket"/> is wayland or x11.</summary>
    public static string FlatpakSocket(string socket)
        => $"let the Flatpak use the {socket} socket: --socket={socket} in its manifest's finish-args, or flatpak override --user --socket={socket} <app-id>";

    /// <summary>
    /// The startup check's line for the shared library <paramref name="file"/> (<paramref name="what"/>): met when it loads,
    /// else missing, with <paramref name="purpose"/> (null for none) and the command that installs <paramref name="package"/>.
    /// </summary>
    public static UiRequirement Library(string what, string file, string package, string purpose, Family family)
        => Loads(file) ? UiRequirement.Met(what, file)
            : new UiRequirement(what, UiRequirementState.Missing, $"{file} is not installed{(purpose != null ? $" ({purpose})" : "")}", Install(package, family));

    /// <summary>Whether the shared library <paramref name="name"/> can be loaded.</summary>
    public static bool Loads(string name)
    {
        if (!NativeLibrary.TryLoad(name, out nint handle))
            return false;
        NativeLibrary.Free(handle);
        return true;
    }
}
