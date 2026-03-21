using System.Collections.ObjectModel;
using LipsClone.Game.Models;
using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class JukeboxViewModel : ViewModelBase
{
    private readonly JukeboxService _jukeboxService;
    private SongCardViewModel? _selectedSong;

    public JukeboxViewModel(JukeboxService jukeboxService, NavigationService navigationService)
    {
        _jukeboxService = jukeboxService;
        Songs = new ObservableCollection<SongCardViewModel>(jukeboxService.SongLibrary.Songs.Select(static song => new SongCardViewModel(song)));
        _selectedSong = Songs.FirstOrDefault();

        if (_selectedSong is not null)
        {
            _jukeboxService.SelectSong(_selectedSong.Song);
        }

        WatchCommand = new RelayCommand(() => _jukeboxService.WatchSelectedSong(), () => SelectedSong is not null);
        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.MainMenu));

        _jukeboxService.SongChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(SelectedSong));
            RaisePropertyChanged(nameof(SelectedSongTitle));
            RaisePropertyChanged(nameof(SelectedSongArtist));
            RaisePropertyChanged(nameof(SelectedSongMediaStatus));
            RaisePropertyChanged(nameof(SelectedSongDetails));
            RaisePropertyChanged(nameof(SelectedSongModel));
        };
    }

    public ObservableCollection<SongCardViewModel> Songs { get; }

    public SongCardViewModel? SelectedSong
    {
        get => _selectedSong;
        set
        {
            if (SetProperty(ref _selectedSong, value))
            {
                _jukeboxService.SelectSong(value?.Song);
                WatchCommand.RaiseCanExecuteChanged();
                RaisePropertyChanged(nameof(SelectedSongTitle));
                RaisePropertyChanged(nameof(SelectedSongArtist));
                RaisePropertyChanged(nameof(SelectedSongMediaStatus));
                RaisePropertyChanged(nameof(SelectedSongDetails));
                RaisePropertyChanged(nameof(SelectedSongModel));
            }
        }
    }

    public Song? SelectedSongModel => SelectedSong?.Song;

    public string SelectedSongTitle => SelectedSong?.Title ?? "Select a song";

    public string SelectedSongArtist => SelectedSong?.Artist ?? "No artist loaded";

    public string SelectedSongMediaStatus =>
        SelectedSong is null
            ? "No song selected."
            : SelectedSong.HasBackgroundVideo
                ? $"Background video: {SelectedSong.BackgroundVideoName}"
                : "Background video: not assigned";

    public string SelectedSongDetails =>
        SelectedSong is null
            ? "Choose a track to inspect its UltraStar note map and media files."
            : $"{SelectedSong.NoteCount} notes | UltraStar: {SelectedSong.UltraStarName} | Audio: {SelectedSong.AudioName}";

    public RelayCommand WatchCommand { get; }

    public RelayCommand BackCommand { get; }
}
