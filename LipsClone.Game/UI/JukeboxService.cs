using System.Diagnostics;
using LipsClone.Game.Models;
using LipsClone.Game.Services;

namespace LipsClone.Game.UI;

public sealed class JukeboxService
{
    private readonly SongMemoryStore _songMemoryStore;
    private readonly NotificationService _notificationService;
    private readonly Random _random = new();
    private CancellationTokenSource? _playbackCts;
    private Process? _previewProcess;
    private Process? _menuMusicProcess;
    private DateTime _nextMenuMusicAttemptUtc = DateTime.MinValue;
    private JukeboxPlaybackState _playbackState = JukeboxPlaybackState.Empty;
    private bool _isPreviewEnabled;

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
        StopPreview();
        SelectedSong = song;
        SongChanged?.Invoke(this, song);

        if (song is not null)
        {
            _notificationService.Publish($"Focused '{song.Title}' in the jukebox.");
            if (_isPreviewEnabled)
            {
                StartPreview(song);
            }
        }
    }

    public void SetPreviewEnabled(bool enabled)
    {
        if (_isPreviewEnabled == enabled)
        {
            return;
        }

        _isPreviewEnabled = enabled;
        if (!enabled)
        {
            StopPreview();
        }
        else if (SelectedSong is not null)
        {
            StartPreview(SelectedSong);
        }
    }

    public async Task WatchSelectedSongAsync()
    {
        if (SelectedSong is null)
        {
            _notificationService.Publish("No song is selected in the jukebox.");
            return;
        }

        StopPreview();
        StopPlayback();

        var playbackCts = new CancellationTokenSource();
        _playbackCts = playbackCts;
        var cancellationToken = playbackCts.Token;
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
            if (ReferenceEquals(_playbackCts, playbackCts))
            {
                _playbackCts.Dispose();
                _playbackCts = null;
            }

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

    public void StopPreview()
    {
        if (_previewProcess is null)
        {
            return;
        }

        try
        {
            if (!_previewProcess.HasExited)
            {
                _previewProcess.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort shutdown.
        }
        finally
        {
            _previewProcess.Dispose();
            _previewProcess = null;
        }
    }

    public void UpdateMenuMusic(bool shouldPlay)
    {
        if (!shouldPlay)
        {
            StopMenuMusic();
            return;
        }

        if (_playbackCts is not null || _previewProcess is { HasExited: false })
        {
            StopMenuMusic();
            return;
        }

        if (_menuMusicProcess is { HasExited: false })
        {
            return;
        }

        if (_menuMusicProcess is not null)
        {
            _menuMusicProcess.Dispose();
            _menuMusicProcess = null;
        }

        if (DateTime.UtcNow < _nextMenuMusicAttemptUtc)
        {
            return;
        }

        StartRandomMenuMusic();
    }

    public void StopMenuMusic()
    {
        if (_menuMusicProcess is null)
        {
            return;
        }

        try
        {
            if (!_menuMusicProcess.HasExited)
            {
                _menuMusicProcess.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort shutdown.
        }
        finally
        {
            _menuMusicProcess.Dispose();
            _menuMusicProcess = null;
        }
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

    private void StartPreview(Song song)
    {
        StopPreview();

        var mediaPath = ResolvePlayableMedia(song);
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return;
        }

        var ffplayPath = SdlFfmpegRuntimeState.FfplayExecutablePath;
        if (!string.IsNullOrWhiteSpace(ffplayPath) && File.Exists(ffplayPath))
        {
            try
            {
                _previewProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = ffplayPath,
                    Arguments = $"-nodisp -autoexit -loglevel quiet -ss 00:00:20 -t 12 \"{mediaPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                    CreateNoWindow = true
                });
                return;
            }
            catch
            {
                // Fall through to afplay.
            }
        }

        try
        {
            _previewProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/afplay",
                Arguments = $"\"{mediaPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            _previewProcess = null;
        }
    }

    private void StartRandomMenuMusic()
    {
        var playableSongs = _songMemoryStore.CurrentLibrary.Songs
            .Select(song => new { Song = song, MediaPath = ResolvePlayableMedia(song) })
            .Where(item => !string.IsNullOrWhiteSpace(item.MediaPath) && File.Exists(item.MediaPath))
            .ToArray();
        if (playableSongs.Length == 0)
        {
            return;
        }

        var selection = playableSongs[_random.Next(playableSongs.Length)];
        _menuMusicProcess = TryStartBackgroundAudio(selection.MediaPath!);
        if (_menuMusicProcess is not null)
        {
            _notificationService.Publish($"Menu music: {selection.Song.Title}");
            _nextMenuMusicAttemptUtc = DateTime.UtcNow.AddSeconds(2);
            return;
        }

        _nextMenuMusicAttemptUtc = DateTime.UtcNow.AddSeconds(5);
    }

    private static Process? TryStartBackgroundAudio(string mediaPath)
    {
        var ffplayPath = SdlFfmpegRuntimeState.FfplayExecutablePath;
        if (!string.IsNullOrWhiteSpace(ffplayPath) && File.Exists(ffplayPath))
        {
            try
            {
                return Process.Start(new ProcessStartInfo
                {
                    FileName = ffplayPath,
                    Arguments = $"-nodisp -autoexit -loglevel quiet -volume 20 \"{mediaPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                    CreateNoWindow = true
                });
            }
            catch
            {
                // Fall through to afplay.
            }
        }

        try
        {
            return Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/afplay",
                Arguments = $"-v 0.2 \"{mediaPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            return null;
        }
    }
}
