namespace LipsClone.Game.Models;

public sealed class UltraStarSongDocument
{
    public UltraStarSongDocument(
        string title,
        string artist,
        double bpm,
        TimeSpan gap,
        TimeSpan videoGap,
        string? audioFilePath,
        string? backgroundVideoPath,
        string? coverImagePath,
        IReadOnlyList<PitchWindow> pitchWindows)
    {
        Title = title;
        Artist = artist;
        Bpm = bpm;
        Gap = gap;
        VideoGap = videoGap;
        AudioFilePath = audioFilePath;
        BackgroundVideoPath = backgroundVideoPath;
        CoverImagePath = coverImagePath;
        PitchWindows = pitchWindows;
    }

    public string Title { get; }

    public string Artist { get; }

    public double Bpm { get; }

    public TimeSpan Gap { get; }

    public TimeSpan VideoGap { get; }

    public string? AudioFilePath { get; }

    public string? BackgroundVideoPath { get; }

    public string? CoverImagePath { get; }

    public IReadOnlyList<PitchWindow> PitchWindows { get; }
}
