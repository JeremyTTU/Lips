using System.Text.Json;
using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class SongAssetLoader
{
    private readonly MidiFileParser _midiFileParser;
    private readonly LyricsFileParser _lyricsFileParser;

    public SongAssetLoader(MidiFileParser midiFileParser, LyricsFileParser lyricsFileParser)
    {
        _midiFileParser = midiFileParser;
        _lyricsFileParser = lyricsFileParser;
    }

    public IReadOnlyList<Song> LoadFromDirectory(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return [];
        }

        var songs = new List<Song>();

        foreach (var manifestPath in Directory.EnumerateFiles(rootDirectory, "song.json", SearchOption.AllDirectories))
        {
            songs.Add(LoadSong(manifestPath));
        }

        return songs;
    }

    public Song LoadSong(string manifestPath)
    {
        var manifest = JsonSerializer.Deserialize<SongManifest>(File.ReadAllText(manifestPath), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidDataException($"Could not parse song manifest {manifestPath}.");

        var baseDirectory = Path.GetDirectoryName(manifestPath) ?? throw new InvalidOperationException("Song manifest directory missing.");
        var midiPath = ResolveRequiredPath(baseDirectory, manifest.MidiFilePath, ".mid");
        var lyricsPath = ResolveRequiredPath(baseDirectory, manifest.LyricsFilePath, ".lyrics");
        var backgroundVideoPath = ResolveOptionalPath(baseDirectory, manifest.BackgroundVideoPath, ".mp4");

        var midiMap = _midiFileParser.Parse(midiPath);
        var lyrics = _lyricsFileParser.Parse(lyricsPath);
        var pitchWindows = BuildPitchWindows(midiMap, lyrics);

        return new Song(
            string.IsNullOrWhiteSpace(manifest.Title) ? lyrics.Title ?? "Unknown Song" : manifest.Title,
            string.IsNullOrWhiteSpace(manifest.Artist) ? lyrics.Artist ?? "Unknown Artist" : manifest.Artist,
            pitchWindows,
            new SongMediaAssets(backgroundVideoPath, midiPath, lyricsPath));
    }

    private static IReadOnlyList<PitchWindow> BuildPitchWindows(MidiSongMap midiMap, LyricsDocument lyrics)
    {
        if (midiMap.Notes.Count == 0)
        {
            throw new InvalidDataException("The MIDI file contains no note data.");
        }

        var pitchWindows = new List<PitchWindow>(lyrics.Entries.Count);
        var nextNoteIndex = 0;

        foreach (var lyric in lyrics.Entries)
        {
            var noteIndex = lyric.NoteIndex ?? nextNoteIndex;
            if (noteIndex < 0 || noteIndex >= midiMap.Notes.Count)
            {
                throw new InvalidDataException($"Lyrics entry '{lyric.Text}' references note index {noteIndex}, but the MIDI only has {midiMap.Notes.Count} notes.");
            }

            var note = midiMap.Notes[noteIndex];
            var startTime = lyric.Timestamp == TimeSpan.Zero ? note.StartTime : lyric.Timestamp;
            pitchWindows.Add(new PitchWindow(startTime, note.Duration, note.NoteNumber, lyric.Text));
            nextNoteIndex = noteIndex + 1;
        }

        return pitchWindows;
    }

    private static string ResolveRequiredPath(string baseDirectory, string relativePath, string expectedExtension)
    {
        var resolvedPath = Path.GetFullPath(Path.Combine(baseDirectory, relativePath));
        ValidateExtension(resolvedPath, expectedExtension);

        if (!File.Exists(resolvedPath))
        {
            throw new FileNotFoundException($"Missing required asset {resolvedPath}.");
        }

        return resolvedPath;
    }

    private static string? ResolveOptionalPath(string baseDirectory, string? relativePath, string expectedExtension)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var resolvedPath = Path.GetFullPath(Path.Combine(baseDirectory, relativePath));
        ValidateExtension(resolvedPath, expectedExtension);
        return resolvedPath;
    }

    private static void ValidateExtension(string path, string expectedExtension)
    {
        var extension = Path.GetExtension(path);
        if (!extension.Equals(expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Asset {path} must use the {expectedExtension} extension.");
        }
    }
}
