using LipsClone.Game.Models;
using LipsClone.Game.Services;

namespace LipsClone.Game.UI;

public sealed class JukeboxService
{
    private readonly NotificationService _notificationService;

    public JukeboxService(SongLibrary songLibrary, NotificationService notificationService)
    {
        SongLibrary = songLibrary;
        _notificationService = notificationService;
        SelectedSong = songLibrary.Songs.FirstOrDefault();
    }

    public event EventHandler<Song?>? SongChanged;

    public SongLibrary SongLibrary { get; }

    public Song? SelectedSong { get; private set; }

    public void SelectSong(Song? song)
    {
        if (SelectedSong == song)
        {
            return;
        }

        SelectedSong = song;
        SongChanged?.Invoke(this, song);

        if (song is not null)
        {
            _notificationService.Publish($"Focused '{song.Title}' in the jukebox.");
        }
    }

    public void WatchSelectedSong()
    {
        if (SelectedSong is null)
        {
            _notificationService.Publish("No song is selected in the jukebox.");
            return;
        }

        var videoPath = SelectedSong.MediaAssets.BackgroundVideoPath;
        if (string.IsNullOrWhiteSpace(videoPath))
        {
            _notificationService.Publish($"'{SelectedSong.Title}' does not have a background video configured yet.");
            return;
        }

        if (!File.Exists(videoPath))
        {
            _notificationService.Publish($"Background video is wired to {Path.GetFileName(videoPath)}, but the MP4 file is not in the assets folder yet.");
            return;
        }

        _notificationService.Publish($"Now watching '{SelectedSong.Title}'. Video playback hook is ready for the real player integration.");
    }
}
