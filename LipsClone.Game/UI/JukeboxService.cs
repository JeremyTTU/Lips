using System.Diagnostics;
using LipsClone.Game.Models;
using LipsClone.Game.Services;

namespace LipsClone.Game.UI;

public sealed class JukeboxService
{
    private readonly SongMemoryStore _songMemoryStore;
    private readonly NotificationService _notificationService;
    private CancellationTokenSource? _playbackCts;
    private JukeboxPlaybackState _playbackState = JukeboxPlaybackState.Empty;

    public JukeboxService(SongMemoryStore songMemoryStore, NotificationService notificationService)
    {
        _songMemoryStore = songMemoryStore;
        _notificationService = notificationService;
        SelectedSong = songMemoryStore.CurrentLibrary.Songs.FirstOrDefault();

        _songMemoryStore.SongsChanged += (_, _) =>
        {
            if (!_songMemoryStore.CurrentLibrary.Songs.Contains(SelectedSong))
            {
                SelectedSong = _songMemoryStore.CurrentLibrary.Songs.FirstOrDefault();
            }

            LibraryChanged?.Invoke(this, EventArgs.Empty);
            SongChanged?.Invoke(this, SelectedSong);
        };
    }

    public event EventHandler<Song?>? SongChanged;
    public event EventHandler? LibraryChanged;
    public event EventHandler<JukeboxPlaybackState>? PlaybackChanged;

    public SongMemoryStore SongMemoryStore => _songMemoryStore;

    public SongLibrary SongLibrary => _songMemoryStore.CurrentLibrary;

    public Song? SelectedSong { get; private set; }

    public JukeboxPlaybackState PlaybackState => _playbackState;

    public void SelectSong(Song? song)
    {
        if (SelectedSong == song)
        {
            return;
        }

        StopPlayback();
        SelectedSong = song;
        SongChanged?.Invoke(this, song);

        if (song is not null)
        {
            _notificationService.Publish($"Focused '{song.Title}' in the jukebox.");
        }
    }

    public async Task WatchSelectedSongAsync()
    {
        if (SelectedSong is null)
        {
            _notificationService.Publish("No song is selected in the jukebox.");
            return;
        }

        StopPlayback();

        _playbackCts = new CancellationTokenSource();
        var cancellationToken = _playbackCts.Token;
        var song = SelectedSong;
        var mediaPath = ResolvePlayableMedia(song);
        var launchedExternalMedia = TryLaunchMedia(mediaPath);
        var duration = song.Duration;

        _notificationService.Publish($"Now playing '{song.Title}' in the jukebox.");

        try
        {
            var start = DateTime.UtcNow;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var elapsed = DateTime.UtcNow - start;
                if (elapsed >= duration)
                {
                    break;
                }

                PublishPlaybackState(song, elapsed, duration, launchedExternalMedia, false);
                await Task.Delay(100, cancellationToken);
            }

            PublishPlaybackState(song, duration, duration, launchedExternalMedia, true);
            _notificationService.Publish($"'{song.Title}' reached the end. Holding on the ending for a moment.");
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            UpdatePlaybackState(JukeboxPlaybackState.Empty);
        }
    }

    public void StopPlayback()
    {
        if (_playbackCts is null)
        {
            return;
        }

        _playbackCts.Cancel();
        _playbackCts.Dispose();
        _playbackCts = null;
        UpdatePlaybackState(JukeboxPlaybackState.Empty);
    }

    private void PublishPlaybackState(Song song, TimeSpan position, TimeSpan duration, bool launchedExternalMedia, bool isEndPause)
    {
        var currentWindow = song.PitchWindows
            .LastOrDefault(window => window.StartTime <= position && window.StartTime + window.Duration >= position);
        var nextWindow = song.PitchWindows
            .FirstOrDefault(window => window.StartTime > position);

        var mediaStatus = launchedExternalMedia
            ? "Opened the linked media file in your system player while the jukebox tracks lyrics here."
            : "No linked media file was found, so the jukebox is running a lyric-only preview.";

        UpdatePlaybackState(new JukeboxPlaybackState(
            true,
            isEndPause,
            position,
            duration,
            currentWindow?.Lyric ?? string.Empty,
            nextWindow?.Lyric ?? string.Empty,
            mediaStatus,
            launchedExternalMedia));
    }

    private void UpdatePlaybackState(JukeboxPlaybackState playbackState)
    {
        _playbackState = playbackState;
        PlaybackChanged?.Invoke(this, playbackState);
    }

    private static string? ResolvePlayableMedia(Song song)
    {
        var videoPath = song.MediaAssets.BackgroundVideoPath;
        if (!string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath))
        {
            return videoPath;
        }

        var audioPath = song.MediaAssets.AudioFilePath;
        if (!string.IsNullOrWhiteSpace(audioPath) && File.Exists(audioPath))
        {
            return audioPath;
        }

        return null;
    }

    private static bool TryLaunchMedia(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = mediaPath,
                UseShellExecute = true
            };

            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
