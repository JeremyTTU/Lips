namespace LipsClone.Game.Models;

public sealed class PitchWindow
{
    public PitchWindow(TimeSpan startTime, TimeSpan duration, int targetPitch, string lyric)
    {
        StartTime = startTime;
        Duration = duration;
        TargetPitch = targetPitch;
        Lyric = lyric;
    }

    public TimeSpan StartTime { get; }

    public TimeSpan Duration { get; }

    public int TargetPitch { get; }

    public string Lyric { get; }
}
