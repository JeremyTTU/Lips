namespace LipsClone.Game.Models;

public sealed class PitchWindow
{
    public PitchWindow(TimeSpan startTime, TimeSpan duration, int targetMidiNote, string lyric)
    {
        StartTime = startTime;
        Duration = duration;
        TargetMidiNote = targetMidiNote;
        Lyric = lyric;
    }

    public TimeSpan StartTime { get; }

    public TimeSpan Duration { get; }

    public int TargetMidiNote { get; }

    public string Lyric { get; }
}
