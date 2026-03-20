namespace LipsClone.Game.Models;

public sealed class SingingSample
{
    public SingingSample(TimeSpan timestamp, int detectedMidiNote, double confidence, bool isVocalizing)
    {
        Timestamp = timestamp;
        DetectedMidiNote = detectedMidiNote;
        Confidence = confidence;
        IsVocalizing = isVocalizing;
    }

    public TimeSpan Timestamp { get; }

    public int DetectedMidiNote { get; }

    public double Confidence { get; }

    public bool IsVocalizing { get; }
}
