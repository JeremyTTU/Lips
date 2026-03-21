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
        JukeboxService jukeboxService,
        NotificationService notificationService)
    {
        _navigationService = navigationService;

        StartScreen = new StartScreenViewModel(navigationService, notificationService);
        MainMenu = new MainMenuViewModel(navigationService, notificationService, () => CloseRequested?.Invoke(this, EventArgs.Empty));
        Settings = new SettingsViewModel(settingsService, navigationService, notificationService);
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
    }
}
