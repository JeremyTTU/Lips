using FFmpeg.AutoGen;

namespace LipsClone.Game.Services;

public static class SdlFfmpegRuntimeState
{
    private static bool _initialized;

    public static bool IsReady { get; private set; }

    public static string? InitializationError { get; private set; }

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

        // AutoGen binds to a specific native ABI, not just any installed FFmpeg.
        // Homebrew's unversioned ffmpeg formula can move to a newer major release.
        FfmpegLibraryPath = ResolveFfmpegLibraryPath(
            Environment.GetEnvironmentVariable("LIPS_FFMPEG_LIBRARY_PATH"),
            "/opt/homebrew/opt/ffmpeg@8/lib",
            "/usr/local/opt/ffmpeg@8/lib",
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

        EnsureAlias("SDL2.dll", SdlLibraryPath);
        EnsureAlias("SDL2_ttf.dll", SdlTtfLibraryPath);

        if (FfmpegLibraryPath is null)
        {
            InitializationError = "Compatible FFmpeg 8 libraries not found. Run: brew install ffmpeg@8";
        }
        else
        {
            try
            {
                ffmpeg.RootPath = FfmpegLibraryPath;
                // Force the lazy native bindings to load before reporting readiness.
                if ((ffmpeg.avformat_version() >> 16) != ffmpeg.LIBAVFORMAT_VERSION_MAJOR ||
                    (ffmpeg.avcodec_version() >> 16) != ffmpeg.LIBAVCODEC_VERSION_MAJOR ||
                    (ffmpeg.avutil_version() >> 16) != ffmpeg.LIBAVUTIL_VERSION_MAJOR ||
                    (ffmpeg.swresample_version() >> 16) != ffmpeg.LIBSWRESAMPLE_VERSION_MAJOR ||
                    (ffmpeg.swscale_version() >> 16) != ffmpeg.LIBSWSCALE_VERSION_MAJOR)
                {
                    InitializationError = "FFmpeg native library versions do not match the game bindings.";
                }
            }
            catch (Exception exception) when (exception is NotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
            {
                InitializationError = "FFmpeg 8 libraries could not be loaded. Check the console for details.";
                DiagnosticConsole.Error($"FFmpeg native binding check failed at '{FfmpegLibraryPath}'.", exception);
            }
        }

        if (SdlLibraryPath is null || SdlTtfLibraryPath is null)
        {
            InitializationError ??= "SDL2 or SDL2_ttf libraries not found. Check the native runtime installation.";
        }

        IsReady = InitializationError is null;

        if (IsReady)
        {
            DiagnosticConsole.Info($"SDL + FFmpeg runtime verified at '{FfmpegLibraryPath}'.");
        }
        else
        {
            DiagnosticConsole.Warn(InitializationError!);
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

    internal static string? ResolveFfmpegLibraryPath(params string?[] candidates)
    {
        string[] requiredLibraries =
        [
            $"libavformat.{ffmpeg.LIBAVFORMAT_VERSION_MAJOR}.dylib",
            $"libavcodec.{ffmpeg.LIBAVCODEC_VERSION_MAJOR}.dylib",
            $"libavutil.{ffmpeg.LIBAVUTIL_VERSION_MAJOR}.dylib",
            $"libswresample.{ffmpeg.LIBSWRESAMPLE_VERSION_MAJOR}.dylib",
            $"libswscale.{ffmpeg.LIBSWSCALE_VERSION_MAJOR}.dylib"
        ];

        return candidates.FirstOrDefault(path =>
            !string.IsNullOrWhiteSpace(path) &&
            Path.IsPathFullyQualified(path) &&
            requiredLibraries.All(library => File.Exists(Path.Combine(path, library))));
    }

    private static string? ResolveExistingFile(params string[] candidates)
    {
        return candidates.FirstOrDefault(File.Exists);
    }
}
