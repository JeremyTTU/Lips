namespace LipsClone.Game.Services;

public sealed class SongPreloadProgress
{
    public SongPreloadProgress(int loadedCount, int totalCount, string currentSongName, string statusText, string? currentCoverPath = null)
    {
        LoadedCount = loadedCount;
        TotalCount = totalCount;
        CurrentSongName = currentSongName;
        StatusText = statusText;
        CurrentCoverPath = currentCoverPath;
    }

    public int LoadedCount { get; }

    public int TotalCount { get; }

    public string CurrentSongName { get; }

    public string StatusText { get; }

    public string? CurrentCoverPath { get; }

    public double Percentage => TotalCount == 0 ? 0 : LoadedCount * 100d / TotalCount;
}
