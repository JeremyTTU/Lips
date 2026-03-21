namespace LipsClone.Game.UI;

public sealed class SettingsService
{
    public event EventHandler? SettingsChanged;

    public double MasterVolume { get; private set; } = 78;

    public double BackingTrackVolume { get; private set; } = 72;

    public double VideoBrightness { get; private set; } = 88;

    public bool ShowPitchGuide { get; private set; } = true;

    public void UpdateMasterVolume(double value)
    {
        MasterVolume = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateBackingTrackVolume(double value)
    {
        BackingTrackVolume = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateVideoBrightness(double value)
    {
        VideoBrightness = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateShowPitchGuide(bool value)
    {
        ShowPitchGuide = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }
}
