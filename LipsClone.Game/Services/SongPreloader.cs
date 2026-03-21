using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class SongPreloader
{
    private readonly SongAssetLoader _songAssetLoader;

    public SongPreloader(SongAssetLoader songAssetLoader)
    {
        _songAssetLoader = songAssetLoader;
    }

    public async Task<SongLibrary> LoadIntoMemoryAsync(
        string rootDirectory,
        IProgress<SongPreloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(rootDirectory))
        {
            var fallbackSongs = SongCatalog.CreateStarterSongs();
            progress?.Report(new SongPreloadProgress(fallbackSongs.Count, fallbackSongs.Count, "Starter songs", "Loaded fallback songs into memory."));
            return new SongLibrary(fallbackSongs);
        }

        var songFiles = Directory.EnumerateFiles(rootDirectory, "*.txt", SearchOption.AllDirectories)
            .Where(static path => !path.EndsWith("README.txt", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (songFiles.Count == 0)
        {
            var fallbackSongs = SongCatalog.CreateStarterSongs();
            progress?.Report(new SongPreloadProgress(fallbackSongs.Count, fallbackSongs.Count, "Starter songs", "No UltraStar files found. Loaded fallback songs into memory."));
            return new SongLibrary(fallbackSongs);
        }

        var songs = new List<Song>(songFiles.Count);
        progress?.Report(new SongPreloadProgress(0, songFiles.Count, "Scanning library", "Preparing song cache."));

        for (var index = 0; index < songFiles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var songFile = songFiles[index];
            var songName = Path.GetFileNameWithoutExtension(songFile);
            progress?.Report(new SongPreloadProgress(index, songFiles.Count, songName, $"Loading {songName} into memory..."));

            var song = await Task.Run(() => _songAssetLoader.LoadSong(songFile), cancellationToken);
            songs.Add(song);

            progress?.Report(new SongPreloadProgress(index + 1, songFiles.Count, song.Title, $"Cached {song.Title}."));
        }

        return new SongLibrary(songs);
    }
}
