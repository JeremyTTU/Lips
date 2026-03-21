using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class StartScreenViewModel : ViewModelBase
{
    public StartScreenViewModel(NavigationService navigationService, NotificationService notificationService)
    {
        ContinueCommand = new RelayCommand(() =>
        {
            notificationService.Publish("Welcome backstage. Stepping into the main menu.");
            navigationService.Navigate(AppScreen.MainMenu);
        });
    }

    public RelayCommand ContinueCommand { get; }
}
