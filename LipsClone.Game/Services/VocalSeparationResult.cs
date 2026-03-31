namespace LipsClone.Game.Services;

public sealed class VocalSeparationResult
{
    public VocalSeparationResult(string audioPath, VocalSeparationMode mode, string? vocalsPath = null)
    {
        AudioPath = audioPath;
        Mode = mode;
        VocalsPath = vocalsPath;
    }

    public string AudioPath { get; }

    public VocalSeparationMode Mode { get; }

    public string? VocalsPath { get; }

    public bool HasAdjustableVocals => !string.IsNullOrWhiteSpace(VocalsPath);
}
