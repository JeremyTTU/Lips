namespace LipsClone.Game.Services;

public sealed record DemucsBatchProgress(
    int TotalSongs,
    int ProcessedSongs,
    int SucceededSongs,
    int FailedSongs,
    string CurrentSong,
    string StatusMessage,
    bool IsRunning,
    bool IsCompleted)
{
    public double PercentComplete => TotalSongs <= 0
        ? (IsCompleted ? 100d : 0d)
        : ProcessedSongs * 100d / TotalSongs;

    public static DemucsBatchProgress Empty { get; } = new(
        0,
        0,
        0,
        0,
        "None",
        "Demucs batch is idle.",
        IsRunning: false,
        IsCompleted: false);
}
