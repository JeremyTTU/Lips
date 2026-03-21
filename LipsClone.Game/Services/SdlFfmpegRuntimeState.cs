using FFmpeg.AutoGen;

namespace LipsClone.Game.Services;

public static class SdlFfmpegRuntimeState
{
    private static bool _initialized;

    public static bool IsReady { get; private set; }

    public static string? FfmpegLibraryPath { get; private set; }

    public static string? SdlLibraryPath { get; private set; }

    public static string? SdlTtfLibraryPath { get; private set; }

    public static string? FfplayExecutablePath { get; private set; }

    public static string? FfmpegExecutablePath { get; private set; }

    public static void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        FfmpegLibraryPath = ResolveExistingDirectory(
            "/opt/homebrew/opt/ffmpeg/lib",
            "/usr/local/opt/ffmpeg/lib");
        SdlLibraryPath = ResolveExistingFile(
            "/opt/homebrew/opt/sdl2/lib/libSDL2.dylib",
            "/usr/local/opt/sdl2/lib/libSDL2.dylib");
        SdlTtfLibraryPath = ResolveExistingFile(
            "/opt/homebrew/opt/sdl2_ttf/lib/libSDL2_ttf.dylib",
            "/usr/local/opt/sdl2_ttf/lib/libSDL2_ttf.dylib");
        FfplayExecutablePath = ResolveExistingFile(
            "/opt/homebrew/bin/ffplay",
            "/usr/local/bin/ffplay");
        FfmpegExecutablePath = ResolveExistingFile(
            "/opt/homebrew/bin/ffmpeg",
            "/usr/local/bin/ffmpeg");

        if (!string.IsNullOrWhiteSpace(FfmpegLibraryPath))
        {
            ffmpeg.RootPath = FfmpegLibraryPath;
        }

        EnsureAlias("SDL2.dll", SdlLibraryPath);
        EnsureAlias("SDL2_ttf.dll", SdlTtfLibraryPath);

        IsReady =
            !string.IsNullOrWhiteSpace(FfmpegLibraryPath) &&
            !string.IsNullOrWhiteSpace(SdlLibraryPath) &&
            !string.IsNullOrWhiteSpace(SdlTtfLibraryPath);

        if (IsReady)
        {
            DiagnosticConsole.Info("SDL + FFmpeg runtime paths were detected successfully.");
        }
        else
        {
            DiagnosticConsole.Warn("SDL + FFmpeg runtime paths are incomplete. Gameplay renderer will fall back.");
        }
    }

    private static void EnsureAlias(string aliasName, string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
        {
            return;
        }

        var aliasPath = Path.Combine(AppContext.BaseDirectory, aliasName);
        if (File.Exists(aliasPath))
        {
            return;
        }

        try
        {
            File.CreateSymbolicLink(aliasPath, targetPath);
        }
        catch
        {
            try
            {
                File.Copy(targetPath, aliasPath, overwrite: false);
            }
            catch
            {
                // Best effort only.
            }
        }
    }

    private static string? ResolveExistingDirectory(params string[] candidates)
    {
        return candidates.FirstOrDefault(Directory.Exists);
    }

    private static string? ResolveExistingFile(params string[] candidates)
    {
        return candidates.FirstOrDefault(File.Exists);
    }
}
