using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class SongAssetLoader
{
    private readonly UltraStarSongParser _ultraStarSongParser;

    public SongAssetLoader(UltraStarSongParser ultraStarSongParser)
    {
        _ultraStarSongParser = ultraStarSongParser;
    }

    public IReadOnlyList<Song> LoadFromDirectory(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return [];
        }

        var songs = new List<Song>();

        foreach (var ultraStarPath in Directory.EnumerateFiles(rootDirectory, "*.txt", SearchOption.AllDirectories))
        {
            try
            {
                songs.Add(LoadSong(ultraStarPath));
            }
            catch (Exception exception)
            {
                DiagnosticConsole.Warn($"Skipping song '{ultraStarPath}' because it failed to load: {exception.Message}");
            }
        }

        return songs;
    }

    public Song LoadSong(string ultraStarPath)
    {
        var document = _ultraStarSongParser.Parse(ultraStarPath);

        return new Song(
            document.Title,
            document.Artist,
            document.PitchWindows,
            new SongMediaAssets(document.BackgroundVideoPath, document.AudioFilePath, Path.GetFullPath(ultraStarPath), document.CoverImagePath),
            document.Bpm,
            document.Gap,
            document.VideoGap);
    }
}
