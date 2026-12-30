using System.Diagnostics;

namespace LipsClone.Game.Services;

/// <summary>Per-user writable paths, independent of the application installation directory.</summary>
internal sealed class AppPaths(string dataRoot, string preferencesRoot, string cacheRoot)
{
    public string DataRoot { get; } = dataRoot;
    public string PreferencesRoot { get; } = preferencesRoot;
    public string SongsDirectory { get; } = Path.Combine(dataRoot, "Songs");
    public string SettingsFile { get; } = Path.Combine(preferencesRoot, "settings.json");
    public string CoverCacheDirectory { get; } = Path.Combine(cacheRoot, "Covers");

    public static AppPaths GetDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(localData))
            {
                throw new InvalidOperationException("The local application data directory could not be resolved.");
            }

            var root = Path.Combine(localData, "Lips");
            return new AppPaths(root, root, Path.Combine(root, "Cache"));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            throw new InvalidOperationException("The user home directory could not be resolved.");
        }

        if (OperatingSystem.IsMacOS())
        {
            var library = Path.Combine(home, "Library");
            var root = Path.Combine(library, "Application Support", "Lips");
            return new AppPaths(root, root, Path.Combine(library, "Caches", "Lips"));
        }

        return ForLinux(home, Environment.GetEnvironmentVariable);
    }

    internal static AppPaths ForLinux(string home, Func<string, string?> getEnvironmentVariable) =>
        new(
            Path.Combine(XdgRoot(getEnvironmentVariable("XDG_DATA_HOME"), Path.Combine(home, ".local", "share")), "Lips"),
            Path.Combine(XdgRoot(getEnvironmentVariable("XDG_CONFIG_HOME"), Path.Combine(home, ".config")), "Lips"),
            Path.Combine(XdgRoot(getEnvironmentVariable("XDG_CACHE_HOME"), Path.Combine(home, ".cache")), "Lips"));

    private static string XdgRoot(string? configured, string fallback) =>
        !string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured) ? configured : fallback;

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(SongsDirectory);
        Directory.CreateDirectory(PreferencesRoot);
        Directory.CreateDirectory(CoverCacheDirectory);
    }

    public void MigrateLegacySettings(string applicationDirectory)
    {
        var source = Path.Combine(applicationDirectory, "settings.json");
        var marker = Path.Combine(PreferencesRoot, ".legacy-settings-migrated");
        if (File.Exists(marker) || !File.Exists(source))
        {
            return;
        }

        CopyIfMissing(source, SettingsFile);
        File.WriteAllText(marker, string.Empty);
    }

    // Run on the loading worker: older installations may contain many gigabytes of songs.
    public void MigrateLegacySongs(string applicationDirectory, Action<string>? reportProgress = null)
    {
        var source = Path.Combine(applicationDirectory, "Assets");
        var marker = Path.Combine(DataRoot, ".legacy-songs-migrated");
        if (File.Exists(marker) || !Directory.Exists(source))
        {
            return;
        }

        // Keep the old layout intact within each collection; avoid Songs/Songs for the
        // original default collection. Other collections (e.g. Ultrastar) remain grouped.
        var legacySongs = Path.Combine(source, "Songs");
        if (Directory.Exists(legacySongs))
        {
            CopyTree(legacySongs, SongsDirectory, reportProgress);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (!name.Equals("Songs", StringComparison.OrdinalIgnoreCase))
            {
                CopyTree(directory, Path.Combine(SongsDirectory, name), reportProgress);
            }
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (Path.GetFileName(file) is not ("README.md" or ".DS_Store"))
            {
                CopyIfMissing(file, Path.Combine(SongsDirectory, Path.GetFileName(file)));
            }
        }

        // Only mark success after all copies finish. Interrupted migrations can safely retry.
        File.WriteAllText(marker, string.Empty);
        DiagnosticConsole.Info($"Migrated legacy songs from '{source}' to '{SongsDirectory}'.");
    }

    private static void CopyTree(string source, string destination, Action<string>? reportProgress)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
        {
            DiagnosticConsole.Warn($"Skipping linked legacy folder '{source}'.");
            return;
        }

        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name == ".DS_Store")
            {
                continue;
            }

            var target = Path.Combine(destination, name);
            if (!File.Exists(target))
            {
                reportProgress?.Invoke(name);
                CopyIfMissing(file, target);
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), reportProgress);
        }
    }

    private static void CopyIfMissing(string source, string destination)
    {
        if (File.Exists(destination))
        {
            return;
        }

        // Copy to a sibling temporary file so an interrupted copy can't leave a partial
        // destination that a later migration would mistake for a completed file.
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".migration";
        try
        {
            File.Copy(source, temporary);
            try
            {
                File.Move(temporary, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another process created the destination. Never replace it.
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo { FileName = path, UseShellExecute = true }
            : new ProcessStartInfo { FileName = OperatingSystem.IsMacOS() ? "open" : "xdg-open", UseShellExecute = false };
        if (!OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add(path);
        }

        using var process = Process.Start(startInfo);
    }
}
