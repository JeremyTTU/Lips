namespace LipsClone.Game.Models;

public sealed class PitchWindow
{
    public PitchWindow(
        TimeSpan startTime,
        TimeSpan duration,
        int targetPitch,
        string lyric,
        bool endsPhrase = false,
        VocalPart part = VocalPart.Shared,
        UltraStarNoteType noteType = UltraStarNoteType.Normal)
    {
        StartTime = startTime;
        Duration = duration;
        TargetPitch = targetPitch;
        Lyric = lyric;
        EndsPhrase = endsPhrase;
        Part = part;
        NoteType = noteType;
    }

    public TimeSpan StartTime { get; }

    public TimeSpan Duration { get; }

    public int TargetPitch { get; }

    public string Lyric { get; }

    public bool EndsPhrase { get; }

    public VocalPart Part { get; }

    public UltraStarNoteType NoteType { get; }

    public bool IsRap => NoteType == UltraStarNoteType.Rap;

    public PitchWindow WithEndsPhrase(bool endsPhrase) => new(StartTime, Duration, TargetPitch, Lyric, endsPhrase, Part, NoteType);
}
