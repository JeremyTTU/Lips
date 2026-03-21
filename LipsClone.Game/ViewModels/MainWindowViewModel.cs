using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase
{
    private readonly NavigationService _navigationService;
    private object _currentScreen;
    private string _currentScreenTitle;
    private string _statusMessage;

    public MainWindowViewModel(
        NavigationService navigationService,
        SettingsService settingsService,
        PlayerProfileService playerProfileService,
        PerformanceSessionService performanceSessionService,
        JukeboxService jukeboxService,
        NotificationService notificationService)
    {
        _navigationService = navigationService;

        StartScreen = new StartScreenViewModel(navigationService, notificationService);
        MainMenu = new MainMenuViewModel(navigationService, notificationService, () => CloseRequested?.Invoke(this, EventArgs.Empty));
        PlayerCount = new PlayerCountViewModel(playerProfileService, navigationService, notificationService);
        PlayerSetup = new PlayerSetupViewModel(playerProfileService, navigationService, notificationService);
        SongBrowse = new SongBrowseViewModel(performanceSessionService, jukeboxService, navigationService, notificationService);
        Gameplay = new GameplayViewModel(navigationService, notificationService, performanceSessionService, playerProfileService);
        Settings = new SettingsViewModel(settingsService, jukeboxService.SongMemoryStore, navigationService, notificationService);
        Jukebox = new JukeboxViewModel(jukeboxService, navigationService);
        About = new AboutViewModel(navigationService);

        _currentScreen = StartScreen;
        _currentScreenTitle = "Start Screen";
        _statusMessage = "Boot sequence complete. Press Enter on the start screen to step into the menu.";

        _navigationService.ScreenChanged += (_, screen) => ApplyScreen(screen);
        notificationService.NotificationPublished += (_, message) =>
        {
            StatusMessage = message;
        };
    }

    public event EventHandler? CloseRequested;

    public StartScreenViewModel StartScreen { get; }

    public MainMenuViewModel MainMenu { get; }

    public PlayerCountViewModel PlayerCount { get; }

    public PlayerSetupViewModel PlayerSetup { get; }

    public SongBrowseViewModel SongBrowse { get; }

    public GameplayViewModel Gameplay { get; }

    public SettingsViewModel Settings { get; }

    public JukeboxViewModel Jukebox { get; }

    public AboutViewModel About { get; }

    public object CurrentScreen
    {
        get => _currentScreen;
        private set => SetProperty(ref _currentScreen, value);
    }

    public string CurrentScreenTitle
    {
        get => _currentScreenTitle;
        private set => SetProperty(ref _currentScreenTitle, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    private void ApplyScreen(AppScreen screen)
    {
        if (CurrentScreen is INavigationAware previous)
        {
            previous.OnNavigatedFrom();
        }

        switch (screen)
        {
            case AppScreen.Start:
                CurrentScreen = StartScreen;
                CurrentScreenTitle = "Start Screen";
                break;
            case AppScreen.MainMenu:
                CurrentScreen = MainMenu;
                CurrentScreenTitle = "Main Menu";
                break;
            case AppScreen.PlayerCount:
                CurrentScreen = PlayerCount;
                CurrentScreenTitle = "Players";
                break;
            case AppScreen.PlayerSetup:
                CurrentScreen = PlayerSetup;
                CurrentScreenTitle = "Player Names";
                break;
            case AppScreen.SongBrowse:
                CurrentScreen = SongBrowse;
                CurrentScreenTitle = "Browse Songs";
                break;
            case AppScreen.Gameplay:
                CurrentScreen = Gameplay;
                CurrentScreenTitle = "Gameplay";
                break;
            case AppScreen.Settings:
                CurrentScreen = Settings;
                CurrentScreenTitle = "Settings";
                break;
            case AppScreen.Jukebox:
                CurrentScreen = Jukebox;
                CurrentScreenTitle = "Jukebox";
                break;
            case AppScreen.About:
                CurrentScreen = About;
                CurrentScreenTitle = "About";
                break;
        }

        if (CurrentScreen is INavigationAware current)
        {
            current.OnNavigatedTo();
        }
    }
}
