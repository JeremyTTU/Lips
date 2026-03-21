using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class PlayerCountViewModel : ViewModelBase
{
    private readonly PlayerProfileService _playerProfileService;
    private int _selectedPlayerCount;

    public PlayerCountViewModel(PlayerProfileService playerProfileService, NavigationService navigationService, NotificationService notificationService)
    {
        _playerProfileService = playerProfileService;
        _selectedPlayerCount = playerProfileService.PlayerCount;

        ChooseOnePlayerCommand = new RelayCommand(() => SelectedPlayerCount = 1);
        ChooseTwoPlayersCommand = new RelayCommand(() => SelectedPlayerCount = 2);
        ContinueCommand = new RelayCommand(() =>
        {
            _playerProfileService.SetPlayerCount(SelectedPlayerCount);
            notificationService.Publish($"Setting up {SelectedPlayerCount} player{(SelectedPlayerCount == 1 ? string.Empty : "s")} for the next song.");
            navigationService.Navigate(AppScreen.PlayerSetup);
        });
        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.MainMenu));
    }

    public int SelectedPlayerCount
    {
        get => _selectedPlayerCount;
        set
        {
            if (SetProperty(ref _selectedPlayerCount, Math.Clamp(value, 1, 2)))
            {
                RaisePropertyChanged(nameof(SelectionSummary));
            }
        }
    }

    public string SelectionSummary => SelectedPlayerCount == 2
        ? "Two mics, two names, shared spotlight."
        : "One mic, one name, all eyes on the lead singer.";

    public RelayCommand ChooseOnePlayerCommand { get; }

    public RelayCommand ChooseTwoPlayersCommand { get; }

    public RelayCommand ContinueCommand { get; }

    public RelayCommand BackCommand { get; }
}
