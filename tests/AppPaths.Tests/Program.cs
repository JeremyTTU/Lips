using LipsClone.Game.Services;
using LipsClone.Game.UI;

var root = Path.Combine(Path.GetTempPath(), "LipsPathsTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var home = Path.Combine(root, "Home");
    var defaults = AppPaths.ForLinux(home, _ => null);
    Equal(Path.Combine(home, ".local", "share", "Lips", "Songs"), defaults.SongsDirectory);
    Equal(Path.Combine(home, ".config", "Lips", "settings.json"), defaults.SettingsFile);
    Equal(Path.Combine(home, ".cache", "Lips", "Covers"), defaults.CoverCacheDirectory);

    var variables = new Dictionary<string, string>
    {
        ["XDG_DATA_HOME"] = Path.Combine(root, "CustomData"),
        ["XDG_CONFIG_HOME"] = Path.Combine(root, "CustomConfig"),
        ["XDG_CACHE_HOME"] = "relative-cache"
    };
    var custom = AppPaths.ForLinux(home, name => variables.GetValueOrDefault(name));
    Equal(Path.Combine(variables["XDG_DATA_HOME"], "Lips", "Songs"), custom.SongsDirectory);
    Equal(Path.Combine(variables["XDG_CONFIG_HOME"], "Lips", "settings.json"), custom.SettingsFile);
    Equal(defaults.CoverCacheDirectory, custom.CoverCacheDirectory);

    var actual = AppPaths.GetDefault();
    var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    if (OperatingSystem.IsMacOS())
    {
        Equal(Path.Combine(userHome, "Library", "Application Support", "Lips", "Songs"), actual.SongsDirectory);
        Equal(Path.Combine(userHome, "Library", "Application Support", "Lips", "settings.json"), actual.SettingsFile);
        Equal(Path.Combine(userHome, "Library", "Caches", "Lips", "Covers"), actual.CoverCacheDirectory);
    }
    else if (OperatingSystem.IsWindows())
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        Equal(Path.Combine(local, "Lips", "Songs"), actual.SongsDirectory);
        Equal(Path.Combine(local, "Lips", "settings.json"), actual.SettingsFile);
        Equal(Path.Combine(local, "Lips", "Cache", "Covers"), actual.CoverCacheDirectory);
    }

    var install = Path.Combine(root, "Install");
    var originalSong = Path.Combine(install, "Assets", "Songs", "Test Song", "song.txt");
    var originalCover = Path.Combine(install, "Assets", "Songs", "Test Song", "cover.bmp");
    var otherSong = Path.Combine(install, "Assets", "Ultrastar", "Second Song", "song.txt");
    Write(originalSong, "original");
    Write(originalCover, "cover fixture");
    Write(otherSong, "second");
    Write(Path.Combine(install, "settings.json"), """{"MasterVolume":42}""");

    var paths = new AppPaths(Path.Combine(root, "Data"), Path.Combine(root, "Config"), Path.Combine(root, "Cache"));
    paths.EnsureDirectories();
    Assert(Directory.Exists(paths.CoverCacheDirectory), "Cache folder not created.");
    var newSong = Path.Combine(paths.SongsDirectory, "Test Song", "song.txt");
    var newCover = Path.Combine(paths.SongsDirectory, "Test Song", "cover.bmp");
    Write(newSong, "already customized");
    paths.MigrateLegacySettings(install);
    paths.MigrateLegacySongs(install);
    Equal("already customized", File.ReadAllText(newSong));
    Equal("cover fixture", File.ReadAllText(newCover));
    Equal("second", File.ReadAllText(Path.Combine(paths.SongsDirectory, "Ultrastar", "Second Song", "song.txt")));
    Assert(File.Exists(originalSong) && File.Exists(originalCover) && File.Exists(otherSong), "Original files were removed.");
    var settings = new SettingsService(paths.SettingsFile);
    Equal(42d, settings.MasterVolume);
    settings.UpdateMasterVolume(57);
    paths.MigrateLegacySettings(install);
    Equal(57d, new SettingsService(paths.SettingsFile).MasterVolume);
    Equal("""{"MasterVolume":42}""", File.ReadAllText(Path.Combine(install, "settings.json")));

    File.Delete(newSong);
    paths.MigrateLegacySongs(install);
    Assert(!File.Exists(newSong), "A completed migration restored a deleted song.");

    // A blocked destination should leave no completion marker, and retry cleanly.
    var retry = new AppPaths(Path.Combine(root, "RetryData"), Path.Combine(root, "RetryConfig"), Path.Combine(root, "RetryCache"));
    retry.EnsureDirectories();
    var blocked = Path.Combine(retry.SongsDirectory, "Test Song", "cover.bmp");
    Directory.CreateDirectory(blocked);
    try
    {
        retry.MigrateLegacySongs(install);
        throw new Exception("Expected copy failure.");
    }
    catch (IOException) { }
    Assert(!File.Exists(Path.Combine(retry.DataRoot, ".legacy-songs-migrated")), "Failed migration marked complete.");
    Assert(!Directory.EnumerateFiles(retry.SongsDirectory, "*.migration", SearchOption.AllDirectories).Any(), "Partial copy remained.");
    Directory.Delete(blocked);
    retry.MigrateLegacySongs(install);
    Equal("cover fixture", File.ReadAllText(blocked));

    Console.WriteLine("All AppPaths tests passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected '{expected}', got '{actual}'.");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Write(string path, string content)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
}
