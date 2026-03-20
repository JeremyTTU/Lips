using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class MidiFileParser
{
    public MidiSongMap Parse(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);

        var chunkId = new string(reader.ReadChars(4));
        if (chunkId != "MThd")
        {
            throw new InvalidDataException($"Invalid MIDI header in {path}.");
        }

        var headerLength = ReadInt32BigEndian(reader);
        var format = ReadInt16BigEndian(reader);
        var trackCount = ReadInt16BigEndian(reader);
        var division = ReadInt16BigEndian(reader);

        if (headerLength > 6)
        {
            reader.ReadBytes(headerLength - 6);
        }

        if ((division & 0x8000) != 0)
        {
            throw new NotSupportedException("SMPTE time division MIDI files are not supported.");
        }

        var ticksPerQuarterNote = division;
        var tempoMap = new SortedDictionary<long, int> { [0] = 500_000 };
        var notes = new List<MidiNote>();

        for (var trackIndex = 0; trackIndex < trackCount; trackIndex++)
        {
            ParseTrack(reader, format, ticksPerQuarterNote, tempoMap, notes);
        }

        notes.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));
        return new MidiSongMap(ticksPerQuarterNote, notes);
    }

    private static void ParseTrack(
        BinaryReader reader,
        int format,
        int ticksPerQuarterNote,
        SortedDictionary<long, int> tempoMap,
        List<MidiNote> notes)
    {
        var chunkId = new string(reader.ReadChars(4));
        if (chunkId != "MTrk")
        {
            throw new InvalidDataException("Invalid MIDI track chunk.");
        }

        var trackLength = ReadInt32BigEndian(reader);
        var trackData = reader.ReadBytes(trackLength);
        using var trackStream = new MemoryStream(trackData);
        using var trackReader = new BinaryReader(trackStream);

        long absoluteTicks = 0;
        var runningStatus = -1;
        var activeNotes = new Dictionary<int, (long StartTick, int Velocity)>();

        while (trackStream.Position < trackStream.Length)
        {
            absoluteTicks += ReadVariableLengthQuantity(trackReader);

            var statusByte = trackReader.ReadByte();
            if (statusByte < 0x80)
            {
                if (runningStatus < 0)
                {
                    throw new InvalidDataException("Running status encountered before a status byte.");
                }

                trackStream.Position--;
                statusByte = (byte)runningStatus;
            }
            else
            {
                runningStatus = statusByte;
            }

            if (statusByte == 0xFF)
            {
                var metaType = trackReader.ReadByte();
                var length = (int)ReadVariableLengthQuantity(trackReader);
                var data = trackReader.ReadBytes(length);

                if (metaType == 0x51 && length == 3)
                {
                    var tempo = (data[0] << 16) | (data[1] << 8) | data[2];
                    tempoMap[absoluteTicks] = tempo;
                }

                continue;
            }

            if (statusByte is 0xF0 or 0xF7)
            {
                var length = (int)ReadVariableLengthQuantity(trackReader);
                trackReader.ReadBytes(length);
                continue;
            }

            var command = statusByte & 0xF0;
            var firstDataByte = trackReader.ReadByte();
            var secondDataByte = command switch
            {
                0xC0 or 0xD0 => 0,
                _ => trackReader.ReadByte()
            };

            if (command == 0x90 && secondDataByte > 0)
            {
                activeNotes[firstDataByte] = (absoluteTicks, secondDataByte);
                continue;
            }

            if ((command == 0x80 || (command == 0x90 && secondDataByte == 0)) && activeNotes.Remove(firstDataByte, out var noteStart))
            {
                var startTime = ConvertTicksToTimeSpan(noteStart.StartTick, tempoMap, ticksPerQuarterNote);
                var endTime = ConvertTicksToTimeSpan(absoluteTicks, tempoMap, ticksPerQuarterNote);
                notes.Add(new MidiNote(firstDataByte, startTime, endTime - startTime, noteStart.Velocity));
                continue;
            }

            if (format == 0)
            {
                continue;
            }
        }
    }

    private static TimeSpan ConvertTicksToTimeSpan(long targetTicks, SortedDictionary<long, int> tempoMap, int ticksPerQuarterNote)
    {
        double elapsedMicroseconds = 0;
        long previousTick = 0;
        var currentTempo = 500_000;

        foreach (var tempoChange in tempoMap)
        {
            if (tempoChange.Key >= targetTicks)
            {
                break;
            }

            elapsedMicroseconds += (tempoChange.Key - previousTick) * currentTempo / (double)ticksPerQuarterNote;
            previousTick = tempoChange.Key;
            currentTempo = tempoChange.Value;
        }

        elapsedMicroseconds += (targetTicks - previousTick) * currentTempo / (double)ticksPerQuarterNote;
        return TimeSpan.FromMilliseconds(elapsedMicroseconds / 1000d);
    }

    private static short ReadInt16BigEndian(BinaryReader reader)
    {
        var bytes = reader.ReadBytes(2);
        return (short)((bytes[0] << 8) | bytes[1]);
    }

    private static int ReadInt32BigEndian(BinaryReader reader)
    {
        var bytes = reader.ReadBytes(4);
        return unchecked((int)(((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3]));
    }

    private static long ReadVariableLengthQuantity(BinaryReader reader)
    {
        long value = 0;

        while (true)
        {
            var current = reader.ReadByte();
            value = (value << 7) | (long)(current & 0x7F);

            if ((current & 0x80) == 0)
            {
                return value;
            }
        }
    }
}
