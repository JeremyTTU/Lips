namespace LipsClone.Game.Models;

public sealed class PitchWindow
{
    public PitchWindow(TimeSpan startTime, TimeSpan duration, int targetPitch, string lyric, bool endsPhrase = false, VocalPart part = VocalPart.Shared)
    {
        StartTime = startTime;
        Duration = duration;
        TargetPitch = targetPitch;
        Lyric = lyric;
        EndsPhrase = endsPhrase;
        Part = part;
    }

    public TimeSpan StartTime { get; }

    public TimeSpan Duration { get; }

    public int TargetPitch { get; }

    public string Lyric { get; }

    public bool EndsPhrase { get; }

    public VocalPart Part { get; }

    public PitchWindow WithEndsPhrase(bool endsPhrase) => new(StartTime, Duration, TargetPitch, Lyric, endsPhrase, Part);
}
