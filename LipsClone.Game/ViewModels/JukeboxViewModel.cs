using System.Collections.ObjectModel;
using LipsClone.Game.Models;
using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class JukeboxViewModel : ViewModelBase
{
    private readonly JukeboxService _jukeboxService;
    private string _searchText = string.Empty;
    private SongCardViewModel? _selectedSong;
    private string _currentLyric = "Press play to begin.";
    private string _nextLyric = "The next lyric will appear here.";
    private string _playbackMediaStatus = "Linked media will open in your system player when available.";
    private double _playbackProgress;
    private bool _isPlaying;
    private bool _isEndPause;

    public JukeboxViewModel(JukeboxService jukeboxService, NavigationService navigationService)
    {
        _jukeboxService = jukeboxService;
        Songs = new ObservableCollection<SongCardViewModel>();
        RefreshSongs();
        _selectedSong = Songs.FirstOrDefault();

        if (_selectedSong is not null)
        {
            _jukeboxService.SelectSong(_selectedSong.Song);
        }

        WatchCommand = new RelayCommand(async () => await _jukeboxService.WatchSelectedSongAsync(), () => SelectedSong is not null);
        StopCommand = new RelayCommand(_jukeboxService.StopPlayback, () => IsPlaying);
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
        _jukeboxService.LibraryChanged += (_, _) =>
        {
            RefreshSongs();
            RaisePropertyChanged(nameof(SongCountText));
        };
        _jukeboxService.PlaybackChanged += (_, playbackState) => ApplyPlaybackState(playbackState);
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
                RaisePropertyChanged(nameof(SongCountText));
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

    public string SongCountText => $"{Songs.Count} songs loaded in memory";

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

    public string CurrentLyric
    {
        get => _currentLyric;
        private set => SetProperty(ref _currentLyric, value);
    }

    public string NextLyric
    {
        get => _nextLyric;
        private set => SetProperty(ref _nextLyric, value);
    }

    public string PlaybackMediaStatus
    {
        get => _playbackMediaStatus;
        private set => SetProperty(ref _playbackMediaStatus, value);
    }

    public double PlaybackProgress
    {
        get => _playbackProgress;
        private set => SetProperty(ref _playbackProgress, value);
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                WatchCommand.RaiseCanExecuteChanged();
                StopCommand.RaiseCanExecuteChanged();
                RaisePropertyChanged(nameof(PlaybackStatusText));
            }
        }
    }

    public bool IsEndPause
    {
        get => _isEndPause;
        private set
        {
            if (SetProperty(ref _isEndPause, value))
            {
                RaisePropertyChanged(nameof(PlaybackStatusText));
            }
        }
    }

    public string PlaybackStatusText => !IsPlaying
        ? "Ready to play"
        : IsEndPause
            ? "Ending pause"
            : "Now playing";

    public RelayCommand WatchCommand { get; }

    public RelayCommand StopCommand { get; }

    public RelayCommand BackCommand { get; }

    private void RefreshSongs()
    {
        var selectedSongModel = _jukeboxService.SelectedSong;
        Songs.Clear();

        IEnumerable<Song> songs = _jukeboxService.SongLibrary.Songs;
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

        _selectedSong = selectedSongModel is null
            ? Songs.FirstOrDefault()
            : Songs.FirstOrDefault(viewModel => viewModel.Song == selectedSongModel);

        RaisePropertyChanged(nameof(SelectedSong));
    }

    private void ApplyPlaybackState(JukeboxPlaybackState playbackState)
    {
        IsPlaying = playbackState.IsPlaying;
        IsEndPause = playbackState.IsEndPause;
        CurrentLyric = string.IsNullOrWhiteSpace(playbackState.CurrentLyric) ? "..." : playbackState.CurrentLyric;
        NextLyric = string.IsNullOrWhiteSpace(playbackState.NextLyric) ? "No upcoming lyric" : playbackState.NextLyric;
        PlaybackMediaStatus = playbackState.MediaStatus;
        PlaybackProgress = playbackState.Progress;
    }
}
