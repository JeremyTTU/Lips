using System.Globalization;
using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class UltraStarSongParser
{
    private const double UltraStarTicksPerQuarterNote = 4d;

    public UltraStarSongDocument Parse(string path)
    {
        var baseDirectory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("UltraStar file directory missing.");

        var title = "Unknown Song";
        var artist = "Unknown Artist";
        var bpm = 0d;
        var gap = TimeSpan.Zero;
        var videoGap = TimeSpan.Zero;
        string? audioFilePath = null;
        string? backgroundVideoPath = null;
        string? coverImagePath = null;
        var pitchWindows = new List<PitchWindow>();
        var currentPart = VocalPart.Shared;

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                ParseHeader(line, baseDirectory, ref title, ref artist, ref bpm, ref gap, ref videoGap, ref audioFilePath, ref backgroundVideoPath, ref coverImagePath);
                continue;
            }

            if (line.Equals("P1", StringComparison.OrdinalIgnoreCase))
            {
                currentPart = VocalPart.PlayerOne;
                continue;
            }

            if (line.Equals("P2", StringComparison.OrdinalIgnoreCase))
            {
                currentPart = VocalPart.PlayerTwo;
                continue;
            }

            if (line.StartsWith('-'))
            {
                if (pitchWindows.Count > 0)
                {
                    pitchWindows[^1] = pitchWindows[^1].WithEndsPhrase(true);
                }

                continue;
            }

            if (line.StartsWith('E'))
            {
                continue;
            }

            if (line[0] is ':' or '*' or 'F' or 'R')
            {
                pitchWindows.Add(ParseNote(line, bpm, gap, currentPart));
            }
        }

        if (bpm <= 0)
        {
            throw new InvalidDataException($"UltraStar song file '{path}' is missing a valid #BPM header.");
        }

        if (pitchWindows.Count == 0)
        {
            throw new InvalidDataException($"UltraStar song file '{path}' contains no singable notes.");
        }

        var orderedPitchWindows = pitchWindows
            .OrderBy(window => window.StartTime)
            .ThenBy(window => window.Part)
            .ToArray();

        return new UltraStarSongDocument(title, artist, bpm, gap, videoGap, audioFilePath, backgroundVideoPath, coverImagePath, orderedPitchWindows);
    }

    private static void ParseHeader(
        string line,
        string baseDirectory,
        ref string title,
        ref string artist,
        ref double bpm,
        ref TimeSpan gap,
        ref TimeSpan videoGap,
        ref string? audioFilePath,
        ref string? backgroundVideoPath,
        ref string? coverImagePath)
    {
        var separatorIndex = line.IndexOf(':');
        if (separatorIndex < 0)
        {
            return;
        }

        var key = line[1..separatorIndex].Trim().ToUpperInvariant();
        var value = line[(separatorIndex + 1)..].Trim();

        switch (key)
        {
            case "TITLE":
                title = value;
                break;
            case "ARTIST":
                artist = value;
                break;
            case "BPM":
                bpm = double.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "GAP":
                gap = TimeSpan.FromMilliseconds(double.Parse(value, CultureInfo.InvariantCulture));
                break;
            case "VIDEOGAP":
                videoGap = TimeSpan.FromMilliseconds(double.Parse(value, CultureInfo.InvariantCulture));
                break;
            case "MP3":
                audioFilePath = ResolveOptionalPath(baseDirectory, value);
                break;
            case "VIDEO":
                backgroundVideoPath = ResolveOptionalPath(baseDirectory, value);
                break;
            case "COVER":
                coverImagePath = ResolveOptionalPath(baseDirectory, value);
                break;
        }
    }

    private static PitchWindow ParseNote(string line, double bpm, TimeSpan gap, VocalPart part)
    {
        if (bpm <= 0)
        {
            throw new InvalidDataException("UltraStar note lines cannot be parsed before a valid #BPM header.");
        }

        var parts = line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 5)
        {
            throw new InvalidDataException($"Invalid UltraStar note line '{line}'.");
        }

        var startBeat = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var durationBeat = int.Parse(parts[2], CultureInfo.InvariantCulture);
        var pitch = int.Parse(parts[3], CultureInfo.InvariantCulture);
        var lyric = parts[4];
        var noteType = ParseNoteType(parts[0][0]);

        var startTime = gap + ConvertBeatToTimeSpan(startBeat, bpm);
        var duration = ConvertBeatToTimeSpan(durationBeat, bpm);
        return new PitchWindow(startTime, duration, pitch, lyric, false, part, noteType);
    }

    private static UltraStarNoteType ParseNoteType(char noteMarker)
    {
        return noteMarker switch
        {
            '*' => UltraStarNoteType.Golden,
            'F' => UltraStarNoteType.Freestyle,
            'R' => UltraStarNoteType.Rap,
            _ => UltraStarNoteType.Normal
        };
    }

    private static TimeSpan ConvertBeatToTimeSpan(int beat, double bpm)
    {
        var seconds = beat * 60d / (bpm * UltraStarTicksPerQuarterNote);
        return TimeSpan.FromSeconds(seconds);
    }

    private static string? ResolveOptionalPath(string baseDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        return Path.GetFullPath(Path.Combine(baseDirectory, relativePath));
    }
}
