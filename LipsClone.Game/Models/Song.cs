namespace LipsClone.Game.Models;

public sealed class Song
{
    public Song(string title, string artist, IReadOnlyList<PitchWindow> pitchWindows, SongMediaAssets? mediaAssets = null)
    {
        Title = title;
        Artist = artist;
        PitchWindows = pitchWindows;
        MediaAssets = mediaAssets ?? SongMediaAssets.Empty;
    }

    public string Title { get; }

    public string Artist { get; }

    public IReadOnlyList<PitchWindow> PitchWindows { get; }

    public SongMediaAssets MediaAssets { get; }

    public TimeSpan Duration => PitchWindows.Count == 0
        ? TimeSpan.Zero
        : PitchWindows[^1].StartTime + PitchWindows[^1].Duration;
}
