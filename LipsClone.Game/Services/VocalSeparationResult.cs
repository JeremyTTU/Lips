namespace LipsClone.Game.Services;

public sealed class VocalSeparationResult
{
    public VocalSeparationResult(string audioPath, VocalSeparationMode mode)
    {
        AudioPath = audioPath;
        Mode = mode;
    }

    public string AudioPath { get; }

    public VocalSeparationMode Mode { get; }
}
