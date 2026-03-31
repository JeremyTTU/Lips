using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class VocalSeparationService
{
    public VocalSeparationResult ResolvePlaybackAudio(Song song)
    {
        var audioPath = ResolveBaseAudioPath(song);
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
        {
            throw new FileNotFoundException("No playable audio source was found for vocal separation.", audioPath);
        }

        var demucsTrack = DemucsBatchService.FindSeparatedPlaybackTrack(song);
        if (!string.IsNullOrWhiteSpace(demucsTrack))
        {
            var vocalsTrack = DemucsBatchService.FindSeparatedVocalsTrack(song);
            if (!string.IsNullOrWhiteSpace(vocalsTrack))
            {
                DiagnosticConsole.Info($"Using separated accompaniment '{demucsTrack}' with vocals stem '{vocalsTrack}'.");
                return new VocalSeparationResult(demucsTrack, VocalSeparationMode.ExternalAccompaniment, vocalsTrack);
            }

            DiagnosticConsole.Info($"Using separated accompaniment track '{demucsTrack}'.");
            return new VocalSeparationResult(demucsTrack, VocalSeparationMode.ExternalAccompaniment);
        }

        var bundledAccompaniment = FindBundledAccompaniment(audioPath);
        if (!string.IsNullOrWhiteSpace(bundledAccompaniment))
        {
            DiagnosticConsole.Info($"Using bundled accompaniment track '{bundledAccompaniment}'.");
            return new VocalSeparationResult(bundledAccompaniment, VocalSeparationMode.ExternalAccompaniment);
        }

        DiagnosticConsole.Info($"No separated accompaniment was found for '{song.Title}'. Using the original mix.");
        return new VocalSeparationResult(audioPath, VocalSeparationMode.None);
    }

    private static string? ResolveBaseAudioPath(Song song)
    {
        if (!string.IsNullOrWhiteSpace(song.MediaAssets.AudioFilePath) && File.Exists(song.MediaAssets.AudioFilePath))
        {
            return song.MediaAssets.AudioFilePath;
        }

        if (!string.IsNullOrWhiteSpace(song.MediaAssets.BackgroundVideoPath) && File.Exists(song.MediaAssets.BackgroundVideoPath))
        {
            return song.MediaAssets.BackgroundVideoPath;
        }

        return null;
    }

    private static string? FindBundledAccompaniment(string audioPath)
    {
        var directory = Path.GetDirectoryName(audioPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        var candidates = new[]
        {
            "instrumental.wav",
            "instrumental.flac",
            "instrumental.mp3",
            "accompaniment.wav",
            "accompaniment.flac",
            "accompaniment.mp3",
            "karaoke.wav",
            "karaoke.flac",
            "karaoke.mp3",
            "backing.wav",
            "backing.flac",
            "backing.mp3"
        };

        foreach (var candidate in candidates)
        {
            var path = Path.Combine(directory, candidate);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }
}
