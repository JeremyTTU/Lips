using LipsClone.Game.Models;
using LipsClone.Game.Services;

namespace LipsClone.Game.UI;

public sealed class PerformanceSessionService
{
    private readonly SongMemoryStore _songMemoryStore;

    public PerformanceSessionService(SongMemoryStore songMemoryStore)
    {
        _songMemoryStore = songMemoryStore;
    }

    public event EventHandler? SelectedSongChanged;

    public Song? SelectedSong { get; private set; }

    public SongLibrary SongLibrary => _songMemoryStore.CurrentLibrary;

    public void SelectSong(Song? song)
    {
        SelectedSong = song;
        SelectedSongChanged?.Invoke(this, EventArgs.Empty);
    }
}
