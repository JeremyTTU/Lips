using Avalonia.Threading;
using LipsClone.Game.Services;
using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class GameplayViewModel : ViewModelBase, INavigationAware, IDisposable
{
    private readonly NavigationService _navigationService;
    private readonly NotificationService _notificationService;
    private readonly PerformanceSessionService _performanceSessionService;
    private readonly PlayerProfileService _playerProfileService;
    private readonly SdlFfmpegGameplayRunner _gameplayRunner;
    private string _mediaBackendStatus;
    private bool _launched;

    public GameplayViewModel(
        NavigationService navigationService,
        NotificationService notificationService,
        PerformanceSessionService performanceSessionService,
        PlayerProfileService playerProfileService)
    {
        _navigationService = navigationService;
        _notificationService = notificationService;
        _performanceSessionService = performanceSessionService;
        _playerProfileService = playerProfileService;
        _gameplayRunner = new SdlFfmpegGameplayRunner();
        _gameplayRunner.StatusChanged += OnRunnerStatusChanged;
        _gameplayRunner.Completed += OnRunnerCompleted;

        _mediaBackendStatus = "SDL + FFmpeg gameplay renderer is standing by.";

        BackCommand = new RelayCommand(() =>
        {
            StopSession();
            _navigationService.Navigate(AppScreen.MainMenu);
        });
    }

    public string MediaBackendStatus
    {
        get => _mediaBackendStatus;
        private set => SetProperty(ref _mediaBackendStatus, value);
    }

    public RelayCommand BackCommand { get; }

    public void OnNavigatedTo()
    {
        var song = _performanceSessionService.SelectedSong;
        if (song is null)
        {
            _notificationService.Publish("No song is selected for gameplay yet.");
            _navigationService.Navigate(AppScreen.SongBrowse);
            return;
        }

        if (_launched)
        {
            return;
        }

        _launched = true;
        MediaBackendStatus = "Launching the SDL + FFmpeg gameplay window.";
        _notificationService.Publish($"Opening '{song.Title}' in the SDL + FFmpeg gameplay renderer.");

        _gameplayRunner.Start(new GameplayLaunchContext
        {
            Song = song,
            PlayerOneName = string.IsNullOrWhiteSpace(_playerProfileService.PlayerOneName) ? "PLAYER 1" : _playerProfileService.PlayerOneName.ToUpperInvariant(),
            PlayerTwoName = string.IsNullOrWhiteSpace(_playerProfileService.PlayerTwoName) ? "PLAYER 2" : _playerProfileService.PlayerTwoName.ToUpperInvariant(),
            ShowPlayerTwo = _playerProfileService.PlayerCount == 2
        });
    }

    public void OnNavigatedFrom()
    {
        StopSession();
    }

    public void Dispose()
    {
        StopSession();
        _gameplayRunner.StatusChanged -= OnRunnerStatusChanged;
        _gameplayRunner.Completed -= OnRunnerCompleted;
        _gameplayRunner.Dispose();
    }

    private void StopSession()
    {
        _launched = false;
        _gameplayRunner.Stop();
    }

    private void OnRunnerStatusChanged(object? sender, string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            MediaBackendStatus = message;
            _notificationService.Publish(message);
        });
    }

    private void OnRunnerCompleted(object? sender, EventArgs eventArgs)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _launched = false;
            MediaBackendStatus = "SDL gameplay window closed. Returning to the menu.";
            _notificationService.Publish(MediaBackendStatus);
            _navigationService.Navigate(AppScreen.MainMenu);
        });
    }
}
