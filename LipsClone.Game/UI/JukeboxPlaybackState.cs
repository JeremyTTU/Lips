namespace LipsClone.Game.UI;

public sealed class JukeboxPlaybackState
{
    public static JukeboxPlaybackState Empty { get; } = new(false, false, TimeSpan.Zero, TimeSpan.Zero, string.Empty, string.Empty, string.Empty, false);

    public JukeboxPlaybackState(
        bool isPlaying,
        bool isEndPause,
        TimeSpan position,
        TimeSpan duration,
        string currentLyric,
        string nextLyric,
        string mediaStatus,
        bool launchedExternalMedia)
    {
        IsPlaying = isPlaying;
        IsEndPause = isEndPause;
        Position = position;
        Duration = duration;
        CurrentLyric = currentLyric;
        NextLyric = nextLyric;
        MediaStatus = mediaStatus;
        LaunchedExternalMedia = launchedExternalMedia;
    }

    public bool IsPlaying { get; }

    public bool IsEndPause { get; }

    public TimeSpan Position { get; }

    public TimeSpan Duration { get; }

    public string CurrentLyric { get; }

    public string NextLyric { get; }

    public string MediaStatus { get; }

    public bool LaunchedExternalMedia { get; }

    public double Progress => Duration <= TimeSpan.Zero
        ? 0
        : Math.Clamp(Position.TotalMilliseconds / Duration.TotalMilliseconds * 100d, 0, 100);
}
