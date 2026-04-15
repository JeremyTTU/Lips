namespace LipsClone.Game.Models;

public sealed class Song
{
    public Song(
        string title,
        string artist,
        IReadOnlyList<PitchWindow> pitchWindows,
        SongMediaAssets? mediaAssets = null,
        double bpm = 120d,
        TimeSpan? gap = null,
        TimeSpan? videoGap = null)
    {
        Title = title;
        Artist = artist;
        PitchWindows = pitchWindows;
        MediaAssets = mediaAssets ?? SongMediaAssets.Empty;
        Bpm = bpm > 0 ? bpm : 120d;
        Gap = gap ?? TimeSpan.Zero;
        VideoGap = videoGap ?? TimeSpan.Zero;
        var pitchedWindows = PitchWindows.Where(window => !window.IsRap).ToArray();
        var windowsForPitchRange = pitchedWindows.Length > 0 ? pitchedWindows : PitchWindows;
        MinPitch = windowsForPitchRange.Count == 0 ? 0 : windowsForPitchRange.Min(window => window.TargetPitch);
        MaxPitch = windowsForPitchRange.Count == 0 ? 0 : windowsForPitchRange.Max(window => window.TargetPitch);
    }

    public string Title { get; }

    public string Artist { get; }

    public IReadOnlyList<PitchWindow> PitchWindows { get; }

    public SongMediaAssets MediaAssets { get; }

    public double Bpm { get; }

    public TimeSpan Gap { get; }

    public TimeSpan VideoGap { get; }

    public int MinPitch { get; }

    public int MaxPitch { get; }

    public bool IsDuet => PitchWindows.Any(window => window.Part == VocalPart.PlayerTwo);

    public TimeSpan Duration => PitchWindows.Count == 0
        ? TimeSpan.Zero
        : PitchWindows[^1].StartTime + PitchWindows[^1].Duration;
}
