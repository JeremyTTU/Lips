namespace LipsClone.Game.Models;

public sealed class MidiNote
{
    public MidiNote(int noteNumber, TimeSpan startTime, TimeSpan duration, int velocity)
    {
        NoteNumber = noteNumber;
        StartTime = startTime;
        Duration = duration;
        Velocity = velocity;
    }

    public int NoteNumber { get; }

    public TimeSpan StartTime { get; }

    public TimeSpan Duration { get; }

    public int Velocity { get; }
}
