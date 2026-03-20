namespace LipsClone.Game.Models;

public sealed class MidiSongMap
{
    public MidiSongMap(int ticksPerQuarterNote, IReadOnlyList<MidiNote> notes)
    {
        TicksPerQuarterNote = ticksPerQuarterNote;
        Notes = notes;
    }

    public int TicksPerQuarterNote { get; }

    public IReadOnlyList<MidiNote> Notes { get; }
}
