using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public static class SongCatalog
{
    public static IReadOnlyList<Song> CreateStarterSongs(string? assetRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(assetRoot))
        {
            var assetLoader = new SongAssetLoader(new UltraStarSongParser());
            var assetSongs = assetLoader.LoadFromDirectory(assetRoot);
            if (assetSongs.Count > 0)
            {
                return assetSongs;
            }
        }

        return
        [
            new Song(
                "City Lights",
                "The Echo Line",
                [
                    new PitchWindow(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), 60, "We"),
                    new PitchWindow(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), 62, "own"),
                    new PitchWindow(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2), 64, "the"),
                    new PitchWindow(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(2), 65, "night"),
                    new PitchWindow(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2), 64, "with"),
                    new PitchWindow(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), 62, "city"),
                    new PitchWindow(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(3), 60, "lights")
                ],
                bpm: 120d),
            new Song(
                "Fire in My Voice",
                "Neon Hearts",
                [
                    new PitchWindow(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), 57, "Feel"),
                    new PitchWindow(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), 59, "the"),
                    new PitchWindow(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2), 60, "beat"),
                    new PitchWindow(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(2), 62, "take"),
                    new PitchWindow(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2), 64, "me"),
                    new PitchWindow(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), 62, "higher"),
                    new PitchWindow(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(3), 60, "now")
                ],
                bpm: 120d)
        ];
    }
}
