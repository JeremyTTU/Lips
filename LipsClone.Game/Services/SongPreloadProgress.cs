namespace LipsClone.Game.Services;

public sealed class SongPreloadProgress
{
    public SongPreloadProgress(int loadedCount, int totalCount, string currentSongName, string statusText)
    {
        LoadedCount = loadedCount;
        TotalCount = totalCount;
        CurrentSongName = currentSongName;
        StatusText = statusText;
    }

    public int LoadedCount { get; }

    public int TotalCount { get; }

    public string CurrentSongName { get; }

    public string StatusText { get; }

    public double Percentage => TotalCount == 0 ? 0 : LoadedCount * 100d / TotalCount;
}
