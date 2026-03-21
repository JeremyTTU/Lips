namespace LipsClone.Game.Models;

public sealed class SingingSample
{
    public SingingSample(TimeSpan timestamp, int detectedPitch, double confidence, bool isVocalizing)
    {
        Timestamp = timestamp;
        DetectedPitch = detectedPitch;
        Confidence = confidence;
        IsVocalizing = isVocalizing;
    }

    public TimeSpan Timestamp { get; }

    public int DetectedPitch { get; }

    public double Confidence { get; }

    public bool IsVocalizing { get; }
}
