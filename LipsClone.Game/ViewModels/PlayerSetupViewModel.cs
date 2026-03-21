using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class PlayerSetupViewModel : ViewModelBase
{
    private readonly PlayerProfileService _playerProfileService;
    private string _playerOneName;
    private string _playerTwoName;

    public PlayerSetupViewModel(PlayerProfileService playerProfileService, NavigationService navigationService, NotificationService notificationService)
    {
        _playerProfileService = playerProfileService;
        _playerOneName = string.IsNullOrWhiteSpace(playerProfileService.PlayerOneName) ? "Player One" : playerProfileService.PlayerOneName;
        _playerTwoName = string.IsNullOrWhiteSpace(playerProfileService.PlayerTwoName) ? "Player Two" : playerProfileService.PlayerTwoName;

        SaveCommand = new RelayCommand(() =>
        {
            _playerProfileService.SaveNames(PlayerOneName, PlayerCount == 2 ? PlayerTwoName : null);
            notificationService.Publish($"Players ready: {_playerProfileService.Summary}. Browse a song for the singing session.");
            navigationService.Navigate(AppScreen.SongBrowse);
        }, CanSave);

        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.PlayerCount));
        _playerProfileService.PlayersChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(PlayerCount));
            RaisePropertyChanged(nameof(ShowSecondPlayer));
            SaveCommand.RaiseCanExecuteChanged();
        };
    }

    public int PlayerCount => _playerProfileService.PlayerCount;

    public bool ShowSecondPlayer => PlayerCount == 2;

    public string PlayerOneName
    {
        get => _playerOneName;
        set
        {
            if (SetProperty(ref _playerOneName, value))
            {
                SaveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string PlayerTwoName
    {
        get => _playerTwoName;
        set
        {
            if (SetProperty(ref _playerTwoName, value))
            {
                SaveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public RelayCommand SaveCommand { get; }

    public RelayCommand BackCommand { get; }

    private bool CanSave()
    {
        if (string.IsNullOrWhiteSpace(PlayerOneName))
        {
            return false;
        }

        return PlayerCount == 1 || !string.IsNullOrWhiteSpace(PlayerTwoName);
    }
}
