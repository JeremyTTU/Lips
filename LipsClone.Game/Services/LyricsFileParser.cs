using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class LyricsFileParser
{
    public LyricsDocument Parse(string path)
    {
        var title = default(string);
        var artist = default(string);
        var entries = new List<LyricsEntry>();

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                ParseMetadata(line, ref title, ref artist);
                continue;
            }

            var parts = line.Split('|', 3, StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                throw new InvalidDataException($"Invalid lyrics entry '{line}' in {path}.");
            }

            var timestamp = ParseTimestamp(parts[0]);
            if (parts.Length == 2)
            {
                entries.Add(new LyricsEntry(timestamp, null, parts[1]));
                continue;
            }

            int? noteIndex = string.IsNullOrWhiteSpace(parts[1]) ? null : int.Parse(parts[1]);
            entries.Add(new LyricsEntry(timestamp, noteIndex, parts[2]));
        }

        return new LyricsDocument(title, artist, entries);
    }

    private static void ParseMetadata(string line, ref string? title, ref string? artist)
    {
        var separatorIndex = line.IndexOf('=');
        if (separatorIndex < 0)
        {
            return;
        }

        var key = line[1..separatorIndex].Trim();
        var value = line[(separatorIndex + 1)..].Trim();

        if (key.Equals("title", StringComparison.OrdinalIgnoreCase))
        {
            title = value;
        }
        else if (key.Equals("artist", StringComparison.OrdinalIgnoreCase))
        {
            artist = value;
        }
    }

    private static TimeSpan ParseTimestamp(string value)
    {
        var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            throw new InvalidDataException($"Invalid timestamp '{value}'. Expected mm:ss.fff");
        }

        var minutes = int.Parse(parts[0]);
        var seconds = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        return TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
    }
}
