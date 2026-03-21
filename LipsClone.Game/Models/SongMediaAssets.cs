namespace LipsClone.Game.Models;

public sealed class SongMediaAssets
{
    public static SongMediaAssets Empty { get; } = new(null, null, null);

    public SongMediaAssets(string? backgroundVideoPath, string? audioFilePath, string? ultraStarFilePath)
    {
        BackgroundVideoPath = backgroundVideoPath;
        AudioFilePath = audioFilePath;
        UltraStarFilePath = ultraStarFilePath;
    }

    public string? BackgroundVideoPath { get; }

    public string? AudioFilePath { get; }

    public string? UltraStarFilePath { get; }
}
