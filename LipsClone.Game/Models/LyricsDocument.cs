namespace LipsClone.Game.Models;

public sealed class LyricsDocument
{
    public LyricsDocument(string? title, string? artist, IReadOnlyList<LyricsEntry> entries)
    {
        Title = title;
        Artist = artist;
        Entries = entries;
    }

    public string? Title { get; }

    public string? Artist { get; }

    public IReadOnlyList<LyricsEntry> Entries { get; }
}
