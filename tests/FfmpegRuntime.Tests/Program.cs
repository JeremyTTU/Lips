using LipsClone.Game.Services;

var root = Path.Combine(Path.GetTempPath(), "LipsFfmpegTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var newer = Directory.CreateDirectory(Path.Combine(root, "ffmpeg9")).FullName;
    var compatible = Directory.CreateDirectory(Path.Combine(root, "ffmpeg8")).FullName;
    var incomplete = Directory.CreateDirectory(Path.Combine(root, "incomplete")).FullName;
    // FFmpeg 9 uses different ABI major numbers despite the same unversioned names.
    foreach (var name in new[] { "avformat.63", "avcodec.63", "avutil.61", "swresample.7", "swscale.10" })
        File.WriteAllText(Path.Combine(newer, $"lib{name}.dylib"), "fixture");
    foreach (var name in new[] { "avformat.62", "avcodec.62", "avutil.60", "swresample.6", "swscale.9" })
        File.WriteAllText(Path.Combine(compatible, $"lib{name}.dylib"), "fixture");
    File.WriteAllText(Path.Combine(incomplete, "libavformat.62.dylib"), "fixture");

    Equal(null, SdlFfmpegRuntimeState.ResolveFfmpegLibraryPath(newer));
    Equal(null, SdlFfmpegRuntimeState.ResolveFfmpegLibraryPath(incomplete));
    Equal(compatible, SdlFfmpegRuntimeState.ResolveFfmpegLibraryPath(null, newer, incomplete, compatible));
    Equal(compatible, SdlFfmpegRuntimeState.ResolveFfmpegLibraryPath(compatible, newer));
    Console.WriteLine("FFmpeg versioned-library path tests passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

if (args.Contains("--probe-installed"))
{
    SdlFfmpegRuntimeState.Initialize();
    Console.WriteLine($"Runtime ready: {SdlFfmpegRuntimeState.IsReady}; path: {SdlFfmpegRuntimeState.FfmpegLibraryPath ?? "none"}; error: {SdlFfmpegRuntimeState.InitializationError ?? "none"}");
    if (!SdlFfmpegRuntimeState.IsReady && string.IsNullOrWhiteSpace(SdlFfmpegRuntimeState.InitializationError))
        throw new Exception("Missing runtime was not reported.");
}

static void Equal(string? expected, string? actual)
{
    if (expected != actual)
        throw new Exception($"Expected '{expected}', got '{actual}'.");
}
