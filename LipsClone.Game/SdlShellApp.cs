using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LipsClone.Game.Models;
using LipsClone.Game.Services;
using LipsClone.Game.UI;
using SDL2;

namespace LipsClone.Game;

public sealed class SdlShellApp : IDisposable
{
    private const bool AutoLaunchFirstSongForVideoDebug = true;
    private const double TargetFramesPerSecond = 120d;
    private const double LoadingCoverFrameMilliseconds = 10d;
    private const int MainMenuItemCount = 5;
    private const int SettingsRowCount = 17;
    private const int SettingsRowHeight = 58;
    private const int SettingsRowGap = 8;

    private readonly NavigationService _navigationService;
    private readonly SettingsService _settingsService;
    private readonly NotificationService _notificationService;
    private readonly PlayerProfileService _playerProfileService;
    private readonly SongMemoryStore _songMemoryStore;
    private readonly PerformanceSessionService _performanceSessionService;
    private readonly JukeboxService _jukeboxService;
    private readonly SdlFfmpegGameplayRunner _gameplayRunner;
    private readonly DemucsBatchService _demucsBatchService;
    private readonly object _loadingLock = new();
    private readonly object _demucsLock = new();
    private readonly AppPaths _appPaths;
    private readonly string _songsRoot;
    private readonly string _coverCacheRoot;

    private IntPtr _window;
    private IntPtr _renderer;
    private IntPtr _heroFont;
    private IntPtr _titleFont;
    private IntPtr _bodyFont;
    private IntPtr _smallFont;
    private IntPtr _emojiFont;
    private bool _rendererUsesVSync;

    private bool _running = true;
    private bool _textInputEnabled;
    private bool _isLoading = true;
    private bool _loadingDelayStarted;
    private bool _gameplayFinishedPending;
    private bool _startupAutoLaunchHandled;
    private Task? _loadingTask;
    private Task? _demucsTask;
    private Exception? _loadingException;
    private CancellationTokenSource? _demucsCancellation;
    private DateTime _loadingDelayEndUtc;
    private SongPreloadProgress _loadingProgress = new(0, 0, "Booting", "Preparing the stage...");
    private long _loadingCarouselStartTimestamp;
    private readonly List<LoadingCoverCard> _loadingCoverCards = [];
    private DemucsBatchProgress _demucsProgress = DemucsBatchProgress.Empty;
    private readonly List<string> _demucsLogLines = [];
    private AppScreen _postLoadScreen = AppScreen.MainMenu;
    private string _statusMessage = "Preparing the SDL stage.";
    private string _songBrowseSearch = string.Empty;
    private string _jukeboxSearch = string.Empty;
    private int _mainMenuIndex;
    private int _playerCountSelection = 1;
    private int _playerSetupFieldIndex;
    private int _songBrowseIndex;
    private int _songBrowseScrollOffset;
    private int _jukeboxIndex;
    private int _jukeboxScrollOffset;
    private int _settingsIndex;
    private int _settingsScrollOffset;
    private string? _songMigrationWarning;
    private string _playerOneName = "Player One";
    private string _playerTwoName = "Player Two";
    private JukeboxPlaybackState _jukeboxPlaybackState = JukeboxPlaybackState.Empty;
    private readonly Dictionary<string, IntPtr> _coverTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TextCacheKey, CachedTextTexture> _textTextureCache = new();
    private MicrophoneLevelMonitor? _playerOneMicMonitor;
    private MicrophoneLevelMonitor? _playerTwoMicMonitor;
    private ChartCalibrationSession? _chartCalibrationSession;
    private SongSortMode _songBrowseSortMode = SongSortMode.Title;
    private SongSortMode _jukeboxSortMode = SongSortMode.Title;
    private SongTypeFilter _songBrowseTypeFilter = SongTypeFilter.All;
    private SongTypeFilter _jukeboxTypeFilter = SongTypeFilter.All;

    private enum SongSortMode
    {
        Title,
        Artist,
        Type
    }

    private enum SongTypeFilter
    {
        All,
        Solo,
        Duet
    }

    private readonly record struct TextCacheKey(IntPtr Renderer, IntPtr Font, string Text, byte R, byte G, byte B, byte A);

    private readonly record struct CachedTextTexture(IntPtr Texture, int Width, int Height);

    private readonly record struct LoadingCoverCard(string CoverPath, string Label);

    public SdlShellApp()
    {
        _appPaths = AppPaths.GetDefault();
        _appPaths.EnsureDirectories();
        _appPaths.MigrateLegacySettings(AppContext.BaseDirectory);
        _songsRoot = _appPaths.SongsDirectory;
        _coverCacheRoot = _appPaths.CoverCacheDirectory;
        DiagnosticConsole.Info($"Song directory: '{_songsRoot}'.");
        _navigationService = new NavigationService();
        _settingsService = new SettingsService(_appPaths.SettingsFile);
        _notificationService = new NotificationService();
        _playerProfileService = new PlayerProfileService();
        _songMemoryStore = new SongMemoryStore(new SongPreloader(new SongAssetLoader(new UltraStarSongParser())), _songsRoot);
        _performanceSessionService = new PerformanceSessionService(_songMemoryStore);
        _jukeboxService = new JukeboxService(_songMemoryStore, _notificationService);
        _gameplayRunner = new SdlFfmpegGameplayRunner();
        _demucsBatchService = new DemucsBatchService();

        _navigationService.ScreenChanged += (_, screen) => OnScreenChanged(screen);
        _notificationService.NotificationPublished += (_, message) => _statusMessage = message;
        _settingsService.SettingsChanged += (_, _) =>
        {
            ApplyWindowSettings();
            if (_navigationService.CurrentScreen == AppScreen.Settings)
            {
                RefreshSettingsMicrophoneMonitors();
            }
        };
        _jukeboxService.PlaybackChanged += (_, state) => _jukeboxPlaybackState = state;
        _songMemoryStore.SongsChanged += (_, _) =>
        {
            ClampSongSelection(ref _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count);
            ClampSongSelection(ref _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count);
            ClampSongScrollOffset(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, false);
            ClampSongScrollOffset(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, true);
        };
        _gameplayRunner.StatusChanged += (_, message) => _statusMessage = message;
        _gameplayRunner.Completed += (_, _) => _gameplayFinishedPending = true;

        InitializeSdl();
        BeginLoadingSongs("Preparing song cache", AppScreen.MainMenu, reload: false);
    }

    public void Run()
    {
        while (_running)
        {
            var frameStartTimestamp = Stopwatch.GetTimestamp();

            while (SDL.SDL_PollEvent(out var sdlEvent) == 1)
            {
                HandleEvent(sdlEvent);
            }

            Update();
            Render();
            if (!_rendererUsesVSync)
            {
                DelayToFrameRate(frameStartTimestamp);
            }
        }
    }

    public void Dispose()
    {
        _jukeboxService.StopPlayback();
        _jukeboxService.StopPreview();
        _jukeboxService.StopMenuMusic();
        _gameplayRunner.Dispose();
        _demucsCancellation?.Cancel();
        _demucsCancellation?.Dispose();
        _playerOneMicMonitor?.Dispose();
        _playerTwoMicMonitor?.Dispose();
        _chartCalibrationSession?.Dispose();
        ClearTextTextureCache();
        DestroyCoverTextures();

        if (_emojiFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_emojiFont);
        }

        if (_smallFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_smallFont);
        }

        if (_bodyFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_bodyFont);
        }

        if (_titleFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_titleFont);
        }

        if (_heroFont != IntPtr.Zero)
        {
            SDL_ttf.TTF_CloseFont(_heroFont);
        }

        if (_renderer != IntPtr.Zero)
        {
            SDL.SDL_DestroyRenderer(_renderer);
        }

        if (_window != IntPtr.Zero)
        {
            SDL.SDL_DestroyWindow(_window);
        }

        try
        {
            SDL_ttf.TTF_Quit();
        }
        catch
        {
            // Best effort cleanup.
        }

        SDL.SDL_Quit();
    }

    private void InitializeSdl()
    {
        SdlFfmpegRuntimeState.Initialize();

        SDL.SDL_SetMainReady();
        if (SDL.SDL_Init(SDL.SDL_INIT_VIDEO) < 0)
        {
            throw new InvalidOperationException("SDL_Init failed: " + SDL.SDL_GetError());
        }

        if (SDL_ttf.TTF_Init() < 0)
        {
            throw new InvalidOperationException("TTF_Init failed.");
        }

        _window = SDL.SDL_CreateWindow(
            "Lips Revival SDL",
            SDL.SDL_WINDOWPOS_CENTERED,
            SDL.SDL_WINDOWPOS_CENTERED,
            _settingsService.SelectedResolution.Width,
            _settingsService.SelectedResolution.Height,
            SDL.SDL_WindowFlags.SDL_WINDOW_SHOWN |
            SDL.SDL_WindowFlags.SDL_WINDOW_ALLOW_HIGHDPI |
            SDL.SDL_WindowFlags.SDL_WINDOW_RESIZABLE);
        if (_window == IntPtr.Zero)
        {
            throw new InvalidOperationException("SDL_CreateWindow failed: " + SDL.SDL_GetError());
        }

        RecreateRenderer();

        _heroFont = OpenFont(92);
        _titleFont = OpenFont(44);
        _bodyFont = OpenFont(26);
        _smallFont = OpenFont(20);
        _emojiFont = OpenEmojiFont(76);
        ApplyWindowSettings();
    }

    private void HandleEvent(SDL.SDL_Event sdlEvent)
    {
        switch (sdlEvent.type)
        {
            case SDL.SDL_EventType.SDL_QUIT:
                _running = false;
                return;
            case SDL.SDL_EventType.SDL_TEXTINPUT:
                HandleTextInput(sdlEvent.text);
                return;
            case SDL.SDL_EventType.SDL_KEYDOWN:
                HandleKeyDown(sdlEvent.key.keysym.sym, sdlEvent.key.repeat != 0);
                return;
            case SDL.SDL_EventType.SDL_MOUSEBUTTONDOWN when sdlEvent.button.button == SDL.SDL_BUTTON_LEFT:
                MapMouseToRenderCoordinates(sdlEvent.button.x, sdlEvent.button.y, out var mouseDownX, out var mouseDownY);
                HandleMouseDown(mouseDownX, mouseDownY);
                return;
            case SDL.SDL_EventType.SDL_MOUSEMOTION:
                MapMouseToRenderCoordinates(sdlEvent.motion.x, sdlEvent.motion.y, out var mouseMoveX, out var mouseMoveY);
                HandleMouseMove(mouseMoveX, mouseMoveY);
                return;
            case SDL.SDL_EventType.SDL_MOUSEWHEEL:
                HandleMouseWheel(sdlEvent.wheel.y);
                return;
        }
    }

    private void HandleKeyDown(SDL.SDL_Keycode key, bool isRepeat)
    {
        if (_isLoading)
        {
            return;
        }

        if (isRepeat &&
            key is not SDL.SDL_Keycode.SDLK_UP and
            not SDL.SDL_Keycode.SDLK_DOWN and
            not SDL.SDL_Keycode.SDLK_LEFT and
            not SDL.SDL_Keycode.SDLK_RIGHT)
        {
            return;
        }

        if (_navigationService.CurrentScreen == AppScreen.Gameplay &&
            _gameplayRunner.IsAwaitingResultsAcknowledgement &&
            (key == SDL.SDL_Keycode.SDLK_RETURN || key == SDL.SDL_Keycode.SDLK_KP_ENTER))
        {
            _gameplayRunner.TryAcknowledgeResults();
            return;
        }

        if (_navigationService.CurrentScreen == AppScreen.Gameplay &&
            !_gameplayRunner.IsAwaitingResultsAcknowledgement &&
            key is SDL.SDL_Keycode.SDLK_UP or SDL.SDL_Keycode.SDLK_DOWN)
        {
            _gameplayRunner.TryAdjustEmbeddedVocalLevel(key == SDL.SDL_Keycode.SDLK_UP ? 1 : -1);
            return;
        }

        if (_navigationService.CurrentScreen == AppScreen.Gameplay &&
            !_gameplayRunner.IsAwaitingResultsAcknowledgement &&
            key is SDL.SDL_Keycode.SDLK_LEFT or SDL.SDL_Keycode.SDLK_RIGHT)
        {
            _gameplayRunner.TryAdjustEmbeddedPlaybackSpeed(key == SDL.SDL_Keycode.SDLK_RIGHT ? 1 : -1);
            return;
        }

        if (_navigationService.CurrentScreen == AppScreen.Calibration)
        {
            if (!isRepeat && key == SDL.SDL_Keycode.SDLK_SPACE)
            {
                RecordChartCalibrationTap();
                return;
            }

            if (!isRepeat && key == SDL.SDL_Keycode.SDLK_r)
            {
                RestartChartCalibration();
                return;
            }
        }

        switch (key)
        {
            case SDL.SDL_Keycode.SDLK_ESCAPE:
                HandleEscape();
                return;
            case SDL.SDL_Keycode.SDLK_BACKSPACE:
                HandleBackspace();
                return;
            case SDL.SDL_Keycode.SDLK_TAB:
                HandleTab();
                return;
            case SDL.SDL_Keycode.SDLK_UP:
                MoveSelection(-1);
                return;
            case SDL.SDL_Keycode.SDLK_DOWN:
                MoveSelection(1);
                return;
            case SDL.SDL_Keycode.SDLK_LEFT:
                HandleHorizontalAdjust(-1);
                return;
            case SDL.SDL_Keycode.SDLK_RIGHT:
                HandleHorizontalAdjust(1);
                return;
            case SDL.SDL_Keycode.SDLK_RETURN:
            case SDL.SDL_Keycode.SDLK_KP_ENTER:
                ActivateSelection();
                return;
            case SDL.SDL_Keycode.SDLK_F5:
                if (_navigationService.CurrentScreen == AppScreen.Settings)
                {
                    BeginLoadingSongs("Reloading songs", AppScreen.Settings, reload: true);
                }
                return;
            case SDL.SDL_Keycode.SDLK_SPACE:
                if (_navigationService.CurrentScreen == AppScreen.Jukebox)
                {
                    ToggleJukeboxPlayback();
                }
                return;
        }
    }

    private void Update()
    {
        _jukeboxService.UpdateMenuMusic(!_isLoading && ShouldPlayMenuMusic(_navigationService.CurrentScreen));

        if (_gameplayFinishedPending)
        {
            _gameplayFinishedPending = false;
            _navigationService.Navigate(AppScreen.MainMenu);
            _statusMessage = "Gameplay finished. Back on the SDL main stage.";
        }

        if (!_isLoading && _navigationService.CurrentScreen == AppScreen.Settings)
        {
            _playerOneMicMonitor?.Update();
            _playerTwoMicMonitor?.Update();
        }

        if (!_isLoading && _navigationService.CurrentScreen == AppScreen.Calibration)
        {
            _chartCalibrationSession?.Update();
        }

        if (!_isLoading)
        {
            return;
        }

        if (_loadingTask is null || !_loadingTask.IsCompleted)
        {
            return;
        }

        if (_loadingException is not null)
        {
            _statusMessage = "Song loading failed. Check the console for details.";
            return;
        }

        if (AutoLaunchFirstSongForVideoDebug &&
            !_startupAutoLaunchHandled &&
            _postLoadScreen == AppScreen.Start)
        {
            _startupAutoLaunchHandled = true;
            _isLoading = false;
            _loadingDelayStarted = false;
            TryLaunchFirstSongForVideoDebug();
            return;
        }

        if (!_loadingDelayStarted)
        {
            _loadingDelayStarted = true;
            _loadingDelayEndUtc = DateTime.UtcNow.AddSeconds(3);
        }

        if (DateTime.UtcNow < _loadingDelayEndUtc)
        {
            return;
        }

        _isLoading = false;
        _loadingDelayStarted = false;
        _navigationService.Navigate(_postLoadScreen);
        _statusMessage = _songMigrationWarning ?? "Song cache ready. Main menu is ready.";
    }

    private void Render()
    {
        GetWindowSize(out var width, out var height);

        SDL.SDL_SetRenderTarget(_renderer, IntPtr.Zero);
        SDL.SDL_SetRenderDrawBlendMode(_renderer, SDL.SDL_BlendMode.SDL_BLENDMODE_BLEND);
        SDL.SDL_SetRenderDrawColor(_renderer, 6, 12, 18, 255);
        SDL.SDL_RenderClear(_renderer);

        DrawBackground(width, height);

        if (_isLoading)
        {
            RenderLoadingScreen(width, height);
        }
        else
        {
            switch (_navigationService.CurrentScreen)
            {
                case AppScreen.Start:
                    RenderStartScreen(width, height);
                    break;
                case AppScreen.MainMenu:
                    RenderMainMenu(width, height);
                    break;
                case AppScreen.PlayerCount:
                    RenderPlayerCount(width, height);
                    break;
                case AppScreen.PlayerSetup:
                    RenderPlayerSetup(width, height);
                    break;
                case AppScreen.SongBrowse:
                    RenderSongBrowse(width, height);
                    break;
                case AppScreen.Jukebox:
                    RenderJukebox(width, height);
                    break;
                case AppScreen.Settings:
                    RenderSettings(width, height);
                    break;
                case AppScreen.Calibration:
                    RenderCalibration(width, height);
                    break;
                case AppScreen.DemucsBatch:
                    RenderDemucsBatch(width, height);
                    break;
                case AppScreen.About:
                    RenderAbout(width, height);
                    break;
                case AppScreen.Gameplay:
                    _gameplayRunner.RenderEmbedded(_renderer, width, height);
                    break;
            }
        }

        if (_navigationService.CurrentScreen != AppScreen.Gameplay)
        {
            RenderFooter(width, height);
        }

        SDL.SDL_RenderPresent(_renderer);
    }

    private void RenderLoadingScreen(int width, int height)
    {
        SongPreloadProgress loadingProgress;
        LoadingCoverCard[] coverCards;
        lock (_loadingLock)
        {
            loadingProgress = _loadingProgress;
            coverCards = _loadingCoverCards.ToArray();
        }

        DrawSparkles(width, height, 46, 0.8d);
        DrawCenteredText(_heroFont, "LIPS", width / 2, 34, White());
        DrawCenteredText(_titleFont, "Loading Song Library", width / 2, 138, AccentGold());
        DrawCenteredText(_bodyFont, loadingProgress.CurrentSongName, width / 2, 192, White());
        DrawCenteredText(_smallFont, loadingProgress.StatusText, width / 2, 230, SoftBlue());

        DrawLoadingJukeboxCarousel(coverCards, width, height);

        var barWidth = Math.Max(260, width - 96);
        var barRect = new SDL.SDL_Rect { x = width / 2 - barWidth / 2, y = height - 108, w = barWidth, h = 24 };
        FillRect(barRect, new SDL.SDL_Color { r = 20, g = 35, b = 44, a = 255 });
        DrawRect(barRect, new SDL.SDL_Color { r = 207, g = 175, b = 48, a = 255 });

        var filledWidth = (int)(barWidth * Math.Clamp(loadingProgress.Percentage / 100d, 0, 1));
        if (filledWidth > 0)
        {
            FillRect(new SDL.SDL_Rect { x = barRect.x + 3, y = barRect.y + 3, w = Math.Max(1, filledWidth - 6), h = barRect.h - 6 }, AccentRed());
        }

        DrawCenteredText(_smallFont, $"{loadingProgress.LoadedCount} / {loadingProgress.TotalCount} songs", width / 2, barRect.y + 40, White());

        if (_loadingException is not null)
        {
            DrawCenteredText(_smallFont, _loadingException.Message, width / 2, height - 140, AccentRed());
        }
    }

    private void RenderStartScreen(int width, int height)
    {
        DrawLogo(width / 2, 120);
        DrawCenteredText(_titleFont, "Lips Revival SDL", width / 2, 190, White());
        DrawCenteredText(_bodyFont, "UltraStar songs. SDL menus. FFmpeg video gameplay.", width / 2, 250, AccentGold());
        DrawCenteredText(_bodyFont, "Press Enter to step onto the stage.", width / 2, height / 2, White());
        DrawCenteredText(_smallFont, "Keyboard controls: arrows, enter, escape, backspace, tab", width / 2, height - 140, SoftBlue());
    }

    private void DrawLoadingJukeboxCarousel(IReadOnlyList<LoadingCoverCard> coverCards, int width, int height)
    {
        var stripTop = Math.Max(260, height / 2 - 122);
        var stripHeight = Math.Min(250, Math.Max(150, height - stripTop - 154));
        var cardSize = Math.Max(104, Math.Min(190, stripHeight - 58));
        var gap = Math.Max(16, cardSize / 7);
        var pitch = cardSize + gap;
        var strip = new SDL.SDL_Rect { x = 0, y = stripTop - 22, w = width, h = stripHeight + 44 };
        FillRect(strip, new SDL.SDL_Color { r = 4, g = 10, b = 15, a = 132 });
        DrawBar(0, strip.y, width, 3, AccentGold());
        DrawBar(0, strip.y + strip.h - 3, width, 3, AccentGold());

        if (coverCards.Count == 0)
        {
            DrawCenteredText(_bodyFont, "Finding records...", width / 2, strip.y + strip.h / 2 - 16, White());
            return;
        }

        var elapsedMilliseconds = _loadingCarouselStartTimestamp == 0
            ? 0d
            : (Stopwatch.GetTimestamp() - _loadingCarouselStartTimestamp) * 1000d / Stopwatch.Frequency;
        var progress = elapsedMilliseconds / LoadingCoverFrameMilliseconds;
        var firstIndex = (int)Math.Floor(progress);
        var offset = (int)Math.Round((progress - firstIndex) * pitch);
        var visibleCards = (width / pitch) + 4;

        for (var slot = -1; slot < visibleCards; slot++)
        {
            var cardIndex = WrapIndex(firstIndex + slot, coverCards.Count);
            var card = coverCards[cardIndex];
            var x = -offset + slot * pitch;
            if (x > width + pitch || x + cardSize < -pitch)
            {
                continue;
            }

            var shadow = new SDL.SDL_Rect { x = x + 8, y = stripTop + 8, w = cardSize, h = cardSize };
            FillRect(shadow, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 120 });
            var coverRect = new SDL.SDL_Rect { x = x, y = stripTop, w = cardSize, h = cardSize };
            DrawCoverArt(card.CoverPath, coverRect);
            DrawCenteredText(_smallFont, TrimForDisplay(card.Label, 20), x + cardSize / 2, stripTop + cardSize + 14, White());
        }

        DrawCenteredText(_smallFont, "Jukebox scan: one record every 10 ms", width / 2, strip.y + strip.h - 28, AccentGold());
    }

    private void RenderMainMenu(int width, int height)
    {
        var items = new[]
        {
            "Start Singing",
            "Jukebox",
            "Settings",
            "About",
            "Exit"
        };

        DrawSparkles(width, height, 90, 1d);
        DrawLipsTitle(width / 2, 28);

        var menuTop = Math.Max(168, height / 4);
        var rowHeight = Math.Max(62, Math.Min(82, (height - menuTop - 110) / items.Length));
        var rowWidth = Math.Min(width - 80, Math.Max(420, width * 5 / 8));
        var left = width / 2 - rowWidth / 2;
        for (var index = 0; index < items.Length; index++)
        {
            var selected = index == _mainMenuIndex;
            var y = menuTop + index * rowHeight;
            var pulse = GetPulse(0.9d, index * 0.14d);
            var rect = new SDL.SDL_Rect
            {
                x = selected ? left - 12 : left,
                y = selected ? y - 4 : y,
                w = selected ? rowWidth + 24 : rowWidth,
                h = rowHeight - 12
            };
            FillRect(rect, selected
                ? new SDL.SDL_Color { r = 202, g = 39, b = 75, a = (byte)(222 + 24 * pulse) }
                : new SDL.SDL_Color { r = 9, g = 20, b = 28, a = 206 });
            DrawRect(rect, selected ? AccentGold() : new SDL.SDL_Color { r = 76, g = 94, b = 104, a = 255 });
            DrawGlitterTrim(rect, selected ? 9 : 3);
            DrawCenteredText(_bodyFont, items[index], width / 2, rect.y + rect.h / 2 - 16, White());
        }

        DrawCenteredText(_smallFont, "Up / Down to choose. Enter to sing.", width / 2, height - 96, AccentGold());
    }

    private void RenderPlayerCount(int width, int height)
    {
        DrawHeader("Players", "Choose how many singers are joining the performance.");
        var optionOne = new SDL.SDL_Rect { x = width / 2 - 290, y = 240, w = 240, h = 150 };
        var optionTwo = new SDL.SDL_Rect { x = width / 2 + 50, y = 240, w = 240, h = 150 };
        DrawSelectableCard(optionOne, "1 Player", "Solo spotlight", _playerCountSelection == 1, AccentRed());
        DrawSelectableCard(optionTwo, "2 Players", "Duet showdown", _playerCountSelection == 2, SoftBlue());
        DrawCenteredText(_bodyFont, _playerCountSelection == 2 ? "Two microphones, two score lanes." : "One microphone, full focus.", width / 2, 450, White());
        DrawCenteredText(_smallFont, "Left/Right to change. Enter to continue. Esc to go back.", width / 2, height - 130, SoftBlue());
    }

    private void RenderPlayerSetup(int width, int height)
    {
        DrawHeader("Player Names", "Type the names that should appear during gameplay.");
        var playerOneRect = new SDL.SDL_Rect { x = width / 2 - 320, y = 240, w = 640, h = 72 };
        DrawInputBox(playerOneRect, "Player 1", _playerOneName, _playerSetupFieldIndex == 0, AccentRed());

        if (_playerProfileService.PlayerCount == 2)
        {
            var playerTwoRect = new SDL.SDL_Rect { x = width / 2 - 320, y = 340, w = 640, h = 72 };
            DrawInputBox(playerTwoRect, "Player 2", _playerTwoName, _playerSetupFieldIndex == 1, SoftBlue());
        }

        DrawCenteredText(_smallFont, "Type, Tab to switch fields, Enter to continue, Esc to go back.", width / 2, height - 130, SoftBlue());
    }

    private void RenderSongBrowse(int width, int height)
    {
        var songs = GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter);
        DrawHeader("Browse Songs", $"{songs.Count} songs ready in memory for singing.");
        var leftMargin = 0;
        var rightMargin = 0;
        var gap = 14;
        var listWidth = Math.Max(420, (width - leftMargin - rightMargin - gap) * 58 / 100);
        var detailWidth = width - leftMargin - rightMargin - gap - listWidth;
        DrawSearchBox(_songBrowseSearch, leftMargin, 122, width - leftMargin - rightMargin, "Filter by title or artist");
        DrawSongLibraryControls(leftMargin, 176, width - leftMargin - rightMargin, _songBrowseSortMode, _songBrowseTypeFilter);
        DrawSongList(songs, _songBrowseIndex, _songBrowseScrollOffset, 230, listWidth, leftMargin, height - 312);

        var selectedSong = GetSelectedSong(songs, _songBrowseIndex);
        RenderSongDetailPanel(selectedSong, leftMargin + listWidth + gap, 230, detailWidth, height - 312, true);
        DrawCenteredText(_smallFont, "Type to search. Click or use Up/Down to choose. Preview follows selection. Enter launches gameplay.", width / 2, height - 130, SoftBlue());
    }

    private void RenderJukebox(int width, int height)
    {
        var songs = GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter);
        DrawHeader("Jukebox", $"{songs.Count} songs in the queue. Play previews from memory.");
        var leftMargin = 0;
        var rightMargin = 0;
        var gap = 14;
        var listWidth = Math.Max(420, (width - leftMargin - rightMargin - gap) * 56 / 100);
        var sideWidth = width - leftMargin - rightMargin - gap - listWidth;
        DrawSearchBox(_jukeboxSearch, leftMargin, 122, width - leftMargin - rightMargin, "Filter the jukebox library");
        DrawSongLibraryControls(leftMargin, 176, width - leftMargin - rightMargin, _jukeboxSortMode, _jukeboxTypeFilter);
        DrawSongList(songs, _jukeboxIndex, _jukeboxScrollOffset, 230, listWidth, leftMargin, height - 312);

        var selectedSong = GetSelectedSong(songs, _jukeboxIndex);
        RenderSongDetailPanel(selectedSong, leftMargin + listWidth + gap, 230, sideWidth, 230, false);

        var playbackPanel = new SDL.SDL_Rect { x = leftMargin + listWidth + gap, y = 478, w = sideWidth, h = 170 };
        FillRect(playbackPanel, new SDL.SDL_Color { r = 12, g = 24, b = 31, a = 220 });
        DrawRect(playbackPanel, AccentGold());
        DrawText(_bodyFont, _jukeboxPlaybackState.IsPlaying ? "Now Playing" : "Ready", playbackPanel.x + 22, playbackPanel.y + 18, White());
        DrawText(_smallFont, $"Current: {FallbackText(_jukeboxPlaybackState.CurrentLyric, "...")}", playbackPanel.x + 22, playbackPanel.y + 58, AccentRed());
        DrawText(_smallFont, $"Next: {FallbackText(_jukeboxPlaybackState.NextLyric, "No upcoming lyric")}", playbackPanel.x + 22, playbackPanel.y + 88, SoftBlue());
        DrawProgressBar(playbackPanel.x + 22, playbackPanel.y + 126, playbackPanel.w - 44, 18, _jukeboxPlaybackState.Progress);
        DrawCenteredText(_smallFont, "Type to search. Click or use Up/Down to choose. Enter, click, or Space toggles the full jukebox preview.", width / 2, height - 130, SoftBlue());
    }

    private void RenderSettings(int width, int height)
    {
        DrawHeader("Settings", "Display, audio, and song library preferences.");

        var panel = new SDL.SDL_Rect { x = 0, y = 112, w = width, h = height - 168 };
        FillRect(panel, new SDL.SDL_Color { r = 10, g = 20, b = 28, a = 168 });
        DrawRect(panel, AccentGold());
        DrawSettingsRows(panel);
        var (_, visibleRows) = GetSettingsRowLayout(panel);
        var lastRow = Math.Min(SettingsRowCount, _settingsScrollOffset + visibleRows);
        DrawCenteredText(_smallFont, $"Rows {_settingsScrollOffset + 1}-{lastRow} of {SettingsRowCount}  |  Scroll or Up/Down to navigate. Left/Right to adjust. Enter to activate.", width / 2, height - 90, SoftBlue());
    }

    private void RenderCalibration(int width, int height)
    {
        DrawHeader("Chart Calibration", "Tap Space right on the beep until the recommended delay feels stable.");

        var panel = new SDL.SDL_Rect { x = 0, y = 112, w = width, h = height - 168 };
        FillRect(panel, new SDL.SDL_Color { r = 10, g = 20, b = 28, a = 168 });
        DrawRect(panel, AccentGold());

        if (_chartCalibrationSession is null)
        {
            DrawCenteredText(_bodyFont, "Calibration audio could not start.", width / 2, height / 2 - 20, White());
            DrawCenteredText(_smallFont, "Press Esc to return to Settings.", width / 2, height / 2 + 28, SoftBlue());
            return;
        }

        var pulseStrength = _chartCalibrationSession.PulseStrength;
        var pulsePanel = new SDL.SDL_Rect
        {
            x = panel.x + panel.w / 2 - 210,
            y = panel.y + 78,
            w = 420,
            h = 180
        };
        var pulseColor = new SDL.SDL_Color
        {
            r = (byte)(74 + 110 * pulseStrength),
            g = (byte)(36 + 90 * pulseStrength),
            b = (byte)(44 + 35 * pulseStrength),
            a = 235
        };
        FillRect(pulsePanel, pulseColor);
        DrawRect(pulsePanel, AccentGold());
        DrawCenteredText(_bodyFont, "SPACE", width / 2, pulsePanel.y + 48, White());
        DrawCenteredText(_smallFont, "Tap as the panel flashes and the beep hits.", width / 2, pulsePanel.y + 104, White());

        var summaryY = pulsePanel.y + pulsePanel.h + 34;
        var averageTapOffset = _chartCalibrationSession.AverageTapOffsetMilliseconds;
        var recommendedOffset = _chartCalibrationSession.RecommendedChartOffsetMilliseconds;
        DrawCenteredText(_bodyFont, $"Current Chart Delay: {_settingsService.ChartOffsetMilliseconds:+0;-0;0} ms", width / 2, summaryY, White());
        DrawCenteredText(_bodyFont, $"Captured Taps: {_chartCalibrationSession.SampleCount}", width / 2, summaryY + 40, AccentGold());
        DrawCenteredText(_smallFont, $"Average Tap Offset: {FormatSignedMilliseconds(averageTapOffset)}", width / 2, summaryY + 80, SoftBlue());
        DrawCenteredText(_smallFont, $"Recommended Chart Delay: {FormatSignedMilliseconds(recommendedOffset)}", width / 2, summaryY + 112, recommendedOffset is null ? White() : AccentRed());
        DrawCenteredText(_smallFont, $"Next beep in {Math.Max(0, (int)Math.Round(_chartCalibrationSession.TimeToNextBeat.TotalMilliseconds))} ms", width / 2, summaryY + 144, White());

        var recentTaps = _chartCalibrationSession.TapOffsetsMilliseconds.TakeLast(6).Select(static sample => $"{sample:+0;-0;0}").ToArray();
        if (recentTaps.Length > 0)
        {
            DrawCenteredText(_smallFont, $"Recent taps: {string.Join("  ", recentTaps)}", width / 2, summaryY + 184, SoftBlue());
        }

        var footerText = recommendedOffset is null
            ? "Keep tapping. Need at least 6 clean hits before Enter can apply the recommendation."
            : "Enter applies the recommendation. R restarts the calibration. Esc returns to Settings.";
        DrawCenteredText(_smallFont, footerText, width / 2, height - 130, SoftBlue());
    }

    private void RenderDemucsBatch(int width, int height)
    {
        DrawHeader("Demucs Batch", "Generating accompaniment stems for songs that still need them.");

        var panel = new SDL.SDL_Rect { x = 0, y = 112, w = width, h = height - 168 };
        FillRect(panel, new SDL.SDL_Color { r = 10, g = 20, b = 28, a = 168 });
        DrawRect(panel, AccentGold());

        DemucsBatchProgress progress;
        string[] logLines;
        lock (_demucsLock)
        {
            progress = _demucsProgress;
            logLines = _demucsLogLines.ToArray();
        }

        DrawText(_bodyFont, $"Current Song: {FallbackText(progress.CurrentSong, "Waiting")}", panel.x + 24, panel.y + 28, White());
        DrawText(_smallFont, progress.StatusMessage, panel.x + 24, panel.y + 74, SoftBlue());
        DrawProgressBar(panel.x + 24, panel.y + 122, panel.w - 48, 28, progress.PercentComplete);
        DrawText(_bodyFont, $"{progress.ProcessedSongs}/{Math.Max(progress.TotalSongs, progress.ProcessedSongs)} complete", panel.x + 24, panel.y + 172, AccentGold());
        DrawText(_smallFont, $"Succeeded: {progress.SucceededSongs}", panel.x + 24, panel.y + 216, White());
        DrawText(_smallFont, $"Failed: {progress.FailedSongs}", panel.x + 220, panel.y + 216, progress.FailedSongs > 0 ? AccentRed() : SoftBlue());

        var outputBox = new SDL.SDL_Rect { x = panel.x + 24, y = panel.y + 266, w = panel.w - 48, h = panel.h - 350 };
        FillRect(outputBox, new SDL.SDL_Color { r = 12, g = 22, b = 30, a = 205 });
        DrawRect(outputBox, new SDL.SDL_Color { r = 56, g = 78, b = 92, a = 255 });
        var helpText = progress.IsCompleted
            ? "Demucs output is written back into each song folder under a demucs subfolder. Press Enter or Esc to return to Settings."
            : "Songs that already contain demucs/no_vocals.* are skipped automatically. Press Esc to cancel the batch.";
        DrawWrappedText(helpText, outputBox.x + 18, outputBox.y + 18, outputBox.w - 36, White());

        var logBox = new SDL.SDL_Rect { x = outputBox.x + 14, y = outputBox.y + 86, w = outputBox.w - 28, h = outputBox.h - 104 };
        FillRect(logBox, new SDL.SDL_Color { r = 5, g = 12, b = 18, a = 220 });
        DrawRect(logBox, new SDL.SDL_Color { r = 70, g = 90, b = 104, a = 255 });
        DrawText(_smallFont, "Demucs Console", logBox.x + 14, logBox.y + 10, AccentGold());
        DrawLogLines(logLines, logBox.x + 14, logBox.y + 42, logBox.w - 28, logBox.h - 56);
    }

    private void RenderAbout(int width, int height)
    {
        DrawHeader("About", "SDL shell with an event-driven karaoke core.");
        var panel = new SDL.SDL_Rect { x = 0, y = 112, w = width, h = height - 168 };
        FillRect(panel, new SDL.SDL_Color { r = 10, g = 20, b = 28, a = 168 });
        DrawRect(panel, AccentGold());
        DrawWrappedText(
            "This build uses UltraStar song files, a memory-backed library loader, SDL-driven menus, and an FFmpeg gameplay backend that keeps the karaoke direction moving toward a full Lips-style experience.",
            panel.x + 26,
            176,
            panel.w - 52,
            White());
        DrawWrappedText(
            "Current milestone: startup loading, menu navigation, player setup, song browsing, settings, jukebox preview, and gameplay all run through the SDL shell.",
            panel.x + 26,
            308,
            panel.w - 52,
            AccentGold());
        DrawCenteredText(_smallFont, "Press Enter or Esc to return to the main menu.", width / 2, height - 130, SoftBlue());
    }

    private void RenderGameplayHoldingScreen(int width, int height)
    {
        DrawHeader("Gameplay", "The SDL gameplay renderer is running in its own stage window.");
        DrawCenteredText(_bodyFont, "Gameplay window launched.", width / 2, 260, White());
        DrawCenteredText(_bodyFont, "This shell will return when the gameplay session exits.", width / 2, 310, AccentGold());
        DrawCenteredText(_smallFont, "The SDL shell is hidden while gameplay is active.", width / 2, height - 130, SoftBlue());
    }

    private void RenderFooter(int width, int height)
    {
        var footer = new SDL.SDL_Rect { x = 0, y = height - 56, w = width, h = 56 };
        FillRect(footer, new SDL.SDL_Color { r = 0, g = 0, b = 0, a = 130 });
        DrawText(_smallFont, _statusMessage, 24, height - 38, White());
    }

    private void HandleEscape()
    {
        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.Start:
            case AppScreen.MainMenu:
                _running = false;
                break;
            case AppScreen.PlayerCount:
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
            case AppScreen.PlayerSetup:
                _navigationService.Navigate(AppScreen.PlayerCount);
                break;
            case AppScreen.SongBrowse:
                _navigationService.Navigate(AppScreen.PlayerSetup);
                break;
            case AppScreen.Calibration:
                _navigationService.Navigate(AppScreen.Settings);
                break;
            case AppScreen.Settings:
            case AppScreen.DemucsBatch:
            case AppScreen.Jukebox:
            case AppScreen.About:
                if (_navigationService.CurrentScreen == AppScreen.Jukebox)
                {
                    _jukeboxService.StopPlayback();
                }
                else if (_navigationService.CurrentScreen == AppScreen.DemucsBatch)
                {
                    CancelDemucsBatch();
                    _navigationService.Navigate(AppScreen.Settings);
                    _statusMessage = "Demucs batch closed.";
                    break;
                }
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
            case AppScreen.Gameplay:
                if (!_gameplayRunner.IsAwaitingResultsAcknowledgement)
                {
                    _gameplayRunner.Stop();
                    _navigationService.Navigate(AppScreen.MainMenu);
                }
                break;
        }
    }

    private void HandleBackspace()
    {
        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.PlayerSetup:
                EditActiveName(RemoveLastCharacter);
                break;
            case AppScreen.SongBrowse:
                _songBrowseSearch = RemoveLastCharacter(_songBrowseSearch);
                ClampSongSelection(ref _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count);
                EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, isJukebox: false);
                SyncSongBrowseSelection();
                break;
            case AppScreen.Jukebox:
                _jukeboxSearch = RemoveLastCharacter(_jukeboxSearch);
                ClampSongSelection(ref _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count);
                EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, isJukebox: true);
                SyncJukeboxSelection();
                break;
        }
    }

    private void HandleTab()
    {
        if (_navigationService.CurrentScreen != AppScreen.PlayerSetup || _playerProfileService.PlayerCount != 2)
        {
            return;
        }

        _playerSetupFieldIndex = (_playerSetupFieldIndex + 1) % 2;
    }

    private void MoveSelection(int delta)
    {
        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.MainMenu:
                _mainMenuIndex = WrapIndex(_mainMenuIndex + delta, MainMenuItemCount);
                break;
            case AppScreen.PlayerCount:
                _playerCountSelection = _playerCountSelection == 1 ? 2 : 1;
                break;
            case AppScreen.SongBrowse:
                {
                    var songs = GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter);
                    _songBrowseIndex = ClampIndex(_songBrowseIndex + delta, songs.Count);
                    EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, songs.Count, isJukebox: false);
                }
                SyncSongBrowseSelection();
                break;
            case AppScreen.Jukebox:
                {
                    var songs = GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter);
                    _jukeboxIndex = ClampIndex(_jukeboxIndex + delta, songs.Count);
                    EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, songs.Count, isJukebox: true);
                }
                SyncJukeboxSelection();
                break;
            case AppScreen.Settings:
                _settingsIndex = WrapIndex(_settingsIndex + delta, SettingsRowCount);
                EnsureSettingsSelectionVisible();
                break;
            case AppScreen.PlayerSetup:
                if (_playerProfileService.PlayerCount == 2)
                {
                    _playerSetupFieldIndex = WrapIndex(_playerSetupFieldIndex + delta, 2);
                }
                break;
        }
    }

    private void HandleHorizontalAdjust(int delta)
    {
        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.PlayerCount:
                _playerCountSelection = _playerCountSelection == 1 ? 2 : 1;
                break;
            case AppScreen.Settings:
                AdjustSetting(delta);
                break;
        }
    }

    private void ActivateSelection()
    {
        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.Start:
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
            case AppScreen.MainMenu:
                ActivateMainMenu();
                break;
            case AppScreen.PlayerCount:
                _playerProfileService.SetPlayerCount(_playerCountSelection);
                _navigationService.Navigate(AppScreen.PlayerSetup);
                break;
            case AppScreen.PlayerSetup:
                SavePlayersAndContinue();
                break;
            case AppScreen.SongBrowse:
                LaunchSelectedSong();
                break;
            case AppScreen.Jukebox:
                ToggleJukeboxPlayback();
                break;
            case AppScreen.Settings:
                ActivateSettingsRow();
                break;
            case AppScreen.Calibration:
                ApplyChartCalibrationResult();
                break;
            case AppScreen.About:
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
            case AppScreen.DemucsBatch:
                if (_demucsProgress.IsCompleted)
                {
                    _navigationService.Navigate(AppScreen.Settings);
                }
                break;
        }
    }

    private void HandleTextInput(SDL.SDL_TextInputEvent textEvent)
    {
        if (!_textInputEnabled)
        {
            return;
        }

        var value = ExtractText(textEvent);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.PlayerSetup:
                EditActiveName(current => current + value);
                break;
            case AppScreen.SongBrowse:
                _songBrowseSearch += value;
                ClampSongSelection(ref _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count);
                EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, isJukebox: false);
                SyncSongBrowseSelection();
                break;
            case AppScreen.Jukebox:
                _jukeboxSearch += value;
                ClampSongSelection(ref _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count);
                EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, isJukebox: true);
                SyncJukeboxSelection();
                break;
        }
    }

    private void HandleMouseMove(int x, int y)
    {
        if (_isLoading)
        {
            return;
        }

        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.MainMenu:
                if (TryGetMainMenuIndexAt(x, y, out var mainMenuIndex))
                {
                    _mainMenuIndex = mainMenuIndex;
                }
                break;
            case AppScreen.PlayerCount:
                if (TryGetPlayerCountOptionAt(x, y, out var playerCount))
                {
                    _playerCountSelection = playerCount;
                }
                break;
            case AppScreen.PlayerSetup:
                if (TryGetPlayerSetupFieldAt(x, y, out var fieldIndex))
                {
                    _playerSetupFieldIndex = fieldIndex;
                }
                break;
            case AppScreen.SongBrowse:
                if (TryGetSongRowIndexAt(x, y, isJukebox: false, out var songBrowseIndex))
                {
                    _songBrowseIndex = songBrowseIndex;
                    EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, isJukebox: false);
                    SyncSongBrowseSelection();
                }
                break;
            case AppScreen.Jukebox:
                if (TryGetSongRowIndexAt(x, y, isJukebox: true, out var jukeboxIndex))
                {
                    _jukeboxIndex = jukeboxIndex;
                    EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, isJukebox: true);
                    SyncJukeboxSelection();
                }
                break;
            case AppScreen.Settings:
                if (TryGetSettingsRowIndexAt(x, y, out var settingsRowIndex))
                {
                    _settingsIndex = settingsRowIndex;
                }
                break;
        }
    }

    private void HandleMouseDown(int x, int y)
    {
        if (_isLoading)
        {
            return;
        }

        if (_navigationService.CurrentScreen == AppScreen.Gameplay)
        {
            if (_gameplayRunner.IsAwaitingResultsAcknowledgement)
            {
                _gameplayRunner.TryAcknowledgeResults();
            }

            return;
        }

        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.Start:
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
            case AppScreen.MainMenu:
                if (TryGetMainMenuIndexAt(x, y, out var mainMenuIndex))
                {
                    _mainMenuIndex = mainMenuIndex;
                    ActivateMainMenu();
                }
                break;
            case AppScreen.PlayerCount:
                if (TryGetPlayerCountOptionAt(x, y, out var playerCount))
                {
                    _playerCountSelection = playerCount;
                    _playerProfileService.SetPlayerCount(_playerCountSelection);
                    _navigationService.Navigate(AppScreen.PlayerSetup);
                }
                break;
            case AppScreen.PlayerSetup:
                if (TryGetPlayerSetupFieldAt(x, y, out var fieldIndex))
                {
                    _playerSetupFieldIndex = fieldIndex;
                }
                break;
            case AppScreen.SongBrowse:
                HandleSongLibraryMouseDown(x, y, isJukebox: false);
                break;
            case AppScreen.Jukebox:
                HandleSongLibraryMouseDown(x, y, isJukebox: true);
                break;
            case AppScreen.Settings:
                HandleSettingsMouseDown(x, y);
                break;
            case AppScreen.About:
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
            case AppScreen.DemucsBatch:
                if (_demucsProgress.IsCompleted)
                {
                    _navigationService.Navigate(AppScreen.Settings);
                }
                break;
        }
    }

    private void HandleMouseWheel(int deltaY)
    {
        if (_isLoading || deltaY == 0)
        {
            return;
        }

        switch (_navigationService.CurrentScreen)
        {
            case AppScreen.SongBrowse:
                ScrollSongList(ref _songBrowseScrollOffset, ref _songBrowseIndex, _songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter, -deltaY, isJukebox: false);
                SyncSongBrowseSelection();
                break;
            case AppScreen.Jukebox:
                ScrollSongList(ref _jukeboxScrollOffset, ref _jukeboxIndex, _jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter, -deltaY, isJukebox: true);
                SyncJukeboxSelection();
                break;
            case AppScreen.Settings:
                ScrollSettings(-deltaY);
                break;
        }
    }

    private void ActivateMainMenu()
    {
        switch (_mainMenuIndex)
        {
            case 0:
                _jukeboxService.StopMenuMusic();
                _playerCountSelection = _playerProfileService.PlayerCount;
                _navigationService.Navigate(AppScreen.PlayerCount);
                break;
            case 1:
                SyncJukeboxSelection();
                _navigationService.Navigate(AppScreen.Jukebox);
                break;
            case 2:
                _navigationService.Navigate(AppScreen.Settings);
                break;
            case 3:
                _navigationService.Navigate(AppScreen.About);
                break;
            case 4:
                _running = false;
                break;
        }
    }

    private void SavePlayersAndContinue()
    {
        if (string.IsNullOrWhiteSpace(_playerOneName) ||
            (_playerProfileService.PlayerCount == 2 && string.IsNullOrWhiteSpace(_playerTwoName)))
        {
            _statusMessage = "Each active player needs a name before we continue.";
            return;
        }

        _playerProfileService.SaveNames(_playerOneName, _playerProfileService.PlayerCount == 2 ? _playerTwoName : null);
        _statusMessage = $"Players ready: {_playerProfileService.Summary}.";
        _navigationService.Navigate(AppScreen.SongBrowse);
    }

    private void LaunchSelectedSong()
    {
        var songs = GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter);
        var song = GetSelectedSong(songs, _songBrowseIndex);
        if (song is null)
        {
            _statusMessage = "Choose a song before launching gameplay.";
            return;
        }

        LaunchSong(song);
    }

    private bool TryLaunchFirstSongForVideoDebug()
    {
        var firstSong = _songMemoryStore.CurrentLibrary.Songs.FirstOrDefault();
        if (firstSong is null)
        {
            _statusMessage = "Video debug boot could not start because no songs were loaded.";
            _navigationService.Navigate(AppScreen.Start);
            return false;
        }

        _playerProfileService.SetPlayerCount(1);
        _playerProfileService.SaveNames(_playerOneName, null);
        _statusMessage = $"Fast boot: launching '{firstSong.Title}' directly into gameplay for video testing.";
        LaunchSong(firstSong);
        return true;
    }

    private void LaunchSong(Song song)
    {
        if (!SdlFfmpegRuntimeState.IsReady)
        {
            _statusMessage = SdlFfmpegRuntimeState.InitializationError ?? "SDL + FFmpeg runtime is not ready.";
            DiagnosticConsole.Warn(_statusMessage);
            return;
        }

        _jukeboxService.StopPreview();
        _jukeboxService.StopMenuMusic();
        _performanceSessionService.SelectSong(song);
        _jukeboxService.SelectSong(song);

        _gameplayRunner.StartEmbedded(_renderer, new GameplayLaunchContext
        {
            Song = song,
            PlayerOneName = string.IsNullOrWhiteSpace(_playerProfileService.PlayerOneName) ? "PLAYER 1" : _playerProfileService.PlayerOneName.ToUpperInvariant(),
            PlayerTwoName = string.IsNullOrWhiteSpace(_playerProfileService.PlayerTwoName) ? "PLAYER 2" : _playerProfileService.PlayerTwoName.ToUpperInvariant(),
            ShowPlayerTwo = _playerProfileService.PlayerCount == 2,
            PlayerOneMicrophoneIndex = _settingsService.PlayerOneMicrophoneIndex,
            PlayerTwoMicrophoneIndex = _settingsService.PlayerTwoMicrophoneIndex,
            PlayerOneMicrophoneVolume = _settingsService.PlayerOneMicrophoneVolume,
            PlayerTwoMicrophoneVolume = _settingsService.PlayerTwoMicrophoneVolume,
            MasterVolume = _settingsService.MasterVolume,
            VoicesVolume = _settingsService.VoicesVolume,
            PlaybackVolume = _settingsService.PlaybackVolume,
            ChartOffset = TimeSpan.FromMilliseconds(_settingsService.ChartOffsetMilliseconds),
            ChartOffsetProvider = () => TimeSpan.FromMilliseconds(_settingsService.ChartOffsetMilliseconds),
            ShowSyncDebugOverlay = true
        });
        _navigationService.Navigate(AppScreen.Gameplay);
    }

    private void ToggleJukeboxPlayback()
    {
        var songs = GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter);
        var song = GetSelectedSong(songs, _jukeboxIndex);
        if (song is null)
        {
            _statusMessage = "Choose a song in the jukebox first.";
            return;
        }

        _jukeboxService.SelectSong(song);
        if (_jukeboxPlaybackState.IsPlaying)
        {
            _jukeboxService.StopPlayback();
            _statusMessage = "Jukebox playback stopped.";
            return;
        }

        _ = _jukeboxService.WatchSelectedSongAsync();
    }

    private void ActivateSettingsRow()
    {
        switch (_settingsIndex)
        {
            case 1:
                _settingsService.UpdateFullscreen(!_settingsService.IsFullscreen);
                break;
            case 2:
                _settingsService.UpdateVSync(!_settingsService.IsVSyncEnabled);
                break;
            case 11:
                BeginChartCalibration();
                break;
            case 12:
                BeginLoadingSongs("Reloading songs", AppScreen.Settings, reload: true);
                break;
            case 13:
                BeginDemucsBatch();
                break;
            case 14:
                OpenDataFolder(_songsRoot, "Songs");
                break;
            case 15:
                OpenDataFolder(_appPaths.PreferencesRoot, "Preferences");
                break;
            case 16:
                _navigationService.Navigate(AppScreen.MainMenu);
                break;
        }
    }

    private void OpenDataFolder(string path, string label)
    {
        try
        {
            AppPaths.OpenFolder(path);
            _statusMessage = $"{label} folder: {path}";
        }
        catch (Exception exception)
        {
            _statusMessage = $"Couldn't open the {label.ToLowerInvariant()} folder. Check the console for details.";
            DiagnosticConsole.Warn($"Couldn't open '{path}': {exception.Message}");
        }
    }

    private void AdjustSetting(int delta)
    {
        switch (_settingsIndex)
        {
            case 0:
                var resolutionIndex = _settingsService.ResolutionOptions
                    .Select((option, index) => new { option, index })
                    .FirstOrDefault(item => item.option.Width == _settingsService.SelectedResolution.Width && item.option.Height == _settingsService.SelectedResolution.Height)?.index ?? 0;
                resolutionIndex = WrapIndex(resolutionIndex + delta, _settingsService.ResolutionOptions.Count);
                _settingsService.UpdateResolution(_settingsService.ResolutionOptions[resolutionIndex]);
                break;
            case 1:
                _settingsService.UpdateFullscreen(!_settingsService.IsFullscreen);
                break;
            case 2:
                _settingsService.UpdateVSync(!_settingsService.IsVSyncEnabled);
                break;
            case 3:
                _settingsService.UpdateMasterVolume(ClampVolume(_settingsService.MasterVolume + delta * 5));
                break;
            case 4:
                _settingsService.UpdateVoicesVolume(ClampVolume(_settingsService.VoicesVolume + delta * 5));
                break;
            case 5:
                _settingsService.UpdatePlaybackVolume(ClampVolume(_settingsService.PlaybackVolume + delta * 5));
                break;
            case 6:
                AdjustMicrophoneDevice(delta, isPlayerOne: true);
                break;
            case 7:
                _settingsService.UpdatePlayerOneMicrophoneVolume(ClampMicrophoneVolume(_settingsService.PlayerOneMicrophoneVolume + delta * 5));
                _playerOneMicMonitor?.UpdateGain(_settingsService.PlayerOneMicrophoneVolume);
                break;
            case 8:
                AdjustMicrophoneDevice(delta, isPlayerOne: false);
                break;
            case 9:
                _settingsService.UpdatePlayerTwoMicrophoneVolume(ClampMicrophoneVolume(_settingsService.PlayerTwoMicrophoneVolume + delta * 5));
                _playerTwoMicMonitor?.UpdateGain(_settingsService.PlayerTwoMicrophoneVolume);
                break;
            case 10:
                _settingsService.UpdateChartOffsetMilliseconds(_settingsService.ChartOffsetMilliseconds + delta * 10);
                break;
        }
    }

    private void OnScreenChanged(AppScreen screen)
    {
        SetTextInputEnabled(screen is AppScreen.PlayerSetup or AppScreen.SongBrowse or AppScreen.Jukebox);

        switch (screen)
        {
            case AppScreen.PlayerCount:
                _playerCountSelection = _playerProfileService.PlayerCount;
                break;
            case AppScreen.PlayerSetup:
                _playerOneName = string.IsNullOrWhiteSpace(_playerProfileService.PlayerOneName) ? _playerOneName : _playerProfileService.PlayerOneName;
                _playerTwoName = string.IsNullOrWhiteSpace(_playerProfileService.PlayerTwoName) ? _playerTwoName : _playerProfileService.PlayerTwoName;
                _playerSetupFieldIndex = 0;
                break;
            case AppScreen.SongBrowse:
                ClampSongSelection(ref _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count);
                EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, isJukebox: false);
                SyncSongBrowseSelection();
                break;
            case AppScreen.Jukebox:
                ClampSongSelection(ref _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count);
                EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, isJukebox: true);
                SyncJukeboxSelection();
                break;
            case AppScreen.Settings:
                EnsureSettingsSelectionVisible();
                RefreshSettingsMicrophoneMonitors();
                break;
            case AppScreen.Calibration:
                _statusMessage = "Tap Space on each beep. Enter applies the recommendation when enough samples are captured.";
                break;
            case AppScreen.MainMenu:
                _jukeboxService.StopPlayback();
                _jukeboxService.StopPreview();
                StopSettingsMicrophoneMonitors();
                break;
        }

        _jukeboxService.SetPreviewEnabled(screen is AppScreen.SongBrowse or AppScreen.Jukebox);

        if (screen is not AppScreen.Settings)
        {
            StopSettingsMicrophoneMonitors();
        }

        if (screen is not AppScreen.Calibration)
        {
            StopChartCalibration();
        }
    }

    private void BeginLoadingSongs(string statusText, AppScreen postLoadScreen, bool reload)
    {
        _jukeboxService.StopMenuMusic();
        _postLoadScreen = postLoadScreen;
        _loadingException = null;
        _loadingDelayStarted = false;
        _isLoading = true;
        _loadingProgress = new SongPreloadProgress(0, 0, "Scanning library", statusText);
        _loadingCarouselStartTimestamp = Stopwatch.GetTimestamp();
        PrimeLoadingCoverCarousel();
        _statusMessage = statusText;

        IProgress<SongPreloadProgress> progress = new Progress<SongPreloadProgress>(progressValue =>
        {
            lock (_loadingLock)
            {
                _loadingProgress = progressValue;
                AddLoadingCoverCard(progressValue.CurrentCoverPath, progressValue.CurrentSongName);
            }
        });

        _loadingTask = Task.Run(async () =>
        {
            try
            {
                _songMigrationWarning = null;
                try
                {
                    _appPaths.MigrateLegacySongs(AppContext.BaseDirectory, file =>
                        progress.Report(new SongPreloadProgress(0, 0, "Migrating song library", $"Copying {file}...")));
                }
                catch (Exception exception)
                {
                    _songMigrationWarning = "Legacy song migration incomplete. Check the console; Reload Songs will retry.";
                    DiagnosticConsole.Warn($"Legacy song migration failed: {exception.Message}");
                }

                if (reload)
                {
                    await _songMemoryStore.ReloadAsync(progress);
                }
                else
                {
                    await _songMemoryStore.InitializeAsync(progress);
                }
            }
            catch (Exception exception)
            {
                _loadingException = exception;
                DiagnosticConsole.Error("Song loading failed.", exception);
            }
        });
    }

    private void PrimeLoadingCoverCarousel()
    {
        lock (_loadingLock)
        {
            _loadingCoverCards.Clear();
            foreach (var songFile in EnumerateSongFilesForLoadingCarousel())
            {
                var coverPath = ResolveCoverPathFromSongFile(songFile);
                if (!string.IsNullOrWhiteSpace(coverPath))
                {
                    AddLoadingCoverCard(coverPath, Path.GetFileNameWithoutExtension(songFile));
                }
            }
        }
    }

    private IEnumerable<string> EnumerateSongFilesForLoadingCarousel()
    {
        if (!Directory.Exists(_songsRoot))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory.EnumerateFiles(_songsRoot, "*.txt", SearchOption.AllDirectories)
                .Where(static path => !path.EndsWith("README.txt", StringComparison.OrdinalIgnoreCase))
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private void AddLoadingCoverCard(string? coverPath, string label)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return;
        }

        var normalizedPath = Path.GetFullPath(coverPath);
        if (_loadingCoverCards.Any(card => string.Equals(card.CoverPath, normalizedPath, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _loadingCoverCards.Add(new LoadingCoverCard(normalizedPath, string.IsNullOrWhiteSpace(label) ? Path.GetFileNameWithoutExtension(normalizedPath) : label));
    }

    private static string? ResolveCoverPathFromSongFile(string songFile)
    {
        var directory = Path.GetDirectoryName(songFile);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            foreach (var rawLine in File.ReadLines(songFile))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("#COVER:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var coverName = line["#COVER:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(coverName))
                {
                    return Path.GetFullPath(Path.Combine(directory, coverName));
                }
            }
        }
        catch
        {
            return null;
        }

        var defaultCover = Path.Combine(directory, "cover.jpg");
        return File.Exists(defaultCover) ? defaultCover : null;
    }

    private void BeginChartCalibration()
    {
        StopChartCalibration();
        _chartCalibrationSession = ChartCalibrationSession.TryCreate();
        if (_chartCalibrationSession is null)
        {
            _statusMessage = "Chart calibration could not start because the audio device was unavailable.";
            return;
        }

        _navigationService.Navigate(AppScreen.Calibration);
        _statusMessage = "Chart calibration started. Tap Space right on the beep.";
    }

    private void StopChartCalibration()
    {
        _chartCalibrationSession?.Dispose();
        _chartCalibrationSession = null;
    }

    private void RestartChartCalibration()
    {
        if (_chartCalibrationSession is null)
        {
            return;
        }

        _chartCalibrationSession.Reset();
        _statusMessage = "Chart calibration restarted.";
    }

    private void RecordChartCalibrationTap()
    {
        if (_chartCalibrationSession is null)
        {
            return;
        }

        if (!_chartCalibrationSession.TryRegisterTap(out var tapOffsetMilliseconds))
        {
            return;
        }

        var recommendedOffset = _chartCalibrationSession.RecommendedChartOffsetMilliseconds;
        _statusMessage = recommendedOffset is null
            ? $"Captured tap at {tapOffsetMilliseconds:+0;-0;0} ms. Need a few more samples."
            : $"Captured tap at {tapOffsetMilliseconds:+0;-0;0} ms. Recommended chart delay: {recommendedOffset:+0;-0;0} ms.";
    }

    private void ApplyChartCalibrationResult()
    {
        if (_chartCalibrationSession?.RecommendedChartOffsetMilliseconds is not double recommendedOffset)
        {
            _statusMessage = "Keep tapping until calibration has enough clean samples to recommend a chart delay.";
            return;
        }

        _settingsService.UpdateChartOffsetMilliseconds(recommendedOffset);
        _statusMessage = $"Chart delay set to {recommendedOffset:+0;-0;0} ms from calibration.";
        _navigationService.Navigate(AppScreen.Settings);
    }

    private void BeginDemucsBatch()
    {
        if (_demucsTask is { IsCompleted: false })
        {
            _navigationService.Navigate(AppScreen.DemucsBatch);
            _statusMessage = "Demucs is already working through the remaining songs.";
            return;
        }

        _demucsCancellation?.Dispose();
        _demucsCancellation = new CancellationTokenSource();
        lock (_demucsLock)
        {
            _demucsProgress = new DemucsBatchProgress(
                0,
                0,
                0,
                0,
                "Scanning",
                "Preparing the Demucs batch...",
                true,
                false);
            _demucsLogLines.Clear();
            _demucsLogLines.Add("[batch] Preparing the Demucs batch...");
        }

        var progress = new Progress<DemucsBatchProgress>(progressValue =>
        {
            lock (_demucsLock)
            {
                _demucsProgress = progressValue;
                AppendDemucsLogLineLocked(progressValue.CurrentSong, progressValue.StatusMessage);
            }

            _statusMessage = progressValue.StatusMessage;
        });

        _navigationService.Navigate(AppScreen.DemucsBatch);
        _demucsTask = Task.Run(async () =>
        {
            try
            {
                await _demucsBatchService.RunMissingSongsAsync(_songMemoryStore.CurrentLibrary.Songs, progress, _demucsCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                lock (_demucsLock)
                {
                    _demucsProgress = new DemucsBatchProgress(
                        _demucsProgress.TotalSongs,
                        _demucsProgress.ProcessedSongs,
                        _demucsProgress.SucceededSongs,
                        _demucsProgress.FailedSongs,
                        "Canceled",
                        "Demucs batch canceled.",
                        false,
                        true);
                    _demucsLogLines.Add("[batch] Demucs batch canceled.");
                }

                _statusMessage = "Demucs batch canceled.";
            }
            catch (Exception exception)
            {
                DiagnosticConsole.Error("Demucs batch failed.", exception);
                lock (_demucsLock)
                {
                    _demucsProgress = new DemucsBatchProgress(
                        _demucsProgress.TotalSongs,
                        _demucsProgress.ProcessedSongs,
                        _demucsProgress.SucceededSongs,
                        _demucsProgress.FailedSongs,
                        "Error",
                        $"Demucs failed: {exception.Message}",
                        false,
                        true);
                    _demucsLogLines.Add($"[batch] Demucs failed: {exception.Message}");
                }

                _statusMessage = "Demucs batch failed. Check the console for details.";
            }
        });
    }

    private void CancelDemucsBatch()
    {
        if (_demucsTask is { IsCompleted: false })
        {
            _demucsCancellation?.Cancel();
        }
    }

    private void AdjustMicrophoneDevice(int delta, bool isPlayerOne)
    {
        var devices = MicrophoneDeviceCatalog.GetCaptureDevices();
        if (devices.Count == 0)
        {
            return;
        }

        var currentIndex = isPlayerOne
            ? _settingsService.PlayerOneMicrophoneIndex
            : _settingsService.PlayerTwoMicrophoneIndex;

        var currentDeviceListIndex = devices
            .Select((device, index) => new { device, index })
            .FirstOrDefault(entry => entry.device.Index == currentIndex)?.index ?? -1;
        if (currentDeviceListIndex < 0)
        {
            currentDeviceListIndex = 0;
        }

        var nextDevice = devices[WrapIndex(currentDeviceListIndex + delta, devices.Count)];
        if (isPlayerOne)
        {
            _settingsService.UpdatePlayerOneMicrophoneIndex(nextDevice.Index);
        }
        else
        {
            _settingsService.UpdatePlayerTwoMicrophoneIndex(nextDevice.Index);
        }
    }

    private void RefreshSettingsMicrophoneMonitors()
    {
        _playerOneMicMonitor?.Dispose();
        _playerTwoMicMonitor?.Dispose();
        _playerOneMicMonitor = null;
        _playerTwoMicMonitor = null;

        try
        {
            _playerOneMicMonitor = MicrophoneLevelMonitor.TryCreate(_settingsService.PlayerOneMicrophoneIndex, "Player 1", _settingsService.PlayerOneMicrophoneVolume);
            _playerTwoMicMonitor = MicrophoneLevelMonitor.TryCreate(_settingsService.PlayerTwoMicrophoneIndex, "Player 2", _settingsService.PlayerTwoMicrophoneVolume);
        }
        catch (Exception exception)
        {
            DiagnosticConsole.Warn($"Settings microphone monitor refresh failed: {exception.Message}");
        }
    }

    private void StopSettingsMicrophoneMonitors()
    {
        _playerOneMicMonitor?.Dispose();
        _playerTwoMicMonitor?.Dispose();
        _playerOneMicMonitor = null;
        _playerTwoMicMonitor = null;
    }

    private void AppendDemucsLogLineLocked(string currentSong, string message)
    {
        var normalized = string.IsNullOrWhiteSpace(currentSong) || string.Equals(currentSong, "None", StringComparison.OrdinalIgnoreCase)
            ? message.Trim()
            : $"[{currentSong}] {message.Trim()}";

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (_demucsLogLines.Count > 0 && string.Equals(_demucsLogLines[^1], normalized, StringComparison.Ordinal))
        {
            return;
        }

        _demucsLogLines.Add(normalized);
    }

    private void ApplyWindowSettings()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        SDL.SDL_SetWindowSize(_window, _settingsService.SelectedResolution.Width, _settingsService.SelectedResolution.Height);
        SDL.SDL_SetWindowFullscreen(_window, _settingsService.IsFullscreen ? (uint)SDL.SDL_WindowFlags.SDL_WINDOW_FULLSCREEN_DESKTOP : 0);

        if (_renderer != IntPtr.Zero && _rendererUsesVSync != _settingsService.IsVSyncEnabled)
        {
            RecreateRenderer();
        }
    }

    private void RecreateRenderer()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        DestroyCoverTextures();
        ClearTextTextureCache();

        if (_renderer != IntPtr.Zero)
        {
            SDL.SDL_DestroyRenderer(_renderer);
            _renderer = IntPtr.Zero;
        }

        var flags = SDL.SDL_RendererFlags.SDL_RENDERER_ACCELERATED;
        if (_settingsService.IsVSyncEnabled)
        {
            flags |= SDL.SDL_RendererFlags.SDL_RENDERER_PRESENTVSYNC;
        }

        _renderer = SDL.SDL_CreateRenderer(_window, -1, flags);
        if (_renderer == IntPtr.Zero)
        {
            throw new InvalidOperationException("SDL_CreateRenderer failed: " + SDL.SDL_GetError());
        }

        _rendererUsesVSync = _settingsService.IsVSyncEnabled;
        DiagnosticConsole.Info($"SDL renderer recreated. VSync {(_rendererUsesVSync ? "enabled" : "disabled")}.");
    }

    private List<Song> GetFilteredSongs(string search, SongSortMode sortMode, SongTypeFilter typeFilter)
    {
        IEnumerable<Song> songs = _songMemoryStore.CurrentLibrary.Songs;
        songs = typeFilter switch
        {
            SongTypeFilter.Solo => songs.Where(song => !song.IsDuet),
            SongTypeFilter.Duet => songs.Where(song => song.IsDuet),
            _ => songs
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            songs = songs.Where(song =>
                song.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                song.Artist.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        songs = sortMode switch
        {
            SongSortMode.Artist => songs
                .OrderBy(song => song.Artist, StringComparer.OrdinalIgnoreCase)
                .ThenBy(song => song.Title, StringComparer.OrdinalIgnoreCase),
            SongSortMode.Type => songs
                .OrderBy(song => song.IsDuet ? 1 : 0)
                .ThenBy(song => song.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(song => song.Artist, StringComparer.OrdinalIgnoreCase),
            _ => songs
                .OrderBy(song => song.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(song => song.Artist, StringComparer.OrdinalIgnoreCase)
        };

        return songs.ToList();
    }

    private void SyncJukeboxSelection()
    {
        var songs = GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter);
        var song = GetSelectedSong(songs, _jukeboxIndex);
        _jukeboxService.SelectSong(song);
    }

    private void SyncSongBrowseSelection()
    {
        var songs = GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter);
        var song = GetSelectedSong(songs, _songBrowseIndex);
        _jukeboxService.SelectSong(song);
    }

    private void HandleSongLibraryMouseDown(int x, int y, bool isJukebox)
    {
        if (TryGetSongLibrarySortButtonAt(x, y, out var sortMode))
        {
            if (isJukebox)
            {
                _jukeboxSortMode = sortMode;
                ClampSongSelection(ref _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count);
                _jukeboxScrollOffset = 0;
                EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, isJukebox: true);
                SyncJukeboxSelection();
            }
            else
            {
                _songBrowseSortMode = sortMode;
                ClampSongSelection(ref _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count);
                _songBrowseScrollOffset = 0;
                EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, isJukebox: false);
                SyncSongBrowseSelection();
            }

            return;
        }

        if (TryGetSongLibraryFilterButtonAt(x, y, out var typeFilter))
        {
            if (isJukebox)
            {
                _jukeboxTypeFilter = typeFilter;
                ClampSongSelection(ref _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count);
                _jukeboxScrollOffset = 0;
                EnsureSongSelectionVisible(ref _jukeboxScrollOffset, _jukeboxIndex, GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter).Count, isJukebox: true);
                SyncJukeboxSelection();
            }
            else
            {
                _songBrowseTypeFilter = typeFilter;
                ClampSongSelection(ref _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count);
                _songBrowseScrollOffset = 0;
                EnsureSongSelectionVisible(ref _songBrowseScrollOffset, _songBrowseIndex, GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter).Count, isJukebox: false);
                SyncSongBrowseSelection();
            }

            return;
        }

        if (TryGetSongRowIndexAt(x, y, isJukebox, out var rowIndex))
        {
            if (isJukebox)
            {
                _jukeboxIndex = rowIndex;
                SyncJukeboxSelection();
                ToggleJukeboxPlayback();
            }
            else
            {
                _songBrowseIndex = rowIndex;
                SyncSongBrowseSelection();
                LaunchSelectedSong();
            }
        }
    }

    private void HandleSettingsMouseDown(int x, int y)
    {
        if (!TryGetSettingsRowRectAt(x, y, out var rowIndex, out var rowRect))
        {
            return;
        }

        _settingsIndex = rowIndex;

        switch (rowIndex)
        {
            case 0:
            case 6:
            case 8:
                AdjustSetting(x < rowRect.x + rowRect.w / 2 ? -1 : 1);
                break;
            case 1:
            case 2:
            case 11:
            case 12:
            case 13:
            case 14:
            case 15:
            case 16:
                ActivateSelection();
                break;
            case 3:
            case 4:
            case 5:
                SetVolumeFromMouse(rowRect, x, isMicrophone: false);
                break;
            case 7:
            case 9:
                SetVolumeFromMouse(rowRect, x, isMicrophone: true);
                break;
            case 10:
                _settingsService.UpdateChartOffsetMilliseconds((int)Math.Round(((x - rowRect.x) / (double)Math.Max(1, rowRect.w) * 2000d) - 1000d));
                break;
        }
    }

    private void SetVolumeFromMouse(SDL.SDL_Rect rowRect, int mouseX, bool isMicrophone)
    {
        var sliderX = rowRect.x + 330;
        var sliderRightPadding = 110;
        var sliderWidth = Math.Max(160, rowRect.w - (sliderX - rowRect.x) - sliderRightPadding);
        var ratio = Math.Clamp((mouseX - sliderX) / (double)Math.Max(1, sliderWidth), 0d, 1d);
        var value = isMicrophone ? ratio * 200d : ratio * 100d;

        switch (_settingsIndex)
        {
            case 3:
                _settingsService.UpdateMasterVolume(ClampVolume(value));
                break;
            case 4:
                _settingsService.UpdateVoicesVolume(ClampVolume(value));
                break;
            case 5:
                _settingsService.UpdatePlaybackVolume(ClampVolume(value));
                break;
            case 7:
                _settingsService.UpdatePlayerOneMicrophoneVolume(ClampMicrophoneVolume(value));
                _playerOneMicMonitor?.UpdateGain(_settingsService.PlayerOneMicrophoneVolume);
                break;
            case 9:
                _settingsService.UpdatePlayerTwoMicrophoneVolume(ClampMicrophoneVolume(value));
                _playerTwoMicMonitor?.UpdateGain(_settingsService.PlayerTwoMicrophoneVolume);
                break;
        }
    }

    private bool TryGetMainMenuIndexAt(int x, int y, out int index)
    {
        GetWindowSize(out var width, out var height);
        var menuTop = Math.Max(168, height / 4);
        var rowHeight = Math.Max(62, Math.Min(82, (height - menuTop - 110) / MainMenuItemCount));
        var rowWidth = Math.Min(width - 80, Math.Max(420, width * 5 / 8));
        var left = width / 2 - rowWidth / 2;
        index = -1;
        for (var itemIndex = 0; itemIndex < MainMenuItemCount; itemIndex++)
        {
            var rect = new SDL.SDL_Rect { x = left - 12, y = menuTop + itemIndex * rowHeight - 4, w = rowWidth + 24, h = rowHeight - 4 };
            if (Contains(rect, x, y))
            {
                index = itemIndex;
                return true;
            }
        }

        return false;
    }

    private bool TryGetPlayerCountOptionAt(int x, int y, out int playerCount)
    {
        GetWindowSize(out var width, out _);
        var optionOne = new SDL.SDL_Rect { x = width / 2 - 290, y = 240, w = 240, h = 150 };
        var optionTwo = new SDL.SDL_Rect { x = width / 2 + 50, y = 240, w = 240, h = 150 };
        if (Contains(optionOne, x, y))
        {
            playerCount = 1;
            return true;
        }

        if (Contains(optionTwo, x, y))
        {
            playerCount = 2;
            return true;
        }

        playerCount = 0;
        return false;
    }

    private bool TryGetPlayerSetupFieldAt(int x, int y, out int fieldIndex)
    {
        GetWindowSize(out var width, out _);
        var playerOneRect = new SDL.SDL_Rect { x = width / 2 - 320, y = 240, w = 640, h = 72 };
        if (Contains(playerOneRect, x, y))
        {
            fieldIndex = 0;
            return true;
        }

        if (_playerProfileService.PlayerCount == 2)
        {
            var playerTwoRect = new SDL.SDL_Rect { x = width / 2 - 320, y = 340, w = 640, h = 72 };
            if (Contains(playerTwoRect, x, y))
            {
                fieldIndex = 1;
                return true;
            }
        }

        fieldIndex = -1;
        return false;
    }

    private bool TryGetSongRowIndexAt(int x, int y, bool isJukebox, out int songIndex)
    {
        var (listLeft, startY, listWidth, availableHeight) = GetSongListLayout(isJukebox);
        var songs = isJukebox
            ? GetFilteredSongs(_jukeboxSearch, _jukeboxSortMode, _jukeboxTypeFilter)
            : GetFilteredSongs(_songBrowseSearch, _songBrowseSortMode, _songBrowseTypeFilter);
        var visibleCount = GetVisibleSongRowCount(availableHeight);
        var scrollStart = ClampSongScrollOffset(isJukebox ? _jukeboxScrollOffset : _songBrowseScrollOffset, songs.Count, visibleCount);

        for (var row = 0; row < visibleCount && scrollStart + row < songs.Count; row++)
        {
            var rect = new SDL.SDL_Rect { x = listLeft + 16, y = startY + 18 + row * 66, w = listWidth - 32, h = 54 };
            if (Contains(rect, x, y))
            {
                songIndex = scrollStart + row;
                return true;
            }
        }

        songIndex = -1;
        return false;
    }

    private void ScrollSongList(ref int scrollOffset, ref int selectedIndex, string search, SongSortMode sortMode, SongTypeFilter typeFilter, int delta, bool isJukebox)
    {
        var songs = GetFilteredSongs(search, sortMode, typeFilter);
        var visibleCount = GetVisibleSongRowCount(GetSongListLayout(isJukebox).availableHeight);
        scrollOffset = ClampSongScrollOffset(scrollOffset + delta, songs.Count, visibleCount);
        if (songs.Count == 0)
        {
            selectedIndex = 0;
            return;
        }

        selectedIndex = Math.Clamp(selectedIndex, scrollOffset, Math.Min(songs.Count - 1, scrollOffset + visibleCount - 1));
    }

    private void EnsureSongSelectionVisible(ref int scrollOffset, int selectedIndex, int songCount, bool isJukebox)
    {
        var visibleCount = GetVisibleSongRowCount(GetSongListLayout(isJukebox).availableHeight);
        if (songCount <= 0)
        {
            scrollOffset = 0;
            return;
        }

        if (selectedIndex < scrollOffset)
        {
            scrollOffset = selectedIndex;
        }
        else if (selectedIndex >= scrollOffset + visibleCount)
        {
            scrollOffset = selectedIndex - visibleCount + 1;
        }

        scrollOffset = ClampSongScrollOffset(scrollOffset, songCount, visibleCount);
    }

    private void ClampSongScrollOffset(ref int scrollOffset, int selectedIndex, int songCount, bool isJukebox)
    {
        var visibleCount = GetVisibleSongRowCount(GetSongListLayout(isJukebox).availableHeight);
        scrollOffset = ClampSongScrollOffset(scrollOffset, songCount, visibleCount);
        EnsureSongSelectionVisible(ref scrollOffset, selectedIndex, songCount, isJukebox);
    }

    private static int ClampSongScrollOffset(int scrollOffset, int songCount, int visibleCount)
    {
        var maxOffset = Math.Max(0, songCount - visibleCount);
        return Math.Clamp(scrollOffset, 0, maxOffset);
    }

    private static int GetVisibleSongRowCount(int availableHeight)
    {
        return Math.Max(4, availableHeight / 70);
    }

    private (int left, int startY, int width, int availableHeight) GetSongListLayout(bool isJukebox)
    {
        GetWindowSize(out var width, out var height);
        var leftMargin = 0;
        var rightMargin = 0;
        var gap = 14;
        var listWidth = Math.Max(420, (width - leftMargin - rightMargin - gap) * (isJukebox ? 56 : 58) / 100);
        return (leftMargin, 230, listWidth, height - 312);
    }

    private bool TryGetSettingsRowIndexAt(int x, int y, out int rowIndex)
    {
        if (TryGetSettingsRowRectAt(x, y, out rowIndex, out _))
        {
            return true;
        }

        rowIndex = -1;
        return false;
    }

    private static (SDL.SDL_Rect FirstRow, int VisibleRows) GetSettingsRowLayout(SDL.SDL_Rect panel)
    {
        var visibleRows = Math.Clamp((panel.h - 56 + SettingsRowGap) / (SettingsRowHeight + SettingsRowGap), 1, SettingsRowCount);
        return (new SDL.SDL_Rect { x = panel.x + 17, y = panel.y + 16, w = panel.w - 34, h = SettingsRowHeight }, visibleRows);
    }

    private SDL.SDL_Rect GetSettingsPanel()
    {
        GetWindowSize(out var width, out var height);
        return new SDL.SDL_Rect { x = 0, y = 112, w = width, h = height - 168 };
    }

    private void EnsureSettingsSelectionVisible()
    {
        var (_, visibleRows) = GetSettingsRowLayout(GetSettingsPanel());
        _settingsScrollOffset = Math.Clamp(_settingsScrollOffset, 0, SettingsRowCount - visibleRows);
        if (_settingsIndex < _settingsScrollOffset)
        {
            _settingsScrollOffset = _settingsIndex;
        }
        else if (_settingsIndex >= _settingsScrollOffset + visibleRows)
        {
            _settingsScrollOffset = _settingsIndex - visibleRows + 1;
        }
    }

    private void ScrollSettings(int delta)
    {
        var (_, visibleRows) = GetSettingsRowLayout(GetSettingsPanel());
        _settingsScrollOffset = Math.Clamp(_settingsScrollOffset + delta, 0, SettingsRowCount - visibleRows);
        _settingsIndex = Math.Clamp(_settingsIndex, _settingsScrollOffset, _settingsScrollOffset + visibleRows - 1);
    }

    private bool TryGetSettingsRowRectAt(int x, int y, out int rowIndex, out SDL.SDL_Rect rowRect)
    {
        var (rect, visibleRows) = GetSettingsRowLayout(GetSettingsPanel());
        _settingsScrollOffset = Math.Clamp(_settingsScrollOffset, 0, SettingsRowCount - visibleRows);
        for (var offset = 0; offset < visibleRows; offset++)
        {
            if (Contains(rect, x, y))
            {
                rowIndex = _settingsScrollOffset + offset;
                rowRect = rect;
                return true;
            }

            rect.y += SettingsRowHeight + SettingsRowGap;
        }

        rowIndex = -1;
        rowRect = default;
        return false;
    }

    private bool TryGetSongLibrarySortButtonAt(int x, int y, out SongSortMode sortMode)
    {
        GetWindowSize(out var width, out _);
        var buttons = GetSongLibrarySortButtons(width);
        for (var index = 0; index < buttons.Length; index++)
        {
            if (Contains(buttons[index], x, y))
            {
                sortMode = (SongSortMode)index;
                return true;
            }
        }

        sortMode = SongSortMode.Title;
        return false;
    }

    private bool TryGetSongLibraryFilterButtonAt(int x, int y, out SongTypeFilter typeFilter)
    {
        GetWindowSize(out var width, out _);
        var buttons = GetSongLibraryFilterButtons(width);
        for (var index = 0; index < buttons.Length; index++)
        {
            if (Contains(buttons[index], x, y))
            {
                typeFilter = (SongTypeFilter)index;
                return true;
            }
        }

        typeFilter = SongTypeFilter.All;
        return false;
    }

    private static Song? GetSelectedSong(IReadOnlyList<Song> songs, int index)
    {
        return index >= 0 && index < songs.Count ? songs[index] : null;
    }

    private void EditActiveName(Func<string, string> edit)
    {
        if (_playerSetupFieldIndex == 0 || _playerProfileService.PlayerCount == 1)
        {
            _playerOneName = edit(_playerOneName);
        }
        else
        {
            _playerTwoName = edit(_playerTwoName);
        }
    }

    private static string RemoveLastCharacter(string text)
    {
        return string.IsNullOrEmpty(text) ? string.Empty : text[..^1];
    }

    private static string FallbackText(string value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static string TrimForDisplay(string text, int maxCharacters)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxCharacters)
        {
            return text;
        }

        return text[..Math.Max(1, maxCharacters - 1)] + "...";
    }

    private static string FormatSignedMilliseconds(double? value)
    {
        return value is double milliseconds
            ? $"{milliseconds:+0;-0;0} ms"
            : "Collecting samples";
    }

    private static bool ShouldPlayMenuMusic(AppScreen screen)
    {
        return screen is AppScreen.Start
            or AppScreen.MainMenu
            or AppScreen.Settings
            or AppScreen.About;
    }

    private static int PositiveModulo(int value, int modulo)
    {
        if (modulo <= 0)
        {
            return 0;
        }

        var result = value % modulo;
        return result < 0 ? result + modulo : result;
    }

    private static double GetPulse(double speed, double offset)
    {
        var seconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        return (Math.Sin((seconds * speed + offset) * Math.PI * 2d) + 1d) * 0.5d;
    }

    private static SDL.SDL_Color WithAlpha(SDL.SDL_Color color, byte alpha)
    {
        return new SDL.SDL_Color { r = color.r, g = color.g, b = color.b, a = alpha };
    }

    private static double ClampVolume(double value) => Math.Clamp(value, 0, 100);

    private static double ClampMicrophoneVolume(double value) => Math.Clamp(value, 0, 200);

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

    private static void ClampSongSelection(ref int value, int count)
    {
        value = ClampIndex(value, count);
    }

    private static int ClampIndex(int value, int count)
    {
        return count <= 0 ? 0 : Math.Clamp(value, 0, count - 1);
    }

    private static int WrapIndex(int value, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        while (value < 0)
        {
            value += count;
        }

        return value % count;
    }

    private void DrawBackground(int width, int height)
    {
        var top = new SDL.SDL_Rect { x = 0, y = 0, w = width, h = height / 2 };
        FillRect(top, new SDL.SDL_Color { r = 15, g = 28, b = 38, a = 255 });
        var bottom = new SDL.SDL_Rect { x = 0, y = height / 2, w = width, h = height / 2 };
        FillRect(bottom, new SDL.SDL_Color { r = 7, g = 15, b = 23, a = 255 });
        DrawBar(0, 94, width, 3, AccentGold());
        DrawBar(0, height - 94, width, 3, AccentGold());
    }

    private void DrawLipsTitle(int centerX, int y)
    {
        var title = "LIPS";
        var lip = "💋";
        var titleWidth = MeasureTextWidth(_heroFont, title);
        var pulse = GetPulse(1.25d, 0d);
        DrawCenteredText(_heroFont, title, centerX, y, White());

        var lipY = y + 8 + (int)Math.Round(pulse * 4d);
        var leftLipCenter = centerX - titleWidth / 2 - 64;
        var rightLipCenter = centerX + titleWidth / 2 + 64;
        if (!TryDrawCenteredText(_emojiFont, lip, leftLipCenter, lipY, White()))
        {
            DrawLipIcon(leftLipCenter, lipY + 34, 30);
        }

        if (!TryDrawCenteredText(_emojiFont, lip, rightLipCenter, lipY, White()))
        {
            DrawLipIcon(rightLipCenter, lipY + 34, 30);
        }

        DrawCenteredText(_smallFont, "Choose your spotlight", centerX, y + 108, AccentGold());
    }

    private void DrawSparkles(int width, int height, int count, double intensity)
    {
        var seconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        for (var index = 0; index < count; index++)
        {
            var baseX = PositiveModulo(index * 173 + 47, Math.Max(1, width));
            var drift = (int)Math.Round(seconds * (18 + index % 7 * 7));
            var x = PositiveModulo(baseX - drift, Math.Max(1, width));
            var y = PositiveModulo(index * 97 + 61, Math.Max(1, height));
            var pulse = (Math.Sin(seconds * 5.2d + index * 0.71d) + 1d) * 0.5d;
            var alpha = (byte)Math.Clamp(42 + (int)(pulse * 160d * intensity), 0, 220);
            var size = 2 + (index % 4);
            var color = index % 3 == 0
                ? WithAlpha(AccentGold(), alpha)
                : index % 3 == 1
                    ? WithAlpha(AccentRed(), alpha)
                    : WithAlpha(White(), alpha);
            DrawStar(x, y, size, color);
        }
    }

    private void DrawGlitterTrim(SDL.SDL_Rect rect, int count)
    {
        var seconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        for (var index = 0; index < count; index++)
        {
            var progress = (seconds * 0.65d + index / (double)Math.Max(1, count)) % 1d;
            var perimeter = (rect.w + rect.h) * 2;
            var position = (int)Math.Round(progress * perimeter);
            int x;
            int y;
            if (position < rect.w)
            {
                x = rect.x + position;
                y = rect.y;
            }
            else if (position < rect.w + rect.h)
            {
                x = rect.x + rect.w;
                y = rect.y + position - rect.w;
            }
            else if (position < rect.w * 2 + rect.h)
            {
                x = rect.x + rect.w - (position - rect.w - rect.h);
                y = rect.y + rect.h;
            }
            else
            {
                x = rect.x;
                y = rect.y + rect.h - (position - rect.w * 2 - rect.h);
            }

            DrawStar(x, y, 4, AccentGold());
        }
    }

    private void DrawStar(int centerX, int centerY, int radius, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(_renderer, color.r, color.g, color.b, color.a);
        SDL.SDL_RenderDrawLine(_renderer, centerX - radius, centerY, centerX + radius, centerY);
        SDL.SDL_RenderDrawLine(_renderer, centerX, centerY - radius, centerX, centerY + radius);
        if (radius > 3)
        {
            SDL.SDL_RenderDrawLine(_renderer, centerX - radius / 2, centerY - radius / 2, centerX + radius / 2, centerY + radius / 2);
            SDL.SDL_RenderDrawLine(_renderer, centerX - radius / 2, centerY + radius / 2, centerX + radius / 2, centerY - radius / 2);
        }
    }

    private void DrawLipIcon(int centerX, int centerY, int size)
    {
        var red = AccentRed();
        DrawFilledCircle(centerX - size / 3, centerY - size / 5, size / 3, red);
        DrawFilledCircle(centerX + size / 3, centerY - size / 5, size / 3, red);
        DrawFilledCircle(centerX, centerY + size / 5, size / 2, red);
        DrawBar(centerX - size, centerY, size * 2, Math.Max(2, size / 8), White());
    }

    private void DrawFilledCircle(int centerX, int centerY, int radius, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(_renderer, color.r, color.g, color.b, color.a);
        for (var offsetY = -radius; offsetY <= radius; offsetY++)
        {
            var width = (int)Math.Sqrt(radius * radius - offsetY * offsetY);
            SDL.SDL_RenderDrawLine(_renderer, centerX - width, centerY + offsetY, centerX + width, centerY + offsetY);
        }
    }

    private void DrawSettingsRows(SDL.SDL_Rect panel)
    {
        EnsureSettingsSelectionVisible();
        var (firstRow, visibleRows) = GetSettingsRowLayout(panel);
        _settingsScrollOffset = Math.Clamp(_settingsScrollOffset, 0, SettingsRowCount - visibleRows);
        var x = firstRow.x;
        var y = firstRow.y;
        var rowWidth = firstRow.w;
        var rowHeight = firstRow.h;
        var microphones = MicrophoneDeviceCatalog.GetCaptureDevices();
        var playerOneMic = microphones.FirstOrDefault(device => device.Index == _settingsService.PlayerOneMicrophoneIndex)?.Name
            ?? microphones.FirstOrDefault()?.Name
            ?? "No microphone";
        var playerTwoMic = microphones.FirstOrDefault(device => device.Index == _settingsService.PlayerTwoMicrophoneIndex)?.Name
            ?? microphones.Skip(1).FirstOrDefault()?.Name
            ?? microphones.FirstOrDefault()?.Name
            ?? "No microphone";

        for (var offset = 0; offset < visibleRows; offset++)
        {
            switch (_settingsScrollOffset + offset)
            {
                case 0:
                    DrawSettingValueRow(x, y, rowWidth, rowHeight, 0, "Resolution", $"{_settingsService.SelectedResolution.Width} x {_settingsService.SelectedResolution.Height}");
                    break;
                case 1:
                    DrawSettingValueRow(x, y, rowWidth, rowHeight, 1, "Fullscreen", _settingsService.IsFullscreen ? "On" : "Off");
                    break;
                case 2:
                    DrawSettingValueRow(x, y, rowWidth, rowHeight, 2, "VSync", _settingsService.IsVSyncEnabled ? "On" : "Off");
                    break;
                case 3:
                    DrawSliderRow(x, y, rowWidth, rowHeight, 3, "Main Volume", _settingsService.MasterVolume, AccentRed());
                    break;
                case 4:
                    DrawSliderRow(x, y, rowWidth, rowHeight, 4, "Voices Volume", _settingsService.VoicesVolume, SoftBlue());
                    break;
                case 5:
                    DrawSliderRow(x, y, rowWidth, rowHeight, 5, "Playback Volume", _settingsService.PlaybackVolume, AccentGold());
                    break;
                case 6:
                    DrawSettingValueRow(x, y, rowWidth, rowHeight, 6, "Player 1 Mic", playerOneMic);
                    break;
                case 7:
                    DrawMicrophoneGainRow(x, y, rowWidth, rowHeight, 7, "Player 1 Mic Volume", _settingsService.PlayerOneMicrophoneVolume, AccentRed(), _playerOneMicMonitor?.LevelPercent ?? 0d);
                    break;
                case 8:
                    DrawSettingValueRow(x, y, rowWidth, rowHeight, 8, "Player 2 Mic", playerTwoMic);
                    break;
                case 9:
                    DrawMicrophoneGainRow(x, y, rowWidth, rowHeight, 9, "Player 2 Mic Volume", _settingsService.PlayerTwoMicrophoneVolume, SoftBlue(), _playerTwoMicMonitor?.LevelPercent ?? 0d);
                    break;
                case 10:
                    DrawSettingValueRow(x, y, rowWidth, rowHeight, 10, "Chart Delay", $"{_settingsService.ChartOffsetMilliseconds:+0;-0;0} ms");
                    break;
                case 11:
                    DrawActionRow(x, y, rowWidth, rowHeight, 11, "Calibrate Chart Delay", "Play beeps and tap Space to measure the recommended timing offset.");
                    break;
                case 12:
                    DrawActionRow(x, y, rowWidth, rowHeight, 12, "Reload Songs", "Refresh the in-memory library from disk.");
                    break;
                case 13:
                    DrawActionRow(x, y, rowWidth, rowHeight, 13, "Run Demucs Against Songs", $"{_demucsBatchService.CountPendingSongs(_songMemoryStore.CurrentLibrary.Songs)} song(s) still need stems.");
                    break;
                case 14:
                    DrawActionRow(x, y, rowWidth, rowHeight, 14, "Open Songs Folder", "Open your song library in the system file manager.");
                    break;
                case 15:
                    DrawActionRow(x, y, rowWidth, rowHeight, 15, "Open Preferences Folder", "Open the folder containing settings.json.");
                    break;
                case 16:
                    DrawActionRow(x, y, rowWidth, rowHeight, 16, "Back", "Return to the main menu.");
                    break;
            }

            y += SettingsRowHeight + SettingsRowGap;
        }
    }

    private void DrawHeader(string title, string subtitle)
    {
        GetWindowSize(out var width, out _);
        DrawLogo(120, 62);
        DrawText(_titleFont, title, 190, 38, White());
        DrawText(_smallFont, subtitle, 192, 84, AccentGold());
    }

    private void DrawLogo(int centerX, int y)
    {
        var logoRect = new SDL.SDL_Rect { x = centerX - 70, y = y, w = 140, h = 46 };
        FillRect(logoRect, new SDL.SDL_Color { r = 196, g = 38, b = 62, a = 255 });
        DrawRect(logoRect, AccentGold());
        DrawCenteredText(_bodyFont, "LIPS", centerX, y + 8, White());
    }

    private void DrawMenuList(IReadOnlyList<string> items, int selectedIndex, int startY, int left, int width, int rowHeight)
    {
        GetWindowSize(out var windowWidth, out _);
        for (var index = 0; index < items.Count; index++)
        {
            var rect = new SDL.SDL_Rect { x = left, y = startY + index * rowHeight, w = width, h = 56 };
            var selected = index == selectedIndex;
            FillRect(rect, selected ? new SDL.SDL_Color { r = 160, g = 38, b = 58, a = 230 } : new SDL.SDL_Color { r = 14, g = 24, b = 33, a = 200 });
            DrawRect(rect, selected ? AccentGold() : new SDL.SDL_Color { r = 55, g = 80, b = 94, a = 255 });
            DrawCenteredText(_bodyFont, items[index], windowWidth / 2, rect.y + 14, White());
        }
    }

    private void DrawSettingValueRow(int x, int y, int width, int height, int rowIndex, string label, string value)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        var selected = _settingsIndex == rowIndex;
        FillRect(rect, selected ? new SDL.SDL_Color { r = 28, g = 38, b = 48, a = 230 } : new SDL.SDL_Color { r = 13, g = 24, b = 32, a = 205 });
        DrawRect(rect, selected ? AccentGold() : new SDL.SDL_Color { r = 56, g = 78, b = 92, a = 255 });
        DrawText(_bodyFont, label, rect.x + 18, rect.y + 15, White());
        DrawText(_bodyFont, value, rect.x + rect.w - MeasureTextWidth(_bodyFont, value) - 18, rect.y + 15, selected ? AccentGold() : SoftBlue());
    }

    private void DrawSliderRow(int x, int y, int width, int height, int rowIndex, string label, double value, SDL.SDL_Color accent)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        var selected = _settingsIndex == rowIndex;
        FillRect(rect, selected ? new SDL.SDL_Color { r = 28, g = 38, b = 48, a = 230 } : new SDL.SDL_Color { r = 13, g = 24, b = 32, a = 205 });
        DrawRect(rect, selected ? accent : new SDL.SDL_Color { r = 56, g = 78, b = 92, a = 255 });
        DrawText(_bodyFont, label, rect.x + 18, rect.y + 15, White());

        var valueText = $"{Math.Round(value):000}%";
        DrawText(_smallFont, valueText, rect.x + rect.w - MeasureTextWidth(_smallFont, valueText) - 18, rect.y + 20, selected ? AccentGold() : White());

        var sliderX = rect.x + 330;
        var sliderRightPadding = 110;
        var sliderWidth = Math.Max(160, rect.w - (sliderX - rect.x) - sliderRightPadding);
        var sliderRect = new SDL.SDL_Rect { x = sliderX, y = rect.y + height / 2 - 9, w = sliderWidth, h = 18 };
        FillRect(sliderRect, new SDL.SDL_Color { r = 20, g = 30, b = 39, a = 255 });
        DrawRect(sliderRect, selected ? AccentGold() : new SDL.SDL_Color { r = 74, g = 94, b = 108, a = 255 });

        var fillWidth = (int)Math.Round((sliderRect.w - 6) * Math.Clamp(value / 100d, 0, 1));
        if (fillWidth > 0)
        {
            FillRect(new SDL.SDL_Rect { x = sliderRect.x + 3, y = sliderRect.y + 3, w = fillWidth, h = sliderRect.h - 6 }, accent);
        }

        var knobX = sliderRect.x + (int)Math.Round((sliderRect.w - 1) * Math.Clamp(value / 100d, 0, 1));
        var knobRect = new SDL.SDL_Rect { x = knobX - 6, y = sliderRect.y - 6, w = 12, h = sliderRect.h + 12 };
        FillRect(knobRect, selected ? AccentGold() : White());
    }

    private void DrawMicrophoneGainRow(int x, int y, int width, int height, int rowIndex, string label, double value, SDL.SDL_Color accent, double meterLevel)
    {
        DrawSliderRow(x, y, width, height, rowIndex, label, value, accent);

        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        var meterWidth = 110;
        var meterHeight = 12;
        var meterX = rect.x + rect.w - meterWidth - 18;
        var meterY = rect.y + height - 16;
        var meterRect = new SDL.SDL_Rect { x = meterX, y = meterY, w = meterWidth, h = meterHeight };
        FillRect(meterRect, new SDL.SDL_Color { r = 20, g = 30, b = 39, a = 255 });
        DrawRect(meterRect, _settingsIndex == rowIndex ? AccentGold() : new SDL.SDL_Color { r = 74, g = 94, b = 108, a = 255 });

        var fillWidth = (int)Math.Round((meterRect.w - 4) * Math.Clamp(meterLevel / 100d, 0d, 1d));
        if (fillWidth > 0)
        {
            FillRect(new SDL.SDL_Rect { x = meterRect.x + 2, y = meterRect.y + 2, w = fillWidth, h = meterRect.h - 4 }, accent);
        }
    }

    private void DrawActionRow(int x, int y, int width, int height, int rowIndex, string label, string subtitle)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        var selected = _settingsIndex == rowIndex;
        FillRect(rect, selected ? new SDL.SDL_Color { r = 160, g = 38, b = 58, a = 230 } : new SDL.SDL_Color { r = 13, g = 24, b = 32, a = 205 });
        DrawRect(rect, selected ? AccentGold() : new SDL.SDL_Color { r = 56, g = 78, b = 92, a = 255 });
        DrawText(_bodyFont, label, rect.x + 18, rect.y + 10, White());
        DrawText(_smallFont, subtitle, rect.x + 18, rect.y + 34, selected ? White() : SoftBlue());
    }

    private void DrawSelectableCard(SDL.SDL_Rect rect, string title, string subtitle, bool selected, SDL.SDL_Color accent)
    {
        FillRect(rect, selected ? new SDL.SDL_Color { r = 24, g = 36, b = 44, a = 220 } : new SDL.SDL_Color { r = 14, g = 22, b = 28, a = 180 });
        DrawRect(rect, selected ? accent : new SDL.SDL_Color { r = 64, g = 84, b = 96, a = 255 });
        DrawCenteredText(_bodyFont, title, rect.x + rect.w / 2, rect.y + 36, White());
        DrawCenteredText(_smallFont, subtitle, rect.x + rect.w / 2, rect.y + 86, AccentGold());
    }

    private void DrawInputBox(SDL.SDL_Rect rect, string label, string value, bool selected, SDL.SDL_Color accent)
    {
        FillRect(rect, new SDL.SDL_Color { r = 13, g = 24, b = 31, a = 220 });
        DrawRect(rect, selected ? accent : new SDL.SDL_Color { r = 64, g = 84, b = 96, a = 255 });
        DrawText(_smallFont, label, rect.x + 18, rect.y - 24, accent);
        DrawText(_bodyFont, string.IsNullOrWhiteSpace(value) ? " " : value, rect.x + 18, rect.y + 18, White());
    }

    private void DrawSearchBox(string text, int x, int y, int width, string placeholder)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = 46 };
        FillRect(rect, new SDL.SDL_Color { r = 11, g = 21, b = 27, a = 220 });
        DrawRect(rect, new SDL.SDL_Color { r = 64, g = 84, b = 96, a = 255 });
        DrawText(_smallFont, string.IsNullOrWhiteSpace(text) ? placeholder : text, x + 16, y + 13, string.IsNullOrWhiteSpace(text) ? new SDL.SDL_Color { r = 128, g = 148, b = 164, a = 255 } : White());
    }

    private void DrawSongLibraryControls(int x, int y, int width, SongSortMode sortMode, SongTypeFilter typeFilter)
    {
        DrawText(_smallFont, "Sort", x, y + 10, AccentGold());
        var sortButtons = GetSongLibrarySortButtons(width);
        var sortLabels = new[] { "Title", "Artist", "Solo/Duet" };
        for (var index = 0; index < sortButtons.Length; index++)
        {
            DrawSegmentButton(sortButtons[index], sortLabels[index], (int)sortMode == index);
        }

        DrawText(_smallFont, "Filter", x + 560, y + 10, AccentGold());
        var filterButtons = GetSongLibraryFilterButtons(width);
        var filterLabels = new[] { "All", "Solo", "Duet" };
        for (var index = 0; index < filterButtons.Length; index++)
        {
            DrawSegmentButton(filterButtons[index], filterLabels[index], (int)typeFilter == index);
        }
    }

    private void DrawSegmentButton(SDL.SDL_Rect rect, string label, bool selected)
    {
        FillRect(rect, selected ? new SDL.SDL_Color { r = 160, g = 38, b = 58, a = 230 } : new SDL.SDL_Color { r = 12, g = 22, b = 30, a = 205 });
        DrawRect(rect, selected ? AccentGold() : new SDL.SDL_Color { r = 56, g = 78, b = 92, a = 255 });
        DrawCenteredText(_smallFont, label, rect.x + rect.w / 2, rect.y + 9, White());
    }

    private SDL.SDL_Rect[] GetSongLibrarySortButtons(int width)
    {
        const int leftMargin = 0;
        const int buttonWidth = 142;
        const int buttonHeight = 38;
        const int gap = 10;
        var startX = leftMargin + 64;
        return
        [
            new SDL.SDL_Rect { x = startX, y = 176, w = buttonWidth, h = buttonHeight },
            new SDL.SDL_Rect { x = startX + buttonWidth + gap, y = 176, w = buttonWidth, h = buttonHeight },
            new SDL.SDL_Rect { x = startX + (buttonWidth + gap) * 2, y = 176, w = buttonWidth, h = buttonHeight }
        ];
    }

    private SDL.SDL_Rect[] GetSongLibraryFilterButtons(int width)
    {
        const int rightMargin = 0;
        const int buttonWidth = 120;
        const int buttonHeight = 38;
        const int gap = 10;
        var startX = width - rightMargin - ((buttonWidth * 3) + (gap * 2));
        return
        [
            new SDL.SDL_Rect { x = startX, y = 176, w = buttonWidth, h = buttonHeight },
            new SDL.SDL_Rect { x = startX + buttonWidth + gap, y = 176, w = buttonWidth, h = buttonHeight },
            new SDL.SDL_Rect { x = startX + (buttonWidth + gap) * 2, y = 176, w = buttonWidth, h = buttonHeight }
        ];
    }

    private void DrawSongList(IReadOnlyList<Song> songs, int selectedIndex, int scrollOffset, int startY, int width, int left, int availableHeight)
    {
        var visibleCount = GetVisibleSongRowCount(availableHeight);
        var scrollStart = ClampSongScrollOffset(scrollOffset, songs.Count, visibleCount);
        var panel = new SDL.SDL_Rect { x = left, y = startY, w = width, h = availableHeight };
        FillRect(panel, new SDL.SDL_Color { r = 10, g = 20, b = 28, a = 168 });
        DrawRect(panel, AccentGold());

        for (var row = 0; row < visibleCount && scrollStart + row < songs.Count; row++)
        {
            var song = songs[scrollStart + row];
            var rect = new SDL.SDL_Rect { x = left + 16, y = startY + 18 + row * 66, w = width - 32, h = 54 };
            var selected = scrollStart + row == selectedIndex;
            FillRect(rect, selected ? new SDL.SDL_Color { r = 164, g = 39, b = 59, a = 220 } : new SDL.SDL_Color { r = 12, g = 22, b = 30, a = 205 });
            DrawRect(rect, selected ? AccentGold() : new SDL.SDL_Color { r = 52, g = 72, b = 84, a = 255 });
            DrawText(_bodyFont, song.IsDuet ? $"{song.Title} [DUET]" : song.Title, rect.x + 16, rect.y + 11, White());
            DrawText(_smallFont, song.Artist, rect.x + 16, rect.y + 31, SoftBlue());
        }

        if (songs.Count > visibleCount)
        {
            var track = new SDL.SDL_Rect { x = left + width - 12, y = startY + 16, w = 6, h = availableHeight - 32 };
            FillRect(track, new SDL.SDL_Color { r = 22, g = 34, b = 42, a = 220 });
            var thumbHeight = Math.Max(28, (int)Math.Round(track.h * (visibleCount / (double)songs.Count)));
            var maxScroll = Math.Max(1, songs.Count - visibleCount);
            var thumbTravel = Math.Max(0, track.h - thumbHeight);
            var thumbY = track.y + (int)Math.Round(thumbTravel * (scrollStart / (double)maxScroll));
            var thumb = new SDL.SDL_Rect { x = track.x, y = thumbY, w = track.w, h = thumbHeight };
            FillRect(thumb, AccentGold());
        }
    }

    private void RenderSongDetailPanel(Song? song, int x, int y, int width, int height, bool showLaunchHint)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        FillRect(rect, new SDL.SDL_Color { r = 12, g = 24, b = 31, a = 220 });
        DrawRect(rect, AccentGold());

        if (song is null)
        {
            DrawText(_bodyFont, "No song selected", x + 20, y + 22, White());
            return;
        }

        var coverSize = Math.Min(width - 40, Math.Max(180, height / 2));
        var coverRect = new SDL.SDL_Rect { x = x + 20, y = y + 20, w = coverSize, h = Math.Min(coverSize, height - 40) };
        DrawCoverArt(song, coverRect);

        var infoX = coverRect.x + coverRect.w + 22;
        var infoWidth = rect.x + rect.w - infoX - 20;
        DrawWrappedText(song.Title, infoX, y + 20, infoWidth, White());
        DrawText(_smallFont, song.Artist, infoX, y + 74, SoftBlue());
        DrawText(_smallFont, $"Notes: {song.PitchWindows.Count}", infoX, y + 118, White());
        DrawText(_smallFont, $"Type: {(song.IsDuet ? "Duet" : "Solo")}", infoX, y + 146, AccentGold());
        DrawText(_smallFont, $"Audio: {Path.GetFileName(song.MediaAssets.AudioFilePath ?? "missing")}", infoX, y + 188, White());
        DrawText(_smallFont, $"Video: {Path.GetFileName(song.MediaAssets.BackgroundVideoPath ?? "missing")}", infoX, y + 218, White());
        DrawText(_smallFont, $"UltraStar: {Path.GetFileName(song.MediaAssets.UltraStarFilePath ?? "missing")}", infoX, y + 248, White());
        DrawText(_smallFont, $"Cover: {Path.GetFileName(song.MediaAssets.CoverImagePath ?? "missing")}", infoX, y + 278, White());
        if (showLaunchHint)
        {
            DrawText(_smallFont, "Enter launches gameplay.", x + 20, y + height - 36, AccentGold());
        }
    }

    private void DrawCoverArt(Song song, SDL.SDL_Rect rect)
    {
        DrawCoverArt(song.MediaAssets.CoverImagePath, rect);
    }

    private void DrawCoverArt(string? coverPath, SDL.SDL_Rect rect)
    {
        FillRect(rect, new SDL.SDL_Color { r = 14, g = 20, b = 26, a = 255 });
        DrawRect(rect, new SDL.SDL_Color { r = 72, g = 92, b = 104, a = 255 });

        var texture = GetOrCreateCoverTexture(coverPath);
        if (texture == IntPtr.Zero)
        {
            DrawCenteredText(_smallFont, "NO COVER", rect.x + rect.w / 2, rect.y + rect.h / 2 - 10, AccentGold());
            DrawCenteredText(_smallFont, "cover.jpg", rect.x + rect.w / 2, rect.y + rect.h / 2 + 14, SoftBlue());
            return;
        }

        SDL.SDL_QueryTexture(texture, out _, out _, out var textureWidth, out var textureHeight);
        var scale = Math.Min(rect.w / (double)Math.Max(1, textureWidth), rect.h / (double)Math.Max(1, textureHeight));
        var targetWidth = Math.Max(1, (int)Math.Round(textureWidth * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(textureHeight * scale));
        var targetRect = new SDL.SDL_Rect
        {
            x = rect.x + (rect.w - targetWidth) / 2,
            y = rect.y + (rect.h - targetHeight) / 2,
            w = targetWidth,
            h = targetHeight
        };
        SDL.SDL_RenderCopy(_renderer, texture, IntPtr.Zero, ref targetRect);
    }

    private void DrawWrappedText(string text, int x, int y, int maxWidth, SDL.SDL_Color color)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var line = string.Empty;
        var lineY = y;

        foreach (var word in words)
        {
            var candidate = string.IsNullOrWhiteSpace(line) ? word : $"{line} {word}";
            var width = MeasureTextWidth(_bodyFont, candidate);
            if (width > maxWidth && !string.IsNullOrWhiteSpace(line))
            {
                DrawText(_bodyFont, line, x, lineY, color);
                line = word;
                lineY += 36;
            }
            else
            {
                line = candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(line))
        {
            DrawText(_bodyFont, line, x, lineY, color);
        }
    }

    private void DrawLogLines(IReadOnlyList<string> lines, int x, int y, int maxWidth, int maxHeight)
    {
        var lineHeight = 22;
        var renderedLines = new List<string>();
        foreach (var line in lines)
        {
            renderedLines.AddRange(WrapLogLine(line, maxWidth));
        }

        var visibleCount = Math.Max(1, maxHeight / lineHeight);
        var startIndex = Math.Max(0, renderedLines.Count - visibleCount);
        for (var index = startIndex; index < renderedLines.Count; index++)
        {
            var lineY = y + (index - startIndex) * lineHeight;
            DrawText(_smallFont, renderedLines[index], x, lineY, White());
        }
    }

    private IReadOnlyList<string> WrapLogLine(string text, int maxWidth)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [string.Empty];
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return [text];
        }

        var wrapped = new List<string>();
        var current = string.Empty;
        foreach (var word in words)
        {
            var candidate = string.IsNullOrWhiteSpace(current) ? word : $"{current} {word}";
            if (!string.IsNullOrWhiteSpace(current) && MeasureTextWidth(_smallFont, candidate) > maxWidth)
            {
                wrapped.Add(current);
                current = word;
            }
            else
            {
                current = candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(current))
        {
            wrapped.Add(current);
        }

        return wrapped;
    }

    private IntPtr GetOrCreateCoverTexture(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return IntPtr.Zero;
        }

        var cachedKey = Path.GetFullPath(coverPath);
        if (_coverTextures.TryGetValue(cachedKey, out var existingTexture) && existingTexture != IntPtr.Zero)
        {
            return existingTexture;
        }

        var bmpPath = EnsureCoverBmp(coverPath);
        if (string.IsNullOrWhiteSpace(bmpPath) || !File.Exists(bmpPath))
        {
            return IntPtr.Zero;
        }

        var surface = SDL.SDL_LoadBMP(bmpPath);
        if (surface == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var texture = SDL.SDL_CreateTextureFromSurface(_renderer, surface);
        SDL.SDL_FreeSurface(surface);
        if (texture == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        _coverTextures[cachedKey] = texture;
        return texture;
    }

    private string? EnsureCoverBmp(string coverPath)
    {
        try
        {
            Directory.CreateDirectory(_coverCacheRoot);
            var lastWrite = File.GetLastWriteTimeUtc(coverPath).Ticks;
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{coverPath}|{lastWrite}")));
            var bmpPath = Path.Combine(_coverCacheRoot, $"{hash}.bmp");
            if (File.Exists(bmpPath))
            {
                return bmpPath;
            }

            var ffmpegPath = SdlFfmpegRuntimeState.FfmpegExecutablePath;
            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            {
                return null;
            }

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"-y -loglevel error -i \"{coverPath}\" -vf scale=512:512:force_original_aspect_ratio=decrease,pad=512:512:(ow-iw)/2:(oh-ih)/2:black \"{bmpPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });

            process?.WaitForExit();
            return File.Exists(bmpPath) ? bmpPath : null;
        }
        catch
        {
            return null;
        }
    }

    private void DestroyCoverTextures()
    {
        foreach (var texture in _coverTextures.Values)
        {
            if (texture != IntPtr.Zero)
            {
                SDL.SDL_DestroyTexture(texture);
            }
        }

        _coverTextures.Clear();
    }

    private void ClearTextTextureCache()
    {
        foreach (var cachedTexture in _textTextureCache.Values)
        {
            if (cachedTexture.Texture != IntPtr.Zero)
            {
                SDL.SDL_DestroyTexture(cachedTexture.Texture);
            }
        }

        _textTextureCache.Clear();
    }

    private void DrawProgressBar(int x, int y, int width, int height, double progress)
    {
        var outer = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        FillRect(outer, new SDL.SDL_Color { r = 22, g = 35, b = 44, a = 255 });
        DrawRect(outer, AccentGold());
        var innerWidth = (int)((width - 6) * Math.Clamp(progress / 100d, 0, 1));
        if (innerWidth > 0)
        {
            FillRect(new SDL.SDL_Rect { x = x + 3, y = y + 3, w = innerWidth, h = height - 6 }, AccentRed());
        }
    }

    private void DrawText(IntPtr font, string text, int x, int y, SDL.SDL_Color color)
    {
        if (!TryGetTextTexture(font, text, color, out var texture, out var width, out var height))
        {
            return;
        }
        var target = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        SDL.SDL_RenderCopy(_renderer, texture, IntPtr.Zero, ref target);
    }

    private void DrawCenteredText(IntPtr font, string text, int centerX, int y, SDL.SDL_Color color)
    {
        if (!TryGetTextTexture(font, text, color, out var texture, out var width, out var height))
        {
            return;
        }
        var target = new SDL.SDL_Rect { x = centerX - width / 2, y = y, w = width, h = height };
        SDL.SDL_RenderCopy(_renderer, texture, IntPtr.Zero, ref target);
    }

    private bool TryDrawCenteredText(IntPtr font, string text, int centerX, int y, SDL.SDL_Color color)
    {
        if (!TryGetTextTexture(font, text, color, out var texture, out var width, out var height))
        {
            return false;
        }

        var target = new SDL.SDL_Rect { x = centerX - width / 2, y = y, w = width, h = height };
        SDL.SDL_RenderCopy(_renderer, texture, IntPtr.Zero, ref target);
        return true;
    }

    private int MeasureTextWidth(IntPtr font, string text)
    {
        if (!TryGetTextTexture(font, text, White(), out _, out var width, out _))
        {
            return 0;
        }
        return width;
    }

    private bool TryGetTextTexture(IntPtr font, string text, SDL.SDL_Color color, out IntPtr texture, out int width, out int height)
    {
        texture = IntPtr.Zero;
        width = 0;
        height = 0;

        if (_renderer == IntPtr.Zero || font == IntPtr.Zero || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var key = new TextCacheKey(_renderer, font, text, color.r, color.g, color.b, color.a);
        if (_textTextureCache.TryGetValue(key, out var cachedTexture) && cachedTexture.Texture != IntPtr.Zero)
        {
            texture = cachedTexture.Texture;
            width = cachedTexture.Width;
            height = cachedTexture.Height;
            return true;
        }

        var surface = SDL_ttf.TTF_RenderUTF8_Blended(font, text, color);
        if (surface == IntPtr.Zero)
        {
            return false;
        }

        texture = SDL.SDL_CreateTextureFromSurface(_renderer, surface);
        SDL.SDL_FreeSurface(surface);
        if (texture == IntPtr.Zero)
        {
            return false;
        }

        SDL.SDL_QueryTexture(texture, out _, out _, out width, out height);
        _textTextureCache[key] = new CachedTextTexture(texture, width, height);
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

    private static IntPtr OpenEmojiFont(int pointSize)
    {
        var candidates = new[]
        {
            "/System/Library/Fonts/Apple Color Emoji.ttc",
            "/System/Library/Fonts/Apple Color Emoji.ttf",
            "/System/Library/Fonts/Supplemental/Arial Unicode.ttf"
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

        return OpenFont(pointSize);
    }

    private void SetTextInputEnabled(bool enabled)
    {
        if (_textInputEnabled == enabled)
        {
            return;
        }

        _textInputEnabled = enabled;
        if (enabled)
        {
            SDL.SDL_StartTextInput();
        }
        else
        {
            SDL.SDL_StopTextInput();
        }
    }

    private void GetWindowSize(out int width, out int height)
    {
        if (_renderer != IntPtr.Zero && SDL.SDL_GetRendererOutputSize(_renderer, out width, out height) == 0)
        {
            return;
        }

        SDL.SDL_GetWindowSize(_window, out width, out height);
    }

    private void MapMouseToRenderCoordinates(int windowX, int windowY, out int renderX, out int renderY)
    {
        if (_window == IntPtr.Zero)
        {
            renderX = windowX;
            renderY = windowY;
            return;
        }

        SDL.SDL_GetWindowSize(_window, out var windowWidth, out var windowHeight);
        if (windowWidth <= 0 || windowHeight <= 0)
        {
            renderX = windowX;
            renderY = windowY;
            return;
        }

        if (_renderer != IntPtr.Zero && SDL.SDL_GetRendererOutputSize(_renderer, out var renderWidth, out var renderHeight) == 0 && renderWidth > 0 && renderHeight > 0)
        {
            renderX = (int)Math.Round(windowX * (renderWidth / (double)windowWidth));
            renderY = (int)Math.Round(windowY * (renderHeight / (double)windowHeight));
            return;
        }

        renderX = windowX;
        renderY = windowY;
    }

    private void FillRect(SDL.SDL_Rect rect, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(_renderer, color.r, color.g, color.b, color.a);
        SDL.SDL_RenderFillRect(_renderer, ref rect);
    }

    private void DrawRect(SDL.SDL_Rect rect, SDL.SDL_Color color)
    {
        SDL.SDL_SetRenderDrawColor(_renderer, color.r, color.g, color.b, color.a);
        SDL.SDL_RenderDrawRect(_renderer, ref rect);
    }

    private void DrawBar(int x, int y, int width, int height, SDL.SDL_Color color)
    {
        var rect = new SDL.SDL_Rect { x = x, y = y, w = width, h = height };
        FillRect(rect, color);
    }

    private static bool Contains(SDL.SDL_Rect rect, int x, int y)
    {
        return x >= rect.x && x < rect.x + rect.w && y >= rect.y && y < rect.y + rect.h;
    }

    private static SDL.SDL_Color White() => new() { r = 255, g = 255, b = 255, a = 255 };

    private static SDL.SDL_Color AccentGold() => new() { r = 207, g = 175, b = 48, a = 255 };

    private static SDL.SDL_Color AccentRed() => new() { r = 200, g = 42, b = 66, a = 255 };

    private static SDL.SDL_Color SoftBlue() => new() { r = 122, g = 200, b = 255, a = 255 };

    private static unsafe string ExtractText(SDL.SDL_TextInputEvent textEvent)
    {
        var bytes = new byte[SDL.SDL_TEXTINPUTEVENT_TEXT_SIZE];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = textEvent.text[index];
        }

        var zeroIndex = Array.IndexOf(bytes, (byte)0);
        var length = zeroIndex >= 0 ? zeroIndex : bytes.Length;
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(bytes, 0, length);
    }
}
