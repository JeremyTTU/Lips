namespace LipsClone.Game.ViewModels;

public sealed class LoadingWindowViewModel : ViewModelBase
{
    private double _progressValue;
    private string _statusText = "Preparing song library...";
    private string _currentSongName = "Initializing";
    private int _loadedCount;
    private int _totalCount;

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string CurrentSongName
    {
        get => _currentSongName;
        private set => SetProperty(ref _currentSongName, value);
    }

    public int LoadedCount
    {
        get => _loadedCount;
        private set => SetProperty(ref _loadedCount, value);
    }

    public int TotalCount
    {
        get => _totalCount;
        private set => SetProperty(ref _totalCount, value);
    }

    public string ProgressCaption => TotalCount == 0
        ? "Scanning songs..."
        : $"{LoadedCount} / {TotalCount} songs loaded";

    public void ApplyProgress(Services.SongPreloadProgress progress)
    {
        ProgressValue = progress.Percentage;
        StatusText = progress.StatusText;
        CurrentSongName = progress.CurrentSongName;
        LoadedCount = progress.LoadedCount;
        TotalCount = progress.TotalCount;
        RaisePropertyChanged(nameof(ProgressCaption));
    }
}
