namespace LipsClone.Game.Models;

public sealed class SongMediaAssets
{
    public static SongMediaAssets Empty { get; } = new(null, null, null);

    public SongMediaAssets(string? backgroundVideoPath, string? midiFilePath, string? lyricsFilePath)
    {
        BackgroundVideoPath = backgroundVideoPath;
        MidiFilePath = midiFilePath;
        LyricsFilePath = lyricsFilePath;
    }

    public string? BackgroundVideoPath { get; }

    public string? MidiFilePath { get; }

    public string? LyricsFilePath { get; }
}
