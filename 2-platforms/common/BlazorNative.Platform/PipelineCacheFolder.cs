using BlazorNative.Vulkan;

namespace BlazorNative.Platform;

/// <summary>
/// A pipeline cache store in a folder (Performance-Plan.md P27): each key a file, <c>KEY.bin</c>, replaced by renaming a
/// file written beside it, so a reader never sees half of one. The folder is made when first saved to.
/// </summary>
public sealed class PipelineCacheFolder(string folder) : IUiPipelineStore
{
    /// <summary>
    /// The variable that overrides where a desktop platform keeps the cache (<see cref="ForUser"/>): a folder, or <c>none</c>
    /// for no cache at all (each run compiles its pipelines, as when measuring them).
    /// </summary>
    public const string Variable = "BLAZOR_NATIVE_PIPELINE_CACHE";

    public string Folder => folder;

    /// <summary>
    /// The per-user store of <paramref name="app"/>'s pipelines on a desktop: <see cref="Variable"/>'s folder if set; else
    /// on Windows <c>%LOCALAPPDATA%\BlazorNative\APP</c>, elsewhere <c>$XDG_CACHE_HOME/blazor-native/APP</c> (XDG Base
    /// Directory: an absolute path, else <c>~/.cache</c>). Null with <see cref="Variable"/> <c>none</c>, or nowhere to put it.
    /// </summary>
    /// <param name="variable">The environment's variables (a test's own).</param>
    public static PipelineCacheFolder ForUser(string app, Func<string, string> variable = null)
    {
        variable ??= Environment.GetEnvironmentVariable;
        string chosen = variable(Variable);
        if (chosen is { Length: > 0 })
            return chosen.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? null : new PipelineCacheFolder(Path.GetFullPath(chosen));
        string name = FileName(app);
        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return local is { Length: > 0 } ? new PipelineCacheFolder(Path.Combine(local, "BlazorNative", name)) : null;
        }
        string cache = variable("XDG_CACHE_HOME");
        if (cache is not { Length: > 0 } || !Path.IsPathRooted(cache))
        {
            string home = variable("HOME");
            if (home is not { Length: > 0 } || !Path.IsPathRooted(home))
                return null;
            cache = Path.Combine(home, ".cache");
        }
        return new PipelineCacheFolder(Path.Combine(cache, "blazor-native", name));
    }

    /// <summary><paramref name="app"/> as a file name: what a file name cannot hold (a separator, a control character) made '_'.</summary>
    internal static string FileName(string app)
    {
        if (string.IsNullOrWhiteSpace(app) || app is "." or "..")
            return "app";
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Create(app.Length, app, (span, text) =>
        {
            for (int i = 0; i < text.Length; i++)
                span[i] = Array.IndexOf(invalid, text[i]) >= 0 || text[i] is '/' or '\\' or ':' || char.IsControl(text[i]) ? '_' : text[i];
        });
    }

    private string PathOf(string key) => Path.Combine(folder, FileName(key) + ".bin");

    public string Describe(string key) => PathOf(key);

    public byte[] Load(string key)
    {
        try
        {
            using var file = new FileStream(PathOf(key), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > UiDevice.PipelineCacheMaxBytes)
                return null;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Save(string key, ReadOnlySpan<byte> bytes)
    {
        string path = PathOf(key), temporary = $"{path}.{Environment.ProcessId}-{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(folder);
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);                  // before the rename: a crash then leaves the old file or the whole new one
            }
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }
            return false;
        }
    }
}
