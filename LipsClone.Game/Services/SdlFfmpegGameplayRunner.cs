using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using LipsClone.Game.Models;
using SDL2;

namespace LipsClone.Game.Services;

public sealed unsafe class SdlFfmpegGameplayRunner : IDisposable
{
    private const double TargetFramesPerSecond = 120d;
    private const double VocalLevelStepPercent = 10d;
    private const double PlaybackSpeedStepPercent = 5d;
    private const double MinimumPitchConfidence = 0.40d;
    private const double AcceptablePitchDeltaSemitones = 1.05d;
    private const double FullAccuracyPitchDeltaSemitones = 1.05d;
    private const double VideoFrameTimestampToleranceSeconds = 0.002d;
    private static readonly TimeSpan GameplayOverlayStatusDuration = TimeSpan.FromSeconds(1.6);
    private static bool _loggedRenderCopyFailure;
    private static int _videoTextureReplaceCount;
    private static int _videoRenderCopyCount;
    private static int _videoNoTextureCount;
    private static int _videoAdvanceMissCount;
    private static readonly Dictionary<LyricPhraseCacheKey, IReadOnlyList<LyricPhrase>> LyricPhraseCache = new();
    private static readonly Dictionary<LyricPhraseCacheKey, IReadOnlyList<PitchWindow>> LaneNotesCache = new();
    private static readonly Dictionary<TextCacheKey, CachedTextTexture> TextTextureCache = new();
    private bool _loggedEmbeddedFirstFrameUpload;
    private Process? _gameplayProcess;
    private GameplayLaunchContext? _embeddedContext;
    private GameplayClock? _embeddedClock;
    private AudioPlaybackState? _embeddedAudioPlayback;
    private GameplayPerformanceState? _embeddedPerformanceState;
    private VideoDecoderState? _embeddedDecoder;
    private IntPtr _embeddedVideoTexture;
    private IntPtr _embeddedTitleFont;
    private IntPtr _embeddedBodyFont;
    private double _embeddedLastPresentedFramePts = -1;
    private long _embeddedLastRenderTimestamp;
    private double _embeddedSmoothedRenderFps;
    private string? _gameplayOverlayStatus;
    private long _gameplayOverlayStatusUntilTimestamp;

    private static TimeSpan ResolveChartOffset(GameplayLaunchContext context)
    {
        if (context.ChartOffsetProvider is not null)
        {
            return context.ChartOffsetProvider();
        }

        return context.ChartOffset;
    }

    private static TimeSpan ResolveChartTime(TimeSpan mediaTime, TimeSpan chartDelay)
    {
        return mediaTime - chartDelay;
    }

    public event EventHandler<string>? StatusChanged;

    public event EventHandler? Completed;

    public bool IsRunning => _gameplayProcess is { HasExited: false } || _embeddedContext is not null;

    public bool IsAwaitingResultsAcknowledgement => _embeddedClock?.AwaitingResultsAcknowledgement ?? false;

    public bool TryAdjustEmbeddedVocalLevel(int direction)
    {
        if (_embeddedAudioPlayback is null)
        {
            ShowGameplayOverlayStatus("Vocal mix unavailable");
            return false;
        }

        if (!_embeddedAudioPlayback.TryAdjustVocalLevel(direction * VocalLevelStepPercent, out var vocalLevelPercent))
        {
            ShowGameplayOverlayStatus("Vocal mix unavailable");
            return false;
        }

        ShowGameplayOverlayStatus($"Vocals {vocalLevelPercent:0}%");
        return true;
    }

    public bool TryAdjustEmbeddedPlaybackSpeed(int direction)
    {
        if (_embeddedAudioPlayback is null)
        {
            ShowGameplayOverlayStatus("Speed unavailable");
            return false;
        }

        _embeddedAudioPlayback.AdjustPlaybackSpeed(direction * PlaybackSpeedStepPercent, out var playbackSpeedPercent);
        ShowGameplayOverlayStatus($"Speed {playbackSpeedPercent:0}%");
        return true;
    }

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
            var startInfo = BuildLaunchStartInfo(songFilePath, context.PlayerOneName, context.PlayerTwoName, context.ShowPlayerTwo, ResolveChartOffset(context));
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

    public bool TryAcknowledgeResults()
    {
        if (_embeddedClock?.AwaitingResultsAcknowledgement == true)
        {
            StopEmbeddedSession(raiseCompleted: true);
            return true;
        }

        return false;
    }

    public void StartEmbedded(IntPtr renderer, GameplayLaunchContext context)
    {
        StopEmbeddedSession(raiseCompleted: false);

        SdlFfmpegRuntimeState.Initialize();
        if (!SdlFfmpegRuntimeState.IsReady)
        {
            PublishStatus(SdlFfmpegRuntimeState.InitializationError ?? "SDL + FFmpeg runtime is not ready.");
            Completed?.Invoke(this, EventArgs.Empty);
            return;
        }

        _embeddedContext = context;
        _embeddedClock = new GameplayClock(TimeSpan.FromSeconds(3));
        _embeddedClock.Restart();
        _embeddedLastPresentedFramePts = -1;
        _embeddedLastRenderTimestamp = 0;
        _embeddedSmoothedRenderFps = 0;
        _loggedEmbeddedFirstFrameUpload = false;
        _embeddedTitleFont = OpenFont(42);
        _embeddedBodyFont = OpenFont(24);
        DiagnosticConsole.Info($"Embedded gameplay video bootstrap for '{context.Song.Title}' by '{context.Song.Artist}'.");
        _embeddedAudioPlayback = AudioPlaybackState.TryCreate(context.Song, context.GetEffectivePlaybackVolume());
        _embeddedPerformanceState = GameplayPerformanceState.TryCreate(context);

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
        if (_embeddedContext is null || _embeddedClock is null)
        {
            return;
        }

        var renderFps = UpdateRenderFps(ref _embeddedLastRenderTimestamp, ref _embeddedSmoothedRenderFps);
        var chartOffset = ResolveChartOffset(_embeddedContext);
        var timing = _embeddedClock.Advance(_embeddedAudioPlayback, _embeddedContext.Song, chartOffset);
        _embeddedPerformanceState?.Update(timing.ChartTime);

        if (_embeddedDecoder is not null && !timing.IsFinished)
        {
            var videoTimeSeconds = ResolveVideoTimeSeconds(timing.MediaTime, _embeddedContext.Song.VideoGap);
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
                    DiagnosticConsole.Info($"Embedded gameplay is waiting for the next video frame. waitCount={_videoAdvanceMissCount}, mediaTime={timing.MediaTime.TotalSeconds:F3}s, chartTime={timing.ChartTime.TotalSeconds:F3}s, targetVideoTime={videoTimeSeconds:F3}s, lastPresentedFrame={_embeddedLastPresentedFramePts:F3}s, textureReady={_embeddedVideoTexture != IntPtr.Zero}.");
                }
            }
        }

        RenderFrame(
            renderer,
            _embeddedVideoTexture,
            _embeddedTitleFont,
            _embeddedBodyFont,
            _embeddedContext,
            timing.MediaTime,
            timing.ChartTime,
            chartOffset,
            timing.PrerollRemaining,
            timing.IsPreroll,
            timing.IsFinished,
            _embeddedPerformanceState,
            _embeddedLastPresentedFramePts,
            _embeddedDecoder?.NominalFramesPerSecond ?? 0,
            renderFps,
            GetGameplayOverlayStatus(),
            outputWidth,
            outputHeight,
            presentFrame: false);

        if (timing.CompletionJustReached)
        {
            _embeddedPerformanceState?.FinalizeAll(timing.ChartTime);
            PublishStatus("Song complete. Press Enter to continue.");
        }
    }

    public static bool TryHandleStandaloneLaunch(string[] args)
    {
        if (TryParseTimingHarnessArguments(args, out var harnessOptions))
        {
            var harnessSongLoader = new SongAssetLoader(new UltraStarSongParser());
            var harnessSong = harnessSongLoader.LoadSong(harnessOptions.SongFilePath);
            GameplayTimingHarness.Run(new GameplayTimingHarnessOptions(
                harnessSong,
                harnessOptions.ChartOffset,
                harnessOptions.Step,
                harnessOptions.Duration));
            return true;
        }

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
            ShowPlayerTwo = options.ShowPlayerTwo,
            ChartOffset = options.ChartOffset
        }, CancellationToken.None);
        return true;
    }

    private static bool TryParseTimingHarnessArguments(string[] args, out TimingHarnessLaunchOptions options)
    {
        options = default;

        if (!args.Contains("--sync-harness") && !args.Contains("--gameplay-sync-harness"))
        {
            return false;
        }

        string? songFilePath = null;
        var chartOffset = TimeSpan.Zero;
        var step = TimeSpan.FromMilliseconds(1000d / TargetFramesPerSecond);
        var duration = TimeSpan.Zero;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--song-file" when index + 1 < args.Length:
                    songFilePath = args[++index];
                    break;
                case "--chart-offset-ms" when index + 1 < args.Length:
                    chartOffset = TimeSpan.FromMilliseconds(double.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
                case "--harness-step-ms" when index + 1 < args.Length:
                    step = TimeSpan.FromMilliseconds(double.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
                case "--harness-duration-seconds" when index + 1 < args.Length:
                    duration = TimeSpan.FromSeconds(double.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(songFilePath))
        {
            throw new InvalidOperationException("Gameplay sync harness launch is missing '--song-file'.");
        }

        options = new TimingHarnessLaunchOptions(songFilePath, chartOffset, step, duration);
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
        var chartOffset = TimeSpan.Zero;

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
                case "--chart-offset-ms" when index + 1 < args.Length:
                    chartOffset = TimeSpan.FromMilliseconds(double.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(songFilePath))
        {
            throw new InvalidOperationException("Standalone SDL gameplay launch is missing '--song-file'.");
        }

        options = new StandaloneLaunchOptions(songFilePath, playerOneName, playerTwoName, showPlayerTwo, chartOffset);
        return true;
    }

    private static ProcessStartInfo BuildLaunchStartInfo(string songFilePath, string playerOneName, string playerTwoName, bool showPlayerTwo, TimeSpan chartOffset)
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
        startInfo.ArgumentList.Add("--chart-offset-ms");
        startInfo.ArgumentList.Add(chartOffset.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture));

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
        _embeddedPerformanceState?.Dispose();
        _embeddedPerformanceState = null;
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
        _embeddedClock = null;
        _embeddedLastPresentedFramePts = -1;
        _gameplayOverlayStatus = null;
        _gameplayOverlayStatusUntilTimestamp = 0;
        ClearTextTextureCache();

        if (raiseCompleted)
        {
            PublishStatus("Embedded SDL gameplay finished.");
            Completed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ShowGameplayOverlayStatus(string message)
    {
        _gameplayOverlayStatus = message;
        _gameplayOverlayStatusUntilTimestamp = Stopwatch.GetTimestamp() + (long)(GameplayOverlayStatusDuration.TotalSeconds * Stopwatch.Frequency);
    }

    private string? GetGameplayOverlayStatus()
    {
        if (string.IsNullOrWhiteSpace(_gameplayOverlayStatus))
        {
            return null;
        }

        if (Stopwatch.GetTimestamp() > _gameplayOverlayStatusUntilTimestamp)
        {
            _gameplayOverlayStatus = null;
            _gameplayOverlayStatusUntilTimestamp = 0;
            return null;
        }

        return _gameplayOverlayStatus;
    }

    private void RunLoop(GameplayLaunchContext context, CancellationToken cancellationToken)
    {
        SdlFfmpegRuntimeState.Initialize();
        if (!SdlFfmpegRuntimeState.IsReady)
        {
            PublishStatus(SdlFfmpegRuntimeState.InitializationError ?? "SDL + FFmpeg runtime is not ready.");
            Completed?.Invoke(this, EventArgs.Empty);
            return;
        }

        IntPtr window = IntPtr.Zero;
        IntPtr renderer = IntPtr.Zero;
        IntPtr videoTexture = IntPtr.Zero;
        IntPtr titleFont = IntPtr.Zero;
        IntPtr bodyFont = IntPtr.Zero;
        AudioPlaybackState? audioPlayback = null;
        GameplayPerformanceState? performanceState = null;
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
            audioPlayback = AudioPlaybackState.TryCreate(context.Song, context.GetEffectivePlaybackVolume());
            performanceState = GameplayPerformanceState.TryCreate(context);

            decoder = VideoDecoderState.TryCreate(context.Song);
            if (decoder is not null)
            {
                var initialVideoSeconds = Math.Max(0, -context.Song.VideoGap.TotalSeconds);
                if (decoder.TryAdvanceTo(initialVideoSeconds, out var initialFrameData))
                {
                    videoTexture = ReplaceVideoTexture(renderer, videoTexture, decoder.Width, decoder.Height, initialFrameData, "standalone gameplay initial frame");
                }
            }

            var gameplayClock = new GameplayClock(TimeSpan.FromSeconds(3));
            gameplayClock.Restart();
            var lastPresentedFramePts = -1.0;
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
                    if (!gameplayClock.AwaitingResultsAcknowledgement &&
                        sdlEvent.type == SDL.SDL_EventType.SDL_KEYDOWN &&
                        sdlEvent.key.keysym.sym is SDL.SDL_Keycode.SDLK_UP or SDL.SDL_Keycode.SDLK_DOWN)
                    {
                        if (audioPlayback is not null &&
                            audioPlayback.TryAdjustVocalLevel(
                                sdlEvent.key.keysym.sym == SDL.SDL_Keycode.SDLK_UP ? VocalLevelStepPercent : -VocalLevelStepPercent,
                                out var vocalLevelPercent))
                        {
                            ShowGameplayOverlayStatus($"Vocals {vocalLevelPercent:0}%");
                        }
                        else
                        {
                            ShowGameplayOverlayStatus("Vocal mix unavailable");
                        }

                        continue;
                    }

                    if (!gameplayClock.AwaitingResultsAcknowledgement &&
                        sdlEvent.type == SDL.SDL_EventType.SDL_KEYDOWN &&
                        sdlEvent.key.keysym.sym is SDL.SDL_Keycode.SDLK_LEFT or SDL.SDL_Keycode.SDLK_RIGHT)
                    {
                        if (audioPlayback is not null)
                        {
                            audioPlayback.AdjustPlaybackSpeed(
                                sdlEvent.key.keysym.sym == SDL.SDL_Keycode.SDLK_RIGHT ? PlaybackSpeedStepPercent : -PlaybackSpeedStepPercent,
                                out var playbackSpeedPercent);
                            ShowGameplayOverlayStatus($"Speed {playbackSpeedPercent:0}%");
                        }
                        else
                        {
                            ShowGameplayOverlayStatus("Speed unavailable");
                        }

                        continue;
                    }

                    if (sdlEvent.type == SDL.SDL_EventType.SDL_QUIT ||
                        (sdlEvent.type == SDL.SDL_EventType.SDL_KEYDOWN &&
                         sdlEvent.key.keysym.sym == SDL.SDL_Keycode.SDLK_ESCAPE &&
                         !gameplayClock.AwaitingResultsAcknowledgement))
                    {
                        running = false;
                        break;
                    }

                    if (gameplayClock.AwaitingResultsAcknowledgement &&
                        sdlEvent.type == SDL.SDL_EventType.SDL_KEYDOWN &&
                        sdlEvent.key.repeat == 0 &&
                        (sdlEvent.key.keysym.sym == SDL.SDL_Keycode.SDLK_RETURN ||
                         sdlEvent.key.keysym.sym == SDL.SDL_Keycode.SDLK_KP_ENTER))
                    {
                        running = false;
                        break;
                    }
                }

                var chartOffset = ResolveChartOffset(context);
                var timing = gameplayClock.Advance(audioPlayback, context.Song, chartOffset);
                performanceState?.Update(timing.ChartTime);

                if (decoder is not null && !timing.IsFinished)
                {
                    var videoTimeSeconds = ResolveVideoTimeSeconds(timing.MediaTime, context.Song.VideoGap);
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
                    timing.MediaTime,
                    timing.ChartTime,
                    chartOffset,
                    timing.PrerollRemaining,
                    timing.IsPreroll,
                    timing.IsFinished,
                    performanceState,
                    lastPresentedFramePts,
                    decoder?.NominalFramesPerSecond ?? 0,
                    renderFps,
                    GetGameplayOverlayStatus(),
                    outputWidth,
                    outputHeight);

                if (timing.CompletionJustReached)
                {
                    performanceState?.FinalizeAll(timing.ChartTime);
                    PublishStatus("Song complete. Press Enter to continue.");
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
            performanceState?.Dispose();
            decoder?.Dispose();
            ClearTextTextureCache();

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
        GameplayPerformanceState? performanceState,
        double lastPresentedFramePts,
        double videoFramesPerSecond,
        double renderFramesPerSecond,
        string? temporaryStatus,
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

        DrawHud(renderer, titleFont, context.PlayerOneName, performanceState?.PlayerOne.ScoreDisplay ?? "0000000", gameplayRect.x + horizontalMargin, Math.Max(18, outputHeight / 36), new SDL.SDL_Color { r = 255, g = 78, b = 120, a = 255 });
        if (context.ShowPlayerTwo)
        {
            DrawHud(renderer, titleFont, context.PlayerTwoName, performanceState?.PlayerTwo?.ScoreDisplay ?? "0000000", gameplayRect.x + horizontalMargin, outputHeight - Math.Max(54, outputHeight / 12), new SDL.SDL_Color { r = 74, g = 214, b = 255, a = 255 });
        }

        DrawPianoRoll(renderer, bodyFont, context.Song, chartTime, true, new SDL.SDL_Color { r = 255, g = 92, b = 136, a = 255 }, true, gameplayRect, VocalPart.PlayerOne, performanceState?.PlayerOne, isSoloLayout: !context.ShowPlayerTwo);
        DrawPianoRoll(renderer, bodyFont, context.Song, chartTime, false, new SDL.SDL_Color { r = 88, g = 224, b = 255, a = 255 }, context.ShowPlayerTwo, gameplayRect, VocalPart.PlayerTwo, performanceState?.PlayerTwo, isSoloLayout: false);
        DrawLyrics(renderer, titleFont, bodyFont, context, chartTime, gameplayRect);
        DrawTemporaryStatus(renderer, bodyFont, temporaryStatus, gameplayRect);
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
            DrawResultsOverlay(renderer, titleFont, bodyFont, context, performanceState, gameplayRect);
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

        _videoTextureReplaceCount++;
        if (ShouldLogVerboseEvent(_videoTextureReplaceCount, 60))
        {
            DiagnosticConsole.Info($"{contextLabel}: replacing texture #{_videoTextureReplaceCount} for frame pts={frameData.PresentationTimestamp:F3}s, size={width}x{height}, pitch={frameData.Pitch}, bufferLength={frameData.BgraPixels.Length}, sample={DescribeBytes(frameData.BgraPixels)}.");
        }

        var texture = existingTexture;
        var needsNewTexture = texture == IntPtr.Zero;
        if (!needsNewTexture)
        {
            SDL.SDL_QueryTexture(texture, out var textureFormat, out _, out var textureWidth, out var textureHeight);
            needsNewTexture = textureWidth != width || textureHeight != height || textureFormat != SDL.SDL_PIXELFORMAT_ARGB8888;
            if (needsNewTexture)
            {
                SDL.SDL_DestroyTexture(texture);
                texture = IntPtr.Zero;
            }
        }

        if (needsNewTexture)
        {
            texture = SDL.SDL_CreateTexture(
                renderer,
                SDL.SDL_PIXELFORMAT_ARGB8888,
                (int)SDL.SDL_TextureAccess.SDL_TEXTUREACCESS_STREAMING,
                width,
                height);
            if (texture == IntPtr.Zero)
            {
                DiagnosticConsole.Warn($"SDL_CreateTexture failed for {contextLabel}: {SDL.SDL_GetError()}");
                return existingTexture;
            }

            SDL.SDL_SetTextureBlendMode(texture, SDL.SDL_BlendMode.SDL_BLENDMODE_NONE);
            if (ShouldLogVerboseEvent(_videoTextureReplaceCount, 60))
            {
                SDL.SDL_QueryTexture(texture, out var textureFormat, out var textureAccess, out var textureWidth, out var textureHeight);
                DiagnosticConsole.Info($"{contextLabel}: created streaming SDL texture #{_videoTextureReplaceCount}. texture={textureWidth}x{textureHeight}, format=0x{textureFormat:X}, access={textureAccess}.");
            }
        }

        var fullRect = new SDL.SDL_Rect { x = 0, y = 0, w = width, h = height };
        fixed (byte* pixelPointer = frameData.BgraPixels)
        {
            if (SDL.SDL_UpdateTexture(texture, ref fullRect, (IntPtr)pixelPointer, frameData.Pitch) != 0)
            {
                DiagnosticConsole.Warn($"SDL_UpdateTexture failed for {contextLabel}: {SDL.SDL_GetError()}");
                if (texture != existingTexture && texture != IntPtr.Zero)
                {
                    SDL.SDL_DestroyTexture(texture);
                }

                return existingTexture;
            }
        }

        return texture;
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

    private static void DrawPianoRoll(IntPtr renderer, IntPtr lyricFont, Song song, TimeSpan currentTime, bool isTop, SDL.SDL_Color accent, bool visible, SDL.SDL_Rect gameplayRect, VocalPart lanePart, PlayerPerformanceState? performanceState, bool isSoloLayout)
    {
        if (!visible && !isTop)
        {
            return;
        }

        var laneTime = currentTime;
        var laneLeft = gameplayRect.x + Math.Max(10, gameplayRect.w / 60);
        var laneWidth = gameplayRect.w - (laneLeft - gameplayRect.x) * 2;
        var laneHeight = Math.Max(124, gameplayRect.h / 5);
        var laneTop = isSoloLayout
            ? (gameplayRect.h - laneHeight) / 2 - Math.Max(24, gameplayRect.h / 18)
            : isTop
            ? Math.Max(86, gameplayRect.h / 8)
            : gameplayRect.h - laneHeight - Math.Max(90, gameplayRect.h / 8);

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

        var pixelsPerSecond = Math.Max(144d, gameplayRect.w * 0.155);
        var centerX = laneLeft + (int)(laneWidth * 0.32);
        DrawBeatGrid(renderer, song, laneTime, centerX, pixelsPerSecond, laneLeft, laneWidth, laneTop, laneHeight);

        var laneNotes = GetLaneNotes(song, lanePart, visible);
        if (laneNotes.Count == 0)
        {
            return;
        }

        var minPitch = song.MinPitch;
        var maxPitch = song.MaxPitch;
        var pitchRange = Math.Max(1, maxPitch - minPitch);

        SDL.SDL_SetRenderDrawColor(renderer, accent.r, accent.g, accent.b, accent.a);

        foreach (var note in laneNotes)
        {
            var noteStartX = GetTimelineX(note.StartTime, laneTime, centerX, pixelsPerSecond);
            var noteEndX = GetTimelineX(note.StartTime + note.Duration, laneTime, centerX, pixelsPerSecond);
            var noteWidth = Math.Max(2, noteEndX - noteStartX);
            if (noteEndX < laneLeft - 48 || noteStartX > laneLeft + laneWidth + 48)
            {
                continue;
            }

            var noteY = note.IsRap
                ? GetRapNoteY(laneTop, laneHeight, 22)
                : GetPitchTrackY(laneTop, laneHeight, (note.TargetPitch - minPitch) / (double)pitchRange);
            var noteProgress = performanceState?.GetNoteProgress(note);
            if (note.IsRap)
            {
                DrawMicrophoneMarker(renderer, noteStartX, noteY, noteWidth, 22, accent);
                DrawLaneNoteLyric(renderer, lyricFont, NormalizeLyric(note.Lyric), noteStartX, noteWidth, noteY + 28);
                continue;
            }

            var glow = new SDL.SDL_Rect { x = noteStartX - 3, y = noteY - 3, w = noteWidth + 6, h = 28 };
            FillRect(renderer, glow, new SDL.SDL_Color { r = accent.r, g = accent.g, b = accent.b, a = 64 });
            var rect = new SDL.SDL_Rect { x = noteStartX, y = noteY, w = noteWidth, h = 22 };
            SDL.SDL_RenderFillRect(renderer, ref rect);
            var noteHighlight = new SDL.SDL_Rect { x = noteStartX + 2, y = noteY + 2, w = Math.Max(1, noteWidth - 4), h = 6 };
            FillRect(renderer, noteHighlight, new SDL.SDL_Color { r = 255, g = 255, b = 255, a = 78 });
            if (noteProgress is not null)
            {
                foreach (var hitSegment in noteProgress.GetRenderedSegments(currentTime))
                {
                    var segmentStartFraction = note.Duration > TimeSpan.Zero
                        ? Math.Clamp((hitSegment.Start - note.StartTime).TotalMilliseconds / note.Duration.TotalMilliseconds, 0d, 1d)
                        : 0d;
                    var segmentEndFraction = note.Duration > TimeSpan.Zero
                        ? Math.Clamp((hitSegment.End - note.StartTime).TotalMilliseconds / note.Duration.TotalMilliseconds, 0d, 1d)
                        : 0d;
                    if (segmentEndFraction <= segmentStartFraction)
                    {
                        continue;
                    }

                    var goldX = noteStartX + (int)Math.Round(noteWidth * segmentStartFraction);
                    var goldWidth = Math.Max(3, (int)Math.Round(noteWidth * (segmentEndFraction - segmentStartFraction)));
                    var goldGlow = new SDL.SDL_Rect { x = goldX - 2, y = noteY - 4, w = goldWidth + 4, h = 30 };
                    FillRect(renderer, goldGlow, new SDL.SDL_Color { r = 255, g = 232, b = 122, a = 110 });
                    var goldRect = new SDL.SDL_Rect { x = goldX, y = noteY, w = goldWidth, h = 22 };
                    FillRect(renderer, goldRect, new SDL.SDL_Color { r = 255, g = 213, b = 74, a = 255 });
                    var goldHighlight = new SDL.SDL_Rect { x = goldX + 1, y = noteY + 1, w = Math.Max(1, goldWidth - 2), h = 6 };
                    FillRect(renderer, goldHighlight, new SDL.SDL_Color { r = 255, g = 248, b = 186, a = 220 });
                }
            }

            var lyric = NormalizeLyric(note.Lyric);
            if (!string.IsNullOrWhiteSpace(lyric))
            {
                var lyricWidth = MeasureTextWidth(lyricFont, lyric);
                if (lyricWidth <= noteWidth + 48)
                {
                    DrawLaneNoteLyric(renderer, lyricFont, lyric, noteStartX, noteWidth, noteY + 28);
                }
            }
        }

        SDL.SDL_SetRenderDrawColor(renderer, 255, 255, 255, 180);
        SDL.SDL_RenderDrawLine(renderer, centerX, laneTop, centerX, laneTop + laneHeight);

        if (performanceState is not null)
        {
            if (performanceState.CurrentNote?.IsRap == true)
            {
                if (performanceState.HasRecentSignal)
                {
                    var starColor = performanceState.IsCurrentPitchCorrect
                        ? new SDL.SDL_Color { r = 255, g = 222, b = 92, a = 255 }
                        : new SDL.SDL_Color { r = 255, g = 255, b = 255, a = 245 };
                    DrawPitchStar(renderer, centerX, GetRapNoteY(laneTop, laneHeight, 22) + 11, 13, starColor);
                }
            }
            else if (performanceState.GetDisplayedMidiPitch(currentTime) is double midiPitch)
            {
                var relativePitch = Math.Clamp((midiPitch - minPitch) / (double)pitchRange, 0d, 1d);
                var starY = GetPitchTrackY(laneTop, laneHeight, relativePitch);
                var starColor = performanceState.IsCurrentPitchCorrect
                    ? new SDL.SDL_Color { r = 255, g = 222, b = 92, a = 255 }
                    : new SDL.SDL_Color { r = 255, g = 255, b = 255, a = 245 };
                DrawPitchStar(renderer, centerX, starY + 11, 13, starColor);
            }
        }

        DrawPhrasePopup(renderer, lyricFont, performanceState?.GetActivePhrasePopup(currentTime), centerX, laneTop, laneHeight, isTop, accent);
    }

    private static void DrawPhrasePopup(
        IntPtr renderer,
        IntPtr font,
        PhrasePopupState? popup,
        int hitX,
        int laneTop,
        int laneHeight,
        bool isTopLane,
        SDL.SDL_Color accent)
    {
        if (popup is not PhrasePopupState popupValue)
        {
            return;
        }

        var fadeDuration = TimeSpan.FromSeconds(1.75);
        var elapsed = popupValue.Elapsed;
        if (elapsed < TimeSpan.Zero || elapsed > fadeDuration)
        {
            return;
        }

        var progress = Math.Clamp(elapsed.TotalMilliseconds / fadeDuration.TotalMilliseconds, 0d, 1d);
        var alpha = (byte)Math.Round((1d - progress) * 255d);
        var drift = (int)Math.Round(progress * 18d);
        var y = isTopLane
            ? laneTop + laneHeight + 18 + drift
            : laneTop - 40 - drift;

        var glowColor = WithAlpha(accent, (byte)Math.Min(180, (int)alpha));
        var textColor = WithAlpha(new SDL.SDL_Color { r = 255, g = 244, b = 176, a = 255 }, alpha);
        DrawCenteredText(renderer, font, popupValue.Rating, hitX, y, glowColor);
        DrawCenteredText(renderer, font, popupValue.Rating, hitX, y - 1, textColor);
    }

    private static void DrawLyrics(IntPtr renderer, IntPtr titleFont, IntPtr bodyFont, GameplayLaunchContext context, TimeSpan currentTime, SDL.SDL_Rect gameplayRect)
    {
        var centerX = gameplayRect.x + gameplayRect.w / 2;
        var laneHeight = Math.Max(124, gameplayRect.h / 5);
        var topLaneTop = Math.Max(86, gameplayRect.h / 8);
        var bottomLaneTop = gameplayRect.h - laneHeight - Math.Max(90, gameplayRect.h / 8);
        var soloLaneTop = (gameplayRect.h - laneHeight) / 2 - Math.Max(24, gameplayRect.h / 18);
        var lineGap = Math.Max(50, gameplayRect.h / 18);
        var laneLyricGap = Math.Max(28, gameplayRect.h / 28);
        var duetTopY = topLaneTop + laneHeight + laneLyricGap;
        var duetBottomY = bottomLaneTop - laneLyricGap - lineGap;
        var soloTopY = soloLaneTop + laneHeight + laneLyricGap;
        var playerOneColor = new SDL.SDL_Color { r = 255, g = 108, b = 146, a = 255 };
        var playerTwoColor = new SDL.SDL_Color { r = 96, g = 220, b = 255, a = 255 };

        if (context.Song.IsDuet)
        {
            var playerOnePhrases = GetLyricPhrases(context.Song, VocalPart.PlayerOne);
            if (playerOnePhrases.Count > 0)
            {
                DrawCurrentAndNextPhraseBlock(renderer, titleFont, bodyFont, context.Song, playerOnePhrases, currentTime, centerX, duetTopY, gameplayRect, playerOneColor, playerOneColor);
            }

            if (context.ShowPlayerTwo)
            {
                var playerTwoPhrases = GetLyricPhrases(context.Song, VocalPart.PlayerTwo);
                if (playerTwoPhrases.Count > 0)
                {
                    DrawCurrentAndNextPhraseBlock(renderer, titleFont, bodyFont, context.Song, playerTwoPhrases, currentTime, centerX, duetBottomY, gameplayRect, playerTwoColor, playerTwoColor);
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

        DrawCurrentAndNextPhraseBlock(
            renderer,
            titleFont,
            bodyFont,
            context.Song,
            phrases,
            currentTime,
            centerX,
            soloTopY,
            gameplayRect,
            White(),
            new SDL.SDL_Color { r = 232, g = 232, b = 232, a = 220 });
    }

    private static void DrawCurrentAndNextPhraseBlock(
        IntPtr renderer,
        IntPtr activeFont,
        IntPtr inactiveFont,
        Song song,
        IReadOnlyList<LyricPhrase> phrases,
        TimeSpan currentTime,
        int centerX,
        int currentY,
        SDL.SDL_Rect gameplayRect,
        SDL.SDL_Color currentAccent,
        SDL.SDL_Color nextAccent)
    {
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
        if (ShouldShowPhrase(song, currentPhrase, currentTime))
        {
            DrawPhraseLine(
                renderer,
                activeFont,
                activeFont,
                currentPhrase,
                currentTime,
                centerX,
                currentY,
                gameplayRect,
                isPrimaryLine: true,
                accentColor: currentAccent,
                alphaOverride: 255);
        }

        if (nextPhrase is null || !ShouldShowPhrase(song, nextPhrase, currentTime))
        {
            return;
        }

        var fadeWindow = TimeSpan.FromSeconds(2.25);
        var fadeStart = nextPhrase.StartTime - fadeWindow;
        var fadeProgress = fadeWindow > TimeSpan.Zero
            ? Math.Clamp((currentTime - fadeStart).TotalMilliseconds / fadeWindow.TotalMilliseconds, 0d, 1d)
            : 1d;
        var alpha = (byte)(70 + (150 * fadeProgress));
        DrawPhraseLine(
            renderer,
            inactiveFont,
            inactiveFont,
            nextPhrase,
            currentTime,
            centerX,
            currentY + Math.Max(50, gameplayRect.h / 18),
            gameplayRect,
            isPrimaryLine: false,
            accentColor: nextAccent,
            alphaOverride: alpha);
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

    private static void DrawTemporaryStatus(IntPtr renderer, IntPtr font, string? message, SDL.SDL_Rect gameplayRect)
    {
        if (font == IntPtr.Zero || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        const int horizontalPadding = 18;
        const int verticalPadding = 12;
        var textWidth = MeasureTextWidth(font, message);
        var rectWidth = Math.Max(220, textWidth + horizontalPadding * 2);
        var rectHeight = 46;
        var rect = new SDL.SDL_Rect
        {
            x = gameplayRect.x + gameplayRect.w / 2 - rectWidth / 2,
            y = gameplayRect.y + Math.Max(18, gameplayRect.h / 30),
            w = rectWidth,
            h = rectHeight
        };

        FillRect(renderer, rect, new SDL.SDL_Color { r = 7, g = 16, b = 24, a = 210 });
        DrawRect(renderer, rect, new SDL.SDL_Color { r = 255, g = 212, b = 64, a = 235 });
        DrawCenteredText(renderer, font, message, rect.x + rect.w / 2, rect.y + verticalPadding, White());
    }

    private static void DrawResultsOverlay(
        IntPtr renderer,
        IntPtr titleFont,
        IntPtr bodyFont,
        GameplayLaunchContext context,
        GameplayPerformanceState? performanceState,
        SDL.SDL_Rect gameplayRect)
    {
        var overlayRect = new SDL.SDL_Rect
        {
            x = gameplayRect.x + Math.Max(36, gameplayRect.w / 12),
            y = gameplayRect.y + Math.Max(44, gameplayRect.h / 10),
            w = gameplayRect.w - Math.Max(72, gameplayRect.w / 6),
            h = gameplayRect.h - Math.Max(88, gameplayRect.h / 5)
        };

        FillRect(renderer, overlayRect, new SDL.SDL_Color { r = 6, g = 12, b = 18, a = 210 });
        DrawRect(renderer, overlayRect, new SDL.SDL_Color { r = 255, g = 212, b = 64, a = 230 });

        DrawCenteredText(renderer, titleFont, "Song Complete", overlayRect.x + overlayRect.w / 2, overlayRect.y + 24, White());
        DrawCenteredText(renderer, bodyFont, "Press Enter to continue", overlayRect.x + overlayRect.w / 2, overlayRect.y + overlayRect.h - 40, new SDL.SDL_Color { r = 214, g = 228, b = 245, a = 240 });

        if (performanceState is null)
        {
            return;
        }

        var cardGap = Math.Max(18, overlayRect.w / 40);
        var showTwoPlayers = context.ShowPlayerTwo && performanceState.PlayerTwo is not null;
        var cardWidth = showTwoPlayers
            ? (overlayRect.w - cardGap * 3) / 2
            : overlayRect.w - cardGap * 2;
        var cardHeight = overlayRect.h - 124;
        var cardY = overlayRect.y + 72;

        var playerOneRect = new SDL.SDL_Rect { x = overlayRect.x + cardGap, y = cardY, w = cardWidth, h = cardHeight };
        DrawPlayerResultsCard(renderer, titleFont, bodyFont, playerOneRect, context.PlayerOneName, new SDL.SDL_Color { r = 255, g = 108, b = 146, a = 255 }, performanceState.PlayerOne.GetSummary());

        if (showTwoPlayers)
        {
            var playerTwoRect = new SDL.SDL_Rect { x = playerOneRect.x + playerOneRect.w + cardGap, y = cardY, w = cardWidth, h = cardHeight };
            DrawPlayerResultsCard(renderer, titleFont, bodyFont, playerTwoRect, context.PlayerTwoName, new SDL.SDL_Color { r = 96, g = 220, b = 255, a = 255 }, performanceState.PlayerTwo!.GetSummary());
        }
    }

    private static void DrawPlayerResultsCard(
        IntPtr renderer,
        IntPtr titleFont,
        IntPtr bodyFont,
        SDL.SDL_Rect rect,
        string playerName,
        SDL.SDL_Color accent,
        PlayerPerformanceSummary summary)
    {
        FillRect(renderer, rect, new SDL.SDL_Color { r = 10, g = 18, b = 28, a = 178 });
        DrawRect(renderer, rect, WithAlpha(accent, 230));

        DrawTextWithShadow(renderer, titleFont, playerName, rect.x + 20, rect.y + 16, White(), new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 180 });
        DrawTextWithShadow(renderer, titleFont, summary.ScoreDisplay, rect.x + 20, rect.y + 60, accent, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 180 });
        DrawTextWithShadow(renderer, bodyFont, $"Overall: {summary.OverallRating}", rect.x + 20, rect.y + 110, new SDL.SDL_Color { r = 255, g = 226, b = 132, a = 255 }, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 170 });
        DrawTextWithShadow(renderer, bodyFont, $"Timing/Pitch: {(summary.CorrectCoverage * 100):0}% / {(summary.Accuracy * 100):0}%", rect.x + 20, rect.y + 146, White(), new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 170 });
        DrawTextWithShadow(renderer, bodyFont, $"Phrases Rated: {summary.TotalPhrases}", rect.x + 20, rect.y + 182, White(), new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 170 });

        var ratings = new[]
        {
            ("Perfect", summary.PerfectCount),
            ("Awesome", summary.AwesomeCount),
            ("Great", summary.GreatCount),
            ("Good", summary.GoodCount),
            ("Ok", summary.OkCount),
            ("Bad", summary.BadCount)
        };

        var statY = rect.y + 238;
        foreach (var (label, count) in ratings)
        {
            DrawTextWithShadow(renderer, bodyFont, $"{label}: {count}", rect.x + 20, statY, White(), new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 170 });
            statY += 34;
        }

        if (summary.RecentPhraseRatings.Count == 0)
        {
            return;
        }

        DrawTextWithShadow(renderer, bodyFont, "Recent Phrases", rect.x + 20, statY + 8, accent, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 170 });
        statY += 42;
        foreach (var phrase in summary.RecentPhraseRatings)
        {
            DrawTextWithShadow(renderer, bodyFont, $"{phrase.Label}: {phrase.Rating}", rect.x + 20, statY, new SDL.SDL_Color { r = 228, g = 236, b = 245, a = 255 }, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 170 });
            statY += 30;
            if (statY > rect.y + rect.h - 50)
            {
                break;
            }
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
        SDL.SDL_Rect gameplayRect,
        bool isPrimaryLine,
        SDL.SDL_Color accentColor,
        byte alphaOverride)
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
        var wordSpacing = 14;
        var widths = visualNotes.Select(item => MeasureTextWidth(renderFont, item.Text)).ToArray();
        var totalWidth = widths.Sum() + wordSpacing * Math.Max(0, widths.Length - 1);
        if (totalWidth > maxTextWidth)
        {
            renderFont = inactiveFont;
            wordSpacing = 10;
            widths = visualNotes.Select(item => MeasureTextWidth(renderFont, item.Text)).ToArray();
            totalWidth = widths.Sum() + wordSpacing * Math.Max(0, widths.Length - 1);
        }
        var x = centerX - totalWidth / 2;
        var wordCenters = new int[visualNotes.Count];
        var ballBaselineY = y - 28;

        for (var index = 0; index < visualNotes.Count; index++)
        {
            var note = visualNotes[index].Note;
            var text = visualNotes[index].Text;
            var endTime = note.StartTime + note.Duration;
            var isActive = currentTime >= note.StartTime && currentTime <= endTime;
            var isPast = currentTime > endTime;
            var drawFont = isPrimaryLine && isActive ? renderFont : inactiveFont;
            var wordCenterX = x + widths[index] / 2;
            wordCenters[index] = wordCenterX;
            var color = isPrimaryLine
                ? isActive
                    ? WithAlpha(accentColor, alphaOverride)
                    : isPast
                        ? WithAlpha(new SDL.SDL_Color { r = 255, g = 208, b = 132, a = 255 }, alphaOverride)
                        : WithAlpha(new SDL.SDL_Color { r = 236, g = 236, b = 236, a = 255 }, alphaOverride)
                : WithAlpha(nextAccentColor(accentColor), alphaOverride);

            if (!string.IsNullOrWhiteSpace(text))
            {
                DrawTextWithShadow(renderer, drawFont, text, x, y, color, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = (byte)Math.Min(200, (int)alphaOverride) });
            }

            x += widths[index] + wordSpacing;
        }

        if (!isPrimaryLine)
        {
            return;
        }

        var ballPosition = ResolvePhraseBallPosition(phrase, wordCenters, ballBaselineY, currentTime);
        if (ballPosition is { } resolvedBallPosition)
        {
            DrawFilledCircle(renderer, resolvedBallPosition.X, resolvedBallPosition.Y, 9, accentColor);
        }
    }

    private static (int X, int Y)? ResolvePhraseBallPosition(
        LyricPhrase phrase,
        IReadOnlyList<int> wordCenters,
        int baselineY,
        TimeSpan currentTime)
    {
        if (phrase.Notes.Count == 0 || wordCenters.Count != phrase.Notes.Count)
        {
            return null;
        }

        for (var index = 0; index < phrase.Notes.Count; index++)
        {
            var note = phrase.Notes[index];
            var noteEnd = note.StartTime + note.Duration;
            if (currentTime < note.StartTime || currentTime > noteEnd)
            {
                continue;
            }

            var progress = note.Duration > TimeSpan.Zero
                ? Math.Clamp((currentTime - note.StartTime).TotalMilliseconds / note.Duration.TotalMilliseconds, 0d, 1d)
                : 0d;
            var bounce = (int)Math.Round(Math.Sin(progress * Math.PI) * 18d);
            return (wordCenters[index], baselineY - bounce);
        }

        var nextIndex = -1;
        for (var index = 0; index < phrase.Notes.Count; index++)
        {
            if (currentTime < phrase.Notes[index].StartTime)
            {
                nextIndex = index;
                break;
            }
        }

        var previousIndex = nextIndex >= 0 ? nextIndex - 1 : phrase.Notes.Count - 1;
        if (previousIndex >= 0 && nextIndex >= 0)
        {
            var previousEnd = phrase.Notes[previousIndex].StartTime + phrase.Notes[previousIndex].Duration;
            var nextStart = phrase.Notes[nextIndex].StartTime;
            if (nextStart > previousEnd && currentTime >= previousEnd && currentTime <= nextStart)
            {
                var gapProgress = Math.Clamp((currentTime - previousEnd).TotalMilliseconds / (nextStart - previousEnd).TotalMilliseconds, 0d, 1d);
                var interpolatedX = (int)Math.Round(wordCenters[previousIndex] + ((wordCenters[nextIndex] - wordCenters[previousIndex]) * gapProgress));
                var bounce = (int)Math.Round(Math.Sin(gapProgress * Math.PI) * 18d);
                return (interpolatedX, baselineY - bounce);
            }
        }

        if (nextIndex >= 0)
        {
            return (wordCenters[nextIndex], baselineY);
        }

        return previousIndex >= 0
            ? (wordCenters[previousIndex], baselineY)
            : null;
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

    private static IReadOnlyList<PitchWindow> GetLaneNotes(Song song, VocalPart part, bool laneVisible)
    {
        if (!laneVisible && part == VocalPart.PlayerTwo)
        {
            return Array.Empty<PitchWindow>();
        }

        var cacheKey = new LyricPhraseCacheKey(song, part);
        if (LaneNotesCache.TryGetValue(cacheKey, out var cachedNotes))
        {
            return cachedNotes;
        }

        var notes = song.PitchWindows
            .Where(window => MatchesPart(window, part, song.IsDuet))
            .ToArray();
        LaneNotesCache[cacheKey] = notes;
        return notes;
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

    private static IReadOnlyList<IReadOnlyList<PitchWindow>> BuildLanePhrases(IEnumerable<PitchWindow> laneNotes)
    {
        var phrases = new List<IReadOnlyList<PitchWindow>>();
        var currentPhrase = new List<PitchWindow>();

        foreach (var note in laneNotes)
        {
            currentPhrase.Add(note);
            if (note.EndsPhrase)
            {
                phrases.Add(currentPhrase.ToArray());
                currentPhrase = new List<PitchWindow>();
            }
        }

        if (currentPhrase.Count > 0)
        {
            phrases.Add(currentPhrase.ToArray());
        }

        return phrases;
    }

    private static int GetPitchTrackY(int laneTop, int laneHeight, double relativePitch)
    {
        return laneTop + laneHeight - 28 - (int)(Math.Clamp(relativePitch, 0d, 1d) * (laneHeight - 42));
    }

    private static void DrawBeatGrid(
        IntPtr renderer,
        Song song,
        TimeSpan currentTime,
        int hitLineX,
        double pixelsPerSecond,
        int laneLeft,
        int laneWidth,
        int laneTop,
        int laneHeight)
    {
        if (song.Bpm <= 0d || pixelsPerSecond <= 0d)
        {
            return;
        }

        var quarterDuration = TimeSpan.FromSeconds(60d / song.Bpm);
        if (quarterDuration <= TimeSpan.Zero)
        {
            return;
        }

        var laneRight = laneLeft + laneWidth;
        var visibleStart = currentTime + TimeSpan.FromSeconds((laneLeft - hitLineX) / pixelsPerSecond);
        var visibleEnd = currentTime + TimeSpan.FromSeconds((laneRight - hitLineX) / pixelsPerSecond);
        var firstQuarter = Math.Max(0, (int)Math.Floor((visibleStart - song.Gap).TotalSeconds / quarterDuration.TotalSeconds) - 1);
        var lastQuarter = Math.Max(firstQuarter, (int)Math.Ceiling((visibleEnd - song.Gap).TotalSeconds / quarterDuration.TotalSeconds) + 1);

        for (var quarter = firstQuarter; quarter <= lastQuarter; quarter++)
        {
            var beatTime = song.Gap + TimeSpan.FromTicks(quarterDuration.Ticks * quarter);
            var x = GetTimelineX(beatTime, currentTime, hitLineX, pixelsPerSecond);
            if (x < laneLeft || x > laneRight)
            {
                continue;
            }

            SDL.SDL_SetRenderDrawColor(renderer, 255, 255, 255, 42);
            SDL.SDL_RenderDrawLine(renderer, x, laneTop, x, laneTop + laneHeight);
        }
    }

    private static int GetTimelineX(TimeSpan timelineTime, TimeSpan currentTime, int hitLineX, double pixelsPerSecond)
    {
        return hitLineX + (int)Math.Round((timelineTime - currentTime).TotalSeconds * pixelsPerSecond);
    }

    private static int GetRapNoteY(int laneTop, int laneHeight, int noteHeight)
    {
        return laneTop + ((laneHeight - noteHeight) / 2);
    }

    private static string NormalizeLyric(string lyric)
    {
        if (string.IsNullOrWhiteSpace(lyric))
        {
            return string.Empty;
        }

        var trimmed = lyric.Trim();
        var builder = new System.Text.StringBuilder(trimmed.Length);

        for (var index = 0; index < trimmed.Length; index++)
        {
            var character = trimmed[index];
            if (character != '~')
            {
                builder.Append(character);
                continue;
            }

            var hasLeftWordPart = index > 0 && char.IsLetterOrDigit(trimmed[index - 1]);
            var hasRightWordPart = index < trimmed.Length - 1 && char.IsLetterOrDigit(trimmed[index + 1]);
            if (hasLeftWordPart && hasRightWordPart)
            {
                builder.Append('-');
            }
        }

        return builder.ToString().Trim();
    }

    private static bool ShouldShowPhrase(Song song, LyricPhrase phrase, TimeSpan currentTime)
    {
        return currentTime >= phrase.StartTime - GetPhrasePreviewLead(song);
    }

    private static TimeSpan GetPhrasePreviewLead(Song song)
    {
        var bpm = song.Bpm > 0 ? song.Bpm : 120d;
        return TimeSpan.FromSeconds(480d / bpm);
    }

    private static SDL.SDL_Color WithAlpha(SDL.SDL_Color color, byte alpha) => new()
    {
        r = color.r,
        g = color.g,
        b = color.b,
        a = alpha
    };

    private static SDL.SDL_Color nextAccentColor(SDL.SDL_Color accentColor) => new()
    {
        r = (byte)Math.Min(255, accentColor.r + 26),
        g = (byte)Math.Min(255, accentColor.g + 26),
        b = (byte)Math.Min(255, accentColor.b + 26),
        a = accentColor.a
    };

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

    private static void DrawPitchStar(IntPtr renderer, int centerX, int centerY, int radius, SDL.SDL_Color color)
    {
        DrawFilledCircle(renderer, centerX, centerY, radius + 5, WithAlpha(color, 40));
        DrawFilledCircle(renderer, centerX, centerY, radius + 2, WithAlpha(color, 72));
        DrawFilledCircle(renderer, centerX, centerY, Math.Max(3, radius / 2), color);

        SDL.SDL_SetRenderDrawColor(renderer, color.r, color.g, color.b, color.a);
        for (var index = 0; index < 8; index++)
        {
            var angle = Math.PI / 4 * index;
            var innerX = centerX + (int)Math.Round(Math.Cos(angle) * (radius * 0.45));
            var innerY = centerY + (int)Math.Round(Math.Sin(angle) * (radius * 0.45));
            var outerX = centerX + (int)Math.Round(Math.Cos(angle) * radius);
            var outerY = centerY + (int)Math.Round(Math.Sin(angle) * radius);
            SDL.SDL_RenderDrawLine(renderer, innerX, innerY, outerX, outerY);
        }
    }

    private static void DrawMicrophoneMarker(IntPtr renderer, int noteX, int noteY, int noteWidth, int noteHeight, SDL.SDL_Color color)
    {
        var markerSize = Math.Max(12, Math.Min(18, noteHeight));
        var centerX = noteX + Math.Min(noteWidth / 2, (int)Math.Round(markerSize * 0.75));
        var headWidth = Math.Max(8, (int)Math.Round(markerSize * 0.55));
        var headHeight = Math.Max(10, (int)Math.Round(markerSize * 0.72));
        var headRect = new SDL.SDL_Rect
        {
            x = centerX - headWidth / 2,
            y = noteY + 1,
            w = headWidth,
            h = headHeight
        };

        FillRect(renderer, new SDL.SDL_Rect
        {
            x = headRect.x - 2,
            y = headRect.y - 2,
            w = headRect.w + 4,
            h = headRect.h + 4
        }, WithAlpha(color, 48));
        FillRect(renderer, headRect, color);
        DrawRect(renderer, headRect, White());

        var stemTopY = headRect.y + headRect.h;
        var stemBottomY = stemTopY + Math.Max(4, markerSize / 3);
        SDL.SDL_SetRenderDrawColor(renderer, 255, 255, 255, 220);
        SDL.SDL_RenderDrawLine(renderer, centerX, stemTopY, centerX, stemBottomY);
        SDL.SDL_RenderDrawLine(renderer, centerX - markerSize / 4, stemBottomY, centerX + markerSize / 4, stemBottomY);
    }

    private static void DrawLaneNoteLyric(IntPtr renderer, IntPtr font, string lyric, int noteX, int noteWidth, int y)
    {
        if (string.IsNullOrWhiteSpace(lyric))
        {
            return;
        }

        var lyricX = noteX + 4;
        DrawTextWithShadow(
            renderer,
            font,
            lyric,
            lyricX,
            y,
            new SDL.SDL_Color { r = 245, g = 245, b = 245, a = 232 },
            new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 190 });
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

    private static SDL.SDL_Color White() => new() { r = 255, g = 255, b = 255, a = 255 };

    private static TimeSpan MaxZero(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

    private static double ResolveVideoTimeSeconds(TimeSpan mediaTime, TimeSpan videoGap)
    {
        return Math.Max(0d, (mediaTime - videoGap).TotalSeconds);
    }

    private static void ClearTextTextureCache()
    {
        foreach (var cached in TextTextureCache.Values)
        {
            if (cached.Texture != IntPtr.Zero)
            {
                SDL.SDL_DestroyTexture(cached.Texture);
            }
        }

        TextTextureCache.Clear();
    }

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

    private sealed class GameplayClock
    {
        private readonly Stopwatch _stopwatch = new();
        private readonly TimeSpan _prerollDuration;
        private bool _completionSignaled;

        public GameplayClock(TimeSpan prerollDuration)
        {
            _prerollDuration = prerollDuration;
        }

        public bool PlaybackStarted { get; private set; }

        public bool AwaitingResultsAcknowledgement { get; private set; }

        public TimeSpan FinishedMediaTime { get; private set; }

        public void Restart()
        {
            _stopwatch.Restart();
            PlaybackStarted = false;
            AwaitingResultsAcknowledgement = false;
            FinishedMediaTime = TimeSpan.Zero;
            _completionSignaled = false;
        }

        public GameplayTimingSnapshot Advance(AudioPlaybackState? audioPlayback, Song song, TimeSpan chartOffset)
        {
            var elapsed = _stopwatch.Elapsed;
            var isPreroll = elapsed < _prerollDuration;

            if (!PlaybackStarted && !isPreroll && !AwaitingResultsAcknowledgement)
            {
                audioPlayback?.Start();
                PlaybackStarted = true;
            }

            if (!AwaitingResultsAcknowledgement)
            {
                audioPlayback?.Update();
            }

            var mediaTime = AwaitingResultsAcknowledgement
                ? FinishedMediaTime
                : isPreroll
                    ? TimeSpan.Zero
                    : audioPlayback?.Position ?? MaxZero(elapsed - _prerollDuration);
            var chartTime = ResolveChartTime(mediaTime, chartOffset);
            var completionJustReached = false;

            if (!AwaitingResultsAcknowledgement && ShouldComplete(song, chartTime, audioPlayback))
            {
                AwaitingResultsAcknowledgement = true;
                FinishedMediaTime = mediaTime;
                completionJustReached = !_completionSignaled;
                _completionSignaled = true;
            }

            return new GameplayTimingSnapshot(
                mediaTime,
                chartTime,
                isPreroll ? _prerollDuration - elapsed : TimeSpan.Zero,
                isPreroll,
                AwaitingResultsAcknowledgement,
                completionJustReached);
        }

        private bool ShouldComplete(Song song, TimeSpan chartTime, AudioPlaybackState? audioPlayback)
        {
            var chartHasReachedEnd = chartTime >= song.Duration;
            if (PlaybackStarted && audioPlayback is { IsFinished: true } && chartHasReachedEnd)
            {
                return true;
            }

            return chartTime > song.Duration + TimeSpan.FromSeconds(2);
        }
    }

    private readonly record struct GameplayTimingSnapshot(
        TimeSpan MediaTime,
        TimeSpan ChartTime,
        TimeSpan PrerollRemaining,
        bool IsPreroll,
        bool IsFinished,
        bool CompletionJustReached);

    private sealed class GameplayPerformanceState : IDisposable
    {
        public PlayerPerformanceState PlayerOne { get; }

        public PlayerPerformanceState? PlayerTwo { get; }

        private GameplayPerformanceState(PlayerPerformanceState playerOne, PlayerPerformanceState? playerTwo)
        {
            PlayerOne = playerOne;
            PlayerTwo = playerTwo;
        }

        public static GameplayPerformanceState TryCreate(GameplayLaunchContext context)
        {
            var playerOne = PlayerPerformanceState.TryCreate(context.Song, VocalPart.PlayerOne, context.PlayerOneMicrophoneIndex, context.GetEffectiveVoiceVolume(isPlayerTwo: false), "PLAYER 1", allowCapture: true);
            var playerTwo = context.ShowPlayerTwo
                ? PlayerPerformanceState.TryCreate(context.Song, VocalPart.PlayerTwo, context.PlayerTwoMicrophoneIndex, context.GetEffectiveVoiceVolume(isPlayerTwo: true), "PLAYER 2", allowCapture: true)
                : null;
            return new GameplayPerformanceState(playerOne, playerTwo);
        }

        public void Update(TimeSpan chartTime)
        {
            PlayerOne.Update(chartTime);
            PlayerTwo?.Update(chartTime);
        }

        public void FinalizeAll(TimeSpan chartTime)
        {
            PlayerOne.FinalizeAll(chartTime);
            PlayerTwo?.FinalizeAll(chartTime);
        }

        public void Dispose()
        {
            PlayerOne.Dispose();
            PlayerTwo?.Dispose();
        }
    }

    private sealed class PlayerPerformanceState : IDisposable
    {
        private readonly IReadOnlyList<PitchWindow> _laneNotes;
        private readonly Dictionary<PitchWindow, NotePerformanceState> _noteStates;
        private readonly IReadOnlyList<IReadOnlyList<PitchWindow>> _phrases;
        private readonly MicrophoneCaptureState? _microphone;
        private readonly string _label;
        private readonly TimeSpan[] _phraseEndTimes;
        private TimeSpan _lastUpdateTime = TimeSpan.Zero;
        private bool _hasUpdateTime;
        private int _activeNoteSearchIndex;
        private int _lastFinalizedIndex = -1;
        private int _lastCompletedPhraseIndex = -1;
        private int _streak;
        private PhrasePopupState? _activePhrasePopup;

        private PlayerPerformanceState(string label, IReadOnlyList<PitchWindow> laneNotes, MicrophoneCaptureState? microphone)
        {
            _label = label;
            _laneNotes = laneNotes;
            _phrases = BuildLanePhrases(laneNotes);
            _phraseEndTimes = _phrases.Select(phrase => phrase[^1].StartTime + phrase[^1].Duration).ToArray();
            _microphone = microphone;
            _noteStates = laneNotes.ToDictionary(note => note, _ => new NotePerformanceState());
        }

        public MicPitchSample LatestPitch => _microphone?.LatestPitch ?? MicPitchSample.None;

        public bool HasRecentSignal => _microphone?.HasRecentSignal ?? false;

        public PitchWindow? CurrentNote { get; private set; }

        public bool IsCurrentPitchCorrect { get; private set; }

        public int Score { get; private set; }

        public string ScoreDisplay => Score.ToString("D7");

        public static PlayerPerformanceState TryCreate(Song song, VocalPart lanePart, int microphoneIndex, double microphoneVolume, string label, bool allowCapture)
        {
            var laneNotes = GetLaneNotes(song, lanePart, lanePart != VocalPart.PlayerTwo || allowCapture).ToArray();
            var microphone = allowCapture ? MicrophoneCaptureState.TryCreate(microphoneIndex, label, microphoneVolume) : null;
            return new PlayerPerformanceState(label, laneNotes, microphone);
        }

        public void Update(TimeSpan chartTime)
        {
            _microphone?.Update();

            var delta = _hasUpdateTime ? chartTime - _lastUpdateTime : TimeSpan.Zero;
            if (delta < TimeSpan.Zero)
            {
                delta = TimeSpan.Zero;
                _activeNoteSearchIndex = 0;
            }

            CurrentNote = FindActiveNote(chartTime);
            var currentNoteState = CurrentNote is not null ? _noteStates[CurrentNote] : null;
            var latestPitch = LatestPitch;
            var isCorrect = false;

            if (CurrentNote is not null && currentNoteState is not null)
            {
                if (CurrentNote.IsRap)
                {
                    isCorrect = HasRecentSignal;
                    if (isCorrect)
                    {
                        currentNoteState.RegisterHit(CurrentNote, chartTime, delta, 0d);
                    }
                    else
                    {
                        currentNoteState.CloseOpenSegment(chartTime);
                    }
                }
                else if (latestPitch.HasPitch)
                {
                    var pitchDelta = GetRegisterFlexiblePitchDelta(latestPitch.MidiPitch, CurrentNote.TargetPitch);
                    isCorrect = latestPitch.Confidence >= MinimumPitchConfidence && pitchDelta <= AcceptablePitchDeltaSemitones;
                    if (isCorrect)
                    {
                        currentNoteState.RegisterHit(CurrentNote, chartTime, delta, pitchDelta);
                    }
                    else
                    {
                        currentNoteState.CloseOpenSegment(chartTime);
                    }
                }
                else
                {
                    currentNoteState.CloseOpenSegment(chartTime);
                }
            }

            foreach (var noteState in _noteStates.Values)
            {
                if (!ReferenceEquals(noteState, currentNoteState))
                {
                    noteState.CloseOpenSegment(chartTime);
                }
            }

            FinalizeEndedNotes(chartTime);
            UpdatePhraseCompletionPopup(chartTime);
            IsCurrentPitchCorrect = isCorrect;
            _lastUpdateTime = chartTime;
            _hasUpdateTime = true;
        }

        public NotePerformanceState? GetNoteProgress(PitchWindow note)
        {
            return _noteStates.GetValueOrDefault(note);
        }

        public double? GetDisplayedMidiPitch(TimeSpan chartTime)
        {
            var latestPitch = LatestPitch;
            if (!latestPitch.HasPitch)
            {
                return null;
            }

            var anchorPitch = CurrentNote?.TargetPitch ?? FindClosestNote(chartTime)?.TargetPitch;
            if (anchorPitch is null)
            {
                return latestPitch.MidiPitch;
            }

            return AlignPitchToDisplayRegister(latestPitch.MidiPitch, anchorPitch.Value);
        }

        public void Dispose()
        {
            _microphone?.Dispose();
        }

        public PhrasePopupState? GetActivePhrasePopup(TimeSpan chartTime)
        {
            if (_activePhrasePopup is null)
            {
                return null;
            }

            return _activePhrasePopup.Value with { Elapsed = chartTime - _activePhrasePopup.Value.ShownAt };
        }

        public void FinalizeAll(TimeSpan chartTime)
        {
            foreach (var noteState in _noteStates.Values)
            {
                noteState.CloseOpenSegment(chartTime);
            }

            FinalizeEndedNotes(TimeSpan.MaxValue);
        }

        public PlayerPerformanceSummary GetSummary()
        {
            var phraseSummaries = _phrases.Select(BuildPhraseSummary).ToArray();
            var totalCorrectMilliseconds = _noteStates.Values.Sum(state => state.CorrectDuration.TotalMilliseconds);
            var totalDurationMilliseconds = Math.Max(1d, _laneNotes.Sum(note => note.Duration.TotalMilliseconds));
            var totalAccuracyWeightedMilliseconds = _noteStates.Values.Sum(state => state.AccuracyWeightedMilliseconds);
            var correctCoverage = Math.Clamp(totalCorrectMilliseconds / totalDurationMilliseconds, 0d, 1d);
            var accuracy = totalCorrectMilliseconds > 0
                ? Math.Clamp(totalAccuracyWeightedMilliseconds / totalCorrectMilliseconds, 0d, 1d)
                : 0d;

            return new PlayerPerformanceSummary(
                ScoreDisplay,
                Score,
                RatePerformance(correctCoverage, accuracy),
                correctCoverage,
                accuracy,
                phraseSummaries.Length,
                phraseSummaries.Count(summary => summary.Rating == "Perfect"),
                phraseSummaries.Count(summary => summary.Rating == "Awesome"),
                phraseSummaries.Count(summary => summary.Rating == "Great"),
                phraseSummaries.Count(summary => summary.Rating == "Good"),
                phraseSummaries.Count(summary => summary.Rating == "Ok"),
                phraseSummaries.Count(summary => summary.Rating == "Bad"),
                phraseSummaries.TakeLast(4).ToArray());
        }

        private PitchWindow? FindActiveNote(TimeSpan chartTime)
        {
            while (_activeNoteSearchIndex < _laneNotes.Count)
            {
                var note = _laneNotes[_activeNoteSearchIndex];
                if (chartTime <= note.StartTime + note.Duration)
                {
                    break;
                }

                _activeNoteSearchIndex++;
            }

            for (var index = Math.Max(0, _activeNoteSearchIndex - 1); index < _laneNotes.Count; index++)
            {
                var note = _laneNotes[index];
                if (note.StartTime > chartTime)
                {
                    break;
                }

                if (chartTime >= note.StartTime && chartTime <= note.StartTime + note.Duration)
                {
                    _activeNoteSearchIndex = index;
                    return note;
                }
            }

            return null;
        }

        private PitchWindow? FindClosestNote(TimeSpan chartTime)
        {
            PitchWindow? closestNote = null;
            var closestDistance = double.MaxValue;

            foreach (var note in _laneNotes)
            {
                var noteMidpoint = note.StartTime + TimeSpan.FromTicks(note.Duration.Ticks / 2);
                var distance = Math.Abs((chartTime - noteMidpoint).TotalMilliseconds);
                if (distance >= closestDistance)
                {
                    continue;
                }

                closestDistance = distance;
                closestNote = note;
            }

            return closestNote;
        }

        private void FinalizeEndedNotes(TimeSpan chartTime)
        {
            for (var index = _lastFinalizedIndex + 1; index < _laneNotes.Count; index++)
            {
                var note = _laneNotes[index];
                var noteEnd = note.StartTime + note.Duration;
                if (chartTime < noteEnd)
                {
                    break;
                }

                var noteState = _noteStates[note];
                if (!noteState.Finalized)
                {
                    noteState.CloseOpenSegment(noteEnd);
                    var scoreAward = CalculateNoteScore(note, noteState);
                    if (scoreAward > 0)
                    {
                        _streak++;
                        Score += scoreAward + (_streak * 20);
                    }
                    else
                    {
                        _streak = 0;
                    }

                    noteState.Finalized = true;
                }

                _lastFinalizedIndex = index;
            }
        }

        private static int CalculateNoteScore(PitchWindow note, NotePerformanceState noteState)
        {
            if (note.Duration <= TimeSpan.Zero || noteState.CorrectDuration <= TimeSpan.Zero)
            {
                return 0;
            }

            var coverage = Math.Clamp(noteState.CorrectDuration.TotalMilliseconds / note.Duration.TotalMilliseconds, 0d, 1d);
            var accuracy = noteState.CorrectDuration.TotalMilliseconds > 0
                ? Math.Clamp(noteState.AccuracyWeightedMilliseconds / noteState.CorrectDuration.TotalMilliseconds, 0d, 1d)
                : 0d;
            if (coverage < 0.06)
            {
                return 0;
            }

            return (int)Math.Round(1000d * coverage * (0.60d + accuracy * 0.40d));
        }

        private void UpdatePhraseCompletionPopup(TimeSpan chartTime)
        {
            for (var phraseIndex = _lastCompletedPhraseIndex + 1; phraseIndex < _phrases.Count; phraseIndex++)
            {
                if (chartTime < _phraseEndTimes[phraseIndex])
                {
                    break;
                }

                var summary = BuildPhraseSummary(_phrases[phraseIndex]);
                _activePhrasePopup = new PhrasePopupState(summary.Rating, chartTime, TimeSpan.Zero);
                _lastCompletedPhraseIndex = phraseIndex;
            }
        }

        private static double GetRegisterFlexiblePitchDelta(double detectedMidiPitch, int targetMidiPitch)
        {
            var normalizedDelta = Math.Abs(detectedMidiPitch - targetMidiPitch) % 12d;
            return Math.Min(normalizedDelta, 12d - normalizedDelta);
        }

        private static double AlignPitchToDisplayRegister(double detectedMidiPitch, int anchorMidiPitch)
        {
            var octaveOffset = Math.Round((anchorMidiPitch - detectedMidiPitch) / 12d);
            return detectedMidiPitch + octaveOffset * 12d;
        }

        private PhrasePerformanceSummary BuildPhraseSummary(IReadOnlyList<PitchWindow> phrase)
        {
            var totalDurationMilliseconds = Math.Max(1d, phrase.Sum(note => note.Duration.TotalMilliseconds));
            var totalCorrectMilliseconds = phrase.Sum(note => _noteStates[note].CorrectDuration.TotalMilliseconds);
            var totalAccuracyWeightedMilliseconds = phrase.Sum(note => _noteStates[note].AccuracyWeightedMilliseconds);
            var coverage = Math.Clamp(totalCorrectMilliseconds / totalDurationMilliseconds, 0d, 1d);
            var accuracy = totalCorrectMilliseconds > 0
                ? Math.Clamp(totalAccuracyWeightedMilliseconds / totalCorrectMilliseconds, 0d, 1d)
                : 0d;
            var phraseLabel = string.Join(" ", phrase
                .Select(note => NormalizeLyric(note.Lyric))
                .Where(text => !string.IsNullOrWhiteSpace(text)));

            return new PhrasePerformanceSummary(
                string.IsNullOrWhiteSpace(phraseLabel) ? "Phrase" : phraseLabel,
                RatePerformance(coverage, accuracy),
                coverage,
                accuracy);
        }

        private static string RatePerformance(double coverage, double accuracy)
        {
            var score = coverage * (0.65d + accuracy * 0.35d);
            if (coverage >= 0.95d && accuracy >= 0.91d)
            {
                return "Perfect";
            }

            if (score >= 0.82d)
            {
                return "Awesome";
            }

            if (score >= 0.68d)
            {
                return "Great";
            }

            if (score >= 0.50d)
            {
                return "Good";
            }

            if (score >= 0.28d)
            {
                return "Ok";
            }

            return "Bad";
        }
    }

    private sealed class NotePerformanceState
    {
        private readonly List<NoteHitSegment> _segments = [];
        private TimeSpan? _openSegmentStart;

        public TimeSpan CorrectDuration { get; private set; } = TimeSpan.Zero;

        public double AccuracyWeightedMilliseconds { get; private set; }

        public bool Finalized { get; set; }

        public void RegisterHit(PitchWindow note, TimeSpan chartTime, TimeSpan delta, double pitchDelta)
        {
            var effectiveDelta = delta <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1000d / TargetFramesPerSecond) : delta;
            var noteEnd = note.StartTime + note.Duration;
            var segmentEnd = chartTime > noteEnd ? noteEnd : chartTime;
            var segmentStart = chartTime - effectiveDelta;
            if (segmentStart < note.StartTime)
            {
                segmentStart = note.StartTime;
            }

            if (segmentEnd <= segmentStart)
            {
                return;
            }

            effectiveDelta = segmentEnd - segmentStart;
            if (_openSegmentStart is null)
            {
                _openSegmentStart = segmentStart;
            }

            CorrectDuration += effectiveDelta;
            var accuracyWeight = 1d - Math.Clamp(pitchDelta / FullAccuracyPitchDeltaSemitones, 0d, 1d);
            AccuracyWeightedMilliseconds += effectiveDelta.TotalMilliseconds * accuracyWeight;

            if (_segments.Count > 0 && _segments[^1].IsOpen)
            {
                _segments[^1] = _segments[^1] with { End = segmentEnd };
            }
            else
            {
                _segments.Add(new NoteHitSegment(segmentStart, segmentEnd, true));
            }
        }

        public void CloseOpenSegment(TimeSpan endTime)
        {
            if (_segments.Count > 0 && _segments[^1].IsOpen)
            {
                var segment = _segments[^1];
                _segments[^1] = segment with { End = endTime, IsOpen = false };
            }

            _openSegmentStart = null;
        }

        public IReadOnlyList<NoteHitSegment> GetRenderedSegments(TimeSpan currentTime)
        {
            if (_segments.Count == 0)
            {
                return Array.Empty<NoteHitSegment>();
            }

            var rendered = new List<NoteHitSegment>(_segments.Count);
            foreach (var segment in _segments)
            {
                rendered.Add(segment.IsOpen ? segment with { End = currentTime } : segment);
            }

            return rendered;
        }
    }

    private sealed class MicrophoneCaptureState : IDisposable
    {
        private const int CaptureSampleRate = 48000;
        private const int CaptureWindowSize = 2048;
        private const int CaptureHopSize = 512;
        private const double MinimumSignalRms = 0.008;
        private const double MinimumPitchRms = 0.012;
        private readonly uint _audioDeviceId;
        private readonly string _deviceName;
        private readonly float[] _sampleHistory = new float[CaptureWindowSize * 4];
        private double _gainMultiplier;
        private readonly int _resolvedDeviceIndex;
        private int _sampleHistoryCount;
        private int _samplesSinceLastAnalysis;

        private MicrophoneCaptureState(uint audioDeviceId, string deviceName, int resolvedDeviceIndex, double gainPercent)
        {
            _audioDeviceId = audioDeviceId;
            _deviceName = deviceName;
            _resolvedDeviceIndex = resolvedDeviceIndex;
            _gainMultiplier = Math.Max(0d, gainPercent) / 100d;
        }

        public MicPitchSample LatestPitch { get; private set; } = MicPitchSample.None;

        public bool HasRecentSignal { get; private set; }

        public static MicrophoneCaptureState? TryCreate(int preferredCaptureIndex, string label, double gainPercent)
        {
            MicrophoneDeviceCatalog.EnsureAudioSubsystem();
            var devices = MicrophoneDeviceCatalog.GetCaptureDevices();
            if (devices.Count == 0)
            {
                DiagnosticConsole.Warn($"No capture microphones were detected for {label}.");
                return null;
            }

            var resolvedDevice = devices.FirstOrDefault(device => device.Index == preferredCaptureIndex) ?? devices[0];
            var deviceName = resolvedDevice.Name;
            var desired = new SDL.SDL_AudioSpec
            {
                freq = CaptureSampleRate,
                format = SDL.AUDIO_F32SYS,
                channels = 1,
                samples = 1024,
                callback = null,
                userdata = IntPtr.Zero
            };

            var audioDeviceId = SDL.SDL_OpenAudioDevice(deviceName, 1, ref desired, out var obtained, 0);
            if (audioDeviceId == 0)
            {
                DiagnosticConsole.Warn($"SDL_OpenAudioDevice failed for {label} microphone '{deviceName}': {SDL.SDL_GetError()}");
                return null;
            }

            SDL.SDL_PauseAudioDevice(audioDeviceId, 0);
            DiagnosticConsole.Info($"Listening to microphone {resolvedDevice.Index + 1} for {label}: '{deviceName}' ({obtained.freq} Hz, {obtained.channels} channel(s), format=0x{obtained.format:X}, gain={gainPercent:0}%).");
            return new MicrophoneCaptureState(audioDeviceId, deviceName, resolvedDevice.Index, gainPercent);
        }

        public void Update()
        {
            if (_audioDeviceId == 0)
            {
                LatestPitch = MicPitchSample.None;
                HasRecentSignal = false;
                return;
            }

            var queuedBytes = (int)SDL.SDL_GetQueuedAudioSize(_audioDeviceId);
            if (queuedBytes <= 0)
            {
                return;
            }

            var rawBytes = new byte[queuedBytes];
            var dequeuedBytes = (int)SDL.SDL_DequeueAudio(_audioDeviceId, rawBytes, (uint)rawBytes.Length);
            if (dequeuedBytes <= 0)
            {
                return;
            }

            var floatCount = dequeuedBytes / sizeof(float);
            var floatSamples = new float[floatCount];
            Buffer.BlockCopy(rawBytes, 0, floatSamples, 0, floatCount * sizeof(float));
            if (_gainMultiplier != 1d)
            {
                for (var index = 0; index < floatSamples.Length; index++)
                {
                    floatSamples[index] = (float)Math.Clamp(floatSamples[index] * _gainMultiplier, -1d, 1d);
                }
            }

            AppendSamples(floatSamples);

            if (_sampleHistoryCount >= CaptureWindowSize && _samplesSinceLastAnalysis >= CaptureHopSize)
            {
                _samplesSinceLastAnalysis = 0;
                LatestPitch = AnalyzePitch();
            }
        }

        public void Dispose()
        {
            if (_audioDeviceId == 0)
            {
                return;
            }

            SDL.SDL_ClearQueuedAudio(_audioDeviceId);
            SDL.SDL_CloseAudioDevice(_audioDeviceId);
            DiagnosticConsole.Info($"Stopped listening to microphone '{_deviceName}'.");
        }

        private void AppendSamples(float[] samples)
        {
            foreach (var sample in samples)
            {
                if (_sampleHistoryCount < _sampleHistory.Length)
                {
                    _sampleHistory[_sampleHistoryCount++] = sample;
                }
                else
                {
                    Array.Copy(_sampleHistory, 1, _sampleHistory, 0, _sampleHistory.Length - 1);
                    _sampleHistory[^1] = sample;
                }

                _samplesSinceLastAnalysis++;
            }
        }

        private MicPitchSample AnalyzePitch()
        {
            var start = _sampleHistoryCount - CaptureWindowSize;
            if (start < 0)
            {
                return MicPitchSample.None;
            }

            Span<float> window = stackalloc float[CaptureWindowSize];
            var mean = 0f;
            for (var i = 0; i < CaptureWindowSize; i++)
            {
                mean += _sampleHistory[start + i];
            }

            mean /= CaptureWindowSize;
            double energy = 0d;
            for (var i = 0; i < CaptureWindowSize; i++)
            {
                var centered = _sampleHistory[start + i] - mean;
                window[i] = centered;
                energy += centered * centered;
            }

            var rms = Math.Sqrt(energy / CaptureWindowSize);
            HasRecentSignal = rms >= MinimumSignalRms;
            if (rms < MinimumPitchRms)
            {
                return MicPitchSample.None;
            }

            var minLag = CaptureSampleRate / 900;
            var maxLag = Math.Min(CaptureSampleRate / 70, CaptureWindowSize / 2);
            var bestLag = 0;
            var bestCorrelation = 0d;

            for (var lag = minLag; lag <= maxLag; lag++)
            {
                double correlation = 0d;
                double normalizer = 0d;
                var length = CaptureWindowSize - lag;
                for (var i = 0; i < length; i++)
                {
                    var left = window[i];
                    var right = window[i + lag];
                    correlation += left * right;
                    normalizer += left * left + right * right;
                }

                if (normalizer <= 0)
                {
                    continue;
                }

                var normalizedCorrelation = (2d * correlation) / normalizer;
                if (normalizedCorrelation > bestCorrelation)
                {
                    bestCorrelation = normalizedCorrelation;
                    bestLag = lag;
                }
            }

            if (bestLag == 0 || bestCorrelation < 0.52)
            {
                return MicPitchSample.None;
            }

            var frequency = CaptureSampleRate / (double)bestLag;
            var midiPitch = 69d + 12d * Math.Log2(frequency / 440d);
            if (double.IsNaN(midiPitch) || double.IsInfinity(midiPitch))
            {
                return MicPitchSample.None;
            }

            return new MicPitchSample(true, frequency, midiPitch, bestCorrelation);
        }
    }

    private sealed unsafe class AudioPlaybackState : IDisposable
    {
        private const int OutputSampleRate = 48000;
        private const int OutputChannels = 2;
        private const int OutputBytesPerSample = 2;
        private const AVSampleFormat OutputSampleFormat = AVSampleFormat.AV_SAMPLE_FMT_S16;
        private const double DefaultVocalLevelPercent = 100d;
        private const double DefaultPlaybackSpeedPercent = 100d;
        private const double MinimumPlaybackSpeedPercent = 50d;
        private const double MaximumPlaybackSpeedPercent = 150d;

        private readonly uint _audioDeviceId;
        private readonly byte[] _backingPcmBytes;
        private readonly byte[]? _vocalsPcmBytes;
        private readonly int _bytesPerSecond;
        private readonly int _bytesPerFrame;
        private readonly double _outputFramesPerSecond;
        private readonly int _queueChunkBytes;
        private readonly int _targetQueuedBytes;
        private readonly double _totalSourceFrames;
        private readonly double _outputGain;
        private readonly TimeSpan _queueChunkDuration;
        private readonly TimeSpan _estimatedOutputLatency;
        private readonly Stopwatch _playbackStopwatch = new();
        private readonly List<QueuedPlaybackSegment> _queuedPlaybackSegments = [];
        private readonly bool _supportsVocalMixControl;
        private bool _started;
        private long _queuedOutputFramesTotal;
        private double _nextSourceFrameIndex;
        private double _lastAudibleSourceFrameIndex;
        private double _playbackSpeedPercent = DefaultPlaybackSpeedPercent;
        private double _vocalLevelPercent = DefaultVocalLevelPercent;
        private TimeSpan _lastRawOutputPosition = TimeSpan.Zero;
        private TimeSpan _lastRawUpdateElapsed = TimeSpan.Zero;

        private AudioPlaybackState(
            uint audioDeviceId,
            byte[] backingPcmBytes,
            byte[]? vocalsPcmBytes,
            int bytesPerSecond,
            int bytesPerFrame,
            int queueChunkBytes,
            int targetQueuedBytes,
            TimeSpan queueChunkDuration,
            TimeSpan estimatedOutputLatency,
            double outputGain)
        {
            _audioDeviceId = audioDeviceId;
            _backingPcmBytes = backingPcmBytes;
            _vocalsPcmBytes = vocalsPcmBytes;
            _bytesPerSecond = bytesPerSecond;
            _bytesPerFrame = bytesPerFrame;
            _outputFramesPerSecond = bytesPerFrame > 0 ? bytesPerSecond / (double)bytesPerFrame : OutputSampleRate;
            _queueChunkBytes = queueChunkBytes;
            _targetQueuedBytes = targetQueuedBytes;
            _totalSourceFrames = Math.Ceiling(Math.Max(backingPcmBytes.Length, vocalsPcmBytes?.Length ?? 0) / (double)bytesPerFrame);
            _queueChunkDuration = queueChunkDuration;
            _estimatedOutputLatency = estimatedOutputLatency;
            _outputGain = outputGain;
            _supportsVocalMixControl = vocalsPcmBytes is not null;
        }

        public TimeSpan Position
        {
            get
            {
                if (!_started || _audioDeviceId == 0 || _bytesPerSecond <= 0)
                {
                    return TimeSpan.Zero;
                }

                Update();
                var queuedBytes = (long)SDL.SDL_GetQueuedAudioSize(_audioDeviceId);
                var queuedOutputFrames = queuedBytes / Math.Max(1, _bytesPerFrame);
                var playedOutputFrames = Math.Clamp(_queuedOutputFramesTotal - queuedOutputFrames, 0L, _queuedOutputFramesTotal);
                var rawOutputPosition = TimeSpan.FromSeconds(playedOutputFrames / _outputFramesPerSecond);
                var playbackElapsed = _playbackStopwatch.Elapsed;
                if (rawOutputPosition > _lastRawOutputPosition)
                {
                    _lastRawOutputPosition = rawOutputPosition;
                    _lastRawUpdateElapsed = playbackElapsed;
                }

                var interpolation = playbackElapsed - _lastRawUpdateElapsed;
                if (interpolation < TimeSpan.Zero)
                {
                    interpolation = TimeSpan.Zero;
                }

                var smoothedOutputPosition = _lastRawOutputPosition + (interpolation > _queueChunkDuration ? _queueChunkDuration : interpolation);
                var audibleOutputPosition = MaxZero(smoothedOutputPosition - _estimatedOutputLatency);
                var audibleOutputFrame = audibleOutputPosition.TotalSeconds * _outputFramesPerSecond;
                var sourceFrame = Math.Min(_totalSourceFrames, ResolveSourceFrameAtOutputFrame(audibleOutputFrame));
                if (sourceFrame < _lastAudibleSourceFrameIndex)
                {
                    sourceFrame = _lastAudibleSourceFrameIndex;
                }

                _lastAudibleSourceFrameIndex = sourceFrame;
                var totalDuration = TimeSpan.FromSeconds(_totalSourceFrames / _outputFramesPerSecond);
                var sourcePosition = TimeSpan.FromSeconds(sourceFrame / _outputFramesPerSecond);
                return sourcePosition > totalDuration ? totalDuration : sourcePosition;
            }
        }

        public bool IsFinished => _started && _audioDeviceId != 0 && _nextSourceFrameIndex >= _totalSourceFrames && SDL.SDL_GetQueuedAudioSize(_audioDeviceId) == 0;

        public static AudioPlaybackState? TryCreate(Song song, double playbackVolumePercent)
        {
            VocalSeparationResult separationResult;
            try
            {
                separationResult = new VocalSeparationService().ResolvePlaybackAudio(song);
            }
            catch (Exception exception)
            {
                DiagnosticConsole.Warn($"Vocal separation resolve failed for '{song.Title}': {exception.Message}");
                return null;
            }

            if (string.IsNullOrWhiteSpace(separationResult.AudioPath) || !File.Exists(separationResult.AudioPath))
            {
                DiagnosticConsole.Warn("No playable audio file was found for this song.");
                return null;
            }

            EnsureAudioSubsystem();

            var backingPcmBytes = DecodeAudioToPcm(separationResult.AudioPath, song.Title);
            if (backingPcmBytes.Length == 0)
            {
                DiagnosticConsole.Warn($"Decoded zero PCM bytes for '{song.Title}'.");
                return null;
            }

            byte[]? vocalsPcmBytes = null;
            if (separationResult.HasAdjustableVocals && File.Exists(separationResult.VocalsPath))
            {
                vocalsPcmBytes = DecodeAudioToPcm(separationResult.VocalsPath!, $"{song.Title} vocals");
                if (vocalsPcmBytes.Length == 0)
                {
                    DiagnosticConsole.Warn($"Decoded zero PCM bytes for vocals on '{song.Title}'. Falling back to accompaniment only.");
                    vocalsPcmBytes = null;
                }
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

            SDL.SDL_PauseAudioDevice(audioDeviceId, 1);
            var bytesPerSecond = obtained.freq * obtained.channels * BytesPerSample(obtained.format);
            var bytesPerFrame = Math.Max(1, obtained.channels * BytesPerSample(obtained.format));
            var queueChunkDuration = obtained.freq > 0 && obtained.samples > 0
                ? TimeSpan.FromSeconds(obtained.samples / (double)obtained.freq)
                : TimeSpan.FromMilliseconds(20);
            var estimatedOutputLatency = queueChunkDuration;
            var queueChunkBytes = AlignDown(Math.Max(bytesPerFrame, obtained.samples * bytesPerFrame), bytesPerFrame);
            var targetQueuedBytes = Math.Max(queueChunkBytes * 2, bytesPerFrame * 512);
            var outputGain = Math.Clamp(playbackVolumePercent / 100d, 0d, 2d);
            var playbackState = new AudioPlaybackState(
                audioDeviceId,
                backingPcmBytes,
                vocalsPcmBytes,
                bytesPerSecond,
                bytesPerFrame,
                queueChunkBytes,
                targetQueuedBytes,
                queueChunkDuration,
                estimatedOutputLatency,
                outputGain);
            playbackState.Update();
            DiagnosticConsole.Info($"Prepared SDL gameplay audio for '{song.Title}' using {separationResult.Mode}. backingBytes={backingPcmBytes.Length}, vocalsBytes={vocalsPcmBytes?.Length ?? 0}, freq={obtained.freq}, channels={obtained.channels}, format=0x{obtained.format:X}, bytesPerSecond={bytesPerSecond}, outputLatency={estimatedOutputLatency.TotalMilliseconds:0.#}ms, volume={playbackVolumePercent:0}%, vocalControl={playbackState._supportsVocalMixControl}.");
            return playbackState;
        }

        public void Start()
        {
            if (_started || _audioDeviceId == 0)
            {
                return;
            }

            Update();
            SDL.SDL_PauseAudioDevice(_audioDeviceId, 0);
            _started = true;
            _playbackStopwatch.Restart();
            _lastRawOutputPosition = TimeSpan.Zero;
            _lastRawUpdateElapsed = TimeSpan.Zero;
            _lastAudibleSourceFrameIndex = 0d;
            DiagnosticConsole.Info($"Started SDL gameplay audio device {_audioDeviceId}. queuedBytes={SDL.SDL_GetQueuedAudioSize(_audioDeviceId)}, speed={_playbackSpeedPercent:0}%.");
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

        public void Update()
        {
            if (_audioDeviceId == 0 || _totalSourceFrames <= 0)
            {
                return;
            }

            while (_nextSourceFrameIndex < _totalSourceFrames && SDL.SDL_GetQueuedAudioSize(_audioDeviceId) < _targetQueuedBytes)
            {
                var speed = Math.Clamp(_playbackSpeedPercent / 100d, MinimumPlaybackSpeedPercent / 100d, MaximumPlaybackSpeedPercent / 100d);
                var maxOutputFrames = Math.Max(1, _queueChunkBytes / Math.Max(1, _bytesPerFrame));
                var remainingSourceFrames = Math.Max(0d, _totalSourceFrames - _nextSourceFrameIndex);
                var outputFrameCount = Math.Max(1, Math.Min(maxOutputFrames, (int)Math.Ceiling(remainingSourceFrames / speed)));
                var sourceStartFrame = _nextSourceFrameIndex;
                var sourceEndFrame = Math.Min(_totalSourceFrames, sourceStartFrame + outputFrameCount * speed);
                if (sourceEndFrame <= sourceStartFrame)
                {
                    break;
                }

                var chunk = MixChunk(sourceStartFrame, outputFrameCount, speed);
                if (chunk.Length == 0)
                {
                    break;
                }

                if (SDL.SDL_QueueAudio(_audioDeviceId, chunk, (uint)chunk.Length) != 0)
                {
                    DiagnosticConsole.Warn("SDL_QueueAudio failed for gameplay audio: " + SDL.SDL_GetError());
                    break;
                }

                var outputStartFrame = _queuedOutputFramesTotal;
                var queuedFrameCount = chunk.Length / Math.Max(1, _bytesPerFrame);
                _queuedOutputFramesTotal += queuedFrameCount;
                _nextSourceFrameIndex = sourceEndFrame;
                _queuedPlaybackSegments.Add(new QueuedPlaybackSegment(outputStartFrame, _queuedOutputFramesTotal, sourceStartFrame, sourceEndFrame));
            }
        }

        public void AdjustPlaybackSpeed(double deltaPercent, out double playbackSpeedPercent)
        {
            _playbackSpeedPercent = Math.Clamp(_playbackSpeedPercent + deltaPercent, MinimumPlaybackSpeedPercent, MaximumPlaybackSpeedPercent);
            playbackSpeedPercent = _playbackSpeedPercent;
        }

        private double ResolveSourceFrameAtOutputFrame(double outputFrame)
        {
            if (_queuedPlaybackSegments.Count == 0)
            {
                return 0d;
            }

            while (_queuedPlaybackSegments.Count > 1 && _queuedPlaybackSegments[0].OutputEndFrame < outputFrame)
            {
                _queuedPlaybackSegments.RemoveAt(0);
            }

            foreach (var segment in _queuedPlaybackSegments)
            {
                if (outputFrame <= segment.OutputStartFrame)
                {
                    return segment.SourceStartFrame;
                }

                if (outputFrame <= segment.OutputEndFrame)
                {
                    var outputFrameCount = Math.Max(1d, segment.OutputEndFrame - segment.OutputStartFrame);
                    var progress = Math.Clamp((outputFrame - segment.OutputStartFrame) / outputFrameCount, 0d, 1d);
                    return segment.SourceStartFrame + (segment.SourceEndFrame - segment.SourceStartFrame) * progress;
                }
            }

            return _queuedPlaybackSegments[^1].SourceEndFrame;
        }

        public bool TryAdjustVocalLevel(double deltaPercent, out double vocalLevelPercent)
        {
            if (!_supportsVocalMixControl)
            {
                vocalLevelPercent = DefaultVocalLevelPercent;
                return false;
            }

            _vocalLevelPercent = Math.Clamp(_vocalLevelPercent + deltaPercent, 0d, 100d);
            vocalLevelPercent = _vocalLevelPercent;
            return true;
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

        private byte[] MixChunk(double sourceStartFrame, int outputFrameCount, double playbackSpeed)
        {
            var length = outputFrameCount * _bytesPerFrame;
            var chunk = new byte[length];
            var vocalGain = _supportsVocalMixControl ? Math.Clamp(_vocalLevelPercent / 100d, 0d, 1d) : 0d;

            for (var outputFrame = 0; outputFrame < outputFrameCount; outputFrame++)
            {
                var sourceFrame = sourceStartFrame + outputFrame * playbackSpeed;
                for (var channel = 0; channel < OutputChannels; channel++)
                {
                    var sampleOffset = outputFrame * _bytesPerFrame + channel * OutputBytesPerSample;
                    var backingSample = ReadInterpolatedSample(_backingPcmBytes, sourceFrame, channel);
                    double mixedSample = backingSample;
                    if (_vocalsPcmBytes is not null)
                    {
                        mixedSample += ReadInterpolatedSample(_vocalsPcmBytes, sourceFrame, channel) * vocalGain;
                    }

                    var scaled = ScaleAndClampSample(mixedSample * _outputGain);
                    var bytes = BitConverter.GetBytes(scaled);
                    chunk[sampleOffset] = bytes[0];
                    chunk[sampleOffset + 1] = bytes[1];
                }
            }

            return chunk;
        }

        private double ReadInterpolatedSample(byte[] pcmBytes, double sourceFrame, int channel)
        {
            var firstFrame = (long)Math.Floor(sourceFrame);
            var secondFrame = firstFrame + 1;
            var fraction = sourceFrame - firstFrame;
            var firstSample = ReadSample(pcmBytes, firstFrame, channel, _bytesPerFrame);
            var secondSample = ReadSample(pcmBytes, secondFrame, channel, _bytesPerFrame);
            return firstSample + (secondSample - firstSample) * fraction;
        }

        private static short ReadSample(byte[] pcmBytes, long frameIndex, int channel, int bytesPerFrame)
        {
            var index = frameIndex * bytesPerFrame + channel * OutputBytesPerSample;
            return index >= 0 && index <= pcmBytes.Length - OutputBytesPerSample
                ? BitConverter.ToInt16(pcmBytes, (int)index)
                : (short)0;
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

        private static short ScaleAndClampSample(double sample)
        {
            return (short)Math.Clamp((int)Math.Round(sample), short.MinValue, short.MaxValue);
        }

        private static int AlignDown(int value, int alignment)
        {
            if (alignment <= 1)
            {
                return value;
            }

            return value - value % alignment;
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
        private readonly byte[] _readyBuffer;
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
            byte[] readyBuffer,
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
            _readyBuffer = readyBuffer;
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
            var readyBuffer = new byte[bufferSize];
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
                readyBuffer,
                pendingBuffer,
                handle,
                dstData,
                dstLineSize);
        }

        public bool TryAdvanceTo(double targetSeconds, out VideoFrameData frameData)
        {
            frameData = default;
            var hasReadyFrame = false;
            VideoFrameData readyFrameData = default;

            if (_hasPendingFrame && _pendingFrameData.PresentationTimestamp <= targetSeconds + VideoFrameTimestampToleranceSeconds)
            {
                readyFrameData = CopyFrameData(_pendingFrameData, _readyBuffer);
                hasReadyFrame = true;
                _hasPendingFrame = false;
                if (ShouldLogVerboseEvent(++_decodedFrameLogCount, 60))
                {
                    DiagnosticConsole.Info($"Using buffered video frame at {readyFrameData.PresentationTimestamp:F3}s for target {targetSeconds:F3}s. pitch={readyFrameData.Pitch}, sample={DescribeBytes(readyFrameData.BgraPixels ?? Array.Empty<byte>())}.");
                }
            }
            else if (_hasPendingFrame)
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

                    if (presentationTimestamp > targetSeconds + VideoFrameTimestampToleranceSeconds)
                    {
                        _pendingFrameData = CopyFrameData(decodedFrameData, _pendingBuffer);
                        _hasPendingFrame = true;
                        if (ShouldLogVerboseEvent(++_bufferedFrameLogCount, 60))
                        {
                            DiagnosticConsole.Info($"Buffered future video frame #{_bufferedFrameLogCount} at {presentationTimestamp:F3}s for target {targetSeconds:F3}s. pitch={decodedFrameData.Pitch}, sample={DescribeBytes(decodedFrameData.BgraPixels ?? Array.Empty<byte>())}.");
                        }
                        if (!hasReadyFrame)
                        {
                            return false;
                        }

                        frameData = readyFrameData;
                        return true;
                    }

                    readyFrameData = CopyFrameData(decodedFrameData, _readyBuffer);
                    hasReadyFrame = true;
                    if (ShouldLogVerboseEvent(++_decodedFrameLogCount, 60))
                    {
                        DiagnosticConsole.Info($"Decoded video frame #{_decodedFrameLogCount} at {presentationTimestamp:F3}s for target {targetSeconds:F3}s. pitch={decodedFrameData.Pitch}, sample={DescribeBytes(decodedFrameData.BgraPixels ?? Array.Empty<byte>())}.");
                    }
                }

                if (_eof)
                {
                    break;
                }
            }

            if (hasReadyFrame)
            {
                frameData = readyFrameData;
                return true;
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

        private static VideoFrameData CopyFrameData(VideoFrameData source, byte[] targetBuffer)
        {
            if (source.BgraPixels is null || targetBuffer.Length < source.BgraPixels.Length)
            {
                return source;
            }

            Buffer.BlockCopy(source.BgraPixels, 0, targetBuffer, 0, source.BgraPixels.Length);
            return new VideoFrameData(
                targetBuffer,
                source.Pitch,
                source.PresentationTimestamp,
                source.YPlane,
                source.YPitch,
                source.UPlane,
                source.UPitch,
                source.VPlane,
                source.VPitch);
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

    public int PlayerOneMicrophoneIndex { get; init; }

    public int PlayerTwoMicrophoneIndex { get; init; } = 1;

    public double PlayerOneMicrophoneVolume { get; init; } = 100;

    public double PlayerTwoMicrophoneVolume { get; init; } = 100;

    public double MasterVolume { get; init; } = 100;

    public double VoicesVolume { get; init; } = 100;

    public double PlaybackVolume { get; init; } = 100;

    public TimeSpan ChartOffset { get; init; } = TimeSpan.Zero;

    public Func<TimeSpan>? ChartOffsetProvider { get; init; }

    public bool ShowSyncDebugOverlay { get; init; }

    public double GetEffectivePlaybackVolume()
    {
        return Math.Clamp((MasterVolume / 100d) * (PlaybackVolume / 100d) * 100d, 0d, 100d);
    }

    public double GetEffectiveVoiceVolume(bool isPlayerTwo)
    {
        var perPlayerMicrophoneVolume = isPlayerTwo ? PlayerTwoMicrophoneVolume : PlayerOneMicrophoneVolume;
        return Math.Clamp((MasterVolume / 100d) * (VoicesVolume / 100d) * perPlayerMicrophoneVolume, 0d, 200d);
    }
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

internal readonly record struct PhrasePerformanceSummary(
    string Label,
    string Rating,
    double Coverage,
    double Accuracy);

internal readonly record struct PhrasePopupState(
    string Rating,
    TimeSpan ShownAt,
    TimeSpan Elapsed);

internal readonly record struct PlayerPerformanceSummary(
    string ScoreDisplay,
    int Score,
    string OverallRating,
    double CorrectCoverage,
    double Accuracy,
    int TotalPhrases,
    int PerfectCount,
    int AwesomeCount,
    int GreatCount,
    int GoodCount,
    int OkCount,
    int BadCount,
    IReadOnlyList<PhrasePerformanceSummary> RecentPhraseRatings);

internal readonly record struct NoteHitSegment(
    TimeSpan Start,
    TimeSpan End,
    bool IsOpen);

internal readonly record struct QueuedPlaybackSegment(
    long OutputStartFrame,
    long OutputEndFrame,
    double SourceStartFrame,
    double SourceEndFrame);

internal readonly record struct MicPitchSample(
    bool HasPitch,
    double Frequency,
    double MidiPitch,
    double Confidence)
{
    public static MicPitchSample None { get; } = new(false, 0d, 0d, 0d);
}

internal readonly record struct StandaloneLaunchOptions(
    string SongFilePath,
    string PlayerOneName,
    string PlayerTwoName,
    bool ShowPlayerTwo,
    TimeSpan ChartOffset);

internal readonly record struct TimingHarnessLaunchOptions(
    string SongFilePath,
    TimeSpan ChartOffset,
    TimeSpan Step,
    TimeSpan Duration);
