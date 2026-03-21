using System.Collections.ObjectModel;
using LipsClone.Game.Services;
using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly SettingsService _settingsService;
    private readonly SongMemoryStore _songMemoryStore;
    private readonly NotificationService _notificationService;
    private ResolutionOption? _selectedResolution;
    private bool _isReloadingSongs;

    public SettingsViewModel(
        SettingsService settingsService,
        SongMemoryStore songMemoryStore,
        NavigationService navigationService,
        NotificationService notificationService)
    {
        _settingsService = settingsService;
        _songMemoryStore = songMemoryStore;
        _notificationService = notificationService;
        _selectedResolution = settingsService.SelectedResolution;
        ResolutionOptions = new ObservableCollection<ResolutionOption>(settingsService.ResolutionOptions);
        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.MainMenu));
        ReloadSongsCommand = new RelayCommand(async () => await ReloadSongsAsync(), () => !IsReloadingSongs);
        _settingsService.SettingsChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(SelectedResolution));
            RaisePropertyChanged(nameof(IsFullscreen));
            RaisePropertyChanged(nameof(MasterVolume));
            RaisePropertyChanged(nameof(VoicesVolume));
            RaisePropertyChanged(nameof(PlaybackVolume));
            notificationService.Publish("Settings updated.");
        };
    }

    public ObservableCollection<ResolutionOption> ResolutionOptions { get; }

    public ResolutionOption? SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (SetProperty(ref _selectedResolution, value) && value is not null)
            {
                _settingsService.UpdateResolution(value);
            }
        }
    }

    public bool IsFullscreen
    {
        get => _settingsService.IsFullscreen;
        set => _settingsService.UpdateFullscreen(value);
    }

    public double MasterVolume
    {
        get => _settingsService.MasterVolume;
        set => _settingsService.UpdateMasterVolume(value);
    }

    public double VoicesVolume
    {
        get => _settingsService.VoicesVolume;
        set => _settingsService.UpdateVoicesVolume(value);
    }

    public double PlaybackVolume
    {
        get => _settingsService.PlaybackVolume;
        set => _settingsService.UpdatePlaybackVolume(value);
    }

    public bool IsReloadingSongs
    {
        get => _isReloadingSongs;
        private set
        {
            if (SetProperty(ref _isReloadingSongs, value))
            {
                ReloadSongsCommand.RaiseCanExecuteChanged();
                RaisePropertyChanged(nameof(ReloadSongsButtonText));
            }
        }
    }

    public RelayCommand BackCommand { get; }

    public RelayCommand ReloadSongsCommand { get; }

    public string ReloadSongsButtonText => IsReloadingSongs ? "Reloading Songs..." : "Reload Songs";

    private async Task ReloadSongsAsync()
    {
        IsReloadingSongs = true;
        _notificationService.Publish("Reloading the song library from disk.");

        try
        {
            await _songMemoryStore.ReloadAsync();
            _notificationService.Publish($"Reloaded {_songMemoryStore.CurrentLibrary.Songs.Count} songs into memory.");
        }
        catch (Exception exception)
        {
            _notificationService.Publish($"Song reload failed: {exception.Message}");
        }
        finally
        {
            IsReloadingSongs = false;
        }
    }
}
