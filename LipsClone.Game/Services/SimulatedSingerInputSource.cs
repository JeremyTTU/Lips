using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class SimulatedSingerInputSource : ISingerInputSource
{
    private readonly Random _random = new();

    public SingingSample CaptureSample(Player player, Song song, PitchWindow pitchWindow)
    {
        var confidence = 0.65 + (_random.NextDouble() * 0.35);
        var wobble = _random.Next(-2, 3);
        var detectedMidiNote = pitchWindow.TargetMidiNote + wobble;
        var isVocalizing = _random.NextDouble() > 0.08;

        return new SingingSample(pitchWindow.StartTime, detectedMidiNote, confidence, isVocalizing);
    }
}
