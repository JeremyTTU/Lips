namespace LipsClone.Game.Models;

public sealed class Song
{
    public Song(
        string title,
        string artist,
        IReadOnlyList<PitchWindow> pitchWindows,
        SongMediaAssets? mediaAssets = null,
        TimeSpan? gap = null,
        TimeSpan? videoGap = null)
    {
        Title = title;
        Artist = artist;
        PitchWindows = pitchWindows;
        MediaAssets = mediaAssets ?? SongMediaAssets.Empty;
        Gap = gap ?? TimeSpan.Zero;
        VideoGap = videoGap ?? TimeSpan.Zero;
    }

    public string Title { get; }

    public string Artist { get; }

    public IReadOnlyList<PitchWindow> PitchWindows { get; }

    public SongMediaAssets MediaAssets { get; }

    public TimeSpan Gap { get; }

    public TimeSpan VideoGap { get; }

    public bool IsDuet => PitchWindows.Any(window => window.Part == VocalPart.PlayerTwo);

    public TimeSpan Duration => PitchWindows.Count == 0
        ? TimeSpan.Zero
        : PitchWindows[^1].StartTime + PitchWindows[^1].Duration;
}
