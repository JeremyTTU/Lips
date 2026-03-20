namespace LipsClone.Game.Models;

public sealed class LyricsEntry
{
    public LyricsEntry(TimeSpan timestamp, int? noteIndex, string text)
    {
        Timestamp = timestamp;
        NoteIndex = noteIndex;
        Text = text;
    }

    public TimeSpan Timestamp { get; }

    public int? NoteIndex { get; }

    public string Text { get; }
}
