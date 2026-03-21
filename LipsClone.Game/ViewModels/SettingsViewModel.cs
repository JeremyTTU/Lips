using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly SettingsService _settingsService;

    public SettingsViewModel(SettingsService settingsService, NavigationService navigationService, NotificationService notificationService)
    {
        _settingsService = settingsService;
        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.MainMenu));
        _settingsService.SettingsChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(MasterVolume));
            RaisePropertyChanged(nameof(BackingTrackVolume));
            RaisePropertyChanged(nameof(VideoBrightness));
            RaisePropertyChanged(nameof(ShowPitchGuide));
            notificationService.Publish("Settings updated.");
        };
    }

    public double MasterVolume
    {
        get => _settingsService.MasterVolume;
        set => _settingsService.UpdateMasterVolume(value);
    }

    public double BackingTrackVolume
    {
        get => _settingsService.BackingTrackVolume;
        set => _settingsService.UpdateBackingTrackVolume(value);
    }

    public double VideoBrightness
    {
        get => _settingsService.VideoBrightness;
        set => _settingsService.UpdateVideoBrightness(value);
    }

    public bool ShowPitchGuide
    {
        get => _settingsService.ShowPitchGuide;
        set => _settingsService.UpdateShowPitchGuide(value);
    }

    public RelayCommand BackCommand { get; }
}
