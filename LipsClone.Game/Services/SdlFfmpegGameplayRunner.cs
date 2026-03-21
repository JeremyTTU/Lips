using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using LipsClone.Game.Models;
using SDL2;

namespace LipsClone.Game.Services;

public sealed unsafe class SdlFfmpegGameplayRunner : IDisposable
{
    private const double TargetFramesPerSecond = 120d;
    private static bool _loggedRenderCopyFailure;
    private static int _videoTextureReplaceCount;
    private static int _videoRenderCopyCount;
    private static int _videoNoTextureCount;
    private static int _videoAdvanceMissCount;
    private static readonly Dictionary<LyricPhraseCacheKey, IReadOnlyList<LyricPhrase>> LyricPhraseCache = new();
    private static readonly Dictionary<TextCacheKey, CachedTextTexture> TextTextureCache = new();
    private bool _loggedEmbeddedFirstFrameUpload;
    private Process? _gameplayProcess;
    private GameplayLaunchContext? _embeddedContext;
    private Stopwatch? _embeddedStopwatch;
    private AudioPlaybackState? _embeddedAudioPlayback;
    private VideoDecoderState? _embeddedDecoder;
    private IntPtr _embeddedVideoTexture;
    private IntPtr _embeddedTitleFont;
    private IntPtr _embeddedBodyFont;
    private double _embeddedLastPresentedFramePts = -1;
    private bool _embeddedPlaybackStarted;
    private long _embeddedLastRenderTimestamp;
    private double _embeddedSmoothedRenderFps;

    public event EventHandler<string>? StatusChanged;

    public event EventHandler? Completed;

    public bool IsRunning => _gameplayProcess is { HasExited: false } || _embeddedContext is not null;

    public void Start(GameplayLaunchContext context)
    {
        if (IsRunning)
        {
            return;
        }

        var songFilePath = context.Song.MediaAssets.UltraStarFilePath;
        if (string.IsNullOrWhiteSpace(songFilePath) || !File.Exists(songFilePath))
        {
            PublishStatus("SDL gameplay could not start because the UltraStar song file path is missing.");
            Completed?.Invoke(this, EventArgs.Empty);
            return;
        }

        try
        {
            var startInfo = BuildLaunchStartInfo(songFilePath, context.PlayerOneName, context.PlayerTwoName, context.ShowPlayerTwo);
            DiagnosticConsole.Info($"Launching SDL gameplay process via '{startInfo.FileName}'.");
            var process = Process.Start(startInfo);
            if (process is null)
            {
                throw new InvalidOperationException("Process.Start returned null for the SDL gameplay process.");
            }

            _gameplayProcess = process;
            _gameplayProcess.EnableRaisingEvents = true;
            _gameplayProcess.Exited += OnGameplayProcessExited;
            PublishStatus("SDL gameplay process launched.");
        }
        catch (Exception exception)
        {
            PublishStatus("SDL gameplay launch failed: " + exception.Message);
            DiagnosticConsole.Error("SDL gameplay process launch failed.", exception);
            Completed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Stop()
    {
        if (_gameplayProcess is not null)
        {
            try
            {
                if (!_gameplayProcess.HasExited)
                {
                    _gameplayProcess.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort shutdown.
            }
            finally
            {
                _gameplayProcess.Exited -= OnGameplayProcessExited;
                _gameplayProcess.Dispose();
                _gameplayProcess = null;
            }
        }

        StopEmbeddedSession(raiseCompleted: false);
    }

    public void Dispose()
    {
        Stop();
    }

    public void StartEmbedded(IntPtr renderer, GameplayLaunchContext context)
    {
        StopEmbeddedSession(raiseCompleted: false);

        SdlFfmpegRuntimeState.Initialize();
        if (!SdlFfmpegRuntimeState.IsReady)
        {
            PublishStatus("SDL + FFmpeg runtime is not ready.");
            Completed?.Invoke(this, EventArgs.Empty);
            return;
        }

        _embeddedContext = context;
        _embeddedStopwatch = Stopwatch.StartNew();
        _embeddedPlaybackStarted = false;
        _embeddedLastPresentedFramePts = -1;
        _embeddedLastRenderTimestamp = 0;
        _embeddedSmoothedRenderFps = 0;
        _loggedEmbeddedFirstFrameUpload = false;
        _embeddedTitleFont = OpenFont(42);
        _embeddedBodyFont = OpenFont(24);
        DiagnosticConsole.Info($"Embedded gameplay video bootstrap for '{context.Song.Title}' by '{context.Song.Artist}'.");
        _embeddedAudioPlayback = AudioPlaybackState.TryCreate(context.Song);

        _embeddedDecoder = VideoDecoderState.TryCreate(context.Song);
        if (_embeddedDecoder is not null)
        {
            var initialVideoSeconds = Math.Max(0, -context.Song.VideoGap.TotalSeconds);
            if (_embeddedDecoder.TryAdvanceTo(initialVideoSeconds, out var initialFrameData))
            {
                _embeddedVideoTexture = ReplaceVideoTexture(renderer, _embeddedVideoTexture, _embeddedDecoder.Width, _embeddedDecoder.Height, initialFrameData, "embedded gameplay initial frame");
                _loggedEmbeddedFirstFrameUpload = true;
                DiagnosticConsole.Info($"Embedded gameplay created video texture {_embeddedDecoder.Width}x{_embeddedDecoder.Height}.");
                DiagnosticConsole.Info($"Embedded gameplay uploaded initial video frame at {initialFrameData.PresentationTimestamp:F3}s.");
            }
            else
            {
                DiagnosticConsole.Warn("Embedded gameplay did not have an initial video frame ready before playback.");
            }
        }

        PublishStatus(_embeddedDecoder is null
            ? "Embedded SDL gameplay started with audio-only playback."
            : "Embedded SDL gameplay started with FFmpeg video decoding.");
    }

    public void RenderEmbedded(IntPtr renderer, int outputWidth, int outputHeight)
    {
        if (_embeddedContext is null || _embeddedStopwatch is null)
        {
            return;
        }

        var countdownDuration = TimeSpan.FromSeconds(3);
        var elapsed = _embeddedStopwatch.Elapsed;
        var isPreroll = elapsed < countdownDuration;
        var renderFps = UpdateRenderFps(ref _embeddedLastRenderTimestamp, ref _embeddedSmoothedRenderFps);
        if (!_embeddedPlaybackStarted && !isPreroll)
        {
            _embeddedAudioPlayback?.Start();
            _embeddedPlaybackStarted = true;
        }

        var mediaTime = isPreroll
            ? TimeSpan.Zero
            : _embeddedAudioPlayback?.Position ?? MaxZero(elapsed - countdownDuration);
        var chartOffset = TimeSpan.Zero;
        var chartTime = mediaTime;

        if (_embeddedDecoder is not null)
        {
            var videoTimeSeconds = Math.Max(0, mediaTime.TotalSeconds - _embeddedContext.Song.VideoGap.TotalSeconds);
            var presented = _embeddedDecoder.TryAdvanceTo(videoTimeSeconds, out var frameData);
            if (presented && frameData.PresentationTimestamp >= _embeddedLastPresentedFramePts)
            {
                _embeddedLastPresentedFramePts = frameData.PresentationTimestamp;
                _embeddedVideoTexture = ReplaceVideoTexture(renderer, _embeddedVideoTexture, _embeddedDecoder.Width, _embeddedDecoder.Height, frameData, "embedded gameplay live frame");
                if (!_loggedEmbeddedFirstFrameUpload)
                {
                    _loggedEmbeddedFirstFrameUpload = true;
                    DiagnosticConsole.Info($"Embedded gameplay uploaded first live video frame at {frameData.PresentationTimestamp:F3}s.");
                }
            }
            else
            {
                _videoAdvanceMissCount++;
                if (ShouldLogVerboseEvent(_videoAdvanceMissCount, 300))
                {
                    DiagnosticConsole.Info($"Embedded gameplay is waiting for the next video frame. waitCount={_videoAdvanceMissCount}, mediaTime={mediaTime.TotalSeconds:F3}s, chartTime={chartTime.TotalSeconds:F3}s, targetVideoTime={videoTimeSeconds:F3}s, lastPresentedFrame={_embeddedLastPresentedFramePts:F3}s, textureReady={_embeddedVideoTexture != IntPtr.Zero}.");
                }
            }
        }

        RenderFrame(
            renderer,
            _embeddedVideoTexture,
            _embeddedTitleFont,
            _embeddedBodyFont,
            _embeddedContext,
            mediaTime,
            chartTime,
            chartOffset,
            isPreroll ? countdownDuration - elapsed : TimeSpan.Zero,
            isPreroll,
            !isPreroll && mediaTime >= _embeddedContext.Song.Duration,
            _embeddedLastPresentedFramePts,
            _embeddedDecoder?.NominalFramesPerSecond ?? 0,
            renderFps,
            outputWidth,
            outputHeight,
            presentFrame: false);

        if ((_embeddedPlaybackStarted && _embeddedAudioPlayback is { IsFinished: true } && mediaTime >= _embeddedContext.Song.Duration) ||
            mediaTime > _embeddedContext.Song.Duration + TimeSpan.FromSeconds(2))
        {
            StopEmbeddedSession(raiseCompleted: true);
        }
    }

    public static bool TryHandleStandaloneLaunch(string[] args)
    {
        if (!TryParseStandaloneArguments(args, out var options))
        {
            return false;
        }

        var songLoader = new SongAssetLoader(new UltraStarSongParser());
        var song = songLoader.LoadSong(options.SongFilePath);

        var runner = new SdlFfmpegGameplayRunner();
        runner.RunLoop(new GameplayLaunchContext
        {
            Song = song,
            PlayerOneName = options.PlayerOneName,
            PlayerTwoName = options.PlayerTwoName,
            ShowPlayerTwo = options.ShowPlayerTwo
        }, CancellationToken.None);
        return true;
    }

    private static bool TryParseStandaloneArguments(string[] args, out StandaloneLaunchOptions options)
    {
        options = default;

        if (!args.Contains("--sdl-gameplay"))
        {
            return false;
        }

        string? songFilePath = null;
        string playerOneName = "PLAYER 1";
        string playerTwoName = "PLAYER 2";
        var showPlayerTwo = false;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--song-file" when index + 1 < args.Length:
                    songFilePath = args[++index];
                    break;
                case "--player-one" when index + 1 < args.Length:
                    playerOneName = args[++index];
                    break;
                case "--player-two" when index + 1 < args.Length:
                    playerTwoName = args[++index];
                    break;
                case "--show-player-two":
                    showPlayerTwo = true;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(songFilePath))
        {
            throw new InvalidOperationException("Standalone SDL gameplay launch is missing '--song-file'.");
        }

        options = new StandaloneLaunchOptions(songFilePath, playerOneName, playerTwoName, showPlayerTwo);
        return true;
    }

    private static ProcessStartInfo BuildLaunchStartInfo(string songFilePath, string playerOneName, string playerTwoName, bool showPlayerTwo)
    {
        var entryAssemblyPath = Assembly.GetEntryAssembly()?.Location
            ?? throw new InvalidOperationException("Entry assembly location is unavailable.");
        var currentProcessPath = Environment.ProcessPath;
        var dotnetExecutablePath = ResolveDotnetExecutablePath(currentProcessPath);

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = AppContext.BaseDirectory
        };

        if (!string.IsNullOrWhiteSpace(dotnetExecutablePath))
        {
            startInfo.FileName = dotnetExecutablePath;
            startInfo.ArgumentList.Add(entryAssemblyPath);
            ApplyDotnetEnvironment(startInfo, dotnetExecutablePath);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(currentProcessPath))
            {
                throw new InvalidOperationException("Neither dotnet nor the current process path could be resolved for SDL gameplay launch.");
            }

            startInfo.FileName = currentProcessPath;
        }

        startInfo.ArgumentList.Add("--sdl-gameplay");
        startInfo.ArgumentList.Add("--song-file");
        startInfo.ArgumentList.Add(songFilePath);
        startInfo.ArgumentList.Add("--player-one");
        startInfo.ArgumentList.Add(playerOneName);
        startInfo.ArgumentList.Add("--player-two");
        startInfo.ArgumentList.Add(playerTwoName);
        if (showPlayerTwo)
        {
            startInfo.ArgumentList.Add("--show-player-two");
        }

        return startInfo;
    }

    private static string? ResolveDotnetExecutablePath(string? currentProcessPath)
    {
        if (!string.IsNullOrWhiteSpace(currentProcessPath) &&
            Path.GetFileNameWithoutExtension(currentProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(currentProcessPath))
        {
            return currentProcessPath;
        }

        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
            "/opt/homebrew/bin/dotnet",
            "/usr/local/bin/dotnet",
            "/usr/local/share/dotnet/dotnet"
        };

        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    private static void ApplyDotnetEnvironment(ProcessStartInfo startInfo, string dotnetExecutablePath)
    {
        var dotnetRoot = Path.GetDirectoryName(dotnetExecutablePath);
        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            return;
        }

        startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
        startInfo.Environment["DOTNET_ROOT_ARM64"] = dotnetRoot;
    }

    private void OnGameplayProcessExited(object? sender, EventArgs eventArgs)
    {
        if (_gameplayProcess is null)
        {
            Completed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var exitCode = _gameplayProcess.ExitCode;
        _gameplayProcess.Exited -= OnGameplayProcessExited;
        _gameplayProcess.Dispose();
        _gameplayProcess = null;

        PublishStatus(exitCode == 0
            ? "SDL gameplay window closed."
            : $"SDL gameplay process exited with code {exitCode}.");
        Completed?.Invoke(this, EventArgs.Empty);
    }

    private void StopEmbeddedSession(bool raiseCompleted)
    {
        _embeddedAudioPlayback?.Dispose();
        _embeddedAudioPlayback = null;
        _embeddedDecoder?.Dispose();
        _embeddedDecoder = null;

        if (_embeddedVideoTexture != IntPtr.Zero)
        {
            SDL.SDL_DestroyTexture(_embeddedVideoTexture);
            _embeddedVideoTexture = IntPtr.Zero;
        }

        if (_embeddedTitleFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_embeddedTitleFont);
            _embeddedTitleFont = IntPtr.Zero;
        }

        if (_embeddedBodyFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_embeddedBodyFont);
            _embeddedBodyFont = IntPtr.Zero;
        }

        _embeddedContext = null;
        _embeddedStopwatch = null;
        _embeddedPlaybackStarted = false;
        _embeddedLastPresentedFramePts = -1;

        if (raiseCompleted)
        {
            PublishStatus("Embedded SDL gameplay finished.");
            Completed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RunLoop(GameplayLaunchContext context, CancellationToken cancellationToken)
    {
        SdlFfmpegRuntimeState.Initialize();
        if (!SdlFfmpegRuntimeState.IsReady)
        {
            PublishStatus("SDL + FFmpeg runtime is not ready.");
            Completed?.Invoke(this, EventArgs.Empty);
            return;
        }

        IntPtr window = IntPtr.Zero;
        IntPtr renderer = IntPtr.Zero;
        IntPtr videoTexture = IntPtr.Zero;
        IntPtr titleFont = IntPtr.Zero;
        IntPtr bodyFont = IntPtr.Zero;
        AudioPlaybackState? audioPlayback = null;
        VideoDecoderState? decoder = null;

        try
        {
            SDL.SDL_SetMainReady();
            if (SDL.SDL_Init(SDL.SDL_INIT_VIDEO) < 0)
            {
                throw new InvalidOperationException("SDL_Init failed: " + SDL.SDL_GetError());
            }

            if (SDL_ttf.TTF_Init() < 0)
            {
                throw new InvalidOperationException("TTF_Init failed.");
            }

            window = SDL.SDL_CreateWindow(
                $"{context.Song.Title} - LipsClone Gameplay",
                SDL.SDL_WINDOWPOS_CENTERED,
                SDL.SDL_WINDOWPOS_CENTERED,
                1280,
                720,
                SDL.SDL_WindowFlags.SDL_WINDOW_SHOWN |
                SDL.SDL_WindowFlags.SDL_WINDOW_ALLOW_HIGHDPI |
                SDL.SDL_WindowFlags.SDL_WINDOW_RESIZABLE);
            if (window == IntPtr.Zero)
            {
                throw new InvalidOperationException("SDL_CreateWindow failed: " + SDL.SDL_GetError());
            }

            renderer = SDL.SDL_CreateRenderer(
                window,
                -1,
                SDL.SDL_RendererFlags.SDL_RENDERER_ACCELERATED | SDL.SDL_RendererFlags.SDL_RENDERER_PRESENTVSYNC);
            if (renderer == IntPtr.Zero)
            {
                throw new InvalidOperationException("SDL_CreateRenderer failed: " + SDL.SDL_GetError());
            }

            titleFont = OpenFont(42);
            bodyFont = OpenFont(24);
            audioPlayback = AudioPlaybackState.TryCreate(context.Song);

            decoder = VideoDecoderState.TryCreate(context.Song);
            if (decoder is not null)
            {
                var initialVideoSeconds = Math.Max(0, -context.Song.VideoGap.TotalSeconds);
                if (decoder.TryAdvanceTo(initialVideoSeconds, out var initialFrameData))
                {
                    videoTexture = ReplaceVideoTexture(renderer, videoTexture, decoder.Width, decoder.Height, initialFrameData, "standalone gameplay initial frame");
                }
            }

            var songStopwatch = Stopwatch.StartNew();
            var countdownDuration = TimeSpan.FromSeconds(3);
            var lastPresentedFramePts = -1.0;
            var playbackStarted = false;
            long lastRenderTimestamp = 0;
            var smoothedRenderFps = 0d;
            var running = true;

            PublishStatus(decoder is null
                ? "SDL gameplay window started with audio-only playback."
                : "SDL gameplay window started with FFmpeg video decoding.");

            while (running && !cancellationToken.IsCancellationRequested)
            {
                var frameStartTimestamp = Stopwatch.GetTimestamp();

                while (SDL.SDL_PollEvent(out var sdlEvent) == 1)
                {
                    if (sdlEvent.type == SDL.SDL_EventType.SDL_QUIT ||
                        (sdlEvent.type == SDL.SDL_EventType.SDL_KEYDOWN &&
                         sdlEvent.key.keysym.sym == SDL.SDL_Keycode.SDLK_ESCAPE))
                    {
                        running = false;
                        break;
                    }
                }

                var elapsed = songStopwatch.Elapsed;
                var isPreroll = elapsed < countdownDuration;
                if (!playbackStarted && !isPreroll)
                {
                    audioPlayback?.Start();
                    playbackStarted = true;
                }

                var mediaTime = isPreroll
                    ? TimeSpan.Zero
                    : audioPlayback?.Position ?? MaxZero(elapsed - countdownDuration);
                var chartOffset = TimeSpan.Zero;
                var chartTime = mediaTime;
                if (mediaTime > context.Song.Duration + TimeSpan.FromSeconds(2))
                {
                    running = false;
                }

                if (decoder is not null)
                {
                    var videoTimeSeconds = Math.Max(0, mediaTime.TotalSeconds - context.Song.VideoGap.TotalSeconds);
                    var presented = decoder.TryAdvanceTo(videoTimeSeconds, out var frameData);
                    if (presented && frameData.PresentationTimestamp >= lastPresentedFramePts)
                    {
                        lastPresentedFramePts = frameData.PresentationTimestamp;
                        videoTexture = ReplaceVideoTexture(renderer, videoTexture, decoder.Width, decoder.Height, frameData, "standalone gameplay live frame");
                    }
                }

                SDL.SDL_GetRendererOutputSize(renderer, out var outputWidth, out var outputHeight);
                var renderFps = UpdateRenderFps(ref lastRenderTimestamp, ref smoothedRenderFps);
                RenderFrame(
                    renderer,
                    videoTexture,
                    titleFont,
                    bodyFont,
                    context,
                    mediaTime,
                    chartTime,
                    chartOffset,
                    isPreroll ? countdownDuration - elapsed : TimeSpan.Zero,
                    isPreroll,
                    !isPreroll && mediaTime >= context.Song.Duration,
                    lastPresentedFramePts,
                    decoder?.NominalFramesPerSecond ?? 0,
                    renderFps,
                    outputWidth,
                    outputHeight);

                if (playbackStarted && audioPlayback is { IsFinished: true } && mediaTime >= context.Song.Duration)
                {
                    running = false;
                }

                DelayToFrameRate(frameStartTimestamp);
            }
        }
        catch (Exception exception)
        {
            PublishStatus("SDL gameplay failed: " + exception.Message);
            DiagnosticConsole.Error("SDL gameplay runner failed.", exception);
        }
        finally
        {
            audioPlayback?.Dispose();
            decoder?.Dispose();

            if (videoTexture != IntPtr.Zero)
            {
                SDL.SDL_DestroyTexture(videoTexture);
            }

            if (titleFont != IntPtr.Zero)
            {
                SDL_ttf.TTF_CloseFont(titleFont);
            }

            if (bodyFont != IntPtr.Zero)
            {
                SDL_ttf.TTF_CloseFont(bodyFont);
            }

            if (renderer != IntPtr.Zero)
            {
                SDL.SDL_DestroyRenderer(renderer);
            }

            if (window != IntPtr.Zero)
            {
                SDL.SDL_DestroyWindow(window);
            }

            try
            {
                SDL_ttf.TTF_Quit();
            }
            catch
            {
                // ignore
            }

            SDL.SDL_Quit();
            Completed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static void RenderFrame(
        IntPtr renderer,
        IntPtr videoTexture,
        IntPtr titleFont,
        IntPtr bodyFont,
        GameplayLaunchContext context,
        TimeSpan mediaTime,
        TimeSpan chartTime,
        TimeSpan chartOffset,
        TimeSpan prerollRemaining,
        bool isPreroll,
        bool isFinished,
        double lastPresentedFramePts,
        double videoFramesPerSecond,
        double renderFramesPerSecond,
        int outputWidth,
        int outputHeight,
        bool presentFrame = true)
    {
        SDL.SDL_SetRenderDrawBlendMode(renderer, SDL.SDL_BlendMode.SDL_BLENDMODE_BLEND);
        SDL.SDL_SetRenderDrawColor(renderer, 8, 16, 21, 255);
        SDL.SDL_RenderClear(renderer);

        var fullScreenRect = new SDL.SDL_Rect { x = 0, y = 0, w = outputWidth, h = outputHeight };
        var gameplayRect = fullScreenRect;

        if (videoTexture != IntPtr.Zero)
        {
            var renderCopyResult = SDL.SDL_RenderCopy(renderer, videoTexture, IntPtr.Zero, ref fullScreenRect);
            if (renderCopyResult != 0 && !_loggedRenderCopyFailure)
            {
                _loggedRenderCopyFailure = true;
                DiagnosticConsole.Warn("SDL_RenderCopy failed for the gameplay background video: " + SDL.SDL_GetError());
            }
            else if (renderCopyResult == 0)
            {
                _videoRenderCopyCount++;
                if (ShouldLogVerboseEvent(_videoRenderCopyCount, 90))
                {
                    SDL.SDL_QueryTexture(videoTexture, out var textureFormat, out var textureAccess, out var textureWidth, out var textureHeight);
                    DiagnosticConsole.Info($"Gameplay background render copy #{_videoRenderCopyCount} succeeded. texture={textureWidth}x{textureHeight}, format=0x{textureFormat:X}, access={textureAccess}, viewport={outputWidth}x{outputHeight}.");
                }
            }

            FillRect(renderer, fullScreenRect, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 51 });
        }
        else
        {
            _videoNoTextureCount++;
            if (ShouldLogVerboseEvent(_videoNoTextureCount, 45))
            {
                DiagnosticConsole.Warn($"Gameplay background render skipped because no video texture exists yet. count={_videoNoTextureCount}, viewport={outputWidth}x{outputHeight}.");
            }
        }

        FillRect(renderer, gameplayRect, new SDL.SDL_Color { r = 7, g = 16, b = 24, a = 26 });

        var horizontalMargin = Math.Max(12, gameplayRect.w / 64);
        var topBarY = Math.Max(72, (int)(outputHeight * 0.11));
        var bottomBarY = outputHeight - Math.Max(78, (int)(outputHeight * 0.11));
        DrawBar(renderer, gameplayRect.x, topBarY, gameplayRect.w, Math.Max(4, outputHeight / 220), 255, 212, 64, 255);
        DrawBar(renderer, gameplayRect.x, bottomBarY, gameplayRect.w, Math.Max(4, outputHeight / 220), 255, 212, 64, 255);

        DrawHud(renderer, titleFont, context.PlayerOneName, "0000000", gameplayRect.x + horizontalMargin, Math.Max(18, outputHeight / 36), new SDL.SDL_Color { r = 255, g = 78, b = 120, a = 255 });
        if (context.ShowPlayerTwo)
        {
            DrawHud(renderer, titleFont, context.PlayerTwoName, "0000000", gameplayRect.x + horizontalMargin, outputHeight - Math.Max(54, outputHeight / 12), new SDL.SDL_Color { r = 74, g = 214, b = 255, a = 255 });
        }

        DrawPianoRoll(renderer, bodyFont, context.Song, chartTime, true, new SDL.SDL_Color { r = 255, g = 92, b = 136, a = 255 }, true, gameplayRect, VocalPart.PlayerOne);
        DrawPianoRoll(renderer, bodyFont, context.Song, chartTime, false, new SDL.SDL_Color { r = 88, g = 224, b = 255, a = 255 }, context.ShowPlayerTwo, gameplayRect, VocalPart.PlayerTwo);
        DrawLyrics(renderer, titleFont, bodyFont, context, chartTime, gameplayRect);
        if (context.ShowSyncDebugOverlay)
        {
            DrawSyncDebugOverlay(renderer, bodyFont, mediaTime, chartTime, chartOffset, lastPresentedFramePts, videoFramesPerSecond, renderFramesPerSecond, gameplayRect);
        }

        if (isPreroll)
        {
            DrawCenteredText(renderer, titleFont, $"Get Ready  {Math.Max(1, (int)Math.Ceiling(prerollRemaining.TotalSeconds))}", gameplayRect.x + gameplayRect.w / 2, Math.Max(150, outputHeight / 4), White());
        }
        else if (isFinished)
        {
            DrawCenteredText(renderer, titleFont, "Song Complete", gameplayRect.x + gameplayRect.w / 2, Math.Max(150, outputHeight / 4), White());
        }

        if (presentFrame)
        {
            SDL.SDL_RenderPresent(renderer);
        }
    }

    private static IntPtr ReplaceVideoTexture(IntPtr renderer, IntPtr existingTexture, int width, int height, VideoFrameData frameData, string contextLabel)
    {
        if (frameData.BgraPixels is null)
        {
            DiagnosticConsole.Warn($"{contextLabel}: frame did not contain packed BGRA pixels, so texture replacement was skipped.");
            return existingTexture;
        }

        IntPtr surface = IntPtr.Zero;
        IntPtr newTexture = IntPtr.Zero;
        _videoTextureReplaceCount++;
        if (ShouldLogVerboseEvent(_videoTextureReplaceCount, 60))
        {
            DiagnosticConsole.Info($"{contextLabel}: replacing texture #{_videoTextureReplaceCount} for frame pts={frameData.PresentationTimestamp:F3}s, size={width}x{height}, pitch={frameData.Pitch}, bufferLength={frameData.BgraPixels.Length}, sample={DescribeBytes(frameData.BgraPixels)}.");
        }

        fixed (byte* pixelPointer = frameData.BgraPixels)
        {
            surface = SDL.SDL_CreateRGBSurfaceFrom(
                (IntPtr)pixelPointer,
                width,
                height,
                32,
                frameData.Pitch,
                0x00FF0000,
                0x0000FF00,
                0x000000FF,
                0xFF000000);

            if (surface == IntPtr.Zero)
            {
                DiagnosticConsole.Warn($"SDL_CreateRGBSurfaceFrom failed for {contextLabel}: {SDL.SDL_GetError()}");
                return existingTexture;
            }

            newTexture = SDL.SDL_CreateTextureFromSurface(renderer, surface);
        }

        if (surface != IntPtr.Zero)
        {
            SDL.SDL_FreeSurface(surface);
        }

        if (newTexture == IntPtr.Zero)
        {
            DiagnosticConsole.Warn($"SDL_CreateTextureFromSurface failed for {contextLabel}: {SDL.SDL_GetError()}");
            return existingTexture;
        }

        SDL.SDL_SetTextureBlendMode(newTexture, SDL.SDL_BlendMode.SDL_BLENDMODE_NONE);
        if (ShouldLogVerboseEvent(_videoTextureReplaceCount, 60))
        {
            SDL.SDL_QueryTexture(newTexture, out var textureFormat, out var textureAccess, out var textureWidth, out var textureHeight);
            DiagnosticConsole.Info($"{contextLabel}: created SDL texture #{_videoTextureReplaceCount}. texture={textureWidth}x{textureHeight}, format=0x{textureFormat:X}, access={textureAccess}.");
        }

        if (existingTexture != IntPtr.Zero)
        {
            SDL.SDL_DestroyTexture(existingTexture);
        }

        return newTexture;
    }

    private static bool ShouldLogVerboseEvent(int count, int periodicInterval)
    {
        return count <= 12 || count % periodicInterval == 0;
    }

    private static string DescribeBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return "empty";
        }

        var sampleLength = Math.Min(8, bytes.Length);
        var sample = string.Join(",", bytes.Take(sampleLength));
        return $"[{sample}]";
    }

    private static void DrawHud(IntPtr renderer, IntPtr font, string playerName, string score, int x, int y, SDL.SDL_Color accent)
    {
        var nameWidth = MeasureTextWidth(font, playerName);
        var scoreWidth = MeasureTextWidth(font, score);
        var totalWidth = 32 + nameWidth + 34 + scoreWidth + 20;
        var glassRect = new SDL.SDL_Rect { x = x - 12, y = y - 6, w = totalWidth, h = 46 };
        FillRect(renderer, glassRect, new SDL.SDL_Color { r = 8, g = 18, b = 28, a = 148 });
        DrawRect(renderer, glassRect, new SDL.SDL_Color { r = accent.r, g = accent.g, b = accent.b, a = 220 });

        var accentRect = new SDL.SDL_Rect { x = x, y = y + 8, w = 16, h = 16 };
        SDL.SDL_SetRenderDrawColor(renderer, accent.r, accent.g, accent.b, accent.a);
        SDL.SDL_RenderFillRect(renderer, ref accentRect);
        DrawTextWithShadow(renderer, font, playerName, x + 28, y, White(), new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 180 });
        DrawTextWithShadow(renderer, font, score, x + 28 + nameWidth + 34, y, White(), new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 180 });
    }

    private static void DrawPianoRoll(IntPtr renderer, IntPtr lyricFont, Song song, TimeSpan currentTime, bool isTop, SDL.SDL_Color accent, bool visible, SDL.SDL_Rect gameplayRect, VocalPart lanePart)
    {
        if (!visible && !isTop)
        {
            return;
        }

        var laneTime = currentTime;
        var laneLeft = gameplayRect.x + Math.Max(10, gameplayRect.w / 60);
        var laneWidth = gameplayRect.w - (laneLeft - gameplayRect.x) * 2;
        var laneHeight = Math.Max(96, gameplayRect.h / 6);
        var laneTop = isTop
            ? Math.Max(92, gameplayRect.h / 7)
            : gameplayRect.h - laneHeight - Math.Max(96, gameplayRect.h / 7);

        var laneRect = new SDL.SDL_Rect { x = laneLeft, y = laneTop, w = laneWidth, h = laneHeight };
        FillRect(renderer, laneRect, new SDL.SDL_Color { r = 10, g = 24, b = 34, a = 112 });
        var highlightRect = new SDL.SDL_Rect { x = laneLeft + 2, y = laneTop + 2, w = laneWidth - 4, h = Math.Max(10, laneHeight / 5) };
        FillRect(renderer, highlightRect, new SDL.SDL_Color { r = 255, g = 255, b = 255, a = 34 });
        var glowRect = new SDL.SDL_Rect { x = laneLeft, y = laneTop + laneHeight / 2, w = laneWidth, h = laneHeight / 2 };
        FillRect(renderer, glowRect, new SDL.SDL_Color { r = accent.r, g = accent.g, b = accent.b, a = 22 });
        DrawRect(renderer, laneRect, new SDL.SDL_Color { r = 255, g = 255, b = 255, a = 70 });

        SDL.SDL_SetRenderDrawColor(renderer, 18, 33, 40, 160);
        for (var row = 0; row < 5; row++)
        {
            var y = laneTop + row * laneHeight / 4;
            SDL.SDL_RenderDrawLine(renderer, laneLeft, y, laneLeft + laneWidth, y);
        }

        var laneNotes = GetLaneNotes(song, lanePart, visible).ToArray();
        if (laneNotes.Length == 0)
        {
            return;
        }

        var minPitch = laneNotes.Min(n => n.TargetPitch) - 2;
        var maxPitch = laneNotes.Max(n => n.TargetPitch) + 2;
        var pitchRange = Math.Max(1, maxPitch - minPitch);
        var pixelsPerSecond = Math.Max(120d, gameplayRect.w * 0.135);
        var centerX = laneLeft + (int)(laneWidth * 0.32);

        SDL.SDL_SetRenderDrawColor(renderer, accent.r, accent.g, accent.b, accent.a);

        foreach (var note in laneNotes)
        {
            var delta = (note.StartTime - laneTime).TotalSeconds;
            var noteX = centerX + (int)(delta * pixelsPerSecond);
            var noteWidth = Math.Max(26, (int)(note.Duration.TotalSeconds * pixelsPerSecond));
            if (noteX + noteWidth < laneLeft - 40 || noteX > laneLeft + laneWidth + 40)
            {
                continue;
            }

            var relativePitch = (note.TargetPitch - minPitch) / (double)pitchRange;
            var noteY = laneTop + laneHeight - 22 - (int)(relativePitch * (laneHeight - 30));
            var glow = new SDL.SDL_Rect { x = noteX - 2, y = noteY - 2, w = noteWidth + 4, h = 20 };
            FillRect(renderer, glow, new SDL.SDL_Color { r = accent.r, g = accent.g, b = accent.b, a = 60 });
            var rect = new SDL.SDL_Rect { x = noteX, y = noteY, w = noteWidth, h = 16 };
            SDL.SDL_RenderFillRect(renderer, ref rect);
            var noteHighlight = new SDL.SDL_Rect { x = noteX + 1, y = noteY + 1, w = Math.Max(1, noteWidth - 2), h = 5 };
            FillRect(renderer, noteHighlight, new SDL.SDL_Color { r = 255, g = 255, b = 255, a = 70 });

            var lyric = NormalizeLyric(note.Lyric);
            if (!string.IsNullOrWhiteSpace(lyric))
            {
                var lyricWidth = MeasureTextWidth(lyricFont, lyric);
                if (lyricWidth <= noteWidth + 36)
                {
                    DrawTextWithShadow(
                        renderer,
                        lyricFont,
                        lyric,
                        noteX + 3,
                        noteY + 22,
                        new SDL.SDL_Color { r = 245, g = 245, b = 245, a = 230 },
                        new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 190 });
                }
            }
        }

        SDL.SDL_SetRenderDrawColor(renderer, 255, 255, 255, 180);
        SDL.SDL_RenderDrawLine(renderer, centerX, laneTop, centerX, laneTop + laneHeight);
    }

    private static void DrawLyrics(IntPtr renderer, IntPtr titleFont, IntPtr bodyFont, GameplayLaunchContext context, TimeSpan currentTime, SDL.SDL_Rect gameplayRect)
    {
        var centerX = gameplayRect.x + gameplayRect.w / 2;
        var lyricAreaHeight = (int)(gameplayRect.h * 0.33);
        var lyricAreaTop = gameplayRect.y + (gameplayRect.h - lyricAreaHeight) / 2;
        var topY = lyricAreaTop + Math.Max(8, lyricAreaHeight / 8);
        var bottomY = topY + Math.Max(44, lyricAreaHeight / 5);

        if (context.Song.IsDuet)
        {
            var playerOnePhrase = GetCurrentPhrase(context.Song, VocalPart.PlayerOne, currentTime);
            if (playerOnePhrase is not null)
            {
                DrawPhraseLine(renderer, titleFont, titleFont, playerOnePhrase, currentTime, centerX, topY, false, gameplayRect, isPrimaryLine: true);
            }

            if (context.ShowPlayerTwo)
            {
                var playerTwoPhrase = GetCurrentPhrase(context.Song, VocalPart.PlayerTwo, currentTime);
                if (playerTwoPhrase is not null)
                {
                    DrawPhraseLine(renderer, titleFont, titleFont, playerTwoPhrase, currentTime, centerX, bottomY, false, gameplayRect, isPrimaryLine: true);
                }
            }

            return;
        }

        var phrases = GetLyricPhrases(context.Song, VocalPart.Shared);
        if (phrases.Count == 0)
        {
            return;
        }

        var currentPhraseIndex = 0;
        while (currentPhraseIndex < phrases.Count - 1 && currentTime > phrases[currentPhraseIndex].EndTime)
        {
            currentPhraseIndex++;
        }

        var currentPhrase = phrases[currentPhraseIndex];
        var nextPhrase = currentPhraseIndex + 1 < phrases.Count ? phrases[currentPhraseIndex + 1] : null;
        DrawPhraseLine(renderer, titleFont, titleFont, currentPhrase, currentTime, centerX, topY, context.ShowPlayerTwo, gameplayRect, isPrimaryLine: true);
        if (nextPhrase is not null)
        {
            DrawPhraseLine(renderer, titleFont, bodyFont, nextPhrase, currentTime, centerX, bottomY, context.ShowPlayerTwo, gameplayRect, isPrimaryLine: false);
        }
    }

    private static void DrawSyncDebugOverlay(
        IntPtr renderer,
        IntPtr font,
        TimeSpan mediaTime,
        TimeSpan chartTime,
        TimeSpan chartOffset,
        double lastPresentedFramePts,
        double videoFramesPerSecond,
        double renderFramesPerSecond,
        SDL.SDL_Rect gameplayRect)
    {
        if (font == IntPtr.Zero)
        {
            return;
        }

        var lines = new[]
        {
            $"MEDIA  {mediaTime.TotalSeconds,6:F3}s",
            $"CHART  {chartTime.TotalSeconds,6:F3}s",
            $"OFFSET {chartOffset.TotalMilliseconds,+5:0;-5:0;    0} ms",
            $"VIDEO  {lastPresentedFramePts,6:F3}s @ {videoFramesPerSecond,5:F1} fps",
            $"RENDER {renderFramesPerSecond,5:F1} fps"
        };

        const int padding = 14;
        const int lineHeight = 22;
        const int overlayWidth = 330;
        var overlayHeight = padding * 2 + lineHeight * lines.Length;
        var overlayRect = new SDL.SDL_Rect
        {
            x = gameplayRect.x + gameplayRect.w - overlayWidth - 22,
            y = gameplayRect.y + gameplayRect.h - overlayHeight - 26,
            w = overlayWidth,
            h = overlayHeight
        };

        FillRect(renderer, overlayRect, new SDL.SDL_Color { r = 6, g = 12, b = 16, a = 180 });
        DrawRect(renderer, overlayRect, new SDL.SDL_Color { r = 207, g = 175, b = 48, a = 220 });

        for (var index = 0; index < lines.Length; index++)
        {
            DrawText(renderer, font, lines[index], overlayRect.x + padding, overlayRect.y + padding + index * lineHeight, White());
        }
    }

    private static void DrawPhraseLine(
        IntPtr renderer,
        IntPtr activeFont,
        IntPtr inactiveFont,
        LyricPhrase phrase,
        TimeSpan currentTime,
        int centerX,
        int y,
        bool showPlayerTwo,
        SDL.SDL_Rect gameplayRect,
        bool isPrimaryLine)
    {
        var visualNotes = phrase.Notes
            .Select(note => new
            {
                Note = note,
                Text = NormalizeLyric(note.Lyric)
            })
            .ToList();

        if (visualNotes.Count == 0)
        {
            return;
        }

        var maxTextWidth = (int)(gameplayRect.w * 0.78);
        var renderFont = activeFont;
        var wordSpacing = 10;
        var widths = visualNotes.Select(item => MeasureTextWidth(renderFont, item.Text)).ToArray();
        var totalWidth = widths.Sum() + wordSpacing * Math.Max(0, widths.Length - 1);
        if (totalWidth > maxTextWidth)
        {
            renderFont = inactiveFont;
            wordSpacing = 6;
            widths = visualNotes.Select(item => MeasureTextWidth(renderFont, item.Text)).ToArray();
            totalWidth = widths.Sum() + wordSpacing * Math.Max(0, widths.Length - 1);
        }
        var x = centerX - totalWidth / 2;

        for (var index = 0; index < visualNotes.Count; index++)
        {
            var note = visualNotes[index].Note;
            var text = visualNotes[index].Text;
            var endTime = note.StartTime + note.Duration;
            var isActive = currentTime >= note.StartTime && currentTime <= endTime;
            var isPast = currentTime > endTime;
            var drawFont = isPrimaryLine && isActive ? renderFont : inactiveFont;
            var color = isPrimaryLine
                ? isActive
                    ? White()
                    : isPast
                        ? new SDL.SDL_Color { r = 255, g = 204, b = 120, a = 255 }
                        : new SDL.SDL_Color { r = 220, g = 220, b = 220, a = 220 }
                : new SDL.SDL_Color { r = 188, g = 188, b = 188, a = 220 };

            if (!string.IsNullOrWhiteSpace(text))
            {
                DrawTextWithShadow(renderer, drawFont, text, x, y, color, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 180 });
            }

            if (isPrimaryLine && isActive)
            {
                var progress = note.Duration > TimeSpan.Zero
                    ? Math.Clamp((currentTime - note.StartTime).TotalMilliseconds / note.Duration.TotalMilliseconds, 0, 1)
                    : 0;
                var bounce = (int)(Math.Sin(progress * Math.PI) * 18);
                var wordCenterX = x + widths[index] / 2;
                DrawFilledCircle(renderer, wordCenterX, y - 28 - bounce, 9, new SDL.SDL_Color { r = 255, g = 68, b = 90, a = 255 });
                if (showPlayerTwo)
                {
                    DrawFilledCircle(renderer, wordCenterX, y + 46 + bounce, 9, new SDL.SDL_Color { r = 64, g = 184, b = 255, a = 255 });
                }
            }

            x += widths[index] + wordSpacing;
        }
    }

    private static IReadOnlyList<LyricPhrase> GetLyricPhrases(Song song, VocalPart part)
    {
        var cacheKey = new LyricPhraseCacheKey(song, part);
        if (LyricPhraseCache.TryGetValue(cacheKey, out var cachedPhrases))
        {
            return cachedPhrases;
        }

        var phrases = new List<LyricPhrase>();
        var currentPhraseNotes = new List<PitchWindow>();

        foreach (var note in song.PitchWindows.Where(window => MatchesPart(window, part, song.IsDuet)))
        {
            if (currentPhraseNotes.Count > 0 && currentPhraseNotes[^1].EndsPhrase)
            {
                AddPhrase(phrases, currentPhraseNotes);
                currentPhraseNotes = new List<PitchWindow>();
            }

            currentPhraseNotes.Add(note);
        }

        AddPhrase(phrases, currentPhraseNotes);
        LyricPhraseCache[cacheKey] = phrases;
        return phrases;
    }

    private static LyricPhrase? GetCurrentPhrase(Song song, VocalPart part, TimeSpan currentTime)
    {
        var phrases = GetLyricPhrases(song, part);
        if (phrases.Count == 0)
        {
            return null;
        }

        var phraseIndex = 0;
        while (phraseIndex < phrases.Count - 1 && currentTime > phrases[phraseIndex].EndTime)
        {
            phraseIndex++;
        }

        return phrases[phraseIndex];
    }

    private static IEnumerable<PitchWindow> GetLaneNotes(Song song, VocalPart part, bool laneVisible)
    {
        if (!laneVisible && part == VocalPart.PlayerTwo)
        {
            return Array.Empty<PitchWindow>();
        }

        return song.PitchWindows.Where(window => MatchesPart(window, part, song.IsDuet));
    }

    private static bool MatchesPart(PitchWindow window, VocalPart part, bool isDuet)
    {
        if (!isDuet)
        {
            return part == VocalPart.PlayerOne || window.Part == VocalPart.Shared;
        }

        return part switch
        {
            VocalPart.PlayerOne => window.Part is VocalPart.PlayerOne or VocalPart.Shared,
            VocalPart.PlayerTwo => window.Part is VocalPart.PlayerTwo or VocalPart.Shared,
            _ => window.Part == VocalPart.Shared
        };
    }

    private static void AddPhrase(List<LyricPhrase> phrases, List<PitchWindow> notes)
    {
        if (notes.Count == 0)
        {
            return;
        }

        phrases.Add(new LyricPhrase(
            notes.ToArray(),
            notes[0].StartTime,
            notes[^1].StartTime + notes[^1].Duration));
    }

    private static string NormalizeLyric(string lyric)
    {
        if (string.IsNullOrWhiteSpace(lyric))
        {
            return string.Empty;
        }

        return lyric.Replace("~", string.Empty).Trim();
    }

    private static int MeasureTextWidth(IntPtr font, string text)
    {
        if (font == IntPtr.Zero || string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        SDL_ttf.TTF_SizeUTF8(font, text, out var width, out _);
        return width;
    }

    private static void DrawFilledCircle(IntPtr renderer, int centerX, int centerY, int radius, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(renderer, color.r, color.g, color.b, color.a);
        for (var offsetY = -radius; offsetY <= radius; offsetY++)
        {
            var width = (int)Math.Sqrt(radius * radius - offsetY * offsetY);
            SDL.SDL_RenderDrawLine(renderer, centerX - width, centerY + offsetY, centerX + width, centerY + offsetY);
        }
    }

    private static void DrawBar(IntPtr renderer, int x, int y, int width, int height, byte r, byte g, byte b, byte a)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        SDL.SDL_SetRenderDrawColor(renderer, r, g, b, a);
        SDL.SDL_RenderFillRect(renderer, ref rect);
    }

    private static void FillRect(IntPtr renderer, SDL.SDL_Rect rect, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(renderer, color.r, color.g, color.b, color.a);
        SDL.SDL_RenderFillRect(renderer, ref rect);
    }

    private static void DrawRect(IntPtr renderer, SDL.SDL_Rect rect, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(renderer, color.r, color.g, color.b, color.a);
        SDL.SDL_RenderDrawRect(renderer, ref rect);
    }

    private static void DrawText(IntPtr renderer, IntPtr font, string text, int x, int y, SDL.SDL_Color color)
    {
        if (!TryGetTextTexture(renderer, font, text, color, out var texture, out var width, out var height))
        {
            return;
        }
        var target = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        SDL.SDL_RenderCopy(renderer, texture, IntPtr.Zero, ref target);
    }

    private static void DrawTextWithShadow(IntPtr renderer, IntPtr font, string text, int x, int y, SDL.SDL_Color color, SDL.SDL_Color shadowColor)
    {
        DrawText(renderer, font, text, x + 2, y + 2, shadowColor);
        DrawText(renderer, font, text, x, y, color);
    }

    private static void DrawCenteredText(IntPtr renderer, IntPtr font, string text, int centerX, int y, SDL.SDL_Color color)
    {
        if (!TryGetTextTexture(renderer, font, text, color, out var texture, out var width, out var height))
        {
            return;
        }
        var target = new SDL.SDL_Rect { x = centerX - width / 2, y = y, w = width, h = height };
        SDL.SDL_RenderCopy(renderer, texture, IntPtr.Zero, ref target);
    }

    private static bool TryGetTextTexture(IntPtr renderer, IntPtr font, string text, SDL.SDL_Color color, out IntPtr texture, out int width, out int height)
    {
        texture = IntPtr.Zero;
        width = 0;
        height = 0;

        if (renderer == IntPtr.Zero || font == IntPtr.Zero || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var key = new TextCacheKey(renderer, font, text, color.r, color.g, color.b, color.a);
        if (TextTextureCache.TryGetValue(key, out var cached) && cached.Texture != IntPtr.Zero)
        {
            texture = cached.Texture;
            width = cached.Width;
            height = cached.Height;
            return true;
        }

        var surface = SDL_ttf.TTF_RenderUTF8_Blended(font, text, color);
        if (surface == IntPtr.Zero)
        {
            return false;
        }

        texture = SDL.SDL_CreateTextureFromSurface(renderer, surface);
        SDL.SDL_FreeSurface(surface);
        if (texture == IntPtr.Zero)
        {
            return false;
        }

        SDL.SDL_QueryTexture(texture, out _, out _, out width, out height);
        TextTextureCache[key] = new CachedTextTexture(texture, width, height);
        return true;
    }

    private static IntPtr OpenFont(int pointSize)
    {
        var candidates = new[]
        {
            "/System/Library/Fonts/Supplemental/Verdana Bold.ttf",
            "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
            "/System/Library/Fonts/Supplemental/Georgia Bold.ttf",
            "/System/Library/Fonts/SFNS.ttf"
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            var font = SDL_ttf.TTF_OpenFont(path, pointSize);
            if (font != IntPtr.Zero)
            {
                return font;
            }
        }

        return IntPtr.Zero;
    }

    private void PublishStatus(string message)
    {
        StatusChanged?.Invoke(this, message);
        DiagnosticConsole.Info(message);
    }

    private static string? ResolveAudioPath(Song song)
    {
        if (!string.IsNullOrWhiteSpace(song.MediaAssets.AudioFilePath) && File.Exists(song.MediaAssets.AudioFilePath))
        {
            return song.MediaAssets.AudioFilePath;
        }

        if (!string.IsNullOrWhiteSpace(song.MediaAssets.BackgroundVideoPath) && File.Exists(song.MediaAssets.BackgroundVideoPath))
        {
            return song.MediaAssets.BackgroundVideoPath;
        }

        return null;
    }

    private static SDL.SDL_Color White() => new() { r = 255, g = 255, b = 255, a = 255 };

    private static TimeSpan MaxZero(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

    private static double UpdateRenderFps(ref long lastTimestamp, ref double smoothedFramesPerSecond)
    {
        var currentTimestamp = Stopwatch.GetTimestamp();
        if (lastTimestamp == 0)
        {
            lastTimestamp = currentTimestamp;
            return smoothedFramesPerSecond;
        }

        var deltaSeconds = (currentTimestamp - lastTimestamp) / (double)Stopwatch.Frequency;
        lastTimestamp = currentTimestamp;
        if (deltaSeconds <= 0)
        {
            return smoothedFramesPerSecond;
        }

        var instantFramesPerSecond = 1d / deltaSeconds;
        smoothedFramesPerSecond = smoothedFramesPerSecond <= 0
            ? instantFramesPerSecond
            : smoothedFramesPerSecond * 0.9 + instantFramesPerSecond * 0.1;
        return smoothedFramesPerSecond;
    }

    private static void DelayToFrameRate(long frameStartTimestamp)
    {
        var targetFrameTicks = Stopwatch.Frequency / TargetFramesPerSecond;
        while (true)
        {
            var elapsedTicks = Stopwatch.GetTimestamp() - frameStartTimestamp;
            var remainingTicks = targetFrameTicks - elapsedTicks;
            if (remainingTicks <= 0)
            {
                break;
            }

            var remainingMilliseconds = remainingTicks * 1000d / Stopwatch.Frequency;
            if (remainingMilliseconds > 2d)
            {
                SDL.SDL_Delay((uint)Math.Max(1, Math.Floor(remainingMilliseconds) - 1));
                continue;
            }
        }
    }

    private sealed unsafe class AudioPlaybackState : IDisposable
    {
        private const int OutputSampleRate = 48000;
        private const int OutputChannels = 2;
        private const AVSampleFormat OutputSampleFormat = AVSampleFormat.AV_SAMPLE_FMT_S16;

        private readonly uint _audioDeviceId;
        private readonly SDL.SDL_AudioSpec _obtainedSpec;
        private readonly byte[] _pcmBytes;
        private readonly int _bytesPerSecond;
        private readonly TimeSpan _queueChunkDuration;
        private readonly Stopwatch _playbackStopwatch = new();
        private bool _started;
        private TimeSpan _lastRawPosition = TimeSpan.Zero;
        private TimeSpan _lastRawUpdateElapsed = TimeSpan.Zero;

        private AudioPlaybackState(uint audioDeviceId, SDL.SDL_AudioSpec obtainedSpec, byte[] pcmBytes, int bytesPerSecond, TimeSpan queueChunkDuration)
        {
            _audioDeviceId = audioDeviceId;
            _obtainedSpec = obtainedSpec;
            _pcmBytes = pcmBytes;
            _bytesPerSecond = bytesPerSecond;
            _queueChunkDuration = queueChunkDuration;
        }

        public TimeSpan Position
        {
            get
            {
                if (!_started || _audioDeviceId == 0 || _bytesPerSecond <= 0)
                {
                    return TimeSpan.Zero;
                }

                var queuedBytes = (long)SDL.SDL_GetQueuedAudioSize(_audioDeviceId);
                var playedBytes = Math.Clamp(_pcmBytes.Length - queuedBytes, 0, _pcmBytes.Length);
                var rawPosition = TimeSpan.FromSeconds((double)playedBytes / _bytesPerSecond);
                var playbackElapsed = _playbackStopwatch.Elapsed;
                if (rawPosition > _lastRawPosition)
                {
                    _lastRawPosition = rawPosition;
                    _lastRawUpdateElapsed = playbackElapsed;
                }

                var interpolation = playbackElapsed - _lastRawUpdateElapsed;
                if (interpolation < TimeSpan.Zero)
                {
                    interpolation = TimeSpan.Zero;
                }

                var smoothedPosition = _lastRawPosition + (interpolation > _queueChunkDuration ? _queueChunkDuration : interpolation);
                var totalDuration = TimeSpan.FromSeconds((double)_pcmBytes.Length / _bytesPerSecond);
                return smoothedPosition > totalDuration ? totalDuration : smoothedPosition;
            }
        }

        public bool IsFinished => _started && _audioDeviceId != 0 && SDL.SDL_GetQueuedAudioSize(_audioDeviceId) == 0;

        public static AudioPlaybackState? TryCreate(Song song)
        {
            var audioPath = ResolveAudioPath(song);
            if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            {
                DiagnosticConsole.Warn("No playable audio file was found for this song.");
                return null;
            }

            EnsureAudioSubsystem();

            var pcmBytes = DecodeAudioToPcm(audioPath, song.Title);
            if (pcmBytes.Length == 0)
            {
                DiagnosticConsole.Warn($"Decoded zero PCM bytes for '{song.Title}'.");
                return null;
            }

            var desired = new SDL.SDL_AudioSpec
            {
                freq = OutputSampleRate,
                format = SDL.AUDIO_S16SYS,
                channels = OutputChannels,
                samples = 2048,
                callback = null,
                userdata = IntPtr.Zero
            };

            var audioDeviceId = SDL.SDL_OpenAudioDevice(null, 0, ref desired, out var obtained, 0);
            if (audioDeviceId == 0)
            {
                DiagnosticConsole.Warn("SDL_OpenAudioDevice failed for gameplay audio: " + SDL.SDL_GetError());
                return null;
            }

            var queueResult = SDL.SDL_QueueAudio(audioDeviceId, pcmBytes, (uint)pcmBytes.Length);
            if (queueResult != 0)
            {
                DiagnosticConsole.Warn("SDL_QueueAudio failed for gameplay audio: " + SDL.SDL_GetError());
                SDL.SDL_CloseAudioDevice(audioDeviceId);
                return null;
            }

            SDL.SDL_PauseAudioDevice(audioDeviceId, 1);
            var bytesPerSecond = obtained.freq * obtained.channels * BytesPerSample(obtained.format);
            var queueChunkDuration = obtained.freq > 0 && obtained.samples > 0
                ? TimeSpan.FromSeconds(obtained.samples / (double)obtained.freq)
                : TimeSpan.FromMilliseconds(20);
            DiagnosticConsole.Info($"Prepared SDL gameplay audio for '{song.Title}'. bytes={pcmBytes.Length}, freq={obtained.freq}, channels={obtained.channels}, format=0x{obtained.format:X}, bytesPerSecond={bytesPerSecond}.");
            return new AudioPlaybackState(audioDeviceId, obtained, pcmBytes, bytesPerSecond, queueChunkDuration);
        }

        public void Start()
        {
            if (_started || _audioDeviceId == 0)
            {
                return;
            }

            SDL.SDL_PauseAudioDevice(_audioDeviceId, 0);
            _started = true;
            _playbackStopwatch.Restart();
            _lastRawPosition = TimeSpan.Zero;
            _lastRawUpdateElapsed = TimeSpan.Zero;
            DiagnosticConsole.Info($"Started SDL gameplay audio device {_audioDeviceId}. queuedBytes={SDL.SDL_GetQueuedAudioSize(_audioDeviceId)}.");
        }

        public void Dispose()
        {
            if (_audioDeviceId == 0)
            {
                return;
            }

            SDL.SDL_ClearQueuedAudio(_audioDeviceId);
            SDL.SDL_CloseAudioDevice(_audioDeviceId);
        }

        private static void EnsureAudioSubsystem()
        {
            if (SDL.SDL_WasInit(SDL.SDL_INIT_AUDIO) != 0)
            {
                return;
            }

            if (SDL.SDL_InitSubSystem(SDL.SDL_INIT_AUDIO) < 0)
            {
                throw new InvalidOperationException("SDL_InitSubSystem(SDL_INIT_AUDIO) failed: " + SDL.SDL_GetError());
            }
        }

        private static byte[] DecodeAudioToPcm(string audioPath, string songTitle)
        {
            ffmpeg.avformat_network_init();

            AVFormatContext* formatContext = null;
            AVCodecContext* codecContext = null;
            AVPacket* packet = null;
            AVFrame* frame = null;
            SwrContext* swrContext = null;
            byte[] pcmBytes = [];

            AVChannelLayout outputLayout = default;
            ffmpeg.av_channel_layout_default(&outputLayout, OutputChannels);

            try
            {
                if (ffmpeg.avformat_open_input(&formatContext, audioPath, null, null) != 0)
                {
                    throw new InvalidOperationException("avformat_open_input failed for gameplay audio.");
                }

                if (ffmpeg.avformat_find_stream_info(formatContext, null) < 0)
                {
                    throw new InvalidOperationException("avformat_find_stream_info failed for gameplay audio.");
                }

                var streamIndex = ffmpeg.av_find_best_stream(formatContext, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
                if (streamIndex < 0)
                {
                    throw new InvalidOperationException("No audio stream was found in the gameplay media.");
                }

                var stream = formatContext->streams[streamIndex];
                var codec = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
                if (codec is null)
                {
                    throw new InvalidOperationException("No decoder was found for the gameplay audio stream.");
                }

                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                ffmpeg.avcodec_parameters_to_context(codecContext, stream->codecpar);
                if (ffmpeg.avcodec_open2(codecContext, codec, null) < 0)
                {
                    throw new InvalidOperationException("avcodec_open2 failed for the gameplay audio stream.");
                }

                DiagnosticConsole.Info($"Gameplay audio stream opened for '{songTitle}'. sampleRate={codecContext->sample_rate}, format={codecContext->sample_fmt}, channels={codecContext->ch_layout.nb_channels}.");

                if (ffmpeg.swr_alloc_set_opts2(
                        &swrContext,
                        &outputLayout,
                        OutputSampleFormat,
                        OutputSampleRate,
                        &codecContext->ch_layout,
                        codecContext->sample_fmt,
                        codecContext->sample_rate,
                        0,
                        null) < 0 ||
                    swrContext is null ||
                    ffmpeg.swr_init(swrContext) < 0)
                {
                    throw new InvalidOperationException("Failed to initialize the audio resampler for gameplay.");
                }

                packet = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                using var output = new MemoryStream();

                while (ffmpeg.av_read_frame(formatContext, packet) >= 0)
                {
                    if (packet->stream_index != streamIndex)
                    {
                        ffmpeg.av_packet_unref(packet);
                        continue;
                    }

                    ffmpeg.avcodec_send_packet(codecContext, packet);
                    ffmpeg.av_packet_unref(packet);
                    DrainDecodedAudio(codecContext, frame, swrContext, output);
                }

                ffmpeg.avcodec_send_packet(codecContext, null);
                DrainDecodedAudio(codecContext, frame, swrContext, output);
                FlushResampler(swrContext, output);

                pcmBytes = output.ToArray();
                DiagnosticConsole.Info($"Decoded gameplay audio PCM for '{songTitle}'. bytes={pcmBytes.Length}, approxDuration={TimeSpan.FromSeconds((double)pcmBytes.Length / (OutputSampleRate * OutputChannels * 2)).TotalSeconds:F3}s.");
            }
            finally
            {
                ffmpeg.av_channel_layout_uninit(&outputLayout);

                if (frame is not null)
                {
                    var localFrame = frame;
                    ffmpeg.av_frame_free(&localFrame);
                }

                if (packet is not null)
                {
                    var localPacket = packet;
                    ffmpeg.av_packet_free(&localPacket);
                }

                if (codecContext is not null)
                {
                    var localCodecContext = codecContext;
                    ffmpeg.avcodec_free_context(&localCodecContext);
                }

                if (formatContext is not null)
                {
                    var localFormatContext = formatContext;
                    ffmpeg.avformat_close_input(&localFormatContext);
                }

                if (swrContext is not null)
                {
                    ffmpeg.swr_free(&swrContext);
                }
            }

            return pcmBytes;
        }

        private static void DrainDecodedAudio(AVCodecContext* codecContext, AVFrame* frame, SwrContext* swrContext, MemoryStream output)
        {
            while (ffmpeg.avcodec_receive_frame(codecContext, frame) == 0)
            {
                AppendConvertedAudioFrame(frame, swrContext, output);
                ffmpeg.av_frame_unref(frame);
            }
        }

        private static void FlushResampler(SwrContext* swrContext, MemoryStream output)
        {
            while (true)
            {
                var maxOutSamples = ffmpeg.swr_get_out_samples(swrContext, 0);
                if (maxOutSamples <= 0)
                {
                    return;
                }

                byte* convertedBuffer = null;
                int convertedLineSize = 0;
                byte** convertedData = stackalloc byte*[1];

                try
                {
                    if (ffmpeg.av_samples_alloc(convertedData, &convertedLineSize, OutputChannels, maxOutSamples, OutputSampleFormat, 0) < 0)
                    {
                        throw new InvalidOperationException("av_samples_alloc failed while flushing gameplay audio.");
                    }

                    convertedBuffer = convertedData[0];
                    var convertedSampleCount = ffmpeg.swr_convert(swrContext, convertedData, maxOutSamples, null, 0);
                    if (convertedSampleCount <= 0)
                    {
                        return;
                    }

                    var convertedBufferSize = ffmpeg.av_samples_get_buffer_size(&convertedLineSize, OutputChannels, convertedSampleCount, OutputSampleFormat, 1);
                    if (convertedBufferSize > 0)
                    {
                        var chunk = new byte[convertedBufferSize];
                        Marshal.Copy((IntPtr)convertedBuffer, chunk, 0, convertedBufferSize);
                        output.Write(chunk);
                    }
                }
                finally
                {
                    if (convertedBuffer is not null)
                    {
                        ffmpeg.av_free(convertedBuffer);
                    }
                }
            }
        }

        private static void AppendConvertedAudioFrame(AVFrame* frame, SwrContext* swrContext, MemoryStream output)
        {
            var maxOutSamples = ffmpeg.swr_get_out_samples(swrContext, frame->nb_samples);
            if (maxOutSamples <= 0)
            {
                return;
            }

            byte* convertedBuffer = null;
            int convertedLineSize = 0;
            byte** convertedData = stackalloc byte*[1];

            try
            {
                if (ffmpeg.av_samples_alloc(convertedData, &convertedLineSize, OutputChannels, maxOutSamples, OutputSampleFormat, 0) < 0)
                {
                    throw new InvalidOperationException("av_samples_alloc failed for gameplay audio conversion.");
                }

                convertedBuffer = convertedData[0];
                var convertedSampleCount = ffmpeg.swr_convert(swrContext, convertedData, maxOutSamples, frame->extended_data, frame->nb_samples);
                if (convertedSampleCount <= 0)
                {
                    return;
                }

                var convertedBufferSize = ffmpeg.av_samples_get_buffer_size(&convertedLineSize, OutputChannels, convertedSampleCount, OutputSampleFormat, 1);
                if (convertedBufferSize <= 0)
                {
                    return;
                }

                var chunk = new byte[convertedBufferSize];
                Marshal.Copy((IntPtr)convertedBuffer, chunk, 0, convertedBufferSize);
                output.Write(chunk);
            }
            finally
            {
                if (convertedBuffer is not null)
                {
                    ffmpeg.av_free(convertedBuffer);
                }
            }
        }

        private static int BytesPerSample(ushort audioFormat)
        {
            return audioFormat switch
            {
                var format when format == SDL.AUDIO_S16SYS => 2,
                var format when format == SDL.AUDIO_S32SYS => 4,
                var format when format == SDL.AUDIO_F32SYS => 4,
                SDL.AUDIO_U8 => 1,
                _ => 2
            };
        }
    }

    private sealed class VideoDecoderState : IDisposable
    {
        private AVFormatContext* _formatContext;
        private AVCodecContext* _codecContext;
        private AVFrame* _decodedFrame;
        private AVPacket* _packet;
        private SwsContext* _swsContext;
        private readonly int _streamIndex;
        private readonly AVRational _timeBase;
        private readonly double _nominalFramesPerSecond;
        private readonly bool _useNativeYuv420;
        private readonly byte[] _buffer;
        private readonly byte[] _pendingBuffer;
        private readonly GCHandle _bufferHandle;
        private readonly byte_ptrArray4 _dstData;
        private readonly int_array4 _dstLineSize;
        private bool _eof;
        private bool _hasPendingFrame;
        private VideoFrameData _pendingFrameData;
        private int _decodedFrameLogCount;
        private int _bufferedFrameLogCount;
        private int _advanceMissLogCount;

        public int Width { get; }

        public int Height { get; }

        public bool UseNativeYuv420 => _useNativeYuv420;

        public double NominalFramesPerSecond => _nominalFramesPerSecond;

        private VideoDecoderState(
            AVFormatContext* formatContext,
            AVCodecContext* codecContext,
            AVFrame* decodedFrame,
            AVPacket* packet,
            SwsContext* swsContext,
            int streamIndex,
            AVRational timeBase,
            double nominalFramesPerSecond,
            bool useNativeYuv420,
            int width,
            int height,
            byte[] buffer,
            byte[] pendingBuffer,
            GCHandle bufferHandle,
            byte_ptrArray4 dstData,
            int_array4 dstLineSize)
        {
            _formatContext = formatContext;
            _codecContext = codecContext;
            _decodedFrame = decodedFrame;
            _packet = packet;
            _swsContext = swsContext;
            _streamIndex = streamIndex;
            _timeBase = timeBase;
            _nominalFramesPerSecond = nominalFramesPerSecond;
            _useNativeYuv420 = useNativeYuv420;
            Width = width;
            Height = height;
            _buffer = buffer;
            _pendingBuffer = pendingBuffer;
            _bufferHandle = bufferHandle;
            _dstData = dstData;
            _dstLineSize = dstLineSize;
        }

        public static VideoDecoderState? TryCreate(Song song)
        {
            var videoPath = song.MediaAssets.BackgroundVideoPath;
            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            {
                DiagnosticConsole.Warn("No playable background video file was found for this song.");
                return null;
            }

            DiagnosticConsole.Info($"Opening background video '{videoPath}'.");

            ffmpeg.avformat_network_init();

            AVFormatContext* formatContext = null;
            if (ffmpeg.avformat_open_input(&formatContext, videoPath, null, null) != 0)
            {
                throw new InvalidOperationException("avformat_open_input failed for background video.");
            }

            if (ffmpeg.avformat_find_stream_info(formatContext, null) < 0)
            {
                throw new InvalidOperationException("avformat_find_stream_info failed.");
            }

            var streamIndex = ffmpeg.av_find_best_stream(formatContext, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (streamIndex < 0)
            {
                DiagnosticConsole.Warn("Background media opened, but no video stream was found.");
                ffmpeg.avformat_close_input(&formatContext);
                return null;
            }

            var stream = formatContext->streams[streamIndex];
            DiagnosticConsole.Info($"Background video stream found at {stream->codecpar->width}x{stream->codecpar->height}, codec {(int)stream->codecpar->codec_id}.");
            var codec = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (codec is null)
            {
                throw new InvalidOperationException("No decoder was found for the video stream.");
            }

            var codecContext = ffmpeg.avcodec_alloc_context3(codec);
            ffmpeg.avcodec_parameters_to_context(codecContext, stream->codecpar);
            if (ffmpeg.avcodec_open2(codecContext, codec, null) < 0)
            {
                throw new InvalidOperationException("avcodec_open2 failed for the video stream.");
            }

            DiagnosticConsole.Info($"Background video decoder opened with pixel format {codecContext->pix_fmt}.");
            var useNativeYuv420 = false;

            var decodedFrame = ffmpeg.av_frame_alloc();
            var packet = ffmpeg.av_packet_alloc();
            var swsContext = useNativeYuv420
                ? null
                : ffmpeg.sws_getContext(
                    codecContext->width,
                    codecContext->height,
                    codecContext->pix_fmt,
                    codecContext->width,
                    codecContext->height,
                    AVPixelFormat.AV_PIX_FMT_BGRA,
                    2,
                    null,
                    null,
                    null);

            var bufferSize = useNativeYuv420
                ? 1
                : ffmpeg.av_image_get_buffer_size(AVPixelFormat.AV_PIX_FMT_BGRA, codecContext->width, codecContext->height, 1);
            var buffer = new byte[bufferSize];
            var pendingBuffer = new byte[bufferSize];
            var handle = useNativeYuv420 ? default : GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var dstData = new byte_ptrArray4();
            var dstLineSize = new int_array4();
            if (!useNativeYuv420)
            {
                ffmpeg.av_image_fill_arrays(ref dstData, ref dstLineSize, (byte*)handle.AddrOfPinnedObject(), AVPixelFormat.AV_PIX_FMT_BGRA, codecContext->width, codecContext->height, 1);
                DiagnosticConsole.Info($"Configured sws_scale output for background video: target=BGRA, bufferSize={bufferSize}, dstPitch={dstLineSize[0]}.");
            }

            return new VideoDecoderState(
                formatContext,
                codecContext,
                decodedFrame,
                packet,
                swsContext,
                streamIndex,
                stream->time_base,
                stream->avg_frame_rate.den != 0 ? ffmpeg.av_q2d(stream->avg_frame_rate) : 0,
                useNativeYuv420,
                codecContext->width,
                codecContext->height,
                buffer,
                pendingBuffer,
                handle,
                dstData,
                dstLineSize);
        }

        public bool TryAdvanceTo(double targetSeconds, out VideoFrameData frameData)
        {
            frameData = default;

            if (_hasPendingFrame && _pendingFrameData.PresentationTimestamp <= targetSeconds + 0.05)
            {
                frameData = _pendingFrameData;
                _hasPendingFrame = false;
                if (ShouldLogVerboseEvent(++_decodedFrameLogCount, 60))
                {
                    DiagnosticConsole.Info($"Using buffered video frame at {frameData.PresentationTimestamp:F3}s for target {targetSeconds:F3}s. pitch={frameData.Pitch}, sample={DescribeBytes(frameData.BgraPixels ?? Array.Empty<byte>())}.");
                }
                return true;
            }

            if (_hasPendingFrame)
            {
                _advanceMissLogCount++;
                if (ShouldLogVerboseEvent(_advanceMissLogCount, 60))
                {
                    DiagnosticConsole.Info($"Pending video frame at {_pendingFrameData.PresentationTimestamp:F3}s is still ahead of target {targetSeconds:F3}s. Waiting without decoding further. missCount={_advanceMissLogCount}.");
                }
                return false;
            }

            while (!_eof)
            {
                if (ffmpeg.av_read_frame(_formatContext, _packet) < 0)
                {
                    _eof = true;
                    ffmpeg.avcodec_send_packet(_codecContext, null);
                }
                else
                {
                    if (_packet->stream_index != _streamIndex)
                    {
                        ffmpeg.av_packet_unref(_packet);
                        continue;
                    }

                    ffmpeg.avcodec_send_packet(_codecContext, _packet);
                    ffmpeg.av_packet_unref(_packet);
                }

                while (ffmpeg.avcodec_receive_frame(_codecContext, _decodedFrame) == 0)
                {
                    var presentationTimestamp = GetPresentationTimestamp(_decodedFrame);
                    var decodedFrameData = _useNativeYuv420
                        ? CreateYuvFrameData(_decodedFrame, presentationTimestamp, Width, Height)
                        : CreatePackedFrameData(_decodedFrame, presentationTimestamp);

                    if (presentationTimestamp > targetSeconds + 0.05)
                    {
                        _pendingFrameData = decodedFrameData;
                        _hasPendingFrame = true;
                        if (ShouldLogVerboseEvent(++_bufferedFrameLogCount, 60))
                        {
                            DiagnosticConsole.Info($"Buffered future video frame #{_bufferedFrameLogCount} at {presentationTimestamp:F3}s for target {targetSeconds:F3}s. pitch={decodedFrameData.Pitch}, sample={DescribeBytes(decodedFrameData.BgraPixels ?? Array.Empty<byte>())}.");
                        }
                        return false;
                    }

                    frameData = decodedFrameData;
                    if (ShouldLogVerboseEvent(++_decodedFrameLogCount, 60))
                    {
                        DiagnosticConsole.Info($"Decoded video frame #{_decodedFrameLogCount} at {presentationTimestamp:F3}s for target {targetSeconds:F3}s. pitch={decodedFrameData.Pitch}, sample={DescribeBytes(decodedFrameData.BgraPixels ?? Array.Empty<byte>())}.");
                    }
                    return true;
                }

                if (_eof)
                {
                    break;
                }
            }

            _advanceMissLogCount++;
            if (ShouldLogVerboseEvent(_advanceMissLogCount, 60))
            {
                DiagnosticConsole.Info($"Video decoder had no frame ready for target {targetSeconds:F3}s. eof={_eof}, pending={_hasPendingFrame}, missCount={_advanceMissLogCount}.");
            }
            return false;
        }

        private VideoFrameData CreatePackedFrameData(AVFrame* decodedFrame, double presentationTimestamp)
        {
            ffmpeg.sws_scale(
                _swsContext,
                decodedFrame->data,
                decodedFrame->linesize,
                0,
                _codecContext->height,
                _dstData,
                _dstLineSize);

            return new VideoFrameData(_buffer, _dstLineSize[0], presentationTimestamp);
        }

        private static VideoFrameData CreateYuvFrameData(AVFrame* decodedFrame, double presentationTimestamp, int width, int height)
        {
            var chromaHeight = Math.Max(1, height / 2);
            var yPlane = new byte[decodedFrame->linesize[0] * height];
            var uPlane = new byte[decodedFrame->linesize[1] * chromaHeight];
            var vPlane = new byte[decodedFrame->linesize[2] * chromaHeight];

            Marshal.Copy((IntPtr)decodedFrame->data[0], yPlane, 0, yPlane.Length);
            Marshal.Copy((IntPtr)decodedFrame->data[1], uPlane, 0, uPlane.Length);
            Marshal.Copy((IntPtr)decodedFrame->data[2], vPlane, 0, vPlane.Length);

            return new VideoFrameData(
                null,
                0,
                presentationTimestamp,
                yPlane,
                decodedFrame->linesize[0],
                uPlane,
                decodedFrame->linesize[1],
                vPlane,
                decodedFrame->linesize[2]);
        }

        private double GetPresentationTimestamp(AVFrame* frame)
        {
            var pts = frame->best_effort_timestamp;
            return pts == ffmpeg.AV_NOPTS_VALUE ? 0 : pts * ffmpeg.av_q2d(_timeBase);
        }

        public void Dispose()
        {
            if (_decodedFrame is not null)
            {
                var frame = _decodedFrame;
                ffmpeg.av_frame_free(&frame);
                _decodedFrame = null;
            }

            if (_packet is not null)
            {
                var packet = _packet;
                ffmpeg.av_packet_free(&packet);
                _packet = null;
            }

            if (_codecContext is not null)
            {
                var codecContext = _codecContext;
                ffmpeg.avcodec_free_context(&codecContext);
                _codecContext = null;
            }

            if (_formatContext is not null)
            {
                var formatContext = _formatContext;
                ffmpeg.avformat_close_input(&formatContext);
                _formatContext = null;
            }

            if (_swsContext is not null)
            {
                ffmpeg.sws_freeContext(_swsContext);
                _swsContext = null;
            }

            if (_bufferHandle.IsAllocated)
            {
                _bufferHandle.Free();
            }
        }
    }

    private readonly record struct VideoFrameData(
        byte[]? BgraPixels,
        int Pitch,
        double PresentationTimestamp,
        byte[]? YPlane = null,
        int YPitch = 0,
        byte[]? UPlane = null,
        int UPitch = 0,
        byte[]? VPlane = null,
        int VPitch = 0)
    {
        public bool IsYuv420 => YPlane is not null && UPlane is not null && VPlane is not null;
    }
}

public sealed class GameplayLaunchContext
{
    public required Song Song { get; init; }

    public required string PlayerOneName { get; init; }

    public required string PlayerTwoName { get; init; }

    public required bool ShowPlayerTwo { get; init; }

    public TimeSpan ChartOffset { get; init; } = TimeSpan.Zero;

    public Func<TimeSpan>? ChartOffsetProvider { get; init; }

    public bool ShowSyncDebugOverlay { get; init; }
}

internal sealed record LyricPhrase(
    IReadOnlyList<PitchWindow> Notes,
    TimeSpan StartTime,
    TimeSpan EndTime);

internal readonly record struct LyricPhraseCacheKey(
    Song Song,
    VocalPart Part);

internal readonly record struct TextCacheKey(
    IntPtr Renderer,
    IntPtr Font,
    string Text,
    byte R,
    byte G,
    byte B,
    byte A);

internal readonly record struct CachedTextTexture(
    IntPtr Texture,
    int Width,
    int Height);

internal readonly record struct StandaloneLaunchOptions(
    string SongFilePath,
    string PlayerOneName,
    string PlayerTwoName,
    bool ShowPlayerTwo);
