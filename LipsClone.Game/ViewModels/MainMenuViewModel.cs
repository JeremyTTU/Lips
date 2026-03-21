using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class MainMenuViewModel : ViewModelBase
{
    public MainMenuViewModel(
        NavigationService navigationService,
        NotificationService notificationService,
        Action requestClose)
    {
        StartSingingCommand = new RelayCommand(() =>
        {
            notificationService.Publish("Choose how many players are joining the performance.");
            navigationService.Navigate(AppScreen.PlayerCount);
        });

        OpenJukeboxCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.Jukebox));
        OpenSettingsCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.Settings));
        OpenAboutCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.About));
        ExitCommand = new RelayCommand(requestClose);
    }

    public RelayCommand StartSingingCommand { get; }

    public RelayCommand OpenJukeboxCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public RelayCommand OpenAboutCommand { get; }

    public RelayCommand ExitCommand { get; }
}
