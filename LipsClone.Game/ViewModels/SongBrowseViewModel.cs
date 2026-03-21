using System.Collections.ObjectModel;
using LipsClone.Game.Models;
using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class SongBrowseViewModel : ViewModelBase
{
    private readonly PerformanceSessionService _performanceSessionService;
    private readonly JukeboxService _jukeboxService;
    private readonly NotificationService _notificationService;
    private string _searchText = string.Empty;
    private SongCardViewModel? _selectedSong;

    public SongBrowseViewModel(
        PerformanceSessionService performanceSessionService,
        JukeboxService jukeboxService,
        NavigationService navigationService,
        NotificationService notificationService)
    {
        _performanceSessionService = performanceSessionService;
        _jukeboxService = jukeboxService;
        _notificationService = notificationService;

        Songs = new ObservableCollection<SongCardViewModel>();
        BrowseSongCommand = new RelayCommand(() =>
        {
            if (SelectedSong is null)
            {
                return;
            }

            _performanceSessionService.SelectSong(SelectedSong.Song);
            _jukeboxService.SelectSong(SelectedSong.Song);
            _notificationService.Publish($"Selected '{SelectedSong.Title}' for the singing session. Opening gameplay.");
            navigationService.Navigate(AppScreen.Gameplay);
        }, () => SelectedSong is not null);

        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.PlayerSetup));
        RefreshSongs();
    }

    public ObservableCollection<SongCardViewModel> Songs { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                RefreshSongs();
            }
        }
    }

    public SongCardViewModel? SelectedSong
    {
        get => _selectedSong;
        set
        {
            if (SetProperty(ref _selectedSong, value))
            {
                BrowseSongCommand.RaiseCanExecuteChanged();
                RaisePropertyChanged(nameof(SelectedSongTitle));
                RaisePropertyChanged(nameof(SelectedSongArtist));
                RaisePropertyChanged(nameof(SelectedSongDetails));
            }
        }
    }

    public string SelectedSongTitle => SelectedSong?.Title ?? "Pick a song for the singers";

    public string SelectedSongArtist => SelectedSong?.Artist ?? "No song selected";

    public string SelectedSongDetails => SelectedSong is null
        ? "Browse the in-memory song library and pick a performance track."
        : $"{SelectedSong.NoteCount} notes | UltraStar: {SelectedSong.UltraStarName} | Audio: {SelectedSong.AudioName}";

    public string SongCountText => $"{Songs.Count} matching songs";

    public RelayCommand BrowseSongCommand { get; }

    public RelayCommand BackCommand { get; }

    private void RefreshSongs()
    {
        var existingSong = _selectedSong?.Song;
        Songs.Clear();

        IEnumerable<Song> songs = _performanceSessionService.SongLibrary.Songs;
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            songs = songs.Where(song =>
                song.Title.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                song.Artist.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var song in songs)
        {
            Songs.Add(new SongCardViewModel(song));
        }

        SelectedSong = existingSong is null
            ? Songs.FirstOrDefault()
            : Songs.FirstOrDefault(viewModel => viewModel.Song == existingSong) ?? Songs.FirstOrDefault();

        RaisePropertyChanged(nameof(SongCountText));
    }
}
