using LipsClone.Game.Models;

namespace LipsClone.Game.ViewModels;

public sealed class SongCardViewModel : ViewModelBase
{
    public SongCardViewModel(Song song)
    {
        Song = song;
    }

    public Song Song { get; }

    public string Title => Song.Title;

    public string Artist => Song.Artist;

    public int NoteCount => Song.PitchWindows.Count;

    public bool HasBackgroundVideo => !string.IsNullOrWhiteSpace(Song.MediaAssets.BackgroundVideoPath);

    public string BackgroundVideoName => Path.GetFileName(Song.MediaAssets.BackgroundVideoPath ?? "No MP4 assigned");

    public string AudioName => Path.GetFileName(Song.MediaAssets.AudioFilePath ?? "No audio assigned");

    public string UltraStarName => Path.GetFileName(Song.MediaAssets.UltraStarFilePath ?? "No UltraStar file loaded");
}
