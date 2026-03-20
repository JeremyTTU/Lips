namespace LipsClone.Game.Models;

public sealed class SongManifest
{
    public string Title { get; init; } = string.Empty;

    public string Artist { get; init; } = string.Empty;

    public string MidiFilePath { get; init; } = string.Empty;

    public string LyricsFilePath { get; init; } = string.Empty;

    public string? BackgroundVideoPath { get; init; }
}
